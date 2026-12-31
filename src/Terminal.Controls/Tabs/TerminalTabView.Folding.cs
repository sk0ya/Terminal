using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

using Terminal.Buffer;

namespace Terminal.Tabs;

/// <summary>
/// Command output folding: a finished command's output can be collapsed to one summary line and
/// expanded again by clicking it. Only the part already in the scrollback folds — the live screen
/// belongs to ConPTY, and hiding rows there would put the cursor and mouse reports on the wrong
/// line. Fold ends are pinned when the fold is made, so later output never joins a fold.
/// </summary>
public partial class TerminalTabView
{
    private readonly List<(TerminalLineMark Start, TerminalLineMark End)> _foldMarks = [];
    private TerminalFoldMap _foldMap = TerminalFoldMap.Empty;
    private int? _contextMenuFoldLine;
    private TerminalFold? _contextMenuUnfold;

    /// <summary>How many command outputs are folded right now.</summary>
    internal int FoldCount => _foldMap.Folds.Count;

    /// <summary>
    /// Folds the output of the command that owns <paramref name="bufferLine"/> (OSC 133 shell
    /// integration), as far as it has scrolled into the scrollback. Returns false
    /// when there is no finished command there or nothing of its output is off-screen yet.
    /// </summary>
    internal bool FoldCommandOutputAt(int bufferLine)
    {
        if (ResolveFoldRange(bufferLine) is not { } fold)
        {
            return false;
        }

        _foldMarks.Add((_terminalBuffer.MarkAbsoluteLine(fold.Start), _terminalBuffer.MarkAbsoluteLine(fold.End)));
        OnFoldsChanged();
        return true;
    }

    /// <summary>Expands every folded command output.</summary>
    internal void UnfoldAll()
    {
        if (_foldMarks.Count == 0)
        {
            return;
        }

        _foldMarks.Clear();
        OnFoldsChanged();
    }

    /// <summary>The range a fold at <paramref name="bufferLine"/> would hide, or null when nothing can fold.</summary>
    internal TerminalFold? ResolveFoldRange(int bufferLine)
    {
        if (_terminalBuffer.IsAlternateScreenActive ||
            _commandNavigation.FindOwner(bufferLine) is not { Executed: true } owner)
        {
            return null;
        }

        int end = Math.Min(_terminalBuffer.ScrollbackLineCount, _commandNavigation.NextPromptLine(owner.PromptLine));
        var fold = new TerminalFold(owner.CommandLine + 1, end);
        bool overlaps = _foldMap.Folds.Any(existing => fold.Start < existing.End && existing.Start < fold.End);
        return fold.LineCount >= 2 && !overlaps ? fold : null;
    }

    private bool UnfoldAtBufferLines(params int[] bufferStarts) =>
        _foldMarks.RemoveAll(mark =>
            _terminalBuffer.TryResolveMark(mark.Start, out int start) && bufferStarts.Contains(start)) > 0;

    private void Unfold(TerminalFold fold)
    {
        if (UnfoldAtBufferLines(fold.Start))
        {
            OnFoldsChanged();
        }
    }

