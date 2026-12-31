using System.Text;

using Terminal.Buffer;
using Terminal.Unicode;

namespace Terminal.Tests;

public sealed class TerminalWidthCalculatorTests
{
    [Theory]
    [InlineData(0x0041, 1)] // A
    [InlineData(0x754C, 2)] // 界
    [InlineData(0x1F600, 2)] // 😀
    [InlineData(0x0301, 0)] // combining acute accent
    [InlineData(0x200D, 0)] // ZWJ
    [InlineData(0x00B7, 1)] // ambiguous, narrow by default
    public void ScalarWidthUsesTheSharedTerminalRule(int codePoint, int expected)
    {
        Assert.Equal(expected, UnicodeWidth.GetWidth(new Rune(codePoint)));
    }

    [Theory]
    [InlineData("e\u0301", 1)]
    [InlineData("👩‍💻", 2)]
    [InlineData("🇯🇵", 2)]
    [InlineData("1️⃣", 2)]
    [InlineData("#️⃣", 2)]
    [InlineData("♥️", 2)]
    [InlineData("♥︎", 1)]
    [InlineData("A\uFE0F", 1)]
    [InlineData("·\uFE0F", 1)]
    [InlineData("👨‍👩‍👧‍👦", 2)]
    [InlineData("👍🏽", 2)]
    [InlineData("·", 1)]
    public void GraphemeWidthUsesTheMaximumVisibleScalarWidth(string text, int expected)
    {
        Assert.Equal(expected, UnicodeWidth.GetGraphemeWidth(text.AsSpan()));
    }

    [Theory]
    [InlineData("1️⃣X", 3)]
    [InlineData("♥️X", 3)]
    [InlineData("♥︎X", 2)]
    [InlineData("A\uFE0FX", 2)]
    [InlineData("·\uFE0FX", 2)]
    [InlineData("👨‍👩‍👧‍👦X", 3)]
    public void BufferUsesClusterWidthForCursorAndSnapshot(string text, int expectedCursorColumn)
    {
        var buffer = new AnsiTerminalBuffer(40, 5);
        buffer.Process(text);

        Assert.Equal(expectedCursorColumn, buffer.CursorColumn);
        AnsiTerminalBuffer.TerminalRenderLineSnapshot line =
            buffer.CreateRenderSnapshot(showCursor: false).Lines[0];
        Assert.Equal(expectedCursorColumn, line.CellLength);
        Assert.Equal(text, line.Segments.Single().Text);
    }

    [Fact]
    public void PresentationSelectorsAndKeycapMarksRemainCorrectAcrossInputChunks()
    {
        var buffer = new AnsiTerminalBuffer(40, 5);

        buffer.Process("1");
        Assert.Equal(1, buffer.CursorColumn);

        buffer.Process("\uFE0F");
        buffer.Process("\u20E3X");

        Assert.Equal(3, buffer.CursorColumn);
        AnsiTerminalBuffer.TerminalRenderLineSnapshot line =
            buffer.CreateRenderSnapshot(showCursor: false).Lines[0];
        Assert.Equal(3, line.CellLength);
        Assert.Equal("1️⃣X", line.Segments.Single().Text);
    }

    [Fact]
    public void BufferSnapshotCellLengthMatchesTheSharedWidthRule()
    {
        var buffer = new AnsiTerminalBuffer(32, 10);
        buffer.Process("A界😀e\u0301·");

        AnsiTerminalBuffer.TerminalRenderLineSnapshot line =
            buffer.CreateRenderSnapshot(showCursor: false).Lines[0];

        Assert.Equal(7, line.CellLength);
        Assert.Equal(line.CellLength, line.Segments.Sum(static segment => segment.CellLength));
    }

    [Fact]
    public void ParserAndWidthStateSurviveChunkBoundaries()
    {
        const string input = "\u001b[31mA界👩\u200d💻🇯🇵e\u0301\u001b[0m·X";
        string[] chunks =
        [
            "\u001b[3",
            "1mA",
            "界👩",
            "\u200d💻🇯",
            "🇵e",
            "\u0301\u001b[0",
            "m·X"
        ];

        var singleChunk = new AnsiTerminalBuffer(32, 10);
        singleChunk.Process(input);

        var splitChunks = new AnsiTerminalBuffer(32, 10);
        foreach (string chunk in chunks)
        {
            splitChunks.Process(chunk);
        }

        Assert.Equal(singleChunk.CursorRow, splitChunks.CursorRow);
        Assert.Equal(singleChunk.CursorColumn, splitChunks.CursorColumn);
        Assert.Equal(singleChunk.CreatePlainTextSnapshot(), splitChunks.CreatePlainTextSnapshot());

        AnsiTerminalBuffer.TerminalRenderSnapshot expected = singleChunk.CreateRenderSnapshot(false);
        AnsiTerminalBuffer.TerminalRenderSnapshot actual = splitChunks.CreateRenderSnapshot(false);
        Assert.Equal(expected.Lines.Length, actual.Lines.Length);
        for (int index = 0; index < expected.Lines.Length; index++)
        {
            Assert.True(expected.Lines[index].ContentEquals(actual.Lines[index]), $"line {index} differs");
        }
    }
}
