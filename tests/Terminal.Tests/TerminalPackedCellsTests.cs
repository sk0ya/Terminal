using System.Text;
using Terminal.Buffer;

namespace Terminal.Tests;

/// <summary>履歴の行を縮めて持っても（<see cref="TerminalPackedCells"/>）、中身も見え方も変わらないこと。</summary>
public sealed class TerminalPackedCellsTests
{
    private const string Link = "\u001b]8;;https://example.com/a\u0007リンク link\u001b]8;;\u0007";

    /// <summary>書式・全角・絵文字・リンク・折り返し・色付きの空白・時々の全消去を混ぜた出力。</summary>
    private static string RandomOutput(int seed, int lines)
    {
        var random = new Random(seed);
        string[] pieces =
        [
            "plain text ", "日本語の文章", "ツール呼び出し ", "👩‍💻", "e\u0301", "   ", "\u001b[31m", "\u001b[1;44m", "\u001b[0m",
            "\u001b[38;2;10;200;30m", Link, "\u001b[K", "\t", "\u001b[4:3m", "|",
        ];
        var output = new StringBuilder();
        for (int line = 0; line < lines; line++)
        {
            for (int count = random.Next(14); count > 0; count--)
            {
                output.Append(pieces[random.Next(pieces.Length)]);
            }

            output.Append("\r\n");
        }

        return output.ToString();
    }

    [Theory]
    [InlineData(1, 40)]
    [InlineData(2, 81)]
    [InlineData(3, 7)]
    public void PackedLineComesBackCellForCell(int seed, short columns)
    {
        var buffer = new AnsiTerminalBuffer(columns, 6);
        buffer.Process(RandomOutput(seed, 300));
        TerminalLine[] lines = buffer.AllLinesForTests.ToArray();
        foreach (TerminalLine line in lines)
        {
            TerminalCell[] before = line.Cells.ToArray();
            var linksBefore = new HashSet<int>();
            line.CollectHyperlinkNumbers(linksBefore);

            line.Pack();

            var linksPacked = new HashSet<int>();
            line.CollectHyperlinkNumbers(linksPacked);
            Assert.True(linksBefore.SetEquals(linksPacked));
            Assert.Equal(before.Length, line.Columns);
            Assert.Equal(before, line.ReadCells().ToArray());
            Assert.True(line.IsPacked, "読むだけでは元に戻さない");
            Assert.Equal(before, line.Cells);
            Assert.False(line.IsPacked);
        }
    }

    [Fact]
    public void WritingToAPackedLineSticks()
    {
        var line = new TerminalLine(10, TerminalStyle.Default);
        line.Pack();
        var cell = new TerminalCell("x", TerminalStyle.Default, null, IsContinuation: false, Width: 1);

        line.Cells[3] = cell;

        Assert.Equal(cell, line.ReadCells()[3]);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    public void HeadlessTerminalMatchesTheUnpackedBuffer(int seed)
    {
        // 縮める側（HeadlessTerminal）と縮めない側を同じ操作で動かし、幅替え・代替画面・履歴の追い出しを挟んで比べる。
        var headless = new HeadlessTerminal(60, 10, scrollbackLimit: 700);
        var plain = new AnsiTerminalBuffer(60, 10, 700);
        var random = new Random(seed);
        for (int step = 0; step < 12; step++)
        {
            string output = RandomOutput((seed * 100) + step, 150);
            if (random.Next(4) == 0)
            {
                output = "\u001b[?1049h" + output + "\u001b[?1049l";
            }

            headless.Process(output);
            plain.Process(output);
            if (random.Next(2) == 0)
            {
                short columns = (short)random.Next(20, 100);
                short rows = (short)random.Next(5, 30);
                headless.Resize(columns, rows);
                plain.Resize(columns, rows, deferHistoryReflow: true);
            }

            if (random.Next(3) == 0)
            {
                plain.CompleteHistoryReflow();
                Assert.Equal(plain.CreatePlainTextSnapshot(), headless.CreatePlainTextSnapshot());
            }
        }

        plain.CompleteHistoryReflow();
        Assert.Equal(plain.CreatePlainTextSnapshot(), headless.CreatePlainTextSnapshot());
        Assert.Equal(WithoutTimes(plain.CreateVtSnapshot([], null, null, null)), WithoutTimes(headless.CreateVtSnapshot()));
    }

    /// <summary>行を書いた時刻は 2 つの端末で別々に刻まれるので、比べる前に外す。</summary>
    private static string WithoutTimes(string snapshot) =>
        System.Text.RegularExpressions.Regex.Replace(snapshot, "\u001b\\]7770;t;\\d+\u0007", string.Empty);

    [Fact]
    public void HeadlessTerminalKeepsItsScrollbackPacked()
    {
        var headless = new HeadlessTerminal(120, 40);
        string line = "\u001b[32m000123\u001b[0m src/Loomo.App/Services/File12.cs の行です: public void Method123()\r\n";
        for (int index = 0; index < 2000; index++)
        {
            headless.Process(line);
        }

        AssertPacked();
        headless.CreateVtSnapshot();
        AssertPacked();
        headless.Resize(90, 30);
        headless.CreatePlainTextSnapshot();
        AssertPacked();

        void AssertPacked()
        {
            // まだ縮めていない末尾の行（128 行まで）と画面の行を除いて、全部縮んでいる。
            int unpacked = headless.AllLinesForTests.Count(static row => !row.IsPacked);
            Assert.InRange(unpacked, 1, 128 + 40);
        }
    }

    [Fact]
    public void PackedLineIsAboutTheSizeOfItsText()
    {
        var buffer = new AnsiTerminalBuffer(120, 5);
        buffer.Process("\u001b[32m000123\u001b[0m src/Loomo.App/Services/File12.cs の行です: public void Method123()");
        // マスのままなら 120 桁 × 12 バイト = 1,440 バイト。
        Assert.InRange(TerminalPackedCells.Pack(buffer.AllLinesForTests.First().Cells).Length, 60, 130);
    }
}
