using System.Windows;

namespace Terminal.Rendering;

internal sealed class TerminalScrollState
{
    private const double CloseTolerance = 0.01;

    public double ExtentWidth { get; private set; }
    public double ExtentHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double ViewportFloorWidth { get; private set; }
    public double ViewportFloorHeight { get; private set; }
    public double HorizontalOffset { get; private set; }
    public double VerticalOffset { get; private set; }

    public bool SetViewportFloor(double width, double height)
    {
        double nextWidth = NormalizeFinitePositive(width);
        double nextHeight = NormalizeFinitePositive(height);
        if (AreClose(ViewportFloorWidth, nextWidth) && AreClose(ViewportFloorHeight, nextHeight))
        {
            return false;
        }

        ViewportFloorWidth = nextWidth;
        ViewportFloorHeight = nextHeight;
        return true;
    }

    public bool SetViewport(double width, double height)
    {
        double nextWidth = NormalizeViewport(width);
        double nextHeight = NormalizeViewport(height);
        if (AreClose(ViewportWidth, nextWidth) && AreClose(ViewportHeight, nextHeight))
        {
            return false;
        }

        bool wasAtBottom = IsAtBottom;
        ViewportWidth = nextWidth;
        ViewportHeight = nextHeight;
        KeepBottom(wasAtBottom);
        return true;
    }

    public bool UpdateMetrics(TerminalScrollContentMetrics content)
    {
        double previousWidth = ExtentWidth;
        double previousHeight = ExtentHeight;
        bool wasAtBottom = IsAtBottom;
        ExtentWidth = Math.Max(
            ViewportFloorWidth,
            content.PaddingLeft + content.PaddingRight + (content.MaximumCellLength * content.CellWidth));
        ExtentHeight = Math.Max(
            ViewportFloorHeight,
            content.PaddingTop + content.PaddingBottom + (content.LineCount * content.CellHeight) +
            ComputeSubCellViewportRemainder(content.CellHeight, content.PaddingTop, content.PaddingBottom));
        CoerceOffsets();
        KeepBottom(wasAtBottom);
        return !AreClose(previousWidth, ExtentWidth) || !AreClose(previousHeight, ExtentHeight);
    }

    /// <summary>The view shows the last row of content that is taller than the view: the offset is
    /// at its maximum. Content that fits (nothing to scroll yet) is not "at the bottom"; it stays at
    /// the top as it grows, and following new output there is the owner's call.</summary>
    private bool IsAtBottom
    {
        get
        {
            double maxOffset = ExtentHeight - ViewportHeight;
            return maxOffset > CloseTolerance && VerticalOffset >= maxOffset - CloseTolerance;
        }
    }

    /// <summary>
    /// A view that showed the last row keeps showing it when the viewport or the content changes
    /// size. Without this the offset stays where it was: shrinking the view (dragging a window
    /// edge) pushes the bottom rows out under it, and a reflow that adds rows leaves the prompt
    /// below the view until the owner scrolls again - which it does through the ScrollViewer, whose
    /// queued scroll lands a frame later, so every resize step drew the prompt a row too high and
    /// then jumped. Re-anchoring here happens inside the same measure/arrange, before the frame.
    /// </summary>
    private void KeepBottom(bool wasAtBottom)
    {
        if (wasAtBottom)
        {
            VerticalOffset = Math.Max(0, ExtentHeight - ViewportHeight);
        }
    }

    public bool SetHorizontalOffset(double offset)
    {
        double next = Math.Clamp(offset, 0, Math.Max(0, ExtentWidth - ViewportWidth));
        bool changed = !AreClose(HorizontalOffset, next);
        HorizontalOffset = changed ? next : HorizontalOffset;
        return changed;
    }

    public bool SetVerticalOffset(double offset)
    {
        double next = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        bool changed = !AreClose(VerticalOffset, next);
        VerticalOffset = changed ? next : VerticalOffset;
        return changed;
    }

    public bool MoveHorizontal(TerminalScrollDelta kind, double cellSize, int wheelLines = 0) =>
        SetHorizontalOffset(HorizontalOffset + ResolveDelta(kind, cellSize, ViewportWidth, wheelLines));

