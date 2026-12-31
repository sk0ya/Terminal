namespace Terminal.Buffer;

/// <summary>
/// Maps a cursor position inside a logical wrapped line to its position after reflow.
/// This is kept separate from cell copying so position behavior can be tested independently.
/// </summary>
internal static class TerminalReflowPositionMapper
{
    public static TerminalGridPosition Map(
        List<TerminalLine> source,
        int logicalStart,
        int logicalEnd,
        TerminalGridPosition position,
        int targetColumns,
        int outputStart,
        int outputCount)
    {
        var cells = new List<TerminalCell>();
        int positionOffset = Math.Max(0, position.Column);
        for (int row = logicalStart; row <= logicalEnd; row++)
        {
            TerminalLine line = source[row];
            int length = TerminalReflowCalculator.ContinuedLength(line, TerminalReflowCalculator.ContinuesOnNextRow(line));
            positionOffset += row < position.Row ? length : 0;
            cells.AddRange(line.Cells.AsSpan(0, length));
        }

        int rowOffset = 0;
        int column = 0;
        for (int offset = 0; offset < Math.Min(positionOffset, cells.Count); offset++)
        {
            TerminalCell cell = cells[offset];
            if (!cell.IsContinuation && cell.Width == 2 && column == targetColumns - 1)
            {
                rowOffset++;
                column = 0;
            }

            if (++column >= targetColumns)
            {
                rowOffset++;
                column = 0;
            }
        }

        if (positionOffset >= cells.Count && rowOffset >= outputCount)
        {
            return new(outputStart + outputCount - 1, targetColumns - 1, position.WrapPending);
        }

        // 行末の空白は中身として運ばないので、その後ろにある位置（"PS> " の次のカーソル）は運ばなかった桁数を
        // 足して戻す。足さないと空白のぶん左へ寄り、シェルの思うカーソル位置とずれる。
        int beyondContent = Math.Max(0, positionOffset - cells.Count);
        return new(
            outputStart + Math.Min(rowOffset, outputCount - 1),
            Math.Min(column + beyondContent, targetColumns - 1),
            WrapPending: false);
    }
}
