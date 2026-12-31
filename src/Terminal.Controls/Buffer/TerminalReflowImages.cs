namespace Terminal.Buffer;

/// <summary>
/// Moves cell-anchored images across a reflow. An image belongs to the cell it was placed at, so a
/// resize has to carry it to whichever target row and column that cell lands on - including images
/// anchored on the continuation rows of a wrapped logical line, which are not part of the first row.
/// </summary>
internal static class TerminalReflowImages
{
    /// <summary>
    /// Appends <paramref name="line"/>'s images to <paramref name="images"/>, rebasing each anchor
    /// column onto <paramref name="lineStartOffset"/>, the line's offset within its logical line.
    /// </summary>
    public static void Collect(
        TerminalLine line,
        int lineStartOffset,
        List<(int Offset, TerminalImage Image)> images)
    {
        if (!line.HasImages)
        {
            return;
        }

        foreach (TerminalImage image in line.Images)
        {
            int column = Math.Clamp(image.Column, 0, Math.Max(0, line.Cells.Length - 1));
            images.Add((lineStartOffset + column, image));
        }
    }

    /// <summary>
    /// Moves every collected image whose anchor falls in [<paramref name="startOffset"/>,
    /// <paramref name="endOffset"/>) onto <paramref name="line"/>, removing it from the pending list.
    /// </summary>
    public static void Place(
        TerminalLine line,
        List<(int Offset, TerminalImage Image)> images,
        int startOffset,
        int endOffset,
        int targetColumns)
    {
        int keep = 0;
        for (int index = 0; index < images.Count; index++)
        {
            (int offset, TerminalImage image) = images[index];
            if (offset >= startOffset && offset < endOffset)
            {
                line.Images.Add(image with { Column = ClampColumn(offset - startOffset, targetColumns) });
                continue;
            }

            images[keep++] = images[index];
        }

        images.RemoveRange(keep, images.Count - keep);
    }

    /// <summary>Drains whatever is left onto <paramref name="line"/> at a clamped column.</summary>
    public static void PlaceRemaining(
        TerminalLine line,
        List<(int Offset, TerminalImage Image)> images,
        int fallbackColumn,
        int targetColumns)
    {
        foreach ((int _, TerminalImage image) in images)
        {
            line.Images.Add(image with { Column = ClampColumn(fallbackColumn, targetColumns) });
        }

        images.Clear();
    }

    /// <summary>Copies images for a plain (non-reflowing) resize, clamping anchors to the new width.</summary>
    public static void CopyClamped(TerminalLine source, TerminalLine target, int targetColumns)
    {
        if (!source.HasImages)
        {
            return;
        }

        foreach (TerminalImage image in source.Images)
        {
            target.Images.Add(image with { Column = ClampColumn(image.Column, targetColumns) });
        }
    }

    private static int ClampColumn(int column, int targetColumns) =>
        Math.Clamp(column, 0, Math.Max(0, targetColumns - 1));
}
