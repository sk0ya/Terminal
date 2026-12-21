using System.Diagnostics;
using System.IO;
using System.Text;

using Terminal.Sessions;

namespace Terminal.Tests;

public sealed class SessionSmokeTests
{
    [Fact]
    public async Task ConPtySessionRunsInteractiveCommand()
    {
        await VerifyInteractiveEchoAsync(
            () => new ConPtySession(120, 30, BuildInteractiveCommandLine()),
            "conpty-smoke");
    }

    [Fact]
    public async Task ConPtySessionHonorsWorkingDirectory()
    {
        string workingDirectory = CreateTemporaryWorkingDirectory();
        try
        {
            await VerifyOneShotOutputAsync(
                () => new ConPtySession(120, 30, BuildWorkingDirectoryCommandLine(), workingDirectory),
                workingDirectory);
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task ConPtySessionDisposeAsyncStopsRunningSession()
    {
        ITerminalSession session = new ConPtySession(120, 30, BuildInteractiveCommandLine());
        session.Start();

        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        session.Dispose();
    }

    [Fact]
    public async Task ConPtySessionDisposeAsyncExitsTrackedProcess()
    {
        var session = new ConPtySession(120, 30, BuildInteractiveCommandLine());
        int processId = session.ProcessId;
        session.Start();

        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForProcessExitAsync(processId, TimeSpan.FromSeconds(5));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ConPtySessionDisposeKillsGrandchildThatLeftTheConsole()
    {
        // シェルから起動したプログラムが別のコンソールへ出る（Claude Code の子などのように、ConPTY を閉じても
        // 死なない）。タブを閉じたらそれも終わらないといけない。テストの実行環境が既にジョブの中にいても
        // （Claude Code・CI から起動したとき）、セッションは自前のジョブを入れ子で持つ。
        JoinPlainJob();
        string workingDirectory = CreateTemporaryWorkingDirectory();
        string pidFile = Path.Combine(workingDirectory, "grandchild.pid");
        int grandchild = 0;
        try
        {
            var session = new ConPtySession(120, 30, BuildInteractiveCommandLine(), workingDirectory);
            Assert.True(session.OwnsProcessTree);
            session.Start();
            session.Write("start \"\" /MIN powershell -NoProfile -WindowStyle Hidden -Command \"$PID | Set-Content grandchild.pid; Start-Sleep 120\"\r\n");
            grandchild = await ReadPidAsync(pidFile, TimeSpan.FromSeconds(20));
            Assert.True(IsProcessRunning(grandchild));

            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            await WaitForProcessExitAsync(grandchild, TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (grandchild != 0 && IsProcessRunning(grandchild))
            {
                try { using var leftover = Process.GetProcessById(grandchild); leftover.Kill(); } catch { }
            }
            // 終わったばかりのプロセスがまだフォルダーを掴んでいることがある。消せなくても Temp の中なので残してよい。
            try { Directory.Delete(workingDirectory, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// このテストプロセスを制限の無いジョブへ入れる（ジョブから抜けられずに起動した常駐ホストと同じ状況）。テストランナーは
    /// テストプロセスをジョブの外で起動するので、こうしないと「シェルが生まれつきジョブに入っている」場合を試せない。
    /// ジョブは何も制限しないので、ほかのテストには影響しない（プロセスの終わりまで入ったまま）。
    /// </summary>
    private static void JoinPlainJob()
    {
        if (IsProcessInJob(Process.GetCurrentProcess().Handle, IntPtr.Zero, out bool inJob) && inJob)
        {
            return;
        }

        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        Assert.NotEqual(IntPtr.Zero, job);
        Assert.True(AssignProcessToJobObject(job, Process.GetCurrentProcess().Handle));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    private static async Task<int> ReadPidAsync(string path, TimeSpan timeout)
    {
        DateTime deadlineUtc = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadlineUtc)
        {
            try
            {
                if (File.Exists(path) && int.TryParse((await File.ReadAllTextAsync(path)).Trim(), out int pid) && pid > 0)
                {
                    return pid;
                }
            }
            catch (IOException)
            {
                // 書いている最中。
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"{path} が書かれなかった。");
    }

    [Fact]
    public async Task ConPtySessionTryForceUnlockStopsNestedBashSession()
    {
        var session = new ConPtySession(120, 30, BuildInteractiveCommandLine());
        int processId = session.ProcessId;

        session.Start();
        session.Write("bash\r\n");
        await Task.Delay(1500);

        Assert.True(session.TryForceUnlock());
        await WaitForProcessExitAsync(processId, TimeSpan.FromSeconds(5));
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task VerifyInteractiveEchoAsync(Func<ITerminalSession> sessionFactory, string expectedOutput)
    {
        using ITerminalSession session = sessionFactory();
        var output = new StringBuilder();
        var exitCodeSource = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int exitEventCount = 0;

        session.OutputReceived += (_, text) => output.Append(text);
        session.Exited += (_, code) =>
        {
            Interlocked.Increment(ref exitEventCount);
            exitCodeSource.TrySetResult(code);
        };
        session.Start();

        session.Write($"echo {expectedOutput}\r\n");
        session.Write("exit\r\n");

        int exitCode = await exitCodeSource.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        await session.DisposeAsync();

        Assert.Equal(0, exitCode);
        Assert.Contains(expectedOutput, output.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, Volatile.Read(ref exitEventCount));
    }

    private static async Task VerifyOneShotOutputAsync(Func<ITerminalSession> sessionFactory, string expectedOutput)
    {
        using ITerminalSession session = sessionFactory();
        var output = new StringBuilder();
        var exitCodeSource = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int exitEventCount = 0;

        session.OutputReceived += (_, text) => output.Append(text);
        session.Exited += (_, code) =>
        {
            Interlocked.Increment(ref exitEventCount);
            exitCodeSource.TrySetResult(code);
        };
        session.Start();

        int exitCode = await exitCodeSource.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        await session.DisposeAsync();

        Assert.Equal(0, exitCode);
        Assert.Contains(expectedOutput, output.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, Volatile.Read(ref exitEventCount));
    }

    private static string BuildInteractiveCommandLine()
    {
        string commandPath = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        return $"\"{commandPath}\" /Q /K";
    }

    private static string BuildWorkingDirectoryCommandLine()
    {
        string commandPath = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        return $"\"{commandPath}\" /C cd";
    }

    private static string CreateTemporaryWorkingDirectory()
    {
        string workingDirectory = Path.Combine(Path.GetTempPath(), "Terminal.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingDirectory);
        return workingDirectory;
    }

    private static async Task WaitForProcessExitAsync(int processId, TimeSpan timeout)
    {
        DateTime deadlineUtc = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadlineUtc)
        {
            if (!IsProcessRunning(processId))
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.False(IsProcessRunning(processId), $"Process {processId} was still running after {timeout}.");
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
