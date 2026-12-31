using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Terminal.Unicode;
using Terminal.Settings;
using Terminal.Rendering;

using SimdVector = System.Numerics.Vector;

namespace Terminal.Buffer;

internal enum ShellCommandZoneType
{
    PromptStart,
    CommandStart,
    CommandExecuted,
    CommandDone
}

internal readonly record struct TerminalLineMark(int AbsoluteLine, long EvictedLineCount, int Generation);

internal sealed class ShellCommandZoneEventArgs(ShellCommandZoneType zoneType, int absoluteLine, int? exitCode) : EventArgs
{
    public ShellCommandZoneType ZoneType { get; } = zoneType;
    public int AbsoluteLine { get; } = absoluteLine;
    public int? ExitCode { get; } = exitCode;
}

/// <summary>
/// ConEmu 由来の OSC 9;4 タスクバー進捗シーケンスのパース結果。
/// <see cref="State"/> は 0=解除 / 1=通常 / 2=エラー / 3=不確定 / 4=一時停止(警告)、
/// <see cref="Progress"/> は 0–100 にクランプ済み。
/// </summary>
internal sealed class TaskbarProgressEventArgs(int state, int progress) : EventArgs
{
    public int State { get; } = state;
    public int Progress { get; } = progress;
}

internal enum TerminalMouseTrackingMode
{
    Off,
    // DECSET 9: presses only, no releases and no modifier bits.
    X10,
    // DECSET 1000: presses and releases, no motion.
    Normal,
    ButtonEvent,
    AnyEvent
}

internal enum TerminalMouseEncoding
{
    Default,
    Utf8,
    Sgr,
    Urxvt
}

internal enum TerminalCharacterSet
{
    Ascii,
    DecSpecialGraphics
}

/// <summary>
/// Pixel geometry for XTWINOPS reports, in device pixels: the cell size (fractional, so the text
/// area is computed from the grid without accumulating rounding), the text area's and the window's
/// position on screen, the window size and the screen size.
/// </summary>
internal readonly record struct TerminalPixelMetrics(
    double CellWidth,
    double CellHeight,
    int TextAreaLeft,
    int TextAreaTop,
    int WindowLeft,
    int WindowTop,
    int WindowWidth,
    int WindowHeight,
    int ScreenWidth,
    int ScreenHeight);

internal enum TerminalCursorShape
{
    Block,
    Underline,
    Bar
}

internal enum UnderlineStyle
{
    None,
    Single,
    Double,
    Curly,
    Dotted,
    Dashed
}

internal sealed partial class AnsiTerminalBuffer
{
    private const int MinColumns = 20;
    private const int MinRows = 10;
    private const int DefaultScrollbackLimit = 10000;
    // Budget for images retained for later kitty a=p placements. Deletion (a=d) is optional for
    // senders, so the store is bounded here rather than trusting programs to clean up after themselves.
    private const long MaxStoredKittyImageBytes = 64L * 1024 * 1024;

    private static readonly Dictionary<Color, SolidColorBrush> BrushCache = [];
    private Color _defaultForeground = TerminalColorTheme.Default.Foreground;
    private Color _defaultBackground = TerminalColorTheme.Default.Background;
    private Color _cursorAccent = TerminalColorTheme.Default.Cursor;
    // Theme-provided reset targets for OSC 110/111/112 (reset dynamic fg/bg/cursor to the configured default).
    private Color _themeForeground = TerminalColorTheme.Default.Foreground;
    private Color _themeBackground = TerminalColorTheme.Default.Background;
    private Color _themeCursor = TerminalColorTheme.Default.Cursor;
    private readonly Color[] _defaultAnsiPalette = TerminalColorTheme.Default.AnsiPalette.ToArray();
    private readonly Color[] _ansiPalette = TerminalColorTheme.Default.AnsiPalette.ToArray();
    private readonly TerminalScreenStore _screenStore;
    private readonly List<TerminalRenderLineSnapshot> _scrollbackRenderCache = [];
    // スクロールバックを最後に全部折り返し直した桁数と、まだ折り返し直していない行が残っているか。
    private int _historyColumns;
    private bool _historyReflowPending;
    private readonly VtParser _parser;
    private readonly StringBuilder _pendingClusterText = new();
    private readonly Dictionary<int, bool> _savedPrivateModes = [];

    private List<TerminalLine> _screen => _screenStore.Screen;

    private List<TerminalLine> _scrollback => _screenStore.Scrollback;
    private TerminalRenderLineSnapshot[] _screenRenderCache;
    private TerminalRenderLineSnapshot[] _combinedRenderCache = [];
    private bool[] _tabStops;
    private ScreenState? _primaryScreenBackup;
    private int _columns;
    private int _rows;
    private int _cursorRow;
    private int _cursorColumn;
    // DEC autowrap is a pending state, not an extra grid column.
    private bool _wrapPending;
    private int _savedCursorRow;
    private int _savedCursorColumn;
    private bool _savedWrapPending;
    private int _scrollTop;
    private int _scrollBottom;
    private int _leftMargin;
    private int _rightMargin;
    private bool _leftRightMarginEnabled;
    private TerminalStyle _currentStyle = TerminalStyle.Default;
    private TerminalStyle _savedStyle = TerminalStyle.Default;
    private bool _cursorVisible = true;
    private bool _cursorBlinkEnabled = true;
    private bool _applicationCursorKeys;
    private bool _applicationKeypad;
    private bool _insertMode;
    private bool _originMode;
    private bool _autoWrapEnabled = true;
    private bool _alternateScrollEnabled;
    private bool _bracketedPasteEnabled;
    private bool _focusReportingEnabled;
    private int _modifyOtherKeys; // 0 = off, 1 = level1, 2 = level2
    private bool _synchronizedUpdateActive;
    private bool _synchronizedUpdateEndedDuringProcess;
    private bool _syntheticAlternateScreenActive;
    // The window title the shell owned before the synthetic alternate screen was entered; getting
    // it back is what ends that screen. See UpdateSyntheticAlternateScreenFromTitle.
    private string _syntheticAlternateScreenEntryTitle = string.Empty;
    private int _glLevel; // GL invocation: 0=G0, 1=G1, 2=G2, 3=G3 (SI / SO / LS2 / LS3)
    private int _savedGlLevel;
    private int _singleShift = -1; // -1 = none, 2 = SS2 (G2), 3 = SS3 (G3); applies to next graphic char only
    private bool _lineFeedNewlineMode; // LNM (ANSI mode 20): LF / VT / FF also perform a carriage return
    private bool _altSendsEscape = true; // DEC private modes 1036 / 1039: Meta/Alt prefixes an ESC on key input
    private bool _eightBitInput; // DEC private mode 1034: interpret Meta (8-bit input). Tracked for DECRQM; no functional change on Windows
    private bool _autoRepeatKeys = true; // DEC private mode 8 (DECARM): keyboard auto-repeat. Tracked for DECRQM; repeat is OS-driven
    private bool _reverseWraparound; // DEC private mode 45: backspace past the left margin wraps to the previous line
    private string _answerbackString = string.Empty; // Reply to ENQ (0x05); empty by default
    private bool _savedInsertMode;
    private bool _savedOriginMode;
    private bool _savedAutoWrapEnabled = true;
    private bool _useUtf8MouseEncoding;
    private bool _useSgrMouseEncoding;
    private bool _useUrxvtMouseEncoding;
    private bool _mousePixelMode;
    private bool _screenReverse;
    private TerminalMouseTrackingMode _mouseTrackingMode;
    private TerminalCursorShape _cursorShape = TerminalCursorShape.Block;
    private TerminalCharacterSet _g0CharacterSet = TerminalCharacterSet.Ascii;
    private TerminalCharacterSet _g1CharacterSet = TerminalCharacterSet.Ascii;
    private TerminalCharacterSet _savedG0CharacterSet = TerminalCharacterSet.Ascii;
    private TerminalCharacterSet _savedG1CharacterSet = TerminalCharacterSet.Ascii;
    private TerminalCharacterSet _g2CharacterSet = TerminalCharacterSet.Ascii;
    private TerminalCharacterSet _g3CharacterSet = TerminalCharacterSet.Ascii;
    private TerminalCharacterSet _savedG2CharacterSet = TerminalCharacterSet.Ascii;
    private TerminalCharacterSet _savedG3CharacterSet = TerminalCharacterSet.Ascii;
    private TerminalHyperlink? _currentHyperlink;
    private TerminalHyperlink? _savedHyperlink;
    private readonly TerminalHyperlinkRegistry _hyperlinks = new();
    private string _windowTitle = string.Empty;
    private readonly ProgramStatusTable _programStatus = new();
    private string _iconTitle = string.Empty;
    // XTWINOPS 22/23 window-title stack (vim / tmux save & restore the title around their session).
    private readonly Stack<string> _windowTitleStack = new();
    private ScreenState? _pendingSyntheticAlternateScreenBackup;
    // How much the last erase-all moved into the scrollback, and how long the scrollback was
    // afterwards — enough to take the rows back if that clear turns out to have been a program
    // entering a synthetic alternate screen. See ScrollClearedScreenIntoScrollback.
    private int _clearedScreenScrollbackAppended;
    private int _clearedScreenScrollbackCount;
    // Set by an erase-all on the primary screen, cleared by the next explicit cursor placement.
    // ED2 leaves the cursor where it was, and the shell places it (ESC[H) only after the OSC 133
    // marks of the prompt it is about to draw — see ShellZoneAbsoluteLine.
    private bool _cursorUnplacedSinceEraseAll;
    private string _lastPrintedClusterText = string.Empty;
    private int _lastPrintedClusterWidth;
    private bool _pendingClusterJoinNext;
    private int _pendingClusterRegionalIndicatorCount;
    private bool _renderCacheDirty = true;
    private bool _scrollbackCombinedCacheDirty = true;
    private bool _screenRenderCacheDirty = true;
    private bool _cachedRenderShowCursor;
    private int _cachedVisibleScreenRow = -1;
    private int _kittyKeyboardFlags;
    private readonly Stack<int> _kittyKeyboardStack = new();
    private readonly Dictionary<string, string> _termcapOverrides = new(StringComparer.Ordinal);
    // Images kept for later a=p placements, capped by total decoded bytes so a program that
    // streams images cannot grow the buffer without bound. Oldest transmission is evicted first.
    private readonly Dictionary<int, TerminalImage> _kittyImages = [];
    private readonly List<int> _kittyImageOrder = [];
    private long _kittyImageBytes;
    private KittyTransfer? _kittyTransfer;
    private int _unknownCsiSequenceCount;
    private int _unknownDcsSequenceCount;

    public event EventHandler<string>? InputSequenceGenerated;
    public event EventHandler<string>? ClipboardSetRequested;
    public event EventHandler<string>? ClipboardQueryRequested;
    public event EventHandler<string>? CurrentDirectoryChanged;
    public event EventHandler<string>? NotificationRequested;

    /// <summary>
    /// アプリケーションがデスクトップ通知を求めたときに発火する（OSC 9 の本文・OSC 777;notify;題;本文）。
    /// <see cref="NotificationRequested"/> と同じ契機で、題と本文を分けて渡す（OSC 9 は題なし）。
    /// 画面の再生（VT スナップショット）の中では発火しない——再生は過去の画面で、いま届いた知らせではない。
    /// </summary>
    public event EventHandler<TerminalDesktopNotification>? DesktopNotificationRequested;

    /// <summary>
    /// An inline image (Sixel / iTerm2 / Kitty) was placed on the screen. Not raised while replaying a
    /// VT snapshot. Kitty's "put" of an already-transmitted image raises it again.
    /// </summary>
    internal event EventHandler<TerminalImage>? ImageReceived;

    /// <summary>
    /// 通常状態で BEL（0x07）を受信したときに発火する。OSC / DCS の終端文字として
    /// 消費される 0x07 は対象外で、あくまで制御文字として届いたベルのみを通知する。
    /// </summary>
    public event EventHandler? BellReceived;

    /// <summary>
    /// ConEmu OSC 9;4（タスクバー進捗）を受信したときに発火する。デスクトップ通知
    /// （OSC 9;&lt;message&gt;）とは区別され、<c>9;4;</c> プレフィックスのときだけこちらが発火する。
    /// </summary>
    public event EventHandler<TaskbarProgressEventArgs>? TaskbarProgressChanged;

    /// <summary>OSC 7501（Program Status Protocol）のレコード表が変わった。中身は <see cref="ProgramStatus"/>。</summary>
    public event EventHandler? ProgramStatusChanged;

    /// <summary>OSC 7501 でプログラムが申告している状態（Id 順）。</summary>
    public IReadOnlyList<Terminal.Tabs.ProgramStatusRecord> ProgramStatus => _programStatus.Snapshot();

    public event EventHandler<ShellCommandZoneEventArgs>? ShellCommandZoneReceived;

    /// <summary>
    /// Raised with the full command-line text the shell reported via the
    /// OSC 633;E shell-integration marker, just before the command executes.
    /// Used to build a navigable command history without scraping the screen.
    /// </summary>
    public event EventHandler<string>? ShellCommandLineReceived;

    /// <summary>
    /// Raised with the shell's PSReadLine history file path, reported via the
    /// OSC 633;P;HistoryPath shell-integration property. Lets the host seed the
    /// command history from the exact file the shell uses.
    /// </summary>
    public event EventHandler<string>? ShellHistoryPathReceived;

    public AnsiTerminalBuffer(short columns, short rows, int scrollbackLimit = DefaultScrollbackLimit)
    {
        int normalizedScrollbackLimit = Math.Max(scrollbackLimit, rows);
        _parser = new VtParser(
            ProcessControl,
            ProcessEscapeCommand,
            DecodeCsi,
            DispatchOsc,
            DispatchDcs,
            ProcessCharsetDesignation,
            ProcessDecLineSize,
            DispatchApc);
        _columns = Math.Max(columns, (short)MinColumns);
        _rows = Math.Max(rows, (short)MinRows);
        _screenStore = new TerminalScreenStore(_rows, _columns, normalizedScrollbackLimit);
        _historyColumns = _columns;
        _screenRenderCache = new TerminalRenderLineSnapshot[_rows];
        _tabStops = CreateDefaultTabStops(_columns);
        ResetMargins();
    }

    public string WindowTitle => _windowTitle;
    public string IconTitle => _iconTitle;
    public bool ApplicationCursorKeysEnabled => _applicationCursorKeys;

    // DEC private modes 1036/1039: when disabled, Alt/Meta key input is sent without the ESC prefix.
    public bool AltSendsEscape => _altSendsEscape;
    public bool ApplicationKeypadEnabled => _applicationKeypad;
    public bool AlternateScrollEnabled => _alternateScrollEnabled;
    public bool BracketedPasteEnabled => _bracketedPasteEnabled;
    public int ModifyOtherKeysLevel => _modifyOtherKeys;
    private bool _ambiguousWidthIsWide;
    public bool AmbiguousWidthIsWide
    {
        get => _ambiguousWidthIsWide;
        set
        {
            if (_ambiguousWidthIsWide == value) return;
            if (_scrollback.Count > 0 || _screen.Any(static line => !IsLineBlank(line)))
            {
                ReflowForAmbiguousWidthChange(value);
            }

            _ambiguousWidthIsWide = value;
            InvalidateScreenRenderCache();
        }
    }
    public int CursorRow => _cursorRow;
    public int CursorColumn => Math.Clamp(_cursorColumn, 0, _columns - 1);
    internal bool WrapPendingForTests => _wrapPending;
    public bool CursorBlinkEnabled => _cursorBlinkEnabled;
    public TerminalCursorShape CursorShape => _cursorShape;
    public bool CursorVisible => _cursorVisible;
    public bool FocusReportingEnabled => _focusReportingEnabled;
    public bool IsAlternateScreenActive => _primaryScreenBackup is not null;
    public bool SynchronizedUpdateActive => _synchronizedUpdateActive;
    public TerminalMouseEncoding MouseEncoding => ResolveMouseEncoding();
    public TerminalMouseTrackingMode MouseTrackingMode => _mouseTrackingMode;
    public bool MousePixelMode => _mousePixelMode;
    public int ScrollbackLineCount => _scrollback.Count;
    public int VisibleLineCount => GetLastRenderedScreenRow(showCursor: false) + 1;

    /// <summary>
    /// Number of CSI sequences whose final character is not implemented by this terminal.
    /// This is intentionally a counter rather than a logging side effect so callers can
    /// inspect parser compatibility without enabling diagnostics globally.
    /// </summary>
    public int UnknownCsiSequenceCount => _unknownCsiSequenceCount;

    /// <summary>
    /// Number of DCS sequences whose introducer/type is not implemented. Sixel sequences are
    /// decoded separately and are not included.
    /// </summary>
    public int UnknownDcsSequenceCount => _unknownDcsSequenceCount;

    public TerminalColorTheme ColorTheme { get; private set; } = TerminalColorTheme.Default;

    public void ApplyColorTheme(TerminalColorTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);

