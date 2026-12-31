using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using Terminal.Rendering;

namespace Terminal.Tabs;

/// <summary>
/// コピーモード（Ctrl+Shift+X）：キーボードだけで過去の出力の中を動き、選んでコピーする。動きは vim のもの。
/// 入っている間は表示だけを凍らせる（出力はバッファへ流れ続ける）ので、流れる出力で位置や選択がずれない。
/// 抜けると、溜まった出力を描いて入力の行へ戻る。
/// </summary>
public partial class TerminalTabView
{
    private TerminalCopyModeState? _copyMode;
    private string _copyModeQuery = string.Empty;
    private bool _copyModeSearchForward = true;
    private long _copyModeRemovedLines;

    /// <summary>コピーモードに入っているか。</summary>
    internal bool IsCopyModeActive => _copyMode is not null;

    /// <summary>コピーモードに入る。読む行が無ければ入らずに false。</summary>
    public bool EnterCopyMode()
    {
        if (_copyMode is not null)
        {
            return true;
        }

        CloseFindPanel();
        CloseHistoryPanel();
        ExitHintMode();
        RenderTerminal(); // 凍らせる前に、今の出力まで描いておく
        TerminalSurfaceControl surface = CurrentSurface;
        if (surface.LineCount == 0)
        {
            return false;
        }

        // 遡って読んでいるなら見えている最後の行、そうでなければ入力の行から始める。
        int cursorLine = ResolveRenderedCursorLine(
            _terminalBuffer.CursorRow,
            _terminalBuffer.ScrollbackLineCount - _foldMap.HiddenLineCount,
            _terminalBuffer.IsAlternateScreenActive,
            surface.LineCount);
        IReadOnlyList<(int LineIndex, string Text)> visible = surface.GetVisibleLineTexts();
        int startLine = visible.Count > 0 ? Math.Clamp(cursorLine, visible[0].LineIndex, visible[^1].LineIndex) : cursorLine;
        int startIndex = startLine == cursorLine
            ? ((ITerminalCopyModeText)surface).GetTextIndexAtColumn(startLine, _terminalBuffer.CursorColumn)
            : 0;

        surface.ClearSelection();
        _copyModeRemovedLines = _terminalBuffer.RemovedHeadLineCount;
        _copyMode = new TerminalCopyModeState(surface, new TerminalTextPosition(startLine, startIndex));
        // 日本語入力が入ったままでも、h や j がかなにならずに動く。
        InputMethod.SetIsInputMethodEnabled(TerminalInputProxy, false);
        CopyModeOverlay.Visibility = Visibility.Visible;
        CopyModeSearchPanel.Visibility = Visibility.Collapsed;
        UpdateStickyCommand();
        FocusTerminalInput();
        ShowCopyModeState();
        return true;
    }

    /// <summary>コピーせずにコピーモードを抜け、入力の行へ戻る。</summary>
    internal void ExitCopyMode()
    {
        if (_copyMode is null)
        {
            return;
        }

        bool searching = CopyModeSearchBox.IsKeyboardFocusWithin;
        _copyMode = null;
        InputMethod.SetIsInputMethodEnabled(TerminalInputProxy, true);
        CopyModeOverlay.Visibility = Visibility.Collapsed;
        TerminalOutput.ClearSelection();
        _viewportState.ResumeFollowing();
        RequestDocumentRender(immediate: true);
        UpdateStickyCommand();
        QueueOverlayStateUpdate();
        if (searching)
        {
            FocusTerminalInput();
        }
    }

    private void ShowCopyModeState(string? message = null)
    {
        if (_copyMode is not { } mode)
        {
            return;
        }

        TerminalOutput.ShowCopyMode(mode.Cursor, mode.SelectedRange);
        ShowCopyModeMessage(message);
        QueueOverlayStateUpdate();
    }

    private void ShowCopyModeMessage(string? message) =>
        CopyModeHintText.Text = message ?? (TerminalOutput.HasSelection || _copyMode?.SelectedRange is not null
            ? "y コピー　Esc 選択をやめる"
            : "v 選択　/ 検索　Esc 終了");