    private void OnFoldsChanged()
    {
        // The viewport normally keeps its distance from the bottom, so folding above it would slide
        // the text the user is looking at. Keep the top line where it is instead (unless following
        // live output, where the bottom is what matters).
        int? topBufferLine = _viewportState.FollowOutput ? null : TopBufferLine;

        RequestDocumentRender(immediate: true);
        if (topBufferLine is { } line)
        {
            _ = Dispatcher.BeginInvoke(() => ScrollToAbsoluteLine(line), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void ResetFolds()
    {
        _foldMarks.Clear();
        _foldMap = TerminalFoldMap.Empty;
    }

    /// <summary>
    /// Resolves the fold marks against the buffer for this frame. A fold whose lines were evicted or
    /// renumbered is dropped; one that is not wholly in the scrollback is left out of this frame.
    /// </summary>
    private TerminalFoldMap BuildFoldMap()
    {
        if (_foldMarks.Count == 0 || _terminalBuffer.IsAlternateScreenActive)
        {
            return TerminalFoldMap.Empty;
        }

        int scrollback = _terminalBuffer.ScrollbackLineCount;
        var folds = new List<TerminalFold>(_foldMarks.Count);
        _foldMarks.RemoveAll(mark =>
        {
            if (!_terminalBuffer.TryResolveMark(mark.Start, out int start) ||
                !_terminalBuffer.TryResolveMark(mark.End, out int end))
            {
                return true;
            }

            if (end <= scrollback)
            {
                folds.Add(new TerminalFold(start, end));
            }

            return false;
        });
        return new TerminalFoldMap(folds);
    }

    /// <summary>The snapshot the surface shows: each fold replaced by its summary line.</summary>
    private AnsiTerminalBuffer.TerminalRenderSnapshot ApplyFolds(AnsiTerminalBuffer.TerminalRenderSnapshot snapshot)
    {
        _foldMap = BuildFoldMap();
        if (_foldMap.IsEmpty)
        {
            return snapshot;
        }

        Color foreground = ColorTheme.Foreground;
        Color dim = Color.FromArgb(0xFF, (byte)((foreground.R + ColorTheme.Background.R) / 2),
            (byte)((foreground.G + ColorTheme.Background.G) / 2), (byte)((foreground.B + ColorTheme.Background.B) / 2));
        return snapshot with
        {
            Lines = _foldMap.Apply(snapshot.Lines, fold => CreateFoldSummaryLine(fold, dim, ColorTheme.Background))
        };
    }

    // ASCII only, so its cell count is its length.
    internal static string FormatFoldSummary(int lineCount) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"  [+] {lineCount:N0} lines folded (click to unfold)");

    private static AnsiTerminalBuffer.TerminalRenderLineSnapshot CreateFoldSummaryLine(TerminalFold fold, Color foreground, Color background)
    {
        string text = FormatFoldSummary(fold.LineCount);
        int cells = text.Length;
        return new AnsiTerminalBuffer.TerminalRenderLineSnapshot(
            cells,
            [
                new AnsiTerminalBuffer.TerminalRenderSegmentSnapshot(
                    text,
                    cells,
                    foreground,
                    background,
                    Bold: false,
                    Italic: true,
                    UnderlineStyle.None,
                    UnderlineColor: null,
                    Strikethrough: false,
                    Overline: false,
                    Hyperlink: null)
            ]);
    }

    /// <summary>The hidden output behind a fold's summary line, for copying; null for other lines.</summary>
    private string? ExpandFoldSummaryLine(int displayLine)
    {
        if (_foldMap.IsEmpty)
        {
            return null;
        }

        _foldMap.ToBuffer(displayLine, out TerminalFold? summary);
        // コピーモードの間は折りたたみの表も凍っているので、その後に頭から捨てられた行のぶんを引く。
        int removed = IsCopyModeActive ? (int)(_terminalBuffer.RemovedHeadLineCount - _copyModeRemovedLines) : 0;
        return summary is { } fold && fold.Start >= removed
            ? _terminalBuffer.GetPlainTextForAbsoluteLineRange(fold.Start - removed, fold.End - removed)
            : null;
    }

    /// <summary>
    /// Opens every fold whose hidden output matches the find query, so a search never silently
    /// misses text the user folded away. Returns whether anything was opened (the surface was then
    /// re-rendered, so its matches include the opened lines).
    /// </summary>
    private bool UnfoldFoldsMatchingFind()
    {
        if (_foldMap.IsEmpty || string.IsNullOrEmpty(_findState.Query))
        {
            return false;
        }

        int[] opened = _foldMap.Folds.Where(HidesMatch).Select(fold => fold.Start).ToArray();
        if (opened.Length == 0)
        {
            return false;
        }

        UnfoldAtBufferLines(opened);
        PerformDocumentRender();
        return true;

        bool HidesMatch(TerminalFold fold)
        {
            string hidden = _terminalBuffer.GetPlainTextForAbsoluteLineRange(fold.Start, fold.End);
            try
            {
                return _findState.Pattern?.IsMatch(hidden) ?? hidden.Contains(_findState.Query, _findState.Comparison);
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                return false;
            }
        }
    }

    /// <summary>Display line (what the surface shows) → buffer line.</summary>
    private int DisplayToBufferLine(int displayLine) => _foldMap.ToBuffer(displayLine);

    /// <summary>Buffer line → display line.</summary>
    private int BufferToDisplayLine(int bufferLine) => _foldMap.ToDisplay(bufferLine);

    /// <summary>A left click on a fold's summary line expands it. Returns whether the click was taken.</summary>
    private bool TryUnfoldAtPoint(MouseButtonEventArgs e)
    {
        if (_foldMap.IsEmpty ||
            e.ChangedButton != MouseButton.Left ||
            !TerminalOutput.TryGetTextPositionFromPoint(e.GetPosition(TerminalOutput), out int displayLine, out _))
        {
            return false;
        }

        _foldMap.ToBuffer(displayLine, out TerminalFold? summary);
        if (summary is not { } fold)
        {
            return false;
        }

        Unfold(fold);
        e.Handled = true;
        return true;
    }

    /// <summary>Sets up the Fold / Unfold menu items for a right click at <paramref name="point"/>.</summary>
    private bool PrepareFoldMenuItems(Point point)
    {
        _contextMenuFoldLine = null;
        _contextMenuUnfold = null;
        if (TerminalOutput.TryGetTextPositionFromPoint(point, out int displayLine, out _))
        {
            int bufferLine = _foldMap.ToBuffer(displayLine, out TerminalFold? summary);
            if (summary is { } fold)
            {
                _contextMenuUnfold = fold;
            }
            else if (ResolveFoldRange(bufferLine) is not null)
            {
                _contextMenuFoldLine = bufferLine;
            }
        }

        FoldCommandOutputMenuItem.Visibility = VisibleIf(_contextMenuFoldLine is not null);
        UnfoldMenuItem.Visibility = VisibleIf(_contextMenuUnfold is not null);
        UnfoldAllMenuItem.Visibility = VisibleIf(_foldMarks.Count > 0);
        return _contextMenuFoldLine is not null || _contextMenuUnfold is not null || _foldMarks.Count > 0;
    }

    private void FoldCommandOutputMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_contextMenuFoldLine is { } line)
        {
            FoldCommandOutputAt(line);
        }

        FocusTerminal();
    }