    public bool MoveVertical(TerminalScrollDelta kind, double cellSize, int wheelLines = 0) =>
        SetVerticalOffset(VerticalOffset + ResolveDelta(kind, cellSize, ViewportHeight, wheelLines));

    /// <summary>Scrolls just far enough to show <paramref name="target"/>. True when the view moved.</summary>
    public bool MakeVisible(Rect target)
    {
        bool horizontal = SetHorizontalOffset(OffsetToShow(HorizontalOffset, ViewportWidth, target.Left, target.Right));
        bool vertical = SetVerticalOffset(OffsetToShow(VerticalOffset, ViewportHeight, target.Top, target.Bottom));
        return horizontal || vertical;
    }

    private static double OffsetToShow(double offset, double viewport, double start, double end) =>
        start < offset ? start : end > offset + viewport ? end - viewport : offset;

    public TerminalScrollLineWindow GetLineWindow(
        int lineCount,
        double cellHeight,
        double paddingTop)
    {
        if (lineCount <= 0 || !double.IsFinite(cellHeight) || cellHeight <= 0)
        {
            return new(0, -1, 0, -1);
        }

        int first = Math.Max(0, (int)Math.Floor(Math.Max(0, VerticalOffset - paddingTop) / cellHeight));
        int last = Math.Min(
            lineCount - 1,
            (int)Math.Ceiling(Math.Max(0, (VerticalOffset - paddingTop) + ViewportHeight) / cellHeight));
        int span = Math.Max(0, last - first + 1);
        return new(first, last, first - span, last + span);
    }

    public (double Width, double Height) ResolveViewport(double width, double height) => (
        double.IsInfinity(width) ? ViewportFloorWidth : Math.Max(width, ViewportFloorWidth),
        double.IsInfinity(height) ? ViewportFloorHeight : Math.Max(height, ViewportFloorHeight));

    internal static bool AreClose(double left, double right) => Math.Abs(left - right) < CloseTolerance;

    private static double NormalizeFinitePositive(double value) =>
        double.IsFinite(value) && value > 0 ? value : 0;

    private static double NormalizeViewport(double value) =>
        double.IsInfinity(value) ? 0 : Math.Max(0, value);

    private void CoerceOffsets()
    {
        HorizontalOffset = Math.Clamp(HorizontalOffset, 0, Math.Max(0, ExtentWidth - ViewportWidth));
        VerticalOffset = Math.Clamp(VerticalOffset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
    }

    private double ComputeSubCellViewportRemainder(double cellHeight, double paddingTop, double paddingBottom)
    {
        if (cellHeight <= 0)
        {
            return 0;
        }

        double contentHeight = ViewportHeight - paddingTop - paddingBottom;
        if (contentHeight <= 0)
        {
            return 0;
        }

        double rows = contentHeight / cellHeight;
        double fraction = rows - Math.Floor(rows);
        return fraction < 1e-6 || fraction > 1 - 1e-6 ? 0 : fraction * cellHeight;
    }

    private static double ResolveDelta(TerminalScrollDelta kind, double cellSize, double viewport, int wheelLines) => kind switch
    {
        TerminalScrollDelta.LineBackward => -cellSize,
        TerminalScrollDelta.LineForward => cellSize,
        TerminalScrollDelta.PageBackward => -viewport,
        TerminalScrollDelta.PageForward => viewport,
        TerminalScrollDelta.WheelBackward => -(wheelLines * cellSize),
        TerminalScrollDelta.WheelForward => wheelLines * cellSize,
        _ => 0
    };
}

internal enum TerminalScrollDelta
{
    LineBackward,
    LineForward,
    PageBackward,
    PageForward,
    WheelBackward,
    WheelForward
}

internal readonly record struct TerminalScrollContentMetrics(
    int MaximumCellLength,
    int LineCount,
    double CellWidth,
    double CellHeight,
    double PaddingLeft,
    double PaddingTop,
    double PaddingRight,
    double PaddingBottom);

internal readonly record struct TerminalScrollLineWindow(
    int FirstVisibleLine,
    int LastVisibleLine,
    int CacheStartLine,
    int CacheEndLine);
