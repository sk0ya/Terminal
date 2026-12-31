using System.Reflection;

using Terminal.Sessions;
using Terminal.Tabs;

namespace Terminal.Tests;

/// <summary>書き込まれた入力を溜めるだけの偽セッションと、それをビューへ付ける道具。</summary>
internal static class RecordingSessionHost
{
    internal static void Attach(TerminalTabView view, ITerminalSession session)
    {
        var orchestrator = (TerminalSessionOrchestrator)typeof(TerminalTabView)
            .GetField("_sessionOrchestrator", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(view)!;
        Task<TerminalSessionStartResult> start = orchestrator.StartAsync(
            () => Task.FromResult(session),
            _ => { },
            _ => { },
            () => { });
        Assert.True(start.GetAwaiter().GetResult().Started);
    }

    internal sealed class RecordingSession : ITerminalSession
    {
        public List<string> Writes { get; } = [];
        public TerminalSessionCapabilities Capabilities { get; } = new(
            TerminalSessionKind.ConPty, SupportsResize: true, SupportsTerminalInput: true);
        public event EventHandler<string>? OutputReceived { add { } remove { } }
        public event EventHandler<int>? Exited { add { } remove { } }
        public void Start() { }
        public void Write(string input) => Writes.Add(input);
        public void Write(byte[] input) => Writes.Add(Convert.ToHexString(input));
        public void Resize(short columns, short rows) { }
        public bool TryForceUnlock(uint exitCode = 1) => true;
        public bool IsOutputStalled(TimeSpan initialOutputTimeout, TimeSpan idleOutputTimeout) => false;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
