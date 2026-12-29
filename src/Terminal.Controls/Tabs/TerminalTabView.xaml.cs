using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

using Terminal.Buffer;
using Terminal.Input;
using Terminal.Logging;
using Terminal.Rendering;
using Terminal.Sessions;
using Terminal.Settings;

namespace Terminal.Tabs;

public partial class TerminalTabView : UserControl
{
    private const int MaxAutoRecoveryAttempts = 1;
    private const double AutoFollowThreshold = 2.0;

    private static readonly TimeSpan InitialOutputTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan IdleOutputTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CursorBlinkInterval = TimeSpan.FromMilliseconds(530);
    private static readonly TimeSpan MinDocumentRenderInterval = TimeSpan.FromMilliseconds(16);
    private const int MaxOutputBatchCharacters = 64 * 1024;
    private bool _renderDeferredWhileHidden;
    private bool _surfaceSyncedWhileHidden;
    private bool _renderHiddenForTests;
    private static readonly TimeSpan SynchronizedUpdateRenderTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ExitOutputDrainInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan CloseShutdownTimeout = TimeSpan.FromSeconds(2);
    private const int ExitOutputDrainPasses = 3;
    private static readonly Brush BlockCursorBrush = CreateFrozenBrush(Color.FromArgb(0xA0, 0xE3, 0xE3, 0xE3));
    private static readonly Color BlockCursorFillColor = Color.FromRgb(0xE3, 0xE3, 0xE3);
    private static readonly Brush AccentCursorBrush = CreateFrozenBrush(Color.FromRgb(0x5F, 0xAF, 0xFF));
    private static readonly Brush UnfocusedCursorBorderBrush = CreateFrozenBrush(Color.FromArgb(0xC0, 0xE3, 0xE3, 0xE3));

    private readonly TerminalSessionOrchestrator _sessionOrchestrator = new();
    private readonly TerminalKeyboardCoordinator _keyboardState = new();
    private readonly TerminalKeyBindings _keyBindings = new();
    private readonly TerminalMouseCoordinator _mouseState = new();
    private (string Family, double Size, double CellWidth) _inputProxyFontKey;
    private readonly TerminalClipboardCoordinator _clipboardState = new();
    private ITerminalSession? _session => _sessionOrchestrator.Current;
    private AnsiTerminalBuffer _terminalBuffer = new(120, 30);
    private readonly DispatcherTimer _sessionWatchdog = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _cursorBlinkTimer = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _renderThrottleTimer = new(DispatcherPriority.Background);
    // Normal, not Background: a busy UI (streaming output, other panes) starved the tick well past the
    // timeout, so a frame whose end never arrived stayed off screen for longer than 250ms.
    // 大きさの変化が止まったら、後回しにした履歴の折り返し直しを済ませる。
    private readonly DispatcherTimer _historyReflowTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _synchronizedUpdateWatchdogTimer = new(DispatcherPriority.Normal);
    private readonly DispatcherTimer _toastDismissTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _commandOutputSettleTimer = new(DispatcherPriority.Background) { Interval = TerminalCommandOutputCoordinator.SettleDelay };
    private readonly TerminalCommandOutputCoordinator _commandOutput = new();
    private System.Windows.Controls.Primitives.Popup? _toastPopup;
    private readonly TerminalOutputBatchCoordinator _outputBatch = new();
    private readonly TerminalRenderCoordinator _renderCoordinator = new();
    private bool _isRecovering => _sessionOrchestrator.IsRecovering;
    private bool _isSessionTransitionActive => _sessionOrchestrator.IsTransitionActive;
    private bool _isClosingWindow => _sessionOrchestrator.IsClosing;
    private bool _isRenderingTerminal => _renderCoordinator.IsRendering;
    private readonly TerminalViewportCoordinator _viewportState = new(AutoFollowThreshold);
    private bool _cursorBlinkVisible = true;
    private readonly TerminalImeInputCoordinator _imeInput = new();
    private bool _overlayUpdateQueued;
    private bool _terminalViewportSizeUpdateQueued;
    private readonly string _initialCommandLine;
    private readonly string _initialWorkingDirectory;
    private bool _hasStartedInitialSession;
    private readonly TerminalCommandNavigationCoordinator _commandNavigation = new();
    private readonly TerminalTaskbarProgressCoordinator _taskbarProgress = new();
    private bool _isShellCommandExecuting;
    // Whether the terminal (surface or its input proxy) has keyboard focus; an unfocused cursor is drawn hollow.
    private bool _isTerminalFocused;
    // The command line from the latest OSC 633;E, reported with C/D activity; cleared at the next prompt.
    private string? _lastReportedCommandLine;

    // Command lines reported via OSC 633;E, most-recent last. Backs the Ctrl+R
    // history overlay and the public CommandHistory API. Capped to keep memory bounded.
    private const int CommandHistoryLimit = 5000;
    private readonly TerminalHistoryCoordinator _historyState = new(CommandHistoryLimit);
    private string? _shellHistoryPath;

    // Number of items the right-click menu ships with from XAML (Copy / Paste). Host-provided
    // items are appended past this index and removed before each opening so they don't accumulate.
    private int _builtinContextMenuItemCount = -1;

    public event EventHandler<string>? HeaderTitleChanged;

    /// <summary>
    /// Raised on the dispatcher thread when the application's own window title (OSC 0/2) changes,
    /// <b>before</b> any tab-header shaping. <see cref="HeaderTitleChanged"/> carries the header the
    /// view derived from it (path-like segments dropped, profile name as fallback), which loses
    /// information hosts may need — e.g. an agent that prefixes its status to a title such as
    /// "◐ Fix src/foo.cs" would read as the profile name. Hosts that interpret the title use this.
    /// </summary>
    public event EventHandler<string>? WindowTitleChanged;

    /// <summary>The application's current raw window title (OSC 0/2); empty when none was set.</summary>
    public string WindowTitle => _terminalBuffer.WindowTitle ?? string.Empty;

    private string _lastRawWindowTitle = string.Empty;

    /// <summary>
    /// Raised on the dispatcher thread for every OSC 133 shell-integration marker observed
    /// on this session: prompt shown, command input started, command executing, and command
    /// finished (with exit code). Fires for commands typed by the user as well as those sent
    /// via <see cref="RunCommandAsync"/>, so hosts can surface live command activity
    /// (busy indicators, success/failure badges) without polling.
    /// </summary>
    public event EventHandler<ShellCommandActivityEventArgs>? ShellCommandActivity;

    /// <summary>
    /// Raised once per command run through shell integration (OSC 133 C..D), shortly <b>after</b> D:
    /// ConPTY forwards the markers ahead of the text they belong to, so the output is cut only once the
    /// terminal has been quiet for <see cref="TerminalCommandOutputCoordinator.SettleDelay"/> (or when
    /// the next command starts). Not raised when the buffer was reflowed or its scrollback cleared while
    /// the command ran. See <see cref="ShellCommandOutputEventArgs"/>.
    /// </summary>
    public event EventHandler<ShellCommandOutputEventArgs>? CommandOutputCaptured;

    /// <summary>
    /// Raised on the dispatcher thread whenever a command line is appended to
    /// <see cref="CommandHistory"/> (reported by the shell via OSC 633;E). The
    /// argument is the newly recorded command. Lets a host mirror the history in
    /// its own command palette without polling.
    /// </summary>
    public event EventHandler<string>? CommandHistoryRecorded;

    /// <summary>
    /// The shell command lines observed on this tab via OSC 633;E shell
    /// integration, oldest first, deduplicated (a repeat moves to the end).
    /// Backs the built-in Ctrl+R history overlay; exposed so hosts can drive
    /// their own history search UI. Empty until shell integration is active.
    /// </summary>
    public IReadOnlyList<string> CommandHistory => _historyState.History;

    /// <summary>
    /// When true (default), the first time the Ctrl+R history search opens for a
    /// PowerShell session, the tab seeds <see cref="CommandHistory"/> from
    /// PSReadLine's persistent on-disk history so commands from previous
    /// sessions are searchable. Set to false to keep history limited to commands
    /// observed in the current session.
    /// </summary>
    public bool PSReadLineHistorySeedingEnabled { get; set; } = true;

    /// <summary>
    /// Merges <paramref name="commands"/> (oldest first) into
    /// <see cref="CommandHistory"/>, deduplicating so the most recent occurrence
    /// wins. Lets a host pre-load history from its own store. Suppresses the
    /// automatic PSReadLine seeding for this tab.
    /// </summary>
    public void LoadCommandHistory(IEnumerable<string> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _historyState.MarkSeeded();
        _historyState.MergeSeedHistory([.. commands]);
        if (HistoryPopup.IsOpen)
        {
            UpdateHistoryResults();
        }
    }

    /// <summary>
    /// Raised when a terminal hyperlink (OSC 8) is activated, before the default browser launch.
    /// A host may set <see cref="TerminalHyperlinkActivatedEventArgs.Handled"/> to <c>true</c> to
    /// take over opening the link (e.g. route it to an in-app browser); otherwise the URL is opened
    /// with the OS default browser via <c>Process.Start</c>.
    /// </summary>
    public event EventHandler<TerminalHyperlinkActivatedEventArgs>? HyperlinkActivated;

    /// <summary>
    /// Raised when a link is Ctrl+dragged out of the terminal, before the drag starts. A host can add
    /// formats to <see cref="TerminalHyperlinkDragEventArgs.Data"/> (e.g. the resolved file of a relative
    /// path, so dropping it on an editor opens it) or cancel. See <see cref="TerminalSurfaceControl.HyperlinkDragStarting"/>.
    /// </summary>
    public event EventHandler<TerminalHyperlinkDragEventArgs>? HyperlinkDragStarting;

    /// <summary>
    /// Raised while the right-click context menu is opening, after the built-in Copy/Paste items.
    /// It is raised only when there is a selection (Shift+right-click also opens the menu without one,
    /// for the command items, but then host items are not offered), so handlers can rely on
    /// <see cref="TerminalContextMenuBuildingEventArgs.SelectedText"/> being non-empty. Hosts append
    /// their own entries to <see cref="TerminalContextMenuBuildingEventArgs.Menu"/>; previously
    /// appended host items are cleared before each opening, so handlers add fresh items every time.
    /// </summary>
    public event EventHandler<TerminalContextMenuBuildingEventArgs>? ContextMenuBuilding;

    /// <summary>The currently selected terminal text (empty when nothing is selected).</summary>
    public string SelectedText => TerminalOutput.GetSelectedText();

    /// <summary>Whether the terminal currently has a non-empty selection.</summary>
    public bool HasSelection => TerminalOutput.HasSelection;

    public string HeaderTitle { get; private set; } = "Terminal";

    /// <summary>
    /// アプリケーションが ConEmu OSC 9;4 で報告したタスクバー進捗が変化したときに発火する
    /// （ディスパッチャスレッド）。ホストはウィンドウの <see cref="System.Windows.Shell.TaskbarItemInfo"/>
    /// にこの進捗を反映できる。
    /// </summary>
    public event EventHandler<TaskbarProgressChangedEventArgs>? TaskbarProgressChanged;

    /// <summary>直近に受信したタスクバー進捗の状態。タブ切替時にホストが読み出せる。</summary>
    public TaskbarProgressState CurrentTaskbarProgressState => _taskbarProgress.Current.State;

    /// <summary>直近に受信したタスクバー進捗率（0–100）。</summary>
    public int CurrentTaskbarProgress => _taskbarProgress.Current.Progress;

    /// <summary>
    /// 端末の中のプログラムが OSC 7501（Program Status Protocol）で申告した状態が変わったときに発火する
    /// （ディスパッチャスレッド）。Claude Code は作業中・承認待ち・入力待ちを、ビルドやデプロイの道具は進捗と
    /// 「人の番」をここへ出す。次のプロンプト（OSC 133 A）・プロセスの終了・セッションの作り直しで
    /// working／blocked／idle は落ちる（done／error は残る）。常駐セッションへ付け直したときは再生の中で今の表が届く。
    /// </summary>
    public event EventHandler<ProgramStatusChangedEventArgs>? ProgramStatusChanged;

    /// <summary>いまプログラムが申告している状態（Id 順）。タブ切替・付け直しのときにホストが読み出せる。</summary>
    public IReadOnlyList<ProgramStatusRecord> ProgramStatus => _terminalBuffer.ProgramStatus;

    /// <summary>
    /// アプリケーションが BEL（0x07）を出力したときにディスパッチャスレッドで発火する。
    /// ホストは非アクティブタブのヘッダにベルインジケータを出すなどに利用できる。
    /// </summary>
    public event EventHandler? BellRang;

    /// <summary>
    /// アプリケーションがデスクトップ通知を求めたとき（OSC 9 の本文・OSC 777;notify;題;本文）にディスパッチャスレッドで発火する。
    /// 既定ではタブの中に数秒のトーストを出す。ホストが自前の通知欄へ載せるなら
    /// <see cref="TerminalNotificationEventArgs.Handled"/> を true にしてトーストを止める。画面の再生（再接続）では発火しない。
    /// </summary>
    public event EventHandler<TerminalNotificationEventArgs>? NotificationReceived;

    /// <summary>
    /// 直近のベルがまだ確認（このタブの表示）されていないかどうか。ホストがタブヘッダの
    /// ベルインジケータ表示に用い、タブがアクティブになったら <see cref="ClearPendingBell"/> でクリアする。
    /// </summary>
    public bool HasPendingBell { get; private set; }

    /// <summary>
    /// Whether closing this view can interrupt useful work. Integrated shells only report busy
    /// while a command is between OSC 133 C/D markers; an unintegrated live session is treated
    /// conservatively because prompt-idle state cannot be distinguished from a running command.
    /// </summary>
    public bool RequiresCloseConfirmation =>
        _session is not null && (!IsShellIntegrationActive || _isShellCommandExecuting);

    /// <summary>未確認ベル状態をクリアする。ホストがタブをアクティブ表示した時点で呼ぶ。</summary>
    public void ClearPendingBell()
    {
        HasPendingBell = false;
    }

