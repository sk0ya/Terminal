using Microsoft.Win32.SafeHandles;
using Terminal.Sessions;

namespace Terminal.Tests;

public sealed class ConPtyProcessLauncherTests
{
    private const uint CreateSuspended = 0x00000004;

    [Fact]
    public void LaunchTransfersProcessAndJobAndReleasesConsoleEndpoints()
    {
        var api = new FakeApi();
        var owner = CreateOwner();

        int processId = new ConPtyProcessLauncher(api).Launch("cmd.exe", null, null, owner);

        Assert.Equal(42, processId);
        Assert.Equal((IntPtr)2, owner.Process);
        Assert.Equal((IntPtr)3, owner.Thread);
        Assert.Equal((IntPtr)4, owner.Job);
        Assert.Equal([(IntPtr)1], api.DeletedAttributeLists);
        Assert.Empty(api.ClosedHandles);
    }

    [Fact]
    public void ShellStartsSuspendedAndRunsOnlyAfterJoiningItsJob()
    {
        var api = new FakeApi();

        new ConPtyProcessLauncher(api).Launch("cmd.exe", null, null, CreateOwner());

        Assert.NotEqual(0u, api.CreationFlags & CreateSuspended);
        Assert.Equal(["create", "assign", "resume"], api.Calls);
    }

    [Fact]
    public void ShellAlreadyInAJobStillGetsItsOwnJob()
    {
        // 常駐ホストが Loomo のジョブから抜けられずに起動すると、シェルも生まれつきそのジョブに入っている。
        // それでも自前のジョブ（入れ子）を作らないと、タブを閉じたときにシェルの子が残る。
        var api = new FakeApi { AlreadyInJob = true };
        var owner = CreateOwner();

        new ConPtyProcessLauncher(api).Launch("cmd.exe", null, null, owner);

        Assert.Equal((IntPtr)4, owner.Job);
        Assert.Contains("assign", api.Calls);
    }

    [Fact]
    public void ShellThatCannotJoinANestedJobRunsInItsOuterJob()
    {
        var api = new FakeApi { AlreadyInJob = true, FailAssignment = true };
        var owner = CreateOwner();

        int processId = new ConPtyProcessLauncher(api).Launch("cmd.exe", null, null, owner);

        Assert.Equal(42, processId);
        Assert.Equal(IntPtr.Zero, owner.Job);
        Assert.Equal([(IntPtr)4], api.ClosedHandles);
        Assert.Contains("resume", api.Calls);
        Assert.Empty(api.TerminatedProcesses);
    }

    [Fact]
    public void JobAssignmentFailureClosesEveryUntransferredNativeHandle()
    {
        var api = new FakeApi { FailAssignment = true };
        var owner = CreateOwner();

        Assert.Throws<InvalidOperationException>(() =>
            new ConPtyProcessLauncher(api).Launch("cmd.exe", null, null, owner));

        Assert.Equal([(IntPtr)4, (IntPtr)3, (IntPtr)2], api.ClosedHandles);
        Assert.Equal([(IntPtr)1], api.DeletedAttributeLists);
        Assert.Equal(IntPtr.Zero, owner.Process);
        // 止めたまま作ったシェルは、誰も動かさないので殺しておかないと残る。
        Assert.Equal([(IntPtr)2], api.TerminatedProcesses);
        Assert.DoesNotContain("resume", api.Calls);
    }

    private static ConPtyHandleOwner CreateOwner()
    {
        var owner = new ConPtyHandleOwner();
        owner.SetPseudoConsole(
            (IntPtr)9,
            new SafeFileHandle(IntPtr.Zero, false),
            new SafeFileHandle(IntPtr.Zero, false),
            new SafeFileHandle(IntPtr.Zero, false),
            new SafeFileHandle(IntPtr.Zero, false));
        return owner;
    }

    private sealed class FakeApi : IConPtyProcessApi
    {
        public bool FailAssignment { get; init; }
        public bool AlreadyInJob { get; init; }
        public uint CreationFlags { get; private set; }
        public List<string> Calls { get; } = [];
        public List<IntPtr> ClosedHandles { get; } = [];
        public List<IntPtr> TerminatedProcesses { get; } = [];
        public List<IntPtr> DeletedAttributeLists { get; } = [];
        public IntPtr CreateAttributeList(IntPtr pseudoConsole) => (IntPtr)1;
        public ProcessLaunchResult CreateProcess(string commandLine, string? workingDirectory, IntPtr environmentBlock, uint flags, IntPtr attributeList, int startupFlags)
        {
            CreationFlags = flags;
            Calls.Add("create");
            return new((IntPtr)2, (IntPtr)3, 42);
        }
        public bool IsProcessInJob(IntPtr process) => AlreadyInJob;
        public IntPtr CreateKillOnCloseJob() => (IntPtr)4;
        public void AssignProcessToJob(IntPtr job, IntPtr process)
        {
            Calls.Add("assign");
            if (FailAssignment) throw new InvalidOperationException("injected assignment failure");
        }
        public void ResumeThread(IntPtr thread) => Calls.Add("resume");
        public void TerminateProcess(IntPtr process, uint exitCode) => TerminatedProcesses.Add(process);
        public void DeleteAttributeList(IntPtr attributeList) { if (attributeList != IntPtr.Zero) DeletedAttributeLists.Add(attributeList); }
        public void CloseHandle(IntPtr handle) { if (handle != IntPtr.Zero) ClosedHandles.Add(handle); }
    }
}