    /// <summary>コピーモードの間はキーをすべて受け取る（シェルへは何も届かない）。</summary>
    private void HandleCopyModeKey(KeyEventArgs e, Key key, ModifierKeys modifiers)
    {
        if (_copyMode is not { } mode)
        {
            return;
        }

        if (CopyModeSearchBox.IsKeyboardFocusWithin)
        {
            HandleCopyModeSearchKey(e);
            return;
        }

        // Alt+F4 などウィンドウの操作は止めない。
        if ((modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) != 0)
        {
            return;
        }

        e.Handled = true;
        if (_keyBindings.Matches("CopyMode", key, modifiers))
        {
            ExitCopyMode();
            return;
        }

        if (_keyBindings.Matches("Copy", key, modifiers))
        {
            CopyFromCopyMode();
            return;
        }

        bool control = (modifiers & ModifierKeys.Control) != 0;
        TerminalCopyModeKey named = MapCopyModeKey(key);
        char character = named != TerminalCopyModeKey.None ? '\0' : ResolveCopyModeCharacter(key, modifiers);
        if (named == TerminalCopyModeKey.None && character == '\0')
        {
            return;
        }

        // マウスで選んだ範囲も、y でコピーし Esc で外せる。
        if (mode.Selection == TerminalCopyModeSelection.None && TerminalOutput.HasSelection)
        {
            if (character == 'y' && !control || character == 'c' && control)
            {
                CopyFromCopyMode();
                return;
            }

            if (named == TerminalCopyModeKey.Escape)
            {
                ShowCopyModeState();
                return;
            }
        }

        var (_, charHeight) = MeasureCharacterCell();
        int pageRows = Math.Max(1, (int)(TerminalOutput.ViewportHeight / Math.Max(1, charHeight)) - 1);
        switch (mode.HandleKey(named, character, control, pageRows))
        {
            case TerminalCopyModeResult.Copy:
                ShowCopyModeState();
                CopyFromCopyMode();
                break;
            case TerminalCopyModeResult.Exit:
                ExitCopyMode();
                break;
            case TerminalCopyModeResult.SearchForward:
                OpenCopyModeSearch(forward: true);
                break;
            case TerminalCopyModeResult.SearchBackward:
                OpenCopyModeSearch(forward: false);
                break;
            case TerminalCopyModeResult.NextMatch:
                MoveToCopyModeMatch(_copyModeSearchForward);
                break;
            case TerminalCopyModeResult.PreviousMatch:
                MoveToCopyModeMatch(!_copyModeSearchForward);
                break;
            default:
                ShowCopyModeState();
                break;
        }
    }

    private void CopyFromCopyMode()
    {
        if (!TerminalOutput.HasSelection)
        {
            ShowCopyModeMessage("選択がありません　v で選択");
            return;
        }

        if (CopySelectionToClipboard())
        {
            ExitCopyMode();
        }
        else
        {
            ShowCopyModeMessage("コピーできませんでした　もう一度 y");
        }
    }

    private void OpenCopyModeSearch(bool forward)
    {
        _copyModeSearchForward = forward;
        CopyModeSearchPrefix.Text = forward ? "/" : "?";
        CopyModeSearchBox.Clear();
        CopyModeSearchPanel.Visibility = Visibility.Visible;
        CopyModeHintText.Visibility = Visibility.Collapsed;
        CopyModeSearchBox.Focus();
    }

    private void CloseCopyModeSearch()
    {
        CopyModeSearchPanel.Visibility = Visibility.Collapsed;
        CopyModeHintText.Visibility = Visibility.Visible;
        FocusTerminalInput();
    }

