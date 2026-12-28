using Terminal.Tabs;

namespace Terminal.Tests;

public sealed class TerminalHintTests
{
    private static IReadOnlyList<string> Texts(params string[] lines) =>
        TerminalHintFinder.Find(lines.Select((text, index) => (index, text))).Select(hint => hint.Text).ToList();

    [Theory]
    [InlineData("see https://example.com/a?b=1.", "https://example.com/a?b=1")]
    [InlineData("(https://x.dev/path)", "https://x.dev/path")]
    [InlineData(@"error in C:\work\src\app.cs: bad", @"C:\work\src\app.cs")]
    [InlineData("edit src/Terminal.Controls/Tabs/TerminalTabView.cs now", "src/Terminal.Controls/Tabs/TerminalTabView.cs")]
    [InlineData("cd ~/projects/terminal", "~/projects/terminal")]
    [InlineData("commit 6acf762 fixed it", "6acf762")]
    [InlineData("id 123e4567-e89b-12d3-a456-426614174000 ok", "123e4567-e89b-12d3-a456-426614174000")]
    [InlineData("listening on 127.0.0.1:8080", "127.0.0.1:8080")]
    public void FindsCommonTargets(string line, string expected)
    {
        Assert.Equal([expected], Texts(line));
    }

    [Theory]
    [InlineData("1234567 is just a number")]
    [InlineData("deadbeef is just a word without digits")]
    [InlineData("plain words only")]
    public void IgnoresLookalikes(string line)
    {
        Assert.Empty(Texts(line));
    }

    [Fact]
    public void NearestTheBottomGetsTheFirstLabelAndRepeatsShareOne()
    {
        IReadOnlyList<TerminalHint> hints = TerminalHintFinder.Find(
            [(0, "a1b2c3d top"), (1, "e4f5a6b middle"), (2, "a1b2c3d bottom")]);

        Assert.Equal("a", hints.Single(h => h.LineIndex == 2).Label);
        Assert.Equal("s", hints.Single(h => h.LineIndex == 1).Label);
        Assert.Equal("a", hints.Single(h => h.LineIndex == 0).Label);
    }

    [Fact]
    public void LabelsAreSingleLettersOrAllTwoLetters()
    {
        Assert.Equal(["a", "s", "d"], TerminalHintFinder.CreateLabels(3));
        IReadOnlyList<string> many = TerminalHintFinder.CreateLabels(30);
        Assert.Equal(30, many.Count);
        Assert.All(many, label => Assert.Equal(2, label.Length));
        Assert.Equal(many.Count, many.Distinct().Count());
        Assert.Equal(26 * 26, TerminalHintFinder.CreateLabels(10_000).Count);
    }

    [Fact]
    public void TypingALabelChoosesItAndShiftAlsoPastes()
    {
        var hints = new List<TerminalHint>
        {
            new(0, 0, 7, "aaaaaa1", "as"),
            new(1, 0, 7, "bbbbbb2", "ad"),
        };

        var selection = new TerminalHintSelection(hints);
        Assert.Equal(TerminalHintKeyResult.Continue, selection.TypeLetter('a', shift: false));
        Assert.Equal(2, selection.Remaining.Count());
        Assert.Equal(TerminalHintKeyResult.Continue, selection.TypeLetter('z', shift: false));
        Assert.Equal("a", selection.Typed);
        Assert.Equal(TerminalHintKeyResult.CopyAndPaste, selection.TypeLetter('D', shift: true));
        Assert.Equal("bbbbbb2", selection.Chosen?.Text);

        var other = new TerminalHintSelection(hints);
        Assert.Equal(TerminalHintKeyResult.Cancel, other.Backspace());
        other.TypeLetter('a', shift: false);
        Assert.Equal(TerminalHintKeyResult.Continue, other.Backspace());
        Assert.Equal(string.Empty, other.Typed);
    }

    [Theory]
    [InlineData("at src/app.cs:12:5: bad", "src/app.cs", "src/app.cs:12:5")]
    [InlineData("at src/app.cs(12,5): bad", "src/app.cs", "src/app.cs(12,5)")]
    [InlineData(@"src\Tabs\app.cs:12:text", @"src\Tabs\app.cs", @"src\Tabs\app.cs:12")]
    [InlineData(@"C:\work\app.cs(12,5): error CS1002", @"C:\work\app.cs", @"C:\work\app.cs(12,5)")]
    [InlineData(@"C:\work\app.cs:120", @"C:\work\app.cs:120", @"C:\work\app.cs:120")]
    [InlineData("https://example.com/a.", "https://example.com/a", "https://example.com/a")]
    [InlineData("commit 6acf762", "6acf762", null)]
    public void OpeningKeepsThePositionAfterAPath(string line, string text, string? openTarget)
    {
        TerminalHint hint = Assert.Single(TerminalHintFinder.Find([(0, line)]));
        Assert.Equal(text, hint.Text);
        Assert.Equal(openTarget, hint.OpenTarget);
    }

    [Fact]
    public void TheSameFileAtTwoPositionsGetsTwoLabels()
    {
        IReadOnlyList<TerminalHint> hints = TerminalHintFinder.Find([(0, "src/app.cs:1"), (1, "src/app.cs:2")]);
        Assert.Equal(2, hints.Select(hint => hint.Label).Distinct().Count());
    }

    [Fact]
    public void OpeningOffersOnlyWhatCanBeOpened()
    {
        var selection = new TerminalHintSelection(
        [
            new(0, 0, 7, "6acf762", "a"),
            new(1, 0, 10, "src/app.cs", "s", "src/app.cs:12"),
        ]);

        selection.ToggleOpening();
        Assert.Equal("s", Assert.Single(selection.Remaining).Label);
        Assert.Equal(TerminalHintKeyResult.Continue, selection.TypeLetter('a', shift: false));
        Assert.Equal(TerminalHintKeyResult.Open, selection.TypeLetter('s', shift: false));
        Assert.Equal("src/app.cs:12", selection.Chosen?.OpenTarget);

        selection.ToggleOpening();
        Assert.Equal(TerminalHintKeyResult.Copy, selection.TypeLetter('a', shift: false));
    }
}
