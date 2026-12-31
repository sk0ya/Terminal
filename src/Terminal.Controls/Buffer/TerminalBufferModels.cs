using System.Runtime.InteropServices;
using System.Windows.Media;

namespace Terminal.Buffer;

internal enum TerminalLineSize
{
    SingleWidth,
    DoubleWidth,
    DoubleHeightTop,
    DoubleHeightBottom
}

internal sealed class TerminalLine
{
    public TerminalLine(int columns, TerminalStyle blankStyle)
    {
        _cells = new TerminalCell[columns];
        Array.Fill(_cells, TerminalCell.CreateBlank(blankStyle));
    }

    // どちらか一方だけを持つ：ふだんはマス、縮めた行（Pack）はバイト列。
    private TerminalCell[]? _cells;
    private byte[]? _packed;

    /// <summary>この行のマス。縮めてあった行は元に戻す（書き換えてよい配列を返すので、戻したまま持つ）。
    /// 読むだけなら <see cref="ReadCells"/>。</summary>
    public TerminalCell[] Cells => _cells ?? Unpack();

    /// <summary>桁数。縮めた行も元に戻さずに答える。</summary>
    public int Columns => _cells?.Length ?? TerminalPackedCells.ColumnsOf(_packed!);

    public bool IsPacked => _packed is not null;

    /// <summary>読むためだけのマス。縮めた行は縮めたまま、使い捨ての写しを返す。</summary>
    public ReadOnlySpan<TerminalCell> ReadCells() => _cells ?? TerminalPackedCells.Unpack(_packed!);

    /// <summary>マスを縮めて持つ（<see cref="TerminalPackedCells"/>）。画面を離れて書き換わらなくなった行にだけ使う。</summary>
    public void Pack()
    {
        if (_cells is null)
        {
            return;
        }

        _packed = TerminalPackedCells.Pack(_cells);
        _cells = null;
        ForgetScreenSnapshot();
    }

    public void CollectHyperlinkNumbers(HashSet<int> numbers)
    {
        if (_packed is not null)
        {
            TerminalPackedCells.CollectHyperlinkNumbers(_packed, numbers);
            return;
        }

        foreach (ref readonly TerminalCell cell in _cells.AsSpan())
        {
            if (cell.HyperlinkNumber != 0)
            {
                numbers.Add(cell.HyperlinkNumber);
            }
        }
    }

    private TerminalCell[] Unpack()
    {
        _cells = TerminalPackedCells.Unpack(_packed!);
        _packed = null;
        return _cells;
    }

    // ほとんどの行に画像は無いので、行ごとに空の一覧を持たない。
    public List<TerminalImage> Images => _images ??= [];
    public bool HasImages => _images is { Count: > 0 };
    private List<TerminalImage>? _images;

    private AnsiTerminalBuffer.TerminalRenderSegmentSnapshot[]? _renderSegments;
    private AnsiTerminalBuffer.TerminalRenderPalette? _renderSegmentsPalette;

    /// <summary>描く文字の並びを作って覚える。もう書き換わらない行（スクロールバック）でだけ呼ぶ。</summary>
    internal AnsiTerminalBuffer.TerminalRenderSegmentSnapshot[] GetRenderSegments(AnsiTerminalBuffer.TerminalRenderPalette palette)
    {
        if (_renderSegments is null || !ReferenceEquals(_renderSegmentsPalette, palette))
        {
            _renderSegments = TerminalLineSnapshotBuilder.CreateSnapshot(
                this, -1, showCursor: false, palette.ScreenReverse, palette.Foreground, palette.Background, palette.CursorAccent).Segments;
            _renderSegmentsPalette = palette;
        }

        return _renderSegments;
    }

    // 画面の行を最後に描いたときのマスの写しと、そのときのスナップショット。
    private TerminalCell[]? _drawnCells;
    private AnsiTerminalBuffer.TerminalRenderLineSnapshot _drawnSnapshot;
    private AnsiTerminalBuffer.TerminalRenderPalette? _drawnPalette;

    /// <summary>前に描いたときから何も変わっていなければ、そのときのスナップショットを返す。</summary>
    internal bool TryGetScreenSnapshot(
        AnsiTerminalBuffer.TerminalRenderPalette palette,
        out AnsiTerminalBuffer.TerminalRenderLineSnapshot snapshot)
    {
        snapshot = _drawnSnapshot;
        return _drawnPalette is not null && ReferenceEquals(_drawnPalette, palette) && !HasImages &&
            snapshot.LineSize == LineSize &&
            MemoryMarshal.AsBytes(_drawnCells.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(Cells.AsSpan()));
    }

    internal void RememberScreenSnapshot(
        AnsiTerminalBuffer.TerminalRenderPalette palette,
        AnsiTerminalBuffer.TerminalRenderLineSnapshot snapshot)
    {
        _drawnCells ??= new TerminalCell[Cells.Length];
        Cells.CopyTo(_drawnCells, 0);
        _drawnSnapshot = snapshot;
        _drawnPalette = palette;
    }