        ColorTheme = theme;
        _defaultForeground = theme.Foreground;
        _defaultBackground = theme.Background;
        _cursorAccent = theme.Cursor;
        _themeForeground = theme.Foreground;
        _themeBackground = theme.Background;
        _themeCursor = theme.Cursor;
        CopyPalette(theme.AnsiPalette, _defaultAnsiPalette);
        CopyPalette(theme.AnsiPalette, _ansiPalette);
        RebuildScrollbackRenderCache();
        InvalidateScreenRenderCache();
        _renderCacheDirty = true;
    }
    public int KittyKeyboardFlags => _kittyKeyboardFlags;

    /// <summary>後回しにした履歴の折り返し直しが残っている（<see cref="CompleteHistoryReflow"/> で済ませる）。</summary>
    internal bool IsHistoryReflowPending => _historyReflowPending;

    public void Resize(short columns, short rows) => Resize(columns, rows, deferHistoryReflow: false);

    /// <summary>
    /// <paramref name="deferHistoryReflow"/> なら、スクロールバックは画面のすぐ上の行だけを折り返し直し、残りは元の
    /// 折り返しのまま置いて <see cref="CompleteHistoryReflow"/> まで待つ。縁を引きずる間は 1 歩ごとに幅が変わるので、
    /// 見えていない 1 万行を毎回折り返し直すと描画が引きずりに付いてこない。行は自分の幅と折り返しの印を持っているので、
    /// 元の折り返しのまま残した行も後で（何歩分まとめてでも）正しく直せる。
    /// </summary>
    internal void Resize(short columns, short rows, bool deferHistoryReflow)
    {
        int newColumns = Math.Max(columns, (short)MinColumns);
        int newRows = Math.Max(rows, (short)MinRows);

        if (newColumns == _columns && newRows == _rows)
        {
            return;
        }

        bool[] resizedTabStops = CreateDefaultTabStops(newColumns);
        Array.Copy(_tabStops, resizedTabStops, Math.Min(_tabStops.Length, resizedTabStops.Length));
        _tabStops = resizedTabStops;

        if (_primaryScreenBackup is null)
        {
            ReflowPrimaryScreen(newColumns, newRows, deferHistoryReflow);
        }
        else
        {
            ResizeActiveScreen(newColumns, newRows);
        }

        _columns = newColumns;
        _rows = newRows;
        _savedCursorRow = Math.Clamp(_savedCursorRow, 0, _rows - 1);
        _savedCursorColumn = Math.Clamp(_savedCursorColumn, 0, _columns - 1);
        ResetMargins();
        ResetScreenRenderCache();
    }

    /// <summary>後回しにしたスクロールバックを今の幅で折り返し直す。行番号は付け直しになる。</summary>
    /// <returns>直す行が残っていて、実際に直したなら true。</returns>
    internal bool CompleteHistoryReflow()
    {
        // 代替画面の間は主画面ごと置いてあり、戻るときにまとめて折り返し直す。
        if (!_historyReflowPending || _primaryScreenBackup is not null)
        {
            return false;
        }

        ReflowHistory(_columns, firstRow: 0, pushedRows: []);
        _historyReflowPending = false;
        _renderCacheDirty = true;
        return true;
    }

    /// <summary>
    /// スクロールバックの <paramref name="firstRow"/> 行目から後ろだけを折り返し直し、画面から押し出された
    /// <paramref name="pushedRows"/> を足して、上限を超えた古い行を落とす。
    /// </summary>
    private void ReflowHistory(int columns, int firstRow, List<TerminalLine> pushedRows)
    {
        List<TerminalLine> tail = [];
        if (firstRow < _scrollback.Count)
        {
            tail = TerminalReflowCalculator.ReflowLinesWithWrapState(
                _scrollback.GetRange(firstRow, _scrollback.Count - firstRow),
                columns, -1, 0, out _, out _, -1, 0, out _, out _, out _, out _,
                keepWidthOfUnchangedLines: true);
        }

        tail.AddRange(pushedRows);
        int dropped = _screenStore.ReplaceScrollbackFrom(firstRow, tail);

        int kept = Math.Min(firstRow, _scrollbackRenderCache.Count);
        _scrollbackRenderCache.RemoveRange(kept, _scrollbackRenderCache.Count - kept);
        foreach (TerminalLine line in tail)
        {
            _scrollbackRenderCache.Add(CreateScrollbackSnapshot(line));
        }

        _scrollbackRenderCache.RemoveRange(0, dropped);
        _scrollbackCombinedCacheDirty = true;
    }

    /// <summary>末尾の <paramref name="rows"/> 行を含む、論理行の途中から始まらない位置。</summary>
    private int FindHistoryTailStart(int rows)
    {
        int start = Math.Max(0, _scrollback.Count - rows);
        while (start > 0 && TerminalReflowCalculator.ContinuesOnNextRow(_scrollback[start - 1]))
        {
            start--;
        }

        return start;
    }

    private void ReflowPrimaryScreen(int newColumns, int newRows, bool deferHistoryReflow)
    {
        // スクロールバックと画面は別々に折り返し直す。ConPTY の中の conhost が持っているのは画面の行だけで、
        // 幅を変えるとその行だけを折り返し直して上へ寄せる（画面から押し出した行は捨て、広げても戻さない）。
        // シェル（PSReadLine）はその画面を前提に位置を指定して描き直すので、こちらの画面も同じ行に同じ中身が
        // 無いといけない。以前は両方をつないで折り返し直し、末尾から画面の行数ぶんを切り出していたので、
        // 広げるとスクロールバックの行が画面へ戻って ConPTY の画面と縦にずれ、その後の描き直しが残骸になっていた。
        bool cursorWrapPending = _wrapPending;
        bool savedCursorWrapPending = _savedWrapPending;
        int screenLineCount = Math.Max(_cursorRow + 1, FindLastVisibleScreenRow(showCursor: false) + 1);
        var screenSource = new List<TerminalLine>(screenLineCount);
        screenSource.AddRange(_screen.Take(screenLineCount));
        List<TerminalLine> screenReflowed = TerminalReflowCalculator.ReflowLinesWithWrapState(
            screenSource,
            newColumns,
            _cursorRow,
            _cursorColumn + (cursorWrapPending ? 1 : 0),
            out int cursorRow,
            out int cursorColumn,
            _savedCursorRow,
            _savedCursorColumn + (savedCursorWrapPending ? 1 : 0),
            out int savedCursorRow,
            out int savedCursorColumn,
            out bool mappedCursorWrapPending,
            out bool mappedSavedCursorWrapPending);

        // 中身が新しい行数に入りきらないときは、上の行を履歴へ押し出す（conhost も画面の上から捨てる）。
        // カーソルの行は画面に残す。中身の下の空いた行は数えない。
        int contentEnd = Math.Max(cursorRow + 1, FindLastContentRow(screenReflowed) + 1);
        int shift = Math.Min(Math.Max(0, contentEnd - newRows), cursorRow);

        // 高さだけが変わったのなら、折り返し直してある履歴はそのまま正しい。
        int historyFrom = !_historyReflowPending && newColumns == _historyColumns
            ? _scrollback.Count
            : deferHistoryReflow ? FindHistoryTailStart(Math.Max(newRows, _rows)) : 0;
        _historyReflowPending = historyFrom > 0 && (_historyReflowPending || newColumns != _historyColumns);
        _historyColumns = newColumns;
        ReflowHistory(newColumns, historyFrom, screenReflowed.GetRange(0, shift));

        // 上へ寄せる。ConPTY の中の conhost も自分の画面を折り返し直して上へ寄せ、シェル（PSReadLine）はその
        // 位置を前提に描き直す。こちらだけ下へ寄せると行がずれ、広げた後の入力やプロンプトが行の途中に出る。
        List<TerminalLine> screen = CreateScreen(newRows, newColumns, TerminalStyle.Default);
        int copiedRows = Math.Min(newRows, screenReflowed.Count - shift);
        for (int row = 0; row < copiedRows; row++)
        {
            screen[row] = WithColumns(screenReflowed[shift + row], newColumns);
        }

        _screenStore.ReplaceScreen(screen);

        _cursorRow = Math.Clamp(cursorRow - shift, 0, newRows - 1);
        _cursorColumn = Math.Clamp(cursorColumn, 0, newColumns - 1);
        _wrapPending = cursorWrapPending && _autoWrapEnabled && mappedCursorWrapPending;
        _savedCursorRow = Math.Clamp(savedCursorRow - shift, 0, newRows - 1);
        _savedCursorColumn = Math.Clamp(savedCursorColumn, 0, newColumns - 1);
        _savedWrapPending = savedCursorWrapPending && _autoWrapEnabled && mappedSavedCursorWrapPending;
    }

    private static TerminalLine WithColumns(TerminalLine line, int columns)
    {
        if (line.Cells.Length == columns)
        {
            return line;
        }

        var sized = new TerminalLine(columns, TerminalStyle.Default)
        {
            LineSize = line.LineSize,
            WrittenAtUtcTicks = line.WrittenAtUtcTicks,
        };
        sized.CopyWrapFrom(line);
        Array.Copy(line.Cells, sized.Cells, Math.Min(columns, line.Cells.Length));
        if (line.HasImages)
        {
            sized.Images.AddRange(line.Images);
        }

        return sized;
    }

    private void ResizeActiveScreen(int newColumns, int newRows)
    {
        bool cursorWrapPending = _wrapPending;
        bool savedCursorWrapPending = _savedWrapPending;
        List<TerminalLine> reflowed = TerminalReflowCalculator.ReflowLinesWithWrapState(
            _screen,
            newColumns,
            _cursorRow,
            _cursorColumn + (cursorWrapPending ? 1 : 0),
            out int cursorRow,
            out int cursorColumn,
            _savedCursorRow,
            _savedCursorColumn + (savedCursorWrapPending ? 1 : 0),
            out int savedCursorRow,
            out int savedCursorColumn,
            out bool mappedCursorWrapPending,
            out bool mappedSavedCursorWrapPending);

        List<TerminalLine> screen = CreateScreen(newRows, newColumns, TerminalStyle.Default);
        int copyRows = Math.Min(newRows, reflowed.Count);
        for (int row = 0; row < copyRows; row++)
        {
            screen[row] = reflowed[row];
        }

        _screenStore.ReplaceScreen(screen);

        _cursorRow = Math.Clamp(cursorRow, 0, newRows - 1);
        _cursorColumn = Math.Clamp(cursorColumn, 0, newColumns - 1);
        _wrapPending = cursorWrapPending && _autoWrapEnabled && mappedCursorWrapPending;
        _savedCursorRow = Math.Clamp(savedCursorRow, 0, newRows - 1);
        _savedCursorColumn = Math.Clamp(savedCursorColumn, 0, newColumns - 1);
        _savedWrapPending = savedCursorWrapPending && _autoWrapEnabled && mappedSavedCursorWrapPending;
    }

    private void ReflowForAmbiguousWidthChange(bool ambiguousAsWide)
    {
        bool cursorWrapPending = _wrapPending;
        bool savedCursorWrapPending = _savedWrapPending;
        bool hadScrollback = _primaryScreenBackup is null && _scrollback.Count > 0;
        var source = new List<TerminalLine>(_scrollback.Count + _screen.Count);
        int screenLineCount = _primaryScreenBackup is null
            ? (hadScrollback ? _screen.Count : Math.Max(_cursorRow + 1, FindLastVisibleScreenRow(showCursor: false) + 1))
            : _screen.Count;
        if (_primaryScreenBackup is null)
        {
            source.AddRange(_scrollback);
        }

        source.AddRange(_screen.Take(screenLineCount));
        int cursorSourceRow = (_primaryScreenBackup is null ? _scrollback.Count : 0) + _cursorRow;
        int savedCursorSourceRow = (_primaryScreenBackup is null ? _scrollback.Count : 0) + _savedCursorRow;
        List<TerminalLine> reflowed = TerminalWidthReflowCalculator.ReflowLines(
            source,
            _columns,
            cursorSourceRow,
            _cursorColumn,
            cursorWrapPending,
            out int cursorRow,
            out int cursorColumn,
            out bool mappedCursorWrapPending,
            savedCursorSourceRow,
            _savedCursorColumn,
            savedCursorWrapPending,
            out int savedCursorRow,
            out int savedCursorColumn,
            out bool mappedSavedCursorWrapPending,
            ambiguousAsWide);

        if (_primaryScreenBackup is null)
        {
            int screenStart = Math.Max(0, reflowed.Count - _rows);
            int historyStart = Math.Max(0, screenStart - _screenStore.ScrollbackLimit);
            var history = new List<TerminalLine>(screenStart - historyStart);
            for (int row = historyStart; row < screenStart; row++)
            {
                history.Add(reflowed[row]);
            }

            var screen = CreateScreen(_rows, _columns, TerminalStyle.Default);
            int copiedRows = reflowed.Count - screenStart;
            int targetStart = hadScrollback ? _rows - copiedRows : 0;
            for (int row = 0; row < copiedRows; row++)
            {
                screen[targetStart + row] = reflowed[screenStart + row];
            }

            _screenStore.ApplyReflow(screen, history);
            _historyColumns = _columns;
            _historyReflowPending = false;
            _cursorRow = Math.Clamp(targetStart + cursorRow - screenStart, 0, _rows - 1);
            _savedCursorRow = Math.Clamp(targetStart + savedCursorRow - screenStart, 0, _rows - 1);
        }
        else
        {
            var screen = CreateScreen(_rows, _columns, TerminalStyle.Default);
            int copyRows = Math.Min(_rows, reflowed.Count);
            for (int row = 0; row < copyRows; row++)
            {
                screen[row] = reflowed[row];
            }

            _screenStore.ReplaceScreen(screen);
            _cursorRow = Math.Clamp(cursorRow, 0, _rows - 1);
            _savedCursorRow = Math.Clamp(savedCursorRow, 0, _rows - 1);
        }

        _cursorColumn = Math.Clamp(cursorColumn, 0, _columns - 1);
        _savedCursorColumn = Math.Clamp(savedCursorColumn, 0, _columns - 1);
        _wrapPending = cursorWrapPending && _autoWrapEnabled && mappedCursorWrapPending;
        _savedWrapPending = savedCursorWrapPending && _autoWrapEnabled && mappedSavedCursorWrapPending;
        RebuildScrollbackRenderCache();
        ResetScreenRenderCache();
    }


    private char? _heldHighSurrogate;

    public bool Process(string text)
    {
        _synchronizedUpdateEndedDuringProcess = false;
        // The output is cut into chunks wherever the pipe or the batch size happens to cut it, which can
        // be between the two halves of a surrogate pair. Each half alone reads as U+FFFD (two cells
        // instead of one), so the first half waits for the next chunk.
        if (_heldHighSurrogate is char held && text.Length > 0)
        {
            _heldHighSurrogate = null;
            text = held + text;
        }

        if (text.Length > 0 && char.IsHighSurrogate(text[^1]))
        {
            _heldHighSurrogate = text[^1];
            text = text[..^1];
        }

        for (int index = 0; index < text.Length;)
        {
            // Bulk fast path: when the parser is in its default state and nothing about the
            // current state can change how a printable ASCII character is placed, scan ahead with
            // SIMD for a run of such characters and write them in one batch. This skips the
            // per-character rune decode, width lookup, grapheme-cluster state machine, and per-cell
            // string allocation that dominate CPU when a program streams plain text (e.g. cat).
            if (_parser.IsNormal && CanUseAsciiFastPath())
            {
                int runLength = ScanPrintableAsciiRun(text.AsSpan(index));
                if (runLength > 0)
                {
                    WritePrintableAsciiRun(text.AsSpan(index, runLength));
                    index += runLength;
                    continue;
                }
            }

            if (_parser.IsNormal &&
                Rune.TryGetRuneAt(text, index, out Rune rune) &&
                !IsControlRune(rune))
            {
                ProcessRune(rune);
                index += rune.Utf16SequenceLength;
                continue;
            }

            FlushPendingCluster();
            _parser.Process(text[index]);
            index++;
        }

        FlushPendingCluster();
        FlushDeferredCommandStart();
        InvalidateScreenRenderCache();
        CloseReplayWindow(text);
        return _synchronizedUpdateEndedDuringProcess;
    }

    private const char PrintableAsciiMin = ' ';
    private const char PrintableAsciiMax = '~';
    private static readonly string[] PrintableAsciiStrings = CreatePrintableAsciiStrings();

    private static string[] CreatePrintableAsciiStrings()
    {
        var table = new string[PrintableAsciiMax - PrintableAsciiMin + 1];
        for (int index = 0; index < table.Length; index++)
        {
            table[index] = ((char)(PrintableAsciiMin + index)).ToString();
        }

        return table;
    }

    // True when a printable ASCII character would be placed identically by the bulk fast path and
    // the per-rune path. The fast path assumes the character maps to itself (ASCII charset), starts
    // a fresh cell, and does not continue a grapheme cluster.
    // Test seam: forces the per-rune path so tests can assert the fast path and the per-rune path
    // place identical output for the same single Process call.
    internal bool AsciiFastPathDisabled { get; set; }

    private bool CanUseAsciiFastPath()
    {
        return !AsciiFastPathDisabled &&
            _singleShift < 0 &&
            GetActiveCharacterSet() == TerminalCharacterSet.Ascii &&
            _pendingClusterText.Length == 0 &&
            !EndsWithZeroWidthJoiner(_lastPrintedClusterText);
    }

    // Returns the number of leading UTF-16 units in <paramref name="text"/> that are printable ASCII
    // (U+0020..U+007E). Each such unit is a standalone, width-1, non-combining cell. SIMD scans whole
    // vectors at a time and falls back to a scalar loop for the tail and for the block that contains
    // the first non-printable character.
    private static int ScanPrintableAsciiRun(ReadOnlySpan<char> text)
    {
        int index = 0;
        int length = text.Length;

        if (SimdVector.IsHardwareAccelerated && length >= Vector<ushort>.Count)
        {
            ReadOnlySpan<ushort> units = MemoryMarshal.Cast<char, ushort>(text);
            var lowerBound = new Vector<ushort>(PrintableAsciiMin);
            var range = new Vector<ushort>((ushort)(PrintableAsciiMax - PrintableAsciiMin));
            int limit = length - Vector<ushort>.Count;
            while (index <= limit)
            {
                var block = new Vector<ushort>(units.Slice(index, Vector<ushort>.Count));
                // (c - 0x20) <= (0x7E - 0x20) as an unsigned comparison: characters below 0x20 wrap
                // to a large value and characters above 0x7E exceed the range, so both break the run.
                if (SimdVector.GreaterThanAny(block - lowerBound, range))
                {
                    break;
                }

                index += Vector<ushort>.Count;
            }
        }

        while (index < length)
        {
            if ((uint)(text[index] - PrintableAsciiMin) > (uint)(PrintableAsciiMax - PrintableAsciiMin))
            {
                break;
            }

            index++;
        }

        return index;
    }

    private void WritePrintableAsciiRun(ReadOnlySpan<char> run)
    {
        for (int index = 0; index < run.Length; index++)
        {
            PutText(PrintableAsciiStrings[run[index] - PrintableAsciiMin], width: 1);
        }
    }

    public bool ForceEndSynchronizedUpdate()
    {
        if (!_synchronizedUpdateActive)
        {
            return false;
        }

        _synchronizedUpdateActive = false;
        _synchronizedUpdateEndedDuringProcess = false;
        return true;
    }

    public bool ForceExitAlternateScreen()
    {
        if (_primaryScreenBackup is null)
        {
            return false;
        }

        ExitAlternateScreen();
        return true;
    }

    public TerminalRenderSnapshot CreateRenderSnapshot(bool showCursor)
    {
        if (_cachedRenderShowCursor != showCursor)
        {
            _cachedRenderShowCursor = showCursor;
            InvalidateScreenRenderCache();
        }

        if (_screenRenderCacheDirty)
        {
            RebuildScreenRenderCache(showCursor);
        }

        int lastScreenRow = GetLastRenderedScreenRow(showCursor);
        if (_cachedVisibleScreenRow != lastScreenRow)
        {
            _cachedVisibleScreenRow = lastScreenRow;
            _renderCacheDirty = true;
        }

        int visibleScreenLineCount = lastScreenRow + 1;
        bool includeScrollback = _primaryScreenBackup is null;
        int renderScrollbackCount = includeScrollback ? _scrollbackRenderCache.Count : 0;
        int totalLineCount = renderScrollbackCount + visibleScreenLineCount;
        bool combinedSizeChanged = _combinedRenderCache.Length != totalLineCount;
        if (_renderCacheDirty || _scrollbackCombinedCacheDirty || combinedSizeChanged)
        {
            if (combinedSizeChanged)
            {
                _combinedRenderCache = new TerminalRenderLineSnapshot[totalLineCount];
            }

            if ((combinedSizeChanged || _scrollbackCombinedCacheDirty) && renderScrollbackCount > 0)
            {
                _scrollbackRenderCache.CopyTo(_combinedRenderCache, 0);
            }

            if ((combinedSizeChanged || _renderCacheDirty) && visibleScreenLineCount > 0)
            {
                Array.Copy(
                    _screenRenderCache,
                    0,
                    _combinedRenderCache,
                    renderScrollbackCount,
                    visibleScreenLineCount);
            }

            _renderCacheDirty = false;
            _scrollbackCombinedCacheDirty = false;
        }

        // 折り返し直しを待っている履歴の行は今の幅より長いことがある。その長さで横スクロールを出さない。
        return new TerminalRenderSnapshot(_combinedRenderCache, _ambiguousWidthIsWide,
            _historyReflowPending ? _columns : int.MaxValue);
    }

    public void ClearScrollback()
    {
        _screenStore.ClearScrollback();
        _scrollbackRenderCache.Clear();
        _historyColumns = _columns;
        _historyReflowPending = false;
        _renderCacheDirty = true;
        _scrollbackCombinedCacheDirty = true;
    }

    /// <summary>
    /// 履歴の行を縮めて持つ（<see cref="TerminalLine.Pack"/>）。<paramref name="onlyNew"/> なら末尾から見て、もう縮めてある行に
    /// 当たったところで止める（出力で増えた分だけ）。描画する端末では使わない——見えている行を毎回戻すことになる。
    /// </summary>
    public void PackScrollback(bool onlyNew)
    {
        List<TerminalLine> scrollback = _scrollback;
        for (int index = scrollback.Count - 1; index >= 0; index--)
        {
            if (!scrollback[index].IsPacked)
            {
                scrollback[index].Pack();
            }
            else if (onlyNew)
            {
                return;
            }
        }
    }

    public string CreatePlainTextSnapshot()
    {
        var builder = new StringBuilder();
        bool isFirstLine = true;
        foreach (TerminalLine line in _scrollback)
        {
            AppendPlainTextLine(builder, line, ref isFirstLine);
        }

        int lastScreenRow = FindLastVisibleScreenRow(showCursor: false);
        for (int row = 0; row <= lastScreenRow; row++)
        {
            AppendPlainTextLine(builder, _screen[row], ref isFirstLine);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Extracts ANSI-free plain text for a half-open range of absolute line indices,
    /// where index 0..ScrollbackLineCount-1 map to scrollback rows and subsequent
    /// indices map to the active screen rows. Indices are clamped to the valid range,
    /// so callers may pass <see cref="int.MaxValue"/> to capture through the last line.
    /// Absolute line indices are stable as output scrolls into the scrollback, which is
    /// why they can be recorded earlier (e.g. at an OSC 133 marker) and resolved later.
    /// </summary>
    /// <summary>その行に最初に文字が書かれた時刻（UTC の Ticks）。範囲外・不明は 0。</summary>
    internal long GetLineWrittenAtTicks(int absoluteLine)
    {
        int scrollbackCount = _scrollback.Count;
        if (absoluteLine < 0 || absoluteLine >= scrollbackCount + _screen.Count)
        {
            return 0;
        }

        return (absoluteLine < scrollbackCount ? _scrollback[absoluteLine] : _screen[absoluteLine - scrollbackCount]).WrittenAtUtcTicks;
    }

    /// <summary>その時刻以降に書かれた最初の行（絶対行）。時刻の無い行は飛ばす。無ければ null。</summary>
    internal int? FindFirstLineWrittenAtOrAfter(long utcTicks)
    {
        int scrollbackCount = _scrollback.Count;
        int total = scrollbackCount + _screen.Count;
        for (int absolute = 0; absolute < total; absolute++)
        {
            long ticks = (absolute < scrollbackCount ? _scrollback[absolute] : _screen[absolute - scrollbackCount]).WrittenAtUtcTicks;
            if (ticks != 0 && ticks >= utcTicks)
            {
                return absolute;
            }
        }

        return null;
    }

    internal string GetPlainTextForAbsoluteLineRange(int startInclusive, int endExclusive)
    {
        int scrollbackCount = _scrollback.Count;
        // Mirror CreatePlainTextSnapshot: ignore the trailing blank screen rows so an
        // unbounded end (int.MaxValue) does not pad the result with empty lines.
        int totalLines = scrollbackCount + FindLastVisibleScreenRow(showCursor: false) + 1;
        int start = Math.Clamp(startInclusive, 0, totalLines);
        int end = Math.Clamp(endExclusive, start, totalLines);

        var builder = new StringBuilder();
        bool isFirstLine = true;
        for (int absolute = start; absolute < end; absolute++)
        {
            TerminalLine line = absolute < scrollbackCount
                ? _scrollback[absolute]
                : _screen[absolute - scrollbackCount];
            AppendPlainTextLine(builder, line, ref isFirstLine);
        }

        return builder.ToString();
    }

    /// <summary>
    /// The logical-line counterpart of <see cref="GetPlainTextForAbsoluteLineRange"/>: rows that
    /// soft-wrapped at the screen width come back joined, so a caller reading command output (build
    /// diagnostics, say) does not take the tail of a cut line for a line of its own. Trailing blank
    /// screen rows are ignored the same way.
    /// </summary>
    internal string GetLogicalTextForAbsoluteLineRange(int startInclusive, int endExclusive)
    {
        int totalLines = _scrollback.Count + FindLastVisibleScreenRow(showCursor: false) + 1;
        int start = Math.Clamp(startInclusive, 0, totalLines);
        int end = Math.Clamp(endExclusive, start, totalLines);
        return string.Join(Environment.NewLine, GetLogicalLines(start, end));
    }

    /// <summary>
    /// How many lines have left the head of the buffer so far, by the scrollback limit or by a
    /// scrollback clear. A line number remembered earlier moves up by the change in this count.
    /// </summary>
    internal long RemovedHeadLineCount => _screenStore.EvictedLineCount + _screenStore.ClearedLineCount;

    /// <summary>Remembers an absolute line so it can be resolved later even after the scrollback has
    /// dropped lines off its head (see <see cref="TryGetPlainLinesFromMark"/>).</summary>
    internal TerminalLineMark MarkAbsoluteLine(int absoluteLine) =>
        new(absoluteLine, _screenStore.EvictedLineCount, _screenStore.NumberingGeneration);

    /// <summary>The absolute line the cursor is on (scrollback rows first, then the screen).</summary>
    internal int CursorAbsoluteLine => _scrollback.Count + _cursorRow;

    /// <summary>Bumped whenever the line numbering is rebuilt (reflow on resize, scrollback clear); a
    /// <see cref="TerminalLineMark"/> from an older generation no longer points at the same text.</summary>
    internal int NumberingGeneration => _screenStore.NumberingGeneration;

    /// <summary>
    /// The logical lines in [<paramref name="startInclusive"/>, <paramref name="endExclusive"/>): rows that
    /// soft-wrapped into the next one are joined, so a long line comes back whole rather than cut at the
    /// screen width. Callers end the range at the start of a wrapped run; a run cut by the end of the range
    /// is returned as far as it goes.
    /// </summary>
    internal List<string> GetLogicalLines(int startInclusive, int endExclusive)
    {
        int scrollbackCount = _scrollback.Count;
        int total = scrollbackCount + _screen.Count;
        int start = Math.Clamp(startInclusive, 0, total);
        int end = Math.Clamp(endExclusive, start, total);

        var lines = new List<string>();
        var current = new StringBuilder();
        bool open = false;
        for (int absolute = start; absolute < end; absolute++)
        {
            TerminalLine line = absolute < scrollbackCount ? _scrollback[absolute] : _screen[absolute - scrollbackCount];
            string text = ExtractLineText(line);
            // A wrapped row is full to the edge, so its trailing spaces are real text of the logical line.
            current.Append(line.IsWrapped ? text : text.TrimEnd());
            open = true;
            if (!line.IsWrapped)
            {
                lines.Add(current.ToString());
                current.Clear();
                open = false;
            }
        }

        if (open)
        {
            lines.Add(current.ToString().TrimEnd());
        }

        return lines;
    }

    /// <summary>The first row of the soft-wrapped run that <paramref name="absoluteLine"/> belongs to
    /// (a long prompt that wrapped starts on an earlier row than the one the cursor is on).</summary>
    internal int WrappedRunStart(int absoluteLine)
    {
        int scrollbackCount = _scrollback.Count;
        int line = Math.Clamp(absoluteLine, 0, scrollbackCount + _screen.Count - 1);
        while (line > 0)
        {
            TerminalLine previous = line - 1 < scrollbackCount
                ? _scrollback[line - 1]
                : _screen[line - 1 - scrollbackCount];
            if (!previous.IsWrapped)
            {
                break;
            }

            line--;
        }

        return line;
    }

    /// <summary>The start of the logical line <paramref name="count"/> lines above the one starting at
    /// <paramref name="runStart"/> (stops at the top of the buffer).</summary>
    internal int WalkBackLogicalLines(int runStart, int count)
    {
        for (int index = 0; index < count && runStart > 0; index++)
        {
            runStart = WrappedRunStart(runStart - 1);
        }

        return runStart;
    }

    /// <summary>How many logical lines end in [<paramref name="startLine"/>, <paramref name="endExclusive"/>):
    /// the rows there that are not soft-wrapped into the next one.</summary>
    internal int CountHardLineBreaks(int startLine, int endExclusive)
    {
        int scrollbackCount = _scrollback.Count;
        int end = Math.Min(endExclusive, scrollbackCount + _screen.Count);
        int count = 0;
        for (int line = Math.Max(0, startLine); line < end; line++)
        {
            TerminalLine row = line < scrollbackCount ? _scrollback[line] : _screen[line - scrollbackCount];
            if (!row.IsWrapped)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>Where <paramref name="mark"/> points in the current numbering; false when the line was
    /// evicted or the numbering was rebuilt since it was marked.</summary>
    internal bool TryResolveMark(TerminalLineMark mark, out int absoluteLine)
    {
        absoluteLine = 0;
        if (mark.Generation != _screenStore.NumberingGeneration)
        {
            return false;
        }

        long shifted = mark.AbsoluteLine - (_screenStore.EvictedLineCount - mark.EvictedLineCount);
        if (shifted < 0)
        {
            return false;
        }

        absoluteLine = (int)shifted;
        return true;
    }

    /// <summary>
    /// The plain-text lines from <paramref name="start"/> up to (not including) <paramref name="endExclusive"/>,
    /// an absolute line in the current numbering. The start is corrected for lines the scrollback evicted
    /// since it was marked; when the start itself was evicted the lines begin at the oldest kept line and
    /// <paramref name="headLost"/> is true. Returns false when the numbering was rebuilt in between
    /// (reflow on resize, scrollback clear), because the mark then no longer points at the same text.
    /// </summary>
    internal bool TryGetPlainLinesFromMark(TerminalLineMark start, int endExclusive, out List<string> lines, out bool headLost)
    {
        lines = [];
        headLost = false;
        if (start.Generation != _screenStore.NumberingGeneration)
        {
            return false;
        }

        long shifted = start.AbsoluteLine - (_screenStore.EvictedLineCount - start.EvictedLineCount);
        if (shifted < 0)
        {
            headLost = true;
            shifted = 0;
        }

        if (endExclusive <= shifted)
        {
            return true;
        }

        lines.AddRange(GetPlainTextForAbsoluteLineRange((int)shifted, endExclusive).Split(Environment.NewLine));
        return true;
    }

    /// <summary>
    /// The same rows as <see cref="TryGetPlainLinesFromMark"/>, as runs of same-styled text. Row for row, the
    /// runs' text joins to the plain line (continuation cells skipped, trailing blanks trimmed), so a caller
    /// can cut both lists with the same indices.
    /// </summary>
    internal bool TryGetStyledLinesFromMark(
        TerminalLineMark start, int endExclusive, out List<IReadOnlyList<Terminal.Tabs.TerminalOutputRun>> lines)
    {
        lines = [];
        if (start.Generation != _screenStore.NumberingGeneration)
        {
            return false;
        }

        long shifted = Math.Max(0, start.AbsoluteLine - (_screenStore.EvictedLineCount - start.EvictedLineCount));
        if (endExclusive <= shifted)
        {
            return true;
        }

        // Same clamping as GetPlainTextForAbsoluteLineRange, so the row counts match.
        int scrollbackCount = _scrollback.Count;
        int totalLines = scrollbackCount + FindLastVisibleScreenRow(showCursor: false) + 1;
        int first = (int)Math.Clamp(shifted, 0, totalLines);
        int end = Math.Clamp(endExclusive, first, totalLines);
        for (int absolute = first; absolute < end; absolute++)
        {
            TerminalLine line = absolute < scrollbackCount ? _scrollback[absolute] : _screen[absolute - scrollbackCount];
            lines.Add(StyledRuns(line));
        }

        return true;
    }

    internal static IReadOnlyList<Terminal.Tabs.TerminalOutputRun> StyledRuns(TerminalLine line)
    {
        var runs = new List<Terminal.Tabs.TerminalOutputRun>();
        var text = new StringBuilder();
        TerminalStyle style = TerminalStyle.Default;
        TerminalHyperlink? link = null;

        void Flush()
        {
            if (text.Length > 0)
            {
                runs.Add(new Terminal.Tabs.TerminalOutputRun(
                    text.ToString(), style.Foreground, style.Background, style.Bold, style.Dim, style.Italic,
                    style.UnderlineStyle != UnderlineStyle.None, style.Strikethrough, style.Inverse, link?.Uri));
                text.Clear();
            }
        }

        foreach (TerminalCell cell in line.Cells)
        {
            if (cell.IsContinuation)
            {
                continue;
            }

            if (text.Length > 0 && (cell.Style != style || !ReferenceEquals(cell.Hyperlink, link)))
            {
                Flush();
            }

            style = cell.Style;
            link = cell.Hyperlink;
            text.Append(cell.Text);
        }

        Flush();

        // Trailing blanks are trimmed, as in the plain line.
        while (runs.Count > 0)
        {
            Terminal.Tabs.TerminalOutputRun last = runs[^1];
            string trimmed = last.Text.TrimEnd();
            if (trimmed.Length > 0)
            {
                runs[^1] = last with { Text = trimmed };
                break;
            }

            runs.RemoveAt(runs.Count - 1);
        }

        return runs;
    }

    internal string GetScreenLineText(int row)
    {
        if (row < 0 || row >= _screen.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(row));
        }

        return ExtractLineText(_screen[row]);
    }

    /// <summary>
    /// Cells taken by the glyph under the cursor: 2 on the lead cell of a wide glyph, else 1. The cursor
    /// is drawn that wide, since one cell over a wide glyph covers only its left half.
    /// </summary>
    internal int CursorCellWidth
    {
        get
        {
            if (_cursorRow < 0 || _cursorRow >= _screen.Count)
            {
                return 1;
            }

            TerminalCell[] cells = _screen[_cursorRow].Cells;
            int column = CursorColumn;
            if (column + 1 >= cells.Length)
            {
                return 1;
            }

            TerminalCell cell = cells[column];
            return !cell.IsContinuation && cell.Width == 2 && cells[column + 1].IsContinuation ? 2 : 1;
        }
    }

    internal string? GetCellHyperlink(int row, int column) => GetCellHyperlinkLink(row, column)?.Uri;

    internal TerminalHyperlink? GetCellHyperlinkLink(int row, int column)
    {
        if (row < 0 || row >= _screen.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(row));
        }

        if (column < 0 || column >= _screen[row].Cells.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(column));
        }

        return _screen[row].Cells[column].Hyperlink;
    }

    private static List<TerminalLine> CreateScreen(int rows, int columns, TerminalStyle blankStyle)
    {
        var screen = new List<TerminalLine>(rows);
        for (int row = 0; row < rows; row++)
        {
            screen.Add(new TerminalLine(columns, blankStyle));
        }

        return screen;
    }

    internal static SolidColorBrush GetBrush(Color color)
    {
        if (BrushCache.TryGetValue(color, out SolidColorBrush? existing))
        {
            return existing;
        }

        var brush = new SolidColorBrush(color);
        brush.Freeze();
        BrushCache[color] = brush;
        return brush;
    }

    private void RebuildScrollbackRenderCache()
    {
        _scrollbackRenderCache.Clear();
        foreach (TerminalLine line in _scrollback)
        {
            _scrollbackRenderCache.Add(CreateScrollbackSnapshot(line));
        }

        _scrollbackCombinedCacheDirty = true;
    }

    private void ResetMargins()
    {
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _leftMargin = 0;
        _rightMargin = _columns - 1;
    }

    private void ResetTabStops()
    {
        _tabStops = CreateDefaultTabStops(_columns);
    }

    private void InvalidateScreenRenderCache()
    {
        _screenRenderCacheDirty = true;
        _renderCacheDirty = true;
    }

    private void ResetScreenRenderCache()
    {
        _screenRenderCache = new TerminalRenderLineSnapshot[_rows];
        _cachedVisibleScreenRow = -1;
        InvalidateScreenRenderCache();
    }

    private void RebuildScreenRenderCache(bool showCursor)
    {
        if (_screenRenderCache.Length != _rows)
        {
            _screenRenderCache = new TerminalRenderLineSnapshot[_rows];
        }

        for (int row = 0; row < _rows; row++)
        {
            int cursorColumn = showCursor && _cursorVisible && row == _cursorRow ? _cursorColumn : -1;
            _screenRenderCache[row] = cursorColumn < 0
                ? CreateScreenSnapshot(_screen[row])
                : CreateLineSnapshot(_screen[row], cursorColumn, showCursor);
        }

        _screenRenderCacheDirty = false;
    }

    private void ResetTerminal()
    {
        IsReplaying = false;
        ClearScrollback();
        _screenStore.ReplaceScreen(CreateScreen(_rows, _columns, TerminalStyle.Default));
        _primaryScreenBackup = null;
        _clearedScreenScrollbackAppended = 0;
        _clearedScreenScrollbackCount = 0;
        _screenStore.ResetAlternateState();
        ResetKittyImages();
        _cursorRow = 0;
        _cursorColumn = 0;
        _wrapPending = false;
        _savedCursorRow = 0;
        _savedCursorColumn = 0;
        _savedWrapPending = false;
        _currentStyle = TerminalStyle.Default;
        _savedStyle = TerminalStyle.Default;
        _cursorVisible = true;
        _cursorBlinkEnabled = true;
        _cursorShape = TerminalCursorShape.Block;
        _applicationCursorKeys = false;
        _applicationKeypad = false;
        _insertMode = false;
        _originMode = false;
        _autoWrapEnabled = true;
        _alternateScrollEnabled = false;
        _bracketedPasteEnabled = false;
        _focusReportingEnabled = false;
        _modifyOtherKeys = 0;
        _glLevel = 0;
        _savedGlLevel = 0;
        _singleShift = -1;
        _lineFeedNewlineMode = false;
        _altSendsEscape = true;
        _eightBitInput = false;
        _autoRepeatKeys = true;
        _reverseWraparound = false;
        _savedInsertMode = false;
        _savedOriginMode = false;
        _savedAutoWrapEnabled = true;
        _useUtf8MouseEncoding = false;
        _useSgrMouseEncoding = false;
        _useUrxvtMouseEncoding = false;
        _mousePixelMode = false;
        _screenReverse = false;
        _mouseTrackingMode = TerminalMouseTrackingMode.Off;
        _synchronizedUpdateActive = false;
        _leftRightMarginEnabled = false;
        _syntheticAlternateScreenActive = false;
        _syntheticAlternateScreenEntryTitle = string.Empty;
        _savedPrivateModes.Clear();
        _g0CharacterSet = TerminalCharacterSet.Ascii;
        _g1CharacterSet = TerminalCharacterSet.Ascii;
        _g2CharacterSet = TerminalCharacterSet.Ascii;
        _g3CharacterSet = TerminalCharacterSet.Ascii;
        _savedG0CharacterSet = TerminalCharacterSet.Ascii;
        _savedG1CharacterSet = TerminalCharacterSet.Ascii;
        _savedG2CharacterSet = TerminalCharacterSet.Ascii;
        _savedG3CharacterSet = TerminalCharacterSet.Ascii;
        _currentHyperlink = null;
        _savedHyperlink = null;
        _hyperlinks.Clear();
        _pendingSyntheticAlternateScreenBackup = null;
        _screenStore.ClearPendingPrimaryScreen();
        _windowTitle = string.Empty;
        _iconTitle = string.Empty;
        _windowTitleStack.Clear();
        _lastPrintedClusterText = string.Empty;
        _lastPrintedClusterWidth = 0;
        ClearPendingCluster();
        _parser.Reset();
        Array.Copy(_defaultAnsiPalette, _ansiPalette, _defaultAnsiPalette.Length);
        _kittyKeyboardFlags = 0;
        _kittyKeyboardStack.Clear();
        ResetTabStops();
        ResetMargins();
        ResetScreenRenderCache();
    }

    private void ProcessControl(char ch)
    {
        switch (ch)
        {
            case '\u0005':
                EmitInputSequence(_answerbackString);
                break;
            case '\u0007':
                BellReceived?.Invoke(this, EventArgs.Empty);
                break;
            case '\u000E':
                _glLevel = 1;
                break;
            case '\u000F':
                _glLevel = 0;
                break;
            case '\u008E':
                _singleShift = 2;
                break;
            case '\u008F':
                _singleShift = 3;
                break;
            case '\u0084':
                ClearWrapPending();
                MoveDownAndScrollIfNeeded();
                break;
            case '\u0085':
                ClearWrapPending();
                MoveDownAndScrollIfNeeded();
                _cursorColumn = 0;
                break;
            case '\u0088':
                SetTabStopAtCursor();
                break;
            case '\u008D':
                ClearWrapPending();
                ReverseIndex();
                break;
            case '\r':
                ClearWrapPending();
                _cursorColumn = 0;
                break;
            case '\n':
            case '\u000b':
            case '\u000c':
                ClearWrapPending();
                LineFeed();
                break;
            case '\b':
                ClearWrapPending();
                Backspace();
                break;
            case '\t':
                ClearWrapPending();
                _cursorColumn = FindNextTabStop(_cursorColumn);
                break;
        }
    }

    private void ClearWrapPending() => _wrapPending = false;

    private void Backspace()
    {
        ClearWrapPending();
        int leftBound = _leftRightMarginEnabled ? _leftMargin : 0;
        if (_cursorColumn > leftBound)
        {
            _cursorColumn--;
            return;
        }

        // DEC private mode 45: backspacing past the left edge wraps to the end of the previous line.
        if (_reverseWraparound && _cursorRow > GetTopRowLimit())
        {
            _cursorRow--;
            _cursorColumn = _leftRightMarginEnabled ? _rightMargin : _columns - 1;
            return;
        }

        _cursorColumn = leftBound;
    }

    private void ProcessRune(Rune rune)
    {
        Rune mappedRune = MapActiveRune(rune);
        if (_singleShift >= 0)
        {
            _singleShift = -1;
        }

        int width = TerminalWidthCalculator.GetWidth(mappedRune, _ambiguousWidthIsWide);
        if (width <= 0)
        {
            AppendClusterExtension(mappedRune);
            return;
        }

        if (_pendingClusterText.Length == 0)
        {
            if (TryExtendPreviousCluster(mappedRune))
            {
                return;
            }

            StartPendingCluster(mappedRune);
            return;
        }

        if (ShouldAppendToPendingCluster(mappedRune))
        {
            AppendPendingClusterRune(mappedRune);
            return;
        }

        FlushPendingCluster();
        if (TryExtendPreviousCluster(mappedRune))
        {
            return;
        }

        StartPendingCluster(mappedRune);
    }

    private void ProcessEscapeCommand(char ch)
    {
        if (!KeepsDeferredWrap(ch))
        {
            ClearWrapPending();
        }

        switch (ch)
        {
            case 'n':
                _glLevel = 2;
                break;
            case 'o':
                _glLevel = 3;
                break;
            case 'N':
                _singleShift = 2;
                break;
            case 'O':
                _singleShift = 3;
                break;
            case '7':
                SaveCursorState();
                break;
            case '8':
                RestoreCursorState();
                break;
            case 'D':
                MoveDownAndScrollIfNeeded();
                break;
            case 'E':
                MoveDownAndScrollIfNeeded();
                _cursorColumn = 0;
                break;
            case 'M':
                ReverseIndex();
                break;
            case 'H':
                SetTabStopAtCursor();
                break;
            case '=':
                _applicationKeypad = true;
                break;
            case '>':
                _applicationKeypad = false;
                break;
            case 'c':
                ResetTerminal();
                break;
            case 'Z':
                // DECID is the 7-bit alias for the primary device attributes query.
                DispatchDeviceAttributes(isPrivate: true, isSecondary: false);
                break;
        }
    }

    /// <summary>
    /// The same rule as the CSI overload, for the single-character escapes. The C1 controls these
    /// are the 7-bit spelling of already behave this way - U+0088 (HTS) and U+008E / U+008F
    /// (SS2/SS3) leave the flag alone in <see cref="ProcessControl"/> - so clearing it
    /// here made the two spellings of one control disagree.
    /// </summary>
    private static bool KeepsDeferredWrap(char escapeCommand) => escapeCommand switch
    {
        '7' or '8' => true,        // DECSC / DECRC carry the flag themselves
        'H' => true,               // HTS: sets a tab stop where the cursor already is
        'N' or 'O' => true,        // SS2 / SS3: shift the next graphic character's set
        'n' or 'o' => true,        // LS2 / LS3: locking shifts
        '=' or '>' => true,        // DECKPAM / DECKPNM: keypad mode
        'Z' => true,               // DECID: a query
        _ => false
    };

    private void ProcessCharsetDesignation(int target, char ch)
    {
        TerminalCharacterSet characterSet = ch switch
        {
            '0' => TerminalCharacterSet.DecSpecialGraphics,
            _ => TerminalCharacterSet.Ascii
        };

        switch (target)
        {
            case 0:
                _g0CharacterSet = characterSet;
                break;
            case 1:
                _g1CharacterSet = characterSet;
                break;
            case 2:
                _g2CharacterSet = characterSet;
                break;
            case 3:
                _g3CharacterSet = characterSet;
                break;
        }
    }

    private void ProcessDecLineSize(char ch)
    {
        ClearWrapPending();
        // ESC # <ch>: DEC line-size / alignment controls.
        // ESC # 8 = DECALN: fill the entire screen with 'E' in the default rendition and home the cursor.
        // ESC # 3/4/5/6 = DECDHL/DECDWL/DECSWL double-height/width lines.
        if (ch == '8')
        {
            FillScreenForAlignment();
            return;
        }

        TerminalLineSize? lineSize = ch switch
        {
            '3' => TerminalLineSize.DoubleHeightTop,
            '4' => TerminalLineSize.DoubleHeightBottom,
            '5' => TerminalLineSize.SingleWidth,
            '6' => TerminalLineSize.DoubleWidth,
            _ => null
        };
        if (lineSize.HasValue)
        {
            _screen[_cursorRow].LineSize = lineSize.Value;
            InvalidateScreenRenderCache();
        }
    }

    private void FillScreenForAlignment()
    {
        _screenStore.FillAlignment();
        _cursorRow = 0;
        _cursorColumn = 0;
        _wrapPending = false;
        InvalidateScreenRenderCache();
    }

    private void DispatchDcs(string content)
    {
        DcsCommand command = DcsDecoder.Decode(content);
        if (command.Kind == DcsCommandKind.Decrqss)
        {
            string? status = command.RequestToken switch
            {
                " q" => $"{GetCursorStyleParameter()} q", // DECSCUSR
                "m" => SerializeCurrentSgr(),              // SGR
                "r" => $"{_scrollTop + 1};{_scrollBottom + 1}r", // DECSTBM
                "s" => $"{_leftMargin + 1};{_rightMargin + 1}s", // DECSLRM
                "\"p" => "62;1\"p",                    // DECSCL: VT220, 7-bit controls
                "\"q" => $"{GetCharacterProtectionParameter()}\"q", // DECSCA
                "t" => $"{_rows}t",                       // DECSLPP
                "$|" => $"{_columns}$|",                  // DECSCPP
                "*|" => $"{_rows}*|",                     // DECSNLS
                ">4m" => $">4;{_modifyOtherKeys}m",       // XTQMODKEYS for modifyOtherKeys
                _ => null
            };

            EmitInputSequence(status is null
                ? "P0$r\\"
                : $"P1$r{status}\\");

            return;
        }

        if (command.Kind == DcsCommandKind.XtGetTcap)
        {
            DispatchXtGetTcap(command.Payload!);
            return;
        }

        if (command.Kind == DcsCommandKind.XtSetTcap)
        {
            DispatchXtSetTcap(command.Payload!);
            return;
        }

        if (command.Kind == DcsCommandKind.Sixel)
        {
            if (command.Payload is null)
            {
                return;
            }

            bool decoded = SixelDecoder.TryDecode(
                command.Payload, command.Parameters, out byte[] pixels, out int width, out int height, out SixelPlacement placement);
            if (decoded)
            {
                AddImage(new TerminalImage(
                    pixels, TerminalImageDataKind.Bgra32, "image/bgra32", width, height,
                    _cursorColumn, null, null, null, null, true)
                {
                    ScaledWidthCells = placement.WidthCells,
                    ScaledHeightCells = placement.HeightCells,
                    Protocol = "sixel",
                });
            }

            // Sixel is the one image sequence ConPTY understands: it moves its own cursor past the
            // picture and sends us nothing for it. Move ours the same rows (column stays) to stay in
            // lockstep — unlike iTerm2/Kitty, which ConPTY passes through without looking at.
            for (int row = 0; row < Math.Min(placement.CursorRows, _rows * 4); row++)
            {
                MoveDownAndScrollIfNeeded();
            }

            return;
        }

        _unknownDcsSequenceCount++;
    }

    private void DispatchXtGetTcap(string encodedNames)
    {
        var pairs = new List<string>();
        foreach (string encodedName in encodedNames.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryDecodeHex(encodedName, out string name))
            {
                break;
            }

            string? value = GetTermcapValue(name);
            if (value is null)
            {
                break;
            }

            pairs.Add($"{encodedName}={EncodeHex(value)}");
        }

        if (pairs.Count == 0)
        {
            EmitInputSequence("P0+r\\");
            return;
        }

        EmitInputSequence($"P1+r{string.Join(';', pairs)}\\");
    }

    private void DispatchXtSetTcap(string encodedValue)
    {
        if (!TryDecodeHex(encodedValue, out string decoded))
        {
            return;
        }

        int separator = decoded.IndexOf('=');
        if (separator <= 0)
        {
            return;
        }

        _termcapOverrides[decoded[..separator]] = decoded[(separator + 1)..];
    }

    private string? GetTermcapValue(string name)
    {
        if (_termcapOverrides.TryGetValue(name, out string? overrideValue))
        {
            return overrideValue;
        }

        return name switch
        {
            "TN" => "xterm-256color",
            "Co" => "256",
            "RGB" or "Tc" => "1",
            "kcuu1" => "[A",
            "kcud1" => "[B",
            "kcuf1" => "[C",
            "kcub1" => "[D",
            "khome" => "[H",
            "kend" => "[F",
            "kich1" => "[2~",
            "kdch1" => "[3~",
            "kpp" => "[5~",
            "knp" => "[6~",
            "kf1" => "OP",
            "kf2" => "OQ",
            "kf3" => "OR",
            "kf4" => "OS",
            "kf5" => "[15~",
            "kf6" => "[17~",
            "kf7" => "[18~",
            "kf8" => "[19~",
            "kf9" => "[20~",
            "kf10" => "[21~",
            "kf11" => "[23~",
            "kf12" => "[24~",
            _ => null
        };
    }

    private static bool TryDecodeHex(string encoded, out string value)
    {
        value = string.Empty;
        if (encoded.Length == 0 || (encoded.Length & 1) != 0)
        {
            return false;
        }

        try
        {
            value = Encoding.UTF8.GetString(Convert.FromHexString(encoded));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string EncodeHex(string value)
    {
        return Convert.ToHexString(Encoding.UTF8.GetBytes(value));
    }

    private string SerializeCurrentSgr()
    {
        if (_currentStyle == TerminalStyle.Default)
        {
            return "0m";
        }

        // Start with a reset so the response describes the complete rendition rather than a delta.
        // Color origin (ANSI/256/RGB) is not retained in TerminalStyle, so emit exact RGB values.
        var parameters = new List<string> { "0" };
        if (_currentStyle.Bold) parameters.Add("1");
        if (_currentStyle.Dim) parameters.Add("2");
        if (_currentStyle.Italic) parameters.Add("3");
        if (_currentStyle.UnderlineStyle != UnderlineStyle.None)
        {
            parameters.Add(_currentStyle.UnderlineStyle switch
            {
                UnderlineStyle.Single => "4",
                UnderlineStyle.Double => "4:2",
                UnderlineStyle.Curly => "4:3",
                UnderlineStyle.Dotted => "4:4",
                UnderlineStyle.Dashed => "4:5",
                _ => "4"
            });
        }

        if (_currentStyle.Blink) parameters.Add("5");
        if (_currentStyle.Inverse) parameters.Add("7");
        if (_currentStyle.Invisible) parameters.Add("8");
        if (_currentStyle.Strikethrough) parameters.Add("9");
        if (_currentStyle.Overline) parameters.Add("53");
        if (_currentStyle.Foreground is Color foreground)
        {
            parameters.Add($"38;2;{foreground.R};{foreground.G};{foreground.B}");
        }

        if (_currentStyle.Background is Color background)
        {
            parameters.Add($"48;2;{background.R};{background.G};{background.B}");
        }

        if (_currentStyle.UnderlineColor is Color underline)
        {
            parameters.Add($"58;2;{underline.R};{underline.G};{underline.B}");
        }

        return $"{string.Join(';', parameters)}m";
    }

    /// <summary>行の時刻の出どころ（テストで差し替える）。</summary>
    internal Func<long> UtcTicksProvider { get; set; } = static () => DateTime.UtcNow.Ticks;

    /// <summary>行に最初の文字が書かれた時刻を付ける。再生（再接続）の中は、送り手が書いた元の時刻（<see cref="_replayLineTicks"/>）。</summary>
    private void StampLineWritten(TerminalLine line)
    {
        if (line.WrittenAtUtcTicks != 0)
        {
            return;
        }

        line.WrittenAtUtcTicks = IsReplaying ? _replayLineTicks : UtcTicksProvider();
    }

    private void RaiseDesktopNotification(TerminalDesktopNotification notification)
    {
        if (IsReplaying)
        {
            return;
        }

        NotificationRequested?.Invoke(this, notification.DisplayText);
        DesktopNotificationRequested?.Invoke(this, notification);
    }

    private void DispatchOsc(string content)
    {
        OscCommand oscCommand = OscDecoder.Decode(content);
        string command = oscCommand.Command;
        string value = oscCommand.Value;
        if (command.Length == 0)
        {
            return;
        }

        if (command is "0" or "1" or "2")
        {
            if (command is "0" or "2")
            {
                string previousTitle = _windowTitle;
                _windowTitle = value;
                UpdateSyntheticAlternateScreenFromTitle(previousTitle, value);
            }

            if (command is "0" or "1")
            {
                _iconTitle = value;
            }

            return;
        }

        if (command == ReplayOscCommand)
        {
            DispatchReplayOsc(value);
            return;
        }

        if (command == "8")
        {
            DispatchOscHyperlink(value);
            return;
        }

        if (command is "10" or "11" or "12")
        {
            DispatchOscDynamicColor(command, value);
            return;
        }

        if (command is "110" or "111" or "112")
        {
            DispatchOscDynamicColorReset(command);
            return;
        }

        if (command == "9")
        {
            // ConEmu OSC 9;4 はタスクバー進捗、9;9 は作業フォルダー。それ以外の OSC 9 はデスクトップ通知。
            // Windows Terminal と同じく "4;" / "9;" プレフィックスで判別する。
            if (value == "4" || value.StartsWith("4;", StringComparison.Ordinal))
            {
                DispatchOscTaskbarProgress(value);
                return;
            }

            // 9;9 は OSC 7 と同じく作業フォルダーの変化として流す。読めないパスでも通知にはしない。
            if (OscDecoder.TryDecodeConEmuCurrentDirectory(value, out string conEmuDirectory, out bool isConEmuDirectory))
            {
                CurrentDirectoryChanged?.Invoke(this, conEmuDirectory);
                return;
            }

            if (isConEmuDirectory)
            {
                return;
            }

            if (!string.IsNullOrEmpty(value))
            {
                if (TerminalDesktopNotification.Create(null, value) is { } notification)
                {
                    RaiseDesktopNotification(notification);
                }
            }

            return;
        }

        if (command == "7501")
        {
            DispatchOscProgramStatus(value);
            return;
        }

        if (command == "777")
        {
            // urxvt の OSC 777;notify;<題>;<本文>（Windows Terminal 1.26 も対応）。notify 以外の副命令は無視する。
            if (TerminalDesktopNotification.TryParseOsc777(value) is { } notification)
            {
                RaiseDesktopNotification(notification);
            }

            return;
        }

        if (command == "7")
        {
            if (OscDecoder.TryDecodeCurrentDirectory(value, out string localPath))
            {
                CurrentDirectoryChanged?.Invoke(this, localPath);
            }

            return;
        }

        if (command == "4")
        {
            DispatchOscPaletteChange(value);
            return;
        }

        if (command == "104")
        {
            DispatchOscPaletteReset(value);
            return;
        }

        if (command is "133" or "633")
        {
            DispatchOscShellIntegration(value);
            return;
        }

        if (command == "52")
        {
            DispatchOscClipboard(value);
            return;
        }

        if (command == "1337")
        {
            DispatchItermImage(value);
        }
    }

    private void DispatchApc(string content)
    {
        if (!content.StartsWith("G", StringComparison.Ordinal)) return;

        int separator = content.IndexOf(';');
        string header = separator >= 0 ? content[1..separator] : content[1..];
        string payload = separator >= 0 ? content[(separator + 1)..] : string.Empty;
        var parameters = new Dictionary<char, string>();
        foreach (string item in header.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = item.IndexOf('=');
            if (equals > 0) parameters[item[0]] = item[(equals + 1)..];
        }

        // A delete aborts an unfinished upload instead of being read as its next chunk.
        if (parameters.GetValueOrDefault('a') == "d")
        {
            _kittyTransfer = null;
        }

        bool more = TryGetNonNegativeInt(parameters, 'm') == 1;

        // Kitty sends the control keys on the first chunk only; every continuation chunk carries
        // nothing but m= and payload. The protocol allows a single chunked transfer to be in flight
        // at a time, so the first chunk's keys are held here and reused until m=0 arrives.
        if (_kittyTransfer is not null)
        {
            parameters = _kittyTransfer.Parameters;
        }
        else if (more)
        {
            _kittyTransfer = new KittyTransfer(parameters);
        }

        List<byte> completed = _kittyTransfer?.Payload ?? [];
        if (payload.Length > 0)
        {
            if (!TerminalImageData.TryDecodeBase64(payload, out byte[] bytes) ||
                completed.Count + bytes.Length > TerminalImageData.MaxDecodedBytes)
            {
                _kittyTransfer = null;
                return;
            }

            completed.AddRange(bytes);
        }

        if (more) return;
        _kittyTransfer = null;

        int imageId = ParseKittyId(parameters, 'i');
        int placementId = ParseKittyId(parameters, 'p');
        // U=1 creates a virtual placement: nothing is drawn here, only where placeholder cells say so.
        bool isVirtual = TryGetNonNegativeInt(parameters, 'U') == 1;
        int? widthCells = ParseKittyDimension(parameters, 'c');
        int? heightCells = ParseKittyDimension(parameters, 'r');
        char action = parameters.TryGetValue('a', out string? actionValue) && actionValue.Length > 0
            ? actionValue[0] : 'T';
        if (action == 'd')
        {
            DeleteKittyImages(parameters, imageId);
            return;
        }

        if (action == 'p')
        {
            if (isVirtual)
            {
                PlaceVirtualKittyImage(imageId, placementId, widthCells, heightCells);
                return;
            }

            if (_kittyImages.TryGetValue(imageId, out TerminalImage? stored))
            {
                AddImage(stored with
                {
                    Column = _cursorColumn,
                    WidthCells = widthCells ?? stored.WidthCells,
                    HeightCells = heightCells ?? stored.HeightCells
                });
            }

            return;
        }

        if (action is not ('T' or 't')) return;

        if (parameters.TryGetValue('o', out string? compression) && compression == "z")
        {
            if (!TryDecompressKittyPayload(completed, out byte[] decompressed)) return;
            completed = [.. decompressed];
        }

        // The protocol's default transmission format is raw RGBA (f=32); f=100 is PNG. Raw pixel
        // dimensions come from s (width) and v (height) - w/h are the source rectangle to crop,
        // which senders of raw data leave unset.
        int format = TryGetNonNegativeInt(parameters, 'f') ?? 32;
        byte[] imageData = [.. completed];
        int pixelWidth = 0;
        int pixelHeight = 0;
        TerminalImageDataKind dataKind;
        string? mimeType;
        if (format is 24 or 32 &&
            ParseKittyDimension(parameters, 's') is int rawWidth &&
            ParseKittyDimension(parameters, 'v') is int rawHeight)
        {
            if (!TryConvertKittyRawPixels(imageData, format == 32, rawWidth, rawHeight, out imageData)) return;
            dataKind = TerminalImageDataKind.Bgra32;
            mimeType = "image/bgra32";
            pixelWidth = rawWidth;
            pixelHeight = rawHeight;
        }
        else
        {
            // Either an explicitly encoded transfer (f=100) or a raw one that omitted s/v, in which
            // case the only thing that can still be decoded is a self-describing encoded image.
            mimeType = GuessImageMimeType(imageData);
            if (mimeType is null) return;
            TerminalImageData.TryGetEncodedPixelSize(imageData, out pixelWidth, out pixelHeight);
            dataKind = TerminalImageDataKind.Encoded;
        }

        var image = new TerminalImage(
            imageData, dataKind, mimeType, pixelWidth, pixelHeight, _cursorColumn,
            widthCells, heightCells, null, null, true) { Protocol = "kitty" };
        StoreKittyImage(imageId, image);
        if (action != 'T') return;
        if (isVirtual) PlaceVirtualKittyImage(imageId, placementId, widthCells, heightCells);
        else AddImage(image);
    }

    private void StoreKittyImage(int imageId, TerminalImage image)
    {
        // Retransmitting an id replaces the picture and drops its old virtual placements.
        ForgetKittyImage(imageId);

        _kittyImages[imageId] = image;
        _kittyImageOrder.Add(imageId);
        _kittyImageBytes += image.Data.Length;
        while (_kittyImageBytes > MaxStoredKittyImageBytes && _kittyImageOrder.Count > 1)
        {
            ForgetKittyImage(_kittyImageOrder[0]);
        }
    }

    private void DeleteKittyImages(Dictionary<char, string> parameters, int imageId)
    {
        char target = parameters.TryGetValue('d', out string? mode) && mode.Length > 0 ? mode[0] : 'a';
        // Lowercase forms remove what is shown but keep the data, so a later a=p can place it again
        // (Claude Code does this); uppercase forms free the data as well.
        if (char.ToLowerInvariant(target) == 'i')
        {
            if (_kittyImages.TryGetValue(imageId, out TerminalImage? removed))
            {
                _screenStore.RemoveImages(image => image.Data == removed.Data);
            }

            RemoveVirtualKittyPlacements(imageId, ParseKittyId(parameters, 'p'));
            if (target == 'I' && !_kittyVirtualPlacements.ContainsKey(imageId))
            {
                ForgetKittyImage(imageId);
            }

            InvalidateScreenRenderCache();
            return;
        }

        if (char.ToLowerInvariant(target) == 'a')
        {
            // Virtual placements have no position on the screen, so "all visible" never means them.
            if (target == 'A')
            {
                foreach (int id in _kittyImageOrder.Where(id => !_kittyVirtualPlacements.ContainsKey(id)).ToArray())
                {
                    ForgetKittyImage(id);
                }
            }

            _screenStore.ClearImages();
            InvalidateScreenRenderCache();
        }
    }

    private sealed class KittyTransfer(Dictionary<char, string> parameters)
    {
        public Dictionary<char, string> Parameters { get; } = parameters;
        public List<byte> Payload { get; } = [];
    }

    private static bool TryDecompressKittyPayload(List<byte> compressed, out byte[] decompressed)
    {
        decompressed = [];
        try
        {
            using var input = new MemoryStream(compressed.ToArray(), writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            byte[] buffer = new byte[81920];
            while (true)
            {
                int read = zlib.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                if (output.Length > TerminalImageData.MaxDecodedBytes - read) return false;
                output.Write(buffer, 0, read);
            }

            decompressed = output.ToArray();
            return decompressed.Length > 0;
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private void DispatchItermImage(string value)
    {
        if (!value.StartsWith("File=", StringComparison.OrdinalIgnoreCase)) return;
        int separator = value.IndexOf(':');
        if (separator < 0) return;

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string item in value[5..separator].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = item.IndexOf('=');
            if (equals > 0) parameters[item[..equals]] = item[(equals + 1)..];
        }

        // Without inline=1 this is a file transfer, not something to draw: the payload is an
        // arbitrary file (what it2dl-style helpers use) and must not be handed to an image decoder.
        if (!parameters.TryGetValue("inline", out string? inline) || inline != "1") return;

        if (!TerminalImageData.TryDecodeBase64(value[(separator + 1)..], out byte[] bytes)) return;
        string? mimeType = GuessImageMimeType(bytes);
        if (mimeType is null) return;

        TerminalImageData.TryGetEncodedPixelSize(bytes, out int pixelWidth, out int pixelHeight);
        AddImage(new TerminalImage(
            bytes, TerminalImageDataKind.Encoded, mimeType, pixelWidth, pixelHeight,
            _cursorColumn, ParseItermCells(parameters, "width"), ParseItermCells(parameters, "height"),
            ParseItermPixels(parameters, "width"), ParseItermPixels(parameters, "height"),
            !parameters.TryGetValue("preserveAspectRatio", out string? preserve) || preserve != "0")
        { Protocol = "iterm2" });
    }

    // An image is an overlay anchored to the current cell and never moves the cursor; see the
    // remarks on TerminalImage for why staying in lockstep with ConPTY's model matters.
    private void AddImage(TerminalImage image)
    {
        _screen[_cursorRow].Images.Add(image);
        // 絵だけの行も「書かれた」行（再生では送り手の時刻が付く。付けないと、文字の無い絵の行だけ時刻が抜ける）。
        StampLineWritten(_screen[_cursorRow]);
        InvalidateScreenRenderCache();
        // A replayed screen is the past, not a picture that just arrived (same rule as notifications).
        if (!IsReplaying)
        {
            ImageReceived?.Invoke(this, image);
        }
    }

    private static int? TryGetNonNegativeInt(Dictionary<char, string> values, char key) =>
        values.TryGetValue(key, out string? value) && int.TryParse(value, out int parsed) && parsed >= 0 ? parsed : null;

    private static int? ParseKittyDimension(Dictionary<char, string> values, char key) =>
        TryGetNonNegativeInt(values, key) is int value && value > 0 ? value : null;

    private static int? ParseItermCells(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out string? value) && !value.Equals("auto", StringComparison.OrdinalIgnoreCase) &&
        !value.EndsWith("px", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out int cells) && cells > 0
            ? cells : null;

    private static int? ParseItermPixels(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out string? value) && value.EndsWith("px", StringComparison.OrdinalIgnoreCase) &&
        int.TryParse(value[..^2], out int pixels) && pixels > 0 ? pixels : null;

    private static string? GuessImageMimeType(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            ? "image/png" : bytes.Length >= 2 && bytes[0] == 0xff && bytes[1] == 0xd8 ? "image/jpeg" : null;

    private static bool TryConvertKittyRawPixels(byte[] source, bool hasAlpha, int width, int height, out byte[] pixels)
    {
        pixels = [];
        int sourceStride = hasAlpha ? 4 : 3;
        long required = (long)width * height * sourceStride;
        if (width <= 0 || height <= 0 || required != source.Length || required > TerminalImageData.MaxDecodedBytes)
        {
            return false;
        }

        pixels = new byte[width * height * 4];
        for (int index = 0, target = 0; index < source.Length; index += sourceStride, target += 4)
        {
            pixels[target] = source[index + 2];
            pixels[target + 1] = source[index + 1];
            pixels[target + 2] = source[index];
            pixels[target + 3] = hasAlpha ? source[index + 3] : (byte)255;
        }

        return true;
    }

    private void DispatchOscProgramStatus(string value)
    {
        if (value == "?")
        {
            // 問い合わせ（OSC 7501 ; ?）。対応している端末は「?」だけで答えてよい（状態と種類は既定の一覧）。
            EmitInputSequence("\u001b]7501;?\u001b\\");
            return;
        }

        if (_programStatus.Apply(value, DateTimeOffset.Now))
        {
            ProgramStatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>プロセスが終わった：申告の working・blocked・idle を落とす（仕様の寿命の規則。done・error は残す）。</summary>
    internal void DropTransientProgramStatus()
    {
        if (_programStatus.DropTransient())
        {
            ProgramStatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void DispatchOscTaskbarProgress(string value)
    {
        if (!OscDecoder.TryDecodeTaskbarProgress(value, out OscTaskbarProgress progress))
        {
            return;
        }

        TaskbarProgressChanged?.Invoke(
            this,
            new TaskbarProgressEventArgs(progress.State, progress.Progress));
    }

    private void DispatchOscPaletteChange(string value)
    {
        foreach (OscPaletteChange change in OscDecoder.DecodePaletteChanges(value, _ansiPalette.Length))
        {
            if (change.Kind == OscPaletteChangeKind.Query)
            {
                EmitInputSequence(
                    $"]4;{change.Index};{OscDecoder.FormatColor(_ansiPalette[change.Index])}");
            }
            else
            {
                _ansiPalette[change.Index] = change.Color;
                InvalidateScreenRenderCache();
            }
        }
    }

    // OSC 10 (foreground) / 11 (background) / 12 (cursor): query with "?" or set from an rgb:/# color spec.
    private void DispatchOscDynamicColor(string command, string value)
    {
        if (value == "?")
        {
            Color queryColor = command switch
            {
                "10" => _defaultForeground,
                "11" => _defaultBackground,
                _ => _cursorAccent
            };
            EmitInputSequence($"]{command};{OscDecoder.FormatColor(queryColor)}");
            return;
        }

        // A set request may carry several ';'-separated specs; only the first applies to this OSC index.
        int specEnd = value.IndexOf(';');
        string spec = specEnd >= 0 ? value[..specEnd] : value;
        if (!OscDecoder.TryParseColor(spec, out Color parsed))
        {
            return;
        }

        switch (command)
        {
            case "10":
                _defaultForeground = parsed;
                break;
            case "11":
                _defaultBackground = parsed;
                break;
            default:
                _cursorAccent = parsed;
                break;
        }

        InvalidateScreenRenderCache();
    }

    // OSC 110 (foreground) / 111 (background) / 112 (cursor): reset the dynamic color to the theme default.
    private void DispatchOscDynamicColorReset(string command)
    {
        switch (command)
        {
            case "110":
                _defaultForeground = _themeForeground;
                break;
            case "111":
                _defaultBackground = _themeBackground;
                break;
            default:
                _cursorAccent = _themeCursor;
                break;
        }

        InvalidateScreenRenderCache();
    }

    // OSC 104: reset one or more ANSI palette entries to the theme default. With no parameter, resets all.
    private void DispatchOscPaletteReset(string value)
    {
        OscPaletteReset reset = OscDecoder.DecodePaletteReset(value, _ansiPalette.Length);
        if (reset.ResetAll)
        {
            Array.Copy(_defaultAnsiPalette, _ansiPalette, _defaultAnsiPalette.Length);
            InvalidateScreenRenderCache();
            return;
        }

        foreach (int paletteIndex in reset.Indices)
        {
            _ansiPalette[paletteIndex] = _defaultAnsiPalette[paletteIndex];
            InvalidateScreenRenderCache();
        }
    }

    private void DispatchOscShellIntegration(string value)
    {
        OscShellPayload payload = OscDecoder.DecodeShellIntegration(value);
        switch (payload.Kind)
        {
            case OscShellPayloadKind.CommandLine:
                ShellCommandLineReceived?.Invoke(this, payload.Value!);
                break;
            case OscShellPayloadKind.Property:
                if (payload.PropertyName!.Equals("HistoryPath", StringComparison.OrdinalIgnoreCase))
                {
                    ShellHistoryPathReceived?.Invoke(this, payload.Value!);
                }

                break;
            case OscShellPayloadKind.Zone:
                ShellCommandZoneType zoneType = payload.ZoneType!.Value;
                if (zoneType == ShellCommandZoneType.CommandStart && IsScreenUnplacedSinceEraseAll())
                {
                    // B names the row the command is typed on, which is the prompt's last row. On a
                    // screen nothing has been drawn on yet, that row is not known: a two-line prompt
                    // puts it one row below A. Hold B until the prompt is drawn (end of this chunk).
                    _deferredCommandStart = true;
                    break;
                }

                FlushDeferredCommandStart();
                // 次のプロンプトが来た＝前のプログラムは終わっている。申告の working・blocked・idle を落とす（OSC 7501）。
                if (zoneType == ShellCommandZoneType.PromptStart && _programStatus.DropTransient())
                {
                    ProgramStatusChanged?.Invoke(this, EventArgs.Empty);
                }

                ShellCommandZoneReceived?.Invoke(
                    this,
                    new ShellCommandZoneEventArgs(zoneType, ShellZoneAbsoluteLine(), payload.ExitCode));
                break;
        }
    }

    /// <summary>
    /// The line an OSC 133 mark belongs to: normally the cursor's. The exception is a mark that
    /// arrives on a screen an erase-all has just emptied, before anything has placed the cursor.
    /// pwsh's Ctrl+L arrives through ConPTY as ESC[2J, then the D/A/B marks, and only then ESC[H
    /// and the prompt — and ED2 does not move the cursor, so the cursor still sits on the row the
    /// old prompt was on. Taken at face value the new prompt's A lands that many rows down the
    /// fresh screen, the command before it keeps owning the top line, and sticky scroll pins it
    /// over the very prompt the clear just put there. Nothing can be drawn on an empty screen
    /// except from where the shell next puts the cursor, which for a redrawn prompt is home.
    /// </summary>
    private int ShellZoneAbsoluteLine()
    {
        if (IsScreenUnplacedSinceEraseAll())
        {
            return _scrollback.Count;
        }

        return _scrollback.Count + _cursorRow;
    }

    private bool IsScreenUnplacedSinceEraseAll() =>
        _cursorUnplacedSinceEraseAll && _primaryScreenBackup is null && FindLastContentRow(_screen) < 0;

    // A B (command start) held back because it arrived on a freshly erased screen; see DispatchOscShellIntegration.
    private bool _deferredCommandStart;

    /// <summary>
    /// Emits a held B once the prompt has been drawn: the cursor then sits on the row the command
    /// is typed on. Called at the end of each chunk and before any later mark, so the order of
    /// A, B, C, D is kept.
    /// </summary>
    private void FlushDeferredCommandStart()
    {
        if (!_deferredCommandStart || IsScreenUnplacedSinceEraseAll())
        {
            return;
        }

        _deferredCommandStart = false;
        ShellCommandZoneReceived?.Invoke(
            this,
            new ShellCommandZoneEventArgs(ShellCommandZoneType.CommandStart, _scrollback.Count + _cursorRow, null));
    }

    private void DispatchOscHyperlink(string value)
    {
        if (!TerminalHyperlink.TryParse(value, out string uri, out string? id))
        {
            return;
        }

        _currentHyperlink = string.IsNullOrEmpty(uri) ? null : _hyperlinks.Open(uri, id);
        if (_hyperlinks.NeedsSweep)
        {
            SweepHyperlinks();
        }
    }

    /// <summary>
    /// マスはリンクを番号でしか持たないので、作ったリンクは表に載せたままにしている。溜まってきたら、
    /// この端末のマスとペン（今の・保存した・代替画面に入る前の）がまだ指しているものだけを残す。
    /// このバッファの解析と同じスレッドで走るので、走査中にマスが書き換わることはない。
    /// </summary>
    private void SweepHyperlinks()
    {
        var live = new HashSet<int>();
        _screenStore.CollectHyperlinkNumbers(live);
        AddLive(live, _currentHyperlink);
        AddLive(live, _savedHyperlink);
        foreach (ScreenState? state in new[] { _primaryScreenBackup, _pendingSyntheticAlternateScreenBackup })
        {
            if (state is { } kept)
            {
                AddLive(live, kept.CurrentHyperlink);
                AddLive(live, kept.SavedHyperlink);
            }
        }

        _hyperlinks.Sweep(live);

        static void AddLive(HashSet<int> live, TerminalHyperlink? link)
        {
            if (link is not null)
            {
                live.Add(link.Number);
            }
        }
    }

    private void DispatchOscClipboard(string value)
    {
        OscClipboardPayload payload = OscDecoder.DecodeClipboard(value);
        if (payload.Kind == OscClipboardKind.Query)
        {
            ClipboardQueryRequested?.Invoke(this, payload.SelectionTargets);
            return;
        }

        if (payload.Kind == OscClipboardKind.Set)
        {
            ClipboardSetRequested?.Invoke(this, payload.Text!);
        }
    }

    private void DecodeCsi(char final, string rawParameters)
    {
        CsiCommand command = CsiDecoder.Decode(final, rawParameters);
        if (!KeepsDeferredWrap(command))
        {
            ClearWrapPending();
        }

        DispatchCsi(command);
    }

    /// <summary>
    /// Whether a CSI sequence leaves a deferred wrap standing. A character written into the last
    /// column does not move the cursor past it; it leaves the wrap pending, and the next printable
    /// character is what performs it. Only placing the cursor or editing the line under it cancels
    /// that. Attribute changes and queries do not, and cancelling on those puts the next character
    /// on top of the last cell instead of at the start of the following row - which is how Claude
    /// Code's input caret ended up hidden in the rule above it, the rule filling the row and the
    /// caret's colour arriving between the two.
    /// </summary>
    private bool KeepsDeferredWrap(CsiCommand command) => command.Final switch
    {
        'm' => true, // SGR, and CSI > 4 ; Ps m (modifyOtherKeys)
        'n' => true, // device status report
        'c' => true, // device attributes
        'i' => true, // media copy - consumed, no printer is attached
        't' => true, // window operations: reports and the title stack only
        'q' => true, // cursor style, DECSCA, XTVERSION
        // Mode changes. These are the ones that matter in practice: a program redrawing a full-width
        // rule wraps the redraw in DECSET 2026 and hides the cursor with DECSET 25, so one of these
        // is what usually sits between the last column and the character that should wrap. The few
        // modes that do reposition - DECCOLM, DECOM, the alternate screen, save/restore - each set
        // the flag themselves rather than relying on it having been cleared up front.
        'h' or 'l' => true,
        // Save and restore carry the flag themselves, so they must see it intact - the same reason
        // ESC 7 and ESC 8 are excluded. CSI u is also the kitty keyboard stack, which is a query.
        'u' => true,
        's' => command.IsPrivate || !_leftRightMarginEnabled, // DECSLRM does home the cursor
        _ => false
    };

    private void DispatchCsi(CsiCommand command)
    {
        bool isPrivate = command.IsPrivate;
        bool isSecondary = command.IsSecondary;
        string intermediate = command.Intermediate;
        string paramText = command.ParameterText;
        int?[] parameters = command.Parameters;

        switch (command.Final)
        {
            case '@':
                if (intermediate == " ")
                {
                    ScrollLeft(GetParameter(parameters, 0, 1));
                }
                else
                {
                    InsertCharacters(GetParameter(parameters, 0, 1));
                }

                break;
            case 'A':
                if (intermediate == " ")
                {
                    ScrollRight(GetParameter(parameters, 0, 1));
                }
                else
                {
                    _cursorRow = Math.Max(GetTopRowLimit(), _cursorRow - GetParameter(parameters, 0, 1));
                }

                break;
            case 'B':
                _cursorRow = Math.Min(GetBottomRowLimit(), _cursorRow + GetParameter(parameters, 0, 1));
                break;
            case 'C':
                _cursorColumn = Math.Min(_leftRightMarginEnabled ? _rightMargin : _columns - 1, _cursorColumn + GetParameter(parameters, 0, 1));
                break;
            case 'D':
                _cursorColumn = Math.Max(_leftRightMarginEnabled ? _leftMargin : 0, _cursorColumn - GetParameter(parameters, 0, 1));
                break;
            case 'E':
                _cursorRow = Math.Min(GetBottomRowLimit(), _cursorRow + GetParameter(parameters, 0, 1));
                _cursorColumn = 0;
                break;
            case 'F':
                _cursorRow = Math.Max(GetTopRowLimit(), _cursorRow - GetParameter(parameters, 0, 1));
                _cursorColumn = 0;
                break;
            case 'G':
                {
                    int colParam = GetParameter(parameters, 0, 1) - 1;
                    int minCol = _leftRightMarginEnabled ? _leftMargin : 0;
                    int maxCol = _leftRightMarginEnabled ? _rightMargin : _columns - 1;
                    _cursorColumn = Math.Clamp(colParam, minCol, maxCol);
                    break;
                }
            case 'H':
            case 'f':
                SetCursorPosition(GetParameter(parameters, 0, 1), GetParameter(parameters, 1, 1));
                break;
            case 'I':
                MoveToNextTabStop(GetParameter(parameters, 0, 1));
                break;
            case 'J':
                ClearDisplay(GetParameter(parameters, 0, 0), isPrivate);
                break;
            case 'K':
                ClearLine(GetParameter(parameters, 0, 0), isPrivate);
                break;
            case 'L':
                InsertLines(GetParameter(parameters, 0, 1));
                break;
            case 'M':
                DeleteLines(GetParameter(parameters, 0, 1));
                break;
            case 'P':
                DeleteCharacters(GetParameter(parameters, 0, 1));
                break;
            case 'S':
                ScrollUpRegion(GetParameter(parameters, 0, 1), _scrollTop, _scrollBottom);
                break;
            case 'T':
                ScrollDownRegion(GetParameter(parameters, 0, 1), _scrollTop, _scrollBottom);
                break;
            case 'X':
                EraseCharacters(GetParameter(parameters, 0, 1));
                break;
            case 'Z':
                MoveToPreviousTabStop(GetParameter(parameters, 0, 1));
                break;
            case 'a':
                {
                    int rightLimit = _leftRightMarginEnabled ? _rightMargin : _columns - 1;
                    _cursorColumn = Math.Min(
                        rightLimit,
                        _cursorColumn + GetParameter(parameters, 0, 1));
                    break;
                }
            case '`':
                {
                    int colParam = GetParameter(parameters, 0, 1) - 1;
                    int minCol = _leftRightMarginEnabled ? _leftMargin : 0;
                    int maxCol = _leftRightMarginEnabled ? _rightMargin : _columns - 1;
                    _cursorColumn = Math.Clamp(colParam, minCol, maxCol);
                    break;
                }
            case 'b':
                RepeatLastPrintedCluster(GetParameter(parameters, 0, 1));
                break;
            case 'd':
                SetCursorRow(GetParameter(parameters, 0, 1));
                break;
            case 'e':
                _cursorRow = Math.Min(
                    GetBottomRowLimit(),
                    _cursorRow + GetParameter(parameters, 0, 1));
                break;
            case 'c':
                DispatchDeviceAttributes(isPrivate, isSecondary);
                break;
            case 'g':
                ClearTabStops(GetParameter(parameters, 0, 0));
                break;
            case 'i':
                // Media Copy (printing, e.g. CSI 5i / CSI 4i / CSI ?5i). No printer is attached,
                // so the sequence is explicitly consumed without side effects rather than printed.
                break;
            case 'h':
            case 'l':
                if (isPrivate)
                {
                    SetPrivateMode(parameters, command.Final == 'h');
                }
                else
                {
                    SetMode(parameters, command.Final == 'h');
                }

                break;
            case 'm':
                if (isSecondary && GetParameter(parameters, 0, -1) == 4)
                {
                    _modifyOtherKeys = GetParameter(parameters, 1, 0);
                }
                else if (!isSecondary)
                {
                    ApplySgr(SgrInterpreter.Parse(paramText));
                }

                break;
            case 'n':
                DispatchDeviceStatusReport(parameters, isPrivate);
                break;
            case 'p':
                if (intermediate == "!")
                {
                    SoftResetTerminal();
                }
                else if (intermediate == "$" && isPrivate)
                {
                    ReportPrivateModeState(GetParameter(parameters, 0, 0));
                }

                break;
            case 'q':
                if (intermediate == " ")
                {
                    SetCursorStyle(GetParameter(parameters, 0, 0));
                }
                else if (intermediate == "\"")
                {
                    SetCharacterProtection(GetParameter(parameters, 0, 0));
                }
                else if (isSecondary && GetParameter(parameters, 0, 0) == 0)
                {
                    EmitInputSequence("\u001bP>|ConPtyTerminal 1.0\u001b\\");
                }

                break;
            case 'r':
                if (!isPrivate)
                {
                    SetScrollRegion(parameters);
                }
                else
                {
                    RestorePrivateModes(parameters);
                }

                break;
            case 's':
                if (!isPrivate)
                {
                    if (_leftRightMarginEnabled)
                    {
                        SetLeftRightMargins(parameters);
                    }
                    else
                    {
                        SaveCursorState();
                    }
                }
                else
                {
                    SavePrivateModes(parameters);
                }

                break;
            case 't':
                DispatchWindowOperation(GetParameter(parameters, 0, 0), GetParameter(parameters, 1, 0));
                break;
            case 'u':
                if (isSecondary)
                {
                    KittyPushFlags(GetParameter(parameters, 0, 0));
                }
                else if (isPrivate)
                {
                    KittyQueryFlags();
                }
                else if (command.RawParameters.Length > 0 && command.RawParameters[0] == '<')
                {
                    KittyPopFlags(GetParameter(
                        CsiDecoder.ParseParameterList(command.RawParameters[1..]),
                        0,
                        1));
                }
                else if (command.RawParameters.Length > 0 && command.RawParameters[0] == '=')
                {
                    int?[] modeParameters = CsiDecoder.ParseParameterList(command.RawParameters[1..]);
                    KittySetFlags(
                        GetParameter(modeParameters, 0, 0),
                        GetParameter(modeParameters, 1, 1));
                }
                else
                {
                    RestoreCursorState();
                }

                break;
            case '}':
                if (intermediate == "'")
                {
                    InsertColumns(GetParameter(parameters, 0, 1));
                }
                else
                {
                    _unknownCsiSequenceCount++;
                }

                break;
            case '~':
                if (intermediate == "'")
                {
                    DeleteColumns(GetParameter(parameters, 0, 1));
                }
                else
                {
                    _unknownCsiSequenceCount++;
                }

                break;
            default:
                _unknownCsiSequenceCount++;
                break;
        }
    }

    private void SaveCursorState()
    {
        _savedCursorRow = _cursorRow;
        _savedCursorColumn = _cursorColumn;
        _savedWrapPending = _wrapPending;
        _savedStyle = _currentStyle;
        _savedGlLevel = _glLevel;
        _savedG0CharacterSet = _g0CharacterSet;
        _savedG1CharacterSet = _g1CharacterSet;
        _savedG2CharacterSet = _g2CharacterSet;
        _savedG3CharacterSet = _g3CharacterSet;
        _savedInsertMode = _insertMode;
        _savedOriginMode = _originMode;
        _savedAutoWrapEnabled = _autoWrapEnabled;
        _savedHyperlink = _currentHyperlink;
    }

    private void RestoreCursorState()
    {
        _cursorRow = Math.Clamp(_savedCursorRow, 0, _rows - 1);
        _cursorColumn = Math.Clamp(_savedCursorColumn, 0, _columns - 1);
        _wrapPending = _savedWrapPending && _autoWrapEnabled;
        _currentStyle = _savedStyle;
        _glLevel = _savedGlLevel;
        _g0CharacterSet = _savedG0CharacterSet;
        _g1CharacterSet = _savedG1CharacterSet;
        _g2CharacterSet = _savedG2CharacterSet;
        _g3CharacterSet = _savedG3CharacterSet;
        _insertMode = _savedInsertMode;
        _originMode = _savedOriginMode;
        _autoWrapEnabled = _savedAutoWrapEnabled;
        _currentHyperlink = _savedHyperlink;
    }

    private void ReverseIndex()
    {
        if (_cursorRow == _scrollTop)
        {
            ScrollDownRegion(1, _scrollTop, _scrollBottom);
            return;
        }

        _cursorRow = Math.Max(0, _cursorRow - 1);
    }

    // DA1 reports VT220 (62) advertising 132-column (1), Sixel (4) and ANSI color (22). Sixel used
    // to be left out because the inbox ConPTY dropped it; the bundled ConPTY passes it through
    // (measured), and it is also the one that forwards DA1 to us — under the inbox one conhost
    // answers DA1 itself and this reply is never seen. Programs that probe DA1 for '4' (chafa, lsix,
    // yazi…) only choose Sixel when it is here.
    private void DispatchDeviceAttributes(bool isPrivate, bool isSecondary)
    {
        if (isSecondary)
        {
            EmitInputSequence("\u001b[>0;10;1c");
            return;
        }

        if (isPrivate)
        {
            EmitInputSequence("\u001b[?62;1;4;22c");
            return;
        }

        EmitInputSequence("\u001b[?62;1;4;22c");
    }

    private void DispatchDeviceStatusReport(int?[] parameters, bool isPrivate)
    {
        int report = GetParameter(parameters, 0, 0);
        switch (report)
        {
            case 5:
                EmitInputSequence(isPrivate ? "\u001b[?0n" : "\u001b[0n");
                break;
            case 6:
                string prefix = isPrivate ? "?" : string.Empty;
                EmitInputSequence($"\u001b[{prefix}{_cursorRow + 1};{_cursorColumn + 1}R");
                break;
            case 15 when !isPrivate:
                // The terminal has no printer attached. DSR 15 reports the printer as not ready.
                EmitInputSequence("\u001b[?13n");
                break;
            case 25 when !isPrivate:
                // User-defined keys are not implemented and therefore reported as unlocked.
                EmitInputSequence("\u001b[?21n");
                break;
            case 26 when !isPrivate:
                // Report a usable North American keyboard with no parity or data problems.
                EmitInputSequence("\u001b[?27;1;0;0n");
                break;
        }
    }

    private void EmitInputSequence(string text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            InputSequenceGenerated?.Invoke(this, text);
        }
    }

    private TerminalMouseEncoding ResolveMouseEncoding()
    {
        if (_useSgrMouseEncoding)
        {
            return TerminalMouseEncoding.Sgr;
        }

        if (_useUrxvtMouseEncoding)
        {
            return TerminalMouseEncoding.Urxvt;
        }

        if (_useUtf8MouseEncoding)
        {
            return TerminalMouseEncoding.Utf8;
        }

        return TerminalMouseEncoding.Default;
    }

    private void SetPrivateMode(int?[] parameters, bool enabled)
    {
        foreach (int? parameter in parameters)
        {
            switch (parameter)
            {
                case 1:
                    _applicationCursorKeys = enabled;
                    break;
                case 5:
                    _screenReverse = enabled;
                    InvalidateScreenRenderCache();
                    break;
                case 6:
                    if (_originMode != enabled)
                    {
                        _originMode = enabled;
                        MoveCursorHome();
                    }
                    break;
                case 7:
                    _autoWrapEnabled = enabled;
                    if (!_autoWrapEnabled)
                    {
                        ClearWrapPending();
                    }

                    break;
                case 25:
                    _cursorVisible = enabled;
                    break;
                case 1007:
                    _alternateScrollEnabled = enabled;
                    break;
                case 12:
                    _cursorBlinkEnabled = enabled;
                    break;
                case 47:
                case 1047:
                    if (enabled)
                    {
                        AbandonSyntheticAlternateScreen();
                        EnterAlternateScreen();
                    }
                    else
                    {
                        ExitAlternateScreen();
                    }

                    break;
                case 1048:
                    if (enabled)
                    {
                        SaveCursorState();
                    }
                    else
                    {
                        RestoreCursorState();
                    }

                    break;
                case 1049:
                    if (enabled)
                    {
                        AbandonSyntheticAlternateScreen();
                        SaveCursorState();
                        EnterAlternateScreen();
                    }
                    else
                    {
                        ExitAlternateScreen();
                        RestoreCursorState();
                    }

                    break;
                case 9:
                    if (enabled) _mouseTrackingMode = TerminalMouseTrackingMode.X10;
                    else if (_mouseTrackingMode == TerminalMouseTrackingMode.X10) _mouseTrackingMode = TerminalMouseTrackingMode.Off;
                    break;
                case 1000:
                    if (enabled) _mouseTrackingMode = TerminalMouseTrackingMode.Normal;
                    else if (_mouseTrackingMode == TerminalMouseTrackingMode.Normal) _mouseTrackingMode = TerminalMouseTrackingMode.Off;
                    break;
                case 1002:
                    if (enabled) _mouseTrackingMode = TerminalMouseTrackingMode.ButtonEvent;
                    else if (_mouseTrackingMode == TerminalMouseTrackingMode.ButtonEvent) _mouseTrackingMode = TerminalMouseTrackingMode.Off;
                    break;
                case 1003:
                    if (enabled) _mouseTrackingMode = TerminalMouseTrackingMode.AnyEvent;
                    else _mouseTrackingMode = TerminalMouseTrackingMode.Off;
                    break;
                case 1004:
                    _focusReportingEnabled = enabled;
                    break;
                case 1005:
                    _useUtf8MouseEncoding = enabled;
                    break;
                case 1006:
                    _useSgrMouseEncoding = enabled;
                    break;
                case 1015:
                    _useUrxvtMouseEncoding = enabled;
                    break;
                case 1016:
                    _mousePixelMode = enabled;
                    if (enabled)
                    {
                        _useSgrMouseEncoding = true;
                    }
                    break;
                case 66:
                    _applicationKeypad = enabled;
                    break;
                case 2004:
                    _bracketedPasteEnabled = enabled;
                    break;
                case 2026:
                    if (_synchronizedUpdateActive && !enabled)
                    {
                        _synchronizedUpdateEndedDuringProcess = true;
                    }

                    _synchronizedUpdateActive = enabled;
                    break;
                case 3:
                    SetDecColm(enabled);
                    break;
                case 69:
                    _leftRightMarginEnabled = enabled;
                    if (!enabled)
                    {
                        _leftMargin = 0;
                        _rightMargin = _columns - 1;
                    }

                    break;
                case 8:
                    _autoRepeatKeys = enabled;
                    break;
                case 45:
                    _reverseWraparound = enabled;
                    break;
                case 1034:
                    _eightBitInput = enabled;
                    break;
                case 1036:
                case 1039:
                    _altSendsEscape = enabled;
                    break;
            }
        }
    }

    private void SetMode(int?[] parameters, bool enabled)
    {
        foreach (int? parameter in parameters)
        {
            switch (parameter)
            {
                case 4:
                    _insertMode = enabled;
                    break;
                case 20:
                    _lineFeedNewlineMode = enabled;
                    break;
            }
        }
    }

    private void SetCursorStyle(int parameter)
    {
        switch (parameter)
        {
            case 0:
            case 1:
                _cursorShape = TerminalCursorShape.Block;
                _cursorBlinkEnabled = true;
                break;
            case 2:
                _cursorShape = TerminalCursorShape.Block;
                _cursorBlinkEnabled = false;
                break;
            case 3:
                _cursorShape = TerminalCursorShape.Underline;
                _cursorBlinkEnabled = true;
                break;
            case 4:
                _cursorShape = TerminalCursorShape.Underline;
                _cursorBlinkEnabled = false;
                break;
            case 5:
                _cursorShape = TerminalCursorShape.Bar;
                _cursorBlinkEnabled = true;
                break;
            case 6:
                _cursorShape = TerminalCursorShape.Bar;
                _cursorBlinkEnabled = false;
                break;
        }
    }

    // Inverse of SetCursorStyle: maps the current shape + blink state back to a DECSCUSR Ps value.
    private int GetCursorStyleParameter()
    {
        return _cursorShape switch
        {
            TerminalCursorShape.Underline => _cursorBlinkEnabled ? 3 : 4,
            TerminalCursorShape.Bar => _cursorBlinkEnabled ? 5 : 6,
            _ => _cursorBlinkEnabled ? 1 : 2
        };
    }

    private void ReportPrivateModeState(int mode)
    {
        int state = mode switch
        {
            1 => _applicationCursorKeys ? 1 : 2,
            3 => _columns == 132 ? 1 : 2,
            5 => _screenReverse ? 1 : 2,
            6 => _originMode ? 1 : 2,
            7 => _autoWrapEnabled ? 1 : 2,
            12 => _cursorBlinkEnabled ? 1 : 2,
            25 => _cursorVisible ? 1 : 2,
            47 or 1047 => _primaryScreenBackup is not null && !_syntheticAlternateScreenActive ? 1 : 2,
            66 => _applicationKeypad ? 1 : 2,
            1000 => _mouseTrackingMode == TerminalMouseTrackingMode.Normal ? 1 : 2,
            9 => _mouseTrackingMode == TerminalMouseTrackingMode.X10 ? 1 : 2,
            1002 => _mouseTrackingMode == TerminalMouseTrackingMode.ButtonEvent ? 1 : 2,
            1003 => _mouseTrackingMode == TerminalMouseTrackingMode.AnyEvent ? 1 : 2,
            1004 => _focusReportingEnabled ? 1 : 2,
            1005 => _useUtf8MouseEncoding ? 1 : 2,
            1006 => _useSgrMouseEncoding ? 1 : 2,
            1007 => _alternateScrollEnabled ? 1 : 2,
            1015 => _useUrxvtMouseEncoding ? 1 : 2,
            1016 => _mousePixelMode ? 1 : 2,
            1049 => _primaryScreenBackup is not null && !_syntheticAlternateScreenActive ? 1 : 2,
            2004 => _bracketedPasteEnabled ? 1 : 2,
            2026 => _synchronizedUpdateActive ? 1 : 2,
            69 => _leftRightMarginEnabled ? 1 : 2,
            8 => _autoRepeatKeys ? 1 : 2,
            45 => _reverseWraparound ? 1 : 2,
            1034 => _eightBitInput ? 1 : 2,
            1036 or 1039 => _altSendsEscape ? 1 : 2,
            _ => 0
        };
        EmitInputSequence($"[?{mode};{state}$y");
    }

    /// <summary>
    /// The view's pixel geometry for the XTWINOPS reports that need it (CSI 13/14/15/16 t). Without
    /// a provider, or when it returns null, those queries go unanswered as before.
    /// </summary>
    internal Func<TerminalPixelMetrics?>? PixelMetricsProvider { get; set; }

    private void DispatchWindowOperation(int operation, int selector = 0)
    {
        if (operation is >= 13 and <= 16)
        {
            ReportPixelGeometry(operation, selector);
            return;
        }

        switch (operation)
        {
            case 19:
                EmitInputSequence($"\u001b[9;{_rows};{_columns}t");
                break;
            case 18:
                EmitInputSequence($"[8;{_rows};{_columns}t");
                break;
            case 20:
                EmitInputSequence($"]L{_iconTitle}\\");
                break;
            case 21:
                EmitInputSequence($"]l{_windowTitle}\\");
                break;
            case 22:
                PushWindowTitle();
                break;
            case 23:
                PopWindowTitle();
                break;
        }
    }

    // XTWINOPS 13/14/15/16: window position, text-area (or window) size, screen size and cell size,
    // all in device pixels. Image tools (wezterm imgcat, chafa) ask for 14 or 16 to size their output.
    private void ReportPixelGeometry(int operation, int selector)
    {
        if (PixelMetricsProvider?.Invoke() is not { } metrics)
        {
            return;
        }

        string report = operation switch
        {
            13 => selector == 2
                ? $"3;{metrics.TextAreaLeft};{metrics.TextAreaTop}"
                : $"3;{metrics.WindowLeft};{metrics.WindowTop}",
            14 => selector == 2
                ? $"4;{metrics.WindowHeight};{metrics.WindowWidth}"
                : $"4;{Round(metrics.CellHeight * _rows)};{Round(metrics.CellWidth * _columns)}",
            15 => $"5;{metrics.ScreenHeight};{metrics.ScreenWidth}",
            _ => $"6;{Round(metrics.CellHeight)};{Round(metrics.CellWidth)}"
        };
        EmitInputSequence($"\u001b[{report}t");

        static int Round(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private const int MaxWindowTitleStackDepth = 128;

    // XTWINOPS CSI 22 t: push the current window title. The icon/window sub-selector (Ps2) is
    // ignored because only a single window title is tracked. A depth cap guards against a runaway
    // program pushing without ever popping.
    private void PushWindowTitle()
    {
        if (_windowTitleStack.Count >= MaxWindowTitleStackDepth)
        {
            return;
        }

        _windowTitleStack.Push(_windowTitle);
    }

    // XTWINOPS CSI 23 t: restore the most recently pushed window title. A pop with an empty stack
    // is a no-op, matching xterm.
    private void PopWindowTitle()
    {
        if (_windowTitleStack.Count == 0)
        {
            return;
        }

        string previousTitle = _windowTitle;
        _windowTitle = _windowTitleStack.Pop();
        UpdateSyntheticAlternateScreenFromTitle(previousTitle, _windowTitle);
    }

    private void SoftResetTerminal()
    {
        _currentStyle = TerminalStyle.Default;
        _cursorVisible = true;
        _cursorBlinkEnabled = true;
        _cursorShape = TerminalCursorShape.Block;
        _applicationCursorKeys = false;
        _applicationKeypad = false;
        _insertMode = false;
        _originMode = false;
        _autoWrapEnabled = true;
        _alternateScrollEnabled = false;
        _bracketedPasteEnabled = false;
        _focusReportingEnabled = false;
        _modifyOtherKeys = 0;
        _glLevel = 0;
        _singleShift = -1;
        _lineFeedNewlineMode = false;
        _useUtf8MouseEncoding = false;
        _useSgrMouseEncoding = false;
        _useUrxvtMouseEncoding = false;
        _mousePixelMode = false;
        _screenReverse = false;
        _mouseTrackingMode = TerminalMouseTrackingMode.Off;
        _synchronizedUpdateActive = false;
        _leftRightMarginEnabled = false;
        _pendingSyntheticAlternateScreenBackup = null;
        _screenStore.ClearPendingPrimaryScreen();
        _g0CharacterSet = TerminalCharacterSet.Ascii;
        _g1CharacterSet = TerminalCharacterSet.Ascii;
        _g2CharacterSet = TerminalCharacterSet.Ascii;
        _g3CharacterSet = TerminalCharacterSet.Ascii;
        _currentHyperlink = null;
        _kittyKeyboardFlags = 0;
        _kittyKeyboardStack.Clear();
        _savedPrivateModes.Clear();
        ResetMargins();
        InvalidateScreenRenderCache();
    }

    private void KittyPushFlags(int flags)
    {
        _kittyKeyboardStack.Push(_kittyKeyboardFlags);
        _kittyKeyboardFlags = flags & 0x1F;
    }

    private void KittyPopFlags(int count)
    {
        int popCount = Math.Max(1, count);
        for (int i = 0; i < popCount; i++)
        {
            if (_kittyKeyboardStack.Count > 0)
            {
                _kittyKeyboardFlags = _kittyKeyboardStack.Pop();
            }
            else
            {
                _kittyKeyboardFlags = 0;
            }
        }
    }

    private void KittySetFlags(int flags, int mode)
    {
        int masked = flags & 0x1F;
        _kittyKeyboardFlags = mode switch
        {
            1 => masked,
            2 => _kittyKeyboardFlags | masked,
            3 => _kittyKeyboardFlags & ~masked,
            _ => masked
        };
    }

    private void KittyQueryFlags()
    {
        EmitInputSequence($"[?{_kittyKeyboardFlags}u");
    }

    private bool GetPrivateModeEnabled(int mode)
    {
        return mode switch
        {
            1 => _applicationCursorKeys,
            3 => _columns == 132,
            5 => _screenReverse,
            6 => _originMode,
            7 => _autoWrapEnabled,
            12 => _cursorBlinkEnabled,
            25 => _cursorVisible,
            47 or 1047 => _primaryScreenBackup is not null && !_syntheticAlternateScreenActive,
            66 => _applicationKeypad,
            1000 => _mouseTrackingMode == TerminalMouseTrackingMode.Normal,
            1002 => _mouseTrackingMode == TerminalMouseTrackingMode.ButtonEvent,
            1003 => _mouseTrackingMode == TerminalMouseTrackingMode.AnyEvent,
            1004 => _focusReportingEnabled,
            1005 => _useUtf8MouseEncoding,
            1006 => _useSgrMouseEncoding,
            1007 => _alternateScrollEnabled,
            1015 => _useUrxvtMouseEncoding,
            1016 => _mousePixelMode,
            1048 or 1049 => _primaryScreenBackup is not null && !_syntheticAlternateScreenActive,
            2004 => _bracketedPasteEnabled,
            2026 => _synchronizedUpdateActive,
            69 => _leftRightMarginEnabled,
            8 => _autoRepeatKeys,
            45 => _reverseWraparound,
            1034 => _eightBitInput,
            1036 or 1039 => _altSendsEscape,
            _ => false
        };
    }

    private void SavePrivateModes(int?[] parameters)
    {
        foreach (int? parameter in parameters)
        {
            // Modes 47/1047/1048/1049 involve alternate-screen transitions that carry buffer
            // contents and cursor state — they cannot be round-tripped through a simple bool,
            // so they are intentionally excluded from generic save/restore.
            if (parameter.HasValue && parameter.Value is not (47 or 1047 or 1048 or 1049))
            {
                _savedPrivateModes[parameter.Value] = GetPrivateModeEnabled(parameter.Value);
            }
        }
    }

    private void RestorePrivateModes(int?[] parameters)
    {
        foreach (int? parameter in parameters)
        {
            if (parameter.HasValue && parameter.Value is not (47 or 1047 or 1048 or 1049) &&
                _savedPrivateModes.TryGetValue(parameter.Value, out bool saved))
            {
                SetPrivateMode([parameter.Value], saved);
            }
        }
    }

    private void EnterAlternateScreen()
    {
        if (_primaryScreenBackup is not null)
        {
            return;
        }

        _pendingSyntheticAlternateScreenBackup = null;
        // A real alternate screen restores the screen as it is now, after the clear, so whatever an
        // earlier erase-all moved into the scrollback keeps its place there.
        _clearedScreenScrollbackAppended = 0;
        _syntheticAlternateScreenActive = false;
        _primaryScreenBackup = CaptureScreenState();
        _screenStore.EnterAlternateScreen(_rows, _columns);
        _cursorRow = 0;
        _cursorColumn = 0;
        _wrapPending = false;
        _savedCursorRow = 0;
        _savedCursorColumn = 0;
        _savedWrapPending = false;
        _currentStyle = TerminalStyle.Default;
        _savedStyle = TerminalStyle.Default;
        _currentHyperlink = null;
        _savedHyperlink = null;
        _modifyOtherKeys = 0;
        ResetMargins();
    }

    private void ExitAlternateScreen()
    {
        if (_primaryScreenBackup is null)
        {
            return;
        }

        int targetRows = _rows;
        int targetColumns = _columns;
        ScreenState backup = _primaryScreenBackup;

        _screenStore.ExitAlternateScreen();
        _tabStops = (bool[])backup.TabStops.Clone();
        _rows = backup.Rows;
        _columns = backup.Columns;
        _cursorRow = backup.CursorRow;
        _cursorColumn = backup.CursorColumn;
        _wrapPending = backup.WrapPending && _autoWrapEnabled;
        _savedCursorRow = backup.SavedCursorRow;
        _savedCursorColumn = backup.SavedCursorColumn;
        _savedWrapPending = backup.SavedWrapPending && _autoWrapEnabled;
        _scrollTop = backup.ScrollTop;
        _scrollBottom = backup.ScrollBottom;
        _currentStyle = backup.Style;
        _savedStyle = backup.SavedStyle;
        _currentHyperlink = backup.CurrentHyperlink;
        _savedHyperlink = backup.SavedHyperlink;
        _modifyOtherKeys = backup.ModifyOtherKeys;
        _kittyKeyboardFlags = backup.KittyKeyboardFlags;
        _kittyKeyboardStack.Clear();
        for (int i = backup.KittyStack.Count - 1; i >= 0; i--)
        {
            _kittyKeyboardStack.Push(backup.KittyStack[i]);
        }
        _primaryScreenBackup = null;

        if (_rows != targetRows || _columns != targetColumns)
        {
            Resize((short)targetColumns, (short)targetRows);
        }

        InvalidateScreenRenderCache();
        _syntheticAlternateScreenActive = false;
        RaiseAlternateScreenExited();
    }

    private void CaptureSyntheticAlternateScreenCandidate()
    {
        _clearedScreenScrollbackAppended = 0;
        _clearedScreenScrollbackCount = 0;
        if (_primaryScreenBackup is not null)
        {
            return;
        }

        _pendingSyntheticAlternateScreenBackup = CaptureScreenState();
        _screenStore.CapturePendingPrimaryScreen();
    }

    /// <summary>
    /// Moves what the screen is showing into the scrollback, just before an erase-all blanks it.
    /// </summary>
    /// <remarks>
    /// ESC[2J is what pwsh's Ctrl+L arrives as — ConPTY passes the bare sequence through — and
    /// erasing the rows in place is how history went missing: lines that had not yet scrolled off
    /// the screen existed nowhere else, so a clear on a screen that had never overflowed threw
    /// everything away, while one with a scrollback appeared to keep it. Windows Terminal answers
    /// the same sequence by scrolling the viewport away rather than blanking it, which is the
    /// behaviour this restores: the screen empties and its contents stay reachable above.
    /// Discarding the scrollback is ESC[3J's job alone. Trailing blank rows are left behind so the
    /// history does not gain a gap to scroll past, and the alternate screen never contributes —
    /// a full-screen program redrawing itself is not history.
    /// </remarks>
    private void ScrollClearedScreenIntoScrollback()
    {
        if (_primaryScreenBackup is not null)
        {
            return;
        }

        int lastContentRow = FindLastContentRow(_screen);
        if (lastContentRow < 0)
        {
            return;
        }

        int previousScrollbackCount = _scrollback.Count;
        int appendedCount = _screenStore.AppendScreenToScrollback(lastContentRow + 1);
        if (appendedCount <= 0)
        {
            return;
        }

        UpdateAppendedScrollbackRenderCache(previousScrollbackCount, appendedCount);
        _renderCacheDirty = true;
        _clearedScreenScrollbackAppended = appendedCount;
        _clearedScreenScrollbackCount = _scrollback.Count;
    }

    /// <summary>
    /// Takes the rows back out when that same erase-all turns out to have been a program entering
    /// a synthetic alternate screen: leaving it restores the very screen they were copied from, so
    /// without this the shell's last screenful would also sit in the scrollback directly above it,
    /// shown twice. Only an untouched append is taken back — if anything has reached the scrollback
    /// since, the rows are left where they are.
    /// </summary>
    private void TakeBackClearedScreenScrollback()
    {
        int appendedCount = _clearedScreenScrollbackAppended;
        _clearedScreenScrollbackAppended = 0;
        if (appendedCount <= 0 || _scrollback.Count != _clearedScreenScrollbackCount)
        {
            return;
        }

        _screenStore.RemoveScrollbackTail(appendedCount);
        int cachedRemoveCount = Math.Min(appendedCount, _scrollbackRenderCache.Count);
        _scrollbackRenderCache.RemoveRange(
            _scrollbackRenderCache.Count - cachedRemoveCount,
            cachedRemoveCount);
        _renderCacheDirty = true;
        _scrollbackCombinedCacheDirty = true;
    }

    private ScreenState CaptureScreenState()
    {
        return new ScreenState(
            (bool[])_tabStops.Clone(),
            _rows,
            _columns,
            _cursorRow,
            _cursorColumn,
            _wrapPending,
            _savedCursorRow,
            _savedCursorColumn,
            _savedWrapPending,
            _scrollTop,
            _scrollBottom,
            _currentStyle,
            _savedStyle,
            _currentHyperlink,
            _savedHyperlink,
            _modifyOtherKeys,
            _kittyKeyboardFlags,
            [.. _kittyKeyboardStack]);
    }

    private void UpdateSyntheticAlternateScreenFromTitle(string previousTitle, string nextTitle)
    {
        bool nextTitleIsClaude = IsClaudeSyntheticAlternateScreenTitle(nextTitle);
        if (_syntheticAlternateScreenActive)
        {
            // Claude Code renames the window as it works - "◐ Check git status", "◑ Check git
            // status", "✳ Check git status" - cycling the spinner glyph, so a title that no longer
            // looks like Claude does not mean Claude is gone. Leaving on one of those restores the
            // primary screen underneath a program that is still drawing, and every absolute
            // position it sends from then on lands on the wrong row.
            //
            // What does mean it is gone is the title returning to the shell's: Claude Code clears
            // the title (OSC 0 with no text) as it tears down, and the shell's next prompt puts
            // back the title it had before the launch - which also covers a program that was killed
            // without tearing down.
            if (nextTitle.Length == 0 ||
                string.Equals(nextTitle, _syntheticAlternateScreenEntryTitle, StringComparison.Ordinal))
            {
                ExitAlternateScreen();
            }

            return;
        }

        if (!nextTitleIsClaude)
        {
            // The clear was an ordinary one after all, so the rows it moved into the scrollback
            // stay there.
            _clearedScreenScrollbackAppended = 0;
            _pendingSyntheticAlternateScreenBackup = null;
            _screenStore.ClearPendingPrimaryScreen();
            return;
        }

        if (_primaryScreenBackup is not null)
        {
            return;
        }

        _primaryScreenBackup = _pendingSyntheticAlternateScreenBackup ?? CaptureScreenState();
        _screenStore.PromotePendingOrCapturePrimaryScreen();
        _pendingSyntheticAlternateScreenBackup = null;
        TakeBackClearedScreenScrollback();
        _syntheticAlternateScreenActive = true;
        _syntheticAlternateScreenEntryTitle = previousTitle;
        InvalidateScreenRenderCache();
    }

    /// <summary>
    /// Puts the primary screen back when a program that looked like it would draw over it asks for
    /// the real alternate screen after all, so the request is served as from the primary screen.
    /// </summary>
    /// <remarks>
    /// Claude Code sets its title before sending ?1049h. Leaving the synthetic screen standing made
    /// the real request a no-op: the cursor ?1049h saves was overwritten on ?1049l by the state
    /// captured at the title, whose saved cursor had never been set, so the cursor came back at the
    /// top-left. ConPTY asks for the cursor position right after the program exits and paints the
    /// next prompt where it is told, so the prompt landed on the top row over the old output.
    /// </remarks>
    private void AbandonSyntheticAlternateScreen()
    {
        if (_syntheticAlternateScreenActive)
        {
            ExitAlternateScreen();
        }
    }

    private static bool IsClaudeSyntheticAlternateScreenTitle(string title)
    {
        return title.Equals("claude", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("Claude Code", StringComparison.OrdinalIgnoreCase);
    }

    private void ApplySgr(SgrParam[] tokens)
    {
        if (tokens.Length == 0)
        {
            _currentStyle = TerminalStyle.Default;
            return;
        }

        for (int index = 0; index < tokens.Length; index++)
        {
            int code = tokens[index].Code;
            switch (code)
            {
                case 0:
                    _currentStyle = TerminalStyle.Default;
                    break;
                case 1:
                    _currentStyle = _currentStyle with { Bold = true };
                    break;
                case 2:
                    _currentStyle = _currentStyle with { Dim = true };
                    break;
                case 3:
                    _currentStyle = _currentStyle with { Italic = true };
                    break;
                case 4:
                    _currentStyle = _currentStyle with
                    {
                        UnderlineStyle = SgrInterpreter.ResolveUnderlineStyle(tokens[index])
                    };
                    break;
                case 5:
                case 6:
                    _currentStyle = _currentStyle with { Blink = true };
                    break;
                case 7:
                    _currentStyle = _currentStyle with { Inverse = true };
                    break;
                case 8:
                    _currentStyle = _currentStyle with { Invisible = true };
                    break;
                case 9:
                    _currentStyle = _currentStyle with { Strikethrough = true };
                    break;
                case 21:
                    _currentStyle = _currentStyle with { UnderlineStyle = UnderlineStyle.Double };
                    break;
                case 22:
                    _currentStyle = _currentStyle with { Bold = false, Dim = false };
                    break;
                case 23:
                    _currentStyle = _currentStyle with { Italic = false };
                    break;
                case 24:
                    _currentStyle = _currentStyle with { UnderlineStyle = UnderlineStyle.None };
                    break;
                case 25:
                    _currentStyle = _currentStyle with { Blink = false };
                    break;
                case 27:
                    _currentStyle = _currentStyle with { Inverse = false };
                    break;
                case 28:
                    _currentStyle = _currentStyle with { Invisible = false };
                    break;
                case 29:
                    _currentStyle = _currentStyle with { Strikethrough = false };
                    break;
                case 53:
                    _currentStyle = _currentStyle with { Overline = true };
                    break;
                case 55:
                    _currentStyle = _currentStyle with { Overline = false };
                    break;
                case 59:
                    _currentStyle = _currentStyle with { UnderlineColor = null };
                    break;
                case >= 30 and <= 37:
                    _currentStyle = _currentStyle with { Foreground = _ansiPalette[code - 30] };
                    break;
                case 39:
                    _currentStyle = _currentStyle with { Foreground = null };
                    break;
                case >= 40 and <= 47:
                    _currentStyle = _currentStyle with { Background = _ansiPalette[code - 40] };
                    break;
                case 49:
                    _currentStyle = _currentStyle with { Background = null };
                    break;
                case >= 90 and <= 97:
                    _currentStyle = _currentStyle with { Foreground = _ansiPalette[8 + (code - 90)] };
                    break;
                case >= 100 and <= 107:
                    _currentStyle = _currentStyle with { Background = _ansiPalette[8 + (code - 100)] };
                    break;
                case 38:
                case 48:
                case 58:
                    if (SgrInterpreter.TryReadExtendedColor(
                            tokens,
                            ref index,
                            _ansiPalette,
                            _defaultForeground,
                            out Color color))
                    {
                        if (code == 38)
                        {
                            _currentStyle = _currentStyle with { Foreground = color };
                        }
                        else if (code == 48)
                        {
                            _currentStyle = _currentStyle with { Background = color };
                        }
                        else
                        {
                            _currentStyle = _currentStyle with { UnderlineColor = color };
                        }
                    }

                    break;
            }
        }
    }


    private static bool[] CreateDefaultTabStops(int columns)
    {
        var tabStops = new bool[Math.Max(columns, 0)];
        for (int column = 8; column < tabStops.Length; column += 8)
        {
            tabStops[column] = true;
        }

        return tabStops;
    }

    private int FindNextTabStop(int currentColumn)
    {
        for (int column = Math.Clamp(currentColumn + 1, 0, _columns - 1); column < _columns; column++)
        {
            if (_tabStops[column])
            {
                return column;
            }
        }

        return _columns - 1;
    }

    private int FindPreviousTabStop(int currentColumn)
    {
        for (int column = Math.Clamp(currentColumn - 1, 0, _columns - 1); column >= 0; column--)
        {
            if (_tabStops[column])
            {
                return column;
            }
        }

        return 0;
    }

    private void MoveToNextTabStop(int count)
    {
        int stopCount = Math.Max(count, 1);
        for (int index = 0; index < stopCount; index++)
        {
            _cursorColumn = FindNextTabStop(_cursorColumn);
        }
    }

    private void MoveToPreviousTabStop(int count)
    {
        int stopCount = Math.Max(count, 1);
        for (int index = 0; index < stopCount; index++)
        {
            _cursorColumn = FindPreviousTabStop(_cursorColumn);
        }
    }

    private void SetTabStopAtCursor()
    {
        if (_cursorColumn >= 0 && _cursorColumn < _tabStops.Length)
        {
            _tabStops[_cursorColumn] = true;
        }
    }

    private void ClearTabStops(int mode)
    {
        switch (mode)
        {
            case 0:
                if (_cursorColumn >= 0 && _cursorColumn < _tabStops.Length)
                {
                    _tabStops[_cursorColumn] = false;
                }

                break;
            case 2:
                Array.Fill(_tabStops, false);
                break;
            case 3:
                Array.Fill(_tabStops, false);
                break;
        }
    }

    private void SetScrollRegion(int?[] parameters)
    {
        int top = Math.Clamp(GetParameter(parameters, 0, 1) - 1, 0, _rows - 1);
        int bottom = Math.Clamp(GetParameter(parameters, 1, _rows) - 1, 0, _rows - 1);
        if (bottom <= top)
        {
            ResetMargins();
        }
        else
        {
            _scrollTop = top;
            _scrollBottom = bottom;
        }

        MoveCursorHome();
    }

    private void SetDecColm(bool enable132)
    {
        int targetColumns = enable132 ? 132 : 80;
        _columns = Math.Max(targetColumns, MinColumns);
        _historyReflowPending = _historyReflowPending || _scrollback.Count > 0;
        _screenStore.ReplaceScreen(TerminalReflowCalculator.ResizeScreenBuffer(
            _screen,
            _rows,
            _screen[0].Cells.Length,
            _rows,
            _columns,
            preserveBottomRows: false));
        _tabStops = CreateDefaultTabStops(_columns);
        _cursorRow = 0;
        _cursorColumn = 0;
        _wrapPending = false;
        ResetMargins();
        for (int row = 0; row < _rows; row++)
        {
            ClearEntireLine(row);
        }

        ResetScreenRenderCache();
    }

    private void SetLeftRightMargins(int?[] parameters)
    {
        int left = Math.Clamp(GetParameter(parameters, 0, 1) - 1, 0, _columns - 1);
        int right = Math.Clamp(GetParameter(parameters, 1, _columns) - 1, 0, _columns - 1);
        if (right <= left)
        {
            _leftMargin = 0;
            _rightMargin = _columns - 1;
        }
        else
        {
            _leftMargin = left;
            _rightMargin = right;
        }

        MoveCursorHome();
    }

    private void InsertLines(int count)
    {
        _screenStore.InsertLines(
            _cursorRow,
            _scrollTop,
            _scrollBottom,
            count,
            _columns,
            _currentStyle);
    }

    private void DeleteLines(int count)
    {
        _screenStore.DeleteLines(
            _cursorRow,
            _scrollTop,
            _scrollBottom,
            count,
            _columns,
            _currentStyle);
    }

    private void InsertCharacters(int count)
    {
        int rightLimit = _leftRightMarginEnabled ? _rightMargin + 1 : _columns;
        _screenStore.InsertCharacters(_cursorRow, _cursorColumn, rightLimit, count, _currentStyle);
    }

    private void ScrollLeft(int count)
    {
        _screenStore.ScrollLeft(
            GetTopRowLimit(),
            GetBottomRowLimit(),
            _leftRightMarginEnabled ? _leftMargin : 0,
            _leftRightMarginEnabled ? _rightMargin + 1 : _columns,
            count,
            _currentStyle);
    }

    private void ScrollRight(int count)
    {
        _screenStore.ScrollRight(
            GetTopRowLimit(),
            GetBottomRowLimit(),
            _leftRightMarginEnabled ? _leftMargin : 0,
            _leftRightMarginEnabled ? _rightMargin + 1 : _columns,
            count,
            _currentStyle);
    }

    private void InsertColumns(int count)
    {
        _screenStore.InsertColumns(
            GetTopRowLimit(),
            GetBottomRowLimit(),
            _leftRightMarginEnabled ? _leftMargin : 0,
            _leftRightMarginEnabled ? _rightMargin + 1 : _columns,
            count,
            _currentStyle);
    }

    private void DeleteColumns(int count)
    {
        _screenStore.DeleteColumns(
            GetTopRowLimit(),
            GetBottomRowLimit(),
            _leftRightMarginEnabled ? _leftMargin : 0,
            _leftRightMarginEnabled ? _rightMargin + 1 : _columns,
            count,
            _currentStyle);
    }

    private void DeleteCharacters(int count)
    {
        int rightLimit = _leftRightMarginEnabled ? _rightMargin + 1 : _columns;
        _screenStore.DeleteCharacters(_cursorRow, _cursorColumn, rightLimit, count, _currentStyle);
    }

    private void EraseCharacters(int count)
    {
        _screenStore.EraseCharacters(_cursorRow, _cursorColumn, count, _columns, _currentStyle);
    }

    private void ClearDisplay(int mode, bool selective = false)
    {
        switch (mode)
        {
            case 0:
                ClearLine(0, selective);
                for (int row = _cursorRow + 1; row < _rows; row++)
                {
                    ClearEntireLine(row, selective);
                }

                if (!selective)
                {
                    // Erase-below also removes the images the erased cells carried; ESC[H ESC[J is
                    // a common full-screen clear, and leaving images behind would also keep those
                    // rows non-blank forever.
                    _screenStore.ClearImages(_cursorRow, _cursorColumn, _columns);
                    for (int row = _cursorRow + 1; row < _rows; row++)
                    {
                        _screenStore.ClearImages(row);
                    }
                }

                break;
            case 1:
                for (int row = 0; row < _cursorRow; row++)
                {
                    ClearEntireLine(row, selective);
                }

                ClearLine(1, selective);
                if (!selective)
                {
                    for (int row = 0; row < _cursorRow; row++)
                    {
                        _screenStore.ClearImages(row);
                    }

                    _screenStore.ClearImages(_cursorRow, 0, _cursorColumn + 1);
                }

                break;
            case 2:
                CaptureSyntheticAlternateScreenCandidate();
                if (!selective)
                {
                    ScrollClearedScreenIntoScrollback();
                    _cursorUnplacedSinceEraseAll = true;
                }

                for (int row = 0; row < _rows; row++)
                {
                    ClearEntireLine(row, selective);
                }

                if (!selective)
                {
                    _screenStore.ClearImages();
                }

                break;
            case 3:
                CaptureSyntheticAlternateScreenCandidate();
                ClearScrollback();
                for (int row = 0; row < _rows; row++)
                {
                    ClearEntireLine(row, selective);
                }

                if (!selective)
                {
                    _screenStore.ClearImages();
                }

                break;
        }
    }

    private void ClearLine(int mode, bool selective = false)
    {
        int rightLimit = _leftRightMarginEnabled ? _rightMargin + 1 : _columns;
        int leftLimit = _leftRightMarginEnabled ? _leftMargin : 0;
        switch (mode)
        {
            case 0:
                _screenStore.FillRange(_cursorRow, _cursorColumn, rightLimit, _columns, _currentStyle, selective: selective);
                break;
            case 1:
                _screenStore.FillRange(_cursorRow, leftLimit, _cursorColumn + 1, _columns, _currentStyle, selective: selective);
                break;
            case 2:
                _screenStore.FillRange(_cursorRow, leftLimit, rightLimit, _columns, _currentStyle, selective: selective);
                break;
        }
    }

    private void ClearEntireLine(int row, bool selective = false)
    {
        _screenStore.FillRange(row, 0, _columns, _columns, _currentStyle, clearWrapped: true, selective: selective);
    }

    private void SetCharacterProtection(int parameter)
    {
        _currentStyle = _currentStyle with { Protected = parameter == 1 };
    }

    private int GetCharacterProtectionParameter() => _currentStyle.Protected ? 1 : 0;

    private void PutText(string text, int width)
    {
        int normalizedWidth = Math.Clamp(width, 1, 2);
        if (_wrapPending)
        {
            if (_autoWrapEnabled)
            {
                _screen[_cursorRow].IsWrapped = true;
                _cursorColumn = 0;
                MoveDownAndScrollIfNeeded();
            }

            _wrapPending = false;
        }

        if (normalizedWidth == 2 && _cursorColumn == _columns - 1)
        {
            if (_autoWrapEnabled)
            {
                // 右端の 1 桁は詰め物。折り返し直しでは文字として運ばない（conhost の DoubleBytePadded）。
                _screenStore.PadRowEnd(_cursorRow, _cursorColumn, _currentStyle);
                _screen[_cursorRow].MarkWrappedWithPadding();
                _cursorColumn = 0;
                MoveDownAndScrollIfNeeded();
            }
            else
            {
                return;
            }
        }

        if (_insertMode)
        {
            InsertCharacters(normalizedWidth);
        }

        StampLineWritten(_screen[_cursorRow]);
        _screenStore.PlaceCell(
            _cursorRow,
            _cursorColumn,
            text,
            normalizedWidth,
            _columns,
            _currentStyle,
            _currentHyperlink);

        if (normalizedWidth == 2)
        {
            if (_cursorColumn + 1 >= _columns)
            {
                _cursorColumn = _columns - 1;
                _wrapPending = _autoWrapEnabled;
                _lastPrintedClusterText = text;
                _lastPrintedClusterWidth = normalizedWidth;
                return;
            }
        }

        _cursorColumn += normalizedWidth;
        if (_cursorColumn >= _columns)
        {
            _cursorColumn = _columns - 1;
            _wrapPending = _autoWrapEnabled;
        }

        _lastPrintedClusterText = text;
        _lastPrintedClusterWidth = normalizedWidth;
    }

    private void AppendCombiningRune(Rune rune)
    {
        TerminalLine targetLine = _screen[_cursorRow];
        int targetColumn = _cursorColumn > 0 ? _cursorColumn - 1 : FindLastOccupiedColumn(targetLine);

        if (targetColumn < 0)
        {
            // Cursor is at column 0 with no previous character on this line.
            // After an autowrap the base character sits at the end of the previous row.
            if (_cursorRow > 0 && _screen[_cursorRow - 1].IsWrapped)
            {
                targetLine = _screen[_cursorRow - 1];
                targetColumn = FindLastOccupiedColumn(targetLine);
            }

            if (targetColumn < 0)
            {
                return;
            }
        }

        while (targetColumn > 0 && targetLine.Cells[targetColumn].IsContinuation)
        {
            targetColumn--;
        }

        TerminalCell cell = targetLine.Cells[targetColumn];
        string clusterText = cell.Text + rune.ToString();
        int clusterWidth = TerminalWidthCalculator.EstimateGraphemeWidth(
            clusterText.AsSpan(),
            _ambiguousWidthIsWide);
        int normalizedWidth = Math.Clamp(clusterWidth, 1, 2);
        targetLine.Cells[targetColumn] = cell with
        {
            Text = clusterText,
            Width = normalizedWidth
        };
        _lastPrintedClusterText = clusterText;
        _lastPrintedClusterWidth = normalizedWidth;

        if (cell.Width == 1 && normalizedWidth == 2 && targetColumn + 1 < _columns)
        {
            // The cell being taken over may be the lead of another wide glyph; break that glyph
            // first or its continuation is left standing alone and the line grows a cell.
            TerminalScreenStore.BreakWideCellAt(targetLine, targetColumn + 2, _currentStyle);
            targetLine.Cells[targetColumn + 1] = new TerminalCell(
                string.Empty,
                cell.Style,
                cell.Hyperlink,
                IsContinuation: true,
                Width: 0);

            // A combining selector can arrive after the base character has already advanced the
            // cursor. Only move the cursor when the affected cluster is on the current line; a base
            // character at the end of a wrapped line must not move a cursor that is already on the
            // next row.
            if (ReferenceEquals(targetLine, _screen[_cursorRow]))
            {
                int nextColumn = Math.Max(_cursorColumn, targetColumn + 2);
                if (nextColumn >= _columns)
                {
                    _cursorColumn = _columns - 1;
                    _wrapPending = _autoWrapEnabled;
                }
                else
                {
                    _cursorColumn = nextColumn;
                }
            }
        }
        else if (cell.Width == 2 && normalizedWidth == 1 && targetColumn + 1 < _columns &&
            targetLine.Cells[targetColumn + 1].IsContinuation)
        {
            targetLine.Cells[targetColumn + 1] = CreateBlankCell(cell.Style);
            if (ReferenceEquals(targetLine, _screen[_cursorRow]) && _cursorColumn > targetColumn + 1)
            {
                _cursorColumn = targetColumn + 1;
                _wrapPending = false;
            }
        }
    }

    private void AppendClusterExtension(Rune rune)
    {
        if (_pendingClusterText.Length > 0)
        {
            AppendPendingClusterRune(rune);
            return;
        }

        AppendCombiningRune(rune);
    }

    private void StartPendingCluster(Rune rune)
    {
        ClearPendingCluster();
        AppendRuneToPendingCluster(rune);
        _pendingClusterJoinNext = false;
        _pendingClusterRegionalIndicatorCount = IsRegionalIndicator(rune) ? 1 : 0;
    }

    private void AppendPendingClusterRune(Rune rune)
    {
        AppendRuneToPendingCluster(rune);
        _pendingClusterJoinNext = IsZeroWidthJoiner(rune);
        _pendingClusterRegionalIndicatorCount = IsRegionalIndicator(rune)
            ? _pendingClusterRegionalIndicatorCount + 1
            : 0;
    }

    private bool ShouldAppendToPendingCluster(Rune rune)
    {
        return _pendingClusterJoinNext ||
            (IsRegionalIndicator(rune) && _pendingClusterRegionalIndicatorCount == 1);
    }

    private void FlushPendingCluster()
    {
        if (_pendingClusterText.Length == 0)
        {
            return;
        }

        // Almost every cluster is one UTF-16 unit. ASCII runs take the fast path with shared strings,
        // but everything else (Japanese, box drawing, the bullets and spinners agents draw) came
        // through here building two fresh strings per character — the largest share of a busy
        // terminal's garbage, and GC pauses stop the UI thread.
        string clusterText = _pendingClusterText.Length == 1
            ? SingleCharText(_pendingClusterText[0])
            : _pendingClusterText.ToString();
        int clusterWidth = TerminalWidthCalculator.EstimateGraphemeWidth(
            clusterText.AsSpan(),
            _ambiguousWidthIsWide);
        PutText(clusterText, clusterWidth);
        ClearPendingCluster();
    }

    /// <summary>One shared string per BMP character (cells hold text as strings; they are immutable,
    /// so sharing is safe). Filled lazily; a race only builds the same string twice.</summary>
    private static readonly string?[] SingleCharTexts = new string?[char.MaxValue + 1];

    internal static string SingleCharText(char c) => c is >= PrintableAsciiMin and <= PrintableAsciiMax
        ? PrintableAsciiStrings[c - PrintableAsciiMin]
        : SingleCharTexts[c] ??= c.ToString();

    private void AppendRuneToPendingCluster(Rune rune)
    {
        if (rune.IsBmp)
        {
            _pendingClusterText.Append((char)rune.Value);
            return;
        }

        Span<char> units = stackalloc char[2];
        int length = rune.EncodeToUtf16(units);
        _pendingClusterText.Append(units[..length]);
    }

    private void ClearPendingCluster()
    {
        _pendingClusterText.Clear();
        _pendingClusterJoinNext = false;
        _pendingClusterRegionalIndicatorCount = 0;
    }

    private bool TryExtendPreviousCluster(Rune rune)
    {
        int targetColumn = FindPreviousClusterColumn();
        if (targetColumn < 0)
        {
            return false;
        }

        TerminalLine line = _screen[_cursorRow];
        TerminalCell cell = line.Cells[targetColumn];
        if (!ShouldExtendRenderedCluster(cell.Text, rune))
        {
            return false;
        }

        string clusterText = cell.Text + rune.ToString();
        int clusterWidth = TerminalWidthCalculator.EstimateGraphemeWidth(
            clusterText.AsSpan(),
            _ambiguousWidthIsWide);
        int normalizedWidth = Math.Clamp(Math.Max(cell.Width, clusterWidth), 1, 2);
        line.Cells[targetColumn] = cell with
        {
            Text = clusterText,
            Width = normalizedWidth
        };
        _lastPrintedClusterText = line.Cells[targetColumn].Text;
        _lastPrintedClusterWidth = normalizedWidth;

        if (cell.Width == 1 && normalizedWidth == 2 && targetColumn + 1 < _columns)
        {
            // The cell being taken over may be the lead of another wide glyph; break that glyph
            // first or its continuation is left standing alone and the line grows a cell.
            TerminalScreenStore.BreakWideCellAt(line, targetColumn + 2, _currentStyle);
            line.Cells[targetColumn + 1] = new TerminalCell(
                string.Empty,
                cell.Style,
                cell.Hyperlink,
                IsContinuation: true,
                Width: 0);
            int nextColumn = Math.Max(_cursorColumn, targetColumn + 2);
            if (nextColumn >= _columns)
            {
                _cursorColumn = _columns - 1;
                _wrapPending = _autoWrapEnabled;
            }
            else
            {
                _cursorColumn = nextColumn;
            }
        }

        return true;
    }

    private void RepeatLastPrintedCluster(int count)
    {
        if (string.IsNullOrEmpty(_lastPrintedClusterText))
        {
            return;
        }

        int repeatCount = Math.Max(count, 1);
        for (int index = 0; index < repeatCount; index++)
        {
            PutText(_lastPrintedClusterText, _lastPrintedClusterWidth);
        }
    }

    private int FindPreviousClusterColumn()
    {
        if (_cursorColumn <= 0)
        {
            return -1;
        }

        int targetColumn = Math.Min(_cursorColumn - 1, _columns - 1);
        TerminalLine line = _screen[_cursorRow];
        while (targetColumn > 0 && line.Cells[targetColumn].IsContinuation)
        {
            targetColumn--;
        }

        TerminalCell cell = line.Cells[targetColumn];
        return string.IsNullOrEmpty(cell.Text) || cell.Text == " " ? -1 : targetColumn;
    }

    private static bool ShouldExtendRenderedCluster(string text, Rune rune)
    {
        return EndsWithZeroWidthJoiner(text) ||
            (IsRegionalIndicator(rune) && CountRegionalIndicators(text) == 1);
    }

    private static bool EndsWithZeroWidthJoiner(string text)
    {
        return TryGetLastRune(text, out Rune lastRune) && IsZeroWidthJoiner(lastRune);
    }

    private static int CountRegionalIndicators(string text)
    {
        int count = 0;
        for (int index = 0; index < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, index, out Rune rune))
            {
                break;
            }

            if (IsRegionalIndicator(rune))
            {
                count++;
            }

            index += rune.Utf16SequenceLength;
        }

        return count;
    }

    private static bool TryGetLastRune(string text, out Rune rune)
    {
        for (int index = text.Length - 1; index >= 0; index--)
        {
            if (Rune.TryGetRuneAt(text, index, out rune))
            {
                return true;
            }
        }

        rune = default;
        return false;
    }

    private int FindPreviousOccupiedColumn() => FindLastOccupiedColumn(_screen[_cursorRow]);

    private static int FindLastOccupiedColumn(TerminalLine line)
    {
        for (int column = line.Cells.Length - 1; column >= 0; column--)
        {
            if (!string.IsNullOrEmpty(line.Cells[column].Text) && line.Cells[column].Text != " ")
            {
                return column;
            }
        }

        return -1;
    }

    private void MoveDownAndScrollIfNeeded()
    {
        if (_cursorRow == _scrollBottom)
        {
            ScrollUpRegion(1, _scrollTop, _scrollBottom);
            return;
        }

        _cursorRow = Math.Min(_rows - 1, _cursorRow + 1);
    }

    // C0 line feeds (LF / VT / FF). When LNM (mode 20) is set they also carry the cursor to column 0.
    private void LineFeed()
    {
        MoveDownAndScrollIfNeeded();
        if (_lineFeedNewlineMode)
        {
            _cursorColumn = 0;
        }
    }

    private int GetTopRowLimit()
    {
        return _originMode ? _scrollTop : 0;
    }

    private int GetBottomRowLimit()
    {
        return _originMode ? _scrollBottom : _rows - 1;
    }

    private void MoveCursorHome()
    {
        _cursorUnplacedSinceEraseAll = false;
        ClearWrapPending();
        _cursorRow = GetTopRowLimit();
        _cursorColumn = _originMode && _leftRightMarginEnabled ? _leftMargin : 0;
    }

    private void SetCursorPosition(int rowParameter, int columnParameter)
    {
        // Home is exactly where marks on a freshly erased, still-empty screen are taken to belong (see
        // ShellZoneAbsoluteLine), so going there does not count as placing the cursor. On a busy machine
        // ConPTY follows pwsh's Ctrl+L (ESC[2J) with a blank repaint — ESC[H, then ESC[K and a line feed
        // per row, ending on the bottom row — before the new prompt's marks; treating that ESC[H as a
        // placement put the prompt's A on the bottom row while the prompt itself was drawn at the top.
        if (Math.Max(rowParameter, 1) != 1 || Math.Max(columnParameter, 1) != 1 || _originMode)
        {
            _cursorUnplacedSinceEraseAll = false;
        }

        int rowOffset = Math.Max(rowParameter, 1) - 1;
        int baseRow = _originMode ? _scrollTop : 0;
        int maxRow = _originMode ? _scrollBottom : _rows - 1;
        _cursorRow = Math.Clamp(baseRow + rowOffset, baseRow, maxRow);
        int colBase = _originMode && _leftRightMarginEnabled ? _leftMargin : 0;
        int colMax = _originMode && _leftRightMarginEnabled ? _rightMargin : _columns - 1;
        _cursorColumn = Math.Clamp(colBase + Math.Max(columnParameter, 1) - 1, colBase, colMax);
    }

    private void SetCursorRow(int rowParameter)
    {
        _cursorUnplacedSinceEraseAll = false;
        int rowOffset = Math.Max(rowParameter, 1) - 1;
        int baseRow = _originMode ? _scrollTop : 0;
        int maxRow = _originMode ? _scrollBottom : _rows - 1;
        _cursorRow = Math.Clamp(baseRow + rowOffset, baseRow, maxRow);
    }

    private void ScrollUpRegion(int lines, int top, int bottom)
    {
        bool appendToScrollback = _primaryScreenBackup is null && top == 0 && bottom == _rows - 1;
        int previousScrollbackCount = _scrollback.Count;
        int appendedCount = appendToScrollback ? Math.Clamp(lines, 1, bottom - top + 1) : 0;
        TerminalScreenMutation mutation = _screenStore.ScrollUp(
            lines,
            top,
            bottom,
            _columns,
            _currentStyle,
            appendToScrollback);
        if (mutation.ScrollbackChanged)
        {
            UpdateAppendedScrollbackRenderCache(previousScrollbackCount, appendedCount);
            _renderCacheDirty = true;
        }
    }

    private void UpdateAppendedScrollbackRenderCache(int previousCount, int appendedCount)
    {
        int newCount = _scrollback.Count;
        int actualAppendedCount = Math.Min(appendedCount, newCount);
        int retainedPreviousCount = newCount - actualAppendedCount;
        int expectedPreviousCount = Math.Min(previousCount, retainedPreviousCount);
        int evictedCount = Math.Max(0, _scrollbackRenderCache.Count - expectedPreviousCount);
        if (evictedCount > 0)
        {
            _scrollbackRenderCache.RemoveRange(0, evictedCount);
        }

        for (int index = expectedPreviousCount; index < newCount; index++)
        {
            _scrollbackRenderCache.Add(CreateScrollbackSnapshot(_scrollback[index]));
        }

        _scrollbackCombinedCacheDirty = true;
    }

    private void ScrollDownRegion(int lines, int top, int bottom)
    {
        _screenStore.ScrollDown(lines, top, bottom, _columns, _currentStyle);
    }

    private int FindLastVisibleScreenRow(bool showCursor)
    {
        int lastNonEmptyRow = 0;
        for (int row = _rows - 1; row >= 0; row--)
        {
            if (!IsLineBlank(_screen[row]))
            {
                lastNonEmptyRow = row;
                break;
            }
        }

        if (showCursor && _cursorVisible)
        {
            lastNonEmptyRow = Math.Max(lastNonEmptyRow, _cursorRow);
        }

        return lastNonEmptyRow;
    }

    private int GetLastRenderedScreenRow(bool showCursor)
    {
        if (_primaryScreenBackup is not null)
        {
            return _rows - 1;
        }

        // Once output has scrolled into the scrollback, render the active screen at full
        // height so a cleared screen (Ctrl+L / ESC[2J) pushes the scrollback above the
        // viewport instead of leaving stale history glued beneath the prompt. With an empty
        // scrollback (fresh session) keep trimming trailing blanks to avoid a large blank gap.
        if (_scrollback.Count > 0)
        {
            return _rows - 1;
        }

        return FindLastVisibleScreenRow(showCursor);
    }

    /// <summary>Index of the last non-blank line, ignoring the trailing blank rows; -1 when every line is blank.</summary>
    private static int FindLastContentRow(List<TerminalLine> lines)
    {
        for (int row = lines.Count - 1; row >= 0; row--)
        {
            if (!IsLineBlank(lines[row]))
            {
                return row;
            }
        }

        return -1;
    }

    private static bool IsLineBlank(TerminalLine line)
    {
        if (line.HasImages)
        {
            return false;
        }

        foreach (ref readonly TerminalCell cell in line.Cells.AsSpan())
        {
            if ((!cell.IsContinuation && cell.TextId != TerminalCellText.SpaceId) ||
                cell.StyleId != 0 || cell.HyperlinkNumber != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static string ExtractLineText(TerminalLine line)
    {
        return TerminalLineSnapshotBuilder.ExtractPlainText(line);
    }

    private static void AppendPlainTextLine(StringBuilder builder, TerminalLine line, ref bool isFirstLine)
    {
        if (!isFirstLine)
        {
            builder.AppendLine();
        }

        isFirstLine = false;
        builder.Append(ExtractLineText(line).TrimEnd());
    }

    private TerminalRenderLineSnapshot CreateLineSnapshot(TerminalLine line, int cursorColumn, bool showCursor)
    {
        return TerminalLineSnapshotBuilder.CreateSnapshot(
            line,
            cursorColumn,
            showCursor,
            _screenReverse,
            _defaultForeground,
            _defaultBackground,
            _cursorAccent,
            _resolvePlaceholder ??= ResolvePlaceholder);
    }

    /// <summary>
    /// スクロールバックの行のスナップショット。文字の並び（<see cref="TerminalRenderLineSnapshot.Segments"/>）は
    /// 初めて読まれるときに作る：1 万行のうち描かれるのは見えている数十行だけで、画面の無い常駐ホストでは 1 行も
    /// 読まれない。スクロールバックに入った行は書き換えられないので、後から作っても同じになる。画像の目印のある行だけは、
    /// 画像がその後消えうるのでその場で作る。
    /// </summary>
    private TerminalRenderLineSnapshot CreateScrollbackSnapshot(TerminalLine line)
    {
        if (TerminalCellText.AnyImagePlaceholder && HasPlaceholder(line))
        {
            return CreateLineSnapshot(line, -1, showCursor: false);
        }

        line.ForgetScreenSnapshot();
        return new TerminalRenderLineSnapshot(line, CurrentRenderPalette());
    }

    /// <summary>
    /// 画面の行のスナップショット。前に描いたときからマスが 1 つも変わっていない行は前のものを返す：1 文字の打鍵でも
    /// 画面の全行を作り直していて、1 フレームの大半を占めていた。
    /// </summary>
    private TerminalRenderLineSnapshot CreateScreenSnapshot(TerminalLine line)
    {
        TerminalRenderPalette palette = CurrentRenderPalette();
        if (line.TryGetScreenSnapshot(palette, out TerminalRenderLineSnapshot snapshot))
        {
            return snapshot;
        }

        snapshot = CreateLineSnapshot(line, -1, showCursor: false);
        // 画像は行の外（預かっている画像・配置）が変わっても見え方が変わるので覚えない。
        if (!line.HasImages && !(TerminalCellText.AnyImagePlaceholder && HasPlaceholder(line)))
        {
            line.RememberScreenSnapshot(palette, snapshot);
        }

        return snapshot;
    }

    private TerminalRenderPalette CurrentRenderPalette()
    {
        if (_renderPalette is null || !_renderPalette.Matches(_screenReverse, _defaultForeground, _defaultBackground, _cursorAccent))
        {
            _renderPalette = new TerminalRenderPalette(_screenReverse, _defaultForeground, _defaultBackground, _cursorAccent);
        }

        return _renderPalette;
    }

    private TerminalRenderPalette? _renderPalette;

    private Func<KittyPlaceholder.Position, TerminalImage?>? _resolvePlaceholder;





    internal static void AddUnderlineDecorations(TextDecorationCollection decorations, UnderlineStyle style, Color? underlineColor, Color? foreground)
    {
        Brush? brush = underlineColor.HasValue
            ? GetBrush(underlineColor.Value)
            : foreground.HasValue ? GetBrush(foreground.Value) : null;

        if (style == UnderlineStyle.Double)
        {
            Pen? doublePen = brush is null ? null : new Pen(brush, 1);
            decorations.Add(new TextDecoration(TextDecorationLocation.Underline, doublePen, 0, TextDecorationUnit.FontRecommended, TextDecorationUnit.FontRecommended));
            decorations.Add(new TextDecoration(TextDecorationLocation.Underline, doublePen, 2, TextDecorationUnit.Pixel, TextDecorationUnit.FontRecommended));
            return;
        }

        DashStyle? dashStyle = style switch
        {
            UnderlineStyle.Dotted => DashStyles.Dot,
            UnderlineStyle.Dashed => DashStyles.Dash,
            _ => null
        };

        if (brush is null && dashStyle is null)
        {
            foreach (TextDecoration d in TextDecorations.Underline) decorations.Add(d);
            return;
        }

        var pen = new Pen(brush ?? Brushes.Transparent, 1);
        if (dashStyle is not null) pen.DashStyle = dashStyle;
        decorations.Add(new TextDecoration(TextDecorationLocation.Underline, pen, 0, TextDecorationUnit.FontRecommended, TextDecorationUnit.FontRecommended));
    }




    private static void CopyPalette(IReadOnlyList<Color> source, Color[] destination)
    {
        for (int index = 0; index < destination.Length; index++)
        {
            destination[index] = source[index];
        }
    }

    private static TerminalCell CreateBlankCell(TerminalStyle style)
    {
        return new TerminalCell(" ", style, Hyperlink: null, IsContinuation: false, Width: 1);
    }

    private Rune MapActiveRune(Rune rune)
    {
        if (!rune.IsAscii || GetActiveCharacterSet() != TerminalCharacterSet.DecSpecialGraphics)
        {
            return rune;
        }

        return rune.Value switch
        {
            0x005F => new Rune(0x00A0),
            0x0060 => new Rune(0x25C6),
            0x0061 => new Rune(0x2592),
            0x0062 => new Rune(0x2409),
            0x0063 => new Rune(0x240C),
            0x0064 => new Rune(0x240D),
            0x0065 => new Rune(0x240A),
            0x0066 => new Rune(0x00B0),
            0x0067 => new Rune(0x00B1),
            0x0068 => new Rune(0x2424),
            0x0069 => new Rune(0x240B),
            0x006A => new Rune(0x2518),
            0x006B => new Rune(0x2510),
            0x006C => new Rune(0x250C),
            0x006D => new Rune(0x2514),
            0x006E => new Rune(0x253C),
            0x006F => new Rune(0x23BA),
            0x0070 => new Rune(0x23BB),
            0x0071 => new Rune(0x2500),
            0x0072 => new Rune(0x23BC),
            0x0073 => new Rune(0x23BD),
            0x0074 => new Rune(0x251C),
            0x0075 => new Rune(0x2524),
            0x0076 => new Rune(0x2534),
            0x0077 => new Rune(0x252C),
            0x0078 => new Rune(0x2502),
            0x0079 => new Rune(0x2264),
            0x007A => new Rune(0x2265),
            0x007B => new Rune(0x03C0),
            0x007C => new Rune(0x2260),
            0x007D => new Rune(0x00A3),
            0x007E => new Rune(0x00B7),
            _ => rune
        };
    }

    private TerminalCharacterSet GetActiveCharacterSet()
    {
        // A pending single shift (SS2/SS3) overrides the locking-shift level for one graphic character;
        // it is consumed in ProcessRune after the character is mapped.
        int level = _singleShift >= 0 ? _singleShift : _glLevel;
        return level switch
        {
            1 => _g1CharacterSet,
            2 => _g2CharacterSet,
            3 => _g3CharacterSet,
            _ => _g0CharacterSet
        };
    }

    private static bool IsControlRune(Rune rune)
    {
        return rune.Value < 0x20 || rune.Value == 0x7F || rune.Value is >= 0x80 and <= 0x9F;
    }

    private static bool IsZeroWidthJoiner(Rune rune)
    {
        return rune.Value == 0x200D;
    }

    private static bool IsRegionalIndicator(Rune rune)
    {
        return rune.Value is >= 0x1F1E6 and <= 0x1F1FF;
    }


    private static int GetParameter(int?[] parameters, int index, int defaultValue)
    {
        if (index >= parameters.Length)
        {
            return defaultValue;
        }

        int? value = parameters[index];
        return !value.HasValue || value.Value == 0 ? defaultValue : value.Value;
    }

    private sealed record ScreenState(
        bool[] TabStops,
        int Rows,
        int Columns,
        int CursorRow,
        int CursorColumn,
        bool WrapPending,
        int SavedCursorRow,
        int SavedCursorColumn,
        bool SavedWrapPending,
        int ScrollTop,
        int ScrollBottom,
        TerminalStyle Style,
        TerminalStyle SavedStyle,
        TerminalHyperlink? CurrentHyperlink,
        TerminalHyperlink? SavedHyperlink,
        int ModifyOtherKeys,
        int KittyKeyboardFlags,
        List<int> KittyStack);

    internal readonly record struct TerminalRenderSnapshot(
        TerminalRenderLineSnapshot[] Lines,
        bool AmbiguousWidthIsWide = false,
        int MaxCellLength = int.MaxValue);

    /// <summary>行の文字の並びを作るときの既定の色。変わったら作り直す（同じ色の間は同じインスタンス）。</summary>
    internal sealed record TerminalRenderPalette(bool ScreenReverse, Color Foreground, Color Background, Color CursorAccent)
    {
        public bool Matches(bool screenReverse, Color foreground, Color background, Color cursorAccent) =>
            ScreenReverse == screenReverse && Foreground == foreground && Background == background && CursorAccent == cursorAccent;
    }

    internal readonly record struct TerminalRenderLineSnapshot
    {
        // 文字の並びそのもの（TerminalRenderSegmentSnapshot[]）か、まだ作っていないスクロールバックの行（TerminalLine）。
        private readonly object _source;
        private readonly TerminalRenderPalette? _palette;

        public TerminalRenderLineSnapshot(
            int CellLength,
            TerminalRenderSegmentSnapshot[] Segments,
            TerminalLineSize LineSize = TerminalLineSize.SingleWidth,
            TerminalImage[]? Images = null)
        {
            this.CellLength = CellLength;
            _source = Segments;
            this.LineSize = LineSize;
            this.Images = Images;
        }

        /// <summary>もう書き換わらない行（スクロールバック）のスナップショット。文字の並びは読まれるまで作らない。</summary>
        public TerminalRenderLineSnapshot(TerminalLine line, TerminalRenderPalette palette)
        {
            CellLength = TerminalLineSnapshotBuilder.FindVisibleLength(line, -1);
            _source = line;
            _palette = palette;
            LineSize = line.LineSize;
            Images = line.HasImages ? line.Images.ToArray() : null;
        }

        public int CellLength { get; init; }
        public TerminalLineSize LineSize { get; init; }
        public TerminalImage[]? Images { get; init; }

        public TerminalRenderSegmentSnapshot[] Segments
        {
            get => _source as TerminalRenderSegmentSnapshot[] ?? ((TerminalLine)_source).GetRenderSegments(_palette!);
            init => _source = value;
        }

        public bool ContentEquals(TerminalRenderLineSnapshot other)
        {
            if (CellLength != other.CellLength ||
                LineSize != other.LineSize)
            {
                return false;
            }

            // The same scrollback row under the same colours is settled here, wherever it moved to.
            if (!ReferenceEquals(_source, other._source) || !ReferenceEquals(_palette, other._palette))
            {
                TerminalRenderSegmentSnapshot[] left = Segments;
                TerminalRenderSegmentSnapshot[] right = other.Segments;
                if (left.Length != right.Length)
                {
                    return false;
                }

                for (int index = 0; index < left.Length; index++)
                {
                    if (left[index] != right[index])
                    {
                        return false;
                    }
                }
            }

            TerminalImage[] leftImages = Images ?? [];
            TerminalImage[] rightImages = other.Images ?? [];
            return leftImages.AsSpan().SequenceEqual(rightImages.AsSpan());
        }

        /// <summary>
        /// Equal for lines that are <see cref="ContentEquals"/>. Covers only the text, which is
        /// what tells rows apart; colours and the rest are left to the comparison.
        /// </summary>
        public int GetContentHash()
        {
            var hash = new HashCode();
            hash.Add(CellLength);
            foreach (TerminalRenderSegmentSnapshot segment in Segments)
            {
                hash.Add(segment.Text);
            }

            return hash.ToHashCode();
        }
    }

    internal readonly record struct TerminalRenderSegmentSnapshot(
        string Text,
        int CellLength,
        Color Foreground,
        Color Background,
        bool Bold,
        bool Italic,
        UnderlineStyle UnderlineStyle,
        Color? UnderlineColor,
        bool Strikethrough,
        bool Overline,
        TerminalHyperlink? Hyperlink,
        bool Blink = false);

}
