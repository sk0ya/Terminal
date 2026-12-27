using System.IO;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Automation.Peers;

using Terminal.Buffer;
using Terminal.Tabs;

namespace Terminal.Rendering;

public sealed partial class TerminalSurfaceControl : Control, IScrollInfo
{
    public bool HighContrastMode { get; set; }

    internal Color ResolveForegroundColor(Color requested) => HighContrastMode
        ? (Foreground as SolidColorBrush)?.Color ?? SystemColors.WindowTextColor : requested;

    internal Color ResolveBackgroundColor(Color requested) => HighContrastMode
        ? (Background as SolidColorBrush)?.Color ?? SystemColors.WindowColor : requested;
    private static readonly Color DefaultBackgroundColor = Color.FromRgb(0x0E, 0x0C, 0x0A);
    private static readonly Color DefaultForegroundColor = Color.FromRgb(0xE8, 0xE0, 0xD2);
    private static readonly Brush DefaultSelectionBrush = CreateFrozenBrush(Color.FromArgb(0x66, 0xE1, 0x9A, 0x4A));
    private static readonly Brush DefaultBackgroundBrush = CreateFrozenBrush(DefaultBackgroundColor);
    private static readonly Brush DefaultForegroundBrush = CreateFrozenBrush(DefaultForegroundColor);

    private readonly Dictionary<Color, SolidColorBrush> _brushCache = [];
    private const long MaxImageCacheBytes = 64L * 1024 * 1024;
    // Keyed by the pixel payload rather than by TerminalImage: a reflow rebuilds every image
    // record with a new anchor column, and record equality includes that column, so keying by
    // the record re-decoded each image on every resize. The payload array is shared by those
    // copies and is what decoding actually depends on.
    private readonly Dictionary<byte[], BitmapSource?> _imageCache = new(ReferenceEqualityComparer.Instance);
    private readonly List<byte[]> _imageCacheOrder = [];
    private long _imageCacheBytes;
    // Line indices whose images may extend below their anchor row, kept so OnRender can repaint a
    // tall image whose anchor has scrolled above the viewport without materializing every layout.
    private readonly List<int> _imageLineIndices = [];
    // Virtualized line layouts: heavy LineLayout objects (grapheme maps, segment arrays) are built
    // lazily for the lines that are actually touched (the visible window plus any selection/search
    // probes) and evicted once they scroll out, so memory and per-update CPU scale with the viewport
    // rather than with the full scrollback history.
    private readonly TerminalLineRenderCache<LineDrawable> _lines = new();
    private IReadOnlyList<TerminalSelectionLine> SelectionLines => new SelectionLineList(_lines);
    private bool _ambiguousAsWide;
    private Typeface? _typeface;
    private Typeface? _italicTypeface;
    private GlyphTypeface? _primaryGlyphTypeface;
    private FontFallbackResolver? _fontFallback;
    // Factor applied to the em size of full-width glyphs so that one em spans two cells; 1 when
    // the primary font's cells are already half an em wide.
    private double _wideGlyphEmScale = 1.0;
    private bool _fontLigaturesEnabled;
    private TextFormatter? _textFormatter;
    // Distance from a line's top to its baseline, measured the way FormattedText places text, so a
    // grid-locked glyph run lands on exactly the row FormattedText used to draw.
    private double _baselineY;
    // Weight/style variants of an already-resolved glyph typeface, keyed by the regular face the
    // fallback resolver hands back. Building a Typeface and pulling its GlyphTypeface is far too
    // costly to repeat per character.
    private readonly Dictionary<(GlyphTypeface Resolved, bool Italic, bool Bold), GlyphTypeface?> _glyphVariants = [];
    // Which font draws a scalar and how wide, per style. Asking the font again for every character
    // of every shaped line was most of the cost of a line. Font is null when no font has it.
    private readonly Dictionary<(int Codepoint, bool Italic, bool Bold), (GlyphTypeface? Font, ushort Glyph, double Width)> _gridGlyphs = [];
    private Size _cellSize = new(8, 16);
    private double _pixelsPerDip = 1.0;
    private bool _metricsDirty = true;
    private int _maxCellLength;
    private readonly TerminalSelectionSearchModel _selectionModel = new();
    private TerminalTextRange? _selection
    {
        get => _selectionModel.Selection;
        set => _selectionModel.Selection = value;
    }
    private TerminalTextPosition? _selectionAnchor;
    private Point? _selectionAnchorPoint;
    private bool _selectionDragStarted;
    private bool _blockSelectionMode
    {
        get => _selectionModel.IsBlockSelection;
        set => _selectionModel.IsBlockSelection = value;
    }
    // The link (URL/file path) currently under the mouse pointer, drawn with an underline so it
    // reads as clickable. Cell-column span on a single line; null when not hovering a link.
    private (int Line, int StartColumn, int EndColumn)? _hoveredLink;
    // The OSC 8 link under the pointer: every visible piece of it is underlined, not just the run
    // under the pointer (a link that wraps, or one written in parts with the same id=).
    private TerminalHyperlink? _hoveredOscLink;
    private double _blockAnchorCellColumn
    {
        get => _selectionModel.BlockAnchorColumn;
        set => _selectionModel.BlockAnchorColumn = value;
    }
    private double _blockCurrentCellColumn
    {
        get => _selectionModel.BlockCurrentColumn;
        set => _selectionModel.BlockCurrentColumn = value;
    }
    private TerminalTextPosition _keyboardCursor;
    private TerminalTextPosition? _keyboardAnchor;
    private readonly TerminalScrollState _scrollState = new();
    private double _lastReportedExtentWidth;
    private double _lastReportedExtentHeight;
    // SGR 5/6 text blink: a timer toggles _blinkTextVisible on a fixed cadence and OnRender skips
    // blinking runs on the off phase. The timer only runs while blinking runs are actually on screen
    // (decided each paint), so a terminal with no blinking content never repaints for blink.
    private static readonly TimeSpan BlinkInterval = TimeSpan.FromMilliseconds(500);
    private readonly DispatcherTimer _blinkTimer;
    private bool _blinkTextVisible = true;
    // While an IME composition is in progress the proxy draws it from the cursor on, wrapping at
    // the right edge like typed text would; the rest of the cursor row is painted after the
    // composition's end, and the rows the composition flows over are left blank. Display only - the
    // buffer is untouched, so the shell sees nothing until the text is committed.
    private TerminalCompositionFlow? _compositionFlow;

    public event EventHandler<TerminalHyperlinkActivatedEventArgs>? HyperlinkActivated;

    /// <summary>
    /// Raised when a link (OSC 8 hyperlink, detected URL or file path) is Ctrl+dragged out of the
    /// terminal, before the OLE drag starts. <see cref="TerminalHyperlinkDragEventArgs.Data"/> already
    /// carries the link as text (and as a URL for web links); a host can add its own formats (e.g. the
    /// resolved file for a relative path) or set <see cref="TerminalHyperlinkDragEventArgs.Cancel"/>.
    /// </summary>
    public event EventHandler<TerminalHyperlinkDragEventArgs>? HyperlinkDragStarting;

    // Ctrl+press on a link arms it; release activates it, moving past the drag threshold drags it out.
    private string? _pendingLink;
    private Point? _pendingLinkPoint;

    private void ClearPendingLink()
    {
        _pendingLink = null;
        _pendingLinkPoint = null;
    }

    /// <summary>Activates the armed link (once). False when nothing was armed.</summary>
    private bool ActivatePendingLink()
    {
        if (_pendingLink is not { } link)
        {
            return false;
        }

        ClearPendingLink();
        HyperlinkActivated?.Invoke(this, new TerminalHyperlinkActivatedEventArgs(link));
        return true;
    }

    private void StartHyperlinkDrag(string target)
    {
        var data = TerminalHyperlinkDragEventArgs.CreateDefaultData(target);
        var args = new TerminalHyperlinkDragEventArgs(target, data);
        HyperlinkDragStarting?.Invoke(this, args);
        if (args.Cancel)
        {
            return;
        }

        try
        {
            DragDrop.DoDragDrop(this, data, DragDropEffects.Copy | DragDropEffects.Link);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another drag/drop is already in progress; nothing to carry.
        }
    }

    static TerminalSurfaceControl()
    {
        FocusableProperty.OverrideMetadata(typeof(TerminalSurfaceControl), new FrameworkPropertyMetadata(true));
    }

    public TerminalSurfaceControl()
    {
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        FocusVisualStyle = null;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        RequestBringIntoView += OnRequestBringIntoView;
        _blinkTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = BlinkInterval };
        _blinkTimer.Tick += OnBlinkTimerTick;
        Unloaded += (_, _) =>
        {
            StopBlinkTimer();
            ReleaseCursorCellCommands();
            TextFormatter? formatter = _textFormatter;
            _textFormatter = null;
            var cleanup = new List<Action> { _lines.Clear };
            _imageCache.Clear();
            _imageCacheOrder.Clear();
            _imageCacheBytes = 0;
            _imageLineIndices.Clear();
            if (formatter is not null)
            {
                cleanup.Add(formatter.Dispose);
            }

            DisposableResourceOwner.ExecuteAllBestEffort(cleanup);
        };
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TerminalSurfaceAutomationPeer(this);

    internal string GetAutomationText() => string.Join("\r\n", SelectionLines.Select(static line => line.Text));

    // True while the tab view's hidden input proxy holds keyboard focus on this surface's behalf.
    internal bool HasDelegatedKeyboardFocus { get; private set; }

    internal void SetDelegatedKeyboardFocus(bool focused)
    {
        if (HasDelegatedKeyboardFocus == focused)
        {
            return;
        }

        HasDelegatedKeyboardFocus = focused;
        if (focused && AutomationPeer.ListenerExists(AutomationEvents.AutomationFocusChanged))
        {
            SurfacePeer()?.RaiseAutomationEvent(AutomationEvents.AutomationFocusChanged);
        }
    }

    internal void NotifyAutomationTextChanged()
    {
        // Cheap gate on the hot path: without an accessibility client listening, a snapshot update
        // must not pay for materializing a peer or building the automation text.
        if (AutomationPeer.ListenerExists(AutomationEvents.PropertyChanged)
            || AutomationPeer.ListenerExists(AutomationEvents.TextPatternOnTextChanged))
        {
            SurfacePeer()?.NotifyTextChanged();
        }
    }

    private TerminalSurfaceAutomationPeer? SurfacePeer() =>
        UIElementAutomationPeer.CreatePeerForElement(this) as TerminalSurfaceAutomationPeer;

    private void OnBlinkTimerTick(object? sender, EventArgs e)
    {
        _blinkTextVisible = !_blinkTextVisible;
        InvalidateVisual();
    }

    // Called at the end of each paint with whether any blinking run is currently on screen. Starts
    // the cadence when blink content appears and stops it (restoring visibility) when it is gone, so
    // the timer never runs for a terminal that has no blinking text in view.
    private void UpdateBlinkTimer(bool hasBlinkingContent)
    {
        if (hasBlinkingContent)
        {
            if (!_blinkTimer.IsEnabled)
            {
                _blinkTimer.Start();
            }
        }
        else
        {
            StopBlinkTimer();
        }
    }

    private void StopBlinkTimer()
    {
        if (!_blinkTimer.IsEnabled)
        {
            return;
        }

        _blinkTimer.Stop();
        if (!_blinkTextVisible)
        {
            // Leave the surface showing the text rather than frozen on a blink-off frame.
            _blinkTextVisible = true;
            InvalidateVisual();
        }
    }