    /// <summary>画面を離れた行はマスの写しを持ち続けない（1 万行ぶんになる）。</summary>
    internal void ForgetScreenSnapshot()
    {
        _drawnCells = null;
        _drawnSnapshot = default;
        _drawnPalette = null;
    }

    /// <summary>Blanks this line for reuse as a new row (a row scrolled off a screen that keeps no
    /// scrollback), instead of allocating a fresh cell array for every scrolled row.</summary>
    public void Reset(TerminalStyle blankStyle)
    {
        Array.Fill(Cells, TerminalCell.CreateBlank(blankStyle));
        _images?.Clear();
        IsWrapped = false;
        LineSize = TerminalLineSize.SingleWidth;
        WrittenAtUtcTicks = 0;
    }
    /// <summary>この行の文字が次の行へ続いている（右端で折り返した）。書き換えると
    /// <see cref="IsWrapCertain"/> は外れる：シェルの出力で付いた印は、行末の空白の扱いで疑う。</summary>
    public bool IsWrapped
    {
        get => _isWrapped;
        set
        {
            _isWrapped = value;
            IsWrapCertain = false;
            IsPaddedAtEnd = false;
        }
    }

    /// <summary>
    /// 全角の文字が右端の 1 桁に収まらず次の行へ送られたので、右端の 1 桁は文字ではなく詰め物（conhost の
    /// DoubleBytePadded）。折り返し直しではこの桁を運ばない。運ぶと広げたときに「ツール 呼び出し」と空白が入る。
    /// </summary>
    public bool IsPaddedAtEnd { get; private set; }

    /// <summary>全角の文字を次の行へ送って右端を空けたまま折り返した行として印を付ける（続いているのは確か）。</summary>
    public void MarkWrappedWithPadding()
    {
        _isWrapped = true;
        IsWrapCertain = true;
        IsPaddedAtEnd = true;
    }

    /// <summary>
    /// 折り返しの印をこちらの折り返し直しで付けた（文字が続いているのが確か）。行末がちょうど空白でも
    /// 続いている扱いにする（<see cref="TerminalReflowCalculator.ContinuesOnNextRow"/>）。縁を引きずって幅を
    /// 少しずつ変えると、どこかの幅で単語の間の空白が右端に来る。それを「続いていない」と読むと、次の
    /// 折り返し直しで入力の行が切れていた。
    /// </summary>
    public bool IsWrapCertain { get; private set; }

    /// <summary>折り返しの印を、確かさも含めて <paramref name="source"/> から写す（行を複製するとき）。</summary>
    public void CopyWrapFrom(TerminalLine source)
    {
        _isWrapped = source._isWrapped;
        IsWrapCertain = source.IsWrapCertain;
        IsPaddedAtEnd = source.IsPaddedAtEnd;
    }

    /// <summary>折り返し直しで、文字が次の行へ続く行として印を付ける。</summary>
    public void MarkWrappedByReflow()
    {
        _isWrapped = true;
        IsWrapCertain = true;
    }

    private bool _isWrapped;
    public TerminalLineSize LineSize { get; set; }

    /// <summary>この行に最初に文字が書かれた時刻（UTC の Ticks）。0 は不明（まだ何も書かれていない・古い再生）。
    /// 折り返し直しでは論理行の先頭の行の値を引き継ぐ。</summary>
    public long WrittenAtUtcTicks { get; set; }
}

