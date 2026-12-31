using Microsoft.Win32;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

using Terminal.Rendering;
using Terminal.Settings;
using Terminal.Sessions;

namespace Terminal.Tabs;

public partial class TerminalTabView
{
    private const double DefaultTerminalFontSize = 14;
    private const double MinTerminalFontSize = 11;
    private const double MaxTerminalFontSize = 24;
    private const int ScrollbackLimit = 10_000;
    private const ModifierKeys ControlShift = ModifierKeys.Control | ModifierKeys.Shift;

    private TerminalColorTheme _colorTheme = TerminalColorTheme.Default;

    private readonly TerminalFindCoordinator _findState = new();

    public TerminalColorTheme ColorTheme => _colorTheme;

    // The name asked for. TerminalOutput.FontFamily.Source may name a font file instead.
    private string _fontFamilyName = TerminalFontCatalog.DefaultFontFamilyName;

    public string FontFamilyName => _fontFamilyName;

    public double TerminalFontSize => TerminalOutput.FontSize;

    /// <summary>
    /// Whether OpenType programming-font ligatures (e.g. <c>=&gt;</c>, <c>!=</c>, <c>-&gt;</c>) are
    /// rendered. Off by default so the exact one-cell-per-glyph terminal rendering is preserved.
    /// </summary>
    public bool FontLigaturesEnabled => TerminalOutput.FontLigaturesEnabled;

    /// <summary>
    /// Creates the session for each start instead of a local <see cref="ConPtySession"/>. Called on a
    /// background thread. Lets a host keep the pty in another process that outlives this view (and
    /// re-attach to it later); such a session typically begins its output with a replayed snapshot.
    /// Disposing the session is how the view ends it (tab closed, restarted), so a host that keeps
    /// sessions alive across its own exit simply never disposes them on exit.
    /// </summary>
    public Func<TerminalSessionRequest, ITerminalSession>? SessionFactory { get; set; }

    public void SetColorTheme(TerminalColorTheme theme)
    {
        ApplyColorTheme(theme);
    }

    public void SetFont(string? fontFamilyName, double fontSize)
    {
        ApplyTerminalFontFamily(fontFamilyName);
        ApplyTerminalFontSize(fontSize);
    }

    public void SetFontLigaturesEnabled(bool enabled)
    {
        TerminalOutput.FontLigaturesEnabled = enabled;
    }

    private void FindTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        TerminalFindKeyAction action = TerminalFindCoordinator.ResolveKey(
            GetEffectiveKey(e),
            Keyboard.Modifiers);
        switch (action.Kind)
        {
            case TerminalFindKeyActionKind.Close:
                CloseFindPanel();
                break;
            case TerminalFindKeyActionKind.Move:
                MoveFind(action.Forward);
                break;
            case TerminalFindKeyActionKind.ToggleCaseSensitivity:
                FindCaseSensitiveCheckBox.IsChecked = FindCaseSensitiveCheckBox.IsChecked != true;
                RefreshFind(reseek: true);
                break;
            case TerminalFindKeyActionKind.ToggleRegex:
                FindRegexCheckBox.IsChecked = FindRegexCheckBox.IsChecked != true;
                RefreshFind(reseek: true);
                break;
        }

