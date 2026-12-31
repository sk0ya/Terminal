using System.Windows;

namespace Terminal.Buffer;

internal static class TerminalViewportSizing
{
    /// <summary>The size of the text area: what the scroll viewer measured, or the control less its border and padding.</summary>
    public static Size ResolveViewportSize(Size actualSize, Thickness border, Thickness padding, Size scrollViewerViewportSize = default)
    {
        return new Size(
            Extent(scrollViewerViewportSize.Width, actualSize.Width - border.Left - border.Right - padding.Left - padding.Right),
            Extent(scrollViewerViewportSize.Height, actualSize.Height - border.Top - border.Bottom - padding.Top - padding.Bottom));

        static double Extent(double measured, double fallback) => IsFinitePositive(measured) ? measured : Math.Max(0, fallback);
    }

    /// <summary>The scroll viewer's viewport less the padding. A stale one is cut to the host; before layout the actual size stands in.</summary>
    public static Size ResolveScrollViewerViewportSize(Size viewportSize, Size actualSize, Size hostSize, Thickness contentPadding)
    {
        double horizontal = contentPadding.Left + contentPadding.Right;
        double vertical = contentPadding.Top + contentPadding.Bottom;
        return new Size(
            Extent(viewportSize.Width, actualSize.Width, hostSize.Width, horizontal),
            Extent(viewportSize.Height, actualSize.Height, hostSize.Height, vertical));

        static double Extent(double viewport, double actual, double host, double padding)
        {
            double hostContent = Math.Max(0, host - padding);
            if (IsFinitePositive(viewport))
            {
                double content = Math.Max(0, viewport - padding);
                return IsFinitePositive(hostContent) ? Math.Min(content, hostContent) : content;
            }

            return IsFinitePositive(actual - padding) ? actual - padding : hostContent;
        }
    }

    public static short CalculateCellCount(double viewportExtent, double cellExtent, short fallback, short min, short max) =>
        IsFinitePositive(viewportExtent) && IsFinitePositive(cellExtent)
            ? (short)Math.Clamp((int)(viewportExtent / cellExtent), min, max)
            : fallback;

    private static bool IsFinitePositive(double value) => value > 0 && double.IsFinite(value);
}
