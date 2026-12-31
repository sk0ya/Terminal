using System.Text;
using System.Windows.Media;

namespace Terminal.Buffer;

internal static class TerminalLineSnapshotBuilder
{
    [ThreadStatic] private static StringBuilder? t_text;
    [ThreadStatic] private static List<AnsiTerminalBuffer.TerminalRenderSegmentSnapshot>? t_segments;

    public static string ExtractPlainText(TerminalLine line)
    {
        ReadOnlySpan<TerminalCell> cells = line.ReadCells();
        var builder = new StringBuilder(cells.Length);
        foreach (ref readonly TerminalCell cell in cells)
        {
            if (!cell.IsContinuation)
            {
                builder.Append(cell.IsImagePlaceholder ? " " : cell.Text);
            }
        }

        return builder.ToString();
    }

    public static AnsiTerminalBuffer.TerminalRenderLineSnapshot CreateSnapshot(
        TerminalLine line,
        int cursorColumn,
        bool showCursor,
        bool screenReverse,
        Color defaultForeground,
        Color defaultBackground,
        Color cursorAccent,
        Func<KittyPlaceholder.Position, TerminalImage?>? resolvePlaceholder = null)
    {
        int visibleLength = FindVisibleLength(line, cursorColumn);
        if (visibleLength == 0)
        {
            return new AnsiTerminalBuffer.TerminalRenderLineSnapshot(
                0,
                [],
                line.LineSize,
                line.HasImages ? line.Images.ToArray() : []);
        }

        // スナップショットは折り返し直しのたびにスクロールバックの行数ぶん作るので、作業用の入れ物は使い回す。
        StringBuilder text = t_text ??= new StringBuilder(256);
        List<AnsiTerminalBuffer.TerminalRenderSegmentSnapshot> segments = t_segments ??= new(16);
        text.Clear();
        segments.Clear();
        ResolvedStyle? currentStyle = null;
        int currentSegmentCellLength = 0;
        List<TerminalImage>? tiles = null;
        KittyPlaceholder.Position? left = null;
        for (int column = 0; column < visibleLength; column++)
        {
            TerminalCell cell = line.Cells[column];
            if (cell.IsContinuation)
            {
                continue;
            }

            bool isCursor = showCursor && cursorColumn == column;
            ResolvedStyle style = ResolveStyle(
                cell.Style,
                cell.Hyperlink,
                isCursor,
                screenReverse,
                defaultForeground,
                defaultBackground,
                cursorAccent);
            if (currentStyle is null || currentStyle.Value != style)
            {
                FlushSegment(segments, text, currentStyle, ref currentSegmentCellLength);
                currentStyle = style;
            }

            if (cell.IsImagePlaceholder)
            {
                KittyPlaceholder.Position position = KittyPlaceholder.Read(cell.Text, cell.Style, left);
                left = position;
                if (resolvePlaceholder?.Invoke(position) is { } image)
                {
                    AddTile(tiles ??= [], image with { Column = column });
                }

                text.Append(' ');
            }
            else
            {
                left = null;
                text.Append(cell.Text);
            }

            currentSegmentCellLength += Math.Max(1, cell.Width);
        }

        FlushSegment(segments, text, currentStyle, ref currentSegmentCellLength);
        return new AnsiTerminalBuffer.TerminalRenderLineSnapshot(
            visibleLength,
            segments.ToArray(),
            line.LineSize,
            tiles is null ? (line.HasImages ? line.Images.ToArray() : []) : [.. line.Images, .. tiles]);
    }

    /// <summary>左の目印の続きなら 1 枚の横長の切れ端にまとめる（マスごとに描かない）。</summary>
    private static void AddTile(List<TerminalImage> tiles, TerminalImage image)
    {
        if (tiles.Count > 0 && tiles[^1] is { Tile: { } last, WidthCells: { } width } previous &&
            image.Tile is { } tile &&
            ReferenceEquals(previous.Data, image.Data) &&
            previous.Column + width == image.Column &&
            last with { Column = last.Column + width } == tile)
        {
            tiles[^1] = previous with { WidthCells = width + 1 };
            return;
        }

        tiles.Add(image);
    }

    internal static int FindVisibleLength(TerminalLine line, int cursorColumn)
    {
        for (int column = line.Cells.Length - 1; column >= 0; column--)
        {
            ref readonly TerminalCell cell = ref line.Cells[column];
            if (column == cursorColumn ||
                cell.IsContinuation ||
                cell.TextId != TerminalCellText.SpaceId ||
                cell.StyleId != 0 ||
                cell.HyperlinkNumber != 0)
            {
                return column + 1;
            }
        }

        return cursorColumn >= 0 ? cursorColumn + 1 : 0;
    }

    private static void FlushSegment(
        List<AnsiTerminalBuffer.TerminalRenderSegmentSnapshot> segments,
        StringBuilder text,
        ResolvedStyle? style,
        ref int cellLength)
    {
        if (text.Length == 0 || style is null)
        {
            return;
        }

        segments.Add(new AnsiTerminalBuffer.TerminalRenderSegmentSnapshot(
            text.ToString(),
            cellLength,
            style.Value.Foreground,
            style.Value.Background,
            style.Value.Bold,
            style.Value.Italic,
            style.Value.UnderlineStyle,
            style.Value.UnderlineColor,
            style.Value.Strikethrough,
            style.Value.Overline,
            style.Value.Hyperlink,
            style.Value.Blink));
        text.Clear();
        cellLength = 0;
    }

    private static ResolvedStyle ResolveStyle(
        TerminalStyle style,
        TerminalHyperlink? hyperlink,
        bool isCursor,
        bool screenReverse,
        Color defaultForeground,
        Color defaultBackground,
        Color cursorAccent)
    {
        Color foreground = style.Foreground ?? defaultForeground;
        Color background = style.Background ?? defaultBackground;

        if (style.Inverse)
        {
            (foreground, background) = (background, foreground);
        }

        if (style.Dim)
        {
            foreground = DimColor(foreground);
        }

        if (style.Invisible && !isCursor)
        {
            foreground = background;
        }

        if (isCursor)
        {
            (foreground, background) = (background, foreground);
            if (foreground == background)
            {
                background = cursorAccent;
                foreground = defaultBackground;
            }
        }

        if (screenReverse)
        {
            (foreground, background) = (background, foreground);
        }

        return new ResolvedStyle(
            foreground,
            background,
            style.Bold,
            style.Italic,
            style.UnderlineStyle,
            style.UnderlineColor,
            style.Strikethrough,
            style.Overline,
            hyperlink,
            style.Blink);
    }

    private static Color DimColor(Color color) =>
        Color.FromRgb(
            (byte)Math.Round(color.R * 0.55),
            (byte)Math.Round(color.G * 0.55),
            (byte)Math.Round(color.B * 0.55));

    private readonly record struct ResolvedStyle(
        Color Foreground,
        Color Background,
        bool Bold,
        bool Italic,
        UnderlineStyle UnderlineStyle,
        Color? UnderlineColor,
        bool Strikethrough,
        bool Overline,
        TerminalHyperlink? Hyperlink,
        bool Blink);
}