        if (action.Handled)
        {
            e.Handled = true;
        }
    }

    private void FindTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (FindPopup.IsOpen)
        {
            RefreshFind(reseek: true);
        }
    }

    private void FindOptions_Changed(object sender, RoutedEventArgs e)
    {
        RefreshFind(reseek: true);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        ModifierKeys modifiers = Keyboard.Modifiers;
        Key key = GetEffectiveKey(e);
        if (IsHintModeActive)
        {
            HandleHintKey(e, key, modifiers);
            return;
        }

        if (IsCopyModeActive)
        {
            HandleCopyModeKey(e, key, modifiers);
            return;
        }

        if (TryRunWorkbenchShortcut(key, modifiers))
        {
            e.Handled = true;
            return;
        }

        // Only while the find panel has the keyboard: with the panel left open and focus back in
        // the terminal, Esc and F3 belong to the shell or the app (vim, PSReadLine).
        TerminalFindKeyAction findAction = TerminalFindCoordinator.ResolveWindowKey(
            key,
            modifiers,
            IsFindPanelFocused());
        switch (findAction.Kind)
        {
            case TerminalFindKeyActionKind.Move:
                MoveFind(findAction.Forward);
                break;
            case TerminalFindKeyActionKind.Close:
                CloseFindPanel();
                break;
        }

        if (findAction.Handled)
        {
            e.Handled = true;
        }
    }

    private bool TryRunWorkbenchShortcut(Key key, ModifierKeys modifiers)
    {
        switch (key, modifiers)
        {
            case (Key.S, ControlShift):
                SaveTranscript();
                return true;
            case (Key.R, ControlShift):
                _sessionOrchestrator.ResetRecoveryAttempts();
                _ = StartTerminalAsync(focusTerminal: true);
                return true;
            case (Key.O, ControlShift):
                CopyLastCommandOutput();
                return true;
            case (Key.Space, ControlShift):
                EnterHintMode();
                return true;
            case (Key.X, ControlShift):
                EnterCopyMode();
                return true;
            case (Key.OemPlus, ModifierKeys.Control):
                ApplyTerminalFontSize(TerminalOutput.FontSize + 1);
                return true;
            case (Key.OemMinus, ModifierKeys.Control):
                ApplyTerminalFontSize(TerminalOutput.FontSize - 1);
                return true;
            case (Key.D0, ModifierKeys.Control):
                ApplyTerminalFontSize(DefaultTerminalFontSize);
                return true;
            default:
                return false;
        }
    }

    private void ApplyTerminalFontSize(double fontSize)
    {
        double clamped = Math.Round(Math.Clamp(fontSize, MinTerminalFontSize, MaxTerminalFontSize));
        TerminalOutput.FontSize = clamped;
        TerminalInputProxy.FontSize = clamped;
        RequestDocumentRender(immediate: true);
        QueueTerminalViewportSizeUpdate();
    }

    private void ApplyTerminalFontFamily(string? fontFamilyName)
    {
        string normalized = TerminalFontCatalog.NormalizeFontFamilyName(fontFamilyName);
        if (!string.Equals(_fontFamilyName, normalized, StringComparison.Ordinal))
        {
            _fontFamilyName = normalized;
            FontFamily fontFamily = TerminalFontCatalog.CreateFontFamily(normalized);
            TerminalOutput.FontFamily = fontFamily;
            TerminalInputProxy.FontFamily = fontFamily;
        }

        RequestDocumentRender(immediate: true);
        QueueTerminalViewportSizeUpdate();
    }

    private void ApplyColorTheme(TerminalColorTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);

        _colorTheme = theme;
        _terminalBuffer.ApplyColorTheme(theme);
        Brush background = CreateFrozenBrush(theme.Background);
        Brush foreground = CreateFrozenBrush(theme.Foreground);
        Brush selectionBackground = CreateFrozenBrush(theme.SelectionBackground);

        TerminalHostBorder.Background = background;
        TerminalViewportHost.Background = background;
        TerminalScrollHost.Background = background;
        TerminalOutput.Background = background;
        TerminalOutput.Foreground = foreground;
        TerminalOutput.SelectionBackground = selectionBackground;
        TerminalInputProxy.Foreground = foreground;

        ApplyHistoryPopupTheme(theme);

        RequestDocumentRender(immediate: true);
    }

    /// <summary>
    /// Recolors the Ctrl+R history popup from the active theme by overwriting the
    /// HistoryPopup* dynamic resources. The selected-row colour is the theme's
    /// selection colour, and the accent (prompt / pointer / match highlight /
    /// caret) is a brightened variant of it, so a single theme change restyles
    /// both the terminal and the popup while keeping the accent legible on the
    /// selected row.
    /// </summary>
    private void ApplyHistoryPopupTheme(TerminalColorTheme theme)
    {
        Color selection = theme.SelectionBackground;
        // Brighten the selection hue toward the foreground for the accent
        // (match highlight / pointer / caret). If the accent matched the
        // selection background exactly, matched characters became invisible on
        // the auto-selected row, whose background is that same selection colour.
        Color accent = Blend(selection, theme.Foreground, 0.55);

        Resources["HistoryPopupBackgroundBrush"] = CreateFrozenBrush(Blend(theme.Background, theme.Foreground, 0.06));
        Resources["HistoryPopupBorderBrush"] = CreateFrozenBrush(Blend(theme.Background, theme.Foreground, 0.30));
        Resources["HistoryPopupForegroundBrush"] = CreateFrozenBrush(theme.Foreground);
        Resources["HistoryPopupAccentBrush"] = CreateFrozenBrush(accent);
        Resources["HistoryPopupSelectionBrush"] = CreateFrozenBrush(selection);
        Resources["HistoryPopupCountBrush"] = CreateFrozenBrush(WithAlpha(theme.Foreground, 0x99));
    }

    private static Color Blend(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(from.R + ((to.R - from.R) * amount)),
            (byte)Math.Round(from.G + ((to.G - from.G) * amount)),
            (byte)Math.Round(from.B + ((to.B - from.B) * amount)));
    }

    private static Color WithAlpha(Color color, byte alpha)
        => Color.FromArgb(alpha, color.R, color.G, color.B);

    /// <summary>Whether the find panel is open and has keyboard focus (its content lives in the popup's own tree).</summary>
    internal bool IsFindPanelFocused() =>
        FindPopup.IsOpen && FindPopup.Child is UIElement child && child.IsKeyboardFocusWithin;

    private void OpenFindPanel()
    {
        CloseHistoryPanel();
        // 開くたびに起点を先頭へ戻し、既存の検索語があれば近い一致を選び直す。
        _findState.Open();
        FindPopup.IsOpen = true;
        RefreshFind(reseek: true);
    }

    private void CloseFindPanel()
    {
        if (!FindPopup.IsOpen)
        {
            return;
        }

        FindPopup.IsOpen = false;
    }

    private void FindPopup_Opened(object sender, EventArgs e)
    {
        // Popup はメインのビジュアルツリー外なので、表示後に明示的にフォーカスを移す。
        FindTextBox.Focus();
        FindTextBox.SelectAll();
        Keyboard.Focus(FindTextBox);
    }

    private void FindPopup_Closed(object sender, EventArgs e)
    {
        // 閉じたら検索ハイライト（選択）を消し、ターミナルへフォーカスを戻す。
        _findState.Close();
        UpdateScrollMarkers();
        TerminalOutput.ClearSelection();
        FindCountText.Text = "Type to search";
        if (_session is not null)
        {
            FocusTerminalInput();
        }
    }

    private IReadOnlyList<TerminalMatch> FindSurfaceMatches()
        => _findState.Pattern is { } pattern
            ? CurrentSurface.FindMatches(pattern)
            : CurrentSurface.FindMatches(_findState.Query, _findState.Comparison);

    private bool UpdateFindCriteria() =>
        _findState.UpdateCriteria(
            FindTextBox.Text,
            FindCaseSensitiveCheckBox.IsChecked == true,
            FindRegexCheckBox.IsChecked == true);

    // 検索語・オプション変更時に呼ぶ。一致を作り直し、reseek=true なら起点に近い一致を、そうでな
    // ければ現在インデックスを維持して現在一致を選び直す。空検索語・不一致はカウント表示のみ更新。
    private void RefreshFind(bool reseek)
    {
        RefreshFindCore(reseek);
        UpdateScrollMarkers();
    }

    private void RefreshFindCore(bool reseek)
    {
        if (!FindPopup.IsOpen)
        {
            return;
        }

        if (!UpdateFindCriteria())
        {
            TerminalOutput.ClearSelection();
            FindCountText.Text = _findState.PositionText;
            return;
        }

        UnfoldFoldsMatchingFind();
        _findState.Refresh(FindSurfaceMatches(), reseek);
        if (_findState.Status == TerminalFindStatus.NoMatch)
        {
            TerminalOutput.ClearSelection();
            FindCountText.Text = _findState.PositionText;
            return;
        }

        ApplyCurrentFindMatch();
    }

    // Enter / F3（＋Shift）やナビゲーションボタンからの「次/前」移動。
    private void MoveFind(bool forward)
    {
        MoveFindCore(forward);
        UpdateScrollMarkers();
    }

    private void MoveFindCore(bool forward)
    {
        if (!UpdateFindCriteria())
        {
            TerminalOutput.ClearSelection();
            FindCountText.Text = _findState.PositionText;
            return;
        }

        UnfoldFoldsMatchingFind();
        _findState.Move(FindSurfaceMatches(), forward);
        if (_findState.Status == TerminalFindStatus.NoMatch)
        {
            TerminalOutput.ClearSelection();
            FindCountText.Text = _findState.PositionText;
            return;
        }

        ApplyCurrentFindMatch();
    }

    // 現在インデックスの一致を選択ハイライトし、可視範囲へスクロールしてカウント表示を更新する。
    // 選択ハイライト＋スクロール経路（TerminalSurfaceControl.SelectMatch）を再利用する。
    private void ApplyCurrentFindMatch()
    {
        if (_findState.CurrentMatch is not TerminalMatch match)
        {
            return;
        }

        CurrentSurface.SelectMatch(match.LineIndex, match.Column, match.Length);
        _findState.MarkCurrentMatchApplied();
        FindCountText.Text = _findState.PositionText;
    }

    /// <summary>
    /// ターミナルバッファ内の <paramref name="query"/> 一致をすべて列挙する。ホストアプリ
    /// （コマンドパレット等）が一致一覧を提示するための公開口。選択状態・スクロール位置は変えない。
    /// </summary>
    /// <param name="query">検索文字列。空・空白なら空配列を返す。</param>
    /// <param name="caseSensitive">大文字小文字を区別するか。</param>
    public IReadOnlyList<TerminalMatch> FindMatches(string query, bool caseSensitive)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<TerminalMatch>();
        }

        StringComparison comparison = caseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        return CurrentSurface.FindMatches(query, comparison);
    }

    /// <summary>
    /// <see cref="FindMatches(string, bool)"/> の正規表現対応版。<paramref name="useRegex"/> が true なら
    /// <paramref name="query"/> を .NET 正規表現として行ごとに照合する（行をまたぐ一致はしない）。
    /// 不正なパターンなら空配列を返す。
    /// </summary>
    public IReadOnlyList<TerminalMatch> FindMatches(string query, bool caseSensitive, bool useRegex)
    {
        if (!useRegex)
        {
            return FindMatches(query, caseSensitive);
        }

        if (string.IsNullOrEmpty(query) ||
            Terminal.Rendering.TerminalSelectionSearchModel.TryCreatePattern(query, caseSensitive, out _) is not { } pattern)
        {
            return Array.Empty<TerminalMatch>();
        }

        return CurrentSurface.FindMatches(pattern);
    }

    /// <summary>
    /// <see cref="FindMatches(string, bool)"/> で得た一致を選択ハイライトし、その箇所までスクロールして可視化する。
    /// </summary>
    /// <returns>選択できれば <c>true</c>。</returns>
    public bool SelectMatch(TerminalMatch match)
        => CurrentSurface.SelectMatch(match.LineIndex, match.Column, match.Length);

    // ターミナル出力が流れて行が変化するたび（RenderTerminal から）呼ばれ、検索バーが開いていれば
    // 一致一覧とカウント表示を追従させる。現在ハイライトは動かさない（自動追従スクロールと競合させ
    // ないため）よう、インデックスはクランプのみで再スクロールしない。
    private void UpdateFindMatchCount()
    {
        if (!FindPopup.IsOpen)
        {
            return;
        }

        if (!UpdateFindCriteria())
        {
            FindCountText.Text = _findState.PositionText;
            return;
        }

        _findState.RefreshAfterOutputChange(FindSurfaceMatches());
        FindCountText.Text = _findState.PositionText;
        UpdateScrollMarkers();
    }

    private void OpenHistoryPanel()
    {
        CloseFindPanel();
        EnsureHistorySeeded();
        HistorySearchBox.Clear();
        HistoryPopup.IsOpen = true;
        UpdateHistoryResults();
    }

    private void EnsureHistorySeeded()
    {
        _historyState.SeedOnce(() =>
        {
            string? path = ResolvePSReadLineHistoryPath();
            return path is null ? [] : PSReadLineHistory.Read(path);
        });
    }

    private string? ResolvePSReadLineHistoryPath()
    {
        // The shell reports its exact HistorySavePath via OSC 633;P when shell
        // integration is active; that is authoritative (handles custom paths).
        // Otherwise only guess for PowerShell shells, probing the known defaults.
        return TerminalHistorySeedResolver.ResolvePath(
            _shellHistoryPath,
            CommandLine,
            File.Exists,
            PSReadLineHistory.FindDefaultHistoryPath);
    }

    private void CloseHistoryPanel()
    {
        if (!HistoryPopup.IsOpen)
        {
            return;
        }

        HistoryPopup.IsOpen = false;
        HistoryResults.Items.Clear();
        if (_session is not null)
        {
            FocusTerminalInput();
        }
    }

    private void HistoryPopup_Opened(object sender, EventArgs e)
    {
        // The popup lives outside the main visual tree, so move keyboard focus
        // explicitly once it is shown.
        HistorySearchBox.Focus();
        Keyboard.Focus(HistorySearchBox);
    }

    private void UpdateHistoryResults()
    {
        _historyState.Search(HistorySearchBox.Text);
        HistoryResults.Items.Clear();
        foreach (TerminalHistoryResult result in _historyState.Results)
        {
            HistoryResults.Items.Add(BuildHistoryItem(
                result.Command,
                result.Display,
                result.MatchedIndices));
        }

        HistoryResults.SelectedIndex = _historyState.SelectedIndex;
        if (_historyState.SelectedIndex >= 0)
        {
            HistoryResults.ScrollIntoView(HistoryResults.SelectedItem);
        }

        HistoryCountText.Text = _historyState.CountText;
    }

    private TextBlock BuildHistoryItem(string command, string display, IReadOnlyList<int> matchedIndices)
    {
        var block = new TextBlock
        {
            Tag = command,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        if (matchedIndices.Count == 0)
        {
            block.Inlines.Add(new Run(display));
            return block;
        }

        Brush highlight = TryFindResource("HistoryPopupAccentBrush") as Brush ?? Brushes.Orange;
        foreach (TerminalHistoryDisplaySegment segment in
                 TerminalHistoryCoordinator.BuildDisplaySegments(display, matchedIndices))
        {
            var run = new Run(segment.Text);
            if (segment.Highlighted)
            {
                run.Foreground = highlight;
                run.FontWeight = FontWeights.Bold;
            }

            block.Inlines.Add(run);
        }

        return block;
    }

    /// <summary>
    /// fzf-style fuzzy match: every character of <paramref name="query"/> must
    /// appear in <paramref name="text"/> in order (case-insensitive). Scores
    /// higher for matches that are consecutive, at the start, or after a word
    /// boundary. Returns the matched character indices for highlighting.
    /// </summary>
    internal static bool TryFuzzyMatch(string text, string query, out int score, out IReadOnlyList<int> matchedIndices)
    {
        return TerminalHistoryCoordinator.TryFuzzyMatch(
            text,
            query,
            out score,
            out matchedIndices);
    }

    private void HistorySearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (HistoryPopup.IsOpen)
        {
            UpdateHistoryResults();
        }
    }

    private void HistorySearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        TerminalHistoryKeyAction action = TerminalHistoryCoordinator.ResolveKey(
            e.Key,
            Keyboard.Modifiers);
        switch (action.Kind)
        {
            case TerminalHistoryKeyActionKind.Close:
                CloseHistoryPanel();
                break;
            case TerminalHistoryKeyActionKind.Accept:
                AcceptHistorySelection();
                break;
            case TerminalHistoryKeyActionKind.MoveSelection:
                MoveHistorySelection(action.SelectionDelta);
                break;
        }

        if (action.Handled)
        {
            e.Handled = true;
        }
    }

    private void MoveHistorySelection(int delta)
    {
        _historyState.SelectIndex(HistoryResults.SelectedIndex);
        int next = _historyState.MoveSelection(delta);
        if (next < 0)
        {
            return;
        }

        HistoryResults.SelectedIndex = next;
        HistoryResults.ScrollIntoView(HistoryResults.SelectedItem);
    }

    private void HistoryResults_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        AcceptHistorySelection();
    }

    private void AcceptHistorySelection()
    {
        _historyState.SelectIndex(HistoryResults.SelectedIndex);
        string? command = _historyState.AcceptSelection();
        if (command is null)
        {
            return;
        }

        CloseHistoryPanel();
        // Insert into the shell's input line only; the user reviews and submits.
        SendTerminalInput(command);
    }

    private void SaveTranscript()
    {
        string transcript = _terminalBuffer.CreatePlainTextSnapshot();
        var dialog = new SaveFileDialog
        {
            Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
            FileName = TerminalTabTitleResolver.BuildTranscriptFileName(
                _terminalBuffer.WindowTitle, CommandLine, DateTime.Now)
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        File.WriteAllText(dialog.FileName, transcript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
