using System.Text;
using System.Windows.Input;

using Terminal.Buffer;

namespace Terminal.Input;

internal static class TerminalInputEncoder
{
    public static string? EncodePrefixedControl(string text, ModifierKeys modifiers)
    {
        return modifiers switch
        {
            ModifierKeys.None or ModifierKeys.Shift => text,
            ModifierKeys.Alt or (ModifierKeys.Alt | ModifierKeys.Shift) => $"{text}",
            _ => null
        };
    }

    public static string? EncodeTabKey(ModifierKeys modifiers)
    {
        return modifiers switch
        {
            ModifierKeys.None => "\t",
            ModifierKeys.Shift => "[Z",
            ModifierKeys.Alt => "\t",
            ModifierKeys.Alt | ModifierKeys.Shift => $"[1;{GetCsiModifierParameter(modifiers)}Z",
            _ => null
        };
    }

    public static string EncodeCursorKey(char final, ModifierKeys modifiers, bool applicationCursorKeys)
    {
        if (modifiers == ModifierKeys.None)
        {
            return applicationCursorKeys ? $"O{final}" : $"[{final}";
        }

        return $"[1;{GetCsiModifierParameter(modifiers)}{final}";
    }

    public static string EncodeTildeKey(int code, ModifierKeys modifiers)
    {
        return modifiers == ModifierKeys.None
            ? $"[{code}~"
            : $"[{code};{GetCsiModifierParameter(modifiers)}~";
    }

    public static string EncodeModifyOtherKey(int keyCode, ModifierKeys modifiers)
    {
        return $"[27;{GetCsiModifierParameter(modifiers)};{keyCode}~";
    }

    // The kitty protocol added Windows; the older sequences have no bit for it.
    public static int GetCsiModifierParameter(ModifierKeys modifiers) =>
        GetKittyModifierParameter(modifiers & ~ModifierKeys.Windows);

    public static byte[] EncodeMouseSequence(TerminalMouseEncoding encoding, int code, int column, int row, bool sgrRelease)
    {
        return encoding switch
        {
            TerminalMouseEncoding.Sgr => Encoding.ASCII.GetBytes($"[<{code};{column};{row}{(sgrRelease ? 'm' : 'M')}"),
            TerminalMouseEncoding.Urxvt => Encoding.ASCII.GetBytes($"[{code + 32};{column};{row}M"),
            TerminalMouseEncoding.Utf8 => EncodeUtf8MouseSequenceBytes(code, column, row),
            _ => EncodeLegacyMouseSequenceBytes(code, column, row)
        };
    }

    private static byte[] EncodeLegacyMouseSequenceBytes(int code, int column, int row)
    {
        static byte Encode(int value) => (byte)Math.Clamp(value + 32, 32, 255);
        return [0x1B, (byte)'[', (byte)'M', Encode(code), Encode(column), Encode(row)];
    }

    private static byte[] EncodeUtf8MouseSequenceBytes(int code, int column, int row)
    {
        static Rune Encode(int value) => new(Math.Clamp(value + 32, 32, 0x10FFFF));
        return Encoding.UTF8.GetBytes($"\u001b[M{Encode(code)}{Encode(column)}{Encode(row)}");
    }

    public static int GetKittyModifierParameter(ModifierKeys modifiers)
    {
        int bits = 0;
        if ((modifiers & ModifierKeys.Shift) != 0) bits |= 1;
        if ((modifiers & ModifierKeys.Alt) != 0) bits |= 2;
        if ((modifiers & ModifierKeys.Control) != 0) bits |= 4;
        if ((modifiers & ModifierKeys.Windows) != 0) bits |= 8;
        return bits + 1;
    }

    public static string EncodeKittyKey(int codePoint, ModifierKeys modifiers, int kittyFlags, KittyEventType eventType = KittyEventType.Press)
    {
        int mod = GetKittyModifierParameter(modifiers);
        string reported = (kittyFlags & 0x02) != 0 && eventType != KittyEventType.Press ? $":{(int)eventType}" : string.Empty;
        return mod == 1 && reported.Length == 0
            ? $"\u001b[{codePoint}u"
            : $"\u001b[{codePoint};{mod}{reported}u";
    }

    public static bool ShouldUseKittyEncoding(Key key, ModifierKeys modifiers, int kittyFlags)
    {
        bool reportAllKeys = (kittyFlags & 0x08) != 0;
        return reportAllKeys || (kittyFlags != 0 && key switch
        {
            Key.Tab => (modifiers & ModifierKeys.Shift) != 0,
            Key.Enter or Key.Back or Key.Escape or Key.Space => modifiers != ModifierKeys.None,
            _ => false
        });
    }
}

internal enum KittyEventType
{
    Press = 1,
    Repeat = 2,
    Release = 3
}
