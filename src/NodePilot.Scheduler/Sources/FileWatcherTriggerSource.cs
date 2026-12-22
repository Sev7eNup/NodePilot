using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NodePilot.Engine.Security;

namespace NodePilot.Scheduler.Sources;

/// <summary>
/// Watches a directory for file create/change/delete events. Config keys:
///   directory (required) — absolute path to watch
///   filter (optional) — glob like "*.log", default "*"
///   watchType (optional) — "created" | "changed" | "deleted" | "renamed" | "any" (default "created")
///   includeSubdirectories (optional, default false)
/// Debounces duplicate events within 500 ms.
///
/// Path safety: the directory must resolve inside one of the roots listed under
/// <c>Trigger:FileWatcher:AllowedRoots</c>. System directories (Windows, Program Files,
/// user profile secret subtrees) are blocked even when the root list is empty so a
/// workflow author can't point the API process at <c>C:\Windows\System32</c> and harvest
/// metadata. Admins who genuinely need a system path can add it to AllowedRoots.
/// </summary>
public class FileWatcherTriggerSource : ITriggerSource
{
    public string ActivityType => "fileWatcherTrigger";

    /// <summary>
    /// Faulted once the watcher is provably dead. Pure field read — no I/O, per the
    /// <see cref="ITriggerSource.Health"/> contract.
    ///
    /// Deliberately NOT derived from <c>_watcher.EnableRaisingEvents</c>: in the runtime's
    /// <c>Monitor()</c> re-issue failure path the directory handle is disposed but <c>_enabled</c>
    /// is never cleared, so the property still reads <c>true</c> on a corpse. Worse, the setter
    /// early-returns when the value is unchanged, so assigning <c>true</c> again cannot revive it.
    /// Only a fresh <see cref="FileSystemWatcher"/> instance works — which is why the verdict goes
    /// to the orchestrator instead of being handled locally.
    /// </summary>
    public TriggerHealth Health =>
        _faultReason is { } reason ? TriggerHealth.Faulted(reason) : TriggerHealth.Healthy;

    private readonly ILogger<FileWatcherTriggerSource> _logger;
    private readonly IConfiguration _config;
    private FileSystemWatcher? _watcher;
    private TriggerContext? _ctx;
    private string? _directory;
    private string _filter = "*";
    private string _watchType = "created";
    private bool _includeSubdirectories;
    private CancellationTokenSource? _deliveryCts;
    private readonly SemaphoreSlim _deliveryGate = new(1, 1);
    private Dictionary<string, FileStamp> _snapshot = new(StringComparer.OrdinalIgnoreCase);
    private TriggerCheckpoint? _checkpoint;
    // True when _snapshot holds non-firing events the durable checkpoint does not have yet.
    // Read and written only under _deliveryGate.
    private bool _snapshotDirty;

    // Native events are numbered as they are raised; their deliveries run in that order.
    private long _nativeEventSeq;
    // Number of the last native event whose delivery ran. Read and written only under _deliveryGate.
    private long _nativeEventsDone;
    // Changes reconciliation delivered whose native report may still arrive, by path.
    // Read and written only under _deliveryGate.
    private readonly Dictionary<string, ReconciledChange> _reconciled = new(StringComparer.OrdinalIgnoreCase);
    // Changes whose delivery failed, by path. The run may have been stored all the same, so the next
    // attempt keeps the event key and the stored receipt prevents a second run.
    // Read and written only under _deliveryGate.
    private readonly Dictionary<string, ReconciledChange> _unconfirmed = new(StringComparer.OrdinalIgnoreCase);

    // Files that started the workflow with watchType "created", by current path. Lets a scan tell a
    // renamed file from a new one when the watcher lost the reports about it.
    // Read and written only under _deliveryGate.
    private readonly Dictionary<string, FileIdentity> _started = new(StringComparer.OrdinalIgnoreCase);

    // null == healthy. Written by OnWatcherError and ProbeLoopAsync; read by the orchestrator's
    // sync pass on a different thread, hence volatile.
    private volatile string? _faultReason;

    private CancellationTokenSource? _probeCts;
    private Task? _probeTask;

    // Takes the first inventory of the directory. Runs on after StartAsync when it is slow.
    private Task? _baselineTask;
    private volatile bool _baselineReady;
    private volatile bool _disposing;

    /// <inheritdoc />
    public bool IsStarting => !_baselineReady;

    // One reconciliation at a time, at most one more waiting. The scan runs outside _deliveryGate,
    // so native events keep firing while a large directory is read.
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    // The scan that is waiting to start, and the one that is running. Native events are noted in
    // them, which happens only under _deliveryGate.
    private ScanWindow? _requestedScan;
    private ScanWindow? _runningScan;

    // A single failed probe must never evict a healthy watcher — that would cause exactly the
    // event loss the probe exists to prevent. Not configurable: the cost is only detection
    // latency (<= 2x the probe interval) against a baseline of "dead forever".
    private const int ProbeFailuresBeforeFault = 2;

    /// <summary>
    /// How this source decides a path is reachable — used both when registering and by the health
    /// probe, so there is one answer to that question.
    ///
    /// Test-only seam. Neither case can be staged against the real filesystem: deleting a watched
    /// directory DOES raise an FSW Error (Win32Exception, access denied), so the primary fault path
    /// fires first and masks the probe entirely, and a path that hangs instead of answering needs a
    /// genuinely unreachable host. Production never assigns this.
    /// </summary>
    internal Func<string, bool> DirectoryProbe { get; set; } = Directory.Exists;
    internal Func<string, string, bool, CancellationToken, IEnumerable<string>> SnapshotFiles { get; set; }
        = FileWatcherPathGuard.EnumerateFilesReparseFree;

    // M-28: per-path debounce. A single DateTime was wrong because two simultaneous writes
    // to different files ("a.log" + "b.log") would suppress one of them. Keep a tiny map
    // keyed on full-path and prune when it grows so a high-churn directory doesn't leak.
    private readonly ConcurrentDictionary<string, DateTime> _lastFirePerPath = new();
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromMilliseconds(500);

