using Terminal.Tabs;

namespace Terminal.Tests;

public sealed class TerminalTabViewViewportTests
{
    private readonly TerminalViewportCoordinator _coordinator = new(autoFollowThreshold: 2);

    [Fact]
    public void ViewportSizeStartsWithTerminalDefaults()
    {
        Assert.Equal(120, _coordinator.Columns);
        Assert.Equal(30, _coordinator.Rows);
    }

    [Fact]
    public void UpdatingViewportSizeReportsOnlyRealChangesAndOwnsLatestSize()
    {
        Assert.False(_coordinator.UpdateSize(120, 30));

        Assert.True(_coordinator.UpdateSize(132, 41));
        Assert.Equal(132, _coordinator.Columns);
        Assert.Equal(41, _coordinator.Rows);

        Assert.False(_coordinator.UpdateSize(132, 41));
    }

    [Fact]
    public void ResizeDuringSessionCreationReachesSessionOnceAttached()
    {
        // The session is requested at the pre-restore size...
        _coordinator.SetSessionSize(120, 30);
        // ...and the window is restored to another size before it attaches.
        Assert.True(_coordinator.UpdateSize(150, 42));

        Assert.True(_coordinator.TryTakeSessionResize(out short columns, out short rows));
        Assert.Equal(150, columns);
        Assert.Equal(42, rows);

        // The view no longer changes size, but the session has already caught up.
        Assert.False(_coordinator.UpdateSize(150, 42));
        Assert.False(_coordinator.TryTakeSessionResize(out _, out _));
    }