    private static void OnRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        // Clicking the surface focuses it, and WPF then raises RequestBringIntoView, which the
        // hosting ScrollViewer services via IScrollInfo.MakeVisible — scrolling the viewport
        // (typically snapping to the top) even though the user did not scroll. The terminal owns
        // its scroll position: follow-output uses ScrollToVerticalOffset and keyboard-cursor
        // navigation calls MakeVisible directly, neither of which routes through this event.
        // Suppress the focus-driven bring-into-view so a click never moves the viewport.
        if (ReferenceEquals(e.TargetObject, sender))
        {
            e.Handled = true;
        }
    }

    public bool CanHorizontallyScroll { get; set; } = true;

    public bool CanVerticallyScroll { get; set; } = true;

    public double ExtentWidth => _scrollState.ExtentWidth;

    public double ExtentHeight => _scrollState.ExtentHeight;

    public double ViewportWidth => _scrollState.ViewportWidth;

    public double ViewportHeight => _scrollState.ViewportHeight;

    public double HorizontalOffset => _scrollState.HorizontalOffset;

    public double VerticalOffset => _scrollState.VerticalOffset;

    public ScrollViewer? ScrollOwner { get; set; }

    public bool HasSelection => _selectionModel.HasSelection;

    public Brush? SelectionBackground
    {
        get => (Brush?)GetValue(SelectionBackgroundProperty);
        set => SetValue(SelectionBackgroundProperty, value);
    }

    public static readonly DependencyProperty SelectionBackgroundProperty =
        DependencyProperty.Register(
            nameof(SelectionBackground),
            typeof(Brush),
            typeof(TerminalSurfaceControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public int LineCount => _lines.Count;

    // Test hook: number of LineLayout objects currently materialized. Virtualization keeps this
    // bounded to roughly the viewport regardless of total scrollback size.
    internal int CachedLineLayoutCount => _lines.CachedCount;

    // Test hook: number of lines whose shaped, ready-to-paint drawable is currently cached. Each
    // line shapes its glyphs once and reuses them across repaints until the line content or font
    // metrics change.
    internal int CachedLineDrawableCount => _lines.CachedDrawableCount;

    internal bool HasTextFormatter => _textFormatter is not null;

    // When enabled, primary-font runs are shaped through TextFormatter with OpenType standard
    // ligatures and contextual alternates turned on, so programming fonts (FiraCode, Cascadia Code)
    // render sequences like "=>", "!=", "->" as their ligated glyphs. Default off so the exact
    // one-cell-per-glyph rendering is preserved. Wide/fallback runs keep cell-by-cell positioning.
    public bool FontLigaturesEnabled
    {
        get => _fontLigaturesEnabled;
        set
        {
            if (_fontLigaturesEnabled == value)
            {
                return;
            }

            _fontLigaturesEnabled = value;
            _lines.InvalidateDrawables();
            ReleaseCursorCellCommands();
            InvalidateVisual();
        }
    }

    public Size CharacterCellSize
    {
        get
        {
            EnsureMetrics();
            return _cellSize;
        }
    }

    /// <summary>
    /// The font to show text in that is about to land on this surface - the IME composition - so
    /// that it occupies the cells it will occupy once committed. Full-width ranges are mapped to
    /// the same fallback fonts the grid draws them with, at the same enlargement.
    /// </summary>
    internal FontFamily CreateInputFontFamily()
    {
        EnsureMetrics();
        if (_primaryGlyphTypeface is null ||
            _primaryGlyphTypeface.CharacterToGlyphMap.ContainsKey(FontFallbackResolver.WideProbeCodepoint))
        {
            // The primary font draws full-width text itself, on its own advances.
            return FontFamily;
        }

        // A composite family states its own line metrics, which pins every line to the row's
        // height and baseline whichever of the mapped fonts a character ends up in.
        GlyphTypeface? wideFont = _fontFallback?.Resolve(FontFallbackResolver.WideProbeCodepoint);
        double wideBaselineShift = wideFont is null
            ? 0
            : (wideFont.Baseline - (wideFont.Height / 2)) * FontSize * (_wideGlyphEmScale - 1.0);
        var family = new FontFamily
        {
            Baseline = (_baselineY + wideBaselineShift) / FontSize,
            LineSpacing = _cellSize.Height / FontSize,
        };
        foreach (string name in FontFallbackResolver.WideFallbackFamilyNames)
        {
            family.FamilyMaps.Add(new FontFamilyMap
            {
                Unicode = FontFallbackResolver.WideUnicodeRanges,
                Target = name,
                Scale = _wideGlyphEmScale,
            });
        }

        family.FamilyMaps.Add(new FontFamilyMap { Target = FontFamily.Source });
        return family;
    }

    internal void UpdateSnapshot(AnsiTerminalBuffer.TerminalRenderSnapshot snapshot)
    {
        EnsureMetrics();
        // 選択は行番号で持つ。画面の内容が変わったあとに、選んでいた行が同じ内容のままか確かめるため、
        // 更新の前に選択の行の中身を覚えておく。
        var previousSelection = NormalizeSelection(_selection);
        var previousSelectedLines = SelectedLineSnapshots(previousSelection);

        // The maximum cell length (for the horizontal scroll extent) comes straight from the
        // lightweight value snapshots, so no LineLayout has to be built here. Layouts are produced
        // on demand by the cache when OnRender / selection / search ask for a specific line.
        _ambiguousAsWide = snapshot.AmbiguousWidthIsWide;
        _maxCellLength = _lines.SetSnapshot(snapshot.Lines, snapshot.AmbiguousWidthIsWide);

        _imageLineIndices.Clear();
        for (int index = 0; index < snapshot.Lines.Length; index++)
        {
            if (snapshot.Lines[index].Images is { Length: > 0 })
            {
                _imageLineIndices.Add(index);
            }
        }

        KeepSelectionOnlyIfUnchanged(previousSelection, previousSelectedLines, snapshot.Lines);
        CoerceSelection();
        CoerceKeyboardCursor();
        UpdateScrollMetrics();
        InvalidateVisual();
        NotifyAutomationTextChanged();
    }

    /// <summary>選択が指している行の中身（描き直しの前に取る）。選択が無いときは null。</summary>
    private AnsiTerminalBuffer.TerminalRenderLineSnapshot[]? SelectedLineSnapshots(TerminalTextRange? selection)
    {
        if (selection is not { IsEmpty: false } range)
        {
            return null;
        }

        int first = range.Start.LineIndex;
        int last = range.End.LineIndex;
        if (first < 0 || last >= _lines.Count)
        {
            return null;
        }

        var lines = new AnsiTerminalBuffer.TerminalRenderLineSnapshot[last - first + 1];
        for (int k = 0; k < lines.Length; k++)
        {
            lines[k] = _lines.GetSnapshot(first + k);
        }

        return lines;
    }

    /// <summary>
    /// 画面の内容が変わったとき、選んでいた行が同じ位置に同じ内容のまま残っていれば選択を残す。内容が変わった
    /// （スクロール・描き直しで行が動いた）ときは選択を外す。選択の枠だけが元の場所に残って別の文字を指すことを防ぐ。
    /// </summary>
    private void KeepSelectionOnlyIfUnchanged(
        TerminalTextRange? previous,
        AnsiTerminalBuffer.TerminalRenderLineSnapshot[]? selected,
        AnsiTerminalBuffer.TerminalRenderLineSnapshot[] lines)
    {
        if (previous is not { } range || selected is null)
        {
            return;
        }

        int first = range.Start.LineIndex;
        bool unchanged = first + selected.Length <= lines.Length;
        for (int k = 0; unchanged && k < selected.Length; k++)
        {
            unchanged = selected[k].ContentEquals(lines[first + k]);
        }

        if (unchanged)
        {
            return;
        }

        ClearSelection();
        _selectionAnchor = null;
        _selectionAnchorPoint = null;
    }

    internal void SetViewportFloor(Size size)
    {
        if (!_scrollState.SetViewportFloor(size.Width, size.Height))
        {
            return;
        }

        UpdateScrollMetrics();
        InvalidateMeasure();
        InvalidateVisual();
    }

    internal void SetCompositionFlow(TerminalCompositionFlow? flow)
    {
        if (flow is { IsEmpty: true })
        {
            flow = null;
        }

        if (flow == _compositionFlow)
        {
            return;
        }

        _compositionFlow = flow;
        InvalidateVisual();
    }

    internal void ClearCompositionFlow() => SetCompositionFlow(null);

    public void ClearSelection()
    {
        if (!_selection.HasValue)
        {
            return;
        }

        _selectionModel.ClearSelection();
        _keyboardAnchor = null;
        InvalidateVisual();
    }

    public bool MoveKeyboardCursor(Key key, bool extend)
    {
        if (_lines.Count == 0)
        {
            return false;
        }

        if (!extend)
        {
            _keyboardAnchor = null;
            _selection = null;
            _keyboardCursor = AdvanceKeyboardCursor(_keyboardCursor, key);
            InvalidateVisual();
            return true;
        }

        if (!_keyboardAnchor.HasValue)
        {
            TerminalTextPosition start = _selection.HasValue
                ? NormalizeSelection(_selection)!.Value.Start
                : _keyboardCursor;
            _keyboardAnchor = start;
            _keyboardCursor = _selection.HasValue ? NormalizeSelection(_selection)!.Value.End : start;
        }

        _keyboardCursor = AdvanceKeyboardCursor(_keyboardCursor, key);
        SelectRange(new TerminalTextRange(_keyboardAnchor.Value, _keyboardCursor));
        return true;
    }

    private TerminalTextPosition AdvanceKeyboardCursor(TerminalTextPosition pos, Key key)
    {
        switch (key)
        {
            case Key.Right:
            {
                int lineIndex = Math.Clamp(pos.LineIndex, 0, _lines.Count - 1);
                TerminalLineLayout line = _lines[lineIndex];
                if (pos.TextIndex < line.Text.Length)
                    return new TerminalTextPosition(lineIndex, pos.TextIndex + 1);
                if (lineIndex < _lines.Count - 1)
                    return new TerminalTextPosition(lineIndex + 1, 0);
                return pos;
            }
            case Key.Left:
            {
                int lineIndex = Math.Clamp(pos.LineIndex, 0, _lines.Count - 1);
                int textIndex = Math.Clamp(pos.TextIndex, 0, _lines[lineIndex].Text.Length);
                if (textIndex > 0)
                    return new TerminalTextPosition(lineIndex, textIndex - 1);
                if (lineIndex > 0)
                {
                    int prev = lineIndex - 1;
                    return new TerminalTextPosition(prev, _lines[prev].Text.Length);
                }
                return new TerminalTextPosition(lineIndex, textIndex);
            }
            case Key.Down:
            {
                int lineIndex = Math.Clamp(pos.LineIndex, 0, _lines.Count - 1);
                if (lineIndex < _lines.Count - 1)
                {
                    int next = lineIndex + 1;
                    return new TerminalTextPosition(next, Math.Min(pos.TextIndex, _lines[next].Text.Length));
                }
                return new TerminalTextPosition(lineIndex, Math.Min(pos.TextIndex, _lines[lineIndex].Text.Length));
            }
            case Key.Up:
            {
                int lineIndex = Math.Clamp(pos.LineIndex, 0, _lines.Count - 1);
                if (lineIndex > 0)
                {
                    int prev = lineIndex - 1;
                    return new TerminalTextPosition(prev, Math.Min(pos.TextIndex, _lines[prev].Text.Length));
                }
                return new TerminalTextPosition(0, Math.Min(pos.TextIndex, _lines[0].Text.Length));
            }
            default:
                return pos;
        }
    }

    public string GetSelectedText()
    {
        return TerminalSelectionSearchModel.ExtractText(
            SelectionLines,
            _selection,
            _blockSelectionMode,
            _blockAnchorCellColumn,
            _blockCurrentCellColumn,
            LineTextExpander);
    }

    /// <summary>
    /// For a line that stands in for hidden text (a folded command's summary), the text it stands
    /// for; null for an ordinary line. A plain-text copy of a selection over such a line copies the
    /// hidden text instead of the summary.
    /// </summary>
    internal Func<int, string?>? LineTextExpander { get; set; }

    /// <summary>Selects whole display lines <paramref name="startLine"/>..<paramref name="endLine"/>; test seam.</summary>
    internal void SelectLinesForTests(int startLine, int endLine)
    {
        int endLength = endLine < _lines.Count ? _lines[endLine].Text.Length : 0;
        SelectRange(new TerminalTextRange(
            new TerminalTextPosition(startLine, 0),
            new TerminalTextPosition(endLine, endLength)));
    }

    /// <summary>Whether the selection covers a line that <see cref="LineTextExpander"/> expands.</summary>
    internal bool SelectionCoversExpandedLine()
    {
        if (LineTextExpander is not { } expand || NormalizeSelection(_selection) is not { } range)
        {
            return false;
        }

        for (int lineIndex = range.Start.LineIndex; lineIndex <= range.End.LineIndex; lineIndex++)
        {
            if (expand(lineIndex) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private (int Left, int Right) GetBlockColumnRange() =>
        TerminalSelectionSearchModel.GetBlockColumns(_blockAnchorCellColumn, _blockCurrentCellColumn);

    /// <summary>
    /// 現在の選択範囲を「行ごとの装飾付きラン列」（各セルの表示文字＋解決済み前景/背景 RGB＋
    /// bold/italic/underline）として取り出す。色付きコピー（HTML/RTF）用の中間表現で、通常選択・
    /// 矩形選択の双方に対応する。選択が無ければ <c>null</c> を返す。
    /// </summary>
    internal StyledSelection? GetStyledSelection()
    {
        TerminalTextRange? selection = NormalizeSelection(_selection);
        if (!selection.HasValue)
        {
            return null;
        }

        TerminalTextRange range = selection.Value;
        (int Left, int Right) blockColumns = _blockSelectionMode ? GetBlockColumnRange() : default;

        var lines = new List<IReadOnlyList<StyledRun>>();
        for (int lineIndex = range.Start.LineIndex; lineIndex <= range.End.LineIndex; lineIndex++)
        {
            TerminalLineLayout line = _lines[lineIndex];
            int start;
            int end;
            if (_blockSelectionMode)
            {
                start = line.TextCellMap.GetTextIndex(blockColumns.Left);
                end = line.TextCellMap.GetTextIndex(blockColumns.Right);
            }
            else
            {
                start = lineIndex == range.Start.LineIndex ? range.Start.TextIndex : 0;
                end = lineIndex == range.End.LineIndex ? range.End.TextIndex : line.Text.Length;
            }

            start = Math.Clamp(start, 0, line.Text.Length);
            end = Math.Clamp(end, start, line.Text.Length);
            lines.Add(BuildStyledRuns(line, start, end));
        }

        Color background = (Background as SolidColorBrush)?.Color ?? DefaultBackgroundColor;
        Color foreground = (Foreground as SolidColorBrush)?.Color ?? DefaultForegroundColor;
        return new StyledSelection(lines, foreground, background);
    }

    // 1 行の [startTextIndex, endTextIndex) をセグメント境界で切り出し、各セグメントの解決済み
    // スタイルを持つ装飾付きランへ変換する。line.Text は各セグメント Text の連結なので、文字
    // オフセットを累積してテキストインデックス範囲と交差させる。
    private static List<StyledRun> BuildStyledRuns(TerminalLineLayout line, int startTextIndex, int endTextIndex)
    {
        var runs = new List<StyledRun>();
        if (endTextIndex <= startTextIndex)
        {
            return runs;
        }

        int charOffset = 0;
        foreach (TerminalLineSegmentLayout segment in line.Segments)
        {
            AnsiTerminalBuffer.TerminalRenderSegmentSnapshot snapshot = segment.Snapshot;
            int segStart = charOffset;
            int segEnd = charOffset + snapshot.Text.Length;
            charOffset = segEnd;

            int overlapStart = Math.Max(startTextIndex, segStart);
            int overlapEnd = Math.Min(endTextIndex, segEnd);
            if (overlapEnd <= overlapStart)
            {
                continue;
            }

            string text = line.Text.Substring(overlapStart, overlapEnd - overlapStart);
            runs.Add(new StyledRun(
                text,
                snapshot.Foreground,
                snapshot.Background,
                snapshot.Bold,
                snapshot.Italic,
                snapshot.UnderlineStyle != UnderlineStyle.None));
        }

        return runs;
    }

    public int CountMatches(string query, StringComparison comparison)
        => TerminalSelectionSearchModel.CountMatches(SelectionLines, query, comparison);

    /// <summary>
    /// バッファ全体から <paramref name="query"/> の一致をすべて列挙する（行頭→行末、上から下へ）。
    /// 同一行に複数あれば重なりなく順に返す。選択状態やスクロール位置は変更しない。
    /// </summary>
    public IReadOnlyList<TerminalMatch> FindMatches(string query, StringComparison comparison)
        => TerminalSelectionSearchModel.FindMatches(SelectionLines, query, comparison);

    /// <summary>Every row-local match of <paramref name="pattern"/> in the buffer.</summary>
    public IReadOnlyList<TerminalMatch> FindMatches(System.Text.RegularExpressions.Regex pattern)
        => TerminalSelectionSearchModel.FindMatches(SelectionLines, pattern);

    /// <summary>
    /// 指定位置の範囲を選択ハイライトし、その箇所までスクロールして可視化する
    /// （<see cref="FindMatches"/> で得た一致へジャンプする用途）。範囲は行内にクランプする。
    /// </summary>
    /// <returns>行インデックスが有効で選択できれば <c>true</c>。</returns>
    public bool SelectMatch(int lineIndex, int column, int length)
    {
        if (!TerminalSelectionSearchModel.TryCreateMatchRange(
            SelectionLines, lineIndex, column, length, out TerminalTextRange range))
        {
            return false;
        }
        SelectRange(range);
        return true;
    }

    public bool TrySelectNextMatch(string query, StringComparison comparison, bool forward, out bool wrapped)
    {
        if (!TerminalSelectionSearchModel.TryFindNext(
            SelectionLines, _selection, query, comparison, forward, out TerminalTextRange match, out wrapped))
        {
            return false;
        }
        SelectRange(match);
        return true;
    }

    public Rect GetCellRect(int lineIndex, int column)
    {
        EnsureMetrics();
        Thickness padding = Padding;
        return new Rect(
            padding.Left + (Math.Max(0, column) * _cellSize.Width),
            padding.Top + (Math.Max(0, lineIndex) * _cellSize.Height),
            _cellSize.Width,
            _cellSize.Height);
    }

    private double GetCellColumnFromPoint(Point point)
    {
        return CreateCoordinateMapper().GetCellColumn(point.X);
    }

    public bool TryGetTextPositionFromPoint(Point point, out int lineIndex, out int textIndex)
    {
        EnsureMetrics();
        if (_lines.Count == 0)
        {
            lineIndex = 0;
            textIndex = 0;
            return false;
        }

        TerminalSurfaceCoordinateMapper coordinates = CreateCoordinateMapper();
        lineIndex = coordinates.GetLineIndex(point.Y, _lines.Count);

        TerminalLineLayout line = _lines[lineIndex];
        textIndex = line.TextCellMap.GetTextIndex(coordinates.GetCellColumn(point.X));
        return true;
    }

    private TerminalSurfaceCoordinateMapper CreateCoordinateMapper()
    {
        Thickness padding = Padding;
        return new TerminalSurfaceCoordinateMapper(
            _cellSize.Width,
            _cellSize.Height,
            padding.Left,
            padding.Top,
            HorizontalOffset,
            VerticalOffset);
    }

    public void ScrollToLineEnd()
    {
        SetVerticalOffset(Math.Max(0, ExtentHeight - ViewportHeight));
    }

    public void LineUp()
    {
        MoveVertical(TerminalScrollDelta.LineBackward);
    }

    public void LineDown()
    {
        MoveVertical(TerminalScrollDelta.LineForward);
    }

    public void LineLeft()
    {
        MoveHorizontal(TerminalScrollDelta.LineBackward);
    }

    public void LineRight()
    {
        MoveHorizontal(TerminalScrollDelta.LineForward);
    }

    public void PageUp()
    {
        MoveVertical(TerminalScrollDelta.PageBackward);
    }

    public void PageDown()
    {
        MoveVertical(TerminalScrollDelta.PageForward);
    }

    public void PageLeft()
    {
        MoveHorizontal(TerminalScrollDelta.PageBackward);
    }

    public void PageRight()
    {
        MoveHorizontal(TerminalScrollDelta.PageForward);
    }

    private readonly TerminalWheelAccumulator _wheel = new();

    /// <summary>Scrolls by the distance the wheel turned: the system's lines per notch (or a page), in whole lines.</summary>
    public void ScrollByWheel(int delta)
    {
        EnsureMetrics();
        int linesPerNotch = SystemParameters.WheelScrollLines;
        if (linesPerNotch < 0)
        {
            // "One screen at a time" in the mouse settings.
            linesPerNotch = Math.Max(1, (int)(ViewportHeight / _cellSize.Height));
        }

        int lines = _wheel.Add(delta, linesPerNotch);
        if (lines != 0)
        {
            SetVerticalOffset(VerticalOffset - (lines * _cellSize.Height));
        }
    }

    public void MouseWheelUp()
    {
        MoveVertical(TerminalScrollDelta.WheelBackward, SystemParameters.WheelScrollLines);
    }

    public void MouseWheelDown()
    {
        MoveVertical(TerminalScrollDelta.WheelForward, SystemParameters.WheelScrollLines);
    }

    public void MouseWheelLeft()
    {
        MoveHorizontal(TerminalScrollDelta.WheelBackward, SystemParameters.WheelScrollLines);
    }

    public void MouseWheelRight()
    {
        MoveHorizontal(TerminalScrollDelta.WheelForward, SystemParameters.WheelScrollLines);
    }

    private void MoveHorizontal(TerminalScrollDelta delta, int wheelLines = 0)
    {
        EnsureMetrics();
        if (_scrollState.MoveHorizontal(delta, _cellSize.Width, wheelLines))
        {
            ScrollOwner?.InvalidateScrollInfo();
            InvalidateVisual();
        }
    }

    private void MoveVertical(TerminalScrollDelta delta, int wheelLines = 0)
    {
        EnsureMetrics();
        if (_scrollState.MoveVertical(delta, _cellSize.Height, wheelLines))
        {
            ScrollOwner?.InvalidateScrollInfo();
            InvalidateVisual();
        }
    }

    public void SetHorizontalOffset(double offset)
    {
        if (!_scrollState.SetHorizontalOffset(offset))
        {
            return;
        }

        ScrollOwner?.InvalidateScrollInfo();
        InvalidateVisual();
    }

    public void SetVerticalOffset(double offset)
    {
        if (!_scrollState.SetVerticalOffset(offset))
        {
            return;
        }

        ScrollOwner?.InvalidateScrollInfo();
        InvalidateVisual();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (!ReferenceEquals(visual, this))
        {
            return rectangle;
        }

        if (rectangle.IsEmpty)
        {
            return rectangle;
        }

        TerminalScrollMakeVisibleResult result = _scrollState.MakeVisible(new(
            rectangle.Left, rectangle.Top, rectangle.Width, rectangle.Height));
        if (result.HorizontalOffsetChanged || result.VerticalOffsetChanged)
        {
            ScrollOwner?.InvalidateScrollInfo();
            InvalidateVisual();
        }

        TerminalScrollRectangle visible = result.VisibleRectangle;
        return result.HasVisibleIntersection
            ? new Rect(visible.Left, visible.Top, visible.Width, visible.Height)
            : Rect.Empty;
    }

    protected override Size MeasureOverride(Size constraint)
    {
        EnsureMetrics();
        Size viewportSize = ResolveViewportSize(constraint);
        UpdateViewport(viewportSize);
        return new Size(
            double.IsInfinity(constraint.Width) ? ExtentWidth : Math.Max(constraint.Width, _scrollState.ViewportFloorWidth),
            double.IsInfinity(constraint.Height) ? ExtentHeight : Math.Max(constraint.Height, _scrollState.ViewportFloorHeight));
    }

    protected override Size ArrangeOverride(Size arrangeBounds)
    {
        EnsureMetrics();
        UpdateViewport(arrangeBounds);
        return arrangeBounds;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        EnsureMetrics();
        Thickness padding = Padding;
        Brush background = Background ?? DefaultBackgroundBrush;
        drawingContext.DrawRectangle(background, null, new Rect(new Point(0, 0), RenderSize));

        if (_lines.Count == 0 || _cellSize.Width <= 0 || _cellSize.Height <= 0)
        {
            // Nothing is painted, so no blinking run can be on screen — make sure the cadence isn't
            // left running from a previous frame that did have blink content.
            StopBlinkTimer();
            return;
        }

        double contentLeft = padding.Left - HorizontalOffset;
        double contentTop = padding.Top - VerticalOffset;
        TerminalScrollLineWindow lineWindow = _scrollState.GetLineWindow(
            _lines.Count, _cellSize.Height, padding.Top);
        int firstVisibleLine = lineWindow.FirstVisibleLine;
        int lastVisibleLine = lineWindow.LastVisibleLine;
        // A composition that wraps past the bottom row moves the whole screen up, as the shell's
        // own wrap would once the text is committed, so the lines below the view come into it.
        int compositionShiftRows = _compositionFlow?.ShiftRows ?? 0;
        if (compositionShiftRows > 0)
        {
            lastVisibleLine = Math.Min(_lines.Count - 1, lastVisibleLine + compositionShiftRows);
            drawingContext.PushTransform(new TranslateTransform(0, -compositionShiftRows * _cellSize.Height));
        }

        // Drop layouts that have scrolled out of view (plus a one-screen margin on each side so
        // small scrolls reuse them) to keep the cache bounded to roughly the viewport.
        _lines.TrimOutsideWindow(lineWindow.CacheStartLine, lineWindow.CacheEndLine);

        TerminalTextRange? selection = NormalizeSelection(_selection);
        bool sawBlinkingContent = false;

        // Painted in three passes rather than line by line, because an image spans several rows
        // downward from the single row it is anchored to. Cell backgrounds are opaque, so every
        // background in the viewport has to be laid down before any image is drawn - otherwise the
        // rows below the anchor would paint over the image's body as the loop reached them.
        for (int lineIndex = firstVisibleLine; lineIndex <= lastVisibleLine; lineIndex++)
        {
            if (IsCoveredByComposition(lineIndex))
            {
                continue;
            }

            TerminalLineLayout line = _lines[lineIndex];
            double top = contentTop + (lineIndex * _cellSize.Height);
            int halves = GetCompositionGapHalfCount(lineIndex);
            for (int half = 0; half < halves; half++)
            {
                int gapPushes = PushCompositionGapHalf(drawingContext, lineIndex, half, top, contentLeft);
                bool scaled = TryPushLineTransform(drawingContext, line, top, contentLeft);
                try
                {
                    DrawLineBackgrounds(drawingContext, line, top, contentLeft);
                }
                finally
                {
                    if (scaled) drawingContext.Pop();
                    PopTimes(drawingContext, gapPushes);
                }
            }
        }

        DrawImagesAnchoredAboveViewport(drawingContext, firstVisibleLine, contentTop, contentLeft);
        for (int lineIndex = firstVisibleLine; lineIndex <= lastVisibleLine; lineIndex++)
        {
            TerminalLineLayout line = _lines[lineIndex];
            if (line.Images.IsDefaultOrEmpty)
            {
                continue;
            }

            double top = contentTop + (lineIndex * _cellSize.Height);
            bool scaled = TryPushLineTransform(drawingContext, line, top, contentLeft);
            try
            {
                LineDrawable drawable = _lines.GetDrawable(lineIndex, BuildLineDrawable);
                for (int index = 0; index < drawable.ImageCommandCount; index++)
                {
                    drawable.Commands[index].Render(drawingContext, contentLeft, top);
                }
            }
            finally
            {
                if (scaled) drawingContext.Pop();
            }
        }

        for (int lineIndex = firstVisibleLine; lineIndex <= lastVisibleLine; lineIndex++)
        {
            if (IsCoveredByComposition(lineIndex))
            {
                continue;
            }

            TerminalLineLayout line = _lines[lineIndex];
            double top = contentTop + (lineIndex * _cellSize.Height);
            int halves = GetCompositionGapHalfCount(lineIndex);
            for (int half = 0; half < halves; half++)
            {
                int gapPushes = PushCompositionGapHalf(drawingContext, lineIndex, half, top, contentLeft);
                bool scaled = TryPushLineTransform(drawingContext, line, top, contentLeft);

                try
                {
                    DrawHighlights(drawingContext, line, top, contentLeft);
                    if (_blockSelectionMode && selection.HasValue)
                    {
                        DrawBlockSelection(drawingContext, selection.Value, lineIndex, top, contentLeft);
                    }
                    else
                    {
                        DrawSelection(drawingContext, selection, lineIndex, line, top, contentLeft);
                    }

                    LineDrawable drawable = _lines.GetDrawable(lineIndex, BuildLineDrawable);
                    for (int index = drawable.ImageCommandCount; index < drawable.Commands.Length; index++)
                    {
                        IDrawCommand command = drawable.Commands[index];
                        if (command.Blink)
                        {
                            sawBlinkingContent = true;
                            if (!_blinkTextVisible)
                            {
                                continue;
                            }
                        }

                        command.Render(drawingContext, contentLeft, top);
                    }

                    if (_hoveredOscLink is { } hoveredLink)
                    {
                        foreach (TerminalHyperlinkSegment segment in line.HyperlinkSegments)
                        {
                            if (ReferenceEquals(segment.Link, hoveredLink))
                            {
                                DrawHoverUnderline(drawingContext, segment.StartCell, segment.StartCell + segment.CellLength, top, contentLeft);
                            }
                        }
                    }
                    else if (_hoveredLink is { } hovered && hovered.Line == lineIndex)
                    {
                        DrawHoverUnderline(drawingContext, hovered.StartColumn, hovered.EndColumn, top, contentLeft);
                    }
                }
                finally
                {
                    if (scaled)
                    {
                        drawingContext.Pop();
                    }

                    PopTimes(drawingContext, gapPushes);
                }
            }
        }

        DrawHints(drawingContext, firstVisibleLine, lastVisibleLine, contentTop, contentLeft);
        if (compositionShiftRows > 0)
        {
            drawingContext.Pop();
        }

        UpdateBlinkTimer(sawBlinkingContent);
    }

    private int GetCompositionGapHalfCount(int lineIndex) =>
        _compositionFlow is { } flow && flow.Line == lineIndex ? 2 : 1;

    /// <summary>The rows below the cursor row that a wrapped composition runs over are left blank.</summary>
    private bool IsCoveredByComposition(int lineIndex) =>
        _compositionFlow is { } flow && lineIndex > flow.Line && lineIndex <= flow.Line + flow.EndRow;

    // The composition row is painted twice: once clipped to the cells left of the cursor, once
    // clipped to the cells from the cursor on and moved to where the composition ends (right on
    // the same row, or down onto the row it wrapped to). Returns how many pushes were made so the
    // caller can pop them.
    private int PushCompositionGapHalf(DrawingContext drawingContext, int lineIndex, int half, double top, double contentLeft)
    {
        if (_compositionFlow is not { } gap || gap.Line != lineIndex)
        {
            return 0;
        }

        // Generous vertical extent: the clip only has to split the row left/right, not crop glyphs.
        const double Far = 1_000_000;
        double splitX = contentLeft + (gap.Column * _cellSize.Width);
        double clipTop = top - _cellSize.Height;
        double clipHeight = _cellSize.Height * 3;
        if (half == 0)
        {
            drawingContext.PushClip(new RectangleGeometry(new Rect(splitX - Far, clipTop, Far, clipHeight)));
            return 1;
        }

        drawingContext.PushTransform(new TranslateTransform(
            (gap.EndColumn - gap.Column) * _cellSize.Width,
            gap.EndRow * _cellSize.Height));
        drawingContext.PushClip(new RectangleGeometry(new Rect(splitX, clipTop, Far, clipHeight)));
        return 2;
    }

    private static void PopTimes(DrawingContext drawingContext, int count)
    {
        for (int index = 0; index < count; index++)
        {
            drawingContext.Pop();
        }
    }

    // Double-width/double-height lines paint through a scale transform anchored at the line's
    // top-left. Returns whether a transform was pushed and therefore has to be popped.
    private bool TryPushLineTransform(
        DrawingContext drawingContext,
        TerminalLineLayout line,
        double top,
        double contentLeft)
    {
        double scaleX = line.LineSize == TerminalLineSize.DoubleWidth ? 2.0 : 1.0;
        double scaleY = line.LineSize is TerminalLineSize.DoubleHeightTop or TerminalLineSize.DoubleHeightBottom
            ? 2.0
            : 1.0;
        if (scaleX == 1.0 && scaleY == 1.0)
        {
            return false;
        }

        drawingContext.PushTransform(new ScaleTransform(scaleX, scaleY, contentLeft, top));
        return true;
    }

    // An image spans several rows downward from the single row it is anchored to, so once that row
    // scrolls above the viewport the main loop no longer visits it and the image would vanish
    // instead of being clipped at the top edge. Only the handful of rows that actually carry images
    // are revisited here, so this stays independent of how far the viewport has scrolled.
    private void DrawImagesAnchoredAboveViewport(
        DrawingContext drawingContext,
        int firstVisibleLine,
        double contentTop,
        double contentLeft)
    {
        foreach (int lineIndex in _imageLineIndices)
        {
            if (lineIndex >= firstVisibleLine)
            {
                break;
            }

            double top = contentTop + (lineIndex * _cellSize.Height);
            // Drawn straight from the value snapshot: materializing the layout of an off-screen line
            // would re-shape its text every frame for no visible benefit.
            foreach (TerminalImage image in _lines.GetSnapshot(lineIndex).Images ?? [])
            {
                if (!TryCreateImageCommand(image, out ImageCommand command) ||
                    top + command.Rect.Height <= 0)
                {
                    continue;
                }

                command.Render(drawingContext, contentLeft, top);
            }
        }
    }

    private void DrawHoverUnderline(DrawingContext drawingContext, int startColumn, int endColumn, double top, double contentLeft)
    {
        if (endColumn <= startColumn)
        {
            return;
        }

        double x1 = contentLeft + (startColumn * _cellSize.Width);
        double x2 = contentLeft + (endColumn * _cellSize.Width);
        double y = Math.Round(top + _cellSize.Height - 1.0) + 0.5; // crisp 1px line on the cell baseline
        var pen = new Pen(Foreground ?? DefaultForegroundBrush, 1.0);
        pen.Freeze();
        drawingContext.DrawLine(pen, new Point(x1, y), new Point(x2, y));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        Focus();
        if (!TryCreateTextPosition(e.GetPosition(this), out TerminalTextPosition position))
        {
            return;
        }

        // Ctrl+Click activates the link (URL/file path) under the pointer; Ctrl+drag carries it out
        // to another pane or app instead. The press only arms the link: it is activated on release
        // (OnMouseLeftButtonUp, or OnLostMouseCapture when TerminalTabView's PreviewMouseUp releases
        // the capture first) unless the pointer moved past the drag threshold in between. Either way
        // it doesn't interfere with plain-click/drag text selection.
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 &&
            TryGetHyperlink(position.LineIndex, position.TextIndex, out string? linkTarget) &&
            !string.IsNullOrEmpty(linkTarget))
        {
            _pendingLink = linkTarget;
            _pendingLinkPoint = e.GetPosition(this);
            CaptureMouse();
            e.Handled = true;
            return;
        }

        if (e.ClickCount >= 3)
        {
            _blockSelectionMode = false;
            SelectLine(position.LineIndex);
            _selectionAnchor = position;
            _selectionAnchorPoint = e.GetPosition(this);
            _selectionDragStarted = false;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 2)
        {
            _blockSelectionMode = false;
            SelectWord(position.LineIndex, position.TextIndex);
            _selectionAnchor = position;
            _selectionAnchorPoint = e.GetPosition(this);
            _selectionDragStarted = false;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        bool altDown = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        _blockSelectionMode = altDown;
        if (altDown)
        {
            _blockAnchorCellColumn = GetCellColumnFromPoint(e.GetPosition(this));
            _blockCurrentCellColumn = _blockAnchorCellColumn;
        }

        _selectionAnchor = position;
        _selectionAnchorPoint = e.GetPosition(this);
        _selectionDragStarted = false;
        _selection = new TerminalTextRange(position, position);
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    private void SelectWord(int lineIndex, int textIndex)
    {
        _keyboardAnchor = null;
        if (lineIndex < 0 || lineIndex >= _lines.Count)
        {
            return;
        }

        TerminalLineLayout line = _lines[lineIndex];
        string text = line.Text;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        textIndex = Math.Clamp(textIndex, 0, text.Length - 1);

        static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

        if (!IsWordChar(text[textIndex]))
        {
            SelectRange(new TerminalTextRange(
                new TerminalTextPosition(lineIndex, textIndex),
                new TerminalTextPosition(lineIndex, textIndex + 1)));
            return;
        }

        int start = textIndex;
        while (start > 0 && IsWordChar(text[start - 1]))
        {
            start--;
        }

        int end = textIndex;
        while (end < text.Length && IsWordChar(text[end]))
        {
            end++;
        }

        SelectRange(new TerminalTextRange(
            new TerminalTextPosition(lineIndex, start),
            new TerminalTextPosition(lineIndex, end)));
    }

    private void SelectLine(int lineIndex)
    {
        _keyboardAnchor = null;
        if (lineIndex < 0 || lineIndex >= _lines.Count)
        {
            return;
        }

        TerminalLineLayout line = _lines[lineIndex];
        SelectRange(new TerminalTextRange(
            new TerminalTextPosition(lineIndex, 0),
            new TerminalTextPosition(lineIndex, line.Text.Length)));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            // Plain hover (no drag): underline + hand-cursor the link under the pointer.
            UpdateHoveredLink(e.GetPosition(this));
            return;
        }

        if (_pendingLink is { } armedLink && _pendingLinkPoint is { } armedPoint)
        {
            Vector moved = e.GetPosition(this) - armedPoint;
            if (Math.Abs(moved.X) >= SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(moved.Y) >= SystemParameters.MinimumVerticalDragDistance)
            {
                ClearPendingLink();
                ReleaseMouseCapture();
                StartHyperlinkDrag(armedLink);
            }

            return;
        }

        // A drag is in progress — selection, not a link hover.
        SetHoveredLink(null);

        if (!_selectionAnchor.HasValue)
        {
            return;
        }

        Point currentPoint = e.GetPosition(this);
        if (!_selectionDragStarted && _selectionAnchorPoint.HasValue)
        {
            Vector delta = currentPoint - _selectionAnchorPoint.Value;
            _selectionDragStarted = Math.Abs(delta.X) >= SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(delta.Y) >= SystemParameters.MinimumVerticalDragDistance;
        }

        if (!TryCreateTextPosition(currentPoint, out TerminalTextPosition currentPosition))
        {
            return;
        }

        if (_blockSelectionMode)
        {
            _blockCurrentCellColumn = GetCellColumnFromPoint(currentPoint);
        }

        _selection = new TerminalTextRange(_selectionAnchor.Value, currentPosition);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (ActivatePendingLink())
        {
            ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        ReleaseMouseCapture();
        if (!_selectionAnchor.HasValue)
        {
            return;
        }

        // Hyperlink activation is handled on Ctrl+mouse-down (OnMouseLeftButtonDown), not here:
        // TerminalTabView releases the mouse capture in its PreviewMouseUp before this bubbling
        // handler runs, which clears _selectionAnchor — so the link gesture can't reliably fire here.
        TerminalTextRange? normalized = NormalizeSelection(_selection);
        if (!normalized.HasValue || normalized.Value.IsEmpty)
        {
            ClearSelection();
        }

        _selectionAnchor = null;
        _selectionAnchorPoint = null;
        _selectionDragStarted = false;
        // _blockSelectionMode is intentionally retained so drawing and copy continue to use block mode
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        // TerminalTabView's PreviewMouseUp releases the capture before OnMouseLeftButtonUp runs, so a
        // Ctrl+click usually completes here. Capture lost while the button is still down (another
        // window took it) is not a click — drop the armed link without opening it.
        if (Mouse.LeftButton == MouseButtonState.Released)
        {
            ActivatePendingLink();
        }
        else
        {
            ClearPendingLink();
        }

        _selectionAnchor = null;
        _selectionAnchorPoint = null;
        _selectionDragStarted = false;
        _blockSelectionMode = false;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        SetHoveredLink(null);
    }

    /// <summary>Underlines + hand-cursors the link under <paramref name="point"/>, or clears the hover.</summary>
    private void UpdateHoveredLink(Point point)
    {
        if (TryCreateTextPosition(point, out TerminalTextPosition position) &&
            TryGetHyperlinkMatch(position.LineIndex, position.TextIndex, out TerminalHyperlinkMatch match))
        {
            SetHoveredLink((position.LineIndex, match.StartColumn, match.EndColumn), match.Link);
            Cursor = Cursors.Hand;
        }
        else
        {
            SetHoveredLink(null);
            ClearValue(CursorProperty);
        }
    }

    private void SetHoveredLink((int Line, int StartColumn, int EndColumn)? value, TerminalHyperlink? oscLink = null)
    {
        if (_hoveredLink == value && ReferenceEquals(_hoveredOscLink, oscLink))
        {
            return;
        }

        _hoveredLink = value;
        _hoveredOscLink = value is null ? null : oscLink;
        InvalidateVisual();
    }

    /// <summary>The OSC 8 link currently hovered; test seam.</summary>
    internal TerminalHyperlink? HoveredOscLinkForTests => _hoveredOscLink;

    /// <summary>Hovers the given text position as the pointer would; test seam.</summary>
    internal void HoverTextPositionForTests(int lineIndex, int textIndex)
    {
        if (TryGetHyperlinkMatch(lineIndex, textIndex, out TerminalHyperlinkMatch match))
        {
            SetHoveredLink((lineIndex, match.StartColumn, match.EndColumn), match.Link);
        }
        else
        {
            SetHoveredLink(null);
        }
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (e.Property == FontFamilyProperty ||
            e.Property == FontSizeProperty ||
            e.Property == FontStretchProperty ||
            e.Property == FontStyleProperty ||
            e.Property == FontWeightProperty)
        {
            _metricsDirty = true;
            UpdateScrollMetrics();
            InvalidateVisual();
            return;
        }

        if (e.Property == BackgroundProperty ||
            e.Property == ForegroundProperty)
        {
            InvalidateVisual();
        }
    }

    private void DrawLineBackgrounds(DrawingContext drawingContext, TerminalLineLayout line, double top, double contentLeft)
    {
        // The surface has just been filled with its own background, which most cells share.
        Color? painted = (Background ?? DefaultBackgroundBrush) is SolidColorBrush { Opacity: 1.0, Color.A: 0xFF } solid
            ? solid.Color
            : null;
        foreach (TerminalLineSegmentLayout segment in line.Segments)
        {
            Color color = ResolveBackgroundColor(segment.Snapshot.Background);
            if (color == painted)
            {
                continue;
            }

            Rect rect = new(
                contentLeft + (segment.StartCell * _cellSize.Width),
                top,
                Math.Max(0, segment.Snapshot.CellLength * _cellSize.Width),
                _cellSize.Height);
            drawingContext.DrawRectangle(GetBrush(color), null, rect);
        }
    }

    // The glyph under a block cursor is redrawn inside the cursor in a contrasting colour, the way
    // other terminals invert the cell, instead of being left under a translucent plate. The commands
    // for the one segment involved are cached: the cursor element repaints on every blink.
    private (int Line, TerminalLineSegmentLayout Segment, Color Text, IDrawCommand[] Commands)? _cursorCellCommands;

    /// <summary>
    /// Paints the block cursor over the cell(s) at <paramref name="column"/> of rendered line
    /// <paramref name="lineIndex"/>: an opaque <paramref name="fill"/>, then the cell's glyph in
    /// whichever of the cell's own background or foreground stands out more against it. The
    /// drawing is in the cursor's coordinates (its top-left is the cell's top-left). Returns false
    /// when it cannot, so the caller can fall back to a plain plate.
    /// </summary>
    internal bool RenderCursorCell(DrawingContext drawingContext, int lineIndex, int column, Size size, Color fill)
    {
        EnsureMetrics();
        if (HighContrastMode || lineIndex < 0 || lineIndex >= _lines.Count ||
            _cellSize.Width <= 0 || _cellSize.Height <= 0)
        {
            return false;
        }

        TerminalLineLayout line = _lines[lineIndex];
        if (line.LineSize != TerminalLineSize.SingleWidth)
        {
            return false;
        }

        var cellRect = new Rect(new Point(0, 0), size);
        drawingContext.DrawRectangle(GetBrush(fill), null, cellRect);

        TerminalLineSegmentLayout? found = null;
        foreach (TerminalLineSegmentLayout segment in line.Segments)
        {
            if (column >= segment.StartCell && column < segment.StartCell + segment.Snapshot.CellLength)
            {
                found = segment;
                break;
            }
        }

        if (found is not { } cursorSegment || string.IsNullOrEmpty(cursorSegment.Snapshot.Text))
        {
            return true;
        }

        Color text = PickCursorTextColor(fill, cursorSegment.Snapshot.Background, cursorSegment.Snapshot.Foreground);
        IDrawCommand[] commands;
        if (_cursorCellCommands is { } cached &&
            cached.Line == lineIndex && cached.Segment == cursorSegment && cached.Text == text)
        {
            commands = cached.Commands;
        }
        else
        {
            ReleaseCursorCellCommands();
            var built = new List<IDrawCommand>();
            AppendSegmentCommands(built, cursorSegment with { Snapshot = cursorSegment.Snapshot with { Foreground = text } });
            commands = built.ToArray();
            _cursorCellCommands = (lineIndex, cursorSegment, text, commands);
        }

        drawingContext.PushClip(new RectangleGeometry(cellRect));
        try
        {
            double offsetX = -(column * _cellSize.Width);
            foreach (IDrawCommand command in commands)
            {
                command.Render(drawingContext, offsetX, 0);
            }
        }
        finally
        {
            drawingContext.Pop();
        }

        return true;
    }

    private void ReleaseCursorCellCommands()
    {
        if (_cursorCellCommands is { } cached)
        {
            _cursorCellCommands = null;
            DisposableResourceOwner.DisposeAllBestEffort(cached.Commands.OfType<IDisposable>());
        }
    }

    /// <summary>
    /// The cell's background is the usual choice (an inverted cell). When the cell is itself already
    /// inverted - an app drawing its own reverse-video cursor, as Claude Code does - its background is
    /// close to the cursor fill and its foreground reads better, so the one further from the fill wins.
    /// </summary>
    internal static Color PickCursorTextColor(Color fill, Color cellBackground, Color cellForeground)
    {
        double fillLuminance = RelativeLuminance(fill);
        return Math.Abs(RelativeLuminance(cellBackground) - fillLuminance) >=
            Math.Abs(RelativeLuminance(cellForeground) - fillLuminance)
            ? cellBackground
            : cellForeground;
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            double c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
    }

    private readonly TerminalHighlighter _highlighter = new();
    private readonly Dictionary<Color, Brush> _highlightBrushes = [];

    /// <summary>Text matching these rules gets a tinted background; an empty list turns highlighting off.</summary>
    public void SetHighlightRules(IReadOnlyList<TerminalHighlightRule> rules)
    {
        _highlighter.SetRules(rules);
        InvalidateVisual();
    }

    /// <summary>The highlight spans for a row's text; test seam.</summary>
    internal TerminalHighlightSpan[] GetHighlightSpansForTests(string text) => _highlighter.GetSpans(text);

    private void DrawHighlights(DrawingContext drawingContext, TerminalLineLayout line, double top, double contentLeft)
    {
        if (!_highlighter.HasRules)
        {
            return;
        }

        foreach (TerminalHighlightSpan span in _highlighter.GetSpans(line.Text))
        {
            int startColumn = line.TextCellMap.GetCellColumn(span.Start, preferTrailingEdge: false);
            int endColumn = line.TextCellMap.GetCellColumn(span.End, preferTrailingEdge: true);
            if (endColumn <= startColumn)
            {
                continue;
            }

            if (!_highlightBrushes.TryGetValue(span.Color, out Brush? brush))
            {
                // Tint rather than paint: the cell's own background and the text stay readable.
                Color tint = span.Color.A == 0xFF ? Color.FromArgb(0x60, span.Color.R, span.Color.G, span.Color.B) : span.Color;
                brush = new SolidColorBrush(tint);
                brush.Freeze();
                _highlightBrushes[span.Color] = brush;
            }

            drawingContext.DrawRectangle(
                brush,
                null,
                new Rect(
                    contentLeft + (startColumn * _cellSize.Width),
                    top,
                    (endColumn - startColumn) * _cellSize.Width,
                    _cellSize.Height));
        }
    }

    private void DrawSelection(
        DrawingContext drawingContext,
        TerminalTextRange? selection,
        int lineIndex,
        TerminalLineLayout line,
        double top,
        double contentLeft)
    {
        if (!selection.HasValue)
        {
            return;
        }

        TerminalTextRange range = selection.Value;
        if (lineIndex < range.Start.LineIndex || lineIndex > range.End.LineIndex)
        {
            return;
        }

        int startColumn = lineIndex == range.Start.LineIndex
            ? line.TextCellMap.GetCellColumn(range.Start.TextIndex, preferTrailingEdge: false)
            : 0;
        int endColumn = lineIndex == range.End.LineIndex
            ? line.TextCellMap.GetCellColumn(range.End.TextIndex, preferTrailingEdge: true)
            : line.CellLength;
        if (endColumn <= startColumn)
        {
            return;
        }

        Rect rect = new(
            contentLeft + (startColumn * _cellSize.Width),
            top,
            (endColumn - startColumn) * _cellSize.Width,
            _cellSize.Height);
        drawingContext.DrawRectangle(SelectionBackground ?? DefaultSelectionBrush, null, rect);
    }

    private void DrawBlockSelection(
        DrawingContext drawingContext,
        TerminalTextRange selection,
        int lineIndex,
        double top,
        double contentLeft)
    {
        if (lineIndex < selection.Start.LineIndex || lineIndex > selection.End.LineIndex)
        {
            return;
        }

        var (leftColumn, rightColumn) = GetBlockColumnRange();
        Rect rect = new(
            contentLeft + (leftColumn * _cellSize.Width),
            top,
            (rightColumn - leftColumn) * _cellSize.Width,
            _cellSize.Height);
        drawingContext.DrawRectangle(SelectionBackground ?? DefaultSelectionBrush, null, rect);
    }

    // Builds the cached, ready-to-paint commands for one line. Positions are relative to the line's
    // top-left (cell-based X, Y = 0); OnRender translates them by the current scroll/padding offsets.
    // The commands are shaped once and reused across repaints until the line content or font metrics
    // change, so OnRender no longer re-shapes every visible line on every frame.
    private LineDrawable BuildLineDrawable(TerminalLineLayout line)
    {
        var commands = new List<IDrawCommand>();
        try
        {
            foreach (TerminalLineSegmentLayout segment in line.Segments)
            {
                if (string.IsNullOrEmpty(segment.Snapshot.Text))
                {
                    continue;
                }

                AppendSegmentCommands(commands, segment);
            }

            // Images are pinned to a cell and never move the cursor, so the text of the rows they
            // cover keeps being painted; they go at the head of the command list to paint behind it.
            var images = new List<IDrawCommand>();
            foreach (TerminalImage image in line.Images)
            {
                if (TryCreateImageCommand(image, out ImageCommand command))
                {
                    images.Add(command);
                }
            }

            if (images.Count == 0)
            {
                return new LineDrawable(commands.ToArray(), imageCommandCount: 0);
            }

            int imageCommandCount = images.Count;
            images.AddRange(commands);
            return new LineDrawable(images.ToArray(), imageCommandCount);
        }
        catch
        {
            DisposableResourceOwner.RollBackBestEffort(commands.OfType<IDisposable>());
            throw;
        }
    }

    // One segment's paint commands, with every glyph locked to the cell grid: a grapheme cluster is
    // advanced by the number of cells the buffer gave it, never by the advance its font happens to
    // carry. Fonts disagree with the width table more often than they look like they would - HackGen
    // draws U+26A0, U+23BF and U+2713 full width while the table, and the program that laid out the
    // screen, count them as one cell each - and those glyphs live in the primary font, so nothing
    // about the font selection gives the disagreement away. Handing a whole segment to one
    // FormattedText therefore slid every character after such a glyph one cell right for the rest of
    // the line, while its background, selection and cursor stayed on the grid.
    private void AppendSegmentCommands(List<IDrawCommand> commands, TerminalLineSegmentLayout segment)
    {
        AnsiTerminalBuffer.TerminalRenderSegmentSnapshot snapshot = segment.Snapshot;
        string segText = snapshot.Text;
        Typeface primaryTypeface = snapshot.Italic ? _italicTypeface! : _typeface!;
        FontWeight fontWeight = snapshot.Bold ? FontWeights.SemiBold : FontWeights.Regular;
        Brush foreground = GetBrush(ResolveForegroundColor(snapshot.Foreground));
        bool blink = snapshot.Blink;
        double cellWidth = _cellSize.Width;
        double startX = segment.StartCell * cellWidth;

        // Ligatures deliberately leave the cell grid - joining -> into one glyph is the whole point -
        // so that path keeps shaping a safe primary-font run as a unit, decorations included.
        // Non-ASCII and width-sensitive segments must stay on the grid even when ligatures are on;
        // sending those through one FormattedText would reintroduce the same advance-width drift.
        FontFallbackResolver? fallback = _fontFallback;
        if (_fontLigaturesEnabled &&
            (IsLigatureSafeRun(segText, snapshot.CellLength) || RequiresTextShaping(segText)))
        {
            commands.Add(CreateRunCommand(
                segText, primaryTypeface, fontWeight, foreground,
                BuildDecorations(snapshot), startX, blink));
            return;
        }

        if (fallback is null || _primaryGlyphTypeface is null)
        {
            commands.Add(CreateRunCommand(
                segText, primaryTypeface, fontWeight, foreground,
                BuildDecorations(snapshot), startX, blink));
            return;
        }

        bool ambiguousAsWide = _ambiguousAsWide;
        bool italic = snapshot.Italic;
        bool bold = snapshot.Bold;
        bool ascii = TerminalTextCellMap.IsPrintableAscii(segText);
        int[] starts = ascii
            ? GetSequentialStarts(segText.Length)
            : StringInfo.ParseCombiningCharacters(segText);
        var glyphIndices = new List<ushort>();
        var advances = new List<double>();
        var offsets = new List<Point>();
        bool runHasOffsets = false;
        GlyphTypeface? runFont = null;
        double runEmSize = FontSize;
        double runX = startX;
        double x = startX;

        for (int i = 0; i < starts.Length; i++)
        {
            int elemStart = starts[i];
            int elemEnd = i + 1 < starts.Length ? starts[i + 1] : segText.Length;
            ReadOnlySpan<char> elem = segText.AsSpan(elemStart, elemEnd - elemStart);
            int cellSpan = ascii ? 1 : TerminalWidthCalculator.EstimateGraphemeWidth(elem, ambiguousAsWide);
            double advance = cellSpan * cellWidth;

            if (TryResolveGridGlyph(elem, primaryTypeface, italic, bold, fallback,
                    out GlyphTypeface? font, out ushort glyphIndex, out double naturalWidth))
            {
                // A glyph drawn wider than the cells it owns may reach over the blank cells that
                // follow it - they have nothing to hide, and terminal UIs put a space after a
                // leading symbol almost as a rule. Only what still does not fit is shrunk, and
                // either way the advance stays one cell so nothing downstream moves.
                double allottedWidth = advance;
                if (naturalWidth > allottedWidth * OversizeGlyphTolerance)
                {
                    allottedWidth = (cellSpan + CountFollowingBlankCells(segText, starts, i + 1)) * cellWidth;
                }

                if (naturalWidth > allottedWidth * OversizeGlyphTolerance)
                {
                    FlushRun();
                    commands.Add(new GlyphRunCommand(
                        font!, [glyphIndex], [advance], null, x, _baselineY, FontSize,
                        (float)_pixelsPerDip, foreground, allottedWidth / naturalWidth, _cellSize.Height / 2, blink));
                }
                else
                {
                    double emSize = FontSize;
                    double inset = 0;
                    if (cellSpan >= 2)
                    {
                        ResolveWideGlyphFit(naturalWidth, advance, out emSize, out inset);
                    }

                    if (glyphIndices.Count > 0 && (!ReferenceEquals(font, runFont) || emSize != runEmSize))
                    {
                        FlushRun();
                    }

                    if (glyphIndices.Count == 0)
                    {
                        runFont = font;
                        runEmSize = emSize;
                        runX = x;
                    }

                    glyphIndices.Add(glyphIndex);
                    advances.Add(advance);
                    offsets.Add(new Point(inset, 0));
                    runHasOffsets |= inset != 0;
                }
            }
            else
            {
                // Combining sequences, emoji sequences and codepoints no font on the list covers:
                // hand the cluster to FormattedText, which shapes and font-links it properly. It is
                // drawn on its own at its own cell, so whatever width it comes out at stays there.
                FlushRun();
                double room = cellSpan + CountFollowingBlankCells(segText, starts, i + 1);
                commands.Add(CreateClusterFallbackCommand(
                    elem.ToString(), primaryTypeface, italic, fontWeight, fallback, foreground, x,
                    room * cellWidth, blink));
            }

            x += advance;
        }

        FlushRun();
        AppendDecorationCommands(commands, snapshot, startX, snapshot.CellLength * cellWidth, foreground, blink);

        void FlushRun()
        {
            if (glyphIndices.Count == 0)
            {
                return;
            }

            // An enlarged glyph grows away from the baseline, mostly upwards. Lowering the baseline
            // by the share of the growth that sits above the em square's middle keeps the glyph
            // centred on the row it was centred on at the primary size.
            double baselineY = _baselineY +
                ((runFont!.Baseline - (runFont.Height / 2)) * (runEmSize - FontSize));
            commands.Add(new GlyphRunCommand(
                runFont, [.. glyphIndices], [.. advances], runHasOffsets ? [.. offsets] : null,
                runX, baselineY, runEmSize,
                (float)_pixelsPerDip, foreground, scale: 1.0, fitAnchorY: 0, blink));
            glyphIndices.Clear();
            advances.Clear();
            offsets.Clear();
            runHasOffsets = false;
            runFont = null;
        }
    }

    // How much a full-width glyph may be enlarged to fill its two cells. A cell is as wide as the
    // primary font's advance - 0.55 to 0.6 em for the usual programming fonts - so two of them
    // are 10 to 20 percent wider than the em square a CJK glyph is drawn on. Past this the cells
    // are unusually wide and the glyph is centred in what is left instead of growing further.
    private const double MaxWideGlyphGrowth = 1.25;

    // A glyph narrower than this share of the em is a half-width design that merely sits in a
    // two-cell slot (an ambiguous-width symbol counted as wide). Enlarging it would make it taller
    // than its neighbours for no gain in fit, so it is only centred.
    private const double FullWidthDesignThreshold = 0.65;

    /// <summary>
    /// Fits a glyph that is narrower than the cells it owns: a full-width design is enlarged until
    /// its em square spans them, and whatever room is still left is split evenly on both sides.
    /// Left at its natural size and origin, such a glyph sat against the left edge of its cells
    /// with all of the slack on its right, which read as a gap after every character.
    /// </summary>
    private void ResolveWideGlyphFit(double naturalWidth, double advance, out double emSize, out double inset)
    {
        emSize = FontSize;
        double width = naturalWidth;
        if (_wideGlyphEmScale > 1.0 &&
            naturalWidth >= FontSize * FullWidthDesignThreshold &&
            naturalWidth * _wideGlyphEmScale <= advance * OversizeGlyphTolerance)
        {
            emSize = FontSize * _wideGlyphEmScale;
            width = naturalWidth * _wideGlyphEmScale;
        }

        inset = Math.Max(0, (advance - width) / 2);
    }

    private static bool IsLigatureSafeRun(string text, int cellLength)
    {
        if (text.Length == 0 || text.Length != cellLength)
        {
            return false;
        }

        // The terminal width table gives every printable ASCII scalar one cell, and programming
        // fonts define their ASCII glyphs on one common advance. Unicode, combining marks, emoji,
        // and fallback fonts do not have that guarantee and therefore use the grid path above.
        foreach (char ch in text)
        {
            if (ch > 0x7F || char.IsControl(ch))
            {
                return false;
            }
        }

        return true;
    }

    // GlyphRun only consumes nominal glyph mappings. These scripts need the shaping engine to
    // form joining/contextual glyphs and, for the RTL ranges, to resolve visual order as well.
    // Keep this list conservative: a false positive retains correct shaping at the cost of giving
    // up programming-font ligatures for that segment, while a false negative corrupts the text.
    private static readonly (int Start, int End)[] ComplexShapingRanges =
    [
        (0x0590, 0x08FF), // Hebrew, Arabic, Syriac, Thaana, NKo and related RTL scripts
        (0x0900, 0x0FFF), // Indic, Thai, Lao and Tibetan scripts
        (0x1000, 0x109F), // Myanmar
        (0x10A00, 0x10A5F), // Kharoshthi
        (0x11000, 0x11FFF), // Brahmic and related Indic scripts
        (0x1200, 0x137F), // Ethiopic
        (0x1780, 0x17FF), // Khmer
        (0x1800, 0x18AF), // Mongolian
        (0x1A00, 0x1AAF), // Tai Tham and related scripts
        (0x1B00, 0x1BFF), // Balinese, Sundanese and Batak scripts
        (0x1C00, 0x1CFF), // Lepcha, Ol Chiki and related scripts
        (0x1E900, 0x1E95F), // Adlam
        (0x1EE00, 0x1EEFF), // Arabic mathematical alphabetic symbols
        (0xA800, 0xA87F), // Syloti Nagri and Phags-pa
        (0xFB1D, 0xFDFF), // Hebrew and Arabic presentation forms
        (0xFE70, 0xFEFF), // Arabic presentation forms
    ];

    private static bool RequiresTextShaping(string text)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            int value = rune.Value;
            foreach ((int start, int end) in ComplexShapingRanges)
            {
                if (value >= start && value <= end)
                {
                    return true;
                }
            }
        }

        return false;
    }

    // How far past its cells a glyph may reach before it is shrunk. Rounding between the cell
    // width (a measured, pixel-snapped FormattedText) and a font's own advance is worth a fraction
    // of a percent, so anything under a few percent is left alone.
    private const double OversizeGlyphTolerance = 1.02;

    /// <summary>
    /// Blank cells immediately after <paramref name="index"/> within the same segment - room an
    /// over-wide glyph can reach into without covering anything. Only this segment is looked at, so
    /// the space borrowed always carries this segment's own background.
    /// </summary>
    private static int CountFollowingBlankCells(string text, int[] starts, int index)
    {
        int cells = 0;
        for (int i = index; i < starts.Length; i++)
        {
            int start = starts[i];
            int end = i + 1 < starts.Length ? starts[i + 1] : text.Length;
            if (end - start != 1 || text[start] != ' ')
            {
                break;
            }

            cells++;
        }

        return cells;
    }

    /// <summary>
    /// Resolves a grapheme cluster to a single glyph that can be placed on the grid by index, along
    /// with the number of cells the font wants for it. Clusters that are not exactly one scalar
    /// value - combining sequences, emoji sequences, unpaired surrogates - are refused, because
    /// placing those correctly needs the shaping a raw glyph run does not do.
    /// </summary>
    private bool TryResolveGridGlyph(
        ReadOnlySpan<char> element,
        Typeface primaryTypeface,
        bool italic,
        bool bold,
        FontFallbackResolver fallback,
        out GlyphTypeface? font,
        out ushort glyphIndex,
        out double naturalWidth)
    {
        font = null;
        glyphIndex = 0;
        naturalWidth = 0;

        if (!TryGetSingleRune(element, out Rune rune))
        {
            return false;
        }

        var key = (rune.Value, italic, bold);
        if (!_gridGlyphs.TryGetValue(key, out (GlyphTypeface? Font, ushort Glyph, double Width) known))
        {
            known = ResolveGridGlyph(rune, primaryTypeface, italic, bold, fallback);
            _gridGlyphs[key] = known;
        }

        (font, glyphIndex, naturalWidth) = known;
        return font is not null;
    }

    private (GlyphTypeface? Font, ushort Glyph, double Width) ResolveGridGlyph(
        Rune rune,
        Typeface primaryTypeface,
        bool italic,
        bool bold,
        FontFallbackResolver fallback)
    {
        GlyphTypeface? resolved = fallback.Resolve(rune.Value);
        if (resolved is null)
        {
            return default;
        }

        GlyphTypeface? variant = ResolveGlyphVariant(resolved, primaryTypeface, italic, bold);
        GlyphTypeface use = variant is not null && variant.CharacterToGlyphMap.ContainsKey(rune.Value)
            ? variant
            : resolved;
        if (!use.CharacterToGlyphMap.TryGetValue(rune.Value, out ushort glyphIndex))
        {
            return default;
        }

        // GlyphTypeface.AdvanceWidths are normalized to the em square. Convert them to the same
        // DIPs used by GlyphRun's renderingEmSize before comparing against the terminal cell width.
        // Comparing normalized advances through the primary font loses precision when the cell width
        // came from FormattedText (Display mode and DPI rounding make the two values differ slightly).
        return (use, glyphIndex, use.AdvanceWidths[glyphIndex] * FontSize);
    }

    private static bool TryGetSingleRune(ReadOnlySpan<char> element, out Rune rune) =>
        Rune.DecodeFromUtf16(element, out rune, out int consumed) == System.Buffers.OperationStatus.Done &&
        consumed == element.Length;

    private static int[] GetSequentialStarts(int length)
    {
        var starts = new int[length];
        for (int index = 0; index < length; index++)
        {
            starts[index] = index;
        }

        return starts;
    }

    private GlyphTypeface? ResolveGlyphVariant(
        GlyphTypeface resolved,
        Typeface primaryTypeface,
        bool italic,
        bool bold)
    {
        var key = (resolved, italic, bold);
        if (_glyphVariants.TryGetValue(key, out GlyphTypeface? cached))
        {
            return cached;
        }

        Typeface typeface = ResolveTypeface(resolved, primaryTypeface, italic);
        if (bold)
        {
            typeface = new Typeface(typeface.FontFamily, typeface.Style, FontWeights.SemiBold, typeface.Stretch);
        }

        GlyphTypeface? variant = typeface.TryGetGlyphTypeface(out GlyphTypeface? glyphTypeface)
            ? glyphTypeface
            : null;
        _glyphVariants[key] = variant;
        return variant;
    }

    private IDrawCommand CreateClusterFallbackCommand(
        string element,
        Typeface primaryTypeface,
        bool italic,
        FontWeight fontWeight,
        FontFallbackResolver fallback,
        Brush foreground,
        double x,
        double allotted,
        bool blink)
    {
        GlyphTypeface? resolved = Rune.TryGetRuneAt(element, 0, out Rune first)
            ? fallback.Resolve(first.Value)
            : null;
        var formatted = new FormattedText(
            element,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            ResolveTypeface(resolved, primaryTypeface, italic),
            FontSize,
            foreground,
            _pixelsPerDip);
        formatted.SetFontWeight(fontWeight);

        double width = formatted.WidthIncludingTrailingWhitespace;
        double scale = width > allotted * OversizeGlyphTolerance && width > 0 ? allotted / width : 1.0;
        return new FormattedTextCommand(formatted, x, scale, _cellSize.Height / 2, blink);
    }

    // Underlines and their relatives used to ride along on the run's FormattedText, which meant they
    // drifted with it. They belong to the cells, not to the glyphs, so they are drawn across the
    // segment's own cell span - the same span its background rectangle covers.
    private void AppendDecorationCommands(
        List<IDrawCommand> commands,
        AnsiTerminalBuffer.TerminalRenderSegmentSnapshot snapshot,
        double x,
        double width,
        Brush foreground,
        bool blink)
    {
        if (snapshot.UnderlineStyle == UnderlineStyle.None && !snapshot.Strikethrough && !snapshot.Overline)
        {
            return;
        }

        GlyphTypeface metrics = _primaryGlyphTypeface!;
        double size = FontSize;

        if (snapshot.UnderlineStyle != UnderlineStyle.None)
        {
            Brush brush = snapshot.UnderlineColor is Color color
                ? GetBrush(ResolveForegroundColor(color))
                : foreground;
            double thickness = Math.Max(1.0, metrics.UnderlineThickness * size);
            double y = _baselineY - (metrics.UnderlinePosition * size);
            Pen pen = CreateDecorationPen(brush, thickness, snapshot.UnderlineStyle);
            commands.Add(new DecorationCommand(pen, x, width, y, blink));
            if (snapshot.UnderlineStyle == UnderlineStyle.Double)
            {
                commands.Add(new DecorationCommand(pen, x, width, y + thickness + 1, blink));
            }
        }

        if (snapshot.Strikethrough)
        {
            double thickness = Math.Max(1.0, metrics.StrikethroughThickness * size);
            commands.Add(new DecorationCommand(
                CreateDecorationPen(foreground, thickness, UnderlineStyle.Single),
                x,
                width,
                _baselineY - (metrics.StrikethroughPosition * size),
                blink));
        }

        if (snapshot.Overline)
        {
            double thickness = Math.Max(1.0, metrics.UnderlineThickness * size);
            commands.Add(new DecorationCommand(
                CreateDecorationPen(foreground, thickness, UnderlineStyle.Single),
                x,
                width,
                Math.Max(thickness / 2, _baselineY - (metrics.Baseline * size)),
                blink));
        }
    }

    private static Pen CreateDecorationPen(Brush brush, double thickness, UnderlineStyle style)
    {
        var pen = new Pen(brush, thickness)
        {
            DashStyle = style switch
            {
                UnderlineStyle.Dotted => DashStyles.Dot,
                UnderlineStyle.Dashed => DashStyles.Dash,
                _ => DashStyles.Solid
            }
        };
        if (pen.CanFreeze)
        {
            pen.Freeze();
        }

        return pen;
    }

    // Positions one image relative to its anchor line's top-left. Cells win over pixels; when only
    // one axis is given and the aspect ratio is preserved, the other is derived from the bitmap.
    private bool TryCreateImageCommand(TerminalImage image, out ImageCommand command)
    {
        command = null!;
        BitmapSource? bitmap = GetBitmap(image);
        if (bitmap is null)
        {
            return false;
        }

        if (image.Tile is { } tile)
        {
            command = CreateTileCommand(image, tile, bitmap);
            return true;
        }

        double width = image.WidthCells is int widthCells
            ? widthCells * _cellSize.Width
            : image.WidthPixels is int widthPixels
                ? widthPixels / _pixelsPerDip
                : bitmap.Width;
        double height = image.HeightCells is int heightCells
            ? heightCells * _cellSize.Height
            : image.HeightPixels is int heightPixels
                ? heightPixels / _pixelsPerDip
                : bitmap.Height;
        bool hasWidth = image.WidthCells.HasValue || image.WidthPixels.HasValue;
        bool hasHeight = image.HeightCells.HasValue || image.HeightPixels.HasValue;
        if (image.PreserveAspectRatio && hasWidth != hasHeight)
        {
            double aspect = bitmap.Width / Math.Max(1.0, bitmap.Height);
            if (hasWidth) height = width / aspect;
            else width = height * aspect;
        }

        if (image.ScaledWidthCells is double scaledWidth && image.ScaledHeightCells is double scaledHeight)
        {
            width = scaledWidth * _cellSize.Width;
            height = scaledHeight * _cellSize.Height;
        }

        command = new ImageCommand(
            bitmap,
            new Rect(image.Column * _cellSize.Width, 0, Math.Max(1, width), Math.Max(1, height)));
        return true;
    }

    // Kitty placeholders: the picture is fitted into the placement's box with its aspect ratio kept and
    // centred, and each run of placeholder cells is a window onto that box.
    private ImageCommand CreateTileCommand(TerminalImage image, TerminalImageTile tile, BitmapSource bitmap)
    {
        double boxWidth = tile.Columns * _cellSize.Width;
        double boxHeight = tile.Rows * _cellSize.Height;
        double scale = Math.Min(boxWidth / Math.Max(1, bitmap.PixelWidth), boxHeight / Math.Max(1, bitmap.PixelHeight));
        double width = bitmap.PixelWidth * scale;
        double height = bitmap.PixelHeight * scale;
        double x = image.Column * _cellSize.Width;
        return new ImageCommand(
            bitmap,
            new Rect(
                x - (tile.Column * _cellSize.Width) + ((boxWidth - width) / 2),
                (boxHeight - height) / 2 - (tile.Row * _cellSize.Height),
                width,
                height),
            new Rect(x, 0, (image.WidthCells ?? 1) * _cellSize.Width, _cellSize.Height));
    }

    private BitmapSource? GetBitmap(TerminalImage image)
    {
        if (_imageCache.TryGetValue(image.Data, out BitmapSource? cached))
        {
            TouchImageCacheEntry(image.Data);
            return cached;
        }

        BitmapSource? bitmap = null;
        try
        {
            if (image.DataKind == TerminalImageDataKind.Bgra32)
            {
                if (image.PixelWidth > 0 && image.PixelHeight > 0 &&
                    image.Data.Length == image.PixelWidth * image.PixelHeight * 4)
                {
                    bitmap = BitmapSource.Create(
                        image.PixelWidth, image.PixelHeight, 96, 96, PixelFormats.Bgra32, null, image.Data,
                        image.PixelWidth * 4);
                    bitmap.Freeze();
                }
            }
            else
            {
                using var stream = new MemoryStream(image.Data, writable: false);
                var decoded = new BitmapImage();
                decoded.BeginInit();
                decoded.CacheOption = BitmapCacheOption.OnLoad;
                decoded.StreamSource = stream;
                decoded.EndInit();
                decoded.Freeze();
                bitmap = decoded;
            }
        }
        catch (Exception) when (image.Data.Length <= TerminalImageData.MaxDecodedBytes)
        {
            // A malformed image must not take down the terminal renderer.
        }

        _imageCache[image.Data] = bitmap;
        _imageCacheOrder.Add(image.Data);
        _imageCacheBytes += EstimateBitmapBytes(bitmap);
        TrimImageCache();
        return bitmap;
    }

    // Decoded bitmaps are cached so scrolling does not re-decode, but a line scrolling out of the
    // layout cache does not evict its images, and a=p placements each get their own record. The
    // cache is therefore bounded by decoded size and evicted least-recently-used; a bitmap still
    // referenced by a live drawable stays alive through that reference, so eviction is safe.
    private void TouchImageCacheEntry(byte[] payload)
    {
        int index = _imageCacheOrder.LastIndexOf(payload);
        if (index < 0 || index == _imageCacheOrder.Count - 1)
        {
            return;
        }

        _imageCacheOrder.RemoveAt(index);
        _imageCacheOrder.Add(payload);
    }

    private void TrimImageCache()
    {
        while (_imageCacheBytes > MaxImageCacheBytes && _imageCacheOrder.Count > 1)
        {
            byte[] oldest = _imageCacheOrder[0];
            _imageCacheOrder.RemoveAt(0);
            if (_imageCache.Remove(oldest, out BitmapSource? evicted))
            {
                _imageCacheBytes -= EstimateBitmapBytes(evicted);
            }
        }
    }

    private static long EstimateBitmapBytes(BitmapSource? bitmap) =>
        bitmap is null ? 0 : (long)bitmap.PixelWidth * bitmap.PixelHeight * 4;

    // Builds a position-relative paint command for one same-font run. With ligatures enabled,
    // primary-font runs are shaped through TextFormatter (honoring OpenType liga/calt); wide and
    // fallback runs always use FormattedText so they keep exact cell-by-cell placement.
    private IDrawCommand CreateRunCommand(
        string text,
        Typeface typeface,
        FontWeight fontWeight,
        Brush foreground,
        TextDecorationCollection? decorations,
        double relativeX,
        bool blink)
    {
        if (_fontLigaturesEnabled)
        {
            TextLine line = FormatLigatureRun(text, typeface, fontWeight, foreground, decorations);
            return new TextLineCommand(line, relativeX, blink);
        }

        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            FontSize,
            foreground,
            _pixelsPerDip);
        formatted.SetFontWeight(fontWeight);
        if (decorations is not null)
        {
            formatted.SetTextDecorations(decorations);
        }

        return new FormattedTextCommand(formatted, relativeX, scale: 1.0, fitAnchorY: 0, blink);
    }

    private TextLine FormatLigatureRun(
        string text,
        Typeface typeface,
        FontWeight fontWeight,
        Brush foreground,
        TextDecorationCollection? decorations)
    {
        Typeface weighted = typeface.Weight == fontWeight
            ? typeface
            : new Typeface(typeface.FontFamily, typeface.Style, fontWeight, typeface.Stretch);
        var runProperties = new LigatureRunProperties(weighted, FontSize, _pixelsPerDip, foreground, decorations);
        var paragraphProperties = new LineParagraphProperties(runProperties);
        var source = new SingleRunTextSource(text, runProperties);
        _textFormatter ??= TextFormatter.Create(TextFormattingMode.Display);
        return _textFormatter.FormatLine(source, 0, LigatureParagraphWidth, paragraphProperties, null);
    }

    private const double LigatureParagraphWidth = 1_000_000.0;

    private Typeface ResolveTypeface(GlyphTypeface? glyphTypeface, Typeface primaryTypeface, bool italic)
    {
        if (glyphTypeface is null)
        {
            return primaryTypeface;
        }

        // Compared with the upright primary, which is what the fallback resolver hands out. The italic
        // typeface has a glyph typeface of its own, and missing the match here would look the primary
        // font up again by name - undoing TerminalFontCatalog's choice of file.
        if (ReferenceEquals(glyphTypeface, _primaryGlyphTypeface))
        {
            return primaryTypeface;
        }

        string familyName = glyphTypeface.FamilyNames.Values.FirstOrDefault()
            ?? glyphTypeface.Win32FamilyNames.Values.FirstOrDefault()
            ?? string.Empty;
        return new Typeface(
            new FontFamily(familyName),
            italic ? FontStyles.Italic : FontStyles.Normal,
            FontWeights.Regular,
            FontStretches.Normal);
    }

    private static TextDecorationCollection? BuildDecorations(AnsiTerminalBuffer.TerminalRenderSegmentSnapshot snapshot)
    {
        if (snapshot.UnderlineStyle == UnderlineStyle.None && !snapshot.Strikethrough && !snapshot.Overline)
        {
            return null;
        }

        var decorations = new TextDecorationCollection();
        if (snapshot.UnderlineStyle != UnderlineStyle.None)
        {
            AnsiTerminalBuffer.AddUnderlineDecorations(decorations, snapshot.UnderlineStyle, snapshot.UnderlineColor, snapshot.Foreground);
        }

        if (snapshot.Strikethrough) foreach (TextDecoration d in TextDecorations.Strikethrough) decorations.Add(d);
        if (snapshot.Overline) foreach (TextDecoration d in TextDecorations.OverLine) decorations.Add(d);
        return decorations;
    }

    private void EnsureMetrics()
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double pixelsPerDip = dpi.PixelsPerDip;
        if (!_metricsDirty &&
            TerminalScrollState.AreClose(_pixelsPerDip, pixelsPerDip) &&
            _typeface is not null)
        {
            return;
        }

        _pixelsPerDip = pixelsPerDip;
        _typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        _italicTypeface = new Typeface(FontFamily, FontStyles.Italic, FontWeight, FontStretch);
        _typeface.TryGetGlyphTypeface(out _primaryGlyphTypeface);
        _fontFallback = new FontFallbackResolver(_typeface);
        // Font metrics changed, so any glyphs shaped against the old typeface/size are stale.
        _lines.InvalidateDrawables();
        ReleaseCursorCellCommands();
        var text = new FormattedText(
            "W",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            _typeface,
            FontSize,
            Foreground ?? DefaultForegroundBrush,
            _pixelsPerDip);
        double measuredHeight = Math.Max(1.0, text.Height);
        _cellSize = new Size(
            Math.Max(1.0, text.WidthIncludingTrailingWhitespace),
            SnapToDevicePixelsUp(measuredHeight, dpi.DpiScaleY));
        _baselineY = text.Baseline;
        double wideEmScale = (2 * _cellSize.Width) / FontSize;
        _wideGlyphEmScale = wideEmScale > OversizeGlyphTolerance
            ? Math.Min(wideEmScale, MaxWideGlyphGrowth)
            : 1.0;
        _glyphVariants.Clear();
        _gridGlyphs.Clear();
        _metricsDirty = false;
    }

    private static double SnapToDevicePixelsUp(double value, double dpiScale)
    {
        if (!double.IsFinite(value) || value <= 0 || !double.IsFinite(dpiScale) || dpiScale <= 0)
        {
            return Math.Max(1.0, value);
        }

        return Math.Ceiling(value * dpiScale) / dpiScale;
    }

    private void UpdateViewport(Size size)
    {
        if (!_scrollState.SetViewport(size.Width, size.Height))
        {
            return;
        }

        // The extent height folds in the viewport's sub-row remainder, so recompute it whenever
        // the viewport size changes rather than only on snapshot/floor updates.
        UpdateScrollMetrics();
        ScrollOwner?.InvalidateScrollInfo();
    }

    private void UpdateScrollMetrics()
    {
        EnsureMetrics();
        Thickness padding = Padding;
        _scrollState.UpdateMetrics(new TerminalScrollContentMetrics(
            _maxCellLength,
            _lines.Count,
            _cellSize.Width,
            _cellSize.Height,
            padding.Left,
            padding.Top,
            padding.Right,
            padding.Bottom));
        if (!TerminalScrollState.AreClose(ExtentWidth, _lastReportedExtentWidth) ||
            !TerminalScrollState.AreClose(ExtentHeight, _lastReportedExtentHeight))
        {
            if (ScrollOwner is not null)
            {
                _lastReportedExtentWidth = ExtentWidth;
                _lastReportedExtentHeight = ExtentHeight;
                ScrollOwner.InvalidateScrollInfo();
            }
        }
    }

    private Size ResolveViewportSize(Size constraint)
    {
        (double width, double height) = _scrollState.ResolveViewport(constraint.Width, constraint.Height);
        return new Size(width, height);
    }

    private void CoerceSelection()
    {
        if (!_selection.HasValue)
        {
            return;
        }

        TerminalTextRange range = _selection.Value;
        if (_lines.Count == 0)
        {
            _selection = null;
            return;
        }

        _selection = new TerminalTextRange(
            CoerceTextPosition(range.Start),
            CoerceTextPosition(range.End));
    }

    private void CoerceKeyboardCursor()
    {
        _keyboardCursor = _lines.Count == 0
            ? new TerminalTextPosition(0, 0)
            : CoerceTextPosition(_keyboardCursor);
        if (_keyboardAnchor.HasValue)
        {
            _keyboardAnchor = _lines.Count == 0
                ? new TerminalTextPosition(0, 0)
                : CoerceTextPosition(_keyboardAnchor.Value);
        }
    }

    private TerminalTextPosition CoerceTextPosition(TerminalTextPosition position)
        => TerminalSelectionSearchModel.ClampPosition(SelectionLines, position);

    private void SelectRange(TerminalTextRange range)
    {
        _blockSelectionMode = false;
        _selection = NormalizeSelection(range);
        BringSelectionIntoView();
        InvalidateVisual();
    }

    internal void SelectRange(
        TerminalTextRange range,
        bool blockSelection,
        double blockAnchorCellColumn,
        double blockCurrentCellColumn)
    {
        _blockSelectionMode = blockSelection;
        _blockAnchorCellColumn = blockAnchorCellColumn;
        _blockCurrentCellColumn = blockCurrentCellColumn;
        _selection = NormalizeSelection(range);
        BringSelectionIntoView();
        InvalidateVisual();
    }

    private void BringSelectionIntoView()
    {
        TerminalTextRange? selection = NormalizeSelection(_selection);
        if (!selection.HasValue)
        {
            return;
        }

        TerminalTextRange range = selection.Value;
        if (range.Start.LineIndex >= _lines.Count)
        {
            return;
        }

        TerminalLineLayout line = _lines[range.Start.LineIndex];
        int startColumn = line.TextCellMap.GetCellColumn(range.Start.TextIndex, preferTrailingEdge: false);
        int endColumn = range.End.LineIndex == range.Start.LineIndex
            ? line.TextCellMap.GetCellColumn(range.End.TextIndex, preferTrailingEdge: true)
            : startColumn + 1;
        Rect startRect = GetCellRect(range.Start.LineIndex, startColumn);
        Rect endRect = GetCellRect(range.Start.LineIndex, Math.Max(startColumn + 1, endColumn));
        MakeVisible(this, new Rect(startRect.TopLeft, endRect.BottomRight));
    }

    private bool TryCreateTextPosition(Point point, out TerminalTextPosition position)
    {
        position = default;
        if (!TryGetTextPositionFromPoint(point, out int lineIndex, out int textIndex))
        {
            return false;
        }

        position = new TerminalTextPosition(lineIndex, textIndex);
        return true;
    }

    private bool TryGetHyperlink(int lineIndex, int textIndex, out string? target)
        => TryGetHyperlinkRegion(lineIndex, textIndex, out target, out _, out _);

    /// <summary>
    /// Whether a link (OSC 8 or a detected URL/file path) lies under <paramref name="point"/>.
    /// TerminalTabView asks this to keep Ctrl+click on a link local while the app has mouse
    /// reporting on (Claude Code, for one), instead of forwarding the click to the app.
    /// </summary>
    internal bool HasHyperlinkAt(Point point)
        => TryCreateTextPosition(point, out TerminalTextPosition position) &&
           TryGetHyperlink(position.LineIndex, position.TextIndex, out string? target) &&
           !string.IsNullOrEmpty(target);

    /// <summary>A Ctrl+press armed a link that the release (or a drag) has not consumed yet.</summary>
    internal bool HasPendingLink => _pendingLink is not null;

    /// <summary>
    /// Resolves the clickable target at a text position and the cell-column span it occupies on the
    /// line (used to draw the hover underline). Matches an OSC 8 hyperlink segment first, then a
    /// bare URL/file path detected in the plain text.
    /// </summary>
    private bool TryGetHyperlinkRegion(int lineIndex, int textIndex, out string? target, out int startColumn, out int endColumn)
    {
        target = null;
        startColumn = 0;
        endColumn = 0;
        if (!TryGetHyperlinkMatch(lineIndex, textIndex, out TerminalHyperlinkMatch match))
        {
            return false;
        }

        target = match.Target;
        startColumn = match.StartColumn;
        endColumn = match.EndColumn;
        return true;
    }

    private bool TryGetHyperlinkMatch(int lineIndex, int textIndex, out TerminalHyperlinkMatch match)
    {
        match = default;
        if (lineIndex < 0 || lineIndex >= _lines.Count)
        {
            return false;
        }

        TerminalLineLayout line = _lines[lineIndex];
        return TerminalHyperlinkDetector.TryResolve(
            line.Text,
            line.TextCellMap,
            line.HyperlinkSegments,
            textIndex,
            out match);
    }

    private static TerminalTextRange? NormalizeSelection(TerminalTextRange? selection)
        => TerminalSelectionSearchModel.Normalize(selection);

    private Brush GetBrush(Color color)
    {
        if (_brushCache.TryGetValue(color, out SolidColorBrush? brush))
        {
            return brush;
        }

        brush = CreateFrozenBrush(color);
        _brushCache[color] = brush;
        return brush;
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    // A line's shaped, position-relative paint commands, reused across repaints. Disposing it
    // releases any unmanaged text resources held by its commands (e.g. TextLine).
    private sealed class LineDrawable : IDisposable
    {
        private IDrawCommand[] _commands;

        public LineDrawable(IDrawCommand[] commands, int imageCommandCount)
        {
            _commands = commands;
            ImageCommandCount = imageCommandCount;
        }

        /// <summary>Images sit at the head of this list so they paint behind the line's text.</summary>
        public IDrawCommand[] Commands => _commands;

        /// <summary>
        /// How many leading entries of <see cref="Commands"/> are images. OnRender paints every
        /// visible line's backgrounds, then all images, then all text, so the two halves are
        /// rendered in separate passes.
        /// </summary>
        public int ImageCommandCount { get; }

        public void Dispose()
        {
            IDrawCommand[] commands = _commands;
            _commands = [];
            DisposableResourceOwner.DisposeAllBestEffort(commands.OfType<IDisposable>());
        }
    }

    // A single run's paint operation, positioned relative to its line's top-left. OnRender supplies
    // the current (offsetX, offsetY) to translate it into device coordinates.
    private interface IDrawCommand
    {
        // True when the run carries the SGR 5/6 blink attribute; OnRender skips it on the blink-off
        // phase so the text disappears and reappears on the shared cadence.
        bool Blink { get; }

        void Render(DrawingContext drawingContext, double offsetX, double offsetY);
    }

    private sealed class FormattedTextCommand(
        FormattedText text,
        double relativeX,
        double scale,
        double fitAnchorY,
        bool blink) : IDrawCommand
    {
        public bool Blink => blink;

        public void Render(DrawingContext drawingContext, double offsetX, double offsetY)
        {
            var origin = new Point(relativeX + offsetX, offsetY);
            if (scale >= 1.0)
            {
                drawingContext.DrawText(text, origin);
                return;
            }

            drawingContext.PushTransform(
                CreateFitTransform(scale, origin.X, fitAnchorY + offsetY));
            drawingContext.DrawText(text, origin);
            drawingContext.Pop();
        }
    }

    // Paints a run of glyphs at exact cell positions: the advance handed to each glyph is the cell
    // width the buffer assigned it, so nothing downstream of an odd glyph can drift. A glyph the
    // font draws wider than its cells arrives as a run of its own, with scale shrinking it back in.
    private sealed class GlyphRunCommand(
        GlyphTypeface typeface,
        ushort[] glyphIndices,
        double[] advanceWidths,
        Point[]? glyphOffsets,
        double relativeX,
        double baselineY,
        double emSize,
        float pixelsPerDip,
        Brush foreground,
        double scale,
        double fitAnchorY,
        bool blink) : IDrawCommand
    {
        private GlyphRun? _run;

        public bool Blink => blink;

        public void Render(DrawingContext drawingContext, double offsetX, double offsetY)
        {
            var origin = new Point(relativeX + offsetX, baselineY + offsetY);
            // The origin is what moves between repaints, and a GlyphRun bakes it in, so the run is
            // assembled here from the arrays that were the expensive part to work out. A line that
            // stays where it was (every other line, while one is being typed) hands over the same run.
            GlyphRun run = _run is { } last && last.BaselineOrigin == origin ? last : _run = new GlyphRun(
                typeface,
                bidiLevel: 0,
                isSideways: false,
                renderingEmSize: emSize,
                pixelsPerDip: pixelsPerDip,
                glyphIndices: glyphIndices,
                baselineOrigin: origin,
                advanceWidths: advanceWidths,
                glyphOffsets: glyphOffsets,
                characters: null,
                deviceFontName: null,
                clusterMap: null,
                caretStops: null,
                language: null);

            if (scale >= 1.0)
            {
                drawingContext.DrawGlyphRun(foreground, run);
                return;
            }

            drawingContext.PushTransform(CreateFitTransform(scale, origin.X, fitAnchorY + offsetY));
            drawingContext.DrawGlyphRun(foreground, run);
            drawingContext.Pop();
        }
    }

    private sealed class DecorationCommand(Pen pen, double relativeX, double width, double relativeY, bool blink)
        : IDrawCommand
    {
        public bool Blink => blink;

        public void Render(DrawingContext drawingContext, double offsetX, double offsetY)
        {
            double y = relativeY + offsetY;
            drawingContext.DrawLine(
                pen,
                new Point(relativeX + offsetX, y),
                new Point(relativeX + width + offsetX, y));
        }
    }

    // Shrinks an over-wide glyph into the cells it owns. The scale is uniform - squeezing only the
    // horizontal axis turns a warning triangle into a sliver - anchored at the left edge of the
    // cell so the glyph's width maps onto its span exactly, and vertically at the middle of the row
    // so the smaller glyph stays where the eye expects it instead of sinking to the baseline.
    private static Transform CreateFitTransform(double scale, double anchorX, double anchorY)
    {
        var transform = new ScaleTransform(scale, scale, anchorX, anchorY);
        transform.Freeze();
        return transform;
    }

    private sealed class TextLineCommand(TextLine line, double relativeX, bool blink) : IDrawCommand, IDisposable
    {
        public bool Blink => blink;

        public void Render(DrawingContext drawingContext, double offsetX, double offsetY)
            => line.Draw(drawingContext, new Point(relativeX + offsetX, offsetY), InvertAxes.None);

        public void Dispose() => line.Dispose();
    }

    private sealed class ImageCommand(BitmapSource image, Rect rect, Rect? clip = null) : IDrawCommand
    {
        public bool Blink => false;

        /// <summary>The area painted, relative to the anchor line.</summary>
        public Rect Rect => clip ?? rect;

        public void Render(DrawingContext drawingContext, double offsetX, double offsetY)
        {
            var target = new Rect(rect.X + offsetX, rect.Y + offsetY, rect.Width, rect.Height);
            if (clip is not { } area)
            {
                drawingContext.DrawImage(image, target);
                return;
            }

            var window = new RectangleGeometry(new Rect(area.X + offsetX, area.Y + offsetY, area.Width, area.Height));
            window.Freeze();
            drawingContext.PushClip(window);
            drawingContext.DrawImage(image, target);
            drawingContext.Pop();
        }
    }

    // Feeds a single styled run to TextFormatter.FormatLine, followed by an end-of-paragraph marker.
    private sealed class SingleRunTextSource(string text, TextRunProperties properties) : TextSource
    {
        public override TextRun GetTextRun(int textSourceCharacterIndex)
        {
            if (textSourceCharacterIndex >= text.Length)
            {
                return new TextEndOfParagraph(1);
            }

            return new TextCharacters(text, textSourceCharacterIndex, text.Length - textSourceCharacterIndex, properties);
        }

        public override TextSpan<CultureSpecificCharacterBufferRange> GetPrecedingText(int textSourceCharacterIndexLimit)
            => new(0, new CultureSpecificCharacterBufferRange(
                properties.CultureInfo,
                new CharacterBufferRange(string.Empty, 0, 0)));

        public override int GetTextEffectCharacterIndexFromTextSourceCharacterIndex(int textSourceCharacterIndex)
            => textSourceCharacterIndex;
    }

    private sealed class LineParagraphProperties(TextRunProperties defaultProperties) : TextParagraphProperties
    {
        public override FlowDirection FlowDirection => FlowDirection.LeftToRight;
        public override TextAlignment TextAlignment => TextAlignment.Left;
        public override double LineHeight => 0;
        public override bool FirstLineInParagraph => false;
        public override TextRunProperties DefaultTextRunProperties => defaultProperties;
        public override TextWrapping TextWrapping => TextWrapping.NoWrap;
        public override TextMarkerProperties? TextMarkerProperties => null;
        public override double Indent => 0;
    }

    private sealed class LigatureRunProperties : TextRunProperties
    {
        private static readonly TextRunTypographyProperties Typography = new LigatureTypographyProperties();

        private readonly Typeface _typeface;
        private readonly double _emSize;
        private readonly Brush _foreground;
        private readonly TextDecorationCollection? _decorations;

        public LigatureRunProperties(
            Typeface typeface,
            double emSize,
            double pixelsPerDip,
            Brush foreground,
            TextDecorationCollection? decorations)
        {
            _typeface = typeface;
            _emSize = emSize;
            _foreground = foreground;
            _decorations = decorations;
            PixelsPerDip = pixelsPerDip;
        }

        public override Typeface Typeface => _typeface;
        public override double FontRenderingEmSize => _emSize;
        public override double FontHintingEmSize => _emSize;
        public override TextDecorationCollection? TextDecorations => _decorations;
        public override Brush ForegroundBrush => _foreground;
        public override Brush? BackgroundBrush => null;
        public override CultureInfo CultureInfo => CultureInfo.CurrentCulture;
        public override TextEffectCollection? TextEffects => null;
        public override TextRunTypographyProperties TypographyProperties => Typography;
    }

    // OpenType feature set enabling programming-font ligatures: standard/contextual ligatures plus
    // contextual alternates (which fonts like FiraCode use to assemble multi-character glyphs). All
    // other features stay at their neutral defaults so glyph advances are otherwise unchanged.
    private sealed class LigatureTypographyProperties : TextRunTypographyProperties
    {
        public override bool StandardLigatures => true;
        public override bool ContextualLigatures => true;
        public override bool ContextualAlternates => true;
        public override bool DiscretionaryLigatures => false;
        public override bool HistoricalLigatures => false;
        public override bool HistoricalForms => false;
        public override bool Kerning => false;
        public override bool CapitalSpacing => false;
        public override bool CaseSensitiveForms => false;
        public override bool SlashedZero => false;
        public override bool MathematicalGreek => false;
        public override bool EastAsianExpertForms => false;
        public override int AnnotationAlternates => 0;
        public override int StandardSwashes => 0;
        public override int ContextualSwashes => 0;
        public override int StylisticAlternates => 0;
        public override FontFraction Fraction => FontFraction.Normal;
        public override FontVariants Variants => FontVariants.Normal;
        public override FontCapitals Capitals => FontCapitals.Normal;
        public override FontNumeralStyle NumeralStyle => FontNumeralStyle.Normal;
        public override FontNumeralAlignment NumeralAlignment => FontNumeralAlignment.Normal;
        public override FontEastAsianWidths EastAsianWidths => FontEastAsianWidths.Normal;
        public override FontEastAsianLanguage EastAsianLanguage => FontEastAsianLanguage.Normal;
        public override bool StylisticSet1 => false;
        public override bool StylisticSet2 => false;
        public override bool StylisticSet3 => false;
        public override bool StylisticSet4 => false;
        public override bool StylisticSet5 => false;
        public override bool StylisticSet6 => false;
        public override bool StylisticSet7 => false;
        public override bool StylisticSet8 => false;
        public override bool StylisticSet9 => false;
        public override bool StylisticSet10 => false;
        public override bool StylisticSet11 => false;
        public override bool StylisticSet12 => false;
        public override bool StylisticSet13 => false;
        public override bool StylisticSet14 => false;
        public override bool StylisticSet15 => false;
        public override bool StylisticSet16 => false;
        public override bool StylisticSet17 => false;
        public override bool StylisticSet18 => false;
        public override bool StylisticSet19 => false;
        public override bool StylisticSet20 => false;
    }

    private sealed class SelectionLineList(TerminalLineRenderCache<LineDrawable> lines) : IReadOnlyList<TerminalSelectionLine>
    {
        public int Count => lines.Count;

        public TerminalSelectionLine this[int index]
        {
            get
            {
                TerminalLineLayout line = lines[index];
                return new TerminalSelectionLine(line.Text, line.TextCellMap);
            }
        }

        public IEnumerator<TerminalSelectionLine> GetEnumerator()
        {
            for (int index = 0; index < Count; index++)
            {
                yield return this[index];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

}

/// <summary>Arguments of <see cref="TerminalSurfaceControl.HyperlinkDragStarting"/>.</summary>
public sealed class TerminalHyperlinkDragEventArgs(string target, DataObject data) : EventArgs
{
    /// <summary>The raw link text (OSC 8 URI, detected URL, or file path possibly with <c>:line[:col]</c>).</summary>
    public string Target { get; } = target;

    /// <summary>The data being dragged. Hosts may add formats to it.</summary>
    public DataObject Data { get; } = data;

    /// <summary>Set to <c>true</c> to not start the drag.</summary>
    public bool Cancel { get; set; }

    /// <summary>The link as Unicode text, plus <c>UniformResourceLocatorW</c> for web links so browsers accept it.</summary>
    public static DataObject CreateDefaultData(string target)
    {
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, target);
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            data.SetData("UniformResourceLocatorW", new System.IO.MemoryStream(System.Text.Encoding.Unicode.GetBytes(target + "\0")));
        }

        return data;
    }
}

public sealed class TerminalHyperlinkActivatedEventArgs(string target) : EventArgs
{
    /// <summary>
    /// The raw clickable text under the cursor — an OSC 8 hyperlink URI, a detected URL, or a
    /// detected file path (which may carry a <c>:line</c> or <c>:line:col</c> suffix). A host can
    /// inspect this to route the activation (e.g. open a URL in an in-app browser and a file path
    /// in an editor); otherwise the default behavior opens it with the OS shell via <c>Process.Start</c>.
    /// </summary>
    public string Target { get; } = target;

    /// <summary>
    /// Set to <c>true</c> in a <c>TerminalTabView.HyperlinkActivated</c> handler to suppress the
    /// default behavior (opening <see cref="Target"/> with the OS shell via <c>Process.Start</c>).
    /// </summary>
    public bool Handled { get; set; }
}
