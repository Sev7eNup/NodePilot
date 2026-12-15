using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using NodePilot.Core.Interfaces;

namespace NodePilot.Engine.Debug;

/// <summary>
/// The resume command the user sends from the UI once an execution is paused at a
/// breakpoint. Continue = keep running until the next breakpoint. StepOver = run the
/// next step and then pause again immediately afterward (whether or not that step has
/// a breakpoint of its own). Stop = cancel the execution.
/// </summary>
public enum ResumeCommand { Continue, StepOver, Stop }

/// <summary>
/// Payload of the resume message. <c>Overrides</c> holds user-edited variable values —
/// this is the "what-if" part of the feature's UX: the user can change an execution
/// value, click Continue, and downstream steps see the new value. Keys such as
/// "manual.foo" and "stepName.param.host" mirror the variables dictionary;
/// global values remain protected by the coordinator's override validation.
/// </summary>
public sealed record ResumeRequest(
    ResumeCommand Command,
    IReadOnlyDictionary<string, string>? Overrides);

/// <summary>
/// Per-execution state of the debugger. Lives only in the in-memory dictionary
/// <c>WorkflowEngine._debugHandles</c> — a process restart terminates any paused
/// executions. The engine calls <see cref="AwaitResumeAsync"/> when a breakpoint is
/// reached; the API controller calls <see cref="Resume"/> when the user clicks resume.
/// <see cref="_pending"/> is keyed by step ID so concurrent pauses on parallel
/// branches each get their own TaskCompletionSource.
/// </summary>
public sealed class DebugHandle
{
    private sealed record PendingPause(TaskCompletionSource<ResumeRequest> Completion,
        DebugPausedStepSnapshot? Snapshot);
    private readonly ConcurrentDictionary<string, PendingPause> _pending = new();
    private readonly object _pauseClockLock = new();
    private int _activePauses;
    private long _pauseStarted;

    /// <summary>Maximum minutes a step is allowed to wait at a breakpoint before it is
    /// automatically cancelled. Guards against zombie executions when the user closes
    /// the browser tab. Config key: <c>Engine:Debug:MaxPauseMinutes</c>, default 10.</summary>
    public int MaxPauseMinutes { get; init; } = 10;

    /// <summary>Original execution timeout from the caller, in seconds. 0/null = no
    /// timeout. On resume we compute: remaining = OriginalTimeoutSeconds - elapsed +
    /// TotalPausedDuration, so time spent paused is not charged against the workflow's
    /// timeout budget.</summary>
    public int? OriginalTimeoutSeconds { get; init; }

    /// <summary>Names of the run's global variables classified as secret. Their values are
    /// masked in every pause snapshot.</summary>
    public IReadOnlySet<string> SecretGlobalNames { get; init; } = new HashSet<string>();

    /// <summary>Next-stop flag: true when the last resume was a StepOver, meaning the
    /// next step must pause too, even without a breakpoint of its own.
    ///
    /// A single flag (not a per-step map) is enough because StepOver only applies to the
    /// very next step; consuming it resets it. With parallel branches, the first branch
    /// to pause consumes the flag and the rest keep running unhindered — a deliberate
    /// trade-off, since step-over is inherently ambiguous across parallel branches.</summary>
    public bool StepOverArmed { get; set; }

    /// <summary>Time during which at least one step was paused. Excludes debugger wait time
    /// from the workflow timeout budget.</summary>
    public TimeSpan TotalPausedDuration { get; private set; }

    internal void BeginPause(CancellationTokenSource executionCts)
    {
        lock (_pauseClockLock)
        {
            if (_activePauses++ != 0) return;
            _pauseStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            if (OriginalTimeoutSeconds is > 0)
                executionCts.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    internal void EndPause(DateTime executionStartedAt, CancellationTokenSource executionCts)
    {
        lock (_pauseClockLock)
        {
            if (--_activePauses != 0) return;
            TotalPausedDuration += System.Diagnostics.Stopwatch.GetElapsedTime(_pauseStarted);
            if (OriginalTimeoutSeconds is not > 0) return;
            var remaining = TimeSpan.FromSeconds(OriginalTimeoutSeconds.Value)
                - (DateTime.UtcNow - executionStartedAt) + TotalPausedDuration;
            executionCts.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }
    }

    /// <summary>Waits for a resume command to arrive for the given step. The engine
    /// thread blocks here until either <see cref="Resume"/> is called or
    /// <paramref name="ct"/> is cancelled. The TaskCompletionSource is only registered
    /// inside this call, so a resume that arrives too early can't set a signal that
    /// nothing is listening for.</summary>
    public Task<ResumeRequest> AwaitResumeAsync(string stepId, CancellationToken ct,
        DebugPausedStepSnapshot? snapshot = null)
    {
        var tcs = new TaskCompletionSource<ResumeRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingPause(tcs, snapshot is null ? null : snapshot with
        {
            Variables = new ReadOnlyDictionary<string, string>(
                new Dictionary<string, string>(snapshot.Variables, StringComparer.OrdinalIgnoreCase))
        });
        _pending[stepId] = pending;
        return WaitAsync();

        async Task<ResumeRequest> WaitAsync()
        {
            using var registration = ct.Register(() => tcs.TrySetCanceled(ct));
            try { return await tcs.Task.ConfigureAwait(false); }
            finally
            {
                // Remove only this pause, even if a later pause reused the same step id.
                ((ICollection<KeyValuePair<string, PendingPause>>)_pending)
                    .Remove(new(stepId, pending));
            }
        }
    }

    /// <summary>Signals resume for the given step. Returns false if no step with this ID
    /// is currently paused and waiting (the user clicked resume on a step that isn't
    /// paused — the API responds 409).</summary>
    public bool Resume(string stepId, ResumeRequest request)
    {
        if (DebugOverrides.Validate(request.Overrides) is { } error)
            throw new ArgumentException(error, nameof(request));
        if (!_pending.TryRemove(stepId, out var pending)) return false;
        return pending.Completion.TrySetResult(request);
    }

    /// <summary>IDs of steps currently paused and waiting. For debugging / tests.</summary>
    public IEnumerable<string> PendingSteps => _pending.Keys;

    public IReadOnlyCollection<DebugPausedStepSnapshot> PausedSnapshots => _pending.Values
        .Select(p => p.Snapshot).OfType<DebugPausedStepSnapshot>().ToArray();

    /// <summary>Signals "Stop" to every currently paused step, used by the cancel
    /// endpoint so the engine thread exits its pause cleanly and the execution
    /// terminates as Cancelled. Without this, cancelling the token source alone would
    /// leave the engine thread blocked until the pause guard's own timeout fires.</summary>
    public void ReleaseAllAsStop()
    {
        foreach (var key in _pending.Keys.ToList())
        {
            if (_pending.TryRemove(key, out var pending))
                pending.Completion.TrySetResult(new ResumeRequest(ResumeCommand.Stop, null));
        }
    }
}
