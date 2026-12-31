using System.Reflection;

using Terminal.Buffer;
using Terminal.Tabs;

namespace Terminal.Tests;

public sealed class TerminalTabViewTaskbarProgressTests
{
    [Fact]
    public void ProgressEventPublishesUpdatedCurrentStateFromView()
    {
        StaTestRunner.Run(() =>
        {
            var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory);
            object? sender = null;
            TaskbarProgressChangedEventArgs? args = null;
            view.TaskbarProgressChanged += (eventSender, eventArgs) =>
            {
                sender = eventSender;
                args = eventArgs;
            };

            view.FeedOutputForTests("\u001b]9;4;2;73\u0007");

            Assert.Same(view, sender);
            Assert.NotNull(args);
            Assert.Equal(TaskbarProgressState.Error, args!.State);
            Assert.Equal(73, args.Progress);
        });
    }

    [Fact]
    public void ProgressIsKeptOnlyForDeterminateStates()
    {
        // 1つのビューで全部流す：STA を並べてビューを作ると BAML の読み込みが競合する。
        StaTestRunner.Run(() =>
        {
            var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory);
            var seen = new List<(TaskbarProgressState, int)>();
            view.TaskbarProgressChanged += (_, e) => seen.Add((e.State, e.Progress));

            foreach (int state in new[] { 1, 2, 3, 4, 0 })
            {
                view.FeedOutputForTests($"\u001b]9;4;{state};73\u0007");
            }

            Assert.Equal(
                [
                    (TaskbarProgressState.Normal, 73),
                    (TaskbarProgressState.Error, 73),
                    (TaskbarProgressState.Indeterminate, 0),
                    (TaskbarProgressState.Warning, 73),
                    (TaskbarProgressState.None, 0)
                ],
                seen);
        });
    }

    [Fact]
    public void ReplacingTerminalBufferClearsCurrentProgressAndNotifiesObserver()
    {
        StaTestRunner.Run(() =>
        {
            var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory);
            view.FeedOutputForTests("\u001b]9;4;4;42\u0007");
            TaskbarProgressChangedEventArgs? args = null;
            view.TaskbarProgressChanged += (_, eventArgs) =>
            {
                args = eventArgs;
            };

            MethodInfo replaceTerminalBuffer = typeof(TerminalTabView).GetMethod(
                "ReplaceTerminalBuffer",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            replaceTerminalBuffer.Invoke(view, [new AnsiTerminalBuffer(80, 24)]);

            Assert.NotNull(args);
            Assert.Equal(TaskbarProgressState.None, args!.State);
            Assert.Equal(0, args.Progress);
        });
    }
}
