using System.Text;
using System.Text.RegularExpressions;

using Terminal.Tabs;

namespace Terminal.Rendering;

internal readonly record struct TerminalSelectionLine(string Text, TerminalTextCellMap TextCellMap);

/// <summary>
/// Pure selection and search decisions for a terminal text snapshot. This type deliberately knows
/// nothing about WPF input, drawing, scrolling, or dispatcher affinity.
/// </summary>
internal sealed class TerminalSelectionSearchModel
{
    public TerminalTextRange? Selection { get; set; }

    public bool IsBlockSelection { get; set; }

    public double BlockAnchorColumn { get; set; }

    public double BlockCurrentColumn { get; set; }

    public bool HasSelection => Normalize(Selection) is { IsEmpty: false };

    public void ClearSelection()
    {
        Selection = null;
        IsBlockSelection = false;
    }

    public static TerminalTextRange? Normalize(TerminalTextRange? selection) =>
        selection is { } range && range.Start.CompareTo(range.End) > 0
            ? new TerminalTextRange(range.End, range.Start)
            : selection;

    public static TerminalTextPosition ClampPosition(
        IReadOnlyList<TerminalSelectionLine> lines,
        TerminalTextPosition position)
    {
        if (lines.Count == 0)
        {
            return new TerminalTextPosition(0, 0);
        }

        int lineIndex = Math.Clamp(position.LineIndex, 0, lines.Count - 1);
        return new TerminalTextPosition(
            lineIndex,
            Math.Clamp(position.TextIndex, 0, lines[lineIndex].Text.Length));
    }

    public static TerminalTextRange? ClampRange(
        IReadOnlyList<TerminalSelectionLine> lines,
        TerminalTextRange? selection) => selection is { } range && lines.Count > 0
            ? new TerminalTextRange(ClampPosition(lines, range.Start), ClampPosition(lines, range.End))
            : null;

    public static bool TryCreateMatchRange(
        IReadOnlyList<TerminalSelectionLine> lines,
        int lineIndex,
        int column,
        int length,
        out TerminalTextRange range)
    {
        range = default;
        if (lineIndex < 0 || lineIndex >= lines.Count)
        {
            return false;
        }

        string text = lines[lineIndex].Text;
        int start = Math.Clamp(column, 0, text.Length);
        long requestedEnd = (long)column + length;
        int end = (int)Math.Clamp(requestedEnd, start, text.Length);
        range = new TerminalTextRange(
            new TerminalTextPosition(lineIndex, start),
            new TerminalTextPosition(lineIndex, end));
        return true;
    }

    public static IReadOnlyList<TerminalMatch> FindMatches(
        IReadOnlyList<TerminalSelectionLine> lines,
        string query,
        StringComparison comparison)
    {
        var matches = new List<TerminalMatch>();
        if (string.IsNullOrEmpty(query))
        {
            return matches;
        }

        for (int lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            string text = lines[lineIndex].Text;
            for (int index = 0;
                 index <= text.Length && text.IndexOf(query, index, comparison) is >= 0 and var found;
                 index = found + query.Length)
            {
                matches.Add(new TerminalMatch(lineIndex, found, query.Length, text));
            }
        }

        return matches;
    }

