using System.Text;
using System.Windows;
using System.Windows.Input;

using Terminal.Tabs;

namespace Terminal.Tests;

/// <summary>Turning the wheel moves the view at once, and what is being read stays put while output arrives.</summary>
public sealed class TerminalReadingPositionTests
{
    private static TerminalTabView CreateView(int lines)
    {
        var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory);
        view.FeedOutputForTests(Rows(0, lines));
        Render(view);
        // The first layout sets the column count, which renumbers the lines; an on-screen view renders again after it.
        Render(view);
        return view;
    }

    private static string Rows(int start, int count)
    {
        var text = new StringBuilder();
        for (int i = start; i < start + count; i++)
        {
            text.Append($"row {i}\r\n");
        }

        return text.ToString();
    }

    private static void Render(TerminalTabView view)
    {
        view.RenderForTests();
        Layout(view);
    }

    private static void Layout(TerminalTabView view)
    {
        view.Measure(new Size(900, 400));
        view.Arrange(new Rect(0, 0, 900, 400));
        view.UpdateLayout();
    }

    private static void Wheel(TerminalTabView view, int delta, UIElement? over = null) =>
        (over ?? view.TerminalOutput).RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
        {
            RoutedEvent = UIElement.PreviewMouseWheelEvent
        });

    [Fact]
    public void OutputArrivingWhileReadingKeepsTheTopLine() => StaTestRunner.Run(() =>
    {
        TerminalTabView view = CreateView(300);
        Wheel(view, 1200);
        Layout(view);
        double reading = view.TerminalOutput.VerticalOffset;

        view.FeedOutputForTests(Rows(300, 20));
        Render(view);

        Assert.Equal(reading, view.TerminalOutput.VerticalOffset, precision: 1);
    });

    [Fact]
    public void LinesDroppedFromTheFullHistoryMoveTheOffsetWithTheText() => StaTestRunner.Run(() =>
    {
        TerminalTabView view = CreateView(20_000);
        Wheel(view, 1200);
        Layout(view);
        string before = view.CopyTextForTests(TopLine(view), TopLine(view) + 1);

        view.FeedOutputForTests(Rows(20_000, 20));
        Render(view);

        Assert.StartsWith("row ", before);
        Assert.Equal(before, view.CopyTextForTests(TopLine(view), TopLine(view) + 1));
    });

    [Fact]
    public void ARenderRightAfterTheWheelDoesNotPullTheViewBackDown() => StaTestRunner.Run(() =>
    {
        TerminalTabView view = CreateView(300);
        Wheel(view, 120);
        double scrolled = view.TerminalOutput.VerticalOffset;

        // Streaming output renders before the ScrollViewer has reported the scroll.
        view.FeedOutputForTests(Rows(300, 1));
        view.RenderForTests();

        Assert.Equal(scrolled, view.TerminalOutput.VerticalOffset, precision: 1);
    });

    [Fact]
    public void TheWheelWorksOverThePinnedCommandLine() => StaTestRunner.Run(() =>
    {
        TerminalTabView view = CreateView(300);
        double bottom = view.TerminalOutput.VerticalOffset;

        Wheel(view, 120, view.StickyCommandOverlay);

        Assert.True(view.TerminalOutput.VerticalOffset < bottom);
    });

    [Fact]
    public void TheFirstSmallTurnAlreadyScrolls() => StaTestRunner.Run(() =>
    {
        TerminalTabView view = CreateView(300);
        double bottom = view.TerminalOutput.VerticalOffset;

        Wheel(view, 8);

        Assert.True(view.TerminalOutput.VerticalOffset < bottom);
    });

    private static int TopLine(TerminalTabView view) =>
        (int)Math.Round(view.TerminalOutput.VerticalOffset / (view.TerminalOutput.ExtentHeight / view.TerminalOutput.LineCount));
}
