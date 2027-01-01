using Terminal.Tabs;

namespace Terminal.Tests;

public sealed class TerminalImeInputCoordinatorTests
{
    [Fact]
    public void CompositionStartAndTextUpdateEnableProxyCaret()
    {
        var coordinator = new TerminalImeInputCoordinator();

        coordinator.BeginOrUpdateComposition();
        Assert.True(coordinator.OnProxyTextChanged(hasPendingText: true));

        Assert.True(coordinator.ImeCompositionActive);
        Assert.True(coordinator.HasPendingProxyText);
        Assert.True(coordinator.ShouldUseProxyCaret);
    }

    [Fact]
    public void CommitWithPendingTextSchedulesFlushAndEndsComposition()
    {
        var coordinator = new TerminalImeInputCoordinator();
        coordinator.BeginOrUpdateComposition();

        ImeCommitAction action = coordinator.Commit(hasPendingText: true);

        Assert.Equal(ImeCommitAction.ScheduleCommittedFlush, action);
        Assert.False(coordinator.ImeCompositionActive);
        Assert.True(coordinator.CanFlushProxyText());
        Assert.False(coordinator.ShouldUseProxyCaret);
    }

    /// <summary>確定の送り出しを待つ間に次の仮入力が始まっても、送るのは確定した分だけ。</summary>
    [Fact]
    public void CommittedTextIsKeptApartFromTheCompositionStartedBeforeTheFlush()
    {
        var coordinator = new TerminalImeInputCoordinator();
        coordinator.BeginOrUpdateComposition();

        coordinator.Commit(hasPendingText: true, "入力");
        coordinator.BeginOrUpdateComposition();
        coordinator.OnProxyTextChanged(hasPendingText: true);

        Assert.True(coordinator.ImeCompositionActive);
        Assert.Equal("入力", coordinator.TakeCommittedText());
        Assert.Equal(string.Empty, coordinator.TakeCommittedText());
    }

    [Fact]
    public void RemovingTheCommittedTextLeavesTheCompositionInTheProxy()
    {
        StaTestRunner.Run(() =>
        {
            var proxy = new TerminalInputTextBox();
            proxy.AppendText("入力g");

            proxy.RemoveLeadingText(2);

            Assert.Equal("g", proxy.Text);
        });
    }

    [Fact]
    public void CommitWithoutTextRequestsOverlayOnly()
    {
        var coordinator = new TerminalImeInputCoordinator();
        coordinator.BeginOrUpdateComposition();

        ImeCommitAction action = coordinator.Commit(hasPendingText: false);

        Assert.Equal(ImeCommitAction.UpdateOverlay, action);
        Assert.False(coordinator.HasPendingProxyText);
        Assert.False(coordinator.CanFlushProxyText());
    }

    [Fact]
    public void DuplicateTextChangedKeepsStateAndStillRequestsOverlay()
    {
        var coordinator = new TerminalImeInputCoordinator();

        Assert.True(coordinator.OnProxyTextChanged(hasPendingText: true));
        Assert.True(coordinator.OnProxyTextChanged(hasPendingText: true));

        Assert.True(coordinator.HasPendingProxyText);
    }

    [Fact]
    public void DeferredFlushCanBeQueuedAndConsumedOnlyOnce()
    {
        var coordinator = new TerminalImeInputCoordinator();

        Assert.True(coordinator.TryQueueDeferredFlush());
        Assert.False(coordinator.TryQueueDeferredFlush());
        Assert.True(coordinator.TryConsumeDeferredFlush());
        Assert.False(coordinator.TryConsumeDeferredFlush());
    }

    [Fact]
    public void ResetSuppressesTextSelectionAndCommitUntilCompleted()
    {
        var coordinator = new TerminalImeInputCoordinator();
        coordinator.BeginOrUpdateComposition();
        coordinator.OnProxyTextChanged(hasPendingText: true);
        coordinator.TryQueueDeferredFlush();

        coordinator.BeginReset();

        Assert.False(coordinator.OnProxyTextChanged(hasPendingText: false));
        Assert.True(coordinator.IsResettingProxyText);
        Assert.Equal(ImeCommitAction.None, coordinator.Commit(hasPendingText: false));
        Assert.False(coordinator.ImeCompositionActive);
        Assert.False(coordinator.DeferredFlushQueued);
        Assert.False(coordinator.CanFlushProxyText());

        coordinator.EndReset();
        Assert.False(coordinator.IsResettingProxyText);
    }
}