/// <summary>
/// 画面とスクロールバックの1マス。スクロールバック 10000 行×120 桁なら 120 万個並ぶので、大きさがそのまま
/// ターミナル1本ぶんのメモリになる（以前は書式を WPF の <see cref="Color"/> のまま持って 184 バイト、
/// 1本 200MB を超えていた）。書式は番号（<see cref="TerminalStyleTable"/>）にし、幅・継続の印と 1 つの int に詰めて 12 バイト。
/// </summary>
internal readonly record struct TerminalCell
{
    // 参照を持たない：文字は <see cref="TerminalCellText"/>、リンクは <see cref="TerminalHyperlinkTable"/> の番号。
    // マスの配列が参照を含まなければ GC は中を辿らない（スクロールバック 1 万行で 120 万マスある）。
    // 番号は同じ文字・同じリンクなら同じなので、既定の等価比較（欄どうし）は以前の文字列・参照の比較と一致する。
    private readonly int _text;
    private readonly int _link;
    // 書式の番号（TerminalStyleTable）・幅・継続の印を 1 つの int に詰める。下位 3 ビット＝幅、次の 1 ビット＝継続、
    // 残り＝書式の番号。書式を値のまま持つと詰め物込みで 32 バイト、こうすると 12 バイト。
    private readonly int _packed;

    private const int WidthMask = 0b111;
    private const int ContinuationBit = 1 << 3;
    private const int StyleShift = 4;

    public TerminalCell(string Text, TerminalStyle Style, TerminalHyperlink? Hyperlink, bool IsContinuation, int Width)
    {
        this.Text = Text;
        this.Style = Style;
        this.Hyperlink = Hyperlink;
        this.IsContinuation = IsContinuation;
        this.Width = Width;
    }

    public string Text
    {
        get => TerminalCellText.Get(_text);
        init => _text = TerminalCellText.Intern(value);
    }

    public TerminalStyle Style
    {
        get => TerminalStyleTable.Get(StyleId);
        init => _packed = (_packed & (WidthMask | ContinuationBit)) | (TerminalStyleTable.Intern(value) << StyleShift);
    }

    /// <summary>書式の番号（<see cref="TerminalStyleTable"/>）。同じ番号なら同じ書式。</summary>
    internal int StyleId => (int)((uint)_packed >> StyleShift);

    public TerminalHyperlink? Hyperlink
    {
        get => TerminalHyperlinkTable.Get(_link);
        init => _link = value?.Number ?? 0;
    }

    public bool IsContinuation
    {
        get => (_packed & ContinuationBit) != 0;
        init => _packed = value ? _packed | ContinuationBit : _packed & ~ContinuationBit;
    }

    /// <summary>マスの幅（0〜2。詰める都合で 0〜7 に丸める）。</summary>
    public int Width
    {
        get => _packed & WidthMask;
        init => _packed = (_packed & ~WidthMask) | Math.Clamp(value, 0, WidthMask);
    }

    /// <summary>文字の番号（<see cref="TerminalCellText"/>）。文字列を引かずに比べるときに使う。</summary>
    internal int TextId => _text;

    /// <summary>リンクの番号。0 はリンク無し。</summary>
    internal int HyperlinkNumber => _link;

    /// <summary>書式の番号・幅・継続の印を詰めた値（<see cref="TerminalPackedCells"/> がそのまま書く）。</summary>
    internal int Packed => _packed;

    /// <summary>番号から直に作る（<see cref="TerminalPackedCells"/> が読み戻すとき）。</summary>
    internal static TerminalCell FromNumbers(int text, int link, int packed) => new(text, link, packed);

    private TerminalCell(int text, int link, int packed)
    {
        _text = text;
        _link = link;
        _packed = packed;
    }

    /// <summary>この全角の文字のすぐ右に置かれる続きのマス。</summary>
    internal TerminalCell ContinuationOf() =>
        new(TerminalCellText.EmptyId, _link, (_packed & ~WidthMask) | ContinuationBit);

    /// <summary>Null, empty or a single space (any style): nothing of its own to show.</summary>
    internal bool HasBlankText => TerminalCellText.IsBlank(_text);

    /// <summary>画像の目印（<see cref="KittyPlaceholder"/>）のマス。文字としては見せず、写しにも空白で出す。</summary>
    internal bool IsImagePlaceholder =>
        TerminalCellText.IsCluster(_text) && KittyPlaceholder.IsPlaceholder(TerminalCellText.Get(_text));

    public static TerminalCell CreateBlank(TerminalStyle style) =>
        new(" ", style, Hyperlink: null, IsContinuation: false, Width: 1);
}

