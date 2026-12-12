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
