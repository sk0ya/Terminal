using System.Linq;
using System.Text;
using Terminal.Buffer;

namespace Terminal.Tests;

/// <summary>
/// 履歴の折り返し直しの後回し：見えている範囲はその場で正しく、残りは後で済ませて、毎回全部直したときと同じ結果になる。
/// </summary>
public sealed class TerminalDeferredReflowTests
{
    private const int Limit = 2000;

    [Theory]
    [InlineData(new[] { 70, 60, 50, 40 })]
    [InlineData(new[] { 40, 100, 55, 80 })]
    [InlineData(new[] { 33, 34, 35, 120 })]
    public void DeferredThenCompletedMatchesReflowingOnce(int[] widths)
    {
        AnsiTerminalBuffer deferred = Create(300);
        AnsiTerminalBuffer direct = Create(300);

        foreach (int width in widths)
        {
            deferred.Resize((short)width, 20, deferHistoryReflow: true);
            direct.Resize((short)width, 20);
            Assert.Equal(ScreenText(direct), ScreenText(deferred));
            Assert.Equal(direct.CursorRow, deferred.CursorRow);
            Assert.Equal(direct.CursorColumn, deferred.CursorColumn);
        }

        Assert.True(deferred.IsHistoryReflowPending);
        Assert.True(deferred.CompleteHistoryReflow());
        Assert.False(deferred.IsHistoryReflowPending);
        Assert.Equal(direct.CreatePlainTextSnapshot(), deferred.CreatePlainTextSnapshot());
        Assert.Equal(RenderedText(direct), RenderedText(deferred));
        Assert.False(deferred.CompleteHistoryReflow());
    }

    [Fact]
    public void RowsJustAboveTheScreenAreRewrappedAtOnce()
    {
        AnsiTerminalBuffer deferred = Create(300);
        AnsiTerminalBuffer direct = Create(300);
        deferred.Resize(45, 20, deferHistoryReflow: true);
        direct.Resize(45, 20);

        Assert.Equal(RenderedText(direct).TakeLast(40), RenderedText(deferred).TakeLast(40));
    }

    [Fact]
    public void PendingRowsDoNotWidenTheHorizontalExtent()
    {
        AnsiTerminalBuffer buffer = Create(300);
        buffer.Resize(40, 20, deferHistoryReflow: true);

        AnsiTerminalBuffer.TerminalRenderSnapshot snapshot = buffer.CreateRenderSnapshot(showCursor: false);
        Assert.Contains(snapshot.Lines, line => line.CellLength > 40);
        Assert.Equal(40, snapshot.MaxCellLength);
    }

    [Fact]
    public void HeightOnlyChangeKeepsTheScrollbackRowsAsTheyAre()
    {
        AnsiTerminalBuffer buffer = Create(300);
        TerminalLine[] before = buffer.AllLinesForTests.Take(100).ToArray();
        string text = buffer.CreatePlainTextSnapshot();

        buffer.Resize(80, 12);

        Assert.False(buffer.IsHistoryReflowPending);
        Assert.All(before.Zip(buffer.AllLinesForTests), pair => Assert.Same(pair.First, pair.Second));
        Assert.Equal(text, buffer.CreatePlainTextSnapshot());
    }

    [Fact]
    public void OutputBetweenDeferralAndCompletionIsKeptInOrder()
    {
        AnsiTerminalBuffer deferred = Create(300);
        AnsiTerminalBuffer direct = Create(300);
        deferred.Resize(50, 20, deferHistoryReflow: true);
        direct.Resize(50, 20);
        string more = string.Concat(Enumerable.Range(1000, 60).Select(Line));
        deferred.Process(more);
        direct.Process(more);
        deferred.CompleteHistoryReflow();

        Assert.Equal(direct.CreatePlainTextSnapshot(), deferred.CreatePlainTextSnapshot());
    }

    [Fact]
    public void FullScrollbackStaysWithinTheLimit()
    {
        AnsiTerminalBuffer buffer = Create(3000);
        buffer.Resize(30, 20, deferHistoryReflow: true);
        Assert.True(buffer.ScrollbackLineCount <= Limit);
        buffer.CompleteHistoryReflow();
        Assert.Equal(Limit, buffer.ScrollbackLineCount);
        Assert.Equal(Limit + 20, buffer.CreateRenderSnapshot(showCursor: false).Lines.Length);
    }

    [Fact]
    public void CompletionWaitsWhileTheAlternateScreenIsUp()
    {
        AnsiTerminalBuffer buffer = Create(300);
        buffer.Resize(50, 20, deferHistoryReflow: true);
        buffer.Process("\u001b[?1049h");
        Assert.False(buffer.CompleteHistoryReflow());
        buffer.Process("\u001b[?1049l");
        Assert.True(buffer.CompleteHistoryReflow());
    }

    [Fact]
    public void HeadlessSnapshotIsRewrappedToTheCurrentWidth()
    {
        var host = new HeadlessTerminal(80, 20, Limit);
        var direct = Create(300);
        host.Process(string.Concat(Enumerable.Range(0, 300).Select(Line)) + "PS> ");
        host.Resize(60, 20);
        host.Resize(45, 20);
        direct.Resize(45, 20);

        Assert.Equal(direct.CreatePlainTextSnapshot(), host.CreatePlainTextSnapshot());
    }

    [Fact]
    public void ScreenRowsAreRebuiltOnlyWhenTheirCellsChange()
    {
        var buffer = new AnsiTerminalBuffer(80, 10, 100);
        buffer.Process("first\r\nsecond");
        var before = buffer.CreateRenderSnapshot(showCursor: false).Lines.ToArray();
        buffer.Process("!");
        var after = buffer.CreateRenderSnapshot(showCursor: false).Lines.ToArray();

        Assert.Same(before[0].Segments, after[0].Segments);
        Assert.Equal("second!", string.Concat(after[1].Segments.Select(segment => segment.Text)));

        buffer.Process("\u001b[1;1H\u001b[31mfirst");
        var recolored = buffer.CreateRenderSnapshot(showCursor: false).Lines[0];
        Assert.NotEqual(before[0].Segments[0].Foreground, recolored.Segments[0].Foreground);
    }

    private static AnsiTerminalBuffer Create(int lines)
    {
        var buffer = new AnsiTerminalBuffer(80, 20, Limit);
        buffer.Process(string.Concat(Enumerable.Range(0, lines).Select(Line)) + "PS> ");
        return buffer;
    }

    // 短い行・折り返す行・全角が右端にかかる行を混ぜる
    private static string Line(int n) => (n % 3) switch
    {
        0 => $"{n} short\r\n",
        1 => $"{n} {string.Join('.', Enumerable.Range(0, 40))}\r\n",
        _ => $"{n} {new StringBuilder().Insert(0, "折り返し", 14)}\r\n",
    };

    private static string[] ScreenText(AnsiTerminalBuffer buffer) =>
        buffer.ScreenLinesForTests.Select(TerminalLineSnapshotBuilder.ExtractPlainText).ToArray();

    private static string[] RenderedText(AnsiTerminalBuffer buffer) =>
        buffer.CreateRenderSnapshot(showCursor: false).Lines
            .Select(line => string.Concat(line.Segments.Select(segment => segment.Text))).ToArray();
}
