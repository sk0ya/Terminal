using System.Reflection;
using System.Text;
using Terminal.Buffer;
using Xunit;

namespace Terminal.Tests;

/// <summary>
/// 幅を変えるとき、中身の変わらない行は行もスナップショットも使い回す。使い回した結果が、全行を作り直した
/// 場合と同じ見た目になることを確かめる（色付きの行末の空白・全角・折り返し・長い行を混ぜる）。
/// </summary>
public class AnsiTerminalBufferResizeReuseTests
{
    [Fact]
    public void ResizeReusesSnapshotsWithoutChangingWhatIsDrawn()
    {
        var buffer = new AnsiTerminalBuffer(60, 10);
        var text = new StringBuilder();
        for (int i = 0; i < 80; i++)
        {
            switch (i % 5)
            {
                case 0: text.Append("plain ").Append(i).Append("\r\n"); break;
                case 1: text.Append("\u001b[44mblue tail   \u001b[0m\r\n"); break;
                case 2: text.Append("全角の文字列が続く行です").Append(i).Append("\r\n"); break;
                case 3: text.Append(new string('x', 75)).Append("\r\n"); break;
                default: text.Append("\u001b[31mred\u001b[0m ").Append(new string('y', 50)).Append("\r\n"); break;
            }
        }

        buffer.Process(text.ToString());
        buffer.CreateRenderSnapshot(showCursor: false);

        foreach ((short columns, short rows) in new (short, short)[] { (60, 8), (45, 8), (30, 12), (59, 12), (80, 10), (24, 10), (60, 10) })
        {
            buffer.Resize(columns, rows);
            AnsiTerminalBuffer.TerminalRenderLineSnapshot[] reused = buffer.CreateRenderSnapshot(showCursor: false).Lines.ToArray();

            typeof(AnsiTerminalBuffer)
                .GetMethod("RebuildScrollbackRenderCache", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(buffer, null);
            AnsiTerminalBuffer.TerminalRenderLineSnapshot[] rebuilt = buffer.CreateRenderSnapshot(showCursor: false).Lines;

            Assert.Equal(rebuilt.Length, reused.Length);
            for (int line = 0; line < rebuilt.Length; line++)
            {
                Assert.True(rebuilt[line].ContentEquals(reused[line]), $"{columns}x{rows} line {line}");
            }
        }
    }

    [Fact]
    public void RowOnlyResizeKeepsHistoryLinesAsTheyAre()
    {
        var buffer = new AnsiTerminalBuffer(40, 10);
        var text = new StringBuilder();
        for (int i = 0; i < 50; i++)
        {
            text.Append("line ").Append(i).Append("\r\n");
        }

        buffer.Process(text.ToString());
        string before = buffer.CreatePlainTextSnapshot();
        buffer.Resize(40, 6);
        buffer.Resize(40, 14);
        Assert.Equal(before.TrimEnd(), buffer.CreatePlainTextSnapshot().TrimEnd());
    }
}

/// <summary>
/// 縁を引きずると幅が 1〜2 桁ずつ何度も変わる。入力途中の長い行は、どこかの幅で単語の間の空白が
/// ちょうど右端に来る。折り返し直しで作ったつながりを「行末が空白なら続いていない」と読み違えると、
/// 次の折り返し直しで行が切れて、ConPTY の画面（1 行のまま）と食い違っていた。
/// </summary>
public class AnsiTerminalBufferDragResizeTests
{
    private const string Prompt = @"PS C:\Users\koya\AppData\Local\Temp> ";

    private static string Input => "echo " + string.Concat(Enumerable.Range(0, 12).Select(i => $"word{i:D2}-abc "));

    [Fact]
    public void DraggingTheWidthKeepsAWrappedInputLineInOnePiece()
    {
        var buffer = new AnsiTerminalBuffer(80, 12);
        buffer.Process(Prompt + Input);
        string expected = (Prompt + Input).TrimEnd();

        for (short columns = 80; columns >= 40; columns -= 2)
        {
            buffer.Resize(columns, 12);
            Assert.Equal(expected, string.Join("", buffer.GetLogicalLines(0, 12)).TrimEnd());
        }

        for (short columns = 40; columns <= 80; columns += 2)
        {
            buffer.Resize(columns, 12);
            Assert.Equal(expected, string.Join("", buffer.GetLogicalLines(0, 12)).TrimEnd());
        }
    }

    [Fact]
    public void AWideCharacterPushedPastTheRightEdgeLeavesPaddingThatIsNotCarriedWhenWidening()
    {
        // 20 桁の画面で 19 文字の後に全角：右端の 1 桁に入らず次の行へ送られ、右端は詰め物になる。
        var buffer = new AnsiTerminalBuffer(20, 10);
        buffer.Process(new string('a', 19) + "界x");
        buffer.Resize(40, 10);

        Assert.Equal(new string('a', 19) + "界x", buffer.GetLogicalLines(0, 1)[0]);
    }

    [Fact]
    public void ThePaddingCellIsBlankedEvenWhenSomethingWasDrawnThereBefore()
    {
        var buffer = new AnsiTerminalBuffer(20, 10);
        // 右端に灰色の予測のような文字を描いてから戻り、同じ行を書き直して全角で右端を越える。
        buffer.Process(new string('p', 20) + "\r" + new string('a', 19) + "界");

        Assert.Equal(new string('a', 19) + " 界", buffer.GetLogicalLines(0, 2)[0]);
    }

    [Fact]
    public void WideningKeepsTheScreenContentAtTheTopInsteadOfPullingHistoryBackLikeConhost()
    {
        var buffer = new AnsiTerminalBuffer(40, 10);
        var text = new StringBuilder();
        for (int i = 0; i < 30; i++)
        {
            text.Append("line ").Append(i).Append(' ').Append(new string('x', 50)).Append("\r\n");
        }

        text.Append("PS> ");
        buffer.Process(text.ToString());
        string before = ScreenText(buffer);

        buffer.Resize(80, 10);

        // conhost は自分の画面の行だけを折り返し直して上へ寄せる。履歴の行は画面へ戻らない。
        Assert.Equal(before, ScreenText(buffer));
        Assert.True(buffer.CursorRow < 9);
    }

    private static string ScreenText(AnsiTerminalBuffer buffer)
    {
        int top = buffer.CursorAbsoluteLine - buffer.CursorRow;
        return string.Join("|", buffer.GetLogicalLines(top, buffer.CursorAbsoluteLine + 1)).TrimEnd();
    }
}
