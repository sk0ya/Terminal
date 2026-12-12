namespace Terminal.Buffer;

internal static class TerminalReflowCalculator
{
    /// <summary>論理行（折り返しでつながった行）のうち、最初に時刻を持っている行の時刻。無ければ 0。</summary>
    internal static long FirstWrittenAt(IReadOnlyList<TerminalLine> source, int start, int end)
    {
        for (int row = start; row <= end && row < source.Count; row++)
        {
            if (source[row].WrittenAtUtcTicks != 0)
            {
                return source[row].WrittenAtUtcTicks;
            }
        }

        return 0;
    }

    public static List<TerminalLine> ReflowLines(
        List<TerminalLine> source,
        int targetColumns,
        int cursorSourceRow,
        int cursorSourceColumn,
        out int cursorTargetRow,
        out int cursorTargetColumn,
        int savedCursorSourceRow,
        int savedCursorSourceColumn,
        out int savedCursorTargetRow,
        out int savedCursorTargetColumn)
    {
        return ReflowLinesWithWrapState(
            source,
            targetColumns,
            cursorSourceRow,
            cursorSourceColumn,
            out cursorTargetRow,
            out cursorTargetColumn,
            savedCursorSourceRow,
            savedCursorSourceColumn,
            out savedCursorTargetRow,
            out savedCursorTargetColumn,
            out _,
            out _);
    }

    public static List<TerminalLine> ReflowLinesWithWrapState(
        List<TerminalLine> source,
        int targetColumns,
        int cursorSourceRow,
        int cursorSourceColumn,
        out int cursorTargetRow,
        out int cursorTargetColumn,
        int savedCursorSourceRow,
        int savedCursorSourceColumn,
        out int savedCursorTargetRow,
        out int savedCursorTargetColumn,
        out bool cursorTargetWrapPending,
        out bool savedCursorTargetWrapPending,
        List<int>? origins = null,
        bool keepWidthOfUnchangedLines = false)
    {
        // 幅を変えるたび（ウィンドウやペインの縁を引きずる間は毎フレーム）スクロールバックの全行を通るので、
        // 論理行ごとの作業用リストは使い回す。1 万行で 1 回 100ms を超え、描画が引きずりに 1 拍遅れていた。
        var result = new List<TerminalLine>(source.Count);
        cursorTargetRow = cursorTargetColumn = savedCursorTargetRow = savedCursorTargetColumn = 0;
        cursorTargetWrapPending = savedCursorTargetWrapPending = false;
        var cells = new List<TerminalCell>(targetColumns * 2);
        var images = new List<(int Offset, TerminalImage Image)>();
        origins?.Clear();
        int sourceRow = 0;
        while (sourceRow < source.Count)
        {
            int logicalStart = sourceRow;
            if (TryCarryVerbatim(source[sourceRow], targetColumns, keepWidthOfUnchangedLines, out TerminalLine? carried))
            {
                // 1 行で完結し、新しい幅にそのまま収まる行（大半の行）は中身が変わらない。同じ幅なら行そのものを、
                // 幅が違えば中身を写しただけの行を置き、呼び出し側が描画用のスナップショットも使い回せるよう元の行を伝える。
                result.Add(carried);
                origins?.Add(sourceRow);
                if (cursorSourceRow == sourceRow)
                {
                    TerminalReflowPositionMapper.Map(source, sourceRow, sourceRow, cursorSourceRow, cursorSourceColumn,
                        targetColumns, result.Count - 1, 1, out cursorTargetRow, out cursorTargetColumn,
                        out cursorTargetWrapPending);
                }

                if (savedCursorSourceRow == sourceRow)
                {
                    TerminalReflowPositionMapper.Map(source, sourceRow, sourceRow, savedCursorSourceRow, savedCursorSourceColumn,
                        targetColumns, result.Count - 1, 1, out savedCursorTargetRow, out savedCursorTargetColumn,
                        out savedCursorTargetWrapPending);
                }

                sourceRow++;
                continue;
            }

            cells.Clear();
            images.Clear();
            do
            {
                TerminalLine line = source[sourceRow];
                bool continues = ContinuesOnNextRow(line);
                int length = ContinuedLength(line, continues);
                // Anchor each image at its offset from the start of the logical line, so it can be
                // remapped onto whichever target row that cell ends up on.
                TerminalReflowImages.Collect(line, cells.Count, images);
                cells.AddRange(new ReadOnlySpan<TerminalCell>(line.Cells, 0, length));

                sourceRow++;
                if (!continues)
                {
                    break;
                }
            }
            while (sourceRow < source.Count);

            int logicalEnd = sourceRow - 1;
            int outputStart = result.Count;
            TerminalLineSize lineSize = source[logicalStart].LineSize;
            long writtenAt = FirstWrittenAt(source, logicalStart, logicalEnd);
            if (cells.Count == 0)
            {
                var line = new TerminalLine(targetColumns, TerminalStyle.Default) { LineSize = lineSize, WrittenAtUtcTicks = writtenAt };
                TerminalReflowImages.PlaceRemaining(line, images, 0, targetColumns);
                result.Add(line);
            }
            else
            {
                int offset = 0;
                while (offset < cells.Count)
                {
                    var line = new TerminalLine(targetColumns, TerminalStyle.Default) { LineSize = lineSize, WrittenAtUtcTicks = writtenAt };
                    int lineStartOffset = offset;
                    int column = 0;
                    while (offset < cells.Count && column < targetColumns)
                    {
                        TerminalCell cell = cells[offset];
                        int width = cell.IsContinuation ? 1 : Math.Max(1, cell.Width);
                        if (!cell.IsContinuation && width == 2 && column == targetColumns - 1)
                        {
                            break;
                        }

                        line.Cells[column++] = cell;
                        offset++;
                        if (width == 2 && offset < cells.Count && cells[offset].IsContinuation)
                        {
                            line.Cells[column++] = cells[offset++];
                        }
                    }

                    if (offset < cells.Count)
                    {
                        // 全角の文字が右端に入らずに切った行は、右端の桁が詰め物。
                        if (column < targetColumns)
                        {
                            line.MarkWrappedWithPadding();
                        }
                        else
                        {
                            line.MarkWrappedByReflow();
                        }
                    }
                    TerminalReflowImages.Place(line, images, lineStartOffset, offset, targetColumns);
                    if (!line.IsWrapped)
                    {
                        // Images anchored past the last occupied cell have no target column of their
                        // own; keep them on the closing row rather than dropping them.
                        TerminalReflowImages.PlaceRemaining(line, images, offset - lineStartOffset, targetColumns);
                    }

                    result.Add(line);
                }
            }

            if (origins is not null)
            {
                for (int row = outputStart; row < result.Count; row++)
                {
                    origins.Add(-1);
                }
            }

            // 位置の写し先を求めるのは、その位置を含む論理行だけでよい（他の行の答えは使わない）。
            if (cursorSourceRow >= logicalStart && cursorSourceRow <= logicalEnd)
            {
                TerminalReflowPositionMapper.Map(source, logicalStart, logicalEnd, cursorSourceRow, cursorSourceColumn,
                    targetColumns, outputStart, result.Count - outputStart, out cursorTargetRow, out cursorTargetColumn,
                    out cursorTargetWrapPending);
            }

            if (savedCursorSourceRow >= logicalStart && savedCursorSourceRow <= logicalEnd)
            {
                TerminalReflowPositionMapper.Map(source, logicalStart, logicalEnd, savedCursorSourceRow, savedCursorSourceColumn,
                    targetColumns, outputStart, result.Count - outputStart, out savedCursorTargetRow, out savedCursorTargetColumn,
                    out savedCursorTargetWrapPending);
            }
        }

        return result;

    }