    public TerminalTabView(string? commandLine = null, string? workingDirectory = null)
    {
        _agentCommandOrchestrator = new(
            _agentCommands,
            new TerminalAgentCommandHost(
                () => _session is not null,
                () => _launchState.ActiveCommandLine,
                () => _terminalBuffer.ScrollbackLineCount + _terminalBuffer.CursorRow,
                SendTerminalInput,
                SendInterrupt,
                startLine => _terminalBuffer.GetPlainTextForAbsoluteLineRange(startLine, int.MaxValue),
                action => _ = Dispatcher.BeginInvoke(action)),
            new TerminalAgentTimeoutScheduler(),
            AgentCommandTimeout);
        _initialCommandLine = string.IsNullOrWhiteSpace(commandLine)
            ? TerminalProfileCatalog.BuildDefaultCommandLine()
            : commandLine.Trim();
        _initialWorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
            ? Environment.CurrentDirectory
            : workingDirectory.Trim();

        InitializeComponent();
        _builtinContextMenuItemCount = TerminalOutput.ContextMenu?.Items.Count ?? 0;
        InputMethod.SetIsInputMethodEnabled(TerminalOutput, false);
        InputMethod.SetIsInputMethodSuspended(TerminalOutput, true);
        InitializeTerminalWorkbench();
        CommandTextBox.Text = _initialCommandLine;
        WorkingDirectoryTextBox.Text = _initialWorkingDirectory;
        UpdateWindowTitle();

        _sessionWatchdog.Interval = TimeSpan.FromSeconds(1);
        _sessionWatchdog.Tick += SessionWatchdog_Tick;
        _sessionWatchdog.Start();

        _cursorBlinkTimer.Interval = CursorBlinkInterval;
        _cursorBlinkTimer.Tick += CursorBlinkTimer_Tick;
        _cursorBlinkTimer.Start();

        _renderThrottleTimer.Tick += RenderThrottleTimer_Tick;
        _synchronizedUpdateWatchdogTimer.Interval = SynchronizedUpdateRenderTimeout;
        _synchronizedUpdateWatchdogTimer.Tick += SynchronizedUpdateWatchdogTimer_Tick;
        _toastDismissTimer.Tick += ToastDismissTimer_Tick;
        _historyReflowTimer.Tick += (_, _) => CompleteHistoryReflow();
        _commandOutputSettleTimer.Tick += CommandOutputSettleTimer_Tick;

        TerminalOutput.HyperlinkActivated += TerminalOutput_HyperlinkActivated;
        TerminalOutput.HyperlinkDragStarting += (_, e) => HyperlinkDragStarting?.Invoke(this, e);
        TerminalInputProxy.AddHandler(TextCompositionManager.PreviewTextInputStartEvent, new TextCompositionEventHandler(TerminalInputProxy_PreviewTextInputStart), handledEventsToo: true);
        TerminalInputProxy.AddHandler(TextCompositionManager.PreviewTextInputUpdateEvent, new TextCompositionEventHandler(TerminalInputProxy_PreviewTextInputUpdate), handledEventsToo: true);
        TerminalInputProxy.AddHandler(TextCompositionManager.TextInputEvent, new TextCompositionEventHandler(TerminalInputProxy_TextInput), handledEventsToo: true);
        TerminalInputProxy.AddHandler(TextCompositionManager.PreviewTextInputEvent, new TextCompositionEventHandler(TerminalInputProxy_PreviewTextInput));

        _terminalBuffer.InputSequenceGenerated += TerminalBuffer_InputSequenceGenerated;
        _terminalBuffer.ClipboardSetRequested += TerminalBuffer_ClipboardSetRequested;
        _terminalBuffer.ClipboardQueryRequested += TerminalBuffer_ClipboardQueryRequested;
        _terminalBuffer.CurrentDirectoryChanged += TerminalBuffer_CurrentDirectoryChanged;
        _terminalBuffer.DesktopNotificationRequested += TerminalBuffer_DesktopNotificationRequested;
        _terminalBuffer.ImageReceived += TerminalBuffer_ImageReceived;
        _terminalBuffer.TaskbarProgressChanged += TerminalBuffer_TaskbarProgressChanged;
        _terminalBuffer.ProgramStatusChanged += TerminalBuffer_ProgramStatusChanged;
        _terminalBuffer.BellReceived += TerminalBuffer_BellReceived;
        _terminalBuffer.ShellCommandZoneReceived += TerminalBuffer_ShellCommandZoneReceived;
        _terminalBuffer.ShellCommandLineReceived += TerminalBuffer_ShellCommandLineReceived;
        _terminalBuffer.ShellHistoryPathReceived += TerminalBuffer_ShellHistoryPathReceived;

        _terminalBuffer.PixelMetricsProvider = MeasurePixelMetrics;
        TerminalOutput.LineTextExpander = ExpandFoldSummaryLine;
        Loaded += OnLoaded;
        Loaded += AttachHorizontalWheelHook;
        Unloaded += DetachHorizontalWheelHook;
        IsVisibleChanged += OnIsVisibleChanged;
        // Tunnels before the terminal surface and the input proxy see the key, so the tab's own
        // shortcuts (save transcript, restart, font size, copy command output) win over the shell.
        PreviewKeyDown += Window_PreviewKeyDown;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateInputProxyPosition();
        UpdateTerminalChrome();
        RequestDocumentRender();
        if (_hasStartedInitialSession)
        {
            // Loaded again = moved into another window (detached); dialogs should follow the terminal there.
            ApplyConsoleOwnerWindow();
            return;
        }

        _hasStartedInitialSession = true;
        await StartTerminalAsync(focusTerminal: AutoFocusOnStart);
    }

    /// <summary>
    /// Whether the automatic initial session start (on first load) moves keyboard focus into
    /// the terminal once the session is running. Defaults to true (standalone-app behavior).
    /// Hosts embedding many views (or restoring a saved layout where another pane should own
    /// focus) can set this to false so a late ConPTY startup does not steal focus; explicit
    /// starts via the Start button still focus the terminal.
    /// </summary>
    public bool AutoFocusOnStart { get; set; } = true;

    public async Task CloseAsync()
    {
        if (!_sessionOrchestrator.TryBeginClose())
        {
            return;
        }

        _sessionWatchdog.Stop();
        _cursorBlinkTimer.Stop();
        _renderThrottleTimer.Stop();
        StopSynchronizedUpdateWatchdog();
        _toastDismissTimer.Stop();
        _commandOutputSettleTimer.Stop();
        _toastPopup = null;
        ReleaseTerminalMouseCapture(force: true);
        ResetInputProxyText();
        UpdateUiState(_session is not null);
        try
        {
            await StopTerminalAsync(reportStopped: false, forceTerminate: true).WaitAsync(CloseShutdownTimeout);
        }
        catch (TimeoutException)
        {
        }
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        EmitFocusReport(focused: true);
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        EmitFocusReport(focused: false);
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        _sessionOrchestrator.ResetRecoveryAttempts();
        await StartTerminalAsync(focusTerminal: true);
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        _sessionOrchestrator.ResetRecoveryAttempts();
        await StopTerminalAsync(reportStopped: true);
    }

    private async void RecoverButton_Click(object sender, RoutedEventArgs e)
    {
        await RecoverSessionAsync();
    }

    private void TerminalOutput_HyperlinkActivated(object? sender, TerminalHyperlinkActivatedEventArgs e) => OpenHyperlink(e);

    /// <summary>Opens a link through the host, or with the OS shell. False when nothing could open it.</summary>
    private bool OpenHyperlink(TerminalHyperlinkActivatedEventArgs e)
    {
        // Give the host a chance to route the link itself (e.g. an in-app browser).
        HyperlinkActivated?.Invoke(this, e);
        if (e.Handled)
        {
            return true;
        }

        try
        {
            Process.Start(new ProcessStartInfo(e.Target)
            {
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to open link: {ex.Message}");
            return false;
        }
    }

    private void PasteButton_Click(object sender, RoutedEventArgs e)
    {
        PasteFromClipboard();
    }

    private void InterruptButton_Click(object sender, RoutedEventArgs e)
    {
        SendInterrupt();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        RenumberOutputTaps(_terminalBuffer.ClearScrollback);
        RequestDocumentRender();
        SetStatus("Cleared local scrollback.");
    }

    private void TerminalOutput_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _promptClickPoint = null;
        if (IsCopyModeActive)
        {
            return; // 選択は画面の部品が受け、アプリやシェルへは送らない
        }

        if (TryUnfoldAtPoint(e))
        {
            return;
        }

        if (IsRightClick(e))
        {
            QueueTerminalInputFocus();
            return;
        }

        if (ShouldStartLocalMouseSelection(e))
        {
            _mouseState.BeginLocalSelection();
            ReleaseTerminalMouseCapture(force: true);
            return;
        }

        // Ctrl+click on a link opens it even while the app reports the mouse (Claude Code turns
        // reporting on): the surface arms the link, so the press must not reach the app.
        if (IsCtrlOnHyperlink(e))
        {
            ReleaseTerminalMouseCapture(force: true);
            return;
        }

        if (TrySendMouseButtonEvent(e, pressed: true))
        {
            TryCaptureTerminalMouse();
            QueueTerminalInputFocus();
            e.Handled = true;
            return;
        }

        ArmPromptClick(e);
    }

    private void TerminalOutput_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (IsCopyModeActive)
        {
            SyncCopyModeToMouse(e);
            return;
        }

        if (IsRightClick(e))
        {
            _mouseState.EndLocalSelection();
            // Right-click pastes when nothing is selected; Shift+right-click opens the menu instead
            // (Copy Command Output, Fold / Unfold) without needing a selection first.
            if (!TerminalOutput.HasSelection && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                PasteFromClipboard();
                QueueTerminalInputFocus();
                e.Handled = true;
            }

            return;
        }

        if (_mouseState.IsLocalSelectionActive && e.ChangedButton == MouseButton.Left)
        {
            _mouseState.EndLocalSelection();
            ReleaseTerminalMouseCapture(force: true);
            return;
        }

        // The release of a Ctrl+click on a link: the surface activates it; the app never saw the press.
        if (e.ChangedButton == MouseButton.Left && TerminalOutput.HasPendingLink)
        {
            return;
        }

        QueueTerminalInputFocus();
        CompletePromptClick(e);

        bool handled = TrySendMouseButtonEvent(e, pressed: false);
        ReleaseTerminalMouseCaptureIfIdle();
        if (handled)
        {
            e.Handled = true;
        }
    }

