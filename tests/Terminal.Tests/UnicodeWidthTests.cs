using System.Text;

using Terminal.Unicode;

namespace Terminal.Tests;

public sealed class UnicodeWidthTests
{
    [Theory]
    [InlineData('A', 1)]
    [InlineData('Z', 1)]
    [InlineData(' ', 1)]
    [InlineData('0', 1)]
    public void AsciiChars_AreWidth1(char ch, int expected)
    {
        Assert.Equal(expected, UnicodeWidth.GetWidth(new Rune(ch)));
    }

    [Theory]
    [InlineData(0x3042, 2)]  // あ (Hiragana)
    [InlineData(0x4E2D, 2)]  // 中 (CJK)
    [InlineData(0xAC00, 2)]  // 가 (Hangul)
    [InlineData(0xFF21, 2)]  // Ａ (Fullwidth)
    [InlineData(0x1F600, 2)] // 😀 (Emoji)
    [InlineData(0x1F1EF, 2)] // 🇯 (Regional Indicator J)
    [InlineData(0x1FAE9, 2)] // Unicode 17.0 emoji (face with bags under eyes)
    public void WideChars_AreWidth2(int codepoint, int expected)
    {
        Assert.Equal(expected, UnicodeWidth.GetWidth(new Rune(codepoint)));
    }

    [Theory]
    [InlineData(0x0301)]  // Combining Acute Accent
    [InlineData(0x200D)]  // ZWJ
    [InlineData(0xFE0F)]  // VS16 (Emoji presentation)
    [InlineData(0x1F3FB)] // Skin tone modifier
    public void ZeroWidthChars_AreWidth0(int codepoint)
    {
        Assert.Equal(0, UnicodeWidth.GetWidth(new Rune(codepoint)));
    }

    [Theory]
    [InlineData(0x00AE, 1)]  // ® (Registered Sign) — Narrow by default
    [InlineData(0x0391, 1)]  // Α (Greek Alpha) — Narrow by default
    [InlineData(0x20AC, 1)]  // € (Euro) — Narrow by default
    [InlineData(0x2192, 1)]  // → (Arrow) — Narrow by default
    [InlineData(0x2460, 1)]  // ① (Enclosed 1) — Narrow by default
    [InlineData(0x25A0, 1)]  // ■ (Black square) — Narrow by default
    public void AmbiguousChars_DefaultToWidth1(int codepoint, int expected)
    {
        Assert.Equal(expected, UnicodeWidth.GetWidth(new Rune(codepoint)));
    }

[Fact]
    public void GeneratedDataIsPinnedToUnicode17()
    {
        Assert.Equal("17.0.0", UnicodeWidthData.UnicodeVersion);
    }
}
