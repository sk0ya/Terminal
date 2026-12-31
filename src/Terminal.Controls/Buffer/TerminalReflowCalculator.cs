namespace Terminal.Buffer;

/// <summary>A cell on the grid, and whether a character written there left the wrap to the next row pending.</summary>
internal readonly record struct TerminalGridPosition(int Row, int Column, bool WrapPending);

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

    /// <summary>
    /// 幅 <paramref name="targetColumns"/> に折り返し直す。<paramref name="positions"/>（カーソルなど）の写し先を
    /// <paramref name="mapped"/> に返す。
    /// </summary>
    public static List<TerminalLine> ReflowLines(
        List<TerminalLine> source,
        int targetColumns,
        ReadOnlySpan<TerminalGridPosition> positions,
        out TerminalGridPosition[] mapped,
        bool keepWidthOfUnchangedLines = false)
    {
        // 幅を変えるたび（ウィンドウやペインの縁を引きずる間は毎フレーム）スクロールバックの全行を通るので、
        // 論理行ごとの作業用リストは使い回す。1 万行で 1 回 100ms を超え、描画が引きずりに 1 拍遅れていた。
        var result = new List<TerminalLine>(source.Count);
        mapped = new TerminalGridPosition[positions.Length];
        var cells = new List<TerminalCell>(targetColumns * 2);
        var images = new List<(int Offset, TerminalImage Image)>();
        int sourceRow = 0;
        while (sourceRow < source.Count)
        {
            int logicalStart = sourceRow;
            int outputStart = result.Count;
            if (TryCarryVerbatim(source[sourceRow], targetColumns, keepWidthOfUnchangedLines, out TerminalLine? carried))
            {
                // 1 行で完結し、新しい幅にそのまま収まる行（大半の行）は中身が変わらない。同じ幅なら行そのものを、
                // 幅が違えば中身を写しただけの行を置く。
                result.Add(carried);
                sourceRow++;
            }
            else
            {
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

                long writtenAt = FirstWrittenAt(source, logicalStart, sourceRow - 1);
                int offset = 0;
                do
                {
                    var line = new TerminalLine(targetColumns, TerminalStyle.Default)
                    {
                        LineSize = source[logicalStart].LineSize,
                        WrittenAtUtcTicks = writtenAt,
                    };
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
                while (offset < cells.Count);
            }

            for (int index = 0; index < positions.Length; index++)
            {
                // 位置の写し先を求めるのは、その位置を含む論理行だけでよい（他の行の答えは使わない）。
                if (positions[index].Row >= logicalStart && positions[index].Row < sourceRow)
                {
                    mapped[index] = TerminalReflowPositionMapper.Map(
                        source, logicalStart, sourceRow - 1, positions[index], targetColumns, outputStart, result.Count - outputStart);
                }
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
        if (ContinuesOnNextRow(line) || line.HasImages)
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

        if (!line.IsWrapped && (keepWidth || line.Cells.Length == targetColumns) && TailIsDefaultBlank(line, length))
        {
            return true;
        }

        carried = new TerminalLine(targetColumns, TerminalStyle.Default) { LineSize = line.LineSize, WrittenAtUtcTicks = line.WrittenAtUtcTicks };
        Array.Copy(line.Cells, carried.Cells, length);
        return true;
    }

    private static bool TailIsDefaultBlank(TerminalLine line, int from) =>
        !line.Cells.AsSpan(from).ContainsAnyExcept(TerminalCell.CreateBlank(TerminalStyle.Default));

    /// <summary>折り返し直しで運ぶ桁数。続く行は右端まで（詰め物の桁は除く）、続かない行は最後の文字まで。</summary>
    internal static int ContinuedLength(TerminalLine line, bool continues) => continues
        ? line.Columns - (line.IsPaddedAtEnd && line.Columns > 0 ? 1 : 0)
        : FindLastOccupiedColumn(line) + 1;

    /// <summary>
    /// この行が次の行へ文字として続いているか。折り返しの印があっても、行末が既定の空白なら続いていないと見る。
    /// PSReadLine は入力候補（灰色の文字）を空白で上書きして消し、その空白が行末を越えると端末は折り返しの印を
    /// 付ける。次の行はその後に位置指定や改行で別の行として書かれるが、印は残るので、幅を変えて折り返し直すと
    /// 「入力 + 空白 + 次の行の出力やプロンプト」が 1 行につながってしまう。本当の文章が行末の空白でちょうど
    /// 折り返していた場合は、そこで改行される（つながりを 1 か所失うだけで、文字は消えない）。
    /// </summary>
    internal static bool ContinuesOnNextRow(TerminalLine line)
    {
        if (!line.IsWrapped || line.Columns == 0 || line.IsWrapCertain)
        {
            return line.IsWrapped;
        }

        TerminalCell last = line.Cells[^1];
        bool blank = !last.IsContinuation && last.HasBlankText && last.StyleId == 0 && last.HyperlinkNumber == 0;
        return !blank;
    }

    internal static int FindLastOccupiedColumn(TerminalLine line) =>
        Array.FindLastIndex(line.Cells, static cell => !cell.HasBlankText);
}
