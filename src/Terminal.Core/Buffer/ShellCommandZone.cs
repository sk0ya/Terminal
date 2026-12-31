namespace Terminal.Buffer;

internal enum ShellCommandZoneType
{
    PromptStart,
    CommandStart,
    CommandExecuted,
    CommandDone
}

internal sealed class ShellCommandZoneEventArgs(ShellCommandZoneType zoneType, int absoluteLine, int? exitCode) : EventArgs
{
    public ShellCommandZoneType ZoneType { get; } = zoneType;
    public int AbsoluteLine { get; } = absoluteLine;
    public int? ExitCode { get; } = exitCode;
}