/// <summary>
/// マスの書式。色は ARGB を <see cref="uint"/> に、真偽値はビットに詰めて 16 バイトで持つ。
/// WPF の <see cref="Color"/> は scRGB の float と ColorContext まで抱えて 1 つ 40 バイトあり、
/// それを 3 つ値で持つと書式だけで 160 バイトになっていた。<see cref="Color"/> は取り出すときに作る
/// （端末の色は sRGB の ARGB しか来ないので、詰めても失うものは無い）。
/// 等価比較は詰めた値どうしで行われ、色が無い（null）ときは詰めた値も 0 に揃えるので、同じ書式は必ず等しい。
/// </summary>
internal readonly record struct TerminalStyle
{
    private const ushort BoldFlag = 1 << 0;
    private const ushort DimFlag = 1 << 1;
    private const ushort ItalicFlag = 1 << 2;
    private const ushort BlinkFlag = 1 << 3;
    private const ushort InverseFlag = 1 << 4;
    private const ushort InvisibleFlag = 1 << 5;
    private const ushort StrikethroughFlag = 1 << 6;
    private const ushort OverlineFlag = 1 << 7;
    private const ushort ProtectedFlag = 1 << 8;
    private const ushort HasForegroundFlag = 1 << 9;
    private const ushort HasBackgroundFlag = 1 << 10;
    private const ushort HasUnderlineColorFlag = 1 << 11;

    private readonly uint _foreground;
    private readonly uint _background;
    private readonly uint _underlineColor;
    private readonly ushort _flags;
    private readonly byte _underlineStyle;

    public static readonly TerminalStyle Default = new(
        null, null, false, false, false, UnderlineStyle.None, null, false, false, false, false, false, false);

    public TerminalStyle(
        Color? Foreground,
        Color? Background,
        bool Bold,
        bool Dim,
        bool Italic,
        UnderlineStyle UnderlineStyle,
        Color? UnderlineColor,
        bool Blink,
        bool Inverse,
        bool Invisible,
        bool Strikethrough,
        bool Overline,
        bool Protected)
    {
        this.Foreground = Foreground;
        this.Background = Background;
        this.Bold = Bold;
        this.Dim = Dim;
        this.Italic = Italic;
        this.UnderlineStyle = UnderlineStyle;
        this.UnderlineColor = UnderlineColor;
        this.Blink = Blink;
        this.Inverse = Inverse;
        this.Invisible = Invisible;
        this.Strikethrough = Strikethrough;
        this.Overline = Overline;
        this.Protected = Protected;
    }

    public Color? Foreground
    {
        get => UnpackColor(_foreground, HasForegroundFlag);
        init
        {
            _foreground = PackColor(value);
            _flags = WithFlag(_flags, HasForegroundFlag, value.HasValue);
        }
    }

    public Color? Background
    {
        get => UnpackColor(_background, HasBackgroundFlag);
        init
        {
            _background = PackColor(value);
            _flags = WithFlag(_flags, HasBackgroundFlag, value.HasValue);
        }
    }

    public Color? UnderlineColor
    {
        get => UnpackColor(_underlineColor, HasUnderlineColorFlag);
        init
        {
            _underlineColor = PackColor(value);
            _flags = WithFlag(_flags, HasUnderlineColorFlag, value.HasValue);
        }
    }

    public UnderlineStyle UnderlineStyle
    {
        get => (UnderlineStyle)_underlineStyle;
        init => _underlineStyle = (byte)value;
    }

    public bool Bold { get => Has(BoldFlag); init => _flags = WithFlag(_flags, BoldFlag, value); }
    public bool Dim { get => Has(DimFlag); init => _flags = WithFlag(_flags, DimFlag, value); }
    public bool Italic { get => Has(ItalicFlag); init => _flags = WithFlag(_flags, ItalicFlag, value); }
    public bool Blink { get => Has(BlinkFlag); init => _flags = WithFlag(_flags, BlinkFlag, value); }
    public bool Inverse { get => Has(InverseFlag); init => _flags = WithFlag(_flags, InverseFlag, value); }
    public bool Invisible { get => Has(InvisibleFlag); init => _flags = WithFlag(_flags, InvisibleFlag, value); }
    public bool Strikethrough { get => Has(StrikethroughFlag); init => _flags = WithFlag(_flags, StrikethroughFlag, value); }
    public bool Overline { get => Has(OverlineFlag); init => _flags = WithFlag(_flags, OverlineFlag, value); }
    public bool Protected { get => Has(ProtectedFlag); init => _flags = WithFlag(_flags, ProtectedFlag, value); }

    private bool Has(ushort flag) => (_flags & flag) != 0;

    private static ushort WithFlag(ushort flags, ushort flag, bool value) =>
        value ? (ushort)(flags | flag) : (ushort)(flags & ~flag);

    private static uint PackColor(Color? color) =>
        color is { } c ? ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B : 0;

    private Color? UnpackColor(uint argb, ushort hasFlag) =>
        Has(hasFlag) ? PackedColorCache.Get(argb) : null;
}

/// <summary>
/// 詰めた ARGB から <see cref="Color"/> を作り直す手間を省く小さな表。<see cref="Color.FromArgb"/> は
/// scRGB への変換で 1 色につき 3 回の累乗を計算し、描画は表示中の全マスの書式を毎回解決するので、
/// 同じ数色を何千回も作り直すことになる。端末に出る色は少数なので、直接写像の表で十分当たる。
/// 項目は不変の参照型にして、別スレッド（ホストのセッションごとのスレッド）が同時に引いても値が千切れない。
/// </summary>
internal static class PackedColorCache
{
    private const int SizeBits = 8;
    private static readonly Entry?[] Entries = new Entry?[1 << SizeBits];

    public static Color Get(uint argb)
    {
        int index = (int)((argb * 2654435761u) >> (32 - SizeBits));
        Entry? entry = Volatile.Read(ref Entries[index]);
        if (entry is not null && entry.Argb == argb)
        {
            return entry.Color;
        }

        Color color = Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        Volatile.Write(ref Entries[index], new Entry(argb, color));
        return color;
    }

    private sealed class Entry(uint argb, Color color)
    {
        public uint Argb { get; } = argb;
        public Color Color { get; } = color;
    }
}
