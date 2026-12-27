using System.Reflection;

using Terminal.Rendering;
using Terminal.Tabs;

namespace Terminal.Tests;

public sealed class TerminalCopyModeTests
{
    [Theory]
    [InlineData("l", 0, 1)]
    [InlineData("3l", 0, 3)]
    [InlineData("99l", 0, 13)]   // 行末の文字で止まる
    [InlineData("$", 0, 13)]
    [InlineData("$h", 0, 12)]
    [InlineData("w", 0, 4)]
    [InlineData("ww", 0, 11)]
    [InlineData("www", 0, 12)]
    [InlineData("4w", 1, 0)]     // 次の行へ。空行も 1 語
    [InlineData("5w", 2, 2)]
    [InlineData("e", 0, 2)]
    [InlineData("ee", 0, 9)]
    [InlineData("wwb", 0, 4)]
    [InlineData("G", 4, 0)]
    [InlineData("3G", 2, 2)]     // 最初の空白でない文字
    [InlineData("Ggg", 0, 0)]
    [InlineData("3Gj", 3, 2)]
    [InlineData("3G0", 2, 0)]
    [InlineData("G$", 4, 4)]     // 日本語の最後の文字
    [InlineData("Gw", 4, 2)]     // 漢字 → かな
    public void MovesLikeVim(string keys, int line, int index)
    {
        TerminalCopyModeState state = Create();
        Type(state, keys);
        Assert.Equal(new TerminalTextPosition(line, index), state.Cursor);
    }

    [Fact]
    public void DollarKeepsFollowingLineEnds()
    {
        TerminalCopyModeState state = Create();
        Type(state, "$jj");
        Assert.Equal(new TerminalTextPosition(2, 8), state.Cursor);
    }

    [Fact]
    public void VerticalMovesKeepTheColumnAcrossAShortLine()
    {
        TerminalCopyModeState state = Create();
        Type(state, "5ljj");
        Assert.Equal(new TerminalTextPosition(2, 5), state.Cursor);
    }

    [Theory]
    [InlineData("vllly", "git ")]
    [InlineData("wvey", "status")]
    [InlineData("wv0y", "git s")]        // 後ろ向きでも両端を含む
    [InlineData("Vjy", "git status -sb\n")]
    [InlineData("Gvly", "日本")]
    [InlineData("jjyy", "  foo\tbar")]
    [InlineData("3GY", "  foo\tbar")]
    public void SelectsWhatYCopies(string keys, string expected)
    {
        TerminalCopyModeState state = Create();
        Assert.Equal(TerminalCopyModeResult.Copy, Type(state, keys));
        TerminalTextRange range = state.SelectedRange!.Value;
        string copied = range.Start.LineIndex == range.End.LineIndex
            ? Text.Lines[range.Start.LineIndex][range.Start.TextIndex..range.End.TextIndex]
            : Text.Lines[range.Start.LineIndex][range.Start.TextIndex..] + "\n" + Text.Lines[range.End.LineIndex][..range.End.TextIndex];
        Assert.Equal(expected, copied);
    }

    [Fact]
    public void EscapeDropsTheSelectionThenLeaves()
    {
        TerminalCopyModeState state = Create();
        Type(state, "vl");
        Assert.Equal(TerminalCopyModeResult.Continue, state.HandleKey(TerminalCopyModeKey.Escape, '\0', false, 10));
        Assert.Null(state.SelectedRange);
        Assert.Equal(TerminalCopyModeResult.Exit, state.HandleKey(TerminalCopyModeKey.Escape, '\0', false, 10));
    }

    [Fact]
    public void FindsTheNextMatchAndWraps()
    {
        TerminalMatch[] matches = [new(0, 4, 1, ""), new(2, 0, 1, "")];
        Assert.Equal(0, TerminalCopyModeState.FindMatch(matches, new(0, 0), forward: true));
        Assert.Equal(1, TerminalCopyModeState.FindMatch(matches, new(0, 4), forward: true));
        Assert.Equal(0, TerminalCopyModeState.FindMatch(matches, new(2, 0), forward: true));
        Assert.Equal(1, TerminalCopyModeState.FindMatch(matches, new(0, 4), forward: false));
        Assert.Equal(-1, TerminalCopyModeState.FindMatch([], new(0, 0), forward: true));
    }

    [Fact]
    public void TheScreenStaysPutUntilTheModeEnds()
    {
        StaTestRunner.Run(() =>
        {
            var view = new TerminalTabView();
            var session = new TerminalUserInputSentTests.RecordingSession();
            TerminalUserInputSentTests.Attach(view, session);
            typeof(TerminalTabView).GetField("_renderHiddenForTests", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, true);
            view.FeedOutputForTests("first\r\nsecond");
            Assert.True(view.EnterCopyMode());
            int lines = view.TerminalOutput.LineCount;

            view.ProcessOutputForTests("\r\nthird\r\nfourth");
            Assert.Equal(lines, view.TerminalOutput.LineCount);

            view.ExitCopyMode();
            Assert.False(view.IsCopyModeActive);
            Assert.Equal(lines + 2, view.TerminalOutput.LineCount);
            Assert.Empty(session.Writes);
        });
    }

    [Fact]
    public void AResizeLeavesTheMode()
    {
        StaTestRunner.Run(() =>
        {
            var view = new TerminalTabView();
            typeof(TerminalTabView).GetField("_renderHiddenForTests", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, true);
            view.FeedOutputForTests("text");
            Assert.True(view.EnterCopyMode());
            view.Measure(new System.Windows.Size(500, 300));
            view.Arrange(new System.Windows.Rect(0, 0, 500, 300));
            view.UpdateLayout();
            Assert.False(view.IsCopyModeActive);
        });
    }

    private static TerminalCopyModeState Create() => new(new Text(), new(0, 0));

    private static TerminalCopyModeResult Type(TerminalCopyModeState state, string keys)
    {
        var result = TerminalCopyModeResult.Continue;
        foreach (char key in keys)
        {
            Assert.Equal(TerminalCopyModeResult.Continue, result);
            result = state.HandleKey(TerminalCopyModeKey.None, key, control: false, pageRows: 10);
        }

        return result;
    }

    private sealed class Text : ITerminalCopyModeText
    {
        public static readonly string[] Lines = ["git status -sb", "", "  foo\tbar", "    x", "日本です。"];

        public int LineCount => Lines.Length;
        public string GetText(int lineIndex) => Lines[lineIndex];
        public int GetCellColumn(int lineIndex, int textIndex) => textIndex;
        public int GetTextIndexAtColumn(int lineIndex, int cellColumn) => Math.Min(cellColumn, Lines[lineIndex].Length);
    }
}