    /// <summary>
    /// 折り返しの続きを持たず、画像も無く、中身が新しい幅に収まる行を、一般の手順と同じ結果になる形で運ぶ。
    /// 行末の後ろが既定の空白だけなら行そのものを返す（一般の手順でも同じ中身の行ができる）。幅の違う行を
    /// そのまま返すのは <paramref name="keepWidth"/> のときだけ：スクロールバックの行は桁で書き込まれず、
    /// 読む側は行の長さで止まるので、新しい幅の配列を作り直さなくてよい（画面に入る行は呼び出し側が揃える）。
    /// </summary>
    private static bool TryCarryVerbatim(TerminalLine line, int targetColumns, bool keepWidth, out TerminalLine carried)
    {
        carried = line;
        if (ContinuesOnNextRow(line) || line.Images.Count > 0)
        {
            return false;
        }

        int length = FindLastOccupiedColumn(line) + 1;
        if (length > targetColumns)
        {
            return false;
        }

        // 新しい右端の桁に全角の頭が来ると一般の手順はそこで折り返すので、その形は一般の手順に任せる。
        if (length == targetColumns)
        {
            TerminalCell edge = line.Cells[targetColumns - 1];
            if (!edge.IsContinuation && edge.Width == 2)
            {
                return false;
            }
        }

        long writtenAt = line.WrittenAtUtcTicks;
        if (!line.IsWrapped && (keepWidth || line.Cells.Length == targetColumns) && TailIsDefaultBlank(line, length))
        {
            return true;
        }

        carried = new TerminalLine(targetColumns, TerminalStyle.Default) { LineSize = line.LineSize, WrittenAtUtcTicks = writtenAt };
        Array.Copy(line.Cells, carried.Cells, length);
        return true;
    }

