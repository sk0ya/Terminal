using Terminal.Tabs;

namespace Terminal.Tests;

public sealed class TerminalPasteTests
{
    [Fact]
    public void PlainSingleLinePasteSendsTextUnchanged()
    {
        Assert.Equal("plain text", TerminalPaste.Prepare("plain text", bracketed: false, out bool runsLines));
        Assert.False(runsLines);
    }

    [Theory]
    // LF だけの行（Unix のファイルから写したもの）も数える。数えないと、確かめずに何行も実行してしまう。
    [InlineData("one\ntwo")]
    [InlineData("one\rtwo")]
    [InlineData("one\r\ntwo")]
    public void PlainMultilinePasteRunsItsLines(string text)
    {
        Assert.Equal("one\rtwo", TerminalPaste.Prepare(text, bracketed: false, out bool runsLines));
        Assert.True(runsLines);
    }

    [Fact]
    public void BracketedPasteFramesTextAndRunsNothing()
    {
        Assert.Equal("\u001b[200~one\rtwo\u001b[201~", TerminalPaste.Prepare("one\r\ntwo", bracketed: true, out bool runsLines));
        Assert.False(runsLines);
    }

    [Theory]
    // Every line break reaches the pty as the single CR a terminal sends for Enter, whether the
    // clipboard used CRLF (Windows), LF (Unix text), or CR, and whichever form they are mixed in.
    [InlineData("a\r\nb", "a\rb")]
    [InlineData("a\nb", "a\rb")]
    [InlineData("a\rb", "a\rb")]
    [InlineData("a\r\n\nb", "a\r\rb")]
    [InlineData("a\n\rb", "a\r\rb")]
    [InlineData("a\r\nb\nc\rd", "a\rb\rc\rd")]
    [InlineData("plain", "plain")]
    public void PasteCollapsesLineBreaksToCarriageReturn(string clipboard, string expected)
    {
        Assert.Equal("\u001b[200~" + expected + "\u001b[201~", TerminalPaste.Prepare(clipboard, bracketed: true, out _));
        Assert.Equal(expected, TerminalPaste.Prepare(clipboard, bracketed: false, out _));
    }

    [Theory]
    [InlineData(null, "c")]
    [InlineData("", "c")]
    [InlineData("   ", "c")]
    [InlineData("  s0  ", "s0")]
    public void Osc52ResponseNormalizesTargetAndUsesExactFraming(string? target, string expectedTarget)
    {
        Assert.Equal($"\u001b]52;{expectedTarget};44GC44GE44GG\u0007", TerminalPaste.BuildOsc52Response(target, "あいう"));
    }

    [Fact]
    public void Osc52ResponseUsesUtf8Base64ForUnicodeAndEmptyClipboard()
    {
        Assert.Equal("\u001b]52;c;8J+YgA==\u0007", TerminalPaste.BuildOsc52Response("c", "😀"));
        Assert.Equal("\u001b]52;c;\u0007", TerminalPaste.BuildOsc52Response("c", string.Empty));
    }
}
