using Terminal.Buffer;
using Terminal.Input;
using Terminal.Rendering;

namespace Terminal.Tabs;

internal enum TerminalMouseButton { None = 3, Left = 0, Middle = 1, Right = 2, Unsupported = -1 }
[Flags]
internal enum TerminalMouseModifiers { None = 0, Shift = 1, Control = 2, Alt = 4 }

internal sealed record TerminalMouseState(
    bool SupportsInput,
    TerminalMouseTrackingMode TrackingMode,
    TerminalMouseEncoding Encoding,
    bool AlternateScrollEnabled,
    bool IsAlternateScreenActive,
    string? AlternateScrollUpSequence,
    string? AlternateScrollDownSequence,
    TerminalMouseModifiers Modifiers);

internal sealed record TerminalMouseAction(bool Handled, byte[]? BytePayload = null, string? TextPayload = null);

internal sealed class TerminalMouseCoordinator
{
    private readonly TerminalWheelAccumulator _verticalWheel = new();
    private readonly TerminalWheelAccumulator _horizontalWheel = new();

    public bool IsLocalSelectionActive { get; private set; }

    public bool IsCaptureActive { get; private set; }

    public void BeginLocalSelection() => IsLocalSelectionActive = true;

    public bool EndLocalSelection()
    {
        bool wasActive = IsLocalSelectionActive;
        IsLocalSelectionActive = false;
        return wasActive;
    }

    public bool ShouldAttemptCapture(TerminalMouseState state) =>
        !IsCaptureActive && CanReport(state);

    public void CaptureSucceeded() => IsCaptureActive = true;

    public void CaptureLost() => IsCaptureActive = false;

    public bool ShouldAttemptRelease(bool force, bool hasPressedButton, bool isElementCaptured) =>
        (IsCaptureActive || isElementCaptured) && (force || !hasPressedButton);

    public void CaptureReleased() => IsCaptureActive = false;

    public TerminalMouseAction ResolveButton(
        TerminalMouseState state, TerminalMouseButton button, bool pressed, int column, int row)
    {
        if (!CanReport(state) || pressed && button == TerminalMouseButton.Unsupported ||
            state.TrackingMode == TerminalMouseTrackingMode.X10 && !pressed)
        {
            return Unhandled();
        }

        // SGR tells a release apart by its final character, so it keeps the number of the button
        // that went up; the older encodings have no such marker and report every release as 3.
        bool keepsButton = pressed ||
            state.Encoding == TerminalMouseEncoding.Sgr && button != TerminalMouseButton.Unsupported;
        int code = keepsButton ? (int)button : 3;
        return Encode(state, code, column, row, sgrRelease: !pressed);
    }

    public TerminalMouseAction ResolveMove(
        TerminalMouseState state, TerminalMouseButton pressedButton, int column, int row)
    {
        if (!CanReport(state) ||
            state.TrackingMode is TerminalMouseTrackingMode.X10 or TerminalMouseTrackingMode.Normal ||
            state.TrackingMode == TerminalMouseTrackingMode.ButtonEvent && pressedButton == TerminalMouseButton.None)
        {
            return Unhandled();
        }

        int code = (int)pressedButton + 32;
        return Encode(state, code, column, row, sgrRelease: false);
    }

    /// <summary>One report (or cursor key) per full notch. A delta that only adds to an unfinished notch is handled with no payload.</summary>
    public TerminalMouseAction ResolveWheel(TerminalMouseState state, int delta, int column, int row)
    {
        if (!state.SupportsInput)
        {
            return Unhandled();
        }

        if (state.TrackingMode != TerminalMouseTrackingMode.Off)
        {
            return EncodeWheel(state, delta > 0 ? 64 : 65, column, row, _verticalWheel.Add(delta));
        }

        if (!state.AlternateScrollEnabled || !state.IsAlternateScreenActive)
        {
            return Unhandled();
        }

        string? sequence = delta > 0
            ? state.AlternateScrollUpSequence
            : state.AlternateScrollDownSequence;
        if (sequence is null)
        {
            return Unhandled();
        }

        int repeats = Math.Abs(_verticalWheel.Add(delta));
        return repeats == 0 ? new(true) : new(true, TextPayload: string.Concat(Enumerable.Repeat(sequence, repeats)));
    }

    /// <summary>
    /// 横のホイール（チルトホイール・タッチパッドの横の動き。Win32 の <c>WM_MOUSEHWHEEL</c>）を、アプリがマウスを報告させているときだけ
    /// xterm のボタン 6／7（66＝左・67＝右）として送る。iTerm2・kitty・WezTerm と同じ符号で、Claude Code の全画面表示はこれで幅の広い表を横に送る。
    /// マウスを報告させていなければ扱わない（端末の履歴は折り返しているので横に送るものが無い）。<paramref name="delta"/> は正が右。
    /// </summary>
    public TerminalMouseAction ResolveHorizontalWheel(TerminalMouseState state, int delta, int column, int row)
    {
        if (delta == 0 || !CanReport(state))
        {
            return Unhandled();
        }

        return EncodeWheel(state, delta > 0 ? 67 : 66, column, row, _horizontalWheel.Add(delta));
    }

    private static TerminalMouseAction EncodeWheel(TerminalMouseState state, int code, int column, int row, int notches)
    {
        if (notches == 0)
        {
            return new(true);
        }

        byte[] report = Encode(state, code, column, row, sgrRelease: false).BytePayload!;
        return new(true, Enumerable.Repeat(report, Math.Abs(notches)).SelectMany(bytes => bytes).ToArray());
    }

    private static bool CanReport(TerminalMouseState state) =>
        state.SupportsInput && state.TrackingMode != TerminalMouseTrackingMode.Off;

    private static TerminalMouseAction Encode(
        TerminalMouseState state, int code, int column, int row, bool sgrRelease)
    {
        // X10 compatibility mode predates modifier reporting: the button byte is the button alone.
        if (state.TrackingMode != TerminalMouseTrackingMode.X10)
        {
            code += GetModifierBits(state.Modifiers);
        }

        return new(true, TerminalInputEncoder.EncodeMouseSequence(state.Encoding, code, column, row, sgrRelease));
    }

    private static int GetModifierBits(TerminalMouseModifiers modifiers)
    {
        int bits = 0;
        if (modifiers.HasFlag(TerminalMouseModifiers.Shift)) bits |= 4;
        if (modifiers.HasFlag(TerminalMouseModifiers.Alt)) bits |= 8;
        if (modifiers.HasFlag(TerminalMouseModifiers.Control)) bits |= 16;
        return bits;
    }

    private static TerminalMouseAction Unhandled() => new(false);
}
