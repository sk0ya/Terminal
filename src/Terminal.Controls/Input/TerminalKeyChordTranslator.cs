using System.Windows.Input;

namespace Terminal.Input;

internal static class TerminalKeyChordTranslator
{
    public static string? TranslateCtrlChord(
        Key key,
        ModifierKeys modifiers = ModifierKeys.Control,
        int modifyOtherKeysLevel = 0)
    {
        if ((modifiers & ModifierKeys.Control) == 0)
        {
            return null;
        }

        if (modifyOtherKeysLevel >= 2 && key is >= Key.A and <= Key.Z)
        {
            char letter = (modifiers & ModifierKeys.Shift) != 0 ? 'A' : 'a';
            return TerminalInputEncoder.EncodeModifyOtherKey(letter + (key - Key.A), modifiers);
        }

        char? chord = key switch
        {
            >= Key.A and <= Key.Z => (char)(key - Key.A + 1),
            Key.Space or Key.D2 => '\0',
            Key.Oem4 or Key.D3 => '\u001b',
            Key.Oem5 or Key.D4 => '\u001c',
            Key.Oem6 or Key.D5 => '\u001d',
            Key.D6 => '\u001e',
            Key.OemMinus or Key.Oem2 or Key.D7 => '\u001f',
            Key.D8 => '\u007f',
            _ => null
        };
        return chord is null ? null : (modifiers & ModifierKeys.Alt) != 0 ? $"\u001b{chord}" : $"{chord}";
    }

    public static string? TranslateSpecialKey(
        Key key,
        ModifierKeys modifiers,
        bool applicationCursorKeys,
        int modifyOtherKeysLevel = 0,
        int kittyKeyboardFlags = 0)
    {
        if (IsReservedWindowChord(key, modifiers))
        {
            return null;
        }

        if (TerminalInputEncoder.ShouldUseKittyEncoding(key, modifiers, kittyKeyboardFlags) &&
            GetKittyFunctionalKeyCode(key) is { } codePoint)
        {
            return TerminalInputEncoder.EncodeKittyKey(codePoint, modifiers, kittyKeyboardFlags);
        }

        if (modifyOtherKeysLevel >= 2 && modifiers != ModifierKeys.None &&
            key is Key.Enter or Key.Tab or Key.Escape or Key.Back or Key.Space)
        {
            return TerminalInputEncoder.EncodeModifyOtherKey(GetKittyFunctionalKeyCode(key)!.Value, modifiers);
        }

        return key switch
        {
            Key.Enter => TerminalInputEncoder.EncodePrefixedControl("\r", modifiers),
            Key.Back => TerminalInputEncoder.EncodePrefixedControl("\u007f", modifiers),
            Key.Tab => TerminalInputEncoder.EncodeTabKey(modifiers),
            Key.Space => TerminalInputEncoder.EncodePrefixedControl(" ", modifiers),
            Key.Escape => TerminalInputEncoder.EncodePrefixedControl("\u001b", modifiers),
            Key.Up => TerminalInputEncoder.EncodeCursorKey('A', modifiers, applicationCursorKeys),
            Key.Down => TerminalInputEncoder.EncodeCursorKey('B', modifiers, applicationCursorKeys),
            Key.Right => TerminalInputEncoder.EncodeCursorKey('C', modifiers, applicationCursorKeys),
            Key.Left => TerminalInputEncoder.EncodeCursorKey('D', modifiers, applicationCursorKeys),
            Key.Home => TerminalInputEncoder.EncodeCursorKey('H', modifiers, applicationCursorKeys),
            Key.End => TerminalInputEncoder.EncodeCursorKey('F', modifiers, applicationCursorKeys),
            Key.Insert => TerminalInputEncoder.EncodeTildeKey(2, modifiers),
            Key.Delete => TerminalInputEncoder.EncodeTildeKey(3, modifiers),
            Key.PageUp => TerminalInputEncoder.EncodeTildeKey(5, modifiers),
            Key.PageDown => TerminalInputEncoder.EncodeTildeKey(6, modifiers),
            Key.F1 => TerminalInputEncoder.EncodeCursorKey('P', modifiers, true),
            Key.F2 => TerminalInputEncoder.EncodeCursorKey('Q', modifiers, true),
            Key.F3 => TerminalInputEncoder.EncodeCursorKey('R', modifiers, true),
            Key.F4 => TerminalInputEncoder.EncodeCursorKey('S', modifiers, true),
            Key.F5 => TerminalInputEncoder.EncodeTildeKey(15, modifiers),
            Key.F6 => TerminalInputEncoder.EncodeTildeKey(17, modifiers),
            Key.F7 => TerminalInputEncoder.EncodeTildeKey(18, modifiers),
            Key.F8 => TerminalInputEncoder.EncodeTildeKey(19, modifiers),
            Key.F9 => TerminalInputEncoder.EncodeTildeKey(20, modifiers),
            Key.F10 => TerminalInputEncoder.EncodeTildeKey(21, modifiers),
            Key.F11 => TerminalInputEncoder.EncodeTildeKey(23, modifiers),
            Key.F12 => TerminalInputEncoder.EncodeTildeKey(24, modifiers),
            _ => null
        };
    }

    public static string? TranslateEnterKey(
        ModifierKeys modifiers,
        bool applicationCursorKeys,
        bool supportsTerminalInput,
        int modifyOtherKeysLevel = 0,
        int kittyKeyboardFlags = 0)
    {
        if (!supportsTerminalInput && modifiers == ModifierKeys.None)
        {
            return "\r\n";
        }

        return TranslateSpecialKey(Key.Enter, modifiers, applicationCursorKeys, modifyOtherKeysLevel, kittyKeyboardFlags);
    }

    /// <summary>
    /// Alt+F4 stays with Windows (close the window): Alt chords reach the terminal as their real key
    /// rather than Key.System, so without this the shell would swallow it.
    /// </summary>
    internal static bool IsReservedWindowChord(Key key, ModifierKeys modifiers) =>
        key == Key.F4 && modifiers == ModifierKeys.Alt;

    private static int? GetKittyFunctionalKeyCode(Key key)
    {
        return key switch
        {
            >= Key.A and <= Key.Z => 'a' + (key - Key.A),
            >= Key.D0 and <= Key.D9 => '0' + (key - Key.D0),
            >= Key.NumPad0 and <= Key.NumPad9 => '0' + (key - Key.NumPad0),
            Key.Escape => 27,
            Key.Enter => 13,
            Key.Tab => 9,
            Key.Back => 127,
            Key.Space => 32,
            Key.Up => 57352,
            Key.Down => 57353,
            Key.Right => 57354,
            Key.Left => 57355,
            Key.Insert => 57348,
            Key.Delete => 57351,
            Key.PageUp => 57349,
            Key.PageDown => 57350,
            Key.Home => 57360,
            Key.End => 57361,
            Key.F1 => 57364,
            Key.F2 => 57365,
            Key.F3 => 57366,
            Key.F4 => 57367,
            Key.F5 => 57368,
            Key.F6 => 57369,
            Key.F7 => 57370,
            Key.F8 => 57371,
            Key.F9 => 57372,
            Key.F10 => 57373,
            Key.F11 => 57374,
            Key.F12 => 57375,
            _ => null
        };
    }
}
