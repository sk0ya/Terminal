using System.Windows;
using System.Windows.Input;

using Terminal.Buffer;

namespace Terminal.Tabs;

/// <summary>
/// プロンプトで入力しているコマンドの中をクリックすると、カーソルをそこへ動かす。
/// 入力待ちだと分かるシェル統合（OSC 133）のあるシェルだけで働き、位置の差を左右キーにして送る。
/// </summary>
public partial class TerminalTabView
{
    private Point? _promptClickPoint;

    /// <summary>押した時点で、これがカーソルを動かすクリックになりうるかを覚える。</summary>
    private void ArmPromptClick(MouseButtonEventArgs e)
    {
        // 端末へ焦点を移すためのクリックと、選択を外すためのクリックでは動かさない。
        _promptClickPoint = e.ChangedButton == MouseButton.Left &&
            e.ClickCount == 1 &&
            Keyboard.Modifiers == ModifierKeys.None &&
            TerminalInputProxy.IsKeyboardFocused &&
            !TerminalOutput.HasSelection &&
            IsWaitingAtPrompt()
                ? e.GetPosition(TerminalOutput)
                : null;
    }

    private void CompletePromptClick(MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _promptClickPoint is not { } pressed)
        {
            return;
        }

        _promptClickPoint = null;
        Point released = e.GetPosition(TerminalOutput);
        if (Math.Abs(released.X - pressed.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(released.Y - pressed.Y) >= SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        if (!TerminalOutput.TryGetTextPositionFromPoint(pressed, out int displayLine, out _))
        {
            return;
        }

        // 最後の行より下の余白は、いちばん近い行として返ってくる。余白を押しただけでは動かさない。
        var (charWidth, charHeight) = MeasureCharacterCell();
        double contentBottom = TerminalOutput.Padding.Top +
            (TerminalOutput.LineCount * charHeight) - TerminalOutput.VerticalOffset;
        if (pressed.Y >= contentBottom)
        {
            return;
        }

        int column = (int)(Math.Max(0, pressed.X - TerminalOutput.Padding.Left) / charWidth);
        MovePromptCursorTo(DisplayToBufferLine(displayLine), column);
    }

    private bool IsWaitingAtPrompt() =>
        IsShellIntegrationActive &&
        !_isShellCommandExecuting &&
        SupportsTerminalInput() &&
        !_terminalBuffer.IsAlternateScreenActive &&
        _terminalBuffer.MouseTrackingMode == TerminalMouseTrackingMode.Off;

    /// <summary>入力中のコマンドの中の指したマスへカーソルを動かす。動かすキーを送ったら true。</summary>
    internal bool MovePromptCursorTo(int bufferLine, int column)
    {
        if (!IsWaitingAtPrompt() ||
            _terminalBuffer.CountPromptCursorSteps(bufferLine, column) is not { } steps ||
            steps == 0)
        {
            return false;
        }

        Key key = steps > 0 ? Key.Right : Key.Left;
        if (EncodeKeyForMirror(key, ModifierKeys.None) is not { } sequence)
        {
            return false;
        }

        int count = Math.Abs(steps);
        if (!SendTerminalInput(string.Concat(Enumerable.Repeat(sequence, count))))
        {
            return false;
        }

        // 一斉入力の相手には、キーを 1 つずつ押したのと同じに伝える（相手の側の符号で送り直される）。
        for (int index = 0; index < count; index++)
        {
            RaiseUserInputSent(sequence, TerminalInputOrigin.FromKey(key, ModifierKeys.None));
        }

        return true;
    }
}
