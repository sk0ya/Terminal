using System.Text;
using Terminal.Buffer;
using Xunit;

namespace Terminal.Tests;

/// <summary>
/// マスは文字とリンクを番号で持ち、参照を持たない（GC がマスの配列を辿らないように）。
/// 番号へ写しても文字・リンクが元どおりに読めること、作ったリンクは使われなくなれば表から外れること。
/// </summary>
public class TerminalCellReferenceFreeTests
{
    [Theory]
    [InlineData(" ")]
    [InlineData("a")]
    [InlineData("界")]
    [InlineData("😀")]
    [InlineData("é")]
    [InlineData("👩‍💻")]
    [InlineData("")]
    public void TextComesBackAsWritten(string text)
    {
        var cell = new TerminalCell(text, TerminalStyle.Default, null, IsContinuation: false, Width: 1);
        Assert.Equal(text, cell.Text);
        Assert.Equal(cell, new TerminalCell(new string(text.AsSpan()), TerminalStyle.Default, null, false, 1));
    }

    [Fact]
    public void DefaultCellHasNoText()
    {
        Assert.Null(default(TerminalCell).Text);
        Assert.Null(default(TerminalCell).Hyperlink);
    }

    [Fact]
    public void CellHoldsNoReferences()
    {
        Assert.False(System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<TerminalCell>());
    }

    [Fact]
    public void LinkIsTheSameObjectAndTwoLinksToOneUriStayApart()
    {
        var first = new TerminalHyperlink("https://example.com", null);
        var second = new TerminalHyperlink("https://example.com", null);
        var a = new TerminalCell("a", TerminalStyle.Default, first, false, 1);
        var b = new TerminalCell("a", TerminalStyle.Default, second, false, 1);

        Assert.Same(first, a.Hyperlink);
        Assert.Same(second, b.Hyperlink);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void LinksNoLongerOnScreenAreReleasedAndLinksStillShownStay()
    {
        var buffer = new AnsiTerminalBuffer(40, 5, scrollbackLimit: 5);
        buffer.Process("\u001b]8;;https://kept.example\u0007KEPT\u001b]8;;\u0007");
        TerminalHyperlink kept = buffer.GetCellHyperlinkLink(0, 0)!;
        buffer.Process("[2;1H]8;;https://dropped.exampleL]8;;");
        TerminalHyperlink dropped = buffer.GetCellHyperlinkLink(1, 0)!;
        var text = new StringBuilder();
        for (int i = 0; i < 1000; i++)
        {
            // 同じ行の同じ位置に上書きするので、古いリンクはどのマスからも指されなくなる。
            text.Append("\u001b[2;1H\u001b]8;;https://x.example/").Append(i).Append("\u0007L\u001b]8;;\u0007");
        }

        buffer.Process(text.ToString());

        Assert.Same(kept, buffer.GetCellHyperlinkLink(0, 0));
        Assert.Equal("https://x.example/999", buffer.GetCellHyperlink(1, 0));
        Assert.Null(TerminalHyperlinkTable.Get(dropped.Number));
    }

    [Fact]
    public void LinesPulledBackOntoTheScreenAfterNarrowingAndWideningTakeTheScreenWidth()
    {
        var buffer = new AnsiTerminalBuffer(40, 5);
        var text = new StringBuilder();
        for (int i = 0; i < 30; i++)
        {
            text.Append("row ").Append(i).Append("\r\n");
        }

        buffer.Process(text.ToString());
        buffer.Resize(20, 5);
        buffer.Resize(60, 20);

        // 画面の各行の右端近くへ書く。運ばれた行が元の幅（20）のままなら範囲外で落ちる。
        var writes = new StringBuilder();
        for (int row = 1; row <= 20; row++)
        {
            writes.Append("\u001b[").Append(row).Append(";55HZ");
        }

        buffer.Process(writes.ToString());
        string plain = buffer.CreatePlainTextSnapshot();
        Assert.Contains("row 29", plain);
        Assert.Contains("Z", plain);
    }
}
