using System.Windows;

using Terminal.Buffer;

namespace Terminal.Tests;

public sealed class TerminalViewportSizingTests
{
    [Fact]
    public void ResolveViewportSizeSubtractsBorderAndPaddingWithoutScrollViewerViewport()
    {
        Size viewport = TerminalViewportSizing.ResolveViewportSize(
            new Size(800, 600),
            new Thickness(1),
            new Thickness(12));

        Assert.Equal(774, viewport.Width);
        Assert.Equal(574, viewport.Height);
    }

    [Fact]
    public void ResolveViewportSizePrefersMeasuredScrollViewerViewport()
    {
        Size viewport = TerminalViewportSizing.ResolveViewportSize(
            new Size(800, 600),
            new Thickness(1),
            new Thickness(12),
            new Size(752, 548));

        Assert.Equal(752, viewport.Width);
        Assert.Equal(548, viewport.Height);
    }

    [Fact]
    public void ResolveScrollViewerViewportSizePrefersViewportOverActualSize()
    {
        Size viewport = TerminalViewportSizing.ResolveScrollViewerViewportSize(
            new Size(783, 542),
            new Size(800, 560),
            new Size(800, 560),
            new Thickness(0));

        Assert.Equal(783, viewport.Width);
        Assert.Equal(542, viewport.Height);
    }

    [Fact]
    public void ResolveScrollViewerViewportSizeSubtractsContentPadding()
    {
        Size viewport = TerminalViewportSizing.ResolveScrollViewerViewportSize(
            new Size(783, 542),
            new Size(800, 560),
            new Size(800, 560),
            new Thickness(10, 4, 12, 6));

        Assert.Equal(761, viewport.Width);
        Assert.Equal(532, viewport.Height);
    }

    [Fact]
    public void ResolveScrollViewerViewportSizeFallsBackToActualSizeWhenViewportIsInvalid()
    {
        Size viewport = TerminalViewportSizing.ResolveScrollViewerViewportSize(
            new Size(0, double.NaN),
            new Size(800, 560),
            new Size(800, 560),
            new Thickness(10, 4, 12, 6));

        Assert.Equal(778, viewport.Width);
        Assert.Equal(550, viewport.Height);
    }

    [Fact]
    public void ResolveScrollViewerViewportSizeClampsStaleViewportToHostSize()
    {
        Size viewport = TerminalViewportSizing.ResolveScrollViewerViewportSize(
            new Size(900, 542),
            new Size(900, 560),
            new Size(720, 560),
            new Thickness(10, 4, 12, 6));

        Assert.Equal(698, viewport.Width);
        Assert.Equal(532, viewport.Height);
    }

    [Fact]
    public void ResolveScrollViewerViewportSizeFallsBackToHostSizeWhenViewportAndActualSizeAreInvalid()
    {
        Size viewport = TerminalViewportSizing.ResolveScrollViewerViewportSize(
            new Size(0, double.NaN),
            new Size(0, 0),
            new Size(720, 560),
            new Thickness(10, 4, 12, 6));

        Assert.Equal(698, viewport.Width);
        Assert.Equal(550, viewport.Height);
    }

    [Fact]
    public void CalculateCellCountUsesViewportExtentAndFallsBackForInvalidValues()
    {
        Assert.Equal<short>(36, TerminalViewportSizing.CalculateCellCount(576, 16, fallback: 30, min: 10, max: 300));
        Assert.Equal<short>(30, TerminalViewportSizing.CalculateCellCount(0, 16, fallback: 30, min: 10, max: 300));
        Assert.Equal<short>(120, TerminalViewportSizing.CalculateCellCount(double.NaN, 8, fallback: 120, min: 20, max: 500));
    }
}