    /// <summary>
    /// Every match of <paramref name="pattern"/>, row by row (a match never spans rows). Empty matches
    /// are skipped. A pattern that runs past its match timeout ends the search with what was found.
    /// </summary>
    public static IReadOnlyList<TerminalMatch> FindMatches(
        IReadOnlyList<TerminalSelectionLine> lines,
        Regex pattern)
    {
        var matches = new List<TerminalMatch>();
        try
        {
            for (int lineIndex = 0; lineIndex < lines.Count; lineIndex++)
            {
                string text = lines[lineIndex].Text;
                for (Match match = pattern.Match(text); match.Success; match = match.NextMatch())
                {
                    if (match.Length > 0)
                    {
                        matches.Add(new TerminalMatch(lineIndex, match.Index, match.Length, text));
                    }
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // A catastrophic pattern on a long scrollback: keep what was found rather than hang the UI.
        }

        return matches;
    }

    /// <summary>
    /// Compiles a find pattern, or returns null with the parser's message when it is not a valid
    /// .NET regular expression.
    /// </summary>
    public static Regex? TryCreatePattern(string query, bool caseSensitive, out string? error)
    {
        error = null;
        try
        {
            return new Regex(
                query, RegexOptions.CultureInvariant | (caseSensitive ? 0 : RegexOptions.IgnoreCase), PatternTimeout);
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    public static string ExtractText(
        IReadOnlyList<TerminalSelectionLine> lines,
        TerminalTextRange? selection,
        bool blockSelection,
        double blockAnchorColumn = 0,
        double blockCurrentColumn = 0,
        Func<int, string?>? expandLine = null)
    {
        if (ClampRange(lines, Normalize(selection)) is not { } range)
        {
            return string.Empty;
        }

        (int, int)? block = blockSelection ? GetBlockColumns(blockAnchorColumn, blockCurrentColumn) : null;
        var builder = new StringBuilder();
        for (int lineIndex = range.Start.LineIndex; lineIndex <= range.End.LineIndex; lineIndex++)
        {
            if (lineIndex > range.Start.LineIndex)
            {
                builder.AppendLine();
            }

            // A line standing in for others (a fold's summary) copies what it stands for, whole.
            if (!blockSelection && expandLine?.Invoke(lineIndex) is { } expanded)
            {
                builder.Append(expanded);
                continue;
            }

            TerminalSelectionLine line = lines[lineIndex];
            (int start, int end) = GetLineSpan(line, lineIndex, range, block);
            builder.Append(line.Text.AsSpan(start, end - start));
        }

        return builder.ToString();
    }

    /// <summary>The text of one line that <paramref name="range"/> (or, with <paramref name="block"/>, those cell columns) covers.</summary>
    public static (int Start, int End) GetLineSpan(
        TerminalSelectionLine line,
        int lineIndex,
        TerminalTextRange range,
        (int Left, int Right)? block)
    {
        (int start, int end) = block is { } columns
            ? (line.TextCellMap.GetTextIndex(columns.Left), line.TextCellMap.GetTextIndex(columns.Right))
            : (lineIndex == range.Start.LineIndex ? range.Start.TextIndex : 0,
               lineIndex == range.End.LineIndex ? range.End.TextIndex : line.Text.Length);
        start = Math.Clamp(start, 0, line.Text.Length);
        return (start, Math.Clamp(end, start, line.Text.Length));
    }

    public static (int Left, int Right) GetBlockColumns(double anchorColumn, double currentColumn)
    {
        double normalizedAnchor = NormalizeColumn(anchorColumn);
        double normalizedCurrent = NormalizeColumn(currentColumn);
        int left = ClampToInt(Math.Floor(Math.Min(normalizedAnchor, normalizedCurrent)));
        int right = ClampToInt(Math.Ceiling(Math.Max(normalizedAnchor, normalizedCurrent)));
        if (right > left)
        {
            return (left, right);
        }

        // Preserve a one-cell selection without overflowing at Int32.MaxValue.
        return left < int.MaxValue
            ? (left, left + 1)
            : (int.MaxValue - 1, int.MaxValue);
    }

    private static double NormalizeColumn(double value) => value switch
    {
        double.NaN => 0,
        double.NegativeInfinity => int.MinValue,
        double.PositiveInfinity => int.MaxValue,
        _ => Math.Clamp(value, int.MinValue, int.MaxValue)
    };

    private static int ClampToInt(double value) => value <= int.MinValue
        ? int.MinValue
        : value >= int.MaxValue
            ? int.MaxValue
            : (int)value;
}
