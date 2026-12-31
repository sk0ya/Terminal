using Terminal.Tabs;

namespace Terminal.Tests;

public sealed class TerminalTabTitleResolverTests
{
    [Fact]
    public void ResolveUsesExecutableNameForCustomCommands()
    {
        string title = TerminalTabTitleResolver.Resolve(
            terminalTitle: @"C:\Projects\Term3",
            commandLine: "\"C:\\Users\\koya\\AppData\\Local\\Programs\\claude\\claude.exe\"");

        Assert.Equal("claude", title);
    }

    [Fact]
    public void ResolvePrefersMeaningfulDynamicTitleOverFallback()
    {
        string title = TerminalTabTitleResolver.Resolve(
            terminalTitle: "Claude Code - PowerShell 7",
            commandLine: "pwsh.exe -NoLogo");

        Assert.Equal("Claude Code", title);
    }

    [Fact]
    public void ResolveStripsAdministratorPrefixFromDynamicTitle()
    {
        string title = TerminalTabTitleResolver.Resolve(
            terminalTitle: "Administrator: Claude Code",
            commandLine: "claude.exe");

        Assert.Equal("Claude Code", title);
    }

    [Theory]
    [InlineData(" Terminal Title ", "tool.exe", "Terminal Title")]
    [InlineData(" ", "tool.exe --run", "tool.exe --run")]
    [InlineData(null, "C:\\a?b", "C--a-b")]
    [InlineData(null, "   ", "terminal")]
    public void TranscriptFileNameIsSafeAndFallsBackToTheCommand(string? title, string commandLine, string expected) =>
        Assert.Equal(
            $"20260708-091011-{expected}.txt",
            TerminalTabTitleResolver.BuildTranscriptFileName(title, commandLine, new DateTime(2026, 7, 8, 9, 10, 11)));
}
