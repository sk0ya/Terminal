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

        TerminalKeyboardAction? clipboard = ResolveShortcut(request) is { } kind ? new(kind) : null;
        if (clipboard is not null)
        {
            if (clipboard.Kind is TerminalKeyboardActionKind.ScrollPreviousCommand or
                TerminalKeyboardActionKind.ScrollNextCommand &&
                !request.HasPendingProxyText && !request.IsImeInput)
            {
                return clipboard with
                {
                    Text = request.ControlSequence ?? request.SpecialSequence,
                    FlushProxyFirst = request.Source == TerminalKeyboardSource.Output
                };
            }

            return clipboard;
        }

        if (request.Source == TerminalKeyboardSource.Output &&
            request.Modifiers.HasFlag(ModifierKeys.Shift) &&
            !request.Modifiers.HasFlag(ModifierKeys.Control) &&
            request.Key is Key.Up or Key.Down or
                Key.Left or Key.Right)
        {
            return new(TerminalKeyboardActionKind.LocalSelection);
        }

        if (request.Source == TerminalKeyboardSource.Proxy && request.Key == Key.Enter)
        {
            if (request.HasPendingProxyText)
            {
                return new(TerminalKeyboardActionKind.QueueProxyFlush);
            }

            return Send(request.EnterSequence);
        }

        if (request.Source == TerminalKeyboardSource.Proxy && request.HasPendingProxyText)
        {
            return Pass();
        }

        if (request.IsImeInput)
        {
            return Pass();
        }

        if (request.Source == TerminalKeyboardSource.Output && request.Key == Key.Enter)
        {
            return request.EnterSequence is null
                ? Pass(flush: true)
                : Send(request.EnterSequence);
        }

        bool flush = request.Source == TerminalKeyboardSource.Output;
        if (request.ControlSequence is not null)
        {
            return request.Key == Key.C &&
                request.TerminalModifiers == ModifierKeys.Control
                ? new(TerminalKeyboardActionKind.Interrupt, FlushProxyFirst: flush)
                : new(TerminalKeyboardActionKind.SendText, request.ControlSequence, flush);
        }

        string? keypad = request.SupportsTerminalInput &&
            request.ApplicationKeypadEnabled &&
            request.Modifiers == ModifierKeys.None
            ? ResolveKeypad(request.Key)
            : null;
        if (keypad is not null)
        {
            return new(TerminalKeyboardActionKind.SendText, keypad, flush);
        }

        return request.SpecialSequence is null
            ? Pass(flush)
            : new(TerminalKeyboardActionKind.SendText, request.SpecialSequence, flush);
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

    private static TerminalKeyboardAction Send(string? text) => text is null
        ? Pass()
        : new(TerminalKeyboardActionKind.SendText, text);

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
