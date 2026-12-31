using Terminal.Sessions;

namespace Terminal.Tabs;

internal enum TerminalRecoveryStatus
{
    Completed,
    Ignored,
    LimitReached,
    Failed
}

internal sealed class TerminalSessionOrchestrator
{
    private readonly TerminalSessionLifecycleCoordinator _lifecycle = new();
    private readonly object _closeRecoveryGate = new();
    private int _isRecovering;
    private int _isClosing;
    private int _autoRecoveryAttempts;

    public ITerminalSession? Current => _lifecycle.Current;
    public bool IsTransitionActive => _lifecycle.IsTransitionActive;
    public bool IsCurrent(ITerminalSession session) => _lifecycle.IsCurrent(session);
    public bool IsRecovering => Volatile.Read(ref _isRecovering) != 0;
    public bool IsClosing => Volatile.Read(ref _isClosing) != 0;
    public int AutoRecoveryAttempts => Volatile.Read(ref _autoRecoveryAttempts);

    public void ResetRecoveryAttempts() => Interlocked.Exchange(ref _autoRecoveryAttempts, 0);

    public bool TryBeginClose()
    {
        lock (_closeRecoveryGate)
        {
            return Interlocked.CompareExchange(ref _isClosing, 1, 0) == 0;
        }
    }

    public Task<TerminalRecoveryStatus> RecoverStalledAsync(
        TimeSpan initialOutputTimeout,
        TimeSpan idleOutputTimeout,
        int maxAutomaticAttempts,
        Func<Task> restart,
        Action? afterStallProbe = null)
    {
        if (Current is { } session && !IsBusy && session.IsOutputStalled(initialOutputTimeout, idleOutputTimeout))
        {
            afterStallProbe?.Invoke();
            if (!IsBusy)
            {
                return RecoverAsync(session, maxAutomaticAttempts, restart);
            }
        }

        return Task.FromResult(TerminalRecoveryStatus.Ignored);
    }

    private bool IsBusy => IsRecovering || IsTransitionActive || IsClosing;

    public async Task<TerminalRecoveryStatus> RecoverAsync(
        ITerminalSession? session,
        int maxAutomaticAttempts,
        Func<Task> restart,
        Action? beforeRestartAdmission = null)
    {
        if (session is null || !_lifecycle.IsCurrent(session) || IsClosing ||
            Interlocked.CompareExchange(ref _isRecovering, 1, 0) != 0)
        {
            return TerminalRecoveryStatus.Ignored;
        }

        try
        {
            if (AutoRecoveryAttempts >= maxAutomaticAttempts)
            {
                return TerminalRecoveryStatus.LimitReached;
            }

            Interlocked.Increment(ref _autoRecoveryAttempts);

            _ = await Task.Run(() => session.TryForceUnlock());
            beforeRestartAdmission?.Invoke();
            Task restartTask;
            lock (_closeRecoveryGate)
            {
                if (!_lifecycle.IsCurrent(session) || IsClosing)
                {
                    return TerminalRecoveryStatus.Ignored;
                }

                restartTask = restart();
            }

            await restartTask;
            return TerminalRecoveryStatus.Completed;
        }
        catch (Exception)
        {
            return TerminalRecoveryStatus.Failed;
        }
        finally
        {
            Volatile.Write(ref _isRecovering, 0);
        }
    }

    /// <summary>Replaces the current session. False when closing, or when the new one could not start.</summary>
    public async Task<bool> StartAsync(
        Func<Task<ITerminalSession>> createSession,
        Action<ITerminalSession> wireEvents,
        Action<ITerminalSession> unwireEvents,
        Action resetView)
    {
        await _lifecycle.BeginTransitionAsync();
        try
        {
            ITerminalSession? candidate = null;
            bool started = false;
            try
            {
                await ReleaseAsync(_lifecycle.DetachCurrent(), unwireEvents);
                resetView();
                if (!IsClosing)
                {
                    candidate = await createSession();
                    wireEvents(candidate);
                    _lifecycle.Attach(candidate);
                    await Task.Run(candidate.Start);
                    started = !IsClosing;
                }
            }
            catch (Exception)
            {
                // The candidate is released below, as when a close overtook it.
            }

            if (!started && candidate is not null)
            {
                if (_lifecycle.IsCurrent(candidate))
                {
                    _lifecycle.DetachCurrent();
                }

                await ReleaseAsync(candidate, unwireEvents);
            }

            return started;
        }
        finally
        {
            _lifecycle.EndTransition();
        }
    }

    /// <summary>False when <paramref name="expectedSession"/> is no longer the current one.</summary>
    public async Task<bool> StopAsync(
        ITerminalSession? expectedSession,
        bool forceTerminate,
        Action<ITerminalSession> unwireEvents,
        Action resetView)
    {
        await _lifecycle.BeginTransitionAsync();
        try
        {
            if (!_lifecycle.MatchesExpected(expectedSession))
            {
                return false;
            }

            await ReleaseAsync(_lifecycle.DetachCurrent(), unwireEvents, resetView, forceTerminate);
            return true;
        }
        finally
        {
            _lifecycle.EndTransition();
        }
    }

    /// <summary>The process ended: takes in the output still on its way, then stops the session unless another replaced it.</summary>
    public async Task<bool> HandleExitAsync(
        ITerminalSession session,
        int drainPasses,
        TimeSpan drainInterval,
        Action<bool> flushOutput,
        Action<ITerminalSession> unwireEvents,
        Action resetView,
        Func<TimeSpan, Task>? delay = null)
    {
        try
        {
            if (!_lifecycle.TryClaimExit(session, out long generation))
            {
                return false;
            }

            delay ??= Task.Delay;
            for (int pass = 0; _lifecycle.ShouldContinueExit(session, generation); pass++)
            {
                bool drained = pass >= drainPasses;
                flushOutput(drained);
                if (drained)
                {
                    return await StopAsync(session, false, unwireEvents, resetView);
                }

                await delay(drainInterval);
            }
        }
        catch (Exception)
        {
            // Nobody waits for the outcome.
        }

        return false;
    }

    /// <summary>Lets go of a session. Every step runs even if the one before failed: the session must be disposed either way.</summary>
    private async Task ReleaseAsync(
        ITerminalSession? session,
        Action<ITerminalSession> unwireEvents,
        Action? resetView = null,
        bool forceTerminate = false)
    {
        if (session is not null)
        {
            Quietly(() => unwireEvents(session));
        }

        if (resetView is not null)
        {
            Quietly(resetView);
        }

        if (session is null)
        {
            return;
        }

        if (forceTerminate)
        {
            await Task.Run(() => Quietly(() => session.TryForceUnlock()));
        }

        if (_lifecycle.TryClaimDisposal(session))
        {
            try
            {
                await Task.Run(() => session.DisposeAsync().AsTask());
            }
            catch (Exception)
            {
            }
        }
    }

    private static void Quietly(Action action)
    {
        try
        {
            action();
        }
        catch (Exception)
        {
        }
    }
}