    private void UnfoldMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_contextMenuUnfold is { } fold)
        {
            Unfold(fold);
        }

        FocusTerminal();
    }

    private void UnfoldAllMenuItem_Click(object sender, RoutedEventArgs e)
    {
        UnfoldAll();
        FocusTerminal();
    }

    /// <summary>The current display/buffer mapping; test seam.</summary>
    internal TerminalFoldMap FoldMapForTests => _foldMap;

    /// <summary>Runs the find step that opens folds hiding a match for <paramref name="query"/>; test seam.</summary>
    internal bool UnfoldFoldsMatchingFindForTests(string query, bool useRegex = false)
    {
        _findState.UpdateCriteria(query, caseSensitive: false, useRegex);
        return UnfoldFoldsMatchingFind();
    }

    /// <summary>The selection text over a display range, as a plain-text copy would produce it; test seam.</summary>
    internal string CopyTextForTests(int startDisplayLine, int endDisplayLine)
    {
        CurrentSurface.SelectLinesForTests(startDisplayLine, endDisplayLine);
        return TerminalOutput.GetSelectedText();
    }

    /// <summary>Renders the buffer into the surface now, folds applied; test seam.</summary>
    internal void RenderForTests()
    {
        // The view under test is not on screen; render it anyway, as an on-screen view would.
        _renderHiddenForTests = true;
        try
        {
            PerformDocumentRender();
        }
        finally
        {
            _renderHiddenForTests = false;
        }
    }

    /// <summary>Rebuilds the fold map as a render would; test seam.</summary>
    internal void RefreshFoldsForTests() =>
        _ = ApplyFolds(_terminalBuffer.CreateRenderSnapshot(showCursor: false));
}
