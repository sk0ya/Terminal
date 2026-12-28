using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

using Terminal.Rendering;

namespace Terminal.Tabs;

/// <summary>
/// Hint mode (Quick Select, Ctrl+Shift+Space): URLs, paths, hashes and the like on screen get
/// short labels painted over them; typing a label copies that text, Shift+label also pastes it at
/// the prompt. Space switches to opening: a label then opens the file or URL, as Ctrl+click does.
/// Escape, or any other key, leaves the mode.
/// </summary>
public partial class TerminalTabView
{
    private TerminalHintSelection? _hintSelection;

    private DispatcherTimer? _hintNoticeTimer;

    /// <summary>Whether hint mode is showing labels.</summary>
    public bool IsHintModeActive => _hintSelection is not null;

    /// <summary>
    /// Labels the copyable targets in the viewport. Returns false (and stays out of hint mode) when
    /// there is nothing to label.
    /// </summary>
    public bool EnterHintMode()
    {
        ExitCopyMode();
        IReadOnlyList<TerminalHint> hints = TerminalHintFinder.Find(CurrentSurface.GetVisibleLineTexts());
        if (hints.Count == 0)
        {
            ShowHintNotice("画面にパスや URL がありません");
            return false;
        }

        CloseFindPanel();
        CloseHistoryPanel();
        _hintNoticeTimer?.Stop();
        _hintSelection = new TerminalHintSelection(hints);
        // 日本語入力が入ったままでも、札の文字がかなにならない。
        InputMethod.SetIsInputMethodEnabled(TerminalInputProxy, false);
        FocusTerminalInput();
        UpdateHintOverlay();
        return true;
    }

    /// <summary>Leaves hint mode without choosing anything.</summary>
    public void ExitHintMode()
    {
        if (_hintSelection is null)
        {
            return;
        }

        _hintSelection = null;
        InputMethod.SetIsInputMethodEnabled(TerminalInputProxy, true);
        HintModeOverlay.Visibility = Visibility.Collapsed;
        TerminalOutput.SetHints([], string.Empty);
    }

    /// <summary>Hint mode owns the keyboard while it is up; every key is consumed.</summary>
    private void HandleHintKey(KeyEventArgs e, Key key, ModifierKeys modifiers)
    {
        e.Handled = true;
        if (_hintSelection is not { } selection)
        {
            return;
        }

        if (key == Key.Space)
        {
            // Ctrl+Shift+Space を押し続けた分の繰り返しでは切り替えない。
            if (!e.IsRepeat)
            {
                selection.ToggleOpening();
                UpdateHintOverlay();
            }

            return;
        }

        TerminalHintKeyResult result = key switch
        {
            Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or
                Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System => TerminalHintKeyResult.Continue,
            Key.Back => selection.Backspace(),
            >= Key.A and <= Key.Z when (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0 =>
                selection.TypeLetter((char)('a' + (key - Key.A)), shift: (modifiers & ModifierKeys.Shift) != 0),
            _ => TerminalHintKeyResult.Cancel
        };

        switch (result)
        {
            case TerminalHintKeyResult.Continue:
                UpdateHintOverlay();
                break;
            case TerminalHintKeyResult.Cancel:
                ExitHintMode();
                break;
            case TerminalHintKeyResult.Open:
                string target = selection.Chosen!.Value.OpenTarget!;
                ExitHintMode();
                if (!OpenHyperlink(new TerminalHyperlinkActivatedEventArgs(target)))
                {
                    ShowHintNotice($"開けませんでした：{target}");
                }

                break;
            default:
                TerminalHint chosen = selection.Chosen!.Value;
                ExitHintMode();
                UseHint(chosen.Text, paste: result == TerminalHintKeyResult.CopyAndPaste);
                break;
        }
    }

    private void UpdateHintOverlay()
    {
        if (_hintSelection is { } selection)
        {
            List<TerminalHint> remaining = selection.Remaining.ToList();
            TerminalOutput.SetHints(remaining, selection.Typed);
            HintModeTitle.Text = selection.Opening ? "文字で開く" : "文字でコピー";
            HintModeText.Margin = new Thickness(12, 0, 0, 0);
            HintModeText.Text = !selection.Opening ? "Shift＋文字 貼り付け　Space 開く　Esc 終了"
                : remaining.Count > 0 ? "Space コピー　Esc 終了"
                : "開けるものがありません　Space コピー　Esc 終了";
            HintModeOverlay.Visibility = Visibility.Visible;
        }
    }

    /// <summary>札を出さずに、理由だけを少しの間見せる。</summary>
    private void ShowHintNotice(string message)
    {
        if (_hintNoticeTimer is null)
        {
            _hintNoticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _hintNoticeTimer.Tick += (_, _) =>
            {
                _hintNoticeTimer.Stop();
                HintModeOverlay.Visibility = Visibility.Collapsed;
            };
        }

        HintModeTitle.Text = string.Empty;
        HintModeText.Margin = default;
        HintModeText.Text = message;
        HintModeOverlay.Visibility = Visibility.Visible;
        _hintNoticeTimer.Stop();
        _hintNoticeTimer.Start();
    }

    private void UseHint(string text, bool paste)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            SetStatus($"Clipboard update failed: {ex.Message}");
            return;
        }

        SetStatus($"Copied {text}");
        if (paste && _session is not null)
        {
            TerminalPasteAction action = _clipboardState.ResolvePaste(
                hasSession: true,
                clipboardContainsText: true,
                text,
                _terminalBuffer.BracketedPasteEnabled,
                multilinePasteApproved: true);
            if (action is { Kind: TerminalPasteActionKind.Send, Text: not null })
            {
                _ = SendUserInput(action.Text, TerminalInputOrigin.FromPaste(text));
            }
        }
    }
}
