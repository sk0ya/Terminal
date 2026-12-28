using Terminal.Rendering;

namespace Terminal.Tests;

public sealed class TerminalWordRangeTests
{
    // 「|」の直後の文字をダブルクリックする。
    [Theory]
    [InlineData("edit src/foo-|bar.cs now", "src/foo-bar.cs")]
    [InlineData("edit |src/foo-bar.cs:12:5", "src/foo-bar.cs")]
    [InlineData(@"in C:\work\|app.cs(12,5): error", @"C:\work\app.cs")]
    [InlineData(@"in |C:\work\app.cs", @"C:\work\app.cs")]
    [InlineData("* feature/term|inal-hints", "feature/terminal-hints")]
    [InlineData("dotnet test --no-|build", "--no-build")]
    [InlineData("see ~/pro|jects.", "~/projects")]
    [InlineData("(https://x.dev/a?b=|1&c=2).", "https://x.dev/a?b=1&c=2")]
    [InlineData("docs/設|計/README.md を見る", "docs/設計/README.md")]
    [InlineData("name=|value", "value")]
    [InlineData("abc:|/def", "/def")]
    [InlineData("a || b", "|")]
    [InlineData("cd |..", "..")]
    public void SelectsTheWholeWord(string marked, string expected)
    {
        int index = marked.IndexOf('|');
        string text = marked.Remove(index, 1);
        (int start, int end) = TerminalWordRange.At(text, index);
        Assert.Equal(expected, text[start..end]);
    }
}
