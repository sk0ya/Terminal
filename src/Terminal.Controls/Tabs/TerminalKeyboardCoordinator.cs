using System.Windows.Input;

namespace Terminal.Tabs;

internal enum TerminalKeyboardSource { Output, Proxy }
internal enum TerminalKeyboardActionKind
{
    PassThrough, Copy, Paste, ScrollPreviousCommand, ScrollNextCommand,
    OpenHistory, OpenFind, LocalSelection, QueueProxyFlush, Interrupt, SendText
}

internal sealed record TerminalKeyboardRequest(
    TerminalKeyboardSource Source,
    Key Key,
    Key ShortcutKey,
    ModifierKeys Modifiers,
    ModifierKeys TerminalModifiers,
    bool HasSession,
    bool HasPendingProxyText,
    bool IsImeInput,
    bool SupportsTerminalInput,
    bool ApplicationKeypadEnabled,
    string? ControlSequence,
    string? EnterSequence,
    string? SpecialSequence,
    bool CtrlVPastesClipboardText = false);

internal sealed record TerminalKeyboardAction(
    TerminalKeyboardActionKind Kind,
    string? Text = null,
    bool FlushProxyFirst = false);

internal sealed class TerminalKeyboardCoordinator
{
    public TerminalKeyboardAction Resolve(TerminalKeyboardRequest request)
    {
        if (!request.HasSession)
        {
            return Pass();
        }

        bool output = request.Source == TerminalKeyboardSource.Output;
        if (ResolveShortcut(request) is { } shortcut)
        {
            // With no command to jump to, the key goes on to the application.
            return shortcut is TerminalKeyboardActionKind.ScrollPreviousCommand or TerminalKeyboardActionKind.ScrollNextCommand &&
                !request.HasPendingProxyText && !request.IsImeInput
                    ? new(shortcut, request.ControlSequence ?? request.SpecialSequence, output)
                    : new(shortcut);
        }

        if (output &&
            (request.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) == ModifierKeys.Shift &&
            request.Key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            return new(TerminalKeyboardActionKind.LocalSelection);
        }

        if (!output && request.HasPendingProxyText)
        {
            return request.Key == Key.Enter ? new(TerminalKeyboardActionKind.QueueProxyFlush) : Pass();
        }

        if (request.IsImeInput && (output || request.Key != Key.Enter))
        {
            return Pass();
        }

        if (request.Key == Key.Enter)
        {
            return request.EnterSequence is null
                ? Pass(flush: output)
                : new(TerminalKeyboardActionKind.SendText, request.EnterSequence);
        }

        if (request.ControlSequence is not null && request.Key == Key.C && request.TerminalModifiers == ModifierKeys.Control)
        {
            return new(TerminalKeyboardActionKind.Interrupt, FlushProxyFirst: output);
        }

        string? keypad = request.SupportsTerminalInput && request.ApplicationKeypadEnabled && request.Modifiers == ModifierKeys.None
            ? ResolveKeypad(request.Key)
            : null;
        return (request.ControlSequence ?? keypad ?? request.SpecialSequence) is { } text
            ? new(TerminalKeyboardActionKind.SendText, text, output)
            : Pass(output);
    }

    private static TerminalKeyboardActionKind? ResolveShortcut(TerminalKeyboardRequest request)
    {
        const ModifierKeys ControlShift = ModifierKeys.Control | ModifierKeys.Shift;
        return (request.Key, request.Modifiers) switch
        {
            (Key.C, ControlShift) => TerminalKeyboardActionKind.Copy,
            (Key.V, ControlShift) => TerminalKeyboardActionKind.Paste,
            (Key.F, ControlShift) => TerminalKeyboardActionKind.OpenFind,
            (Key.R, ModifierKeys.Control) => TerminalKeyboardActionKind.OpenHistory,
            (Key.Up, ControlShift) => TerminalKeyboardActionKind.ScrollPreviousCommand,
            (Key.Down, ControlShift) => TerminalKeyboardActionKind.ScrollNextCommand,
            // The raw key: while the IME is processing a key these must not act on the clipboard.
            _ => (request.ShortcutKey, request.Modifiers) switch
            {
                // Windows clipboard history (Win+V) and most apps' paste send a plain Ctrl+V. Pasting
                // text there is what the user means; the caller only sets the flag when the clipboard
                // holds text and no image, so with an image ^V still reaches Claude Code's image paste.
                (Key.V, ModifierKeys.Control) when request.CtrlVPastesClipboardText => TerminalKeyboardActionKind.Paste,
                (Key.Insert, ModifierKeys.Control) => TerminalKeyboardActionKind.Copy,
                (Key.Insert, ModifierKeys.Shift) => TerminalKeyboardActionKind.Paste,
                _ => null
            }
        };
    }

    private static TerminalKeyboardAction Pass(bool flush = false) =>
        new(TerminalKeyboardActionKind.PassThrough, FlushProxyFirst: flush);

    internal static string? ResolveKeypad(Key key) => key switch
    {
        Key.NumPad0 => "\u001bOp", Key.NumPad1 => "\u001bOq",
        Key.NumPad2 => "\u001bOr", Key.NumPad3 => "\u001bOs",
        Key.NumPad4 => "\u001bOt", Key.NumPad5 => "\u001bOu",
        Key.NumPad6 => "\u001bOv", Key.NumPad7 => "\u001bOw",
        Key.NumPad8 => "\u001bOx", Key.NumPad9 => "\u001bOy",
        Key.Multiply => "\u001bOj", Key.Add => "\u001bOk",
        Key.Separator => "\u001bOl", Key.Subtract => "\u001bOm",
        Key.Decimal => "\u001bOn", Key.Divide => "\u001bOo",
        _ => null
    };
}
