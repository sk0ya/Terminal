using Terminal.Buffer;
using Terminal.Tabs;

namespace Terminal.Tests;

public sealed class TerminalPromptClickTests
{
    private const string Prompt = "\u001b]133;A\aPS> \u001b]133;B\a";

    [Theory]
    [InlineData("git status", 4, -10)]
    [InlineData("git status", 8, -6)]
    [InlineData("git status", 40, 0)]
    [InlineData("git status\u001b[10D", 8, 4)]
    [InlineData("git status\u001b[10D", 40, 10)]
    [InlineData("a日本b", 5, -3)]
    [InlineData("a日本b", 8, -2)] // 「本」の右半分
    [InlineData("ab  ", 6, -2)]   // 打ったばかりの行末の空白も数える
    public void CountsKeysOnOneRow(string typed, int column, int expected)
    {
        AnsiTerminalBuffer buffer = Create(40, Prompt + typed);
        Assert.Equal(expected, buffer.CountPromptCursorSteps(0, column));
    }

    [Theory]
    [InlineData("\u001b[97;2;3m")]
    [InlineData("\u001b[38;5;238m")]
    public void StopsBeforeTheInlinePrediction(string style)
    {
        AnsiTerminalBuffer atEnd = Create(40, Prompt + $"git {style}status\u001b[0m\u001b[6D");
        Assert.Equal(0, atEnd.CountPromptCursorSteps(0, 12));

        AnsiTerminalBuffer inside = Create(40, Prompt + $"git {style}status\u001b[0m\u001b[10D");
        Assert.Equal(4, inside.CountPromptCursorSteps(0, 12));
    }

    [Fact]
    public void CrossesWrappedRows()
    {
        AnsiTerminalBuffer buffer = Create(20, Prompt + "abcdefghijklmnopqrstuv"); // 1 行目に 16 文字、2 行目に 6 文字
        Assert.Equal(1, buffer.CursorAbsoluteLine);
        Assert.Equal(-22, buffer.CountPromptCursorSteps(0, 4));
        Assert.Equal(-5, buffer.CountPromptCursorSteps(1, 1));
    }

    [Fact]
    public void CrossesWrapPaddedForAWideGlyph()
    {
        AnsiTerminalBuffer buffer = Create(20, Prompt + "abcdefghijklmno日x"); // 日は右端の 1 桁に入らず次の行へ
        Assert.Equal(1, buffer.CursorAbsoluteLine);
        Assert.Equal(-17, buffer.CountPromptCursorSteps(0, 4));
    }

    [Fact]
    public void CountsAContinuationLineWithoutItsPrompt()
    {
        AnsiTerminalBuffer buffer = Create(40, Prompt + "if (1) {\r\n>> 'x'");
        Assert.Equal(-4, buffer.CountPromptCursorSteps(0, 30)); // 'x' の 3 文字と改行
        Assert.Equal(-3, buffer.CountPromptCursorSteps(1, 0));
        Assert.Equal(-12, buffer.CountPromptCursorSteps(0, 4));
    }

    [Fact]
    public void IgnoresOutputAboveAndRowsBelow()
    {
        AnsiTerminalBuffer buffer = Create(40, "output\r\n" + Prompt + "ls\r\nlist\u001b[A\u001b[2D");
        Assert.Null(buffer.CountPromptCursorSteps(0, 2));
        Assert.Null(buffer.CountPromptCursorSteps(2, 2));
        Assert.NotNull(buffer.CountPromptCursorSteps(1, 4));
    }

    [Fact]
    public void SendsArrowKeysOnlyWhileWaitingAtThePrompt()
    {
        StaTestRunner.Run(() =>
        {
            var view = new TerminalTabView();
            var session = new TerminalUserInputSentTests.RecordingSession();
            TerminalUserInputSentTests.Attach(view, session);
            var mirrored = new List<string>();
            view.UserInputSent += (_, e) => mirrored.Add(e.Text);

            view.FeedOutputForTests("PS> git status");
            Assert.False(view.MovePromptCursorTo(0, 11)); // シェル統合の印がまだ無い

            view.FeedOutputForTests("\r\n" + Prompt + "git status");
            Assert.True(view.MovePromptCursorTo(1, 11));
            Assert.Equal(["\u001b[D\u001b[D\u001b[D"], session.Writes);
            Assert.Equal(["\u001b[D", "\u001b[D", "\u001b[D"], mirrored);

            view.FeedOutputForTests("\r\n\u001b]133;C\aoutput");
            Assert.False(view.MovePromptCursorTo(2, 1)); // コマンドが動いている
            Assert.Single(session.Writes);
        });
    }

    private static AnsiTerminalBuffer Create(int columns, string data)
    {
        var buffer = new AnsiTerminalBuffer((short)columns, 8);
        buffer.Process(data);
        return buffer;
    }
}
