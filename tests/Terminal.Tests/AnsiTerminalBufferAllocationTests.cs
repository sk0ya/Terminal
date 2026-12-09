using Terminal.Buffer;
using Xunit;

namespace Terminal.Tests;

/// <summary>
/// The parser runs on the UI thread, so what it allocates becomes GC pauses there. With several busy
/// terminals (agent sessions redrawing all the time) per-character strings and per-row copies made up
/// most of the garbage. These pin down the two shortcuts and that output is unchanged by them.
/// </summary>
public sealed class AnsiTerminalBufferAllocationTests
{
    [Fact]
    public void SingleCharacterCellsShareOneStringPerCharacter()
    {
        var buffer = new AnsiTerminalBuffer(20, 4, scrollbackLimit: 10);
        buffer.Process("aa\r\nあa");

        IReadOnlyList<TerminalLine> lines = buffer.PrimaryLines;
        Assert.Same(lines[0].Cells[0].Text, lines[0].Cells[1].Text);
        Assert.Same(lines[0].Cells[0].Text, lines[1].Cells[2].Text);
        Assert.Equal("あ", lines[1].Cells[0].Text);
        Assert.Same(AnsiTerminalBuffer.SingleCharText('あ'), lines[1].Cells[0].Text);
    }

    [Fact]
    public void SurrogatePairsAndJoinedClustersStillFormOneCell()
    {
        var buffer = new AnsiTerminalBuffer(20, 4, scrollbackLimit: 10);
        buffer.Process("😀x👨‍👩‍👧");

        IReadOnlyList<TerminalLine> lines = buffer.PrimaryLines;
        Assert.Equal("😀", lines[0].Cells[0].Text);
        Assert.Equal("x", lines[0].Cells[2].Text);
        Assert.Equal("👨‍👩‍👧", lines[0].Cells[3].Text);
    }

    [Fact]
    public void RowsScrolledOffTheAlternateScreenComeBackBlank()
    {
        const char esc = (char)0x1b;
        var buffer = new AnsiTerminalBuffer(20, 10, scrollbackLimit: 20);
        buffer.Process($"{esc}[?1049h{esc}[31m{esc}#6wide{esc}[0m\r\n" +
            string.Join("\r\n", Enumerable.Range(1, 10).Select(i => $"row {i}")));

        // The first row left the alternate screen (no scrollback there) and was reused as the new
        // bottom row: it must not carry the old text, colour, double-width size or timestamp.
        IReadOnlyList<TerminalLine> screen = buffer.ScreenLinesForTests;
        Assert.Equal(Enumerable.Range(1, 10).Select(i => $"row {i}"),
            screen.Select(line => string.Concat(line.Cells.Select(c => c.Text)).TrimEnd()));
        buffer.Process("\r\n\r\n");
        Assert.All(screen.TakeLast(2), line =>
        {
            Assert.All(line.Cells, cell => Assert.Equal(" ", cell.Text));
            Assert.Equal(TerminalLineSize.SingleWidth, line.LineSize);
            Assert.False(line.IsWrapped);
            Assert.Equal(0, line.WrittenAtUtcTicks);
        });
        Assert.Equal("row 3", string.Concat(screen[0].Cells.Select(c => c.Text)).TrimEnd());
    }

    [Fact]
    public void RowsScrolledIntoTheScrollbackKeepTheirText()
    {
        var buffer = new AnsiTerminalBuffer(20, 10, scrollbackLimit: 20);
        buffer.Process(string.Join("\r\n", Enumerable.Range(1, 12).Select(i => $"行 {i}")));

        Assert.Equal(2, buffer.ScrollbackLineCount);
        string text = buffer.CreatePlainTextSnapshot();
        Assert.Equal(Enumerable.Range(1, 12).Select(i => $"行 {i}"), text.Split(Environment.NewLine));
    }
}
