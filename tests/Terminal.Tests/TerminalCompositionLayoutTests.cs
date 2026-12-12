using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

using Terminal.Tabs;

namespace Terminal.Tests;

/// <summary>
/// The IME composition flows from the cursor and wraps at the terminal's right edge, the way the
/// committed text will. It used to sit in a one-line box that was pushed left when it did not fit,
/// drawing the composition over the text before the cursor.
/// </summary>
public sealed class TerminalCompositionLayoutTests
{
    private const double FontSize = 14;
    private const double LineHeight = 20;
    private const int Columns = 40;
    private const int CursorColumn = 30;

    [Fact]
    public void CompositionThatFitsStaysOnTheCursorRow()
    {
        StaTestRunner.Run(() =>
        {
            (TerminalInputTextBox box, double charWidth) = CreateLaidOutBox("abcdefghij");

            Assert.True(box.TryGetEndLocation(LineHeight, out int row, out double x));
            Assert.Equal(0, row);
            Assert.Equal(Columns * charWidth, x, precision: 1);
        });
    }

    [Fact]
    public void CompositionPastTheRightEdgeWrapsToTheStartOfTheNextRow()
    {
        StaTestRunner.Run(() =>
        {
            (TerminalInputTextBox box, double charWidth) = CreateLaidOutBox("abcdefghijk");

            Assert.True(box.TryGetEndLocation(LineHeight, out int row, out double x));
            Assert.Equal(1, row);
            Assert.Equal(charWidth, x, precision: 1);
            Assert.True(box.TryGetCaretLocation(LineHeight, out int caretRow, out double caretX));
            Assert.Equal(1, caretRow);
            Assert.Equal(charWidth, caretX, precision: 1);
        });
    }

    [Fact]
    public void TextCaretAndClearWorkOnThePlainText()
    {
        StaTestRunner.Run(() =>
        {
            (TerminalInputTextBox box, _) = CreateLaidOutBox("かな");

            Assert.Equal("かな", box.Text);
            Assert.Equal(2, box.CaretIndex);
            box.Clear();
            Assert.Equal(string.Empty, box.Text);
            Assert.Equal(0, box.CaretIndex);
        });
    }

    [Theory]
    // Fits: no shift.
    [InlineData(100, 1, 0)]
    // Cursor row at the bottom (rows 0-9 of a 200px view), composition wraps one row: shift one.
    [InlineData(180, 1, 1)]
    [InlineData(180, 3, 3)]
    // Never further than the cursor row can go without leaving the top.
    [InlineData(40, 20, 2)]
    // Single-row composition never shifts.
    [InlineData(180, 0, 0)]
    public void WrappingPastTheBottomRowMovesTheScreenUp(double cursorRowTop, int endRow, int expectedShift)
    {
        int shift = TerminalTabView.ResolveCompositionShiftRows(
            cursorRowTop,
            endRow,
            LineHeight,
            new Rect(0, 0, 400, 200));

        Assert.Equal(expectedShift, shift);
    }

    private static (TerminalInputTextBox Box, double CharWidth) CreateLaidOutBox(string text)
    {
        var box = new TerminalInputTextBox
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = FontSize,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
        };
        box.Document.FontFamily = box.FontFamily;
        box.Document.FontSize = FontSize;
        double charWidth = MeasureCharWidth(box.FontFamily);
        // Text positions only resolve inside a laid-out window; it is shown off screen, never activated.
        var window = new Window
        {
            Content = new System.Windows.Controls.Canvas { Children = { box } },
            Width = 800,
            Height = 200,
            Left = -10000,
            Top = -10000,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
        };
        window.Show();
        box.CaretPosition.InsertTextInRun(text);
        box.CaretPosition = box.Document.ContentEnd;
        box.LayOutOnGrid(CursorColumn * charWidth, Columns * charWidth, LineHeight);
        // The window dies with the STA thread StaTestRunner runs the test on.
        return (box, charWidth);
    }

    private static double MeasureCharWidth(FontFamily family) =>
        new FormattedText(
            "M",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            FontSize,
            Brushes.White,
            1.0).WidthIncludingTrailingWhitespace;
}
