using System.Windows.Threading;
using Terminal.Tabs;
using Xunit;

namespace Terminal.Tests;

/// <summary>
/// A view that is not on screen keeps parsing its output but does not draw it: hosts with many busy
/// terminals (several agent sessions redrawing a status line) otherwise pay a render per terminal per
/// frame on the UI thread. What hosts watch while a tab is hidden — the title — still arrives, and
/// what they ask of a hidden tab (its matches) answers from the current output.
/// </summary>
public sealed class TerminalHiddenRenderTests
{
    private const char Esc = (char)0x1b;
    private const char Bel = (char)0x07;

    [Fact]
    public void HiddenViewDoesNotDrawButStillRaisesTheTitle()
    {
        StaTestRunner.Run(() =>
        {
            var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory);
            var titles = new List<string>();
            view.WindowTitleChanged += (_, title) => titles.Add(title);

            view.ProcessOutputForTests($"{Esc}]0;◐ working{Bel}hello\r\n");
            Pump();   // let a dispatched or throttled render run, if one was asked for

            Assert.Equal(0, view.TerminalOutput.LineCount);
            Assert.Equal(["◐ working"], titles);
        });
    }

    [Fact]
    public void HiddenViewAnswersMatchesFromItsCurrentOutput()
    {
        StaTestRunner.Run(() =>
        {
            var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory);

            view.ProcessOutputForTests("first needle\r\n");
            Assert.Single(view.FindMatches("needle", caseSensitive: false));

            view.ProcessOutputForTests("second needle\r\n");
            Assert.Equal(2, view.FindMatches("needle", caseSensitive: false).Count);
        });
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background,
            (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }
}