    public FileWatcherTriggerSource(ILogger<FileWatcherTriggerSource> logger, IConfiguration config)
    {
        _logger = logger;
        _config = config;
    }

    public async Task StartAsync(TriggerContext context, CancellationToken ct)
    {
        _ctx = context;
        var cfg = context.Config;
        var dir = cfg.TryGetProperty("directory", out var d) ? d.GetString() : null;
        if (string.IsNullOrWhiteSpace(dir))
            throw new InvalidOperationException("FileWatcherTrigger: 'directory' is required");

        var filter = cfg.TryGetProperty("filter", out var f) ? f.GetString() ?? "*" : "*";
        var watchType = (cfg.TryGetProperty("watchType", out var wt) ? wt.GetString() : null)?.ToLowerInvariant() ?? "created";
        var includeSub = cfg.TryGetProperty("includeSubdirectories", out var is_) && is_.ValueKind == JsonValueKind.True;

        _directory = dir;
        _filter = filter;
        _watchType = watchType;
        _includeSubdirectories = includeSub;
        _deliveryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Opening the directory happens off this thread under a hard deadline. Three calls
        // can block on the SMB redirector for tens of seconds against an unreachable host — the
        // explicit Directory.Exists, the FileSystemWatcher constructor (CheckPathValidity does its
        // own Directory.Exists), and the arming assignment (which opens the directory handle).
        // The orchestrator's sync pass registers triggers sequentially, so an unbounded start on
        // one dead UNC path stalls trigger reconciliation for the whole installation.
        // Bounding at the orchestrator's call site would not work: this method does its work
        // inline, so by the time a Task exists to WaitAsync on, the blocking already happened.
        var pathTimeout = TimeSpan.FromSeconds(
            Math.Max(1, _config.GetValue<int?>("Trigger:FileWatcher:PathTimeoutSeconds") ?? 5));

        _checkpoint = await context.ReadCheckpointAsync();

        // Held until the baseline is in place. The event handlers take the same gate, so a file
        // arriving after arming waits and is then delivered against the correct baseline.
        var delivery = _deliveryCts;
        await _deliveryGate.WaitAsync(ct);
        try
        {
            await RunBoundedAsync(
                () => BuildAndArmWatcher(dir, filter, includeSub, delivery.Token),
                pathTimeout, static w => w.Dispose(), ct);
        }
        catch (Exception ex)
        {
            // An abandoned build may still arm its watcher; its events must not be delivered.
            await delivery.CancelAsync();
            Volatile.Write(ref _watcher, null);
            _deliveryGate.Release();
            if (ex is TimeoutException)
                throw new TimeoutException(
                    $"FileWatcherTrigger: directory '{dir}' did not respond within {pathTimeout.TotalSeconds:F0}s " +
                    "(unreachable share or hung SMB redirector).");
            throw;
        }

        // The inventory grows with the directory, so it has no deadline. A quick one finishes here
        // and its errors fail the registration; a slow one continues in the background.
        var baseline = EstablishBaselineAsync(context, dir, delivery);
        _baselineTask = baseline;
        await Task.WhenAny(baseline, Task.Delay(pathTimeout, ct));
        if (baseline.IsCompleted || ct.IsCancellationRequested)
        {
            try { await baseline; }
            catch
            {
                await DisposeAsync();
                throw;
            }
        }
        else
        {
            _logger.LogInformation(
                "FileWatcher: first scan of {Dir} is taking longer than {Seconds}s and continues in the background. "
                + "Events are delivered once it has finished.", dir, pathTimeout.TotalSeconds);
            _baselineTask = ObserveBackgroundBaselineAsync(baseline, dir, ct);
        }

        var probeSeconds = _config.GetValue<int?>("Trigger:FileWatcher:HealthProbeSeconds") ?? 60;
        if (probeSeconds > 0)
        {
            _probeCts = new CancellationTokenSource();
            _probeTask = ProbeLoopAsync(dir, TimeSpan.FromSeconds(probeSeconds), pathTimeout, _probeCts.Token);
        }

        _logger.LogInformation("FileWatcher: watching {Dir} filter={Filter} type={Type} sub={Sub}",
            dir, filter, watchType, includeSub);
    }

    /// <summary>
    /// Takes the first snapshot and stores it as the checkpoint. The caller holds
    /// <c>_deliveryGate</c>; this method releases it. On failure every event waiting behind the gate
    /// is dropped, because there is no baseline to deliver it against.
    /// </summary>
    private async Task EstablishBaselineAsync(
        TriggerContext context, string dir, CancellationTokenSource delivery)
    {
        var ct = delivery.Token;
        try
        {
            var initialSnapshot = await RunBoundedAsync(
                () => CaptureSnapshot(ct), Timeout.InfiniteTimeSpan, disposeAbandoned: null, ct);

            var position = JsonSerializer.Serialize(initialSnapshot);
            if (_checkpoint is null)
            {
                var seeded = new TriggerCheckpoint(position, $"file-seed:{Guid.NewGuid():N}");
                if (!await context.InitializeCheckpointAsync(seeded))
                    throw new InvalidOperationException("FileWatcherTrigger: durable snapshot could not be initialized");
                _checkpoint = seeded;
            }
            else
            {
                // Changes made while this source was not running are skipped, not replayed: the
                // snapshot taken just now becomes the new baseline. Written with SaveCheckpointAsync
                // because InitializeCheckpointAsync returns early for an existing row with a matching
                // configuration hash and would leave the stale snapshot in place — the next start
                // would then diff against it and deliver the very window this skipped.
                var skipped = CountChanges(DeserializeSnapshot(_checkpoint.Position), initialSnapshot);
                var advanced = new TriggerCheckpoint(position, $"file-skip:{Guid.NewGuid():N}");
                if (!await context.SaveCheckpointAsync(advanced))
                    throw new InvalidOperationException(
                        "FileWatcherTrigger: durable snapshot could not be advanced past the missed window");
                _checkpoint = advanced;

                if (skipped > 0)
                {
                    SchedulerMetrics.TriggerFiresSkipped.Add(skipped,
                        new KeyValuePair<string, object?>("trigger_type", ActivityType));
                    _logger.LogWarning(
                        "FileWatcher: skipped {Skipped} change(s) in '{Dir}' for workflow {WorkflowId} node "
                        + "{NodeId} that happened while the source was not running. Missed changes are never replayed.",
                        skipped, dir, context.WorkflowId, context.NodeId);
                }
            }
            _snapshot = initialSnapshot;
            _baselineReady = true;
        }
        catch
        {
            await delivery.CancelAsync();
            throw;
        }
        finally
        {
            _deliveryGate.Release();
        }
    }