    private void HandleCopyModeSearchKey(KeyEventArgs e)
    {
        // 変換中の Enter・Esc は IME のもの（e.Key は ImeProcessed になる）。
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                string query = CopyModeSearchBox.Text;
                CloseCopyModeSearch();
                if (query.Length > 0)
                {
                    _copyModeQuery = query;
                }

                MoveToCopyModeMatch(_copyModeSearchForward);
                break;
            case Key.Escape:
                e.Handled = true;
                CloseCopyModeSearch();
                break;
        }
    }

    private void MoveToCopyModeMatch(bool forward)
    {
        if (_copyMode is not { } mode)
        {
            return;
        }

        if (_copyModeQuery.Length == 0)
        {
            ShowCopyModeState();
            return;
        }

        // 小文字だけなら大小を区別しない（vim の smartcase）。
        IReadOnlyList<TerminalMatch> matches = TerminalOutput.FindMatches(
            _copyModeQuery,
            _copyModeQuery.Any(char.IsUpper) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        int index = TerminalCopyModeState.FindMatch(matches, mode.Cursor, forward);
        if (index < 0)
        {
            ShowCopyModeState($"「{_copyModeQuery}」は見つかりません");
            return;
        }

        mode.MoveTo(new TerminalTextPosition(matches[index].LineIndex, matches[index].Column));
        ShowCopyModeState($"{_copyModeQuery}　{index + 1}/{matches.Count}");
    }

    /// <summary>マウスで押した所へカーソルを移す。ドラッグで選んだ範囲はそのまま残す。</summary>
    private void SyncCopyModeToMouse(MouseButtonEventArgs e)
    {
        if (_copyMode is not { } mode || e.ChangedButton != MouseButton.Left ||
            !TerminalOutput.TryGetTextPositionFromPoint(e.GetPosition(TerminalOutput), out int line, out int index))
        {
            return;
        }

        mode.ClearSelection();
        mode.MoveTo(new TerminalTextPosition(line, index));
        ShowCopyModeMessage(null);
        QueueOverlayStateUpdate();
    }

    /// <summary>コピーモードのカーソル。シェルのカーソルの代わりに、同じ重ね表示をアクセント色で使う。</summary>
    private void UpdateCopyModeCursorOverlay(double contentLeft, double contentTop, double charWidth, double charHeight, Rect viewportBounds)
    {
        TerminalTextPosition cursor = _copyMode!.Cursor;
        var text = (ITerminalCopyModeText)TerminalOutput;
        if (cursor.LineIndex >= text.LineCount)
        {
            TerminalCursorOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        int column = text.GetCellColumn(cursor.LineIndex, cursor.TextIndex);
        int nextColumn = TerminalOutput.GetTrailingCellColumn(cursor.LineIndex, cursor.TextIndex);
        double top = contentTop + (cursor.LineIndex * charHeight);
        if (top + charHeight <= viewportBounds.Top || top >= viewportBounds.Bottom)
        {
            TerminalCursorOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        Color fill = (TryFindResource("HistoryPopupAccentBrush") as SolidColorBrush)?.Color ?? BlockCursorFillColor;
        TerminalCursorOverlay.Width = Math.Ceiling(charWidth * Math.Clamp(nextColumn - column, 1, 2));
        TerminalCursorOverlay.Height = Math.Ceiling(charHeight);
        TerminalCursorOverlay.Background = Brushes.Transparent;
        TerminalCursorOverlay.BorderThickness = new Thickness(0);
        TerminalCursorCell.Show(TerminalOutput, cursor.LineIndex, column, fill);
        TerminalCursorCell.Visibility = Visibility.Visible;
        Canvas.SetLeft(TerminalCursorOverlay, contentLeft + (column * charWidth));
        Canvas.SetTop(TerminalCursorOverlay, top);
        TerminalCursorOverlay.Visibility = Visibility.Visible;
    }

    private static TerminalCopyModeKey MapCopyModeKey(Key key) => key switch
    {
        Key.Escape => TerminalCopyModeKey.Escape,
        Key.Left => TerminalCopyModeKey.Left,
        Key.Right => TerminalCopyModeKey.Right,
        Key.Up => TerminalCopyModeKey.Up,
        Key.Down => TerminalCopyModeKey.Down,
        Key.Home => TerminalCopyModeKey.Home,
        Key.End => TerminalCopyModeKey.End,
        Key.PageUp => TerminalCopyModeKey.PageUp,
        Key.PageDown => TerminalCopyModeKey.PageDown,
        _ => TerminalCopyModeKey.None
    };

    /// <summary>キーが打つ文字。記号の場所はキーボードの配列で違うので、Windows に聞く。</summary>
    private static char ResolveCopyModeCharacter(Key key, ModifierKeys modifiers)
    {
        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        if (key is >= Key.A and <= Key.Z)
        {
            char letter = (char)('a' + (key - Key.A));
            return shift ? char.ToUpperInvariant(letter) : letter;
        }

        if ((modifiers & ModifierKeys.Control) != 0)
        {
            return '\0';
        }

        int virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey == 0)
        {
            return '\0';
        }

        var state = new byte[256];
        if (shift)
        {
            state[0x10] = 0x80;
        }

        var text = new StringBuilder(8);
        const uint keepKeyboardState = 1 << 2;
        nint layout = GetKeyboardLayout(0);
        int length = ToUnicodeEx((uint)virtualKey, MapVirtualKeyEx((uint)virtualKey, 0, layout), state, text, text.Capacity, keepKeyboardState, layout);
        return length == 1 && !char.IsControl(text[0]) ? text[0] : '\0';
    }

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint threadId);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyEx(uint code, uint mapType, nint layout);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(
        uint virtualKey, uint scanCode, byte[] keyState, StringBuilder buffer, int bufferSize, uint flags, nint layout);
}
