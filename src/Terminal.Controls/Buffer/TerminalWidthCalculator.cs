using System.Text;

using Terminal.Unicode;

namespace Terminal.Buffer;

/// <summary>
/// Shared terminal-cell width calculations used by the buffer and renderer.
/// </summary>
internal static class TerminalWidthCalculator
{
    public static int GetWidth(Rune rune, bool ambiguousAsWide = false) =>
        UnicodeWidth.GetWidth(rune, ambiguousAsWide);

    public static int EstimateGraphemeWidth(ReadOnlySpan<char> element, bool ambiguousAsWide)
        // 画像の目印は私用領域の文字なので「曖昧な幅は全角」の設定では 2 桁に数えられるが、1 マスに 1 つと決まっている。
        => KittyPlaceholder.IsPlaceholder(element) ? 1 : UnicodeWidth.GetGraphemeWidth(element, ambiguousAsWide);
}
