using System.Text;

namespace Terminal.Tabs;

/// <summary>貼り付けと OSC 52 の返事を、端末へ送る形にする。</summary>
internal static class TerminalPaste
{
    /// <summary>The text to send for a paste.</summary>
    /// <remarks>
    /// Every line break becomes a single CR, the byte a terminal sends for Enter. The Windows clipboard
    /// carries CRLF; forwarding both bytes makes applications that treat CR and LF as separate line
    /// breaks - vim, or readline under WSL - insert a blank line for every pasted line.
    /// </remarks>
    /// <param name="runsLines">Whether the shell would run the lines one by one: several lines, not bracketed.</param>
    public static string Prepare(string text, bool bracketed, out bool runsLines)
    {
        string normalized = text.Replace("\r\n", "\r").Replace('\n', '\r');
        runsLines = !bracketed && normalized.Contains('\r');
        return bracketed ? $"\u001b[200~{normalized}\u001b[201~" : normalized;
    }

    public static string BuildOsc52Response(string? selectionTargets, string text)
    {
        string targets = string.IsNullOrWhiteSpace(selectionTargets) ? "c" : selectionTargets.Trim();
        return $"\u001b]52;{targets};{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}\u0007";
    }
}
