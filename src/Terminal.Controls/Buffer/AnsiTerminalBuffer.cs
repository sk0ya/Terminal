using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using Terminal.Unicode;
using Terminal.Settings;

using SimdVector = System.Numerics.Vector;

namespace Terminal.Buffer;

internal readonly record struct TerminalLineMark(int AbsoluteLine, long EvictedLineCount, int Generation);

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
    private readonly Color[] _ansiPalette = TerminalColorTheme.Default.AnsiPalette.ToArray();
    private readonly TerminalScreenStore _screenStore;
    private readonly List<TerminalRenderLineSnapshot> _scrollbackRenderCache = [];
    // スクロールバックを最後に全部折り返し直した桁数と、まだ折り返し直していない行が残っているか。
    private int _historyColumns;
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
    private int _scrollTop;
    private int _scrollBottom;
    private int _leftMargin;
    private int _rightMargin;
    private bool _leftRightMarginEnabled;
    private TerminalStyle _currentStyle = TerminalStyle.Default;
    private bool _insertMode;
    private bool _originMode;
    private bool _autoWrapEnabled = true;
    private bool _synchronizedUpdateEndedDuringProcess;
    private bool _syntheticAlternateScreenActive;
    // The window title the shell owned before the synthetic alternate screen was entered; getting
    // it back is what ends that screen. See UpdateSyntheticAlternateScreenFromTitle.
    private string _syntheticAlternateScreenEntryTitle = string.Empty;
    private int _glLevel; // GL invocation: 0=G0, 1=G1, 2=G2, 3=G3 (SI / SO / LS2 / LS3)
    private int _singleShift = -1; // -1 = none, 2 = SS2 (G2), 3 = SS3 (G3); applies to next graphic char only
    private bool _lineFeedNewlineMode; // LNM (ANSI mode 20): LF / VT / FF also perform a carriage return
    private bool _eightBitInput; // DEC private mode 1034: interpret Meta (8-bit input). Tracked for DECRQM; no functional change on Windows
    private bool _autoRepeatKeys = true; // DEC private mode 8 (DECARM): keyboard auto-repeat. Tracked for DECRQM; repeat is OS-driven
    private bool _reverseWraparound; // DEC private mode 45: backspace past the left margin wraps to the previous line
    private string _answerbackString = string.Empty; // Reply to ENQ (0x05); empty by default
    private bool _useUtf8MouseEncoding;
    private bool _useSgrMouseEncoding;
    private bool _useUrxvtMouseEncoding;
    private bool _screenReverse;
    private TerminalCharacterSet[] _characterSets = new TerminalCharacterSet[4]; // G0..G3
    private CursorState _saved = CursorState.Initial;
    private TerminalHyperlink? _currentHyperlink;
    private readonly TerminalHyperlinkRegistry _hyperlinks = new();
    private readonly ProgramStatusTable _programStatus = new();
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
    private readonly Stack<int> _kittyKeyboardStack = new();
    private readonly Dictionary<string, string> _termcapOverrides = new(StringComparer.Ordinal);
    // Images kept for later a=p placements, capped by total decoded bytes so a program that
    // streams images cannot grow the buffer without bound. Oldest transmission is evicted first.
    private readonly Dictionary<int, TerminalImage> _kittyImages = [];
    private readonly List<int> _kittyImageOrder = [];
    private long _kittyImageBytes;
    private KittyTransfer? _kittyTransfer;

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

    public string WindowTitle { get; private set; } = string.Empty;
    public string IconTitle { get; private set; } = string.Empty;
    public bool ApplicationCursorKeysEnabled { get; private set; }

    // DEC private modes 1036/1039: when disabled, Alt/Meta key input is sent without the ESC prefix.
    public bool AltSendsEscape { get; private set; } = true;
    public bool ApplicationKeypadEnabled { get; private set; }
    public bool AlternateScrollEnabled { get; private set; }
    public bool BracketedPasteEnabled { get; private set; }
    public int ModifyOtherKeysLevel { get; private set; }
    public int CursorRow => _cursorRow;
    public int CursorColumn => Math.Clamp(_cursorColumn, 0, _columns - 1);
    internal bool WrapPendingForTests => _wrapPending;
    public bool CursorBlinkEnabled { get; private set; } = true;
    public TerminalCursorShape CursorShape { get; private set; }
    public bool CursorVisible { get; private set; } = true;
    public bool FocusReportingEnabled { get; private set; }
    public bool IsAlternateScreenActive => _primaryScreenBackup is not null;
    public bool SynchronizedUpdateActive { get; private set; }
    public TerminalMouseEncoding MouseEncoding =>
        _useSgrMouseEncoding ? TerminalMouseEncoding.Sgr :
        _useUrxvtMouseEncoding ? TerminalMouseEncoding.Urxvt :
        _useUtf8MouseEncoding ? TerminalMouseEncoding.Utf8 : TerminalMouseEncoding.Default;
    public TerminalMouseTrackingMode MouseTrackingMode { get; private set; }
    public bool MousePixelMode { get; private set; }
    public int ScrollbackLineCount => _scrollback.Count;
    public int VisibleLineCount => GetLastRenderedScreenRow(showCursor: false) + 1;

    /// <summary>
    /// Number of CSI sequences whose final character is not implemented by this terminal.
    /// This is intentionally a counter rather than a logging side effect so callers can
    /// inspect parser compatibility without enabling diagnostics globally.
    /// </summary>
    public int UnknownCsiSequenceCount { get; private set; }

    /// <summary>
    /// Number of DCS sequences whose introducer/type is not implemented. Sixel sequences are
    /// decoded separately and are not included.
    /// </summary>
    public int UnknownDcsSequenceCount { get; private set; }

    public TerminalColorTheme ColorTheme { get; private set; } = TerminalColorTheme.Default;

    public void ApplyColorTheme(TerminalColorTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);

        ColorTheme = theme;
        _defaultForeground = theme.Foreground;
        _defaultBackground = theme.Background;
        _cursorAccent = theme.Cursor;
        ResetPalette();
        RebuildScrollbackRenderCache();
        InvalidateScreenRenderCache();
    }

    public int KittyKeyboardFlags { get; private set; }

    /// <summary>後回しにした履歴の折り返し直しが残っている（<see cref="CompleteHistoryReflow"/> で済ませる）。</summary>
    internal bool IsHistoryReflowPending { get; private set; }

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

        ReflowScreen(newColumns, newRows, deferHistoryReflow);

        _columns = newColumns;
        _rows = newRows;
        ResetMargins();
        ResetScreenRenderCache();
    }

    /// <summary>後回しにしたスクロールバックを今の幅で折り返し直す。行番号は付け直しになる。</summary>
    /// <returns>直す行が残っていて、実際に直したなら true。</returns>
    internal bool CompleteHistoryReflow()
    {
        // 代替画面の間は主画面ごと置いてあり、戻るときにまとめて折り返し直す。
        if (!IsHistoryReflowPending || _primaryScreenBackup is not null)
        {
            return false;
        }

        ReflowHistory(_columns, firstRow: 0, pushedRows: []);
        IsHistoryReflowPending = false;
        _renderCacheDirty = true;
        return true;
    }

    /// <summary>
    /// スクロールバックの <paramref name="firstRow"/> 行目から後ろだけを折り返し直し、画面から押し出された
    /// <paramref name="pushedRows"/> を足して、上限を超えた古い行を落とす。
    /// </summary>
    private void ReflowHistory(int columns, int firstRow, List<TerminalLine> pushedRows)
    {
        List<TerminalLine> tail = TerminalReflowCalculator.ReflowLines(
            _scrollback.GetRange(firstRow, _scrollback.Count - firstRow), columns, [], out _, keepWidthOfUnchangedLines: true);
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

    private void ReflowScreen(int newColumns, int newRows, bool deferHistoryReflow)
    {
        // スクロールバックと画面は別々に折り返し直す。ConPTY の中の conhost が持っているのは画面の行だけで、
        // 幅を変えるとその行だけを折り返し直して上へ寄せる（画面から押し出した行は捨て、広げても戻さない）。
        // シェル（PSReadLine）はその画面を前提に位置を指定して描き直すので、こちらの画面も同じ行に同じ中身が
        // 無いといけない。以前は両方をつないで折り返し直し、末尾から画面の行数ぶんを切り出していたので、
        // 広げるとスクロールバックの行が画面へ戻って ConPTY の画面と縦にずれ、その後の描き直しが残骸になっていた。
        bool isPrimary = _primaryScreenBackup is null;
        int screenLineCount = isPrimary ? Math.Max(_cursorRow, FindLastVisibleScreenRow(showCursor: false)) + 1 : _screen.Count;
        List<TerminalLine> reflowed = TerminalReflowCalculator.ReflowLines(
            _screen.GetRange(0, screenLineCount),
            newColumns,
            [
                new(_cursorRow, _cursorColumn + (_wrapPending ? 1 : 0), _wrapPending),
                new(_saved.Row, _saved.Column + (_saved.WrapPending ? 1 : 0), _saved.WrapPending),
            ],
            out TerminalGridPosition[] mapped);

        int shift = 0;
        if (isPrimary)
        {
            // 中身が新しい行数に入りきらないときは、上の行を履歴へ押し出す（conhost も画面の上から捨てる）。
            // カーソルの行は画面に残す。中身の下の空いた行は数えない。
            int contentEnd = Math.Max(mapped[0].Row, FindLastContentRow(reflowed)) + 1;
            shift = Math.Min(Math.Max(0, contentEnd - newRows), mapped[0].Row);

            // 高さだけが変わったのなら、折り返し直してある履歴はそのまま正しい。
            int historyFrom = !IsHistoryReflowPending && newColumns == _historyColumns
                ? _scrollback.Count
                : deferHistoryReflow ? FindHistoryTailStart(Math.Max(newRows, _rows)) : 0;
            IsHistoryReflowPending = historyFrom > 0 && (IsHistoryReflowPending || newColumns != _historyColumns);
            _historyColumns = newColumns;
            ReflowHistory(newColumns, historyFrom, reflowed.GetRange(0, shift));
        }

        // 上へ寄せる。ConPTY の中の conhost も自分の画面を折り返し直して上へ寄せ、シェル（PSReadLine）はその
        // 位置を前提に描き直す。こちらだけ下へ寄せると行がずれ、広げた後の入力やプロンプトが行の途中に出る。
        List<TerminalLine> screen = reflowed.GetRange(shift, Math.Min(newRows, reflowed.Count - shift));
        screen.AddRange(TerminalScreenStore.CreateScreen(newRows - screen.Count, newColumns, TerminalStyle.Default));
        _screenStore.ReplaceScreen(screen);

        (_cursorRow, _cursorColumn, _wrapPending) = Fit(mapped[0]);
        (int savedRow, int savedColumn, bool savedWrapPending) = Fit(mapped[1]);
        _saved = _saved with { Row = savedRow, Column = savedColumn, WrapPending = savedWrapPending };

        TerminalGridPosition Fit(TerminalGridPosition position) => new(
            Math.Clamp(position.Row - shift, 0, newRows - 1),
            Math.Clamp(position.Column, 0, newColumns - 1),
            position.WrapPending && _autoWrapEnabled);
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
            // current state can change how a printable ASCII character is placed, scan ahead (SIMD)
            // for a run of such characters and write them in one batch. This skips the
            // per-character rune decode, width lookup and grapheme-cluster state machine that
            // dominate CPU when a program streams plain text (e.g. cat).
            if (_parser.IsNormal && CanUseAsciiFastPath())
            {
                int run = text.AsSpan(index).IndexOfAnyExceptInRange(' ', '~');
                int end = run < 0 ? text.Length : index + run;
                if (end > index)
                {
                    for (; index < end; index++)
                    {
                        PutText(SingleCharText(text[index]), width: 1);
                    }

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

    // True when a printable ASCII character would be placed identically by the bulk fast path and
    // the per-rune path. The fast path assumes the character maps to itself (ASCII charset), starts
    // a fresh cell, and does not continue a grapheme cluster.
    // Test seam: forces the per-rune path so tests can assert the fast path and the per-rune path
    // place identical output for the same single Process call.
    internal bool AsciiFastPathDisabled { get; set; }

    private bool CanUseAsciiFastPath() =>
        !AsciiFastPathDisabled &&
        _singleShift < 0 &&
        GetActiveCharacterSet() == TerminalCharacterSet.Ascii &&
        _pendingClusterText.Length == 0 &&
        !EndsWithZeroWidthJoiner(_lastPrintedClusterText);

    public bool ForceEndSynchronizedUpdate()
    {
        if (!SynchronizedUpdateActive)
        {
            return false;
        }

        SynchronizedUpdateActive = false;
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
        return new TerminalRenderSnapshot(_combinedRenderCache,
            IsHistoryReflowPending ? _columns : int.MaxValue);
    }

    public void ClearScrollback()
    {
        _screenStore.ClearScrollback();
        _scrollbackRenderCache.Clear();
        _historyColumns = _columns;
        IsHistoryReflowPending = false;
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

    public string CreatePlainTextSnapshot() => GetPlainTextForAbsoluteLineRange(0, int.MaxValue);

    private TerminalLine LineAt(int absoluteLine) =>
        absoluteLine < _scrollback.Count ? _scrollback[absoluteLine] : _screen[absoluteLine - _scrollback.Count];

    private int TotalLineCount => _scrollback.Count + _screen.Count;

    /// <summary>[<paramref name="startInclusive"/>, <paramref name="endExclusive"/>) を、画面の下の空いた行を除いた範囲に収める。</summary>
    private (int Start, int End) ClampToContent(long startInclusive, int endExclusive)
    {
        int total = _scrollback.Count + FindLastVisibleScreenRow(showCursor: false) + 1;
        int start = (int)Math.Clamp(startInclusive, 0, total);
        return (start, Math.Clamp(endExclusive, start, total));
    }

    /// <summary>その行に最初に文字が書かれた時刻（UTC の Ticks）。範囲外・不明は 0。</summary>
    internal long GetLineWrittenAtTicks(int absoluteLine) =>
        absoluteLine < 0 || absoluteLine >= TotalLineCount ? 0 : LineAt(absoluteLine).WrittenAtUtcTicks;

    /// <summary>その時刻以降に書かれた最初の行（絶対行）。時刻の無い行は飛ばす。無ければ null。</summary>
    internal int? FindFirstLineWrittenAtOrAfter(long utcTicks)
    {
        for (int absolute = 0; absolute < TotalLineCount; absolute++)
        {
            long ticks = LineAt(absolute).WrittenAtUtcTicks;
            if (ticks != 0 && ticks >= utcTicks)
            {
                return absolute;
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts ANSI-free plain text for a half-open range of absolute line indices,
    /// where index 0..ScrollbackLineCount-1 map to scrollback rows and subsequent
    /// indices map to the active screen rows. Indices are clamped to the valid range,
    /// so callers may pass <see cref="int.MaxValue"/> to capture through the last line.
    /// Absolute line indices are stable as output scrolls into the scrollback, which is
    /// why they can be recorded earlier (e.g. at an OSC 133 marker) and resolved later.
    /// </summary>
    internal string GetPlainTextForAbsoluteLineRange(int startInclusive, int endExclusive)
    {
        (int start, int end) = ClampToContent(startInclusive, endExclusive);
        return string.Join(Environment.NewLine, Enumerable.Range(start, end - start)
            .Select(line => TerminalLineSnapshotBuilder.ExtractPlainText(LineAt(line)).TrimEnd()));
    }

    /// <summary>
    /// The logical-line counterpart of <see cref="GetPlainTextForAbsoluteLineRange"/>: rows that
    /// soft-wrapped at the screen width come back joined, so a caller reading command output (build
    /// diagnostics, say) does not take the tail of a cut line for a line of its own. Trailing blank
    /// screen rows are ignored the same way.
    /// </summary>
    internal string GetLogicalTextForAbsoluteLineRange(int startInclusive, int endExclusive)
    {
        (int start, int end) = ClampToContent(startInclusive, endExclusive);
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
        int start = Math.Clamp(startInclusive, 0, TotalLineCount);
        int end = Math.Clamp(endExclusive, start, TotalLineCount);
        var lines = new List<string>();
        var current = new StringBuilder();
        for (int absolute = start; absolute < end; absolute++)
        {
            TerminalLine line = LineAt(absolute);
            string text = TerminalLineSnapshotBuilder.ExtractPlainText(line);
            // A wrapped row is full to the edge, so its trailing spaces are real text of the logical line.
            current.Append(line.IsWrapped ? text : text.TrimEnd());
            if (!line.IsWrapped || absolute == end - 1)
            {
                lines.Add(line.IsWrapped ? current.ToString().TrimEnd() : current.ToString());
                current.Clear();
            }
        }

        return lines;
    }

    /// <summary>The first row of the soft-wrapped run that <paramref name="absoluteLine"/> belongs to
    /// (a long prompt that wrapped starts on an earlier row than the one the cursor is on).</summary>
    internal int WrappedRunStart(int absoluteLine)
    {
        int line = Math.Clamp(absoluteLine, 0, TotalLineCount - 1);
        while (line > 0 && LineAt(line - 1).IsWrapped)
        {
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
        int count = 0;
        for (int line = Math.Max(0, startLine); line < Math.Min(endExclusive, TotalLineCount); line++)
        {
            count += LineAt(line).IsWrapped ? 0 : 1;
        }

        return count;
    }

    /// <summary>Where <paramref name="mark"/> points in the current numbering; false when the line was
    /// evicted or the numbering was rebuilt since it was marked.</summary>
    internal bool TryResolveMark(TerminalLineMark mark, out int absoluteLine)
    {
        long shifted = ShiftedLine(mark) ?? -1;
        absoluteLine = (int)Math.Max(0, shifted);
        return shifted >= 0;
    }

    /// <summary>The marked line in the current numbering: negative once it was evicted, null when the
    /// numbering was rebuilt since.</summary>
    private long? ShiftedLine(TerminalLineMark mark) =>
        mark.Generation == _screenStore.NumberingGeneration
            ? mark.AbsoluteLine - (_screenStore.EvictedLineCount - mark.EvictedLineCount)
            : null;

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
        if (ShiftedLine(start) is not { } shifted)
        {
            return false;
        }

        headLost = shifted < 0;
        int first = (int)Math.Max(0, shifted);
        if (endExclusive > first)
        {
            lines.AddRange(GetPlainTextForAbsoluteLineRange(first, endExclusive).Split(Environment.NewLine));
        }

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
        if (ShiftedLine(start) is not { } shifted)
        {
            return false;
        }

        (int first, int end) = ClampToContent(shifted, endExclusive);
        for (int absolute = first; absolute < end; absolute++)
        {
            lines.Add(StyledRuns(LineAt(absolute)));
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

    internal string GetScreenLineText(int row) => TerminalLineSnapshotBuilder.ExtractPlainText(_screen[row]);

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

    internal TerminalHyperlink? GetCellHyperlinkLink(int row, int column) => _screen[row].Cells[column].Hyperlink;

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
        for (int row = 0; row < _rows; row++)
        {
            _screenRenderCache[row] = showCursor && CursorVisible && row == _cursorRow
                ? CreateLineSnapshot(_screen[row], _cursorColumn, showCursor)
                : CreateScreenSnapshot(_screen[row]);
        }

        _screenRenderCacheDirty = false;
    }

    private void ResetTerminal()
    {
        IsReplaying = false;
        SoftResetTerminal();
        ClearScrollback();
        ReplaceScreenWithBlank();
        _primaryScreenBackup = null;
        _clearedScreenScrollbackAppended = 0;
        _clearedScreenScrollbackCount = 0;
        ResetKittyImages();
        PlaceCursor(CursorState.Initial);
        _saved = CursorState.Initial;
        AltSendsEscape = true;
        _eightBitInput = false;
        _autoRepeatKeys = true;
        _reverseWraparound = false;
        _syntheticAlternateScreenActive = false;
        _syntheticAlternateScreenEntryTitle = string.Empty;
        _hyperlinks.Clear();
        WindowTitle = string.Empty;
        IconTitle = string.Empty;
        _windowTitleStack.Clear();
        _lastPrintedClusterText = string.Empty;
        _lastPrintedClusterWidth = 0;
        ClearPendingCluster();
        _parser.Reset();
        ResetPalette();
        _tabStops = CreateDefaultTabStops(_columns);
        ResetScreenRenderCache();
    }

    private void ResetPalette() => ColorTheme.AnsiPalette.ToArray().CopyTo(_ansiPalette, 0);

    private void ProcessControl(char ch)
    {
        switch (ch)
        {
            case '\u0005': EmitInputSequence(_answerbackString); break;
            case '\u0007': BellReceived?.Invoke(this, EventArgs.Empty); break;
            case '\u000E': _glLevel = 1; break;
            case '\u000F': _glLevel = 0; break;
            // The 8-bit C1 controls are the 7-bit ESC forms, 0x40 higher.
            case '\u0084' or '\u0085' or '\u0088' or '\u008D' or '\u008E' or '\u008F':
                ProcessEscapeCommand((char)(ch - 0x40));
                break;
            case '\r':
                _wrapPending = false;
                _cursorColumn = 0;
                break;
            case '\n' or '\u000b' or '\u000c':
                _wrapPending = false;
                MoveDownAndScrollIfNeeded();
                if (_lineFeedNewlineMode)
                {
                    _cursorColumn = 0;
                }

                break;
            case '\b':
                _wrapPending = false;
                Backspace();
                break;
            case '\t':
                _wrapPending = false;
                MoveByTabStops(1, step: 1);
                break;
        }
    }

    private void Backspace()
    {
        if (_cursorColumn > LeftLimit)
        {
            _cursorColumn--;
        }
        // DEC private mode 45: backspacing past the left edge wraps to the end of the previous line.
        else if (_reverseWraparound && _cursorRow > TopLimit)
        {
            _cursorRow--;
            _cursorColumn = RightLimit;
        }
        else
        {
            _cursorColumn = LeftLimit;
        }
    }

    // The cells a cursor move or a column edit may reach: the left/right margins when DECLRMM is on,
    // the scroll region's rows in origin mode.
    private int LeftLimit => _leftRightMarginEnabled ? _leftMargin : 0;
    private int RightLimit => _leftRightMarginEnabled ? _rightMargin : _columns - 1;
    private int TopLimit => _originMode ? _scrollTop : 0;
    private int BottomLimit => _originMode ? _scrollBottom : _rows - 1;

    private void ProcessRune(Rune rune)
    {
        Rune mappedRune = MapActiveRune(rune);
        _singleShift = -1;
        if (UnicodeWidth.GetWidth(mappedRune) <= 0)
        {
            AppendClusterExtension(mappedRune);
            return;
        }

        if (_pendingClusterText.Length > 0)
        {
            if (ShouldAppendToPendingCluster(mappedRune))
            {
                AppendPendingClusterRune(mappedRune);
                return;
            }

            FlushPendingCluster();
        }

        if (!TryExtendPreviousCluster(mappedRune))
        {
            AppendPendingClusterRune(mappedRune);
        }
    }

    private void ProcessEscapeCommand(char ch)
    {
        if (!KeepsDeferredWrap(ch))
        {
            _wrapPending = false;
        }

        switch (ch)
        {
            case 'n': _glLevel = 2; break;
            case 'o': _glLevel = 3; break;
            case 'N': _singleShift = 2; break;
            case 'O': _singleShift = 3; break;
            case '7': SaveCursorState(); break;
            case '8': RestoreCursorState(); break;
            case 'D': MoveDownAndScrollIfNeeded(); break;
            case 'E':
                MoveDownAndScrollIfNeeded();
                _cursorColumn = 0;
                break;
            case 'M': ReverseIndex(); break;
            case 'H': SetTabStopAtCursor(true); break;
            case '=': ApplicationKeypadEnabled = true; break;
            case '>': ApplicationKeypadEnabled = false; break;
            case 'c': ResetTerminal(); break;
            // DECID is the 7-bit alias for the primary device attributes query.
            case 'Z': DispatchDeviceAttributes(isSecondary: false); break;
        }
    }

    /// <summary>
    /// The same rule as the CSI overload, for the single-character escapes and the C1 controls they spell.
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

    private void ProcessCharsetDesignation(int target, char ch) =>
        _characterSets[target] = ch == '0' ? TerminalCharacterSet.DecSpecialGraphics : TerminalCharacterSet.Ascii;

    private void ProcessDecLineSize(char ch)
    {
        _wrapPending = false;
        // ESC # <ch>: DEC line-size / alignment controls.
        // ESC # 8 = DECALN: fill the entire screen with 'E' in the default rendition and home the cursor.
        // ESC # 3/4/5/6 = DECDHL/DECDWL/DECSWL double-height/width lines.
        switch (ch)
        {
            case '8':
                _screenStore.FillAlignment();
                _cursorRow = 0;
                _cursorColumn = 0;
                break;
            case '3': _screen[_cursorRow].LineSize = TerminalLineSize.DoubleHeightTop; break;
            case '4': _screen[_cursorRow].LineSize = TerminalLineSize.DoubleHeightBottom; break;
            case '5': _screen[_cursorRow].LineSize = TerminalLineSize.SingleWidth; break;
            case '6': _screen[_cursorRow].LineSize = TerminalLineSize.DoubleWidth; break;
        }
    }

    private void DispatchDcs(string content)
    {
        DcsCommand command = DcsDecoder.Decode(content);
        switch (command.Kind)
        {
            case DcsCommandKind.Decrqss:
                string? status = command.RequestToken switch
                {
                    " q" => $"{GetCursorStyleParameter()} q", // DECSCUSR
                    "m" => SerializeCurrentSgr(),              // SGR
                    "r" => $"{_scrollTop + 1};{_scrollBottom + 1}r", // DECSTBM
                    "s" => $"{_leftMargin + 1};{_rightMargin + 1}s", // DECSLRM
                    "\"p" => "62;1\"p",                    // DECSCL: VT220, 7-bit controls
                    "\"q" => $"{(_currentStyle.Protected ? 1 : 0)}\"q", // DECSCA
                    "t" => $"{_rows}t",                       // DECSLPP
                    "$|" => $"{_columns}$|",                  // DECSCPP
                    "*|" => $"{_rows}*|",                     // DECSNLS
                    ">4m" => $">4;{ModifyOtherKeysLevel}m",   // XTQMODKEYS for modifyOtherKeys
                    _ => null
                };
                EmitInputSequence(status is null ? "\u001bP0$r\u001b\\" : $"\u001bP1$r{status}\u001b\\");
                break;
            case DcsCommandKind.XtGetTcap:
                DispatchXtGetTcap(command.Payload!);
                break;
            case DcsCommandKind.XtSetTcap:
                DispatchXtSetTcap(command.Payload!);
                break;
            case DcsCommandKind.Sixel:
                DispatchSixel(command);
                break;
            default:
                UnknownDcsSequenceCount++;
                break;
        }
    }

    private void DispatchSixel(DcsCommand command)
    {
        if (SixelDecoder.TryDecode(
                command.Payload!, command.Parameters, out byte[] pixels, out int width, out int height, out SixelPlacement placement))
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
    }

    private void DispatchXtGetTcap(string encodedNames)
    {
        IEnumerable<string> pairs = encodedNames.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(name => (Name: name, Value: TryDecodeHex(name, out string decoded) ? GetTermcapValue(decoded) : null))
            .TakeWhile(pair => pair.Value is not null)
            .Select(pair => $"{pair.Name}={Convert.ToHexString(Encoding.UTF8.GetBytes(pair.Value!))}");
        string reply = string.Join(';', pairs);
        EmitInputSequence(reply.Length == 0 ? "\u001bP0+r\u001b\\" : $"\u001bP1+r{reply}\u001b\\");
    }

    private void DispatchXtSetTcap(string encodedValue)
    {
        if (TryDecodeHex(encodedValue, out string decoded) && decoded.IndexOf('=') is > 0 and int separator)
        {
            _termcapOverrides[decoded[..separator]] = decoded[(separator + 1)..];
        }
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

    private string SerializeCurrentSgr()
    {
        // Start with a reset so the response describes the complete rendition rather than a delta.
        // Color origin (ANSI/256/RGB) is not retained in TerminalStyle, so emit exact RGB values.
        var output = new StringBuilder("0");
        AppendSgrParameters(output, _currentStyle, palette: null);
        return output.Append('m').ToString();
    }

    /// <summary>行の時刻の出どころ（テストで差し替える）。</summary>
    internal Func<long> UtcTicksProvider { get; set; } = static () => DateTime.UtcNow.Ticks;

    /// <summary>行に最初の文字が書かれた時刻を付ける。再生（再接続）の中は、送り手が書いた元の時刻（<see cref="_replayLineTicks"/>）。</summary>
    private void StampLineWritten(TerminalLine line)
    {
        if (line.WrittenAtUtcTicks == 0)
        {
            line.WrittenAtUtcTicks = IsReplaying ? _replayLineTicks : UtcTicksProvider();
        }
    }

    private void RaiseDesktopNotification(TerminalDesktopNotification? notification)
    {
        if (notification is not null && !IsReplaying)
        {
            NotificationRequested?.Invoke(this, notification.DisplayText);
            DesktopNotificationRequested?.Invoke(this, notification);
        }
    }

    private void DispatchOsc(string content)
    {
        (string command, string value) = OscDecoder.Decode(content);
        switch (command)
        {
            case "0":
                SetWindowTitle(value);
                IconTitle = value;
                break;
            case "1": IconTitle = value; break;
            case "2": SetWindowTitle(value); break;
            case VtParser.ReplayOscCommand: DispatchReplayOsc(value); break;
            case "4": DispatchOscPaletteChange(value); break;
            case "7":
                if (OscDecoder.TryDecodeCurrentDirectory(value, out string localPath))
                {
                    CurrentDirectoryChanged?.Invoke(this, localPath);
                }

                break;
            case "8": DispatchOscHyperlink(value); break;
            case "9": DispatchOscConEmu(value); break;
            case "10" or "11" or "12": DispatchOscDynamicColor(command, value); break;
            case "52": DispatchOscClipboard(value); break;
            case "104": DispatchOscPaletteReset(value); break;
            case "110" or "111" or "112": DispatchOscDynamicColorReset(command); break;
            case "133" or "633": DispatchOscShellIntegration(value); break;
            // urxvt の OSC 777;notify;<題>;<本文>（Windows Terminal 1.26 も対応）。notify 以外の副命令は無視する。
            case "777": RaiseDesktopNotification(TerminalDesktopNotification.TryParseOsc777(value)); break;
            case "1337": DispatchItermImage(value); break;
            case "7501": DispatchOscProgramStatus(value); break;
        }
    }

    private void SetWindowTitle(string title)
    {
        string previousTitle = WindowTitle;
        WindowTitle = title;
        UpdateSyntheticAlternateScreenFromTitle(previousTitle, title);
    }

    /// <summary>ConEmu OSC 9;4 はタスクバー進捗、9;9 は作業フォルダー。それ以外の OSC 9 はデスクトップ通知。
    /// Windows Terminal と同じく "4;" / "9;" プレフィックスで判別する。</summary>
    private void DispatchOscConEmu(string value)
    {
        if (value == "4" || value.StartsWith("4;", StringComparison.Ordinal))
        {
            if (OscDecoder.TryDecodeTaskbarProgress(value, out OscTaskbarProgress progress))
            {
                TaskbarProgressChanged?.Invoke(this, new TaskbarProgressEventArgs(progress.State, progress.Progress));
            }
        }
        // 9;9 は OSC 7 と同じく作業フォルダーの変化として流す。読めないパスでも通知にはしない。
        else if (OscDecoder.TryDecodeConEmuCurrentDirectory(value, out string directory, out bool isDirectory))
        {
            CurrentDirectoryChanged?.Invoke(this, directory);
        }
        else if (!isDirectory)
        {
            RaiseDesktopNotification(TerminalDesktopNotification.Create(null, value));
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
        catch (Exception exception) when (exception is InvalidDataException or IOException)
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
        ref Color color = ref DynamicColor(command);
        if (value == "?")
        {
            EmitInputSequence($"\u001b]{command};{OscDecoder.FormatColor(color)}\u0007");
        }
        // A set request may carry several ';'-separated specs; only the first applies to this OSC index.
        else if (OscDecoder.TryParseColor(value.Split(';')[0], out Color parsed))
        {
            color = parsed;
            InvalidateScreenRenderCache();
        }
    }

    /// <summary>The dynamic color an OSC 10..12 / 110..112 command names: foreground, background or cursor.</summary>
    private ref Color DynamicColor(string command)
    {
        switch (command[^1])
        {
            case '0': return ref _defaultForeground;
            case '1': return ref _defaultBackground;
            default: return ref _cursorAccent;
        }
    }

    // OSC 110 (foreground) / 111 (background) / 112 (cursor): reset the dynamic color to the theme default.
    private void DispatchOscDynamicColorReset(string command)
    {
        DynamicColor(command) = command[^1] switch
        {
            '0' => ColorTheme.Foreground,
            '1' => ColorTheme.Background,
            _ => ColorTheme.Cursor
        };
        InvalidateScreenRenderCache();
    }

    // OSC 104: reset one or more ANSI palette entries to the theme default. With no parameter, resets all.
    private void DispatchOscPaletteReset(string value)
    {
        OscPaletteReset reset = OscDecoder.DecodePaletteReset(value, _ansiPalette.Length);
        if (reset.ResetAll)
        {
            ResetPalette();
        }

        foreach (int paletteIndex in reset.Indices)
        {
            _ansiPalette[paletteIndex] = ColorTheme.AnsiPalette[paletteIndex];
        }

        InvalidateScreenRenderCache();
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
                if (zoneType == ShellCommandZoneType.PromptStart)
                {
                    DropTransientProgramStatus();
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
    private int ShellZoneAbsoluteLine() =>
        _scrollback.Count + (IsScreenUnplacedSinceEraseAll() ? 0 : _cursorRow);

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
            new ShellCommandZoneEventArgs(ShellCommandZoneType.CommandStart, CursorAbsoluteLine, null));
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
        AddLive(_currentHyperlink);
        AddLive(_saved.Hyperlink);
        foreach (ScreenState? state in new[] { _primaryScreenBackup, _pendingSyntheticAlternateScreenBackup })
        {
            if (state is not null)
            {
                state.Lines.ForEach(line => line.CollectHyperlinkNumbers(live));
                AddLive(state.Cursor.Hyperlink);
                AddLive(state.Saved.Hyperlink);
            }
        }

        _hyperlinks.Sweep(live);

        void AddLive(TerminalHyperlink? link)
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
        switch (payload.Kind)
        {
            case OscClipboardKind.Query: ClipboardQueryRequested?.Invoke(this, payload.SelectionTargets); break;
            case OscClipboardKind.Set: ClipboardSetRequested?.Invoke(this, payload.Text!); break;
        }
    }

    private void DecodeCsi(char final, string rawParameters)
    {
        CsiCommand command = CsiDecoder.Decode(final, rawParameters);
        if (!KeepsDeferredWrap(command))
        {
            _wrapPending = false;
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
        int?[] parameters = command.Parameters;
        int count = GetParameter(parameters, 0, 1);
        int mode = GetParameter(parameters, 0, 0);

        switch (command.Final)
        {
            case '@' when intermediate == " ": ScrollLeft(count); break;
            case '@': InsertCharacters(count); break;
            case 'A' when intermediate == " ": ScrollRight(count); break;
            case 'A': _cursorRow = Math.Max(TopLimit, _cursorRow - count); break;
            case 'B' or 'e': _cursorRow = Math.Min(BottomLimit, _cursorRow + count); break;
            case 'C' or 'a': _cursorColumn = Math.Min(RightLimit, _cursorColumn + count); break;
            case 'D': _cursorColumn = Math.Max(LeftLimit, _cursorColumn - count); break;
            case 'E':
                _cursorRow = Math.Min(BottomLimit, _cursorRow + count);
                _cursorColumn = 0;
                break;
            case 'F':
                _cursorRow = Math.Max(TopLimit, _cursorRow - count);
                _cursorColumn = 0;
                break;
            case 'G' or '`': _cursorColumn = Math.Clamp(count - 1, LeftLimit, RightLimit); break;
            case 'H' or 'f': SetCursorPosition(count, GetParameter(parameters, 1, 1)); break;
            case 'I': MoveByTabStops(count, step: 1); break;
            case 'J': ClearDisplay(mode, isPrivate); break;
            case 'K': ClearLine(mode, isPrivate); break;
            case 'L': _screenStore.InsertLines(_cursorRow, _scrollTop, _scrollBottom, count, _columns, _currentStyle); break;
            case 'M': _screenStore.DeleteLines(_cursorRow, _scrollTop, _scrollBottom, count, _columns, _currentStyle); break;
            case 'P': _screenStore.DeleteCharacters(_cursorRow, _cursorColumn, RightLimit + 1, count, _currentStyle); break;
            case 'S': ScrollUpRegion(count); break;
            case 'T': ScrollDownRegion(count); break;
            case 'X': _screenStore.EraseCharacters(_cursorRow, _cursorColumn, count, _columns, _currentStyle); break;
            case 'Z': MoveByTabStops(count, step: -1); break;
            case 'b': RepeatLastPrintedCluster(count); break;
            case 'd':
                _cursorUnplacedSinceEraseAll = false;
                PlaceCursorRow(count);
                break;
            case 'c': DispatchDeviceAttributes(isSecondary); break;
            case 'g': ClearTabStops(mode); break;
            // Media Copy (printing, e.g. CSI 5i / CSI 4i / CSI ?5i). No printer is attached,
            // so the sequence is explicitly consumed without side effects rather than printed.
            case 'i': break;
            case 'h' or 'l' when isPrivate: SetPrivateMode(parameters, command.Final == 'h'); break;
            case 'h' or 'l': SetMode(parameters, command.Final == 'h'); break;
            case 'm' when !isSecondary: ApplySgr(SgrInterpreter.Parse(command.ParameterText)); break;
            case 'm' when mode == 4: ModifyOtherKeysLevel = GetParameter(parameters, 1, 0); break;
            case 'm': break;
            case 'n': DispatchDeviceStatusReport(mode, isPrivate); break;
            case 'p' when intermediate == "!": SoftResetTerminal(); break;
            case 'p' when intermediate == "$" && isPrivate: ReportPrivateModeState(mode); break;
            case 'p': break;
            case 'q' when intermediate == " ": SetCursorStyle(mode); break;
            case 'q' when intermediate == "\"": _currentStyle = _currentStyle with { Protected = mode == 1 }; break;
            case 'q' when isSecondary && mode == 0: EmitInputSequence("\u001bP>|ConPtyTerminal 1.0\u001b\\"); break;
            case 'q': break;
            case 'r' when isPrivate: RestorePrivateModes(parameters); break;
            case 'r': SetScrollRegion(parameters); break;
            case 's' when isPrivate: SavePrivateModes(parameters); break;
            case 's' when _leftRightMarginEnabled: SetLeftRightMargins(parameters); break;
            case 's': SaveCursorState(); break;
            case 't': DispatchWindowOperation(mode, GetParameter(parameters, 1, 0)); break;
            case 'u': DispatchKittyKeyboard(command, mode); break;
            case '}' when intermediate == "'": ScrollRight(count); break; // DECIC
            case '~' when intermediate == "'": ScrollLeft(count); break;  // DECDC
            default: UnknownCsiSequenceCount++; break;
        }
    }

    private void SaveCursorState() => _saved = CaptureCursor();

    private CursorState CaptureCursor() => new(
        _cursorRow, _cursorColumn, _wrapPending, _currentStyle, _currentHyperlink,
        _glLevel, [.. _characterSets], _insertMode, _originMode, _autoWrapEnabled);

    private void RestoreCursorState()
    {
        // The pending wrap is judged by the autowrap mode in force before the restore.
        PlaceCursor(_saved with
        {
            Row = Math.Clamp(_saved.Row, 0, _rows - 1),
            Column = Math.Clamp(_saved.Column, 0, _columns - 1),
        });
        _autoWrapEnabled = _saved.AutoWrap;
        _insertMode = _saved.InsertMode;
        _originMode = _saved.OriginMode;
        _glLevel = _saved.GlLevel;
        _characterSets = [.. _saved.CharacterSets];
    }

    private void PlaceCursor(CursorState cursor)
    {
        _cursorRow = cursor.Row;
        _cursorColumn = cursor.Column;
        _wrapPending = cursor.WrapPending && _autoWrapEnabled;
        _currentStyle = cursor.Style;
        _currentHyperlink = cursor.Hyperlink;
    }

    private void ReverseIndex()
    {
        if (_cursorRow == _scrollTop)
        {
            ScrollDownRegion(1);
        }
        else
        {
            _cursorRow = Math.Max(0, _cursorRow - 1);
        }
    }

    // DA1 reports VT220 (62) advertising 132-column (1), Sixel (4) and ANSI color (22). Sixel used
    // to be left out because the inbox ConPTY dropped it; the bundled ConPTY passes it through
    // (measured), and it is also the one that forwards DA1 to us — under the inbox one conhost
    // answers DA1 itself and this reply is never seen. Programs that probe DA1 for '4' (chafa, lsix,
    // yazi…) only choose Sixel when it is here.
    private void DispatchDeviceAttributes(bool isSecondary) =>
        EmitInputSequence(isSecondary ? "\u001b[>0;10;1c" : "\u001b[?62;1;4;22c");

    private void DispatchDeviceStatusReport(int report, bool isPrivate)
    {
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

    private void SetPrivateMode(int?[] parameters, bool enabled)
    {
        foreach (int? parameter in parameters)
        {
            switch (parameter)
            {
                case 1: ApplicationCursorKeysEnabled = enabled; break;
                case 3: SetDecColm(enabled); break;
                case 5: _screenReverse = enabled; break;
                case 6 when _originMode != enabled:
                    _originMode = enabled;
                    MoveCursorHome();
                    break;
                case 7:
                    _autoWrapEnabled = enabled;
                    _wrapPending &= enabled;
                    break;
                case 8: _autoRepeatKeys = enabled; break;
                case 9: SetMouseTracking(TerminalMouseTrackingMode.X10, enabled); break;
                case 12: CursorBlinkEnabled = enabled; break;
                case 25: CursorVisible = enabled; break;
                case 45: _reverseWraparound = enabled; break;
                case 47 or 1047 or 1049 when enabled:
                    AbandonSyntheticAlternateScreen();
                    if (parameter == 1049)
                    {
                        SaveCursorState();
                    }

                    EnterAlternateScreen();
                    break;
                case 47 or 1047 or 1049:
                    ExitAlternateScreen();
                    if (parameter == 1049)
                    {
                        RestoreCursorState();
                    }

                    break;
                case 66: ApplicationKeypadEnabled = enabled; break;
                case 69:
                    _leftRightMarginEnabled = enabled;
                    if (!enabled)
                    {
                        _leftMargin = 0;
                        _rightMargin = _columns - 1;
                    }

                    break;
                case 1000: SetMouseTracking(TerminalMouseTrackingMode.Normal, enabled); break;
                case 1002: SetMouseTracking(TerminalMouseTrackingMode.ButtonEvent, enabled); break;
                case 1003: SetMouseTracking(TerminalMouseTrackingMode.AnyEvent, enabled); break;
                case 1004: FocusReportingEnabled = enabled; break;
                case 1005: _useUtf8MouseEncoding = enabled; break;
                case 1006: _useSgrMouseEncoding = enabled; break;
                case 1007: AlternateScrollEnabled = enabled; break;
                case 1015: _useUrxvtMouseEncoding = enabled; break;
                case 1016:
                    MousePixelMode = enabled;
                    _useSgrMouseEncoding |= enabled;
                    break;
                case 1034: _eightBitInput = enabled; break;
                case 1036 or 1039: AltSendsEscape = enabled; break;
                case 1048 when enabled: SaveCursorState(); break;
                case 1048: RestoreCursorState(); break;
                case 2004: BracketedPasteEnabled = enabled; break;
                case 2026:
                    _synchronizedUpdateEndedDuringProcess |= SynchronizedUpdateActive && !enabled;
                    SynchronizedUpdateActive = enabled;
                    break;
            }
        }
    }

    /// <summary>Turning a tracking mode off only ends that mode, except 1003, which ends any.</summary>
    private void SetMouseTracking(TerminalMouseTrackingMode mode, bool enabled)
    {
        if (enabled)
        {
            MouseTrackingMode = mode;
        }
        else if (MouseTrackingMode == mode || mode == TerminalMouseTrackingMode.AnyEvent)
        {
            MouseTrackingMode = TerminalMouseTrackingMode.Off;
        }
    }

    private void SetMode(int?[] parameters, bool enabled)
    {
        if (parameters.Contains(4)) _insertMode = enabled;
        if (parameters.Contains(20)) _lineFeedNewlineMode = enabled;
    }

    private void SetCursorStyle(int parameter)
    {
        if (parameter > 6)
        {
            return;
        }

        CursorShape = parameter switch
        {
            <= 2 => TerminalCursorShape.Block,
            <= 4 => TerminalCursorShape.Underline,
            _ => TerminalCursorShape.Bar
        };
        CursorBlinkEnabled = parameter == 0 || parameter % 2 == 1;
    }

    // Inverse of SetCursorStyle: maps the current shape + blink state back to a DECSCUSR Ps value.
    private int GetCursorStyleParameter() => ((int)CursorShape * 2) + (CursorBlinkEnabled ? 1 : 2);

    private void ReportPrivateModeState(int mode)
    {
        int state = GetPrivateMode(mode) switch { true => 1, false => 2, null => 0 };
        EmitInputSequence($"[?{mode};{state}$y");
    }

    /// <summary>
    /// The view's pixel geometry for the XTWINOPS reports that need it (CSI 13/14/15/16 t). Without
    /// a provider, or when it returns null, those queries go unanswered as before.
    /// </summary>
    internal Func<TerminalPixelMetrics?>? PixelMetricsProvider { get; set; }

    private void DispatchWindowOperation(int operation, int selector)
    {
        switch (operation)
        {
            case 13 or 14 or 15 or 16: ReportPixelGeometry(operation, selector); break;
            case 18: EmitInputSequence($"\u001b[8;{_rows};{_columns}t"); break;
            case 19: EmitInputSequence($"\u001b[9;{_rows};{_columns}t"); break;
            case 20: EmitInputSequence($"\u001b]L{IconTitle}\u001b\\"); break;
            case 21: EmitInputSequence($"\u001b]l{WindowTitle}\u001b\\"); break;
            case 22: PushWindowTitle(); break;
            case 23: PopWindowTitle(); break;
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
        if (_windowTitleStack.Count < MaxWindowTitleStackDepth)
        {
            _windowTitleStack.Push(WindowTitle);
        }
    }

    // XTWINOPS CSI 23 t: restore the most recently pushed window title. A pop with an empty stack
    // is a no-op, matching xterm.
    private void PopWindowTitle()
    {
        if (_windowTitleStack.TryPop(out string? title))
        {
            SetWindowTitle(title);
        }
    }

    private void SoftResetTerminal()
    {
        _currentStyle = TerminalStyle.Default;
        CursorVisible = true;
        CursorBlinkEnabled = true;
        CursorShape = TerminalCursorShape.Block;
        ApplicationCursorKeysEnabled = false;
        ApplicationKeypadEnabled = false;
        _insertMode = false;
        _originMode = false;
        _autoWrapEnabled = true;
        AlternateScrollEnabled = false;
        BracketedPasteEnabled = false;
        FocusReportingEnabled = false;
        ModifyOtherKeysLevel = 0;
        _glLevel = 0;
        _singleShift = -1;
        _lineFeedNewlineMode = false;
        _useUtf8MouseEncoding = false;
        _useSgrMouseEncoding = false;
        _useUrxvtMouseEncoding = false;
        MousePixelMode = false;
        _screenReverse = false;
        MouseTrackingMode = TerminalMouseTrackingMode.Off;
        SynchronizedUpdateActive = false;
        _leftRightMarginEnabled = false;
        _pendingSyntheticAlternateScreenBackup = null;
        _characterSets = new TerminalCharacterSet[4];
        _currentHyperlink = null;
        KittyKeyboardFlags = 0;
        _kittyKeyboardStack.Clear();
        _savedPrivateModes.Clear();
        ResetMargins();
        InvalidateScreenRenderCache();
    }

    /// <summary>CSI u: the kitty keyboard flags (&gt; push, ? query, &lt; pop, = set), or restore the cursor when bare.</summary>
    private void DispatchKittyKeyboard(CsiCommand command, int flags)
    {
        switch (command.Prefix)
        {
            case '>':
                _kittyKeyboardStack.Push(KittyKeyboardFlags);
                KittyKeyboardFlags = flags & 0x1F;
                break;
            case '?':
                EmitInputSequence($"\u001b[?{KittyKeyboardFlags}u");
                break;
            case '<':
                for (int left = GetParameter(CsiDecoder.ParseParameterList(command.RawParameters[1..]), 0, 1); left > 0; left--)
                {
                    KittyKeyboardFlags = _kittyKeyboardStack.TryPop(out int popped) ? popped : 0;
                }

                break;
            case '=':
                int?[] parameters = CsiDecoder.ParseParameterList(command.RawParameters[1..]);
                int masked = GetParameter(parameters, 0, 0) & 0x1F;
                KittyKeyboardFlags = GetParameter(parameters, 1, 1) switch
                {
                    2 => KittyKeyboardFlags | masked,
                    3 => KittyKeyboardFlags & ~masked,
                    _ => masked
                };
                break;
            default:
                RestoreCursorState();
                break;
        }
    }

    /// <summary>
    /// Whether a DEC private mode is on, or null for one this terminal does not know. The answer to
    /// DECRQM and what XTSAVE keeps. 1048 is an action (save/restore the cursor), not a state.
    /// </summary>
    private bool? GetPrivateMode(int mode) => mode switch
    {
        1 => ApplicationCursorKeysEnabled,
        3 => _columns == 132,
        5 => _screenReverse,
        6 => _originMode,
        7 => _autoWrapEnabled,
        8 => _autoRepeatKeys,
        9 => MouseTrackingMode == TerminalMouseTrackingMode.X10,
        12 => CursorBlinkEnabled,
        25 => CursorVisible,
        45 => _reverseWraparound,
        47 or 1047 or 1049 => _primaryScreenBackup is not null && !_syntheticAlternateScreenActive,
        66 => ApplicationKeypadEnabled,
        69 => _leftRightMarginEnabled,
        1000 => MouseTrackingMode == TerminalMouseTrackingMode.Normal,
        1002 => MouseTrackingMode == TerminalMouseTrackingMode.ButtonEvent,
        1003 => MouseTrackingMode == TerminalMouseTrackingMode.AnyEvent,
        1004 => FocusReportingEnabled,
        1005 => _useUtf8MouseEncoding,
        1006 => _useSgrMouseEncoding,
        1007 => AlternateScrollEnabled,
        1015 => _useUrxvtMouseEncoding,
        1016 => MousePixelMode,
        1034 => _eightBitInput,
        1036 or 1039 => AltSendsEscape,
        2004 => BracketedPasteEnabled,
        2026 => SynchronizedUpdateActive,
        _ => null
    };

    private void SavePrivateModes(int?[] parameters)
    {
        foreach (int? parameter in parameters)
        {
            // Modes 47/1047/1048/1049 involve alternate-screen transitions that carry buffer
            // contents and cursor state — they cannot be round-tripped through a simple bool,
            // so they are intentionally excluded from generic save/restore.
            if (parameter is { } mode and not (47 or 1047 or 1048 or 1049) && GetPrivateMode(mode) is { } enabled)
            {
                _savedPrivateModes[mode] = enabled;
            }
        }
    }

    private void RestorePrivateModes(int?[] parameters)
    {
        foreach (int? parameter in parameters)
        {
            if (parameter is { } mode && _savedPrivateModes.TryGetValue(mode, out bool saved))
            {
                SetPrivateMode([mode], saved);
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
        _primaryScreenBackup = CaptureScreenState(cloneLines: false);
        ReplaceScreenWithBlank();
        PlaceCursor(CursorState.Initial);
        _saved = _saved with { Row = 0, Column = 0, WrapPending = false, Style = TerminalStyle.Default, Hyperlink = null };
        ModifyOtherKeysLevel = 0;
        ResetMargins();
    }

    private void ReplaceScreenWithBlank() =>
        _screenStore.ReplaceScreen(TerminalScreenStore.CreateScreen(_rows, _columns, TerminalStyle.Default));

    private void ExitAlternateScreen()
    {
        if (_primaryScreenBackup is not { } backup)
        {
            return;
        }

        int targetRows = _rows;
        int targetColumns = _columns;
        _screenStore.ReplaceScreen(backup.Lines);
        _tabStops = backup.TabStops;
        _rows = backup.Rows;
        _columns = backup.Columns;
        PlaceCursor(backup.Cursor);
        _saved = _saved with
        {
            Row = backup.Saved.Row,
            Column = backup.Saved.Column,
            WrapPending = backup.Saved.WrapPending && _autoWrapEnabled,
            Style = backup.Saved.Style,
            Hyperlink = backup.Saved.Hyperlink,
        };
        _scrollTop = backup.ScrollTop;
        _scrollBottom = backup.ScrollBottom;
        ModifyOtherKeysLevel = backup.ModifyOtherKeys;
        KittyKeyboardFlags = backup.KittyKeyboardFlags;
        _kittyKeyboardStack.Clear();
        for (int i = backup.KittyStack.Count - 1; i >= 0; i--)
        {
            _kittyKeyboardStack.Push(backup.KittyStack[i]);
        }

        _primaryScreenBackup = null;
        Resize((short)targetColumns, (short)targetRows);
        InvalidateScreenRenderCache();
        _syntheticAlternateScreenActive = false;
        AlternateScreenExited?.Invoke();
    }

    private void CaptureSyntheticAlternateScreenCandidate()
    {
        _clearedScreenScrollbackAppended = 0;
        _clearedScreenScrollbackCount = 0;
        if (_primaryScreenBackup is not null)
        {
            return;
        }

        _pendingSyntheticAlternateScreenBackup = CaptureScreenState(cloneLines: true);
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

        int appendedCount = _screenStore.AppendScreenToScrollback(FindLastContentRow(_screen) + 1);
        if (appendedCount > 0)
        {
            UpdateAppendedScrollbackRenderCache(appendedCount);
            _clearedScreenScrollbackAppended = appendedCount;
            _clearedScreenScrollbackCount = _scrollback.Count;
        }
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
        _scrollbackRenderCache.RemoveRange(_scrollback.Count, _scrollbackRenderCache.Count - _scrollback.Count);
        _renderCacheDirty = true;
        _scrollbackCombinedCacheDirty = true;
    }

    private ScreenState CaptureScreenState(bool cloneLines) => new(
        cloneLines ? TerminalScreenStore.CloneScreen(_screen) : _screen,
        (bool[])_tabStops.Clone(),
        _rows,
        _columns,
        CaptureCursor(),
        _saved,
        _scrollTop,
        _scrollBottom,
        ModifyOtherKeysLevel,
        KittyKeyboardFlags,
        [.. _kittyKeyboardStack]);

    private void UpdateSyntheticAlternateScreenFromTitle(string previousTitle, string nextTitle)
    {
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

        if (!IsClaudeSyntheticAlternateScreenTitle(nextTitle))
        {
            // The clear was an ordinary one after all, so the rows it moved into the scrollback
            // stay there.
            _clearedScreenScrollbackAppended = 0;
            _pendingSyntheticAlternateScreenBackup = null;
            return;
        }

        if (_primaryScreenBackup is not null)
        {
            return;
        }

        _primaryScreenBackup = _pendingSyntheticAlternateScreenBackup ?? CaptureScreenState(cloneLines: true);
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

    private static bool IsClaudeSyntheticAlternateScreenTitle(string title) =>
        title.Equals("claude", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Claude Code", StringComparison.OrdinalIgnoreCase);

    private void ApplySgr(SgrParam[] tokens)
    {
        if (tokens.Length == 0)
        {
            _currentStyle = TerminalStyle.Default;
        }

        for (int index = 0; index < tokens.Length; index++)
        {
            SgrParam token = tokens[index];
            int code = token.Code;
            Color color = default;
            if (code is 38 or 48 or 58 &&
                !SgrInterpreter.TryReadExtendedColor(tokens, ref index, _ansiPalette, _defaultForeground, out color))
            {
                continue;
            }

            TerminalStyle style = _currentStyle;
            _currentStyle = code switch
            {
                0 => TerminalStyle.Default,
                1 => style with { Bold = true },
                2 => style with { Dim = true },
                3 => style with { Italic = true },
                4 => style with { UnderlineStyle = SgrInterpreter.ResolveUnderlineStyle(token) },
                5 or 6 => style with { Blink = true },
                7 => style with { Inverse = true },
                8 => style with { Invisible = true },
                9 => style with { Strikethrough = true },
                21 => style with { UnderlineStyle = UnderlineStyle.Double },
                22 => style with { Bold = false, Dim = false },
                23 => style with { Italic = false },
                24 => style with { UnderlineStyle = UnderlineStyle.None },
                25 => style with { Blink = false },
                27 => style with { Inverse = false },
                28 => style with { Invisible = false },
                29 => style with { Strikethrough = false },
                >= 30 and <= 37 => style with { Foreground = _ansiPalette[code - 30] },
                38 => style with { Foreground = color },
                39 => style with { Foreground = null },
                >= 40 and <= 47 => style with { Background = _ansiPalette[code - 40] },
                48 => style with { Background = color },
                49 => style with { Background = null },
                53 => style with { Overline = true },
                55 => style with { Overline = false },
                58 => style with { UnderlineColor = color },
                59 => style with { UnderlineColor = null },
                >= 90 and <= 97 => style with { Foreground = _ansiPalette[8 + (code - 90)] },
                >= 100 and <= 107 => style with { Background = _ansiPalette[8 + (code - 100)] },
                _ => style
            };
        }
    }

    private static bool[] CreateDefaultTabStops(int columns)
    {
        var tabStops = new bool[columns];
        for (int column = 8; column < tabStops.Length; column += 8)
        {
            tabStops[column] = true;
        }

        return tabStops;
    }

    private void MoveByTabStops(int count, int step)
    {
        int edge = step > 0 ? _columns - 1 : 0;
        for (; count > 0 && _cursorColumn != edge; count--)
        {
            int column = Math.Clamp(_cursorColumn + step, 0, _columns - 1);
            while (column != edge && !_tabStops[column])
            {
                column += step;
            }

            _cursorColumn = column;
        }
    }

    private void SetTabStopAtCursor(bool isStop)
    {
        if ((uint)_cursorColumn < (uint)_tabStops.Length)
        {
            _tabStops[_cursorColumn] = isStop;
        }
    }

    private void ClearTabStops(int mode)
    {
        if (mode == 0)
        {
            SetTabStopAtCursor(false);
        }
        else if (mode is 2 or 3)
        {
            Array.Clear(_tabStops);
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
        _columns = enable132 ? 132 : 80;
        IsHistoryReflowPending |= _scrollback.Count > 0;
        _screenStore.ReplaceScreen(_screen.ConvertAll(line =>
        {
            var blank = new TerminalLine(_columns, _currentStyle) { LineSize = line.LineSize };
            TerminalReflowImages.CopyClamped(line, blank, _columns);
            return blank;
        }));
        _tabStops = CreateDefaultTabStops(_columns);
        _cursorRow = 0;
        _cursorColumn = 0;
        _wrapPending = false;
        ResetMargins();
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

    private void InsertCharacters(int count) =>
        _screenStore.InsertCharacters(_cursorRow, _cursorColumn, RightLimit + 1, count, _currentStyle);

    private void ScrollLeft(int count) =>
        _screenStore.ScrollLeft(TopLimit, BottomLimit, LeftLimit, RightLimit + 1, count, _currentStyle);

    private void ScrollRight(int count) =>
        _screenStore.ScrollRight(TopLimit, BottomLimit, LeftLimit, RightLimit + 1, count, _currentStyle);

    private void ClearDisplay(int mode, bool selective)
    {
        switch (mode)
        {
            // Erasing also removes the images the erased cells carried; ESC[H ESC[J is a common
            // full-screen clear, and leaving images behind would also keep those rows non-blank forever.
            case 0:
                ClearLine(0, selective);
                ClearRows(_cursorRow + 1, _rows, selective);
                if (!selective)
                {
                    _screenStore.ClearImages(_cursorRow, _cursorColumn, _columns);
                }

                break;
            case 1:
                ClearRows(0, _cursorRow, selective);
                ClearLine(1, selective);
                if (!selective)
                {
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

                ClearRows(0, _rows, selective);
                break;
            case 3:
                CaptureSyntheticAlternateScreenCandidate();
                ClearScrollback();
                ClearRows(0, _rows, selective);
                break;
        }
    }

    private void ClearLine(int mode, bool selective)
    {
        if (mode is 0 or 1 or 2)
        {
            _screenStore.FillRange(
                _cursorRow,
                mode == 0 ? _cursorColumn : LeftLimit,
                mode == 1 ? _cursorColumn + 1 : RightLimit + 1,
                _columns,
                _currentStyle,
                selective: selective);
        }
    }

    private void ClearRows(int start, int endExclusive, bool selective)
    {
        for (int row = start; row < endExclusive; row++)
        {
            _screenStore.FillRange(row, 0, _columns, _columns, _currentStyle, clearWrapped: true, selective: selective);
            if (!selective)
            {
                _screenStore.ClearImages(row, 0, int.MaxValue);
            }
        }
    }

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
            if (!_autoWrapEnabled)
            {
                return;
            }

            // 右端の 1 桁は詰め物。折り返し直しでは文字として運ばない（conhost の DoubleBytePadded）。
            _screenStore.PadRowEnd(_cursorRow, _cursorColumn, _currentStyle);
            _screen[_cursorRow].MarkWrappedWithPadding();
            _cursorColumn = 0;
            MoveDownAndScrollIfNeeded();
        }

        if (_insertMode)
        {
            InsertCharacters(normalizedWidth);
        }

        StampLineWritten(_screen[_cursorRow]);
        _screenStore.PlaceCell(_cursorRow, _cursorColumn, text, normalizedWidth, _columns, _currentStyle, _currentHyperlink);
        AdvanceCursorTo(_cursorColumn + normalizedWidth);
        _lastPrintedClusterText = text;
        _lastPrintedClusterWidth = normalizedWidth;
    }

    private void AppendCombiningRune(Rune rune)
    {
        TerminalLine targetLine = _screen[_cursorRow];
        int targetColumn = _cursorColumn > 0 ? _cursorColumn - 1 : TerminalReflowCalculator.FindLastOccupiedColumn(targetLine);
        if (targetColumn < 0 && _cursorRow > 0 && _screen[_cursorRow - 1].IsWrapped)
        {
            // Cursor is at column 0 with no previous character on this line.
            // After an autowrap the base character sits at the end of the previous row.
            targetLine = _screen[_cursorRow - 1];
            targetColumn = TerminalReflowCalculator.FindLastOccupiedColumn(targetLine);
        }

        if (targetColumn < 0)
        {
            return;
        }

        while (targetColumn > 0 && targetLine.Cells[targetColumn].IsContinuation)
        {
            targetColumn--;
        }

        string text = targetLine.Cells[targetColumn].Text + rune;
        ReplaceCluster(targetLine, targetColumn, text, UnicodeWidth.GetGraphemeWidth(text));
    }

    /// <summary>Rewrites the text of the glyph at <paramref name="column"/>, widening or narrowing the
    /// cells it takes and moving the cursor along when it is on the same line.</summary>
    private void ReplaceCluster(TerminalLine line, int column, string text, int width)
    {
        TerminalCell cell = line.Cells[column];
        width = Math.Clamp(width, 1, 2);
        line.Cells[column] = cell with { Text = text, Width = width };
        _lastPrintedClusterText = text;
        _lastPrintedClusterWidth = width;
        if (width == cell.Width || column + 1 >= _columns)
        {
            return;
        }

        // A combining selector can arrive after the base character has already advanced the cursor.
        // Only move the cursor when the affected cluster is on the current line; a base character at
        // the end of a wrapped line must not move a cursor that is already on the next row.
        bool isCursorLine = ReferenceEquals(line, _screen[_cursorRow]);
        if (cell.Width == 1)
        {
            // The cell being taken over may be the lead of another wide glyph; break that glyph
            // first or its continuation is left standing alone and the line grows a cell.
            TerminalScreenStore.BreakWideCellAt(line, column + 2, _currentStyle);
            line.Cells[column + 1] = line.Cells[column].ContinuationOf();
            if (isCursorLine)
            {
                AdvanceCursorTo(Math.Max(_cursorColumn, column + 2));
            }
        }
        else if (cell.Width == 2 && line.Cells[column + 1].IsContinuation)
        {
            line.Cells[column + 1] = TerminalCell.CreateBlank(cell.Style);
            if (isCursorLine && _cursorColumn > column + 1)
            {
                _cursorColumn = column + 1;
                _wrapPending = false;
            }
        }
    }

    /// <summary>Moves the cursor right past text just written; past the last column it stays there with the wrap pending.</summary>
    private void AdvanceCursorTo(int column)
    {
        _cursorColumn = Math.Min(column, _columns - 1);
        if (column >= _columns)
        {
            _wrapPending = _autoWrapEnabled;
        }
    }

    private void AppendClusterExtension(Rune rune)
    {
        if (_pendingClusterText.Length > 0)
        {
            AppendPendingClusterRune(rune);
        }
        else
        {
            AppendCombiningRune(rune);
        }
    }

    private void AppendPendingClusterRune(Rune rune)
    {
        Span<char> units = stackalloc char[2];
        _pendingClusterText.Append(units[..rune.EncodeToUtf16(units)]);
        _pendingClusterJoinNext = rune.Value == ZeroWidthJoiner;
        _pendingClusterRegionalIndicatorCount = IsRegionalIndicator(rune)
            ? _pendingClusterRegionalIndicatorCount + 1
            : 0;
    }

    private const char ZeroWidthJoiner = '\u200D';

    private bool ShouldAppendToPendingCluster(Rune rune) =>
        _pendingClusterJoinNext ||
        (IsRegionalIndicator(rune) && _pendingClusterRegionalIndicatorCount == 1);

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
        PutText(clusterText, UnicodeWidth.GetGraphemeWidth(clusterText));
        ClearPendingCluster();
    }

    /// <summary>One shared string per BMP character (cells hold text as strings; they are immutable,
    /// so sharing is safe). Filled lazily; a race only builds the same string twice.</summary>
    private static readonly string?[] SingleCharTexts = new string?[char.MaxValue + 1];

    internal static string SingleCharText(char c) => SingleCharTexts[c] ??= c.ToString();

    private void ClearPendingCluster()
    {
        _pendingClusterText.Clear();
        _pendingClusterJoinNext = false;
        _pendingClusterRegionalIndicatorCount = 0;
    }

    private bool TryExtendPreviousCluster(Rune rune)
    {
        if (_cursorColumn <= 0)
        {
            return false;
        }

        TerminalLine line = _screen[_cursorRow];
        int column = Math.Min(_cursorColumn - 1, _columns - 1);
        while (column > 0 && line.Cells[column].IsContinuation)
        {
            column--;
        }

        TerminalCell cell = line.Cells[column];
        if (cell.HasBlankText ||
            !(EndsWithZeroWidthJoiner(cell.Text) || IsRegionalIndicator(rune) && CountRegionalIndicators(cell.Text) == 1))
        {
            return false;
        }

        string text = cell.Text + rune;
        ReplaceCluster(line, column, text, Math.Max(cell.Width, UnicodeWidth.GetGraphemeWidth(text)));
        return true;
    }

    private void RepeatLastPrintedCluster(int count)
    {
        for (int index = 0; _lastPrintedClusterText.Length > 0 && index < count; index++)
        {
            PutText(_lastPrintedClusterText, _lastPrintedClusterWidth);
        }
    }

    private static bool EndsWithZeroWidthJoiner(string text) => text.EndsWith(ZeroWidthJoiner);

    private static int CountRegionalIndicators(string text) => text.EnumerateRunes().Count(IsRegionalIndicator);

    private void MoveDownAndScrollIfNeeded()
    {
        if (_cursorRow == _scrollBottom)
        {
            ScrollUpRegion(1);
        }
        else
        {
            _cursorRow = Math.Min(_rows - 1, _cursorRow + 1);
        }
    }

    private void MoveCursorHome()
    {
        _cursorUnplacedSinceEraseAll = false;
        _wrapPending = false;
        _cursorRow = TopLimit;
        _cursorColumn = _originMode && _leftRightMarginEnabled ? _leftMargin : 0;
    }

    private void SetCursorPosition(int rowParameter, int columnParameter)
    {
        // Home is exactly where marks on a freshly erased, still-empty screen are taken to belong (see
        // ShellZoneAbsoluteLine), so going there does not count as placing the cursor. On a busy machine
        // ConPTY follows pwsh's Ctrl+L (ESC[2J) with a blank repaint — ESC[H, then ESC[K and a line feed
        // per row, ending on the bottom row — before the new prompt's marks; treating that ESC[H as a
        // placement put the prompt's A on the bottom row while the prompt itself was drawn at the top.
        if (rowParameter != 1 || columnParameter != 1 || _originMode)
        {
            _cursorUnplacedSinceEraseAll = false;
        }

        PlaceCursorRow(rowParameter);
        int left = _originMode ? LeftLimit : 0;
        _cursorColumn = Math.Clamp(left + columnParameter - 1, left, _originMode ? RightLimit : _columns - 1);
    }

    private void PlaceCursorRow(int rowParameter) =>
        _cursorRow = Math.Clamp(TopLimit + rowParameter - 1, TopLimit, BottomLimit);

    private void ScrollUpRegion(int lines)
    {
        bool appendToScrollback = _primaryScreenBackup is null && _scrollTop == 0 && _scrollBottom == _rows - 1;
        _screenStore.ScrollUp(lines, _scrollTop, _scrollBottom, _columns, _currentStyle, appendToScrollback);
        if (appendToScrollback)
        {
            UpdateAppendedScrollbackRenderCache(Math.Clamp(lines, 1, _rows));
        }
    }

    private void UpdateAppendedScrollbackRenderCache(int appendedCount)
    {
        int kept = Math.Max(0, _scrollback.Count - appendedCount);
        _scrollbackRenderCache.RemoveRange(0, Math.Max(0, _scrollbackRenderCache.Count - kept));
        for (int index = _scrollbackRenderCache.Count; index < _scrollback.Count; index++)
        {
            _scrollbackRenderCache.Add(CreateScrollbackSnapshot(_scrollback[index]));
        }

        _renderCacheDirty = true;
        _scrollbackCombinedCacheDirty = true;
    }

    private void ScrollDownRegion(int lines) =>
        _screenStore.ScrollDown(lines, _scrollTop, _scrollBottom, _columns, _currentStyle);

    private int FindLastVisibleScreenRow(bool showCursor) =>
        Math.Max(FindLastContentRow(_screen), showCursor && CursorVisible ? _cursorRow : 0);

    private int GetLastRenderedScreenRow(bool showCursor)
    {
        // Once output has scrolled into the scrollback, render the active screen at full
        // height so a cleared screen (Ctrl+L / ESC[2J) pushes the scrollback above the
        // viewport instead of leaving stale history glued beneath the prompt. With an empty
        // scrollback (fresh session) keep trimming trailing blanks to avoid a large blank gap.
        return IsAlternateScreenActive || _scrollback.Count > 0 ? _rows - 1 : FindLastVisibleScreenRow(showCursor);
    }

    /// <summary>Index of the last non-blank line, ignoring the trailing blank rows; -1 when every line is blank.</summary>
    private static int FindLastContentRow(List<TerminalLine> lines) => lines.FindLastIndex(line => !IsLineBlank(line));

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

    /// <summary>DEC Special Graphics for 0x5F..0x7E: line drawing and a few symbols.</summary>
    private const string DecSpecialGraphics =
        "\u00A0\u25C6\u2592\u2409\u240C\u240D\u240A\u00B0\u00B1\u2424\u240B\u2518\u2510\u250C\u2514\u253C" +
        "\u23BA\u23BB\u2500\u23BC\u23BD\u251C\u2524\u2534\u252C\u2502\u2264\u2265\u03C0\u2260\u00A3\u00B7";

    private Rune MapActiveRune(Rune rune) =>
        rune.Value is >= 0x5F and <= 0x7E && GetActiveCharacterSet() == TerminalCharacterSet.DecSpecialGraphics
            ? new Rune(DecSpecialGraphics[rune.Value - 0x5F])
            : rune;

    private TerminalCharacterSet GetActiveCharacterSet() =>
        // A pending single shift (SS2/SS3) overrides the locking-shift level for one graphic character;
        // it is consumed in ProcessRune after the character is mapped.
        _characterSets[_singleShift >= 0 ? _singleShift : _glLevel];

    private static bool IsControlRune(Rune rune) => rune.Value is < 0x20 or (>= 0x7F and <= 0x9F);

    private static bool IsRegionalIndicator(Rune rune) => rune.Value is >= 0x1F1E6 and <= 0x1F1FF;

    private static int GetParameter(int?[] parameters, int index, int defaultValue) =>
        index < parameters.Length && parameters[index] is { } value and not 0 ? value : defaultValue;

    /// <summary>What DECSC keeps and DECRC puts back.</summary>
    private sealed record CursorState(
        int Row, int Column, bool WrapPending, TerminalStyle Style, TerminalHyperlink? Hyperlink,
        int GlLevel, TerminalCharacterSet[] CharacterSets, bool InsertMode, bool OriginMode, bool AutoWrap)
    {
        public static readonly CursorState Initial = new(
            0, 0, false, TerminalStyle.Default, null, 0, new TerminalCharacterSet[4], false, false, true);
    }

    /// <summary>The primary screen put aside while the alternate one is up. Only the position, pen and
    /// hyperlink of the two cursors come back from it; the modes are shared by both screens.</summary>
    private sealed record ScreenState(
        List<TerminalLine> Lines,
        bool[] TabStops,
        int Rows,
        int Columns,
        CursorState Cursor,
        CursorState Saved,
        int ScrollTop,
        int ScrollBottom,
        int ModifyOtherKeys,
        int KittyKeyboardFlags,
        List<int> KittyStack);

    internal readonly record struct TerminalRenderSnapshot(
        TerminalRenderLineSnapshot[] Lines,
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
            return (ReferenceEquals(_source, other._source) && ReferenceEquals(_palette, other._palette) ||
                    Segments.AsSpan().SequenceEqual(other.Segments)) &&
                Images.AsSpan().SequenceEqual(other.Images);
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
