using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace Terminal.Buffer;

/// <summary>
/// Kitty Graphics の Unicode placeholder（U+10EEEE）を読む。placeholder は「画像のこの行・この桁をここに出す」という目印の
/// 文字で、行・桁・画像 ID の上位 8 ビットを結合文字で、ID の下位 24 ビットを文字色で運ぶ。ふつうの文字としてマスに
/// 残るので、スクロールや描き直しにはマスごと付いていく。
/// </summary>
internal static class KittyPlaceholder
{
    /// <summary>U+10EEEE の UTF-16。</summary>
    public const string Text = "\uDBFB\uDEEE";

    // kitty の gen/rowcolumn-diacritics.txt の並び。並び順が値（0〜296）なので、足し引きや並べ替えをしない。
    private const string DiacriticCodes =
        "0305 030D 030E 0310 0312 033D 033E 033F 0346 034A 034B 034C 0350 0351 0352 0357 035B 0363 0364 0365 " +
        "0366 0367 0368 0369 036A 036B 036C 036D 036E 036F 0483 0484 0485 0486 0487 0592 0593 0594 0595 0597 " +
        "0598 0599 059C 059D 059E 059F 05A0 05A1 05A8 05A9 05AB 05AC 05AF 05C4 0610 0611 0612 0613 0614 0615 " +
        "0616 0617 0657 0658 0659 065A 065B 065D 065E 06D6 06D7 06D8 06D9 06DA 06DB 06DC 06DF 06E0 06E1 06E2 " +
        "06E4 06E7 06E8 06EB 06EC 0730 0732 0733 0735 0736 073A 073D 073F 0740 0741 0743 0745 0747 0749 074A " +
        "07EB 07EC 07ED 07EE 07EF 07F0 07F1 07F3 0816 0817 0818 0819 081B 081C 081D 081E 081F 0820 0821 0822 " +
        "0823 0825 0826 0827 0829 082A 082B 082C 082D 0951 0953 0954 0F82 0F83 0F86 0F87 135D 135E 135F 17DD " +
        "193A 1A17 1A75 1A76 1A77 1A78 1A79 1A7A 1A7B 1A7C 1B6B 1B6D 1B6E 1B6F 1B70 1B71 1B72 1B73 1CD0 1CD1 " +
        "1CD2 1CDA 1CDB 1CE0 1DC0 1DC1 1DC3 1DC4 1DC5 1DC6 1DC7 1DC8 1DC9 1DCB 1DCC 1DD1 1DD2 1DD3 1DD4 1DD5 " +
        "1DD6 1DD7 1DD8 1DD9 1DDA 1DDB 1DDC 1DDD 1DDE 1DDF 1DE0 1DE1 1DE2 1DE3 1DE4 1DE5 1DE6 1DFE 20D0 20D1 " +
        "20D4 20D5 20D6 20D7 20DB 20DC 20E1 20E7 20E9 20F0 2CEF 2CF0 2CF1 2DE0 2DE1 2DE2 2DE3 2DE4 2DE5 2DE6 " +
        "2DE7 2DE8 2DE9 2DEA 2DEB 2DEC 2DED 2DEE 2DEF 2DF0 2DF1 2DF2 2DF3 2DF4 2DF5 2DF6 2DF7 2DF8 2DF9 2DFA " +
        "2DFB 2DFC 2DFD 2DFE 2DFF A66F A67C A67D A6F0 A6F1 A8E0 A8E1 A8E2 A8E3 A8E4 A8E5 A8E6 A8E7 A8E8 A8E9 " +
        "A8EA A8EB A8EC A8ED A8EE A8EF A8F0 A8F1 AAB0 AAB2 AAB3 AAB7 AAB8 AABE AABF AAC1 FE20 FE21 FE22 FE23 " +
        "FE24 FE25 FE26 10A0F 10A38 1D185 1D186 1D187 1D188 1D189 1D1AA 1D1AB 1D1AC 1D1AD 1D242 1D243 1D244";

    private static readonly FrozenDictionary<int, int> s_values = DiacriticCodes
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select((code, index) => (Code: int.Parse(code, NumberStyles.HexNumber, CultureInfo.InvariantCulture), Index: index))
        .ToFrozenDictionary(item => item.Code, item => item.Index);

    public static bool IsPlaceholder(ReadOnlySpan<char> text) => text.StartsWith(Text, StringComparison.Ordinal);

    /// <summary>1 マスの目印が指すもの。続きのマスは左のマスから値を引き継ぐので、行の左から順に読む。</summary>
    /// <param name="Foreground">文字色（画像 ID の下位 24 ビット）。引き継ぎの条件に使う。</param>
    /// <param name="UnderlineColor">下線の色（配置の ID）。引き継ぎの条件に使う。</param>
    public readonly record struct Position(
        int Row, int Column, int HighByte, System.Windows.Media.Color? Foreground, System.Windows.Media.Color? UnderlineColor);

    /// <summary>目印のマスを読む。<paramref name="left"/> はすぐ左のマス（目印でなければ null）。</summary>
    public static Position Read(ReadOnlySpan<char> text, in TerminalStyle style, Position? left)
    {
        Span<int> values = stackalloc int[3];
        int count = 0;
        foreach (Rune rune in text[Text.Length..].EnumerateRunes())
        {
            if (count == values.Length || !s_values.TryGetValue(rune.Value, out int value))
            {
                break;
            }

            values[count++] = value;
        }

        Position? source = left is { } previous &&
            previous.Foreground == style.Foreground && previous.UnderlineColor == style.UnderlineColor
            ? previous
            : null;
        int row = count > 0 ? values[0] : source?.Row ?? 0;
        if (source?.Row != row)
        {
            source = null;
        }

        int column = count > 1 ? values[1] : source is { } same ? same.Column + 1 : 0;
        int highByte = count > 2
            ? values[2] & 0xFF
            : source is { } adjacent && adjacent.Column + 1 == column ? adjacent.HighByte : 0;
        return new Position(row, column, highByte, style.Foreground, style.UnderlineColor);
    }
}
