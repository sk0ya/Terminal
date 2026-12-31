using System.Windows;

namespace Terminal.Tabs;

/// <summary>
/// "Copy Command Output": the ranges cut by <see cref="TerminalCommandOutputCoordinator"/> are kept
/// (bounded, as line marks only) so the latest one can be copied with a key and any earlier one from
/// the right-click menu over it; the text is read out at copy time. The cut ranges are reused rather
/// than re-derived from the OSC 133 lines, because the markers arrive ahead of the text and a range
/// taken from them later would clip the tail.
/// </summary>
public partial class TerminalTabView
{
    private const int CapturedOutputLimit = 200;

    private readonly List<CommandOutputRange> _capturedOutputs = [];
    private CommandOutputRange? _contextMenuCommandOutput;

    /// <summary>
    /// Copies the output of the most recent finished command (OSC 133 shell integration) to the
    /// clipboard. Returns false when no command output has been captured yet.
    /// </summary>
    internal bool CopyLastCommandOutput() => _capturedOutputs.Count > 0 && CopyCommandOutput(_capturedOutputs[^1]);

    private void RememberCapturedOutput(CommandOutputRange output)
    {
        _capturedOutputs.Add(output);
        if (_capturedOutputs.Count > CapturedOutputLimit)
        {
            _capturedOutputs.RemoveAt(0);
        }
    }

    private bool CopyCommandOutput(CommandOutputRange range) =>
        TerminalCommandOutputCoordinator.Extract(_terminalBuffer, range) is { } output && TrySetClipboardText(output.Output);

    private CommandOutputRange? FindCapturedOutputAtPoint(Point point) =>
        TerminalOutput.TryGetTextPositionFromPoint(point, out int line, out _)
            ? FindCapturedOutputForLine(DisplayToBufferLine(line))
            : null;

    /// <summary>
    /// The captured output of the command that owns <paramref name="absoluteLine"/> — its prompt,
    /// command line or output. The owner is found from the prompt marks, and its output is the
    /// capture whose start (C) lies between that prompt and the next one.
    /// </summary>
    internal CommandOutputRange? FindCapturedOutputForLine(int absoluteLine)
    {
        if (_commandNavigation.FindOwner(absoluteLine) is not { } owner)
        {
            return null;
        }

        int nextPrompt = _commandNavigation.NextPromptLine(owner.PromptLine);
        return _capturedOutputs.FindLast(output =>
            _terminalBuffer.TryResolveMark(output.Start, out int startLine) &&
            startLine >= owner.PromptLine &&
            startLine < nextPrompt);
    }

    /// <summary>The ranges kept for "Copy Command Output", oldest first; test seam.</summary>
    internal IReadOnlyList<CommandOutputRange> CapturedOutputsForTests => _capturedOutputs;

    /// <summary>The text of a kept range, as a copy would read it; test seam.</summary>
    internal string? ReadCapturedOutputForTests(CommandOutputRange? range) =>
        range is null ? null : TerminalCommandOutputCoordinator.Extract(_terminalBuffer, range)?.Output;

    private void CopyCommandOutputMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_contextMenuCommandOutput is { } output)
        {
            CopyCommandOutput(output);
        }

        FocusTerminal();
    }
}
