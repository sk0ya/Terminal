using System;
using System.Windows;
using System.Windows.Interop;

namespace Terminal.Tabs;

/// <summary>
/// The horizontal wheel (a tilt wheel, a touchpad's sideways swipe). WPF raises no event for <c>WM_MOUSEHWHEEL</c>, so the view
/// listens on its window's message hook while it is loaded, and reports the tilt to an application that tracks the mouse as
/// xterm buttons 6/7 (Claude Code's fullscreen view scrolls wide tables and code blocks sideways with them).
/// </summary>
public partial class TerminalTabView
{
    private const int WmMouseHWheel = 0x020E;

    private HwndSource? _horizontalWheelSource;

    private void AttachHorizontalWheelHook(object sender, RoutedEventArgs e)
    {
        if (PresentationSource.FromVisual(this) is not HwndSource source || ReferenceEquals(source, _horizontalWheelSource))
        {
            return;
        }

        DetachHorizontalWheelHook(sender, e);
        _horizontalWheelSource = source;
        source.AddHook(OnHorizontalWheelMessage);
    }

    private void DetachHorizontalWheelHook(object sender, RoutedEventArgs e)
    {
        _horizontalWheelSource?.RemoveHook(OnHorizontalWheelMessage);
        _horizontalWheelSource = null;
    }

    private IntPtr OnHorizontalWheelMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmMouseHWheel || handled || IsCopyModeActive || !TerminalScrollHost.IsVisible)
        {
            return IntPtr.Zero;
        }

        // Every terminal in the window hooks the same window; only the one under the pointer answers.
        var screen = new Point(unchecked((short)(long)lParam), unchecked((short)((long)lParam >> 16)));
        Point position;
        try
        {
            position = TerminalScrollHost.PointFromScreen(screen);
        }
        catch (InvalidOperationException)
        {
            return IntPtr.Zero;
        }

        if (position.X < 0 || position.Y < 0 || position.X >= TerminalScrollHost.ActualWidth || position.Y >= TerminalScrollHost.ActualHeight)
        {
            return IntPtr.Zero;
        }

        int delta = unchecked((short)((long)wParam >> 16));
        int column, row;
        if (_terminalBuffer.MousePixelMode)
        {
            GetMousePixel(position, out column, out row);
        }
        else if (!TryGetMouseCell(position, out column, out row))
        {
            return IntPtr.Zero;
        }

        if (ExecuteMouseAction(_mouseState.ResolveHorizontalWheel(BuildMouseState(), delta, column, row)))
        {
            handled = true;
        }

        return IntPtr.Zero;
    }
}
