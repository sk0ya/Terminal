namespace Terminal.Buffer;

/// <summary>
/// もう書き換わらない行（スクロールバック）のマスを、1 本のバイト列に縮めて持つ。マスのままだと 120 桁で 1.4KB、
/// 画面を映さずに 1 万行を抱え続ける常駐ホストでは 1 本 16MB になるが、中身は 100 バイトほどの文字しかない。
/// <para>
/// 形（数はすべて可変長）：桁数、書かれている桁数（その後ろは既定の空白）、続けて「同じ書式・同じリンクの並び」ごとに
/// 長さ×2＋全角の印、詰めた書式、リンクの番号、文字の番号の列。全角の印が付いた並びは 1 項目が 2 マス
/// （文字と、その続きのマス）で、続きのマスは書かない。
/// </para>
/// </summary>
internal static class TerminalPackedCells
{
    private const int MaxVarintBytes = 5;

    [ThreadStatic] private static byte[]? t_buffer;

    public static byte[] Pack(ReadOnlySpan<TerminalCell> cells)
    {
        TerminalCell blank = TerminalCell.CreateBlank(TerminalStyle.Default);
        int used = cells.Length;
        while (used > 0 && cells[used - 1] == blank)
        {
            used--;
        }

        // 1 マスごとに並びが切れても収まる大きさ（並びの頭 3 つ＋文字 1 つ）。
        int worst = (2 + (used * 4)) * MaxVarintBytes;
        byte[] buffer = t_buffer is { } kept && kept.Length >= worst ? kept : t_buffer = new byte[worst];
        int position = 0;
        Write(buffer, ref position, (uint)cells.Length);
        Write(buffer, ref position, (uint)used);
        int column = 0;
        while (column < used)
        {
            TerminalCell first = cells[column];
            bool wide = IsWidePair(cells, column, used);
            int step = wide ? 2 : 1;
            int end = column + step;
            while (end < used && cells[end].Packed == first.Packed && cells[end].HyperlinkNumber == first.HyperlinkNumber &&
                IsWidePair(cells, end, used) == wide)
            {
                end += step;
            }

            Write(buffer, ref position, ((uint)((end - column) / step) << 1) | (wide ? 1u : 0u));
            Write(buffer, ref position, (uint)first.Packed);
            Write(buffer, ref position, (uint)first.HyperlinkNumber);
            for (; column < end; column += step)
            {
                Write(buffer, ref position, (uint)cells[column].TextId);
            }
        }

        return buffer.AsSpan(0, position).ToArray();
    }

    public static TerminalCell[] Unpack(byte[] packed)
    {
        int position = 0;
        var cells = new TerminalCell[(int)Read(packed, ref position)];
        int used = (int)Read(packed, ref position);
        int column = 0;
        while (column < used)
        {
            uint head = Read(packed, ref position);
            int style = (int)Read(packed, ref position);
            int link = (int)Read(packed, ref position);
            bool wide = (head & 1) != 0;
            for (uint remaining = head >> 1; remaining > 0; remaining--)
            {
                var cell = TerminalCell.FromNumbers((int)Read(packed, ref position), link, style);
                cells[column++] = cell;
                if (wide)
                {
                    cells[column++] = cell.ContinuationOf();
                }
            }
        }

        cells.AsSpan(used).Fill(TerminalCell.CreateBlank(TerminalStyle.Default));
        return cells;
    }

    public static int ColumnsOf(byte[] packed)
    {
        int position = 0;
        return (int)Read(packed, ref position);
    }

    /// <summary>リンクの番号だけを拾う（行を元に戻さない）。</summary>
    public static void CollectHyperlinkNumbers(byte[] packed, HashSet<int> numbers)
    {
        int position = 0;
        Read(packed, ref position);
        int used = (int)Read(packed, ref position);
        int column = 0;
        while (column < used)
        {
            uint head = Read(packed, ref position);
            Read(packed, ref position);
            int link = (int)Read(packed, ref position);
            if (link != 0)
            {
                numbers.Add(link);
            }

            int count = (int)(head >> 1);
            column += (head & 1) != 0 ? count * 2 : count;
            for (; count > 0; count--)
            {
                Read(packed, ref position);
            }
        }
    }

    private static bool IsWidePair(ReadOnlySpan<TerminalCell> cells, int column, int used)
    {
        TerminalCell cell = cells[column];
        return cell.Width == 2 && !cell.IsContinuation && column + 1 < used && cells[column + 1] == cell.ContinuationOf();
    }

    private static void Write(byte[] buffer, ref int position, uint value)
    {
        while (value >= 0x80)
        {
            buffer[position++] = (byte)(value | 0x80);
            value >>= 7;
        }

        buffer[position++] = (byte)value;
    }

    private static uint Read(byte[] buffer, ref int position)
    {
        uint value = 0;
        int shift = 0;
        while (true)
        {
            byte next = buffer[position++];
            value |= (uint)(next & 0x7F) << shift;
            if (next < 0x80)
            {
                return value;
            }

            shift += 7;
        }
    }
}
