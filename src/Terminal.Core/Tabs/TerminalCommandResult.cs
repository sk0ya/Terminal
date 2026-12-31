namespace Terminal.Tabs;

/// <summary>
/// Result of <c>TerminalTabView.RunCommandAsync</c>: the command that was sent,
/// its plain-text output, the exit code (-1 when unavailable), and whether completion
/// was detected (false on timeout, cancellation, or when no completion mechanism exists).
/// </summary>
public readonly record struct TerminalCommandResult(
    string Command,
    string Output,
    int ExitCode,
    bool Completed);