    private async Task ObserveBackgroundBaselineAsync(Task baseline, string dir, CancellationToken hostCt)
    {
        try
        {
            await baseline;
            _logger.LogInformation("FileWatcher: first scan of {Dir} finished.", dir);
        }
        catch (Exception ex)
        {
            if (_disposing || hostCt.IsCancellationRequested) return;
            _faultReason ??= $"first scan of '{dir}' failed: {ex.Message}";
            SchedulerMetrics.TriggerPollErrors.Add(1,
                new KeyValuePair<string, object?>("trigger_type", ActivityType),
                new KeyValuePair<string, object?>("error_class", ex.GetType().Name));
            _logger.LogWarning(ex, "FileWatcher: first scan of {Dir} failed. The orchestrator re-creates the source.", dir);
        }
    }

    /// <summary>
    /// Catches the watcher dying without raising Error: when the host behind a share goes away
    /// hard, the pending ReadDirectoryChangesW is simply never completed by the redirector, so no
    /// fault is ever delivered and the watcher is silently deaf. This is strictly a backstop —
    /// measured behavior is that both a vanishing share and a deleted local directory normally do
    /// raise Error, which faults the source within milliseconds instead of within a probe interval.
    ///
    /// KNOWN GAP: this does not catch an SMB session that reconnects without re-arming the
    /// server-side change notification — Directory.Exists returns true in that state. Detecting
    /// that would need an active canary (writing a sentinel file into a user's directory, which
    /// would also fire the trigger), which is not worth it.
    ///
    /// Runs on its own task, never on the orchestrator's sync pass: Directory.Exists against a
    /// dead UNC path can block for the SMB timeout, and stalling here only delays this source's
    /// own next probe.
    /// </summary>
    private async Task ProbeLoopAsync(string dir, TimeSpan interval, TimeSpan timeout, CancellationToken ct)
    {
        var consecutiveFailures = 0;
        var reconciliation = Task.CompletedTask;
        var slowScanLogged = false;
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                // Already faulted through the Error event — the orchestrator owns the case now.
                if (_faultReason is not null) return;

                bool reachable;
                try
                {
                    reachable = await RunBoundedAsync(
                        () => DirectoryProbe(dir), timeout, disposeAbandoned: null, ct);
                }
                catch (TimeoutException)
                {
                    reachable = false;
                }

                if (reachable)
                {
                    consecutiveFailures = 0;
                    // Recovers changes the watcher did not report, for example after a buffer overflow.
                    // Not awaited: a long scan must not stop the reachability probe.
                    if (reconciliation.IsCompleted)
                    {
                        slowScanLogged = false;
                        reconciliation = RunReconciliationAsync(dir, ct);
                    }
                    else if (!slowScanLogged)
                    {
                        slowScanLogged = true;
                        _logger.LogWarning(
                            "FileWatcher: scanning {Dir} takes longer than the {Interval}s probe interval. {Effect}",
                            dir, interval.TotalSeconds,
                            _baselineReady
                                ? "The watcher stays active."
                                : "This is the first scan; no workflow starts until it has finished.");
                    }
                    continue;
                }
                if (++consecutiveFailures < ProbeFailuresBeforeFault) continue;

                _faultReason ??= $"directory '{dir}' unreachable on {consecutiveFailures} consecutive health probes";
                SchedulerMetrics.TriggerPollErrors.Add(1,
                    new KeyValuePair<string, object?>("trigger_type", "fileWatcherTrigger"),
                    new KeyValuePair<string, object?>("error_class", "HealthProbeUnreachable"));
                _logger.LogWarning(
                    "FileWatcher health probe: {Reason}. Marking the source faulted so the orchestrator re-creates it.",
                    _faultReason);
                return; // one verdict is enough; the orchestrator takes it from here
            }
        }
        catch (OperationCanceledException) { /* disposal */ }
        finally { await reconciliation; }
    }

    private async Task RunReconciliationAsync(string dir, CancellationToken ct)
    {
        try { await ReconcileAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* disposal */ }
        catch (InvalidOperationException ex)
        {
            _faultReason ??= $"unsafe reconciliation path: {ex.Message}";
            _logger.LogWarning(ex, "FileWatcher reconciliation rejected an unsafe path in {Dir}.", dir);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FileWatcher reconciliation scan failed for {Dir}.", dir);
        }
    }

    /// <summary>
    /// Runs a blocking filesystem call off the caller's thread under a hard deadline.
    ///
    /// TRADEOFF: on timeout the work is abandoned but its thread stays blocked in the OS call
    /// until that call returns — there is no way to cancel a pending SMB operation. Bounded in
    /// practice: at most one orphan per registration attempt or probe tick. If the abandoned work
    /// still produces a result, <paramref name="disposeAbandoned"/> releases it — an armed
    /// FileSystemWatcher nobody owns would otherwise keep firing workflows forever.
    ///
    /// Internal so the deadline and the abandon-cleanup are testable without a hung network path.
    /// </summary>
    internal static async Task<T> RunBoundedAsync<T>(
        Func<T> work, TimeSpan timeout, Action<T>? disposeAbandoned, CancellationToken ct)
    {
        // A dedicated thread, so the deadline measures the filesystem call rather than the wait
        // for a pool thread, and a hung SMB call does not hold a pool thread.
        var task = Task.Factory.StartNew(
            work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            return await task.WaitAsync(timeout, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _ = task.ContinueWith(
                t =>
                {
                    if (t.IsCompletedSuccessfully) disposeAbandoned?.Invoke(t.Result);
                    else _ = t.Exception; // observe, so an abandoned failure isn't an unobserved fault
                },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>
    /// Constructs, subscribes and arms the watcher. Runs on a thread-pool thread under the
    /// caller's deadline — everything here may block on an unreachable path.
    /// </summary>
    private FileSystemWatcher BuildAndArmWatcher(
        string dir, string filter, bool includeSub, CancellationToken deliveryCt)
    {
        // Keep canonicalization in the same bounded target-side operation as handle creation,
        // immediately before the first filesystem touch. A concurrent rename after this check
        // is still an OS-level race; ACLs on watched roots remain the authoritative control.
        ValidateDirectory(dir);

        // Kept even though the FileSystemWatcher constructor checks the path itself: this
        // produces the friendly DirectoryNotFoundException that callers and tests rely on,
        // where CheckPathValidity would throw a raw ArgumentException.
        if (!DirectoryProbe(dir))
            throw new DirectoryNotFoundException($"FileWatcherTrigger: directory '{dir}' does not exist");

        // The subtree is checked for reparse points by the baseline scan. No event is delivered
        // before that scan has succeeded.

        var watcher = new FileSystemWatcher(dir, filter)
        {
            IncludeSubdirectories = includeSub,
            EnableRaisingEvents = false,
            // M-28: default InternalBufferSize is 8 KiB which overflows quickly under a
            // burst (tens of events in the same millisecond). Overflow drops events
            // silently. 64 KiB is the FSW-documented practical upper bound — beyond that
            // the kernel either rejects the allocation or the cost outweighs the benefit.
            InternalBufferSize = 65536,
        };

        // Subscribe to Error so a buffer overflow is logged and a fatal handle failure marks this
        // source unhealthy — the orchestrator then disposes and re-creates it.
        watcher.Error += OnWatcherError;

        void HandleEvent(string action, string path, string? oldPath = null)
        {
            // Identity guard: a build whose deadline expired is abandoned but may still finish
            // and arm itself on its orphaned thread. Only the instance StartAsync published may
            // fire — otherwise a timed-out registration attempt would keep triggering workflows.
            if (!ReferenceEquals(watcher, Volatile.Read(ref _watcher))) return;

            // A junction can be created after the startup preflight. Never dispatch an event
            // whose current path traverses one; validation uses link-local attributes and thus
            // does not itself follow a link to a UNC target.
            try { FileWatcherPathGuard.Validate(_config, path); }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(
                    ex,
                    "FileWatcher suppressed {Action} event for unsafe path '{Path}'",
                    action,
                    path);
                return;
            }

            // Count every raw FSW event before debounce — operators chasing "trigger fires too
            // often" need to see whether the noise is the watcher itself or our dispatch.
            SchedulerMetrics.TriggerEvents.Add(1,
                new KeyValuePair<string, object?>("trigger_type", "fileWatcherTrigger"),
                new KeyValuePair<string, object?>("event_kind", action));

            var shouldFire = Watches(action);
            var now = DateTime.UtcNow;
            if (shouldFire)
            {
                var last = _lastFirePerPath.TryGetValue(path, out var prev) ? prev : DateTime.MinValue;
                // Debounce suppresses only the fire. The event still updates the snapshot,
                // otherwise reconcile sees the stale stamp and delivers the same write again.
                if ((now - last) < DebounceWindow) shouldFire = false;
                else _lastFirePerPath[path] = now;
            }

            // Prune the per-path map when it grows beyond a reasonable threshold. Cheap
            // and amortized — the map only grows under a genuinely high-churn directory,
            // and entries older than 10 min can never contribute to another debounce hit.
            if (_lastFirePerPath.Count > 1000)
            {
                var cutoff = now.AddMinutes(-10);
                foreach (var kv in _lastFirePerPath)
                    if (kv.Value < cutoff)
                        _lastFirePerPath.TryRemove(kv.Key, out _);
            }

            TriggerFireObserver.Observe(
                DeliverObservedAsync(
                    action, path, oldPath, shouldFire, Interlocked.Increment(ref _nativeEventSeq),
                    $"file:{Guid.NewGuid():N}", new Dictionary<string, string>
                {
                    ["fileAction"] = action,
                    ["filePath"] = path,
                    ["fileName"] = Path.GetFileName(path),
                    // Both are trivially derivable from filePath, but not from a {{…}} template —
                    // there is no expression language there. Without them, "take the dropped file's
                    // name, put a different extension on it" and "work in the folder it landed in"
                    // both need a script step for what is really just addressing the event.
                    ["fileNameWithoutExtension"] = Path.GetFileNameWithoutExtension(path),
                    ["fileDirectory"] = Path.GetDirectoryName(path) ?? "",
                }),
                _logger, ActivityType, _ctx!.WorkflowId, _ctx.NodeId);
        }

        // Track every raw event in the snapshot, even if the user selected only one event kind.
        // Otherwise an ignored create followed by a selected delete (or vice versa) leaves the
        // baseline stale and makes overflow reconciliation invent or miss changes.
        watcher.Created += (_, e) => HandleEvent("created", e.FullPath);
        watcher.Changed += (_, e) => HandleEvent("changed", e.FullPath);
        watcher.Deleted += (_, e) => HandleEvent("deleted", e.FullPath);
        watcher.Renamed += (_, e) => HandleEvent("renamed", e.FullPath, e.OldFullPath);

        try
        {
            // Published before arming, so the identity guard above drops no event.
            deliveryCt.ThrowIfCancellationRequested();
            Volatile.Write(ref _watcher, watcher);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }

    private async Task DeliverObservedAsync(
        string action,
        string path,
        string? oldPath,
        bool shouldFire,
        long sequence,
        string eventKey,
        Dictionary<string, string> parameters)
    {
        var ct = _deliveryCts?.Token ?? CancellationToken.None;
        await _deliveryGate.WaitAsync(ct);
        try
        {
            _nativeEventsDone = sequence;

            // Native events may have waited behind another delivery while their path was
            // replaced or the allowed roots changed. Recheck at the side-effect boundary.
            FileWatcherPathGuard.Validate(_config, path);
            if (oldPath is not null) FileWatcherPathGuard.Validate(_config, oldPath);

            // The first native event on a path that reconciliation delivered is the watcher's report
            // of the same change if it was raised before that delivery finished or the file is still
            // the delivered one. It then only updates the baseline. Any other event ends the match,
            // and so does the deletion of a file that has come back since.
            if (_reconciled.Remove(path, out var reconciled)
                && shouldFire
                && reconciled.IsAbout(action, oldPath)
                && (sequence <= reconciled.CoversThrough
                    || (IsLateReport(reconciled, path) && !(action == "deleted" && _snapshot.ContainsKey(path)))))
            {
                shouldFire = false;
                _logger.LogDebug(
                    "FileWatcher: {Action} event for '{Path}' was already delivered by reconciliation as {EventKey}.",
                    action, path, reconciled.EventKey);
            }
            if (oldPath is not null) _reconciled.Remove(oldPath);
            if (_unconfirmed.Remove(path, out var unconfirmed)
                && unconfirmed.IsAbout(action, oldPath) && IsLateReport(unconfirmed, path))
                eventKey = unconfirmed.EventKey;
            if (oldPath is not null && _started.Remove(oldPath, out var renamed)) _started[path] = renamed;

            var creationLost = false;
            var requested = Volatile.Read(ref _requestedScan);
            if ((requested ?? _runningScan) is { } scan)
            {
                // An event of a kind the trigger does not watch must not hide a lost event of the
                // kind it does watch, so the baseline takes it over only after the comparison. A
                // rename of a known file hides nothing: it explains why the new name is there.
                var knownRename = oldPath is not null && _snapshot.ContainsKey(oldPath);
                if (!Watches(action) && !knownRename)
                {
                    scan.Defer(action, path, oldPath);
                    return;
                }

                // A change to a file the baseline does not know: its "created" event was lost. The
                // file stays unknown, so the comparison still delivers it.
                creationLost = _watchType == "any" && action == "changed"
                    && !_snapshot.ContainsKey(path) && !scan.Reported.Contains(path);
                if (!creationLost)
                {
                    _runningScan?.Report(path, oldPath);
                    requested?.Report(path, oldPath);
                }
            }

            // An event that does not fire only updates the in-memory baseline. The durable copy
            // is read only at restart, so it is written with the next fire or reconcile pass
            // instead of once per raw event.
            if (!shouldFire)
            {
                if (!creationLost && ApplyEvent(_snapshot, action, path, oldPath)) _snapshotDirty = true;
                return;
            }

            var next = new Dictionary<string, FileStamp>(_snapshot, StringComparer.OrdinalIgnoreCase);
            if (!creationLost) ApplyEvent(next, action, path, oldPath);
            if (!string.IsNullOrWhiteSpace(oldPath)) parameters["fileOldPath"] = oldPath;

            // The admit transaction stores the signal position as the checkpoint, so this also
            // persists every earlier non-firing change.
            var position = JsonSerializer.Serialize(next);
            var signal = new TriggerSignal(eventKey, position, parameters);
            var file = _watchType == "created" ? FileIdentity.TryRead(path) : null;
            while (!ct.IsCancellationRequested && !await _ctx!.DeliverAsync(signal))
                await Task.Delay(TimeSpan.FromSeconds(5), ct);

            if (!ct.IsCancellationRequested)
            {
                _snapshot = next;
                _checkpoint = new TriggerCheckpoint(position, eventKey);
                _snapshotDirty = false;
                RememberStarted(path, file);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _deliveryGate.Release();
        }
    }

    private async Task ReconcileAsync(CancellationToken ct)
    {
        // A scan that has not started yet also covers this request.
        if (Interlocked.CompareExchange(ref _requestedScan, new ScanWindow(), null) is not null) return;
        await _reconcileGate.WaitAsync(ct);
        try
        {
            // Waits for the baseline and for events that are already being delivered.
            await _deliveryGate.WaitAsync(ct);
            try
            {
                if (_faultReason is not null) return;
                _runningScan = Interlocked.Exchange(ref _requestedScan, null)!;
                // This scan is newer than what was reported while it was waiting.
                _runningScan.Reported.Clear();
            }
            finally { _deliveryGate.Release(); }

            Dictionary<string, FileStamp>? current = null;
            try
            {
                // No deadline: a slow scan of a reachable directory says nothing about the watcher.
                // ProbeLoopAsync decides whether the directory is still reachable.
                current = await RunBoundedAsync(
                    () => CaptureSnapshot(ct), Timeout.InfiniteTimeSpan, disposeAbandoned: null, ct);
            }
            finally { await EndScanAsync(current, ct); }
        }
        finally { _reconcileGate.Release(); }
    }

    /// <summary>
    /// Compares a finished scan with the baseline, then takes over the events that waited for it.
    /// <paramref name="current"/> is null when the scan failed.
    /// </summary>
    private async Task EndScanAsync(Dictionary<string, FileStamp>? current, CancellationToken ct)
    {
        await _deliveryGate.WaitAsync(ct);
        try
        {
            if (current is not null && _faultReason is null) await ApplyScanAsync(current, _runningScan!, ct);
        }
        finally
        {
            foreach (var (path, stamp) in _runningScan!.Deferred)
            {
                if (stamp is not { } latest) _snapshotDirty |= _snapshot.Remove(path);
                else if (!_snapshot.TryGetValue(path, out var known) || (known != latest && latest != default))
                {
                    _snapshot[path] = latest;
                    _snapshotDirty = true;
                }
            }
            _runningScan = null;
            _deliveryGate.Release();
        }
    }

    /// <summary>
    /// Delivers what a finished scan found and the watcher did not report. The caller holds
    /// <c>_deliveryGate</c>.
    /// </summary>
    private async Task ApplyScanAsync(
        Dictionary<string, FileStamp> current, ScanWindow scan, CancellationToken ct)
    {
        // Kept for a while, because the watcher can report a change long after the scan saw it.
        var cutoff = DateTime.UtcNow - LateReportWindow;
        foreach (var stale in _reconciled
                     .Where(item => item.Value.CoversThrough <= _nativeEventsDone && item.Value.DeliveredAt < cutoff)
                     .Select(item => item.Key).ToList())
            _reconciled.Remove(stale);

        // The scan can read a file under both names when it is renamed meanwhile.
        foreach (var (newPath, oldPath) in scan.Renames)
            if (current.ContainsKey(newPath)) current.Remove(oldPath);

        // For these paths the native event is newer than the scan.
        foreach (var path in scan.Reported)
        {
            if (_snapshot.TryGetValue(path, out var stamp)) current[path] = stamp;
            else current.Remove(path);
        }

        ct.ThrowIfCancellationRequested();
        var changes = new List<(string action, string path, string? oldPath)>();

        var created = current.Keys.Except(_snapshot.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var deleted = _snapshot.Keys.Except(current.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(path => _snapshot[path] != default)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (_watchType == "created")
            RemoveRenamedFiles(created, current);

        // A snapshot has no native rename identity. Pair only unique old/new stamps; an
        // ambiguous match is left as create+delete for "any" and cannot safely be called a
        // rename. Live watcher notifications still carry the exact old path.
        if (_watchType is "renamed" or "any")
        {
            foreach (var oldPath in deleted.ToList())
            {
                var candidates = created.Where(path => current[path] == _snapshot[oldPath]).ToList();
                if (candidates.Count != 1) continue;
                var newPath = candidates[0];
                if (deleted.Count(path => _snapshot[path] == current[newPath]) != 1) continue;
                changes.Add(("renamed", newPath, oldPath));
                deleted.Remove(oldPath);
                created.Remove(newPath);
            }
        }

        if (_watchType is "created" or "any")
            changes.AddRange(created.Select(path => ("created", path, (string?)null)));
        if (_watchType is "changed" or "any")
            changes.AddRange(current.Keys.Intersect(_snapshot.Keys, StringComparer.OrdinalIgnoreCase)
                .Where(path => current[path] != _snapshot[path] && _snapshot[path] != default)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .Select(path => ("changed", path, (string?)null)));
        if (_watchType is "deleted" or "any")
            changes.AddRange(deleted.Select(path => ("deleted", path, (string?)null)));

        foreach (var (action, path, oldPath) in changes)
        {
            ct.ThrowIfCancellationRequested();
            FileWatcherPathGuard.Validate(_config, path);
            if (oldPath is not null) FileWatcherPathGuard.Validate(_config, oldPath);
            var next = new Dictionary<string, FileStamp>(_snapshot, StringComparer.OrdinalIgnoreCase);
            if (oldPath is not null) next.Remove(oldPath);
            if (action == "deleted") next.Remove(path);
            else next[path] = current[path];
            var stamp = next.GetValueOrDefault(path);
            var file = action is "created" or "renamed" ? FileIdentity.TryRead(path) : null;
            var basis = (_checkpoint?.Version ?? "none") + "\0" + action + "\0" + oldPath + "\0" + path;
            var eventKey = _unconfirmed.Remove(path, out var unconfirmed)
                && unconfirmed.IsAbout(action, oldPath) && unconfirmed.IsSameState(stamp, file)
                ? unconfirmed.EventKey
                : "file-reconcile:" + Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(basis)));
            var signal = BuildSignal(action, path, oldPath, eventKey, next);
            if (!await _ctx!.DeliverAsync(signal))
            {
                _unconfirmed[path] = new ReconciledChange(
                    action, oldPath, eventKey, CoversThrough: 0, stamp, file, DateTime.UtcNow);
                return;
            }
            _snapshot = next;
            _checkpoint = new TriggerCheckpoint(signal.Position, signal.EventKey);
            _snapshotDirty = false;
            if (_watchType == "created") RememberStarted(path, file);
            // Native events raised until now happened before the run was admitted, so one of
            // them may be the watcher's own report of this change.
            _reconciled[path] = new ReconciledChange(
                action, oldPath, signal.EventKey, Interlocked.Read(ref _nativeEventSeq),
                stamp, file, DateTime.UtcNow);
        }

        foreach (var path in _started.Keys.Where(path => !current.ContainsKey(path)).ToList())
            _started.Remove(path);

        // Also the throttled write of non-firing changes: once per probe interval at most.
        if (_snapshotDirty
            || _snapshot.Count != current.Count
            || _snapshot.Any(item => !current.TryGetValue(item.Key, out var stamp) || stamp != item.Value))
        {
            var position = JsonSerializer.Serialize(current);
            var basis = (_checkpoint?.Version ?? "none") + "\0baseline\0" + position;
            var baseline = new TriggerCheckpoint(
                position,
                "file-baseline:" + Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(basis))));
            if (await _ctx!.SaveCheckpointAsync(baseline))
            {
                _snapshot = current;
                _checkpoint = baseline;
                _snapshotDirty = false;
            }
        }
    }

    private void RememberStarted(string path, FileIdentity? file)
    {
        if (file is { } started) _started[path] = started;
        else _started.Remove(path);
    }

    // A renamed file is not a new one. A file that started the workflow is recognized by its
    // identity only, because copies made in one go share size and times. For the others, which
    // were there before the trigger, size and times have to do. The scan can also have read a file
    // under both names when it was renamed meanwhile.
    private void RemoveRenamedFiles(List<string> created, Dictionary<string, FileStamp> current)
    {
        if (created.Count == 0) return;
        bool IsGone(string path) => !current.ContainsKey(path) || !File.Exists(path);

        foreach (var sameStamp in created.GroupBy(path => current[path].Identity).Where(group => group.Count() > 1).ToList())
        {
            var gone = sameStamp.Where(IsGone).ToHashSet();
            if (gone.Count == sameStamp.Count()) continue;
            created.RemoveAll(gone.Contains);
            foreach (var path in gone) current.Remove(path);
        }

        var started = _started.ToLookup(item => item.Value, item => item.Key);
        var others = _snapshot.Where(item => !_started.ContainsKey(item.Key))
            .ToLookup(item => item.Value.Identity, item => item.Key);
        created.RemoveAll(path =>
        {
            var file = started.Count > 0 ? FileIdentity.TryRead(path) : null;
            var candidates = others[current[path].Identity];
            if (file is { } identity) candidates = started[identity].Concat(candidates);
            if (candidates.FirstOrDefault(oldPath => IsRename(oldPath, path) && IsGone(oldPath)) is not { } known)
                return false;
            if (_started.Remove(known, out var moved)) _started[path] = moved;
            current.Remove(known);
            return true;
        });
    }

    // As with the watcher's own events, a file moved to another directory is a new arrival there,
    // unless its directory was renamed.
    private static bool IsRename(string oldPath, string path)
    {
        var oldDirectory = Path.GetDirectoryName(oldPath);
        return string.Equals(oldDirectory, Path.GetDirectoryName(path), StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(oldDirectory);
    }

    private static TriggerSignal BuildSignal(
        string action,
        string path,
        string? oldPath,
        string eventKey,
        Dictionary<string, FileStamp> next)
    {
        var parameters = new Dictionary<string, string>
            {
                ["fileAction"] = action,
                ["filePath"] = path,
                ["fileName"] = Path.GetFileName(path),
                ["fileNameWithoutExtension"] = Path.GetFileNameWithoutExtension(path),
                ["fileDirectory"] = Path.GetDirectoryName(path) ?? "",
            };
        if (oldPath is not null) parameters["fileOldPath"] = oldPath;
        return new TriggerSignal(eventKey, JsonSerializer.Serialize(next), parameters);
    }

    private bool Watches(string action) => _watchType == "any" || _watchType == action;

    // Applies one raw event to a snapshot. Returns true when the snapshot changed.
    private static bool ApplyEvent(
        Dictionary<string, FileStamp> snapshot, string action, string path, string? oldPath)
    {
        var changed = !string.IsNullOrWhiteSpace(oldPath) && snapshot.Remove(oldPath);
        if (action == "deleted") return snapshot.Remove(path) || changed;
        if (!TryReadReportedStamp(path, out var stamp)) return changed;
        if (snapshot.TryGetValue(path, out var previous) && previous == stamp) return changed;
        snapshot[path] = stamp;
        return true;
    }

    /// <summary>
    /// Paths in the baseline the source is currently holding. Tests only — exposes just the keys
    /// so the stamp type stays internal to this class. Takes the delivery gate because events
    /// update the baseline in place.
    /// </summary>
    internal IReadOnlyCollection<string> SnapshotPathsForTests()
    {
        _deliveryGate.Wait();
        try { return _snapshot.Keys.ToArray(); }
        finally { _deliveryGate.Release(); }
    }

    /// <summary>
    /// How far the stored baseline and a fresh snapshot differ, counted the way
    /// <see cref="ReconcileAsync"/> would have delivered them: only what the configured
    /// <c>watchType</c> covers, so the number in the skip log is what was actually passed over.
    /// Renames are not paired up here — an unpaired one counts as its create and its delete, which
    /// errs high rather than reporting nothing.
    /// </summary>
    private int CountChanges(
        Dictionary<string, FileStamp> previous, Dictionary<string, FileStamp> current)
    {
        var count = 0;
        if (_watchType is "created" or "renamed" or "any")
            count += current.Keys.Except(previous.Keys, StringComparer.OrdinalIgnoreCase).Count();
        if (_watchType is "deleted" or "any")
            count += previous.Keys.Except(current.Keys, StringComparer.OrdinalIgnoreCase).Count();
        if (_watchType is "changed" or "any")
            count += current.Keys.Intersect(previous.Keys, StringComparer.OrdinalIgnoreCase)
                .Count(path => current[path] != previous[path]);
        return count;
    }

    private Dictionary<string, FileStamp> CaptureSnapshot(CancellationToken ct)
    {
        var result = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        if (_directory is null) return result;
        ValidateDirectory(_directory);
        foreach (var path in SnapshotFiles(
                     _directory, _filter, _includeSubdirectories, ct))
        {
            ct.ThrowIfCancellationRequested();
            FileWatcherPathGuard.Validate(_config, path);
            if (TryReadStamp(path, out var stamp)) result[path] = stamp;
        }
        return result;
    }

    // For a path an event reported. A file that cannot be read yet is known all the same, with an
    // empty stamp, so the next scan does not take it for a new one. Directories are not tracked.
    private static bool TryReadReportedStamp(string path, out FileStamp stamp) =>
        TryReadStamp(path, out stamp) || !Directory.Exists(path);

    // The watcher can report a change after reconciliation has delivered it. A created or renamed
    // file that is gone by now is still the delivered one.
    private static bool IsLateReport(ReconciledChange delivered, string path) =>
        TryReadStamp(path, out var now)
            ? delivered.IsSameState(now, FileIdentity.TryRead(path))
            : delivered.Action != "changed";

    private static bool TryReadStamp(string path, out FileStamp stamp)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { stamp = default; return false; }
            stamp = new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks)
            {
                CreationUtcTicks = info.CreationTimeUtc.Ticks,
            };
            return true;
        }
        catch (IOException) { stamp = default; return false; }
        catch (UnauthorizedAccessException) { stamp = default; return false; }
    }

    private static Dictionary<string, FileStamp> DeserializeSnapshot(string json)
    {
        var snapshot = JsonSerializer.Deserialize<Dictionary<string, FileStamp>>(json)
                       ?? new Dictionary<string, FileStamp>();
        return new Dictionary<string, FileStamp>(snapshot, StringComparer.OrdinalIgnoreCase);
    }

    private readonly record struct FileStamp(long Length, long LastWriteUtcTicks)
    {
        /// <summary>
        /// Tells a renamed file from a new one. Not part of equality and not stored: a file server
        /// that reports it inconsistently must not make a file look changed.
        /// </summary>
        [JsonIgnore]
        public long CreationUtcTicks { get; init; }

        [JsonIgnore]
        public (long, long, long) Identity => (Length, LastWriteUtcTicks, CreationUtcTicks);

        public bool Equals(FileStamp other) =>
            Length == other.Length && LastWriteUtcTicks == other.LastWriteUtcTicks;

        public override int GetHashCode() => HashCode.Combine(Length, LastWriteUtcTicks);
    }

    /// <summary>Native events that arrived since a scan was requested.</summary>
    private sealed class ScanWindow
    {
        /// <summary>Paths whose event the baseline already contains. It is newer than the scan.</summary>
        public HashSet<string> Reported { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Last state of the paths that events of an unwatched kind reported; null = gone.</summary>
        public Dictionary<string, FileStamp?> Deferred { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Old name by new name, for files the baseline does not know.</summary>
        public Dictionary<string, string> Renames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Report(string path, string? oldPath)
        {
            Reported.Add(path);
            Deferred.Remove(path);
            if (oldPath is null) return;
            Reported.Add(oldPath);
            Deferred.Remove(oldPath);
        }

        public void Defer(string action, string path, string? oldPath)
        {
            if (oldPath is not null)
            {
                Deferred[oldPath] = null;
                Renames[path] = oldPath;
            }
            if (action == "deleted") Deferred[path] = null;
            else if (TryReadReportedStamp(path, out var stamp)) Deferred[path] = stamp;
        }
    }

    // CoversThrough: the last native event number raised before the delivery finished.
    private readonly record struct ReconciledChange(
        string Action, string? OldPath, string EventKey, long CoversThrough,
        FileStamp Stamp, FileIdentity? File, DateTime DeliveredAt)
    {
        public bool IsAbout(string action, string? oldPath) =>
            Action == action && string.Equals(OldPath, oldPath, StringComparison.OrdinalIgnoreCase);

        // A created or renamed file may have grown since. The creation time alone is not enough where
        // the identity is known: Windows passes it on to a new file of the same name.
        public bool IsSameState(FileStamp now, FileIdentity? file) => Action switch
        {
            "deleted" => true,
            "changed" => now == Stamp,
            _ => File is { } delivered && file is { } present
                ? delivered == present
                : now.CreationUtcTicks == Stamp.CreationUtcTicks,
        };
    }

    private static readonly TimeSpan LateReportWindow = TimeSpan.FromMinutes(10);

    public async ValueTask DisposeAsync()
    {
        _disposing = true;
        if (_probeCts is not null)
        {
            await _probeCts.CancelAsync();
            try { if (_probeTask is not null) await _probeTask; } catch { /* ignore */ }
            _probeCts.Dispose();
            _probeCts = null;
            _probeTask = null;
        }

        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Error -= OnWatcherError;
            _watcher.Dispose();
            _watcher = null;
        }
        if (_deliveryCts is not null)
        {
            await _deliveryCts.CancelAsync();
            // Reported by StartAsync or ObserveBackgroundBaselineAsync.
            try { if (_baselineTask is not null) await _baselineTask; } catch { /* ignore */ }
            _deliveryCts.Dispose();
            _deliveryCts = null;
        }
        _lastFirePerPath.Clear();
    }

    /// <summary>
    /// Maps an FSW Error-event exception to a fault reason, or null when the watcher survives it.
    ///
    /// Verified against the runtime's FileSystemWatcher.Windows.cs: a buffer overflow raises
    /// <see cref="InternalBufferOverflowException"/> and the read callback's finally block
    /// unconditionally re-issues ReadDirectoryChangesW, so the watcher keeps running. Treating
    /// that as a fault would make the source flap under sustained churn — dispose/re-create in a
    /// loop, losing more events than the overflow did.
    ///
    /// Every other completion error is terminal: the callback either clears EnableRaisingEvents
    /// or the re-issue path disposes the directory handle, in both cases BEFORE raising Error.
    /// Such a watcher never recovers on its own and cannot be re-armed in place (see
    /// <see cref="Health"/>), so the verdict has to travel to the orchestrator.
    ///
    /// Internal + static so the decision is unit-testable without owning a live watcher.
    /// </summary>
    internal static string? ClassifyWatcherError(Exception ex) =>
        ex is InternalBufferOverflowException ? null : $"{ex.GetType().Name}: {ex.Message}";

    /// <summary>
    /// Internal rather than private so tests can drive a fault without provoking a real
    /// native-handle failure. Production only ever reaches this via the FSW Error event.
    /// </summary>
    internal void OnWatcherError(object sender, ErrorEventArgs e)
    {
        var ex = e.GetException();
        SchedulerMetrics.TriggerPollErrors.Add(1,
            new KeyValuePair<string, object?>("trigger_type", "fileWatcherTrigger"),
            new KeyValuePair<string, object?>("error_class", ex.GetType().Name));

        if (ClassifyWatcherError(ex) is { } fault)
        {
            // First fault wins — later noise on the way down must not rewrite the reason the
            // operator gets to see.
            _faultReason ??= fault;
            _logger.LogError(ex,
                "FileWatcher on '{Dir}' faulted and is dead ({Reason}). The orchestrator will dispose " +
                "and re-create it; while the path stays unreachable, registration backs off up to 5 minutes.",
                _directory, fault);
            return;
        }

        if (_deliveryCts is { } delivery)
            TriggerFireObserver.Observe(
                ReconcileAsync(delivery.Token),
                _logger,
                ActivityType,
                _ctx!.WorkflowId,
                _ctx.NodeId);
        _logger.LogWarning(ex,
            "FileWatcher buffer overflow on '{Dir}' — events were dropped, but the watcher keeps running.",
            _directory);
    }

    // ValidateDirectory is factored out into FileWatcherPathGuard so the manual executor
    // (FileWatcherTrigger.ExecuteAsync) runs the same allow-list + hard-block check.
    private void ValidateDirectory(string dir) => FileWatcherPathGuard.Validate(_config, dir);
}
