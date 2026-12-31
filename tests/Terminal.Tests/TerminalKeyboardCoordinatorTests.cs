using System.Windows.Input;

using Terminal.Tabs;

namespace Terminal.Tests;

public sealed class TerminalKeyboardCoordinatorTests
{
    private readonly TerminalKeyboardCoordinator _coordinator = new();

    [Fact]
    public void ClipboardShortcutWinsWhileImeIsActiveAndProxyHasPendingText()
    {
        TerminalKeyboardAction action = Resolve(
            TerminalKeyboardSource.Proxy,
            Key.V,
            ModifierKeys.Control | ModifierKeys.Shift,
            pending: true,
            ime: true);

        Assert.Equal(TerminalKeyboardActionKind.Paste, action.Kind);
    }

    [Theory]
    [InlineData(Key.C, ModifierKeys.Control | ModifierKeys.Shift, (int)TerminalKeyboardActionKind.Copy)]
    [InlineData(Key.Insert, ModifierKeys.Control, (int)TerminalKeyboardActionKind.Copy)]
    [InlineData(Key.V, ModifierKeys.Control | ModifierKeys.Shift, (int)TerminalKeyboardActionKind.Paste)]
    [InlineData(Key.Insert, ModifierKeys.Shift, (int)TerminalKeyboardActionKind.Paste)]
    [InlineData(Key.F, ModifierKeys.Control | ModifierKeys.Shift, (int)TerminalKeyboardActionKind.OpenFind)]
    [InlineData(Key.R, ModifierKeys.Control, (int)TerminalKeyboardActionKind.OpenHistory)]
    [InlineData(Key.Up, ModifierKeys.Control | ModifierKeys.Shift, (int)TerminalKeyboardActionKind.ScrollPreviousCommand)]
    [InlineData(Key.Down, ModifierKeys.Control | ModifierKeys.Shift, (int)TerminalKeyboardActionKind.ScrollNextCommand)]
    public void TerminalShortcutsAreFixed(Key key, ModifierKeys modifiers, int expected) =>
        Assert.Equal((TerminalKeyboardActionKind)expected, Resolve(TerminalKeyboardSource.Proxy, key, modifiers).Kind);

    [Fact]
    public void ProxyEnterWithPendingTextQueuesFlushWithoutHandlingKey()
    {
        TerminalKeyboardAction action = Resolve(
            TerminalKeyboardSource.Proxy,
            Key.Enter,
            pending: true,
            enter: "\r");

        Assert.Equal(TerminalKeyboardActionKind.QueueProxyFlush, action.Kind);
    }

    [Fact]
    public void ImeSuppressesEncodedTerminalInput()
    {
        TerminalKeyboardAction action = Resolve(
            TerminalKeyboardSource.Output,
            Key.L,
            ime: true,
            special: "\u001b[kitty");

        Assert.Equal(TerminalKeyboardActionKind.PassThrough, action.Kind);
    }

    [Fact]
    public void OutputControlEncodingFlushesProxyBeforeSendingModifyOtherKeysSequence()
    {
        TerminalKeyboardAction action = Resolve(
            TerminalKeyboardSource.Output,
            Key.L,
            ModifierKeys.Control,
            control: "\u001b[27;5;120~");

        Assert.Equal(TerminalKeyboardActionKind.SendText, action.Kind);
        Assert.Equal("\u001b[27;5;120~", action.Text);
        Assert.True(action.FlushProxyFirst);
    }

    [Fact]
    public void KittySpecialEncodingIsPreservedAfterArbitration()
    {
        TerminalKeyboardAction action = Resolve(
            TerminalKeyboardSource.Proxy,
            Key.Up,
            special: "\u001b[1;5A");

        Assert.Equal(TerminalKeyboardActionKind.SendText, action.Kind);
        Assert.Equal("\u001b[1;5A", action.Text);
    }

    [Fact]
    public void ApplicationKeypadHasPriorityOverSpecialEncoding()
    {
        TerminalKeyboardAction action = Resolve(
            TerminalKeyboardSource.Output,
            Key.NumPad1,
            keypad: true,
            special: "fallback");

        Assert.Equal(TerminalKeyboardActionKind.SendText, action.Kind);
        Assert.Equal("\u001bOq", action.Text);
        Assert.True(action.FlushProxyFirst);
    }