    [Fact]
    public void SessionAtViewSizeNeedsNoResize()
    {
        _coordinator.SetSessionSize(120, 30);

        Assert.False(_coordinator.TryTakeSessionResize(out _, out _));
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(0.0005, 0, false)]
    [InlineData(0, -0.0005, false)]
    [InlineData(1, 0, true)]
    [InlineData(0, -1, true)]
    [InlineData(0.25, 0.25, true)]
    public void ShouldRefreshViewportSizeRespondsOnlyToMeaningfulViewportChanges(
        double viewportWidthChange,
        double viewportHeightChange,
        bool expected)
    {
        bool result = TerminalTabView.ShouldRefreshViewportSize(viewportWidthChange, viewportHeightChange);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(0, -23, 0, true)]     // the view got a row shorter: offset untouched
    [InlineData(0, 23, 0, true)]
    [InlineData(0, 0, 46, true)]      // the content grew without a render (folds)
    [InlineData(-23, 0, 0, false)]    // the reader scrolled
    [InlineData(-23, 23, -23, false)] // growing clamped the offset: it moved, so it is re-read
    [InlineData(0, 0, 0, false)]
    public void ResizeOnlyScrollChangeIsOneWhereTheOffsetDidNotMove(
        double verticalChange,
        double viewportHeightChange,
        double extentHeightChange,
        bool expected)
    {
        bool result = TerminalTabView.IsResizeOnlyScrollChange(verticalChange, viewportHeightChange, extentHeightChange);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void ResolveRestoredVerticalOffsetPinsAlternateScreenToTop()
    {
        double offset = _coordinator.ResolveRestoredVerticalOffset(
            isAlternateScreenActive: true,
            preservedDistanceFromBottom: 0,
            extentHeight: 1200,
            viewportHeight: 700);

        Assert.Equal(0, offset);
    }

    [Fact]
    public void ResolveRestoredVerticalOffsetFollowsPrimaryScreenBottom()
    {
        double offset = _coordinator.ResolveRestoredVerticalOffset(
            isAlternateScreenActive: false,
            preservedDistanceFromBottom: 0,
            extentHeight: 1200,
            viewportHeight: 700);

        Assert.Equal(500, offset);
    }

    [Fact]
    public void ResolveRestoredVerticalOffsetKeepsPinnedPrimaryScreenDistance()
    {
        _coordinator.StopFollowing();

        double offset = _coordinator.ResolveRestoredVerticalOffset(
            isAlternateScreenActive: false,
            preservedDistanceFromBottom: 120,
            extentHeight: 1200,
            viewportHeight: 700);

        Assert.Equal(380, offset);
    }

    [Fact]
    public void RestoreNearBottomResumesFollowingOutput()
    {
        _coordinator.StopFollowing();

        double offset = _coordinator.ResolveRestoredVerticalOffset(
            isAlternateScreenActive: false,
            preservedDistanceFromBottom: 2,
            extentHeight: 1200,
            viewportHeight: 700);

        Assert.Equal(500, offset);
        Assert.True(_coordinator.FollowOutput);
    }

    // Reading the scrollback pins the viewport, but sending input means the human is back at the
    // prompt: the next render has to land on the cursor. Without this, Ctrl+L clears the screen
    // while the viewport stays in the history, so the key looks like it did nothing.
    [Fact]
    public void ResumeFollowingBringsThePinnedViewportBackToTheLiveScreen()
    {
        _coordinator.StopFollowing();
        Assert.False(_coordinator.FollowOutput);

        _coordinator.ResumeFollowing();

        Assert.True(_coordinator.FollowOutput);
    }

    [Fact]
    public void ResumeFollowingMakesTheNextRestoreLandAtTheBottom()
    {
        _coordinator.StopFollowing();

        _coordinator.ResumeFollowing();
        double offset = _coordinator.ResolveRestoredVerticalOffset(
            isAlternateScreenActive: false,
            preservedDistanceFromBottom: 400,
            extentHeight: 1200,
            viewportHeight: 700);

        Assert.Equal(500, offset);
        Assert.True(_coordinator.FollowOutput);
    }

    [Fact]
    public void ResumeFollowingIsIdempotentWhileAlreadyFollowing()
    {
        Assert.True(_coordinator.FollowOutput);

        _coordinator.ResumeFollowing();

        Assert.True(_coordinator.FollowOutput);
    }

    [Fact]
    public void AlternateScreenAlwaysFollowsAndModeTransitionIsIdempotent()
    {
        _coordinator.StopFollowing();

        _coordinator.UpdateFollowState(isAlternateScreenActive: true, distanceFromBottom: 500);

        Assert.True(_coordinator.FollowOutput);
        Assert.True(_coordinator.SetAlternateScreenMode(active: true));
        Assert.False(_coordinator.SetAlternateScreenMode(active: true));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(2.001, false)]
    public void PrimaryScreenFollowStateUsesInclusiveBottomThreshold(
        double distanceFromBottom,
        bool expectedFollow)
    {
        _coordinator.UpdateFollowState(
            isAlternateScreenActive: false,
            distanceFromBottom);

        Assert.Equal(expectedFollow, _coordinator.FollowOutput);
    }

    [Fact]
    public void AlternateScreenModeCanTransitionBackToPrimary()
    {
        Assert.True(_coordinator.SetAlternateScreenMode(active: true));
        Assert.True(_coordinator.SetAlternateScreenMode(active: false));
        Assert.False(_coordinator.SetAlternateScreenMode(active: false));
    }

    [Fact]
    public void PrimaryRestoreReturnsToBottomAfterAlternateScreenRestore()
    {
        _coordinator.StopFollowing();
        Assert.Equal(0, _coordinator.ResolveRestoredVerticalOffset(
            isAlternateScreenActive: true,
            preservedDistanceFromBottom: 0,
            extentHeight: 700,
            viewportHeight: 700));

        double primaryOffset = _coordinator.ResolveRestoredVerticalOffset(
            isAlternateScreenActive: false,
            preservedDistanceFromBottom: 180,
            extentHeight: 1200,
            viewportHeight: 700);

        Assert.Equal(500, primaryOffset);
        Assert.True(_coordinator.FollowOutput);
    }
}