    private void TerminalOutput_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_mouseState.IsLocalSelectionActive || IsCopyModeActive)
        {
            return;
        }

        // Ctrl held over a link (or dragging an armed one out): let the surface underline / drag it.
        if (TerminalOutput.HasPendingLink ||
            (Keyboard.Modifiers & ModifierKeys.Control) != 0 && TerminalOutput.HasHyperlinkAt(e.GetPosition(TerminalOutput)))
        {
            return;
        }

        if (TrySendMouseMoveEvent(e))
        {
            if (HasTrackedMouseButtonPressed())
            {
                TryCaptureTerminalMouse();
            }

            e.Handled = true;
        }
    }

    private static bool IsRightClick(MouseButtonEventArgs e)
    {
        return e.ChangedButton == MouseButton.Right;
    }

    private void TerminalOutput_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        bool hasSelection = TerminalOutput.HasSelection;
        var point = new Point(e.CursorLeft, e.CursorTop);
        _contextMenuCommandOutput = FindCapturedOutputAtPoint(point);
        bool hasFoldItems = PrepareFoldMenuItems(point);
        CopySelectionMenuItem.IsEnabled = hasSelection;
        PasteMenuItem.IsEnabled = CanPasteFromClipboard();
        CopyCommandOutputMenuItem.Visibility = _contextMenuCommandOutput is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!hasSelection && _contextMenuCommandOutput is null && !hasFoldItems)
        {
            e.Handled = true;
            return;
        }

        RebuildHostContextMenuItems();
    }

    // Drop any host-provided items appended on a previous opening, then let the host append fresh
    // entries (e.g. "Ask AI", "Search the web") that act on the current selection.
    private void RebuildHostContextMenuItems()
    {
        if (ContextMenuBuilding is not { } handler
            || TerminalOutput.ContextMenu is not { } menu
            || _builtinContextMenuItemCount < 0)
        {
            return;
        }

        for (int i = menu.Items.Count - 1; i >= _builtinContextMenuItemCount; i--)
            menu.Items.RemoveAt(i);

        // Host items act on the selection; a menu opened only for a command's output has none.
        if (!HasSelection)
        {
            return;
        }

        handler(this, new TerminalContextMenuBuildingEventArgs(SelectedText, HasSelection, menu));
    }

    private void CopySelectionMenuItem_Click(object sender, RoutedEventArgs e)
    {
        CopySelectionToClipboard();
        QueueTerminalInputFocus();
    }

    private void PasteMenuItem_Click(object sender, RoutedEventArgs e)
    {
        PasteFromClipboard();
        QueueTerminalInputFocus();
    }

    private bool IsCtrlOnHyperlink(MouseButtonEventArgs e)
    {
        return e.ChangedButton == MouseButton.Left &&
            (Keyboard.Modifiers & ModifierKeys.Control) != 0 &&
            TerminalOutput.HasHyperlinkAt(e.GetPosition(TerminalOutput));
    }

    private static bool ShouldStartLocalMouseSelection(MouseButtonEventArgs e)
    {
        return e.ChangedButton == MouseButton.Left &&
            (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
    }

    // On the whole viewport, not just the text: the pinned command line and the scrollbar scroll the same way.
    private void TerminalViewport_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // The ScrollViewer would move a full notch for every event, however small its delta, so it never gets to see one.
        if (IsCopyModeActive || !TrySendMouseWheelEvent(e))
        {
            TerminalOutput.ScrollByWheel(e.Delta);
            // Now, not when the ScrollViewer reports it on its next layout: output rendered in between would still
            // be following the bottom and undo the scroll.
            UpdateFollowOutputState();
        }

        e.Handled = true;
    }

    private void TerminalOutput_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _mouseState.CaptureLost();
    }

    private void TerminalOutput_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        FocusTerminalInput();
        UpdateTerminalFocusState(focused: true);
    }

    private void TerminalOutput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (TerminalInputProxy.IsKeyboardFocusWithin)
        {
            return;
        }

        UpdateTerminalFocusState(focused: false);
    }

    private void TerminalInputProxy_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        UpdateInputProxyPosition();
        UpdateTerminalFocusState(focused: true);
    }

    private void TerminalInputProxy_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (TerminalOutput.IsKeyboardFocusWithin)
        {
            return;
        }

        if (!FlushInputProxyText())
        {
            ResetInputProxyText();
        }
        UpdateTerminalFocusState(focused: false);
    }

    private void TerminalInputProxy_PreviewTextInputStart(object sender, TextCompositionEventArgs e)
    {
        _imeInput.BeginOrUpdateComposition();
        QueueOverlayStateUpdate();
    }

    private void TerminalInputProxy_PreviewTextInputUpdate(object sender, TextCompositionEventArgs e)
    {
        _imeInput.BeginOrUpdateComposition();
        QueueOverlayStateUpdate();
    }

    private void TerminalInputProxy_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_imeInput.OnProxyTextChanged(HasPendingProxyText()))
        {
            return;
        }

        QueueOverlayStateUpdate();
    }

    private void TerminalInputProxy_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (!_imeInput.ShouldProcessSelectionChange())
        {
            return;
        }

        QueueOverlayStateUpdate();
    }

    private void TerminalInputProxy_TextInput(object sender, TextCompositionEventArgs e)
    {
        ImeCommitAction action = _imeInput.Commit(HasPendingProxyText());
        if (action == ImeCommitAction.None)
        {
            return;
        }

        if (action == ImeCommitAction.UpdateOverlay)
        {
            QueueOverlayStateUpdate();
            return;
        }

        _ = Dispatcher.BeginInvoke(FlushCommittedProxyText, DispatcherPriority.Input);
    }

    private void FlushCommittedProxyText()
    {
        if (!FlushInputProxyText())
        {
            QueueOverlayStateUpdate();
        }
    }

    private void TerminalOutput_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text))
        {
            e.Handled = SendAltSystemText(e.SystemText);
            return;
        }

        if (SendTerminalText(e.Text, prefixAltIfNeeded: true))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// Alt+letter arrives as WM_SYSCHAR: an empty <see cref="TextCompositionEventArgs.Text"/> with the
    /// character in <see cref="TextCompositionEventArgs.SystemText"/>. Keyboard focus normally sits on
    /// this proxy, and a TextBox ignores system text, so without this handler Alt+V (Claude Code's image
    /// paste), PSReadLine's Alt+B/Alt+F and every other meta chord were silently dropped.
    /// </summary>
    /// <remarks>
    /// IME を通さない打鍵（IME オフ）もここでシェルへ直接送り、プロキシには入れない。プロキシの RichTextBox は
    /// 打った文字を TextInput の後で遅れて文書へ入れるので、TextInput の時点ではまだ空で確定の送り出しが
    /// 走らず、文字がプロキシに残っていた。残っている間は「IME で入力中」と見なされ、矢印・Tab・Enter が
    /// シェルへ届かず、カーソルもプロキシの位置に描かれていた。IME の確定はプロキシに仮入力が入っている
    /// ので、これまでどおりプロキシから流す。
    /// </remarks>
    private void TerminalInputProxy_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (IsCopyModeActive)
        {
            e.Handled = true;
            return;
        }

        if (HasPendingProxyText())
        {
            return;
        }

        e.Handled = string.IsNullOrEmpty(e.Text)
            ? SendAltSystemText(e.SystemText)
            : SendTerminalText(e.Text, prefixAltIfNeeded: true);
    }

    /// <summary>
    /// System text only exists while Alt is held, so the meta prefix does not depend on reading the
    /// live modifier state (which can already have changed by the time the event is dispatched).
    /// </summary>
    private bool SendAltSystemText(string? systemText)
    {
        if (string.IsNullOrEmpty(systemText))
        {
            return false;
        }

        return SendUserInput(_terminalBuffer.AltSendsEscape ? $"\u001b{systemText}" : systemText);
    }

    private void TerminalOutput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        TerminalKeyboardAction action = _keyboardState.Resolve(BuildKeyboardRequest(e, TerminalKeyboardSource.Output));
        e.Handled = ExecuteKeyboardAction(action, e);
    }

    private void TerminalInputProxy_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        TerminalKeyboardAction action = _keyboardState.Resolve(BuildKeyboardRequest(e, TerminalKeyboardSource.Proxy));
        e.Handled = ExecuteKeyboardAction(action, e);
    }

    private TerminalKeyboardRequest BuildKeyboardRequest(KeyEventArgs e, TerminalKeyboardSource source)
    {
        Key key = GetEffectiveKey(e);
        ModifierKeys terminalModifiers = GetTerminalModifiers(
            includeWindows: (_terminalBuffer.KittyKeyboardFlags & 0x08) != 0);
        bool supportsInput = SupportsTerminalInput();
        string? controlSequence = supportsInput && (terminalModifiers & ModifierKeys.Control) != 0
            ? TerminalKeyChordTranslator.TranslateCtrlChord(key, terminalModifiers, _terminalBuffer.ModifyOtherKeysLevel)
            : null;
        string? enterSequence = key == Key.Enter
            ? TerminalKeyChordTranslator.TranslateEnterKey(
                terminalModifiers,
                _terminalBuffer.ApplicationCursorKeysEnabled,
                supportsInput,
                _terminalBuffer.ModifyOtherKeysLevel,
                _terminalBuffer.KittyKeyboardFlags)
            : null;
        bool specialRequiresInput = key is not Key.Back and not Key.Tab and not Key.Escape;
        string? specialSequence = key != Key.Enter && (!specialRequiresInput || supportsInput)
            ? TerminalKeyChordTranslator.TranslateSpecialKey(
                key,
                terminalModifiers,
                _terminalBuffer.ApplicationCursorKeysEnabled,
                _terminalBuffer.ModifyOtherKeysLevel,
                _terminalBuffer.KittyKeyboardFlags)
            : null;
        return new(
            source,
            MapKeyboardKey(key),
            MapKeyboardKey(e.Key),
            MapKeyboardModifiers(Keyboard.Modifiers),
            MapKeyboardModifiers(terminalModifiers),
            _session is not null,
            HasPendingProxyText(),
            IsImeInputInProgress(e),
            supportsInput,
            _terminalBuffer.ApplicationKeypadEnabled,
            controlSequence,
            enterSequence,
            specialSequence,
            ResolveConfiguredTerminalShortcut(key, Keyboard.Modifiers),
            UseConfiguredShortcuts: true,
            CtrlVPastesClipboardText: e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control &&
                ShouldCtrlVPasteClipboardText());
    }

    // The alternate screen is deliberately not an exception: Claude Code's fullscreen renderer runs
    // there, and Win+V into it is exactly the case this exists for.
    private static bool ShouldCtrlVPasteClipboardText()
    {
        try
        {
            return Clipboard.ContainsText() && !Clipboard.ContainsImage();
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Another process holds the clipboard open; fall back to sending ^V.
            return false;
        }
    }

    private TerminalKeyboardActionKind? ResolveConfiguredTerminalShortcut(Key key, ModifierKeys modifiers)
    {
        if (_keyBindings.Matches("Copy", key, modifiers)) return TerminalKeyboardActionKind.Copy;
        if (_keyBindings.Matches("Paste", key, modifiers)) return TerminalKeyboardActionKind.Paste;
        if (_keyBindings.Matches("Find", key, modifiers)) return TerminalKeyboardActionKind.OpenFind;
        if (_keyBindings.Matches("History", key, modifiers)) return TerminalKeyboardActionKind.OpenHistory;
        if (_keyBindings.Matches("PreviousCommand", key, modifiers)) return TerminalKeyboardActionKind.ScrollPreviousCommand;
        if (_keyBindings.Matches("NextCommand", key, modifiers)) return TerminalKeyboardActionKind.ScrollNextCommand;
        return null;
    }

    private bool ExecuteKeyboardAction(TerminalKeyboardAction action, KeyEventArgs e)
    {
        bool hasDeferredFallback = action.Kind is TerminalKeyboardActionKind.ScrollPreviousCommand or
            TerminalKeyboardActionKind.ScrollNextCommand;
        if (action.FlushProxyFirst && !hasDeferredFallback)
        {
            _ = FlushInputProxyText();
        }

        return action.Kind switch
        {
            TerminalKeyboardActionKind.Copy => Execute(() => _ = CopySelectionToClipboard()),
            TerminalKeyboardActionKind.Paste => Execute(PasteFromClipboard),
            TerminalKeyboardActionKind.ScrollPreviousCommand => ExecuteScrollAction(action, upward: true, KeyOrigin(e)),
            TerminalKeyboardActionKind.ScrollNextCommand => ExecuteScrollAction(action, upward: false, KeyOrigin(e)),
            TerminalKeyboardActionKind.OpenHistory => Execute(OpenHistoryPanel),
            TerminalKeyboardActionKind.OpenFind => Execute(OpenFindPanel),
            TerminalKeyboardActionKind.LocalSelection => TerminalOutput.MoveKeyboardCursor(GetEffectiveKey(e), extend: true),
            TerminalKeyboardActionKind.QueueProxyFlush => Execute(QueuePendingProxyTextFlushAfterImeConfirm, handled: false),
            TerminalKeyboardActionKind.Interrupt => Execute(SendInterrupt),
            TerminalKeyboardActionKind.SendText => action.Text is not null && SendUserInput(action.Text, KeyOrigin(e)),
            _ => false
        };
    }

    private bool ExecuteScrollAction(TerminalKeyboardAction action, bool upward, TerminalInputOrigin origin)
    {
        if (TryScrollToAdjacentCommandLine(upward))
        {
            return true;
        }

        if (action.FlushProxyFirst)
        {
            _ = FlushInputProxyText();
        }

        return action.Text is not null && SendUserInput(action.Text, origin);
    }

    private static bool Execute(Action action, bool handled = true)
    {
        action();
        return handled;
    }

    private static TerminalKeyboardModifiers MapKeyboardModifiers(ModifierKeys modifiers)
    {
        TerminalKeyboardModifiers result = TerminalKeyboardModifiers.None;
        if ((modifiers & ModifierKeys.Shift) != 0) result |= TerminalKeyboardModifiers.Shift;
        if ((modifiers & ModifierKeys.Control) != 0) result |= TerminalKeyboardModifiers.Control;
        if ((modifiers & ModifierKeys.Alt) != 0) result |= TerminalKeyboardModifiers.Alt;
        if ((modifiers & ModifierKeys.Windows) != 0) result |= TerminalKeyboardModifiers.Windows;
        return result;
    }

    private static TerminalKeyboardKey MapKeyboardKey(Key key) => key switch
    {
        Key.Enter => TerminalKeyboardKey.Enter, Key.C => TerminalKeyboardKey.C,
        Key.V => TerminalKeyboardKey.V, Key.R => TerminalKeyboardKey.R, Key.F => TerminalKeyboardKey.F,
        Key.Insert => TerminalKeyboardKey.Insert, Key.Up => TerminalKeyboardKey.Up,
        Key.Down => TerminalKeyboardKey.Down, Key.Left => TerminalKeyboardKey.Left,
        Key.Right => TerminalKeyboardKey.Right, Key.NumPad0 => TerminalKeyboardKey.NumPad0,
        Key.NumPad1 => TerminalKeyboardKey.NumPad1, Key.NumPad2 => TerminalKeyboardKey.NumPad2,
        Key.NumPad3 => TerminalKeyboardKey.NumPad3, Key.NumPad4 => TerminalKeyboardKey.NumPad4,
        Key.NumPad5 => TerminalKeyboardKey.NumPad5, Key.NumPad6 => TerminalKeyboardKey.NumPad6,
        Key.NumPad7 => TerminalKeyboardKey.NumPad7, Key.NumPad8 => TerminalKeyboardKey.NumPad8,
        Key.NumPad9 => TerminalKeyboardKey.NumPad9, Key.Multiply => TerminalKeyboardKey.Multiply,
        Key.Add => TerminalKeyboardKey.Add, Key.Separator => TerminalKeyboardKey.Separator,
        Key.Subtract => TerminalKeyboardKey.Subtract, Key.Decimal => TerminalKeyboardKey.Decimal,
        Key.Divide => TerminalKeyboardKey.Divide, _ => TerminalKeyboardKey.Other
    };

    private bool IsImeInputInProgress(KeyEventArgs e)
    {
        if (HasPendingProxyText())
        {
            return true;
        }

        Key key = GetEffectiveKey(e);
        return key == Key.ImeProcessed ||
            key == Key.ImeConvert ||
            key == Key.ImeNonConvert ||
            key == Key.ImeAccept ||
            key == Key.ImeModeChange;
    }

    private void OnTerminalOutputSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTerminalSurfaceViewportFloor();
        // その場で桁数を決めて折り返し直し、描き直す。SizeChanged はレイアウトの中で上がるので、ここで中身を
        // 差し替えれば同じフレームのうちに測り直されて描かれる。後回し（Loaded 優先度）にすると、新しい大きさの
        // 枠に古い桁数の中身を一度描いてから次のフレームで直すことになり、縁を引きずる間ずっと 1 拍遅れて見えた。
        UpdateTerminalViewportSize(renderNow: true);
    }

    private void UpdateTerminalSurfaceViewportFloor()
    {
        TerminalOutput.SetViewportFloor(ResolveTerminalScrollViewportSize(new Thickness(0)));
    }

    private void QueueTerminalViewportSizeUpdate()
    {
        if (_terminalViewportSizeUpdateQueued)
        {
            return;
        }

        _terminalViewportSizeUpdateQueued = true;
        _ = Dispatcher.BeginInvoke(() =>
        {
            _terminalViewportSizeUpdateQueued = false;
            UpdateTerminalViewportSize();
        }, DispatcherPriority.Loaded);
    }

    private void UpdateTerminalViewportSize(bool renderNow = false)
    {
        var (columns, rows) = CalculateTerminalSize();
        bool viewChanged = _viewportState.UpdateSize(columns, rows);
        if (viewChanged)
        {
            ExitCopyMode(); // 折り返しが変わると、凍らせた画面の行はもう無い
            // 末尾を見ている間は、履歴の折り返し直しを手が止まるまで待つ。履歴を読んでいるときは見えている行なので待たない。
            RenumberOutputTaps(() => _terminalBuffer.Resize(columns, rows, deferHistoryReflow: _viewportState.FollowOutput));
            _historyReflowTimer.Stop();
            if (_terminalBuffer.IsHistoryReflowPending)
            {
                _historyReflowTimer.Start();
            }

            RequestDocumentRender(immediate: renderNow);
        }

        bool hasSession = _session is not null;
        SyncSessionSize();
        if (!viewChanged || hasSession)
        {
            UpdateTerminalChrome();
        }
    }

    private void CompleteHistoryReflow()
    {
        _historyReflowTimer.Stop();
        if (!_terminalBuffer.IsHistoryReflowPending || _terminalBuffer.IsAlternateScreenActive)
        {
            return;
        }

        if (IsCopyModeActive)
        {
            _historyReflowTimer.Start(); // 凍らせた画面を見ている間は行を動かさない
            return;
        }

        RenumberOutputTaps(() => _terminalBuffer.CompleteHistoryReflow());
        RequestDocumentRender();
    }

    /// <summary>
    /// Sends the view's size to the session when they differ. Compared against what the session
    /// was last given, not against the view's previous size: a resize that happens while the
    /// session is still being created (no session to tell yet) must still reach it once attached,
    /// otherwise the shell keeps the stale size until the view happens to change size again.
    /// </summary>
    private void SyncSessionSize()
    {
        if (_session is not { } session || !_viewportState.TryTakeSessionResize(out short columns, out short rows))
        {
            return;
        }

        try
        {
            session.Resize(columns, rows);
        }
        catch (Exception ex)
        {
            SetStatus($"Resize failed: {ex.Message}");
        }
    }

    private async Task StartTerminalAsync(bool focusTerminal = false)
    {
        if (!TryBuildLaunchRequest(out string commandLine, out string workingDirectory))
        {
            return;
        }

        try
        {
            UpdateUiState(_session is not null);
            TerminalSessionStartResult result = await _sessionOrchestrator.StartAsync(
                () =>
                {
                    _viewportState.SetSessionSize(_viewportState.Columns, _viewportState.Rows);
                    return CreateSessionAsync(commandLine, _viewportState.Columns, _viewportState.Rows, workingDirectory);
                },
                WireSessionEvents,
                UnwireSessionEvents,
                ResetViewForSessionStart);
            if (result.PreviousCleanupError is not null)
            {
                SetStatus($"Previous session cleanup failed: {FormatExceptionMessage(result.PreviousCleanupError)}");
            }

            if (!result.Started)
            {
                if (result.Error is null)
                {
                    return;
                }

                ClearActiveLaunchState();
                UpdateUiState(isRunning: false);
                UpdateWindowTitle();
                string hint = ConPtyStartupDiagnostics.BuildDiagnosticHint(result.Error, commandLine);
                string message = $"Failed to start terminal: {FormatExceptionMessage(result.Error)}";
                if (result.CleanupError is not null)
                {
                    message = $"{message} Cleanup: {FormatExceptionMessage(result.CleanupError)}";
                }
                else if (!string.IsNullOrEmpty(hint))
                {
                    message = $"{message} — {hint}";
                }

                SetStatus(message);
                return;
            }

            // The view may have been resized while the session was being created.
            SyncSessionSize();
            _cursorBlinkVisible = true;
            UpdateUiState(isRunning: true);
            UpdateActiveLaunchState(commandLine, workingDirectory);
            ApplyConsoleOwnerWindow();
            if (focusTerminal)
            {
                FocusTerminalInput();
            }
            SetStatus(BuildSessionStartedMessage(commandLine));
        }
        catch (Exception ex)
        {
            HandleStartFailureBestEffort(ex, commandLine);
        }
        finally
        {
            TryUiAction(() => UpdateUiState(_session is not null));
        }
    }

    private void HandleStartFailureBestEffort(Exception error, string commandLine)
    {
        TryUiAction(ClearActiveLaunchState);
        TryUiAction(() => UpdateUiState(isRunning: false));
        TryUiAction(UpdateWindowTitle);
        TryUiAction(() =>
        {
            string hint = ConPtyStartupDiagnostics.BuildDiagnosticHint(error, commandLine);
            string message = $"Failed to start terminal: {FormatExceptionMessage(error)}";
            SetStatus(string.IsNullOrEmpty(hint) ? message : $"{message} — {hint}");
        });
    }

    private static void TryUiAction(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // UI cleanup/status reporting is best effort during an existing failure.
        }
    }

    private async Task StopTerminalAsync(
        bool reportStopped,
        string? statusOverride = null,
        ITerminalSession? expectedSession = null,
        bool forceTerminate = false)
    {
        UpdateUiState(_session is not null);
        TerminalSessionStopResult result = await _sessionOrchestrator.StopAsync(
            expectedSession,
            forceTerminate,
            UnwireSessionEvents,
            ResetViewForSessionStop);
        try
        {
            if (!result.Applied)
            {
                return;
            }

            if (result.Error is not null)
            {
                statusOverride = $"Failed to stop terminal: {FormatExceptionMessage(result.Error)}";
            }

            if (statusOverride is not null)
            {
                SetStatus(statusOverride);
            }
            else if (reportStopped)
            {
                SetStatus("Stopped.");
            }
        }
        finally
        {
            UpdateUiState(_session is not null);
        }
    }

    private void WireSessionEvents(ITerminalSession session)
    {
        session.OutputReceived += OnOutputReceived;
        session.Exited += OnProcessExited;
    }

    private void UnwireSessionEvents(ITerminalSession session)
    {
        session.OutputReceived -= OnOutputReceived;
        session.Exited -= OnProcessExited;
        AbortActiveAgentCommand();
        AbortOutputTaps();
    }

    private void ResetViewForSessionStart()
    {
        ClearPendingOutput();
        StopSynchronizedUpdateWatchdog();
        ReleaseTerminalMouseCapture(force: true);
        ResetInputProxyText();
        var (columns, rows) = CalculateTerminalSize();
        _viewportState.UpdateSize(columns, rows);
        ReplaceTerminalBuffer(new AnsiTerminalBuffer(columns, rows, _scrollbackLimit));
        _cursorBlinkVisible = true;
        _outputBatch.SetPrioritizeNextRender(true);
        UpdateOverlayState();
        UpdateUiState(isRunning: false);
        UpdateWindowTitle();
        RenderTerminal();
    }

    private void ResetViewForSessionStop()
    {
        ClearActiveLaunchState();
        ClearPendingOutput();
        StopSynchronizedUpdateWatchdog();
        ForceEndTransientModesAndRender();
        ReleaseTerminalMouseCapture(force: true);
        ResetInputProxyText();
        _outputBatch.SetPrioritizeNextRender(false);
        UpdateOverlayState();
        UpdateUiState(isRunning: false);
        UpdateWindowTitle();
    }

    private async Task<ITerminalSession> CreateSessionAsync(string commandLine, short columns, short rows, string workingDirectory)
    {
        bool injectShellIntegration = ShellIntegrationInjectionEnabled;
        Func<TerminalSessionRequest, ITerminalSession>? sessionFactory = SessionFactory;
        int scrollbackLimit = _scrollbackLimit;
        return await Task.Run(() =>
        {
            TerminalAppSettings settings = TerminalAppSettings.Load();
            string launchCommandLine = injectShellIntegration
                ? ShellIntegration.PrepareLaunch(commandLine)
                : commandLine;
            IReadOnlyDictionary<string, string?> environment = CreateTerminalEnvironmentVariables();
            ITerminalSession inner = sessionFactory is null
                ? new ConPtySession(columns, rows, launchCommandLine, workingDirectory, environment)
                : sessionFactory(new TerminalSessionRequest(
                    commandLine, launchCommandLine, workingDirectory, columns, rows, environment, scrollbackLimit));
            // Innermost, so a capture records exactly what the pty produced and consumed.
            inner = RawSessionCapture.WrapIfEnabled(inner, launchCommandLine);
            if (!settings.EnableSessionLogging)
            {
                return inner;
            }

            try
            {
                ISessionLogger logger = SessionLogWriter.Create(commandLine, workingDirectory, settings.SessionLogDirectory);
                return (ITerminalSession)new LoggingTerminalSession(inner, logger, commandLine, workingDirectory, columns, rows);
            }
            catch
            {
                return inner;
            }
        });
    }

    private static IReadOnlyDictionary<string, string?> CreateTerminalEnvironmentVariables()
    {
        var variables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        int gitConfigIndex = 0;
        string? gitConfigCount = Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT");
        if (!string.IsNullOrWhiteSpace(gitConfigCount) &&
            int.TryParse(gitConfigCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCount) &&
            parsedCount >= 0)
        {
            gitConfigIndex = parsedCount;
        }

        variables["GIT_CONFIG_COUNT"] = (gitConfigIndex + 1).ToString(CultureInfo.InvariantCulture);
        variables[$"GIT_CONFIG_KEY_{gitConfigIndex}"] = "core.quotepath";
        variables[$"GIT_CONFIG_VALUE_{gitConfigIndex}"] = "false";
        return variables;
    }

    private void OnOutputReceived(object? sender, string text)
    {
        if (sender is not ITerminalSession session || !_sessionOrchestrator.IsCurrent(session))
        {
            return;
        }

        QueueTerminalOutput(text);
    }

    private void OnProcessExited(object? sender, int exitCode)
    {
        if (sender is not ITerminalSession session)
        {
            return;
        }

        _ = Dispatcher.InvokeAsync(() =>
        {
            _ = HandleProcessExitedAsync(session, exitCode);
        }, DispatcherPriority.Normal);
    }

    private async Task HandleProcessExitedAsync(ITerminalSession session, int exitCode)
    {
        // プロセスが終わった：申告の working／blocked／idle は落とす（OSC 7501 の寿命の規則。done／error は残す）。
        _terminalBuffer.DropTransientProgramStatus();
        try
        {
            TerminalSessionStopResult result = await _sessionOrchestrator.HandleExitAsync(
                session,
                ExitOutputDrainPasses,
                ExitOutputDrainInterval,
                force => FlushPendingOutput(forceEndTransientModes: force),
                UnwireSessionEvents,
                ResetViewForSessionStop);
            if (result.Error is not null)
            {
                SetStatus(result.ErrorKind == TerminalSessionStopErrorKind.Dispose
                    ? $"Failed to stop terminal: {FormatExceptionMessage(result.Error)}"
                    : $"Exit handling failed: {FormatExceptionMessage(result.Error)}");
            }
            else if (result.Applied)
            {
                SetStatus($"Process exited with code {exitCode}.");
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Exit handling failed: {FormatExceptionMessage(ex)}");
        }
    }

    private void CursorBlinkTimer_Tick(object? sender, EventArgs e)
    {
        bool nextVisible;
        if (_session is null || !HasTerminalInputFocus())
        {
            nextVisible = false;
        }
        else if (!_terminalBuffer.CursorBlinkEnabled)
        {
            nextVisible = true;
        }
        else
        {
            nextVisible = !_cursorBlinkVisible;
        }

        if (_cursorBlinkVisible == nextVisible)
        {
            return;
        }

        _cursorBlinkVisible = nextVisible;
        UpdateOverlayState();
    }

    public bool SendTerminalInput(string text)
    {
        if (_session is null || string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            _session.Write(text);
            if (TerminalLatencyTrace.Enabled)
            {
                TerminalLatencyTrace.Write(this, $"input {text.Length} chars");
            }
            _cursorBlinkVisible = true;
            // The next output is normally the shell's echo for this input. Render that echo
            // immediately instead of making interactive typing wait for the output throttle.
            _outputBatch.SetPrioritizeNextRender(true);
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Send failed: {ex.Message}");
            return false;
        }
    }

    private void QueueTerminalOutput(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (_outputBatch.Enqueue(text))
        {
            _ = Dispatcher.BeginInvoke(FlushPendingOutput, DispatcherPriority.Normal);
        }
    }

    private void FlushPendingOutput()
    {
        FlushPendingOutput(forceEndTransientModes: false);
    }

    private void FlushPendingOutput(bool forceEndTransientModes)
    {
        // Bound the parser/render work performed by one dispatcher callback. A command can emit
        // megabytes in a single pipe read; processing all of it here would starve keyboard and IME
        // messages on the UI thread. VtParser preserves partial sequences across chunks.
        string? nextBatch = _outputBatch.Drain(MaxOutputBatchCharacters);

        if (!string.IsNullOrEmpty(nextBatch))
        {
            bool prioritizeRender = _outputBatch.ConsumeRenderPriority();
            // A finished synchronized frame followed by the start of the next one: draw the finished
            // frame first, or it stays hidden behind the new frame until that one ends.
            int split = TerminalSynchronizedUpdateSplitter.FindSplitAfterCompletedFrame(nextBatch);
            if (split > 0)
            {
                ProcessOutputChunk(nextBatch[..split], prioritizeRender);
                prioritizeRender = false;
                nextBatch = nextBatch[split..];
            }

            ProcessOutputChunk(nextBatch, prioritizeRender);
        }

        if (forceEndTransientModes)
        {
            ForceEndTransientModesAndRender();
        }

        if (_outputBatch.EnsureFlushScheduled())
        {
            _ = Dispatcher.BeginInvoke(FlushPendingOutput, DispatcherPriority.Normal);
        }
    }

    private void ProcessOutputChunk(string chunk, bool prioritizeRender)
    {
        bool wasReplaying = _terminalBuffer.IsReplaying;
        bool wasSynchronizing = _terminalBuffer.SynchronizedUpdateActive;
        bool endedSynchronizedUpdate = _terminalBuffer.Process(chunk);
        if (TerminalLatencyTrace.Enabled)
        {
            TerminalLatencyTrace.Write(this,
                $"output {chunk.Length} chars sync {(wasSynchronizing ? 1 : 0)}->{(_terminalBuffer.SynchronizedUpdateActive ? 1 : 0)}" +
                $"{(endedSynchronizedUpdate ? " ended" : "")}{(prioritizeRender ? " prioritized" : "")}");
        }

        TryCompleteAgentSentinel();
        if (!_terminalBuffer.IsReplaying)
        {
            PumpOutputTaps();
        }
        if (_commandOutput.HasPending)
        {
            // Still painting after D (ConPTY paints text after forwarding the marker): wait for quiet.
            _commandOutputSettleTimer.Stop();
            _commandOutputSettleTimer.Start();
        }
        if (_terminalBuffer.IsReplaying)
        {
            // A re-attached session's snapshot (a whole scrollback, up to a second to parse) is
            // drawn once, finished, rather than scrolling past batch by batch. Its end is part of
            // the same output frame, so this does not need the synchronized-update watchdog.
        }
        else if (!_terminalBuffer.SynchronizedUpdateActive)
        {
            StopSynchronizedUpdateWatchdog();
            RequestDocumentRender(immediate: prioritizeRender || endedSynchronizedUpdate || wasReplaying);
        }
        else
        {
            ScheduleSynchronizedUpdateWatchdog();
        }
    }

    private void ScheduleSynchronizedUpdateWatchdog()
    {
        if (!_renderCoordinator.ArmWatchdog())
        {
            return;
        }

        _synchronizedUpdateWatchdogTimer.Start();
    }

    private void StopSynchronizedUpdateWatchdog()
    {
        _renderCoordinator.DisarmWatchdog();
        _synchronizedUpdateWatchdogTimer.Stop();
    }

    private void SynchronizedUpdateWatchdogTimer_Tick(object? sender, EventArgs e)
    {
        _synchronizedUpdateWatchdogTimer.Stop();
        if (_renderCoordinator.ConsumeWatchdogTick())
        {
            TerminalLatencyTrace.Write(this, "sync watchdog fired");
            ForceEndSynchronizedUpdateAndRender();
        }
    }

    private void ForceEndSynchronizedUpdateAndRender()
    {
        if (!_terminalBuffer.ForceEndSynchronizedUpdate())
        {
            StopSynchronizedUpdateWatchdog();
            return;
        }

        StopSynchronizedUpdateWatchdog();
        RequestDocumentRender(immediate: true);
    }

    private void ForceEndTransientModesAndRender()
    {
        bool changed = _terminalBuffer.ForceEndSynchronizedUpdate();
        changed |= _terminalBuffer.ForceExitAlternateScreen();
        if (!changed)
        {
            StopSynchronizedUpdateWatchdog();
            return;
        }

        StopSynchronizedUpdateWatchdog();
        RequestDocumentRender(immediate: true);
    }

    private void ClearPendingOutput()
    {
        _outputBatch.Clear();
    }

    public bool SendTerminalInput(byte[] bytes)
    {
        if (_session is null || bytes.Length == 0)
        {
            return false;
        }

        try
        {
            _session.Write(bytes);
            _cursorBlinkVisible = true;
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Send failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Send input the human typed or pasted, and bring the viewport back to the live
    /// screen. Terminals scroll on keystroke: while the scrollback is being read the input still
    /// reaches the shell, so leaving the viewport behind shows a screen that no longer exists.
    /// Ctrl+L makes it obvious — it clears the screen and redraws the prompt at the top, and
    /// without this the old output just stays put as though the key did nothing. Mouse reporting
    /// and focus events deliberately do not come through here; they are not the human typing.</summary>
    private bool SendUserInput(string text, TerminalInputOrigin? origin = null)
    {
        ExitCopyMode();
        if (!SendTerminalInput(text))
        {
            return false;
        }

        RaiseUserInputSent(text, origin);
        ScrollToLiveScreen();
        return true;
    }

    private void ScrollToLiveScreen()
    {
        if (_terminalBuffer.IsAlternateScreenActive)
        {
            return;
        }

        _viewportState.ResumeFollowing();
        TerminalScrollHost.ScrollToVerticalOffset(
            Math.Max(0, TerminalOutput.ExtentHeight - TerminalOutput.ViewportHeight));
        UpdateTerminalChrome();
    }

    private void SendInterrupt()
    {
        _ = SendUserInput("\u0003");
    }

    private void PasteFromClipboard()
    {
        bool hasSession = _session is not null;
        if (!hasSession)
        {
            return;
        }

        // Another process (a clipboard manager, Remote Desktop, …) may hold the clipboard open. WPF has
        // already retried by the time it throws, so give up on this paste instead of crashing the UI thread.
        bool containsText;
        string text;
        try
        {
            containsText = Clipboard.ContainsText();
            if (!_clipboardState.CanPaste(hasSession, containsText))
            {
                return;
            }

            text = Clipboard.GetText();
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            SetStatus($"Paste failed: the clipboard is in use by another program ({ex.Message.Trim()}).");
            return;
        }

        TerminalPasteAction action = _clipboardState.ResolvePaste(
            hasSession, containsText, text, _terminalBuffer.BracketedPasteEnabled, multilinePasteApproved: false);
        if (action.Kind == TerminalPasteActionKind.ConfirmMultiline)
        {
            var result = MessageBox.Show(
                Window.GetWindow(this),
                "クリップボードのテキストに改行が含まれています。\n複数行を一度に送信すると意図しないコマンド実行が起きる可能性があります。\n\n貼り付けますか？",
                "複数行貼り付けの確認",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning);
            if (result != MessageBoxResult.OK)
            {
                return;
            }

            action = _clipboardState.ResolvePaste(
                hasSession, containsText, text, _terminalBuffer.BracketedPasteEnabled, multilinePasteApproved: true);
        }

        if (action is { Kind: TerminalPasteActionKind.Send, Text: not null })
        {
            _ = SendUserInput(action.Text, TerminalInputOrigin.FromPaste(text));
        }
    }

    private bool CanPasteFromClipboard()
    {
        if (_session is null)
        {
            return false;
        }

        try
        {
            return _clipboardState.CanPaste(hasSession: true, Clipboard.ContainsText());
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Busy clipboard: keep Paste enabled; trying it reports the failure in the status line.
            return true;
        }
    }

    private bool CopySelectionToClipboard()
    {
        string text = TerminalOutput.GetSelectedText();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        // 画面選択のコピーは色付き（HTML/RTF）とプレーンテキストを併載する。選択セルの解決済み
        // 前景/背景・装飾から CF_HTML と RTF を生成し、プレーンテキストと合わせて DataObject に
        // 載せる。貼り付け先が色付き形式に対応していなければ従来どおりプレーンテキストが使われる。
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, text);

        // The styled copy shows cells as drawn, so over a fold it would hold the summary line rather
        // than the hidden output the plain text carries; leave it out then.
        StyledSelection? styled = TerminalOutput.SelectionCoversExpandedLine() ? null : TerminalOutput.GetStyledSelection();
        if (styled is not null)
        {
            data.SetData(DataFormats.Html, ColoredClipboardWriter.BuildHtml(styled));
            data.SetData(DataFormats.Rtf, ColoredClipboardWriter.BuildRtf(styled));
        }

        try
        {
            Clipboard.SetDataObject(data, copy: true);
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            SetStatus($"Copy failed: the clipboard is in use by another program ({ex.Message.Trim()}).");
            return false;
        }

        SetStatus("Copied selection.");
        return true;
    }

    private void UpdateUiState(bool isRunning)
    {
        bool isBusy = _isSessionTransitionActive || _isRecovering || _isClosingWindow;
        StartButton.IsEnabled = !isRunning && !isBusy;
        StopButton.IsEnabled = isRunning && !isBusy;
        RecoverButton.IsEnabled = isRunning && !isBusy;
        RestartButton.IsEnabled = isRunning && !isBusy;
        PasteButton.IsEnabled = isRunning && !isBusy;
        InterruptButton.IsEnabled = isRunning && !isBusy && SupportsTerminalInput();
        CommandTextBox.IsEnabled = !isRunning && !isBusy;
        ProfileComboBox.IsEnabled = !isRunning && !isBusy;
        WorkingDirectoryTextBox.IsEnabled = !isRunning && !isBusy;
        WorkingDirectoryHereButton.IsEnabled = !isRunning && !isBusy;
    }

    private void RequestDocumentRender(bool immediate = false)
    {
        if (Dispatcher.CheckAccess() && DeferRenderWhileHidden())
        {
            return;
        }

        TerminalRenderDecision decision = _renderCoordinator.RequestRender(
            immediate,
            Dispatcher.CheckAccess(),
            _renderThrottleTimer.IsEnabled,
            DateTime.UtcNow,
            MinDocumentRenderInterval);
        if (decision.StopThrottle)
        {
            _renderThrottleTimer.Stop();
        }

        switch (decision.Action)
        {
            case TerminalRenderAction.RenderNow:
                PerformDocumentRender();
                break;
            case TerminalRenderAction.Dispatch:
                _ = Dispatcher.BeginInvoke(
                    PerformDocumentRender,
                    immediate ? DispatcherPriority.Normal : DispatcherPriority.Render);
                break;
            case TerminalRenderAction.StartThrottle:
                _renderThrottleTimer.Interval = decision.ThrottleDelay;
                _renderThrottleTimer.Start();
                break;
        }
    }

    /// <summary>
    /// A view that is not on screen (a background tab parked by the host, a collapsed pane) keeps
    /// parsing its output — the buffer, title, shell marks and agent hooks stay current — but does
    /// not build render snapshots or invalidate the surface. Hosts with many busy terminals (several
    /// agent sessions redrawing a status line) otherwise pay a full render per terminal per frame on
    /// the UI thread. The title is the one render-side output hosts watch while hidden, so it is
    /// still raised here. The deferred frame is drawn once when the view becomes visible.
    /// </summary>
    private bool DeferRenderWhileHidden()
    {
        if (IsCopyModeActive)
        {
            _renderThrottleTimer.Stop();
            UpdateWindowTitle();
            return true; // 抜けるときにまとめて描く
        }

        if (IsVisible || _renderHiddenForTests)
        {
            return false;
        }

        _renderDeferredWhileHidden = true;
        _surfaceSyncedWhileHidden = false;
        _renderThrottleTimer.Stop();
        UpdateWindowTitle();
        return true;
    }

    /// <summary>
    /// The surface, brought up to date first when rendering was deferred while hidden. Anything that
    /// reads the surface's lines (find, the host's match list, hints) goes through this, so a hidden
    /// tab answers from its current output, not from the last frame drawn before it was hidden.
    /// The deferred on-screen render still happens when the view becomes visible.
    /// </summary>
    private TerminalSurfaceControl CurrentSurface
    {
        get
        {
            if (_renderDeferredWhileHidden && !_surfaceSyncedWhileHidden)
            {
                _surfaceSyncedWhileHidden = true;
                TerminalOutput.UpdateSnapshot(ApplyFolds(_terminalBuffer.CreateRenderSnapshot(showCursor: false)));
            }

            return TerminalOutput;
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || !_renderDeferredWhileHidden)
        {
            return;
        }

        // After layout: the view was collapsed, so its viewport metrics settle only in the coming
        // layout pass, and the auto-follow scroll needs them.
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_renderDeferredWhileHidden || !IsVisible)
            {
                return;
            }

            _renderDeferredWhileHidden = false;
            RequestDocumentRender(immediate: true);
        }, DispatcherPriority.Loaded);
    }

    private void PerformDocumentRender()
    {
        _renderCoordinator.BeginDispatchedRender();
        RenderTerminal();
    }

    private void RenderThrottleTimer_Tick(object? sender, EventArgs e)
    {
        _renderThrottleTimer.Stop();
        if (_renderCoordinator.OnThrottleTick())
        {
            _ = Dispatcher.BeginInvoke(PerformDocumentRender, DispatcherPriority.Render);
        }
    }

    private void RenderTerminal()
    {
        if (DeferRenderWhileHidden())
        {
            return;
        }

        if (_renderCoordinator.IsRendering)
        {
            RequestDocumentRender();
            return;
        }

        bool isAlternateScreenActive = _terminalBuffer.IsAlternateScreenActive;
        UpdateTerminalSurfaceViewportFloor();
        ApplyAlternateScreenViewportMode(isAlternateScreenActive);
        double preservedDistanceFromBottom = isAlternateScreenActive ? 0 : GetDistanceFromBottom();
        ReadingPosition reading = CaptureReadingPosition();
        if (!_renderCoordinator.TryBeginRender())
        {
            RequestDocumentRender();
            return;
        }

        try
        {
            SyncCommandMarks();
            AnsiTerminalBuffer.TerminalRenderSnapshot snapshot = ApplyFolds(_terminalBuffer.CreateRenderSnapshot(showCursor: false));
            TerminalOutput.UpdateSnapshot(snapshot);
            // Restore the viewport (auto-follow scroll) BEFORE positioning the input proxy so the
            // IME composition window is anchored to the post-scroll content position. The
            // ScrollViewer's VerticalOffset is still stale until its deferred scroll lands, so the
            // resolved target offset is threaded into the proxy layout explicitly.
            double restoredVerticalOffset = RestoreTerminalViewport(preservedDistanceFromBottom, reading);
            UpdateInputProxyPosition(restoredVerticalOffset);
            UpdateWindowTitle();
            UpdateFindMatchCount();
            UpdateTerminalChrome();
        }
        finally
        {
            _renderCoordinator.EndRender(DateTime.UtcNow);
            // 代替画面に入っている間に見送った分は、主画面に戻って描いたところで拾い直す。
            if (_terminalBuffer.IsHistoryReflowPending && !isAlternateScreenActive && !_historyReflowTimer.IsEnabled)
            {
                _historyReflowTimer.Start();
            }

            TerminalLatencyTrace.Write(this, "rendered");
        }
    }

    // Unfocused, the cursor stays up as a steady hollow cell (see UpdateCursorOverlay) so a split
    // still shows where its input would go; only the focused cursor blinks.
    private bool ShouldShowCursor()
    {
        return _session is not null &&
            (!HasTerminalInputFocus() || !_terminalBuffer.CursorBlinkEnabled || _cursorBlinkVisible);
    }

    private bool HasTerminalInputFocus()
    {
        return TerminalInputProxy.IsKeyboardFocusWithin || TerminalOutput.IsKeyboardFocusWithin;
    }

    private void UpdateTerminalFocusState(bool focused)
    {
        _isTerminalFocused = focused;
        _cursorBlinkVisible = focused || !_terminalBuffer.CursorBlinkEnabled;
        // Focus always ends up on the hidden input proxy, which no longer appears in the automation
        // tree; hand the focus report to the surface so screen readers still announce the terminal.
        TerminalOutput.SetDelegatedKeyboardFocus(focused);
        if (_isRenderingTerminal)
        {
            return;
        }

        UpdateOverlayState();
    }

    private void QueueTerminalInputFocus()
    {
        if (_session is null)
        {
            return;
        }

        FocusTerminalInput();
    }

    private void FocusTerminalInput()
    {
        if (_session is null)
        {
            return;
        }

        ResetInputProxyText();
        UpdateInputProxyPosition();
        Keyboard.Focus(TerminalInputProxy);
    }

    private void UpdateInputProxyPosition(double? overrideVerticalOffset = null)
    {
        var (charWidth, charHeight) = MeasureCharacterCell();
        TerminalViewportMetrics viewport = GetTerminalViewportMetrics(overrideVerticalOffset);
        Rect viewportBounds = new(
            viewport.ViewportLeft,
            viewport.ViewportTop,
            Math.Max(0, viewport.ViewportRight - viewport.ViewportLeft),
            Math.Max(0, viewport.ViewportBottom - viewport.ViewportTop));
        UpdateInputProxyFont(charWidth);

        // Folds only ever cover scrollback, so the screen just moves up by what they hide.
        int absoluteCursorLine = ResolveRenderedCursorLine(
            _terminalBuffer.CursorRow,
            _terminalBuffer.ScrollbackLineCount - _foldMap.HiddenLineCount,
            _terminalBuffer.IsAlternateScreenActive,
            CurrentSurface.LineCount);
        int cursorColumn = _terminalBuffer.CursorColumn;
        double rowLeft = viewport.ContentLeft;
        double rowTop = viewport.ContentTop + (absoluteCursorLine * charHeight);
        double left = rowLeft + (cursorColumn * charWidth);

        // The proxy covers the cursor's whole row and the rows below it: its first line starts at the
        // cursor column and the text wraps at the terminal's right edge, the way the shell will lay
        // out the committed text. RichTextBox insets its text a few pixels; the box is widened and
        // moved left by that much so the text itself lines up with the cells.
        int columns = Math.Max(1, _terminalBuffer.Columns);
        TerminalInputProxy.FlowDirection = FlowDirection.LeftToRight;
        TerminalInputProxy.CaretBrush = Brushes.Transparent;
        Canvas.SetTop(TerminalInputProxy, rowTop);
        TerminalInputProxy.LayOutOnGrid(cursorColumn * charWidth, columns * charWidth, charHeight);
        double insetLeft = TerminalInputProxy.ContentInsetLeft;
        Canvas.SetLeft(TerminalInputProxy, rowLeft - insetLeft);
        // The history popup hangs off the proxy; keep it over the cursor, not the row's start.
        HistoryPopup.HorizontalOffset = insetLeft + (cursorColumn * charWidth);
        TerminalInputProxy.UpdateLayout();

        bool cursorRowVisible = rowTop + charHeight > viewportBounds.Top && rowTop < viewportBounds.Bottom;
        TerminalCompositionFlow? flow = null;
        Rect? proxyCaretBounds = null;
        if (ShouldUseProxyCaret() && charWidth > 0 && charHeight > 0)
        {
            if (!cursorRowVisible)
            {
                // Scrolled away from the input: keep the composition on screen at the nearest edge
                // rather than typing blind. The grid is left alone - the cursor row isn't shown.
                double clampedTop = Math.Clamp(rowTop, viewportBounds.Top, Math.Max(viewportBounds.Top, viewportBounds.Bottom - charHeight));
                Canvas.SetTop(TerminalInputProxy, clampedTop);
            }
            else if (TerminalInputProxy.TryGetEndLocation(charHeight, out int endRow, out double endX))
            {
                int endColumn = (int)Math.Ceiling((endX / charWidth) - 0.05);
                int shiftRows = ResolveCompositionShiftRows(rowTop, endRow, charHeight, viewportBounds);
                double proxyTop = rowTop - (shiftRows * charHeight);
                if (shiftRows > 0)
                {
                    Canvas.SetTop(TerminalInputProxy, proxyTop);
                }

                flow = new TerminalCompositionFlow(absoluteCursorLine, cursorColumn, endRow, endColumn, shiftRows);
                if (TerminalInputProxy.TryGetCaretLocation(charHeight, out int caretRow, out double caretX))
                {
                    proxyCaretBounds = new Rect(rowLeft + caretX, proxyTop + (caretRow * charHeight), 0, charHeight);
                }
            }
        }

        TerminalOutput.SetCompositionFlow(flow);
        if (IsCopyModeActive)
        {
            UpdateCopyModeCursorOverlay(rowLeft, viewport.ContentTop, charWidth, charHeight, viewportBounds);
            return;
        }

        Rect cursorBounds = CalculateCursorBounds(
            left,
            rowTop,
            charWidth,
            charHeight,
            viewportBounds,
            ResolveOverlayCursorShape(_terminalBuffer.CursorShape, _isTerminalFocused),
            proxyCaretBounds,
            _terminalBuffer.CursorCellWidth);
        UpdateCursorOverlay(cursorBounds, absoluteCursorLine, invertCell: proxyCaretBounds is null);
    }

    /// <summary>
    /// How many rows the screen moves up so a composition that wraps past the bottom row stays in
    /// view, as the shell's own wrap would scroll it once the text is committed. Never so far that
    /// the cursor row itself leaves the top.
    /// </summary>
    internal static int ResolveCompositionShiftRows(double cursorRowTop, int compositionEndRow, double charHeight, Rect viewportBounds)
    {
        if (charHeight <= 0 || compositionEndRow <= 0)
        {
            return 0;
        }

        double overflow = cursorRowTop + ((compositionEndRow + 1) * charHeight) - viewportBounds.Bottom;
        if (overflow <= 0.5)
        {
            return 0;
        }

        int wanted = (int)Math.Ceiling((overflow - 0.5) / charHeight);
        int available = Math.Max(0, (int)Math.Floor((cursorRowTop - viewportBounds.Top + 0.5) / charHeight));
        return Math.Min(wanted, available);
    }

    // The proxy shows the IME composition where the committed text will go, so it has to draw it
    // the way the grid will: same fallback fonts, full-width glyphs at the size that fills two
    // cells. The font is rebuilt only when what it derives from - family, size, cell width - moves.
    private void UpdateInputProxyFont(double charWidth)
    {
        var key = (TerminalOutput.FontFamily.Source, TerminalOutput.FontSize, charWidth);
        if (key == _inputProxyFontKey)
        {
            return;
        }

        _inputProxyFontKey = key;
        TerminalInputProxy.FontFamily = TerminalOutput.CreateInputFontFamily();
        TerminalInputProxy.FontSize = TerminalOutput.FontSize;
        TerminalInputProxy.Document.FontFamily = TerminalInputProxy.FontFamily;
        TerminalInputProxy.Document.FontSize = TerminalInputProxy.FontSize;
    }

    private void ResetInputProxyText()
    {
        _imeInput.BeginReset();
        try
        {
            if (!string.IsNullOrEmpty(TerminalInputProxy.Text))
            {
                TerminalInputProxy.Clear();
            }
        }
        finally
        {
            _imeInput.EndReset();
        }

        QueueOverlayStateUpdate();
    }

    internal static Rect CalculateCursorBounds(
        double cursorLeft,
        double cursorTop,
        double charWidth,
        double charHeight,
        Rect viewportBounds,
        TerminalCursorShape cursorShape,
        Rect? proxyCaretBounds = null,
        int cursorCellWidth = 1)
    {
        double visualCursorLeft = proxyCaretBounds?.Left ?? cursorLeft;
        double visualCursorTop = proxyCaretBounds?.Top ?? cursorTop;
        return CalculateCursorOverlayBounds(
            visualCursorLeft,
            visualCursorTop,
            charWidth,
            charHeight,
            viewportBounds,
            cursorShape,
            // While composing, the caret sits inside the composition text, not on a grid cell.
            proxyCaretBounds is null ? cursorCellWidth : 1);
    }

    internal static int ResolveRenderedCursorLine(
        int cursorRow,
        int scrollbackLineCount,
        bool isAlternateScreenActive,
        int renderedLineCount)
    {
        int renderedScrollbackCount = isAlternateScreenActive ? 0 : scrollbackLineCount;
        return Math.Clamp(
            renderedScrollbackCount + cursorRow,
            0,
            Math.Max(0, renderedLineCount - 1));
    }

    private void UpdateCursorOverlay(Rect bounds, int renderedLine, bool invertCell)
    {
        if (bounds.IsEmpty || !ShouldShowCursorOverlay())
        {
            TerminalCursorOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        Brush background = BlockCursorBrush;

        switch (_terminalBuffer.CursorShape)
        {
            case TerminalCursorShape.Underline:
                background = AccentCursorBrush;
                break;
            case TerminalCursorShape.Bar:
                background = AccentCursorBrush;
                break;
        }

        // Unfocused: an outlined cell, so a split or a background window shows where input would
        // go without looking like the pane that has the keyboard.
        bool hollow = !_isTerminalFocused;
        // Focused block on a grid cell: the cell is drawn inverted inside the cursor, so the glyph
        // under it stays readable. Not while composing - the caret is inside the IME text then.
        bool inverted = !hollow && invertCell && _terminalBuffer.CursorShape == TerminalCursorShape.Block;
        if (inverted)
        {
            TerminalCursorCell.Show(TerminalOutput, renderedLine, _terminalBuffer.CursorColumn, BlockCursorFillColor);
        }

        TerminalCursorCell.Visibility = inverted ? Visibility.Visible : Visibility.Collapsed;
        TerminalCursorOverlay.Width = bounds.Width;
        TerminalCursorOverlay.Height = bounds.Height;
        TerminalCursorOverlay.Background = hollow || inverted ? Brushes.Transparent : background;
        TerminalCursorOverlay.BorderBrush = hollow ? UnfocusedCursorBorderBrush : null;
        TerminalCursorOverlay.BorderThickness = hollow ? new Thickness(1) : new Thickness(0);
        Canvas.SetLeft(TerminalCursorOverlay, bounds.Left);
        Canvas.SetTop(TerminalCursorOverlay, bounds.Top);
        TerminalCursorOverlay.Visibility = Visibility.Visible;
    }

    private static Rect CalculateCursorOverlayBounds(
        double left,
        double top,
        double charWidth,
        double charHeight,
        Rect viewportBounds,
        TerminalCursorShape cursorShape,
        int cursorCellWidth)
    {
        // When the cursor's line has scrolled out of the visible viewport, hide the overlay
        // instead of pinning it to the viewport edge so it tracks the actual input position.
        if (top + charHeight <= viewportBounds.Top || top >= viewportBounds.Bottom)
        {
            return Rect.Empty;
        }

        // A wide glyph takes two cells; a block or underline drawn one cell wide covers only its
        // left half. Other terminals size the cursor to the glyph, so this does too.
        double overlayWidth = Math.Max(2, Math.Ceiling(charWidth * Math.Clamp(cursorCellWidth, 1, 2)));
        double overlayHeight = Math.Max(2, Math.Ceiling(charHeight));

        switch (cursorShape)
        {
            case TerminalCursorShape.Underline:
                overlayHeight = Math.Max(2, Math.Ceiling(charHeight / 6));
                top += Math.Max(0, charHeight - overlayHeight);
                break;
            case TerminalCursorShape.Bar:
                overlayWidth = Math.Max(2, Math.Ceiling(charWidth / 6));
                break;
        }

        (double overlayLeft, double overlayTop) = ClampToViewport(left, top, overlayWidth, overlayHeight, viewportBounds);
        return new Rect(overlayLeft, overlayTop, overlayWidth, overlayHeight);
    }

    private static (double Left, double Top) ClampToViewport(double left, double top, double width, double height, Rect viewportBounds)
    {
        double maxLeft = Math.Max(viewportBounds.Left, viewportBounds.Right - width);
        double maxTop = Math.Max(viewportBounds.Top, viewportBounds.Bottom - height);
        return (
            Math.Clamp(left, viewportBounds.Left, maxLeft),
            Math.Clamp(top, viewportBounds.Top, maxTop));
    }

    /// <summary>An unfocused cursor is always drawn over the whole cell, whatever shape the app asked for.</summary>
    internal static TerminalCursorShape ResolveOverlayCursorShape(TerminalCursorShape shape, bool focused) =>
        focused ? shape : TerminalCursorShape.Block;

    private bool ShouldShowCursorOverlay()
    {
        return ShouldShowCursor() &&
            _terminalBuffer.CursorVisible;
    }

    private static Key GetEffectiveKey(KeyEventArgs e)
    {
        // Alt chords (and a lone F10) arrive as Key.System; the real key is in SystemKey. Without this
        // Alt+arrows, Alt+Enter, Alt+Backspace and F10 never reached the shell.
        Key key = e.Key switch
        {
            Key.ImeProcessed when e.ImeProcessedKey != Key.None => e.ImeProcessedKey,
            Key.System when e.SystemKey != Key.None => e.SystemKey,
            _ => e.Key
        };

        if (key == Key.ImeProcessed)
        {
            key = ResolveImeProcessedSpecialKey();
        }

        return key == Key.Return ? Key.Enter : key;
    }

    private static Key ResolveImeProcessedSpecialKey()
    {
        if (Keyboard.IsKeyDown(Key.Enter) || Keyboard.IsKeyDown(Key.Return))
        {
            return Key.Enter;
        }

        if (Keyboard.IsKeyDown(Key.Back))
        {
            return Key.Back;
        }

        if (Keyboard.IsKeyDown(Key.Tab))
        {
            return Key.Tab;
        }

        if (Keyboard.IsKeyDown(Key.Escape))
        {
            return Key.Escape;
        }

        if (Keyboard.IsKeyDown(Key.Up))
        {
            return Key.Up;
        }

        if (Keyboard.IsKeyDown(Key.Down))
        {
            return Key.Down;
        }

        if (Keyboard.IsKeyDown(Key.Left))
        {
            return Key.Left;
        }

        if (Keyboard.IsKeyDown(Key.Right))
        {
            return Key.Right;
        }

        if (Keyboard.IsKeyDown(Key.Home))
        {
            return Key.Home;
        }

        if (Keyboard.IsKeyDown(Key.End))
        {
            return Key.End;
        }

        if (Keyboard.IsKeyDown(Key.Insert))
        {
            return Key.Insert;
        }

        if (Keyboard.IsKeyDown(Key.Delete))
        {
            return Key.Delete;
        }

        if (Keyboard.IsKeyDown(Key.PageUp))
        {
            return Key.PageUp;
        }

        if (Keyboard.IsKeyDown(Key.PageDown))
        {
            return Key.PageDown;
        }

        return Key.ImeProcessed;
    }

    private bool HasPendingProxyText()
    {
        return !string.IsNullOrEmpty(TerminalInputProxy.Text);
    }

    internal static bool ShouldUseProxyCaret(bool hasPendingProxyText, bool imeCompositionActive)
    {
        return TerminalImeInputCoordinator.ShouldUseProxyCaretForState(
            hasPendingProxyText,
            imeCompositionActive);
    }

    private bool ShouldUseProxyCaret()
    {
        return _imeInput.ShouldUseProxyCaret;
    }

    private void QueueOverlayStateUpdate()
    {
        if (_overlayUpdateQueued)
        {
            return;
        }

        _overlayUpdateQueued = true;
        _ = Dispatcher.BeginInvoke(() =>
        {
            _overlayUpdateQueued = false;
            UpdateOverlayState();
        }, DispatcherPriority.Render);
    }

    private void UpdateOverlayState()
    {
        if (_isRenderingTerminal)
        {
            return;
        }

        UpdateInputProxyPosition();
    }

    private bool SendTerminalText(string text, bool prefixAltIfNeeded)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (prefixAltIfNeeded)
        {
            ModifierKeys modifiers = GetTerminalModifiers();
            if ((modifiers & ModifierKeys.Alt) != 0 && (modifiers & ModifierKeys.Control) == 0 &&
                _terminalBuffer.AltSendsEscape)
            {
                text = $"\u001b{text}";
            }
        }

        return SendUserInput(text);
    }

    private bool FlushInputProxyText()
    {
        _imeInput.OnProxyTextChanged(HasPendingProxyText());
        if (!_imeInput.CanFlushProxyText())
        {
            return false;
        }

        if (!SendTerminalText(TerminalInputProxy.Text, prefixAltIfNeeded: true))
        {
            return false;
        }

        ResetInputProxyText();
        return true;
    }

    private void QueuePendingProxyTextFlushAfterImeConfirm()
    {
        if (!_imeInput.TryQueueDeferredFlush())
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(FlushPendingProxyTextAfterImeConfirm, DispatcherPriority.Input);
    }

    private void FlushPendingProxyTextAfterImeConfirm()
    {
        if (!_imeInput.TryConsumeDeferredFlush())
        {
            return;
        }

        if (!FlushInputProxyText())
        {
            QueueOverlayStateUpdate();
        }
    }

    private void TerminalScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ShouldRefreshViewportSize(e.ViewportWidthChange, e.ViewportHeightChange))
        {
            QueueTerminalViewportSizeUpdate();
        }

        // Before the render guard: while following live output the top line moves on every
        // render, and the running command should pin as soon as its own line scrolls away.
        UpdateStickyCommand();
        if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0 || e.ViewportWidthChange != 0)
        {
            UpdateScrollMarkers();
        }

        // The labels are pinned to rows; once the rows move they would point at the wrong text.
        if (e.VerticalChange != 0 || e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0)
        {
            ExitHintMode();
        }
        if (_isRenderingTerminal)
        {
            return;
        }

        if (IsResizeOnlyScrollChange(e.VerticalChange, e.ViewportHeightChange, e.ExtentHeightChange))
        {
            // The view changed size; nobody moved the reading position. Shrinking keeps the old
            // offset, so the bottom rows slide out under the view. Reading that as "scrolled up"
            // stopped following, and every later resize step kept (and grew) the gap: dragging a
            // window edge pushed the prompt out of sight a row at a time. Keep the follow state and
            // pin back to the bottom in the same layout pass.
            if (_viewportState.FollowOutput && !_terminalBuffer.IsAlternateScreenActive)
            {
                TerminalOutput.SetVerticalOffset(Math.Max(0, TerminalOutput.ExtentHeight - TerminalOutput.ViewportHeight));
            }

            QueueOverlayStateUpdate();
            return;
        }

        UpdateFollowOutputState();
        // Reposition the cursor/input overlay so it tracks the content as the user scrolls
        // (and hides once the cursor line leaves the viewport) rather than staying pinned.
        QueueOverlayStateUpdate();
    }

    private double GetDistanceFromBottom()
    {
        return Math.Max(
            0,
            TerminalOutput.ExtentHeight - TerminalOutput.VerticalOffset - TerminalOutput.ViewportHeight);
    }

    /// <summary>The buffer line at the top of the view, and how far into it the view starts.</summary>
    private readonly record struct ReadingPosition(int BufferLine, double Within);

    // Line 0 as numbered at the last render, which is what the surface still shows when the next one begins.
    private TerminalLineMark _renderedLineOrigin;

    /// <summary>Read before the surface and the folds take the new frame: both still describe the old one.</summary>
    private ReadingPosition CaptureReadingPosition()
    {
        double charHeight = Math.Max(MeasureCharacterCell().Height, 1.0);
        int displayLine = (int)((TerminalOutput.VerticalOffset + 0.01) / charHeight);
        return new(DisplayToBufferLine(displayLine), TerminalOutput.VerticalOffset - (displayLine * charHeight));
    }

    /// <summary>Where that line is in the new frame; null when the numbering was rebuilt (reflow, scrollback clear).</summary>
    private double? ResolveReadingOffset(ReadingPosition reading)
    {
        if (_renderedLineOrigin.Generation != _terminalBuffer.NumberingGeneration)
        {
            return null;
        }

        // A line the full scrollback has dropped leaves the view at the oldest one kept.
        long dropped = _terminalBuffer.MarkAbsoluteLine(0).EvictedLineCount - _renderedLineOrigin.EvictedLineCount;
        if (dropped > reading.BufferLine)
        {
            return 0;
        }

        double charHeight = Math.Max(MeasureCharacterCell().Height, 1.0);
        return (BufferToDisplayLine((int)(reading.BufferLine - dropped)) * charHeight) + reading.Within;
    }

    private double RestoreTerminalViewport(double preservedDistanceFromBottom, ReadingPosition reading)
    {
        bool isAlternateScreenActive = _terminalBuffer.IsAlternateScreenActive;
        // Read the surface's freshly-updated extent/viewport rather than the ScrollViewer's.
        // UpdateSnapshot recomputes the surface metrics synchronously, but the ScrollViewer's
        // ExtentHeight/ViewportHeight are only refreshed on its next layout pass (after the
        // InvalidateScrollInfo queued here). Using the stale ScrollViewer extent would scroll
        // to the previous bottom and fail to follow newly appended output.
        // Derive the follow state from this decision instead of re-reading the ScrollViewer,
        // whose offset/extent are stale until the deferred scroll lands.
        double targetOffset = _viewportState.ResolveRestoredVerticalOffset(
            isAlternateScreenActive,
            preservedDistanceFromBottom,
            TerminalOutput.ExtentHeight,
            TerminalOutput.ViewportHeight,
            ResolveReadingOffset(reading));
        _renderedLineOrigin = _terminalBuffer.MarkAbsoluteLine(0);
        // Set it on the surface itself, not through the ScrollViewer: the ScrollViewer queues the
        // scroll and applies it on a later layout pass, so a render inside a resize (reflow adds a
        // row, the offset still points at the old bottom) was drawn one frame off and then jumped.
        // The surface reports the new offset back to the ScrollViewer (InvalidateScrollInfo).
        TerminalOutput.SetVerticalOffset(targetOffset);
        if (isAlternateScreenActive)
        {
            TerminalScrollHost.ScrollToHorizontalOffset(0);
        }

        UpdateTerminalChrome();
        return targetOffset;
    }

    private void UpdateFollowOutputState()
    {
        _viewportState.UpdateFollowState(
            _terminalBuffer.IsAlternateScreenActive,
            GetDistanceFromBottom());
        UpdateTerminalChrome();
    }

    private void ApplyAlternateScreenViewportMode(bool isAlternateScreenActive)
    {
        if (!_viewportState.SetAlternateScreenMode(isAlternateScreenActive))
        {
            return;
        }
        ScrollBarVisibility visibility = isAlternateScreenActive
            ? ScrollBarVisibility.Disabled
            : ScrollBarVisibility.Auto;
        TerminalScrollHost.VerticalScrollBarVisibility = visibility;
        TerminalScrollHost.HorizontalScrollBarVisibility = visibility;
        if (isAlternateScreenActive)
        {
            TerminalScrollHost.ScrollToVerticalOffset(0);
            TerminalScrollHost.ScrollToHorizontalOffset(0);
        }
    }

    private void ReplaceTerminalBuffer(AnsiTerminalBuffer nextBuffer)
    {
        ExitCopyMode();
        nextBuffer.PixelMetricsProvider = MeasurePixelMetrics;
        nextBuffer.AmbiguousWidthIsWide = _terminalBuffer.AmbiguousWidthIsWide;
        nextBuffer.ApplyColorTheme(_colorTheme);
        _terminalBuffer.InputSequenceGenerated -= TerminalBuffer_InputSequenceGenerated;
        _terminalBuffer.ClipboardSetRequested -= TerminalBuffer_ClipboardSetRequested;
        _terminalBuffer.ClipboardQueryRequested -= TerminalBuffer_ClipboardQueryRequested;
        _terminalBuffer.CurrentDirectoryChanged -= TerminalBuffer_CurrentDirectoryChanged;
        _terminalBuffer.DesktopNotificationRequested -= TerminalBuffer_DesktopNotificationRequested;
        _terminalBuffer.ImageReceived -= TerminalBuffer_ImageReceived;
        _terminalBuffer.TaskbarProgressChanged -= TerminalBuffer_TaskbarProgressChanged;
        _terminalBuffer.ProgramStatusChanged -= TerminalBuffer_ProgramStatusChanged;
        _terminalBuffer.BellReceived -= TerminalBuffer_BellReceived;
        _terminalBuffer.ShellCommandZoneReceived -= TerminalBuffer_ShellCommandZoneReceived;
        _terminalBuffer.ShellCommandLineReceived -= TerminalBuffer_ShellCommandLineReceived;
        _terminalBuffer.ShellHistoryPathReceived -= TerminalBuffer_ShellHistoryPathReceived;
        _commandNavigation.ResetSession();
        _commandMarksRemovedHead = nextBuffer.RemovedHeadLineCount;
        ResetFolds();
        UpdateScrollMarkers();
        _agentCommands.ResetSession();
        _commandOutput.Reset();
        _capturedOutputs.Clear();
        _commandOutputSettleTimer.Stop();
        _lastReportedCommandLine = null;
        ResetStickyCommand();
        // Command history intentionally survives a restart so the user keeps their history.
        _terminalBuffer = nextBuffer;
        _terminalBuffer.InputSequenceGenerated += TerminalBuffer_InputSequenceGenerated;
        _terminalBuffer.ClipboardSetRequested += TerminalBuffer_ClipboardSetRequested;
        _terminalBuffer.ClipboardQueryRequested += TerminalBuffer_ClipboardQueryRequested;
        _terminalBuffer.CurrentDirectoryChanged += TerminalBuffer_CurrentDirectoryChanged;
        _terminalBuffer.DesktopNotificationRequested += TerminalBuffer_DesktopNotificationRequested;
        _terminalBuffer.ImageReceived += TerminalBuffer_ImageReceived;
        _terminalBuffer.TaskbarProgressChanged += TerminalBuffer_TaskbarProgressChanged;
        _terminalBuffer.ProgramStatusChanged += TerminalBuffer_ProgramStatusChanged;
        _terminalBuffer.BellReceived += TerminalBuffer_BellReceived;
        _terminalBuffer.ShellCommandZoneReceived += TerminalBuffer_ShellCommandZoneReceived;
        _terminalBuffer.ShellCommandLineReceived += TerminalBuffer_ShellCommandLineReceived;
        _terminalBuffer.ShellHistoryPathReceived += TerminalBuffer_ShellHistoryPathReceived;

        // 新しいセッションはタスクバー進捗をクリアした状態から始める。
        SetTaskbarProgress(_taskbarProgress.Clear());
        // プログラムの申告も新しい画面（空の表）から。前のセッションの「承認待ち」を残さない。
        RaiseProgramStatusChanged();
    }

    private void TerminalBuffer_ShellHistoryPathReceived(object? sender, string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            _shellHistoryPath = path;
        }
    }

    private void TerminalBuffer_InputSequenceGenerated(object? sender, string text)
    {
        if (_session is null || string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            _session.Write(text);
        }
        catch (Exception ex)
        {
            SetStatus($"Terminal response failed: {ex.Message}");
        }
    }

    private void TerminalBuffer_ClipboardSetRequested(object? sender, string text)
    {
        try
        {
            Clipboard.SetText(text ?? string.Empty);
            SetStatus("Clipboard updated by terminal.");
        }
        catch (Exception ex)
        {
            SetStatus($"Clipboard update failed: {ex.Message}");
        }
    }

    private void TerminalBuffer_CurrentDirectoryChanged(object? sender, string path)
    {
        if (_session is null)
        {
            return;
        }

        if (!_launchState.TryUpdateActiveWorkingDirectory(
                path,
                Environment.CurrentDirectory,
                Path.GetFullPath,
                out string? canonicalPath))
        {
            return;
        }

        _suppressWorkingDirectoryTextChanged = true;
        WorkingDirectoryTextBox.Text = canonicalPath;
        _suppressWorkingDirectoryTextChanged = false;
        UpdateTerminalChrome();
    }

    private void TerminalBuffer_DesktopNotificationRequested(object? sender, Terminal.Buffer.TerminalDesktopNotification notification)
    {
        if (_session is null)
        {
            return;
        }

        // Process はディスパッチャスレッドで実行されるため、そのまま UI 処理してよい。
        var args = new TerminalNotificationEventArgs(notification.Title, notification.Body);
        NotificationReceived?.Invoke(this, args);
        if (!args.Handled)
        {
            ShowToastNotification(notification.DisplayText);
        }
    }

    private void TerminalBuffer_ProgramStatusChanged(object? sender, EventArgs e) => RaiseProgramStatusChanged();

    private void RaiseProgramStatusChanged()
        => ProgramStatusChanged?.Invoke(this, new ProgramStatusChangedEventArgs(_terminalBuffer.ProgramStatus));

    private void TerminalBuffer_TaskbarProgressChanged(object? sender, Terminal.Buffer.TaskbarProgressEventArgs e)
    {
        SetTaskbarProgress(_taskbarProgress.ApplyOscProgress(e.State, e.Progress));
    }

    private void SetTaskbarProgress(TerminalTaskbarProgress progress)
    {
        TaskbarProgressChanged?.Invoke(
            this,
            new TaskbarProgressChangedEventArgs(progress.State, progress.Progress));
    }

    private void TerminalBuffer_BellReceived(object? sender, EventArgs e)
    {
        // Process はディスパッチャスレッドで実行されるため、そのまま UI 処理してよい。
        HasPendingBell = true;
        SignalBell();
        BellRang?.Invoke(this, EventArgs.Empty);
    }

    // 可聴ベルの再生。将来的に設定でオン/オフできるよう、鳴動処理はこの一箇所に集約する。
    private void PlayBell()
    {
        System.Media.SystemSounds.Beep.Play();
    }

    // The buffer's RemovedHeadLineCount when the command marks were last brought up to date.
    private long _commandMarksRemovedHead;

    /// <summary>
    /// Keeps the OSC 133 marks pointing at their lines after lines left the head of the buffer (the
    /// scrollback limit, or a clear such as <c>cls</c>). Without this every mark - and so sticky
    /// scroll, the scrollbar ticks, command jumps and folds - drifts onto later text.
    /// </summary>
    private void SyncCommandMarks()
    {
        long removed = _terminalBuffer.RemovedHeadLineCount;
        if (removed == _commandMarksRemovedHead)
        {
            return;
        }

        int delta = (int)Math.Min(int.MaxValue, removed - _commandMarksRemovedHead);
        _commandMarksRemovedHead = removed;
        if (_commandNavigation.ShiftUp(delta))
        {
            _stickyCommandLine = null;
            UpdateScrollMarkers();
        }
    }

    private void TerminalBuffer_ShellCommandZoneReceived(object? sender, ShellCommandZoneEventArgs e)
    {
        if (_terminalBuffer.IsReplaying)
        {
            OnReplayedShellCommandZone(e);
            return;
        }

        SyncCommandMarks();
        _isShellCommandExecuting = e.ZoneType switch
        {
            ShellCommandZoneType.CommandExecuted => true,
            ShellCommandZoneType.CommandDone or ShellCommandZoneType.PromptStart => false,
            _ => _isShellCommandExecuting
        };
        // Record first so the activity event and the status line can report the duration.
        _commandNavigation.Observe(e.ZoneType, e.AbsoluteLine, e.ExitCode, DateTime.UtcNow);
        UpdateScrollMarkers();

        OnAgentShellCommandZone(e);
        OnOutputTapShellZone(e);
        OnCommandOutputZone(e);
        RaiseShellCommandActivity(e);
        if (e.ZoneType == ShellCommandZoneType.PromptStart)
        {
            // The E line belongs to the command that just finished; the next prompt starts afresh.
            _lastReportedCommandLine = null;
            // A cleared screen can reuse line numbers, so re-read the pinned text rather than trust the cache.
            _stickyCommandLine = null;
        }

        UpdateStickyCommand();

        if (e.ZoneType == ShellCommandZoneType.CommandDone &&
            FormatCommandFinishedStatus(e.ExitCode, _commandNavigation.LastCommand?.Duration) is { } status)
        {
            SetStatus(status);
        }
    }

    /// <summary>
    /// The status line for a finished command: a failure always, a success only when it ran long
    /// enough for the time to be worth reading (a quick <c>ls</c> should not churn the status bar).
    /// </summary>
    internal static string? FormatCommandFinishedStatus(int? exitCode, TimeSpan? duration)
    {
        string? took = duration is { } d ? FormatCommandDuration(d) : null;
        if (exitCode is { } code && code != 0)
        {
            return took is null
                ? $"Command exited with code {code}."
                : $"Command exited with code {code} after {took}.";
        }

        return duration is { } elapsed && elapsed >= CommandDurationStatusThreshold
            ? $"Command finished in {took}."
            : null;
    }

    private static readonly TimeSpan CommandDurationStatusThreshold = TimeSpan.FromSeconds(1);

    /// <summary>Compact human duration: <c>850ms</c>, <c>12.3s</c>, <c>4m 05s</c>, <c>1h 02m</c>.</summary>
    internal static string FormatCommandDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        if (duration.TotalSeconds < 1)
        {
            return $"{(int)duration.TotalMilliseconds}ms";
        }

        if (duration.TotalMinutes < 1)
        {
            return $"{duration.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}s";
        }

        if (duration.TotalHours < 1)
        {
            return $"{(int)duration.TotalMinutes}m {duration.Seconds:00}s";
        }

        return $"{(int)duration.TotalHours}h {duration.Minutes:00}m";
    }

    private void TerminalBuffer_ShellCommandLineReceived(object? sender, string command)
    {
        // Kept verbatim (even when the history dedupes it) so ShellCommandActivity can report
        // every run, including one repeated back-to-back.
        _lastReportedCommandLine = string.IsNullOrWhiteSpace(command) ? null : command.Trim();
        if (_terminalBuffer.IsReplaying)
        {
            // A redrawn command line belongs to a command that is still running (see
            // OnReplayedShellCommandZone); it was recorded when it was typed.
            return;
        }

        RecordCommandHistory(command);
    }

    /// <summary>
    /// A mark inside a replayed snapshot (a session re-attached from a host that kept it alive).
    /// It is history being redrawn: it still places prompts and commands for navigation, folding and
    /// sticky scroll, but reports nothing as happening now — otherwise every re-attach would announce
    /// old commands as freshly run. The one thing carried forward is a command still running: its C
    /// opens an output range so the D that arrives live later completes it.
    /// </summary>
    private void OnReplayedShellCommandZone(ShellCommandZoneEventArgs e)
    {
        SyncCommandMarks();
        _isShellCommandExecuting = e.ZoneType switch
        {
            ShellCommandZoneType.CommandExecuted => true,
            ShellCommandZoneType.CommandDone or ShellCommandZoneType.PromptStart => false,
            _ => _isShellCommandExecuting
        };
        // When a redrawn command ran is not known here: no start time, so no made-up durations.
        _commandNavigation.Observe(e.ZoneType, e.AbsoluteLine, e.ExitCode, nowUtc: null);
        _agentCommands.OnShellZone(e, static (_, _) => string.Empty);
        switch (e.ZoneType)
        {
            case ShellCommandZoneType.CommandExecuted:
                _commandOutput.Reset();
                _commandOutput.OnCommandExecuted(_terminalBuffer, e.AbsoluteLine, _lastReportedCommandLine);
                break;
            case ShellCommandZoneType.CommandDone:
                _commandOutput.Reset();
                break;
            case ShellCommandZoneType.PromptStart:
                _commandOutput.OnPromptStart(_terminalBuffer.MarkAbsoluteLine(e.AbsoluteLine));
                _lastReportedCommandLine = null;
                _stickyCommandLine = null;
                break;
        }

        UpdateScrollMarkers();
        UpdateStickyCommand();
    }

    private void RecordCommandHistory(string command)
    {
        if (!_historyState.Record(command))
        {
            return;
        }

        CommandHistoryRecorded?.Invoke(this, command);

        if (HistoryPopup.IsOpen)
        {
            UpdateHistoryResults();
        }
    }

    private void RaiseShellCommandActivity(ShellCommandZoneEventArgs e)
    {
        if (ShellCommandActivity is not { } handlers)
        {
            return;
        }

        var phase = e.ZoneType switch
        {
            ShellCommandZoneType.PromptStart => ShellCommandPhase.PromptStart,
            ShellCommandZoneType.CommandStart => ShellCommandPhase.CommandStart,
            ShellCommandZoneType.CommandExecuted => ShellCommandPhase.CommandExecuted,
            _ => ShellCommandPhase.CommandDone,
        };
        string? commandLine = phase is ShellCommandPhase.CommandExecuted or ShellCommandPhase.CommandDone
            ? _lastReportedCommandLine
            : null;
        TimeSpan? duration = phase == ShellCommandPhase.CommandDone ? _commandNavigation.LastCommand?.Duration : null;
        handlers(this, new ShellCommandActivityEventArgs(phase, e.ExitCode, commandLine, duration));
    }

    private void OnCommandOutputZone(ShellCommandZoneEventArgs e)
    {
        // Captured even without a CommandOutputCaptured subscriber: it backs "Copy Command Output".
        switch (e.ZoneType)
        {
            case ShellCommandZoneType.CommandExecuted:
                // Pasted lines can start the next command before the previous one settled: cut it at this C.
                if (_commandOutput.HasPending)
                {
                    _commandOutputSettleTimer.Stop();
                    RaiseCommandOutput(_commandOutput.CompleteRange(_terminalBuffer, e.AbsoluteLine, _lastReportedCommandLine));
                }

                _commandOutput.OnCommandExecuted(_terminalBuffer, e.AbsoluteLine, _lastReportedCommandLine);
                break;
            case ShellCommandZoneType.PromptStart:
                _commandOutput.OnPromptStart(_terminalBuffer.MarkAbsoluteLine(e.AbsoluteLine));
                break;
            case ShellCommandZoneType.CommandDone:
                if (_commandOutput.OnCommandDone(e.ExitCode))
                {
                    _commandOutputSettleTimer.Stop();
                    _commandOutputSettleTimer.Start();
                }

                break;
        }
    }

    private void CommandOutputSettleTimer_Tick(object? sender, EventArgs e)
    {
        _commandOutputSettleTimer.Stop();
        SettleCommandOutput();
    }

    /// <summary>Output has gone quiet after D: the cursor now sits on the new prompt, so the range ends
    /// where that prompt starts (a long prompt wraps onto rows above the cursor's; a multi-line prompt
    /// has hard lines above it too).</summary>
    private void SettleCommandOutput()
    {
        if (_commandOutput.HasPending)
        {
            RaiseCommandOutput(_commandOutput.CompleteRange(_terminalBuffer, _commandOutput.ResolveSettledEnd(_terminalBuffer)));
        }
    }

    private void RaiseCommandOutput(CommandOutputRange? range)
    {
        if (range is null)
        {
            return;
        }

        RememberCapturedOutput(range);
        // The text is only read out for a subscriber; "Copy Command Output" reads it on demand.
        if (CommandOutputCaptured is { } handlers &&
            TerminalCommandOutputCoordinator.Extract(_terminalBuffer, range) is { } args)
        {
            handlers(this, args);
        }
    }

    /// <summary>Test seam: runs the settle step that the timer would run once output goes quiet.</summary>
    internal void SettleCommandOutputForTests() => SettleCommandOutput();

    /// <summary>Feeds raw PTY output into the terminal buffer; test seam for marker-driven events.</summary>
    internal void FeedOutputForTests(string data) => _terminalBuffer.Process(data);

    /// <summary>Runs output through the same path as the session's output pump (parse, then ask for a
    /// render); test seam for the hidden-view render deferral.</summary>
    internal void ProcessOutputForTests(string data) => ProcessOutputChunk(data, prioritizeRender: false);

    /// <summary>Runs the title update the render pass would run; test seam (rendering is deferred).</summary>
    internal void RefreshTitleForTests() => UpdateWindowTitle();

    /// <summary>The OSC 133 command marks as observed; test seam for line-position checks.</summary>
    internal TerminalCommandNavigationCoordinator CommandNavigationForTests => _commandNavigation;

    /// <summary>The scrollback length, i.e. the absolute line of the screen's top row.</summary>
    internal int ScreenTopLineForTests => _terminalBuffer.ScrollbackLineCount;

    private bool TryScrollToAdjacentCommandLine(bool upward)
    {
        if (!_commandNavigation.HasPrompts)
        {
            return false;
        }

        var (_, charHeight) = MeasureCharacterCell();
        int currentTopLine = DisplayToBufferLine((int)(TerminalScrollHost.VerticalOffset / Math.Max(charHeight, 1.0)));
        int? targetLine = _commandNavigation.FindAdjacent(currentTopLine, upward);
        if (!targetLine.HasValue)
        {
            return false;
        }

        ScrollToAbsoluteLine(targetLine.Value);
        return true;
    }

    private void ScrollToAbsoluteLine(int absoluteLine)
    {
        var (_, charHeight) = MeasureCharacterCell();
        double offset = BufferToDisplayLine(absoluteLine) * charHeight;
        TerminalScrollHost.ScrollToVerticalOffset(offset);
        _viewportState.StopFollowing();
        UpdateFollowOutputState();
    }

    private void ShowToastNotification(string message)
    {
        _toastDismissTimer.Stop();

        if (_toastPopup is null)
        {
            _toastPopup = new System.Windows.Controls.Primitives.Popup
            {
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                PlacementTarget = this,
                HorizontalOffset = 0,
                VerticalOffset = -70,
                AllowsTransparency = true,
                StaysOpen = true
            };
        }

        _toastPopup.Child = CreateToastBanner(message);
        _toastPopup.IsOpen = true;
        _toastDismissTimer.Start();
    }

    private void ToastDismissTimer_Tick(object? sender, EventArgs e)
    {
        _toastDismissTimer.Stop();
        if (_toastPopup is not null)
        {
            _toastPopup.IsOpen = false;
        }
    }

    private static System.Windows.UIElement CreateToastBanner(string message)
    {
        var border = new System.Windows.Controls.Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE8, 0x1E, 0x1E, 0x1E)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 10, 14, 10),
            MinWidth = 240,
            MaxWidth = 320,
            Child = new System.Windows.Controls.TextBlock
            {
                Text = message,
                Foreground = System.Windows.Media.Brushes.White,
                TextWrapping = System.Windows.TextWrapping.Wrap,
                FontSize = 13
            }
        };
        return border;
    }

    private void TerminalBuffer_ClipboardQueryRequested(object? sender, string selectionTargets)
    {
        if (_session is null)
        {
            return;
        }

        try
        {
            string text = Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty;
            _session.Write(_clipboardState.BuildOsc52Response(selectionTargets, text));
        }
        catch (Exception ex)
        {
            SetStatus($"Clipboard query failed: {ex.Message}");
        }
    }

    private void EmitFocusReport(bool focused)
    {
        if (!_terminalBuffer.FocusReportingEnabled || !SupportsTerminalInput())
        {
            return;
        }

        _ = SendTerminalInput(focused ? "\u001b[I" : "\u001b[O");
    }

    private bool TrySendMouseButtonEvent(MouseButtonEventArgs e, bool pressed)
    {
        TerminalMouseButton button = MapMouseButton(e.ChangedButton);
        if (pressed && button == TerminalMouseButton.Unsupported)
        {
            return false;
        }

        Point position = e.GetPosition(TerminalScrollHost);
        if (_terminalBuffer.MousePixelMode)
        {
            GetMousePixel(position, out int px, out int py);
            return ExecuteMouseAction(_mouseState.ResolveButton(BuildMouseState(), button, pressed, px, py));
        }

        if (!TryGetMouseCell(position, out int column, out int row))
        {
            return false;
        }

        return ExecuteMouseAction(_mouseState.ResolveButton(BuildMouseState(), button, pressed, column, row));
    }

    private bool TrySendMouseMoveEvent(MouseEventArgs e)
    {
        Point position = e.GetPosition(TerminalScrollHost);
        TerminalMouseButton button = ResolveCurrentMouseButton(e);
        if (_terminalBuffer.MousePixelMode)
        {
            GetMousePixel(position, out int px, out int py);
            return ExecuteMouseAction(_mouseState.ResolveMove(BuildMouseState(), button, px, py));
        }

        if (!TryGetMouseCell(position, out int column, out int row))
        {
            return false;
        }

        return ExecuteMouseAction(_mouseState.ResolveMove(BuildMouseState(), button, column, row));
    }

    private bool TrySendMouseWheelEvent(MouseWheelEventArgs e)
    {
        if (_terminalBuffer.MouseTrackingMode == TerminalMouseTrackingMode.Off)
        {
            return ExecuteMouseAction(_mouseState.ResolveWheel(
                BuildMouseState(), e.Delta, 1, 1));
        }

        Point position = e.GetPosition(TerminalScrollHost);
        if (_terminalBuffer.MousePixelMode)
        {
            GetMousePixel(position, out int px, out int py);
            return ExecuteMouseAction(_mouseState.ResolveWheel(
                BuildMouseState(), e.Delta, px, py));
        }

        if (!TryGetMouseCell(position, out int column, out int row))
        {
            return false;
        }

        return ExecuteMouseAction(_mouseState.ResolveWheel(
            BuildMouseState(), e.Delta, column, row));
    }

    private bool ExecuteMouseAction(TerminalMouseAction action)
    {
        if (!action.Handled)
        {
            return false;
        }

        if (action.BytePayload is not null)
        {
            return SendTerminalInput(action.BytePayload);
        }

        // No payload: the action was taken in without anything to send yet (part of a wheel notch).
        return action.TextPayload is null || SendTerminalInput(action.TextPayload);
    }

    private static TerminalMouseButton MapMouseButton(MouseButton button)
    {
        return button switch
        {
            MouseButton.Left => TerminalMouseButton.Left,
            MouseButton.Middle => TerminalMouseButton.Middle,
            MouseButton.Right => TerminalMouseButton.Right,
            _ => TerminalMouseButton.Unsupported
        };
    }

    private static TerminalMouseButton ResolveCurrentMouseButton(MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            return TerminalMouseButton.Left;
        }

        if (e.MiddleButton == MouseButtonState.Pressed)
        {
            return TerminalMouseButton.Middle;
        }

        if (e.RightButton == MouseButtonState.Pressed)
        {
            return TerminalMouseButton.Right;
        }

        return TerminalMouseButton.None;
    }

    private void TryCaptureTerminalMouse()
    {
        if (!_mouseState.ShouldAttemptCapture(BuildMouseState()))
        {
            return;
        }

        if (Mouse.Capture(TerminalOutput, CaptureMode.Element))
        {
            _mouseState.CaptureSucceeded();
        }
    }

    private void ReleaseTerminalMouseCaptureIfIdle()
    {
        ReleaseTerminalMouseCapture(force: false);
    }

    private void ReleaseTerminalMouseCapture(bool force)
    {
        bool isElementCaptured = ReferenceEquals(Mouse.Captured, TerminalOutput);
        if (!_mouseState.ShouldAttemptRelease(force, HasTrackedMouseButtonPressed(), isElementCaptured))
        {
            return;
        }

        if (isElementCaptured)
        {
            Mouse.Capture(null);
        }

        _mouseState.CaptureReleased();
    }

    private static bool HasTrackedMouseButtonPressed()
    {
        return Mouse.LeftButton == MouseButtonState.Pressed ||
            Mouse.MiddleButton == MouseButtonState.Pressed ||
            Mouse.RightButton == MouseButtonState.Pressed;
    }

    private static ModifierKeys GetTerminalModifiers(bool includeWindows = false)
    {
        ModifierKeys supported = ModifierKeys.Shift | ModifierKeys.Control | ModifierKeys.Alt;
        if (includeWindows)
        {
            supported |= ModifierKeys.Windows;
        }

        return Keyboard.Modifiers & supported;
    }

    private TerminalMouseState BuildMouseState() => new(
        SupportsTerminalInput(),
        _terminalBuffer.MouseTrackingMode,
        _terminalBuffer.MouseEncoding,
        _terminalBuffer.AlternateScrollEnabled,
        _terminalBuffer.IsAlternateScreenActive,
        BuildAlternateScrollSequence(Key.Up),
        BuildAlternateScrollSequence(Key.Down),
        GetTerminalMouseModifiers());

    private string? BuildAlternateScrollSequence(Key key) =>
        TerminalKeyChordTranslator.TranslateSpecialKey(
            key,
            ModifierKeys.None,
            _terminalBuffer.ApplicationCursorKeysEnabled,
            _terminalBuffer.ModifyOtherKeysLevel,
            _terminalBuffer.KittyKeyboardFlags);

    private static TerminalMouseModifiers GetTerminalMouseModifiers()
    {
        ModifierKeys modifiers = GetTerminalModifiers();
        TerminalMouseModifiers result = TerminalMouseModifiers.None;
        if (modifiers.HasFlag(ModifierKeys.Shift)) result |= TerminalMouseModifiers.Shift;
        if (modifiers.HasFlag(ModifierKeys.Control)) result |= TerminalMouseModifiers.Control;
        if (modifiers.HasFlag(ModifierKeys.Alt)) result |= TerminalMouseModifiers.Alt;
        return result;
    }

    private bool SupportsTerminalInput()
    {
        return _session?.Capabilities.SupportsTerminalInput ?? false;
    }

    private string BuildSessionStartedMessage(string commandLine)
    {
        if (_session is null)
        {
            return $"Started: {commandLine}";
        }

        return $"Started ({_session.Capabilities.DisplayName}): {commandLine}";
    }

    private bool TryGetMouseCell(Point position, out int column, out int row)
    {
        var (charWidth, charHeight) = MeasureCharacterCell();
        double x = Math.Max(0, position.X - TerminalOutput.Padding.Left);
        double y = Math.Max(0, position.Y - TerminalOutput.Padding.Top);
        column = Math.Clamp((int)(x / charWidth) + 1, 1, _viewportState.Columns);
        row = Math.Clamp((int)(y / charHeight) + 1, 1, _viewportState.Rows);
        return true;
    }

    private void GetMousePixel(Point position, out int px, out int py)
    {
        double x = Math.Max(0, position.X - TerminalOutput.Padding.Left);
        double y = Math.Max(0, position.Y - TerminalOutput.Padding.Top);
        px = Math.Max(1, (int)Math.Round(x) + 1);
        py = Math.Max(1, (int)Math.Round(y) + 1);
    }

    /// <summary>The surface's geometry in device pixels, for XTWINOPS; null before it is on screen.</summary>
    private TerminalPixelMetrics? MeasurePixelMetrics()
    {
        if (PresentationSource.FromVisual(TerminalOutput) is null || Window.GetWindow(this) is not { } window)
        {
            return null;
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(TerminalOutput);
        var (charWidth, charHeight) = MeasureCharacterCell();
        // The first cell, not the control's corner: the surface pads its content.
        Thickness padding = TerminalOutput.Padding;
        Point textOrigin = TerminalOutput.PointToScreen(new Point(padding.Left, padding.Top));
        Int32Rect windowRect = TerminalWindowGeometry.TryGetWindowRect(window, out Int32Rect outer)
            ? outer
            : new Int32Rect(0, 0, (int)Math.Round(window.ActualWidth * dpi.DpiScaleX), (int)Math.Round(window.ActualHeight * dpi.DpiScaleY));
        Int32Rect screenRect = TerminalWindowGeometry.TryGetMonitorRect(window, out Int32Rect monitor)
            ? monitor
            : new Int32Rect(0, 0, (int)Math.Round(SystemParameters.PrimaryScreenWidth * dpi.DpiScaleX), (int)Math.Round(SystemParameters.PrimaryScreenHeight * dpi.DpiScaleY));
        return new TerminalPixelMetrics(
            charWidth * dpi.DpiScaleX,
            charHeight * dpi.DpiScaleY,
            (int)Math.Round(textOrigin.X),
            (int)Math.Round(textOrigin.Y),
            windowRect.X,
            windowRect.Y,
            windowRect.Width,
            windowRect.Height,
            screenRect.Width,
            screenRect.Height);
    }

    private (double Width, double Height) MeasureCharacterCell()
    {
        Size size = TerminalOutput.CharacterCellSize;
        return (Math.Max(size.Width, 1.0), Math.Max(size.Height, 1.0));
    }

    /// <summary>A scroll notification caused only by the view or the content changing size: the
    /// offset itself did not move, so it says nothing about where the reader wants to be.</summary>
    internal static bool IsResizeOnlyScrollChange(double verticalChange, double viewportHeightChange, double extentHeightChange)
    {
        return verticalChange == 0 && (viewportHeightChange != 0 || extentHeightChange != 0);
    }

    internal static bool ShouldRefreshViewportSize(double viewportWidthChange, double viewportHeightChange)
    {
        return IsSignificantViewportChange(viewportWidthChange) ||
            IsSignificantViewportChange(viewportHeightChange);
    }

    private TerminalViewportMetrics GetTerminalViewportMetrics(double? overrideVerticalOffset = null)
    {
        Point viewportOrigin = TerminalScrollHost.TranslatePoint(
            new Point(TerminalOutput.Padding.Left, TerminalOutput.Padding.Top),
            TerminalViewportHost);
        Size scrollViewerViewportSize = ResolveTerminalScrollViewportSize(TerminalOutput.Padding);
        Size viewportSize = TerminalViewportSizing.ResolveViewportSize(
            TerminalOutput.RenderSize,
            TerminalOutput.BorderThickness,
            TerminalOutput.Padding,
            scrollViewerViewportSize);
        double horizontalOffset = TerminalScrollHost.HorizontalOffset;
        // During RenderTerminal the auto-follow scroll is queued but not yet applied, so the
        // ScrollViewer still reports the pre-scroll offset. Callers mid-render pass the resolved
        // target offset so the proxy/IME caret tracks the post-scroll content instead of lagging.
        double verticalOffset = overrideVerticalOffset ?? TerminalScrollHost.VerticalOffset;
        double viewportWidth = viewportSize.Width;
        double viewportHeight = viewportSize.Height;
        double viewportLeft = viewportOrigin.X;
        double viewportTop = viewportOrigin.Y;
        double viewportRight = viewportLeft + viewportWidth;
        double viewportBottom = viewportTop + viewportHeight;

        return new TerminalViewportMetrics(
            viewportLeft,
            viewportTop,
            viewportRight,
            viewportBottom,
            viewportLeft - horizontalOffset,
            viewportTop - verticalOffset,
            horizontalOffset,
            verticalOffset);
    }

    private Size ResolveTerminalScrollViewportSize(Thickness contentPadding)
    {
        return TerminalViewportSizing.ResolveScrollViewerViewportSize(
            new Size(TerminalScrollHost.ViewportWidth, TerminalScrollHost.ViewportHeight),
            new Size(TerminalScrollHost.ActualWidth, TerminalScrollHost.ActualHeight),
            new Size(TerminalViewportHost.ActualWidth, TerminalViewportHost.ActualHeight),
            contentPadding);
    }

    private void UpdateWindowTitle()
    {
        string rawTitle = _terminalBuffer.WindowTitle ?? string.Empty;
        if (!string.Equals(_lastRawWindowTitle, rawTitle, StringComparison.Ordinal))
        {
            _lastRawWindowTitle = rawTitle;
            WindowTitleChanged?.Invoke(this, rawTitle);
        }

        string nextTitle = TerminalTabTitleResolver.Resolve(
            _terminalBuffer.WindowTitle,
            GetEffectiveTabTitleCommandLine(),
            GetSelectedProfile());
        if (string.Equals(HeaderTitle, nextTitle, StringComparison.Ordinal))
        {
            return;
        }

        HeaderTitle = nextTitle;
        HeaderTitleChanged?.Invoke(this, nextTitle);
    }

    private string GetEffectiveTabTitleCommandLine()
    {
        return _launchState.GetActiveCommandLineOr(CommandTextBox.Text);
    }

    private void SetStatus(string message)
    {
        StatusText.Text = $"[{DateTime.Now:HH:mm:ss}] {message}";
        UpdateTerminalChrome();
    }

    public string CommandLine => _launchState.GetEffectiveCommandLine(TerminalProfileCatalog.BuildDefaultCommandLine());

    public string WorkingDirectory => _launchState.GetEffectiveWorkingDirectory(Environment.CurrentDirectory);

    public void FocusTerminal()
    {
        FocusTerminalInput();
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static string FormatExceptionMessage(Exception ex)
    {
        if (ex is Win32Exception win32)
        {
            return $"{win32.Message} (Win32={win32.NativeErrorCode}, HRESULT=0x{win32.HResult:X8})";
        }

        return $"{ex.Message} (HRESULT=0x{ex.HResult:X8})";
    }

    private static bool IsSignificantViewportChange(double change)
    {
        return !double.IsNaN(change) &&
            !double.IsInfinity(change) &&
            Math.Abs(change) > 0.001;
    }

    private void SessionWatchdog_Tick(object? sender, EventArgs e)
    {
        _ = BeginAutomaticRecovery();
    }

    private Task BeginAutomaticRecovery()
    {
        string recoveredCommandLine = _launchState.ActiveCommandLine;
        string recoveredWorkingDirectory = _launchState.ActiveWorkingDirectory;
        bool updateUi = false;
        Task<TerminalRecoveryResult> recovery = _sessionOrchestrator.RecoverStalledAsync(
            InitialOutputTimeout,
            IdleOutputTimeout,
            MaxAutoRecoveryAttempts,
            CreateRecoveryPreparation(
                isAutomatic: true,
                recoveredCommandLine,
                recoveredWorkingDirectory),
            () => StartTerminalAsync(focusTerminal: true),
            () =>
            {
                updateUi = true;
                UpdateUiState(_session is not null);
            });
        return ObserveRecoveryAsync(recovery, updateUi);
    }

    private async Task RecoverSessionAsync()
    {
        UpdateUiState(_session is not null);
        try
        {
            // Capture the active session's launch parameters before stopping
            string recoveredCommandLine = _launchState.ActiveCommandLine;
            string recoveredWorkingDirectory = _launchState.ActiveWorkingDirectory;

            ITerminalSession? session = _session;
            if (session is null)
            {
                return;
            }

            Task<TerminalRecoveryResult> recovery = _sessionOrchestrator.RecoverAsync(
                session,
                isAutomatic: false,
                MaxAutoRecoveryAttempts,
                CreateRecoveryPreparation(
                    isAutomatic: false,
                    recoveredCommandLine,
                    recoveredWorkingDirectory),
                () => StartTerminalAsync(focusTerminal: true));
            UpdateUiState(_session is not null);
            TerminalRecoveryResult result = await recovery;

            ApplyRecoveryResult(result);
        }
        finally
        {
            UpdateUiState(_session is not null);
        }
    }

    private Action CreateRecoveryPreparation(
        bool isAutomatic,
        string recoveredCommandLine,
        string recoveredWorkingDirectory) => () =>
    {
        if (!string.IsNullOrEmpty(recoveredCommandLine))
        {
            CommandTextBox.Text = recoveredCommandLine;
        }

        if (!string.IsNullOrEmpty(recoveredWorkingDirectory))
        {
            WorkingDirectoryTextBox.Text = recoveredWorkingDirectory;
        }

        SetStatus(isAutomatic
            ? "Initial output stalled. Unlocking and restarting session..."
            : "Recover requested. Unlocking and restarting session...");
    };

    private async Task ObserveRecoveryAsync(
        Task<TerminalRecoveryResult> recovery,
        bool updateUi)
    {
        if (updateUi)
        {
            UpdateUiState(_session is not null);
        }

        try
        {
            ApplyRecoveryResult(await recovery);
        }
        finally
        {
            if (updateUi)
            {
                UpdateUiState(_session is not null);
            }
        }
    }

    private void ApplyRecoveryResult(TerminalRecoveryResult result)
    {
        if (result.Status == TerminalRecoveryStatus.LimitReached)
        {
            SetStatus("Initial output stalled. Click Recover.");
        }
        else if (result.Status == TerminalRecoveryStatus.Failed && result.Error is not null)
        {
            SetStatus($"Recovery failed: {FormatExceptionMessage(result.Error)}");
        }
    }

    private (short Columns, short Rows) CalculateTerminalSize()
    {
        TerminalViewportMetrics viewport = GetTerminalViewportMetrics();
        double viewportWidth = viewport.ViewportRight - viewport.ViewportLeft;
        double viewportHeight = viewport.ViewportBottom - viewport.ViewportTop;
        var (charWidth, charHeight) = MeasureCharacterCell();

        short columns = TerminalViewportSizing.CalculateCellCount(
            viewportWidth,
            charWidth,
            fallback: 120,
            min: 20,
            max: 500);
        short rows = TerminalViewportSizing.CalculateCellCount(
            viewportHeight,
            charHeight,
            fallback: 30,
            min: 10,
            max: 300);

        return (columns, rows);
    }

    private readonly record struct TerminalViewportMetrics(
        double ViewportLeft,
        double ViewportTop,
        double ViewportRight,
        double ViewportBottom,
        double ContentLeft,
        double ContentTop,
        double HorizontalOffset,
        double VerticalOffset);
}