    [Fact]
    public void WindowsModifierDoesNotTurnModifiedKeyIntoClipboardShortcut()
    {
        TerminalKeyboardAction action = Resolve(
            TerminalKeyboardSource.Output,
            Key.V,
            ModifierKeys.Control | ModifierKeys.Windows,
            control: "\u0016");

        Assert.Equal(TerminalKeyboardActionKind.SendText, action.Kind);
    }

    [Fact]
    public void ImeProcessedEffectiveKeyDoesNotBecomeClipboardShortcut()
    {
        TerminalKeyboardAction action = Resolve(
            TerminalKeyboardSource.Proxy,
            Key.V,
            ModifierKeys.Control,
            ime: true,
            shortcutKey: Key.L);

        Assert.Equal(TerminalKeyboardActionKind.PassThrough, action.Kind);
    }

    [Fact]
    public void OutputEnterStillFlushesProxyWhenNoSequenceCanBeEncoded()
    {
        TerminalKeyboardAction action = Resolve(
            TerminalKeyboardSource.Output,
            Key.Enter);

        Assert.Equal(TerminalKeyboardActionKind.PassThrough, action.Kind);
        Assert.True(action.FlushProxyFirst);
    }

    [Fact]
    public void CommandScrollCanFallBackToTerminalSequenceWhenNoCommandIsFound()
    {
        TerminalKeyboardAction action = Resolve(
            TerminalKeyboardSource.Output,
            Key.Up,
            ModifierKeys.Control | ModifierKeys.Shift,
            special: "\u001b[1;6A");

        Assert.Equal(TerminalKeyboardActionKind.ScrollPreviousCommand, action.Kind);
        Assert.Equal("\u001b[1;6A", action.Text);
        Assert.True(action.FlushProxyFirst);
    }

    // Win+V (clipboard history) injects a plain Ctrl+V. With text on the clipboard it has to paste;
    // otherwise (image only) ^V keeps reaching the program.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CtrlVPastesOnlyWhenTheCallerSaysTheClipboardHoldsText(bool pastesText)
    {
        TerminalKeyboardActionKind expected = pastesText
            ? TerminalKeyboardActionKind.Paste
            : TerminalKeyboardActionKind.SendText;
        TerminalKeyboardAction action = _coordinator.Resolve(new(
            TerminalKeyboardSource.Proxy, Key.V, Key.V,
            ModifierKeys.Control, ModifierKeys.Control,
            HasSession: true, HasPendingProxyText: false, IsImeInput: false,
            SupportsTerminalInput: true, ApplicationKeypadEnabled: false,
            ControlSequence: "\u0016", EnterSequence: null, SpecialSequence: null,
            CtrlVPastesClipboardText: pastesText));

        Assert.Equal(expected, action.Kind);
    }

    // Ctrl+L is an ordinary control chord: it has to reach the shell as \f so PSReadLine's
    // ClearScreen runs. It is not a terminal shortcut and must not be swallowed.
    [Fact]
    public void CtrlLFromTheSurfaceIsSentToTheShellAsAControlChord()
    {
        AssertCtrlLIsSent(TerminalKeyboardSource.Output);
    }

    [Fact]
    public void CtrlLFromTheInputProxyIsSentToTheShellAsAControlChord()
    {
        AssertCtrlLIsSent(TerminalKeyboardSource.Proxy);
    }

    private void AssertCtrlLIsSent(TerminalKeyboardSource source)
    {
        TerminalKeyboardAction action = Resolve(
            source,
            Key.L,
            ModifierKeys.Control,
            control: "\f");

        Assert.Equal(TerminalKeyboardActionKind.SendText, action.Kind);
        Assert.Equal("\f", action.Text);
    }

    private TerminalKeyboardAction Resolve(
        TerminalKeyboardSource source,
        Key key,
        ModifierKeys modifiers = ModifierKeys.None,
        bool pending = false,
        bool ime = false,
        bool keypad = false,
        string? control = null,
        string? enter = null,
        string? special = null,
        Key? shortcutKey = null) =>
        _coordinator.Resolve(new(
            source, key, shortcutKey ?? key, modifiers,
            TerminalModifiers: modifiers & ~ModifierKeys.Windows,
            HasSession: true, pending, ime,
            SupportsTerminalInput: true, keypad, control, enter, special));
}
