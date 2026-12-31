using Terminal.Sessions;
using Terminal.Tabs;

namespace Terminal.Tests;

public sealed class TerminalSessionOrchestratorTests
{
    [Fact]
    public void CloseCanBeginOnlyOnce()
    {
        var service = new TerminalSessionOrchestrator();

        Assert.False(service.IsClosing);
        Assert.True(service.TryBeginClose());
        Assert.True(service.IsClosing);
        Assert.False(service.TryBeginClose());
    }

    [Fact]
    public async Task ConcurrentCloseHasSingleOwner()
    {
        var service = new TerminalSessionOrchestrator();
        var ready = new CountdownEvent(8);
        var release = new ManualResetEventSlim();
        Task<bool>[] attempts = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            ready.Signal();
            release.Wait();
            return service.TryBeginClose();
        })).ToArray();

        ready.Wait();
        release.Set();
        bool[] results = await Task.WhenAll(attempts);

        Assert.Single(results, result => result);
        Assert.True(service.IsClosing);
    }

    [Fact]
    public async Task StartAfterCloseDoesNotCreateSession()
    {
        var service = new TerminalSessionOrchestrator();
        int createCount = 0;
        int resetCount = 0;
        Assert.True(service.TryBeginClose());

        bool result = await service.StartAsync(
            () =>
            {
                createCount++;
                return Task.FromResult<ITerminalSession>(new FakeSession());
            },
            Wire,
            Unwire,
            () => resetCount++);

        Assert.False(result);
        Assert.Equal(0, createCount);
        Assert.Equal(1, resetCount);
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task CloseDuringSessionCreationCleansStartedCandidate()
    {
        var service = new TerminalSessionOrchestrator();
        var session = new FakeSession();
        var createEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int wireCount = 0;
        int unwireCount = 0;
        Task<bool> start = service.StartAsync(
            async () =>
            {
                createEntered.SetResult();
                await releaseCreate.Task;
                return session;
            },
            _ => wireCount++,
            _ => unwireCount++,
            () => { });
        await createEntered.Task;

        Assert.True(service.TryBeginClose());
        releaseCreate.SetResult();
        bool result = await start;

        Assert.False(result);
        Assert.Equal(1, wireCount);
        Assert.Equal(1, unwireCount);
        Assert.Equal(1, session.StartCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task StartFailureDetachesAndDisposesFailedSession()
    {
        var service = new TerminalSessionOrchestrator();
        var failed = new FakeSession { StartError = new InvalidOperationException("start") };

        bool result = await StartAsync(service, failed);

        Assert.False(result);
        Assert.Equal(1, failed.DisposeCount);
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task WireFailureBestEffortUnwiresAndDisposesUnattachedCandidate()
    {
        var service = new TerminalSessionOrchestrator();
        var session = new FakeSession();
        int unwireCount = 0;

        bool result = await service.StartAsync(
            () => Task.FromResult<ITerminalSession>(session),
            _ => throw new InvalidOperationException("wire"),
            _ => unwireCount++,
            () => { });

        Assert.False(result);
        Assert.Equal(1, unwireCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task StartResetFailureReturnsErrorAfterPreviousCleanup()
    {
        var service = new TerminalSessionOrchestrator();
        var previous = new FakeSession();
        await StartAsync(service, previous);

        bool result = await service.StartAsync(
            () => Task.FromResult<ITerminalSession>(new FakeSession()),
            Wire, Unwire,
            () => throw new InvalidOperationException("reset"));

        Assert.False(result);
        Assert.Equal(1, previous.DisposeCount);
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task ManualRestartDisposesPreviousBeforeStartingReplacement()
    {
        var service = new TerminalSessionOrchestrator();
        var first = new FakeSession();
        var second = new FakeSession();
        Assert.True((await StartAsync(service, first)));

        bool result = await StartAsync(service, second);

        Assert.True(result);
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.StartCount);
        Assert.Same(second, service.Current);
    }

    [Fact]
    public async Task StopWhileExitIsDrainingMakesExitHandlingStale()
    {
        var service = new TerminalSessionOrchestrator();
        var session = new FakeSession();
        await StartAsync(service, session);
        var drainEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> exit = service.HandleExitAsync(
            session, 1, TimeSpan.Zero, _ => { }, Unwire, () => { },
            _ => { drainEntered.SetResult(); return releaseDrain.Task; });
        await drainEntered.Task;

        bool stopped = await service.StopAsync(session, false, Unwire, () => { });
        releaseDrain.SetResult();
        bool exited = await exit;

        Assert.True(stopped);
        Assert.False(exited);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task ReplacementDuringExitDrainIsNotStoppedByStaleExit()
    {
        var service = new TerminalSessionOrchestrator();
        var first = new FakeSession();
        var second = new FakeSession();
        await StartAsync(service, first);
        var drainEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> exit = service.HandleExitAsync(
            first, 1, TimeSpan.Zero, _ => { }, Unwire, () => { },
            _ => { drainEntered.SetResult(); return releaseDrain.Task; });
        await drainEntered.Task;

        await StartAsync(service, second);
        releaseDrain.SetResult();

        Assert.False((await exit));
        Assert.Same(second, service.Current);
        Assert.Equal(0, second.DisposeCount);
    }

    [Fact]
    public async Task ForceStopUnlocksAndDisposesCurrentSession()
    {
        var service = new TerminalSessionOrchestrator();
        var session = new FakeSession();
        await StartAsync(service, session);

        bool result = await service.StopAsync(null, true, Unwire, () => { });

        Assert.True(result);
        Assert.Equal(1, session.ForceUnlockCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task NaturalExitReportsDisposeFailureAsStopError()
    {
        var service = new TerminalSessionOrchestrator();
        var session = new FakeSession { DisposeError = new InvalidOperationException("dispose") };
        await StartAsync(service, session);

        bool result = await service.HandleExitAsync(
            session, 0, TimeSpan.Zero, _ => { }, Unwire, () => { });

        Assert.True(result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopCallbackFailureStillDisposesDetachedSession(bool failUnwire)
    {
        var service = new TerminalSessionOrchestrator();
        var session = new FakeSession();
        await StartAsync(service, session);

        bool result = await service.StopAsync(
            session,
            false,
            _ => { if (failUnwire) throw new InvalidOperationException("unwire"); },
            () => { if (!failUnwire) throw new InvalidOperationException("reset"); });

        Assert.True(result);
        Assert.Equal(1, session.DisposeCount);
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task RecoveryRunsForceUnlockBeforeRestartAndResetsOwnership()
    {
        var service = new TerminalSessionOrchestrator();
        var order = new List<string>();
        var session = new FakeSession { ForceUnlockAction = () => order.Add("force") };
        await StartAsync(service, session);

        TerminalRecoveryStatus result = await service.RecoverAsync(
            session, 1,
            () => { order.Add("restart"); return Task.CompletedTask; });

        Assert.Equal(TerminalRecoveryStatus.Completed, result);
        Assert.Equal(["force", "restart"], order);
        Assert.False(service.IsRecovering);
    }

    [Fact]
    public async Task AutomaticRecoveryHonorsAttemptLimitAndCanBeReset()
    {
        var service = new TerminalSessionOrchestrator();
        var session = new FakeSession();
        await StartAsync(service, session);

        Assert.Equal(TerminalRecoveryStatus.Completed, (await Recover(service, session)));
        Assert.Equal(TerminalRecoveryStatus.LimitReached, (await Recover(service, session)));
        Assert.Equal(1, session.ForceUnlockCount);

        service.ResetRecoveryAttempts();
        Assert.Equal(TerminalRecoveryStatus.Completed, (await Recover(service, session)));
    }

    [Fact]
    public async Task ConcurrentRecoveryHasSingleOwnerAndFailureReleasesIt()
    {
        var service = new TerminalSessionOrchestrator();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeSession
        {
            ForceUnlockAction = () =>
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
            }
        };
        await StartAsync(service, session);

        Task<TerminalRecoveryStatus> owner = Recover(service, session, maxAttempts: 10, restartError: true);
        await entered.Task;
        Assert.Equal(TerminalRecoveryStatus.Ignored, (await Recover(service, session, maxAttempts: 10)));
        release.SetResult();
        Assert.Equal(TerminalRecoveryStatus.Failed, (await owner));
        Assert.False(service.IsRecovering);

        session.ForceUnlockAction = null;
        Assert.Equal(TerminalRecoveryStatus.Completed, (await Recover(service, session, maxAttempts: 10)));
    }

    [Fact]
    public async Task RecoveryRejectsStaleSessionAndClosingState()
    {
        var service = new TerminalSessionOrchestrator();
        var stale = new FakeSession();
        var current = new FakeSession();
        await StartAsync(service, stale);
        await StartAsync(service, current);

        Assert.Equal(TerminalRecoveryStatus.Ignored, (await Recover(service, stale, maxAttempts: 10)));
        Assert.True(service.TryBeginClose());
        TerminalRecoveryStatus closing = await service.RecoverAsync(
            current, 1, () => Task.CompletedTask);
        Assert.Equal(TerminalRecoveryStatus.Ignored, closing);
        Assert.Equal(0, current.ForceUnlockCount);
    }

    [Fact]
    public async Task CloseDuringRecoveryPreventsRestart()
    {
        var service = new TerminalSessionOrchestrator();
        var forceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeSession
        {
            ForceUnlockAction = () =>
            {
                forceEntered.SetResult();
                releaseForce.Task.GetAwaiter().GetResult();
            }
        };
        await StartAsync(service, session);
        int restartCount = 0;
        Task<TerminalRecoveryStatus> recovery = service.RecoverAsync(
            session,
            maxAutomaticAttempts: 1,
            () => { restartCount++; return Task.CompletedTask; });
        await forceEntered.Task;

        Assert.True(service.TryBeginClose());
        releaseForce.SetResult();
        TerminalRecoveryStatus result = await recovery;

        Assert.Equal(TerminalRecoveryStatus.Ignored, result);
        Assert.Equal(1, session.ForceUnlockCount);
        Assert.Equal(0, restartCount);
        Assert.False(service.IsRecovering);
    }

    [Fact]
    public async Task CloseWinningRestartAdmissionPreventsBothCallbacks()
    {
        var service = new TerminalSessionOrchestrator();
        var session = new FakeSession();
        await StartAsync(service, session);
        var admissionReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAdmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int restartCount = 0;
        // Off the test thread: the callbacks block, and run on the caller when the unlock has already finished.
        Task<TerminalRecoveryStatus> recovery = Task.Run(() => service.RecoverAsync(
            session,
            maxAutomaticAttempts: 1,
            () => { restartCount++; return Task.CompletedTask; },
            () =>
            {
                admissionReached.SetResult();
                releaseAdmission.Task.GetAwaiter().GetResult();
            }));
        await admissionReached.Task;

        Assert.True(service.TryBeginClose());
        releaseAdmission.SetResult();
        TerminalRecoveryStatus result = await recovery;

        Assert.Equal(TerminalRecoveryStatus.Ignored, result);
        Assert.Equal(0, restartCount);
    }

    [Fact]
    public async Task RecoveryWinningAdmissionStartsCallbacksBeforeCloseWithoutHoldingLockAcrossAwait()
    {
        var service = new TerminalSessionOrchestrator();
        var session = new FakeSession();
        await StartAsync(service, session);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRestart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Off the test thread: the callbacks block, and run on the caller when the unlock has already finished.
        Task<TerminalRecoveryStatus> recovery = Task.Run(() => service.RecoverAsync(
            session,
            maxAutomaticAttempts: 1,
            () =>
            {
                admitted.SetResult();
                releaseAdmitted.Task.GetAwaiter().GetResult();
                restartEntered.SetResult();
                return releaseRestart.Task;
            }));
        await admitted.Task;
        var closeAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> close = Task.Run(() =>
        {
            closeAttempted.SetResult();
            return service.TryBeginClose();
        });
        await closeAttempted.Task;
        Assert.False(close.IsCompleted);

        releaseAdmitted.SetResult();
        await restartEntered.Task;
        Assert.True(await close.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(recovery.IsCompleted);

        releaseRestart.SetResult();
        Assert.Equal(TerminalRecoveryStatus.Completed, (await recovery));
    }

    [Fact]
    public async Task StalledRecoveryShortCircuitsWithoutCurrentSessionOrWhileClosing()
    {
        var service = new TerminalSessionOrchestrator();

        Assert.Equal(TerminalRecoveryStatus.Ignored, (await RecoverStalled(service)));

        var session = new FakeSession { IsStalled = true };
        await StartAsync(service, session);
        Assert.True(service.TryBeginClose());
        Assert.Equal(TerminalRecoveryStatus.Ignored, (await RecoverStalled(service)));
        Assert.Equal(0, session.StallProbeCount);
        Assert.Equal(0, session.ForceUnlockCount);
    }

    [Fact]
    public async Task StalledRecoveryDoesNotProbeWhileRecoveryIsActive()
    {
        var service = new TerminalSessionOrchestrator();
        var forceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeSession
        {
            IsStalled = true,
            ForceUnlockAction = () =>
            {
                forceEntered.SetResult();
                releaseForce.Task.GetAwaiter().GetResult();
            }
        };
        await StartAsync(service, session);
        Task<TerminalRecoveryStatus> recovery = Recover(service, session, maxAttempts: 10);
        await forceEntered.Task;

        Assert.Equal(TerminalRecoveryStatus.Ignored, (await RecoverStalled(service)));
        Assert.Equal(0, session.StallProbeCount);

        releaseForce.SetResult();
        Assert.Equal(TerminalRecoveryStatus.Completed, (await recovery));
    }

    [Fact]
    public async Task StalledRecoveryDoesNotProbeCurrentSessionDuringTransition()
    {
        var service = new TerminalSessionOrchestrator();
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeSession
        {
            IsStalled = true,
            StartAction = () =>
            {
                startEntered.SetResult();
                releaseStart.Task.GetAwaiter().GetResult();
            }
        };
        Task<bool> start = StartAsync(service, session);
        await startEntered.Task;
        Assert.Same(session, service.Current);

        Assert.Equal(TerminalRecoveryStatus.Ignored, (await RecoverStalled(service)));
        Assert.Equal(0, session.StallProbeCount);

        releaseStart.SetResult();
        Assert.True((await start));
    }

    [Fact]
    public async Task StalledRecoveryPassesTimeoutsAndIgnoresHealthySession()
    {
        var service = new TerminalSessionOrchestrator();
        var session = new FakeSession();
        await StartAsync(service, session);
        var initial = TimeSpan.FromSeconds(4);
        var idle = TimeSpan.FromSeconds(20);

        TerminalRecoveryStatus result = await service.RecoverStalledAsync(
            initial, idle, 1, () => Task.CompletedTask);

        Assert.Equal(TerminalRecoveryStatus.Ignored, result);
        Assert.Equal(1, session.StallProbeCount);
        Assert.Equal(initial, session.LastInitialOutputTimeout);
        Assert.Equal(idle, session.LastIdleOutputTimeout);
        Assert.Equal(0, session.ForceUnlockCount);
    }

    [Fact]
    public async Task StalledRecoveryRunsAutomaticRecoveryAndHonorsAttemptLimit()
    {
        var service = new TerminalSessionOrchestrator();
        var order = new List<string>();
        var session = new FakeSession
        {
            IsStalled = true,
            ForceUnlockAction = () => order.Add("force")
        };
        await StartAsync(service, session);

        TerminalRecoveryStatus first = await RecoverStalled(
            service,
            () => { order.Add("restart"); return Task.CompletedTask; });
        TerminalRecoveryStatus second = await RecoverStalled(service);

        Assert.Equal(TerminalRecoveryStatus.Completed, first);
        Assert.Equal(TerminalRecoveryStatus.LimitReached, second);
        Assert.Equal(["force", "restart"], order);
        Assert.Equal(2, session.StallProbeCount);
        Assert.Equal(1, session.ForceUnlockCount);
        Assert.Equal(1, service.AutoRecoveryAttempts);
    }

    [Fact]
    public async Task ConcurrentStalledRecoveryHasSingleRecoveryOwner()
    {
        var service = new TerminalSessionOrchestrator();
        var probesReady = new CountdownEvent(2);
        var releaseProbes = new ManualResetEventSlim();
        var forceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeSession
        {
            IsStalled = true,
            StallProbeAction = () =>
            {
                probesReady.Signal();
                releaseProbes.Wait();
            },
            ForceUnlockAction = () =>
            {
                forceEntered.SetResult();
                releaseForce.Task.GetAwaiter().GetResult();
            }
        };
        await StartAsync(service, session);

        Task<TerminalRecoveryStatus> first = Task.Run(() => RecoverStalled(service));
        Task<TerminalRecoveryStatus> second = Task.Run(() => RecoverStalled(service));
        probesReady.Wait();
        releaseProbes.Set();
        await forceEntered.Task;
        Task<TerminalRecoveryStatus> loser = await Task.WhenAny(first, second).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(TerminalRecoveryStatus.Ignored, (await loser));
        releaseForce.SetResult();
        TerminalRecoveryStatus[] results = await Task.WhenAll(first, second);

        Assert.Single(results, result => result == TerminalRecoveryStatus.Completed);
        Assert.Single(results, result => result == TerminalRecoveryStatus.Ignored);
        Assert.Equal(2, session.StallProbeCount);
        Assert.Equal(1, session.ForceUnlockCount);
    }

    [Fact]
    public async Task CloseStartingDuringStallProbePreventsRecoveryCallbacks()
    {
        var service = new TerminalSessionOrchestrator();
        var session = new FakeSession { IsStalled = true };
        await StartAsync(service, session);
        int restartCount = 0;

        TerminalRecoveryStatus result = await service.RecoverStalledAsync(
            TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(20),
            1,
            () => { restartCount++; return Task.CompletedTask; },
            () => Assert.True(service.TryBeginClose()));

        Assert.Equal(TerminalRecoveryStatus.Ignored, result);
        Assert.Equal(0, session.ForceUnlockCount);
        Assert.Equal(0, restartCount);
    }

    [Fact]
    public async Task SessionTransitionStartingDuringStallProbePreventsRecoveryCallbacks()
    {
        var service = new TerminalSessionOrchestrator();
        var stalled = new FakeSession { IsStalled = true };
        var replacement = new FakeSession();
        await StartAsync(service, stalled);
        var createEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? transition = null;
        int restartCount = 0;

        TerminalRecoveryStatus result = await service.RecoverStalledAsync(
            TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(20),
            1,
            () => { restartCount++; return Task.CompletedTask; },
            () => transition = service.StartAsync(
                async () =>
                {
                    createEntered.SetResult();
                    await releaseCreate.Task;
                    return replacement;
                },
                Wire,
                Unwire,
                () => { }));
        await createEntered.Task;

        Assert.Equal(TerminalRecoveryStatus.Ignored, result);
        Assert.Equal(0, stalled.ForceUnlockCount);
        Assert.Equal(0, restartCount);

        releaseCreate.SetResult();
        Assert.True((await transition!));
    }

    private static Task<TerminalRecoveryStatus> Recover(
        TerminalSessionOrchestrator service,
        FakeSession session,
        int maxAttempts = 1,
        bool restartError = false) =>
        service.RecoverAsync(
            session, maxAttempts,
            () => restartError
                ? Task.FromException(new InvalidOperationException("restart"))
                : Task.CompletedTask);

    private static Task<TerminalRecoveryStatus> RecoverStalled(
        TerminalSessionOrchestrator service,
        Func<Task>? restart = null) =>
        service.RecoverStalledAsync(
            TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(20),
            1,
            restart ?? (() => Task.CompletedTask));

    private static Task<bool> StartAsync(
        TerminalSessionOrchestrator service,
        FakeSession session) =>
        service.StartAsync(() => Task.FromResult<ITerminalSession>(session), Wire, Unwire, () => { });

    private static void Wire(ITerminalSession session) { }
    private static void Unwire(ITerminalSession session) { }

    private sealed class FakeSession : ITerminalSession
    {
        private int _stallProbeCount;

        public TerminalSessionCapabilities Capabilities { get; } = new(
            TerminalSessionKind.ConPty, SupportsResize: true, SupportsTerminalInput: true);
        public Exception? StartError { get; init; }
        public Exception? DisposeError { get; init; }
        public Action? ForceUnlockAction { get; set; }
        public Action? StartAction { get; set; }
        public Action? StallProbeAction { get; set; }
        public bool IsStalled { get; set; }
        public int StartCount { get; private set; }
        public int DisposeCount { get; private set; }
        public int ForceUnlockCount { get; private set; }
        public int StallProbeCount => Volatile.Read(ref _stallProbeCount);
        public TimeSpan LastInitialOutputTimeout { get; private set; }
        public TimeSpan LastIdleOutputTimeout { get; private set; }
        public event EventHandler<string>? OutputReceived { add { } remove { } }
        public event EventHandler<int>? Exited { add { } remove { } }
        public void Start()
        {
            StartCount++;
            StartAction?.Invoke();
            if (StartError is not null) throw StartError;
        }
        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return DisposeError is null
                ? ValueTask.CompletedTask
                : ValueTask.FromException(DisposeError);
        }
        public void Dispose() => DisposeCount++;
        public bool TryForceUnlock(uint exitCode = 1)
        {
            ForceUnlockCount++;
            ForceUnlockAction?.Invoke();
            return true;
        }
        public bool IsOutputStalled(TimeSpan initialOutputTimeout, TimeSpan idleOutputTimeout)
        {
            Interlocked.Increment(ref _stallProbeCount);
            LastInitialOutputTimeout = initialOutputTimeout;
            LastIdleOutputTimeout = idleOutputTimeout;
            StallProbeAction?.Invoke();
            return IsStalled;
        }
        public void Resize(short columns, short rows) { }
        public void Write(string input) { }
        public void Write(byte[] input) { }
    }
}