    private static bool TailIsDefaultBlank(TerminalLine line, int from)
    {
        TerminalCell blank = TerminalCell.CreateBlank(TerminalStyle.Default);
        for (int column = from; column < line.Cells.Length; column++)
        {
            if (line.Cells[column] != blank)
            {
                return false;
            }
        }

        return true;
    }

    public static List<TerminalLine> ResizeScreenBuffer(
        List<TerminalLine> sourceScreen,
        int sourceRows,
        int sourceColumns,
        int targetRows,
        int targetColumns,
        bool preserveBottomRows)
    {
        var resizedScreen = CreateScreen(targetRows, targetColumns);
        int copyRows = Math.Min(sourceRows, targetRows);
        int copyColumns = Math.Min(sourceColumns, targetColumns);
        int sourceStartRow = preserveBottomRows && targetRows < sourceRows
            ? sourceRows - targetRows
            : 0;
        int targetStartRow = preserveBottomRows && targetRows > sourceRows
            ? targetRows - sourceRows
            : 0;

        for (int row = 0; row < copyRows; row++)
        {
            TerminalLine source = sourceScreen[sourceStartRow + row];
            TerminalLine target = resizedScreen[targetStartRow + row];
            Array.Copy(source.Cells, 0, target.Cells, 0, copyColumns);
            target.LineSize = source.LineSize;
            TerminalReflowImages.CopyClamped(source, target, targetColumns);
            SanitizeRightEdge(source, target, copyColumns, sourceColumns);
        }

        return resizedScreen;
    }

    private static void SanitizeRightEdge(TerminalLine source, TerminalLine target, int copiedColumns, int sourceColumns)
    {
        if (copiedColumns <= 0 || copiedColumns >= sourceColumns)
        {
            return;
        }

        if (source.Cells[copiedColumns].IsContinuation)
        {
            int lastCopiedColumn = copiedColumns - 1;
            target.Cells[lastCopiedColumn] = TerminalCell.CreateBlank(TerminalStyle.Default);
        }
    }

    private static List<TerminalLine> CreateScreen(int rows, int columns)
    {
        var screen = new List<TerminalLine>(rows);
        for (int row = 0; row < rows; row++)
        {
            screen.Add(new TerminalLine(columns, TerminalStyle.Default));
        }

        return screen;
    }

    /// <summary>
    /// この行が次の行へ文字として続いているか。折り返しの印があっても、行末が既定の空白なら続いていないと見る。
    /// PSReadLine は入力候補（灰色の文字）を空白で上書きして消し、その空白が行末を越えると端末は折り返しの印を
    /// 付ける。次の行はその後に位置指定や改行で別の行として書かれるが、印は残るので、幅を変えて折り返し直すと
    /// 「入力 + 空白 + 次の行の出力やプロンプト」が 1 行につながってしまう。本当の文章が行末の空白でちょうど
    /// 折り返していた場合は、そこで改行される（つながりを 1 か所失うだけで、文字は消えない）。
    /// </summary>
    /// <summary>折り返し直しで運ぶ桁数。続く行は右端まで（詰め物の桁は除く）、続かない行は最後の文字まで。</summary>
    internal static int ContinuedLength(TerminalLine line, bool continues) => continues
        ? line.Cells.Length - (line.IsPaddedAtEnd && line.Cells.Length > 0 ? 1 : 0)
        : FindLastOccupiedColumn(line) + 1;

    internal static bool ContinuesOnNextRow(TerminalLine line)
    {
        if (!line.IsWrapped || line.Cells.Length == 0 || line.IsWrapCertain)
        {
            return line.IsWrapped;
        }

        TerminalCell last = line.Cells[^1];
        bool blank = !last.IsContinuation && (string.IsNullOrEmpty(last.Text) || last.Text == " ") &&
            last.Style == TerminalStyle.Default && last.Hyperlink is null;
        return !blank;
    }

    internal static int FindLastOccupiedColumn(TerminalLine line)
    {
        for (int column = line.Cells.Length - 1; column >= 0; column--)
        {
            if (!string.IsNullOrEmpty(line.Cells[column].Text) && line.Cells[column].Text != " ")
            {
                return column;
            }
        }

        return -1;
    }
}
