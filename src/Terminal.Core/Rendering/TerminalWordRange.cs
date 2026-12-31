using System.Text.RegularExpressions;

namespace Terminal.Rendering;

/// <summary>ダブルクリックで選ぶ範囲。パス・ブランチ名・<c>--option</c>・URL を途中で切らずに 1 語とみなす。</summary>
internal static class TerminalWordRange
{
    // iTerm2 の既定（/-+\~_.）に、パッケージ名の @ と %APPDATA% の % を足したもの。
    private const string Joiners = @"_-./\~+@%";

    private static readonly Regex Url = new(
        @"\b(?:https?|ftp|file)://[^\s<>""'`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary><paramref name="index"/> の文字を含む語の範囲（終わりは含まない）。語でない文字ならその 1 文字。</summary>
    public static (int Start, int End) At(string text, int index)
    {
        foreach (Match url in Url.Matches(text))
        {
            int urlEnd = TrimEnd(text, url.Index, url.Index + url.Length, ".,;:!?)]}");
            if (index >= url.Index && index < urlEnd)
            {
                return (url.Index, urlEnd);
            }
        }

        if (!IsWordChar(text[index]))
        {
            return (index, index + 1);
        }

        int start = index;
        while (start > 0 && IsWordChar(text[start - 1]))
        {
            start--;
        }

        int end = index + 1;
        while (end < text.Length && IsWordChar(text[end]))
        {
            end++;
        }

        // C:\… のドライブ名は「:」の手前に 1 文字だけある。
        if (start >= 2 && text[start] is '\\' or '/' && text[start - 1] == ':' && char.IsAsciiLetter(text[start - 2]) &&
            (start == 2 || !IsWordChar(text[start - 3])))
        {
            start -= 2;
        }
        else if (end - start == 1 && char.IsAsciiLetter(text[start]) && end + 1 < text.Length &&
                 text[end] == ':' && text[end + 1] is '\\' or '/')
        {
            end++;
            while (end < text.Length && IsWordChar(text[end]))
            {
                end++;
            }
        }

        // 文の終わりの「.」は含めない。「.」や「..」だけのときはそのまま。
        int trimmed = TrimEnd(text, start, end, ".");
        return index < trimmed ? (start, trimmed) : (start, end);
    }

    private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || Joiners.Contains(ch);

    private static int TrimEnd(string text, int start, int end, string characters)
    {
        while (end > start && characters.Contains(text[end - 1]))
        {
            end--;
        }

        return end;
    }
}
