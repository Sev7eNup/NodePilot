using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NodePilot.Core.Configuration;
using NodePilot.Core.Enums;
using NodePilot.Core.Interfaces;
using NodePilot.Core.WorkflowDefinitions;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Data.Availability;
using NodePilot.Engine.Debug;
using NodePilot.Engine.Execution;
using NodePilot.Core.Telemetry;

namespace NodePilot.Engine;

public class WorkflowEngine : IWorkflowEngine
{
    private readonly NodePilotDbContext _db;
    private readonly ILogger<WorkflowEngine> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly IExecutionNotifier _notifier;
    private readonly IConfiguration? _configuration;
    private readonly NodePilot.Engine.Security.OutputRedactor _redactor;
    private readonly StepRunner _stepRunner;
    private readonly string? _dbProviderTag;
    private readonly NodePilot.Core.Interfaces.IClusterStateProvider? _cluster;
    private readonly IDatabaseAvailability? _availability;
    private readonly CancellationToken _hostStopping;

    internal static readonly ActivitySource EngineActivitySource = new(TelemetryConstants.Sources.Engine);
    public static readonly ActivitySource ActivitiesSource = new(TelemetryConstants.Sources.EngineActivities);

    private static readonly ConcurrentDictionary<Guid, CancellationTokenSource> _runningExecutions = new();
    private static readonly ConditionalWeakTable<IConfiguration, object> DeferredStepWriteWarnings = new();
    // Cancel attribution: a caller (e.g. the manual-cancel controller) records WHO cancelled here
    // BEFORE tripping the token, so the engine's single OperationCanceledException catch — which is
    // also reached by timeouts and host shutdown — can stamp the reason onto the execution row.
    // Absent entry -> "system" (timeout / shutdown / token cancel without an explicit reason).
    private static readonly ConcurrentDictionary<Guid, string> _cancelReasons = new();
    private static readonly object _capacityGate = new();
    private static int _reservedExecutionSlots;

    // H-3 (security-audit finding): per-user counter running alongside the
    // _runningExecutions dict. Only top-level runs (callDepth==0 with StartedByUserId
    // set) count — sub-workflows are covered by their parent run and shouldn't be
    // charged to the user a second time. An entry is removed once it decrements to 0
    // so the dict doesn't grow unbounded across many different users.
    private static readonly ConcurrentDictionary<Guid, int> _userExecutionCounts = new();

    /// <summary>
    /// Tries to obtain the <see cref="CancellationToken"/> of a currently-running execution
    /// (fire-and-forget sub-workflows use this to inherit parent cancellation). Returns
    /// <see cref="CancellationToken.None"/> and false when the execution is unknown to this
    /// process instance.
    /// </summary>
    public static bool TryGetExecutionCancellation(Guid executionId, out CancellationToken token)
    {
        if (!_runningExecutions.TryGetValue(executionId, out var cts))
        {
            token = CancellationToken.None;
            return false;
        }
        token = cts.Token;
        return true;
    }

    // Per-execution debug state: breakpoint pauses + step-over control. Runs parallel to
    // the _runningExecutions dict (same executionId key), so the cancel path can also
    // reach any paused steps (otherwise the engine thread would hang forever if the user
    // clicks Cancel while paused at a breakpoint). Only populated while the execution is
    // running with debugEnabled=true; removed from memory in the finally block.
    private static readonly ConcurrentDictionary<Guid, DebugHandle> _debugHandles = new();

    public WorkflowEngine(
        NodePilotDbContext db,
        ILogger<WorkflowEngine> logger,
        IServiceProvider serviceProvider,
        IExecutionNotifier notifier,
        IConfiguration? configuration = null)
    {
        _db = db;
        _logger = logger;
        _serviceProvider = serviceProvider;
        _notifier = notifier;
        // Debug mode: per-step detail logging is now *opt-in* (default false). In
        // production with many workflows running per minute, the Serilog emit + the
        // OutputRedactor regex noticeably add up in cost; ops teams that want step
        // output in the log file for debugging turn the flag on explicitly.
        var stepDetailEnabled = configuration?.GetValue("Logging:StepDetail:Enabled", false) ?? false;
        var stepDetailMaxChars = configuration?.GetValue("Logging:StepDetail:MaxOutputChars", 10_000) ?? 10_000;
        // This legacy throughput option is intentionally ignored. Persisting Running is a
        // durability barrier: an activity must not create external side effects before its stable
        // step id is committed. Warn once per configuration root so an old deployment setting is
        // visible without producing one warning per scoped engine instance.
        const string deferRunningStateWriteKey = "Engine:DeferRunningStateWrite";
        var deferSetting = configuration?[deferRunningStateWriteKey];
        var shouldWarnForDeferredWrites = configuration is not null
            && bool.TryParse(deferSetting, out var deferRunningStateWrite)
            && deferRunningStateWrite;
        if (shouldWarnForDeferredWrites)
        {
            var shouldLog = false;
            lock (DeferredStepWriteWarnings)
            {
                if (!DeferredStepWriteWarnings.TryGetValue(configuration!, out _))
                {
                    DeferredStepWriteWarnings.Add(configuration!, new object());
                    shouldLog = true;
                }
            }

            if (shouldLog)
            {
                logger.LogWarning(
                    "Engine:DeferRunningStateWrite=true is ignored because Running step state must be durable before activity execution.");
            }
        }
        _configuration = configuration;
        // Resolve cluster state provider lazily — registered in single-node mode as a no-op
        // (NodeId = MachineName) and in cluster mode as the real ClusterLeaderService.
        // GetService (not GetRequiredService) so test harnesses without DI for cluster work.
        _cluster = serviceProvider.GetService(typeof(NodePilot.Core.Interfaces.IClusterStateProvider))
            as NodePilot.Core.Interfaces.IClusterStateProvider;
        _availability = serviceProvider.GetService(typeof(IDatabaseAvailability))
            as IDatabaseAvailability;
        _hostStopping = (serviceProvider.GetService(typeof(IHostApplicationLifetime))
            as IHostApplicationLifetime)?.ApplicationStopping ?? CancellationToken.None;
        _redactor = new NodePilot.Engine.Security.OutputRedactor(configuration);
        _stepRunner = new StepRunner(
            _serviceProvider,
            _notifier,
            _logger,
            _redactor,
            stepDetailEnabled,
            stepDetailMaxChars);
        // Snap the active EF provider into a short tag so we don't pay the EF reflection
        // cost on every workflow.execute span. The app's DB provider in production is
        // "sqlserver" or "postgres" (matches the Database:Provider config key); "sqlite"
        // only shows up in tests (the in-memory backend) — the mapping stays in place for
        // test consistency.
        _dbProviderTag = MapProviderName(_db.Database.ProviderName);
    }

    /// <summary>
    /// Enforces the global and per-user capacity caps (Audit H-3) before a slot is reserved
    /// for a new run. Throws <see cref="NodePilot.Core.Exceptions.ExecutionCapacityException"/>
    /// with an actionable message when either cap is exceeded; the controller layer maps
    /// that to a 503/429 response.
    ///
    /// Returns whether this run was counted against the per-user quota so the caller can
    /// decrement the counter symmetrically in the <c>finally</c> block.
    /// </summary>
    private bool CheckCapacityCaps(Guid? startedByUserId, int callDepth, bool interactiveRun)
    {
        // Sanity upper bounds for pathological cases (trigger loops, sub-workflow cascades).
        // Deliberately NOT part of the hardware sizing plan: these are safety caps, not a
        // throughput lever, and they should never trip in normal operation. An operator who sets
        // one explicitly means it — silently overriding it with a hardware-derived number would
        // disarm the very guard they configured.
        const int DefaultMaxGlobal = 500;
        const int DefaultMaxPerUser = 200;
        var maxGlobal = _configuration?.GetValue("Engine:MaxConcurrentExecutions:Global", DefaultMaxGlobal) ?? DefaultMaxGlobal;
        var maxPerUser = _configuration?.GetValue("Engine:MaxConcurrentExecutions:PerUser", DefaultMaxPerUser) ?? DefaultMaxPerUser;

        lock (_capacityGate)
        {
            if (maxGlobal > 0 && _reservedExecutionSlots >= maxGlobal)
            {
                EngineMetrics.ExecutionsRejected.Add(1,
                    new KeyValuePair<string, object?>("reason", "global_cap"));
                throw new NodePilot.Core.Exceptions.ExecutionCapacityException(
                    $"Maximum concurrent workflow executions ({maxGlobal}) reached. " +
                    "Wait for in-flight runs to complete or raise Engine:MaxConcurrentExecutions:Global.");
            }

            // Interactive runs (user-clicked Test/Debug from the editor) are explicit, single-shot
            // actions gated by Admin/Operator role. They must not be blocked by the per-user cap,
            // which exists to throttle automated bursts, but they still count toward the global
            // cap.
            var perUserCounted = !interactiveRun
                && callDepth == 0
                && startedByUserId is { } uid && uid != Guid.Empty
                && maxPerUser > 0;
            if (perUserCounted)
            {
                var current = _userExecutionCounts.GetValueOrDefault(startedByUserId!.Value);
                if (current >= maxPerUser)
                {
                    EngineMetrics.ExecutionsRejected.Add(1,
                        new KeyValuePair<string, object?>("reason", "per_user_cap"));
                    throw new NodePilot.Core.Exceptions.ExecutionCapacityException(
                        $"User has {current} concurrent executions in flight (limit: {maxPerUser}). " +
                        "Cancel running workflows or raise Engine:MaxConcurrentExecutions:PerUser.");
                }

                _userExecutionCounts[startedByUserId!.Value] = current + 1;
            }

            _reservedExecutionSlots++;
            return perUserCounted;
        }
    }

    private static void ReleaseCapacitySlot(Guid? startedByUserId, bool perUserCounted)
    {
        lock (_capacityGate)
        {
            if (_reservedExecutionSlots > 0)
                _reservedExecutionSlots--;

            if (perUserCounted && startedByUserId is { } uid)
            {
                var current = _userExecutionCounts.GetValueOrDefault(uid);
                if (current <= 1)
                    _userExecutionCounts.TryRemove(uid, out _);
                else
                    _userExecutionCounts[uid] = current - 1;
            }
        }
    }

    /// <summary>
    /// Resolves global variables for a single run. Optimised for the common case where the
    /// workflow definition references neither globals nor custom activities — a cheap substring
    /// scan skips the DB hit + decryption entirely. The scan covers custom activity types and
    /// both reference spellings, templates and structured condition operands. Returns both the
    /// resolved dict and the
    /// set of variables that exist in the DB but couldn't be decrypted; the caller decides
    /// whether to fail loudly when the workflow actually references one of the broken ones.
    /// A load failure (store unreachable, etc.) is returned as <c>LoadError</c>: a workflow that
    /// references globals must not run with placeholder text in place of the values.
    /// </summary>
    private async Task<(NodePilot.Core.Interfaces.GlobalVariableResolutionResult Result, string? LoadError)>
        ResolveGlobalVariablesAsync(
        string definitionJson,
        Guid executionId,
        CancellationToken ct)
    {
        var empty = new NodePilot.Core.Interfaces.GlobalVariableResolutionResult(
            new Dictionary<string, string>(0), new HashSet<string>(StringComparer.Ordinal));

        // Custom templates and input defaults live outside the workflow definition and can
        // reference globals. Load the run's snapshot for custom nodes as well as both inline
        // reference spellings (template and structured operand).
        if (!definitionJson.Contains("{{globals.", StringComparison.Ordinal)
            && !definitionJson.Contains("\"global\"", StringComparison.Ordinal)
            && !definitionJson.Contains("\"custom:", StringComparison.Ordinal))
            return (empty, null);

        try
        {
            await using var scope = _serviceProvider.CreateAsyncScope();
            var store = scope.ServiceProvider.GetService<IGlobalVariableStore>();
            return (store is null ? empty : await store.GetAllResolvedDetailedAsync(ct), null);
        }
        catch (OperationCanceledException)
        {
            // The run's own cancellation; the graph loop turns it into Cancelled.
            return (empty, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to load global variables for execution {ExecutionId}; the workflow references them, so the run is failed.",
                executionId);
            return (empty,
                "Global variables could not be loaded for this run, and the workflow references them: "
                + ex.Message + ". The run was not started so that no step runs with a placeholder in place of a value.");
        }
    }

    /// <summary>
    /// Pre-flight check: scans the workflow definition for <c>{{globals.NAME}}</c>
    /// references and structured condition operands with <c>source: "global"</c>, and fails
    /// the run loudly if any referenced NAME is in the
    /// <paramref name="unresolvable"/> set (i.e. exists in the DB but couldn't be
    /// decrypted on this host). Without this check, the workflow would run with the
    /// literal placeholder text in place of the secret — which the activity then
    /// happily passes to whatever downstream system expects e.g. an API key.
    /// Returns null when everything is fine; otherwise an actionable error message
    /// identifying every broken reference.
    /// </summary>
    private static string? FindUnresolvableGlobalReferences(string definitionJson, IReadOnlySet<string> unresolvable)
    {
        if (unresolvable.Count == 0) return null;

        var hit = new HashSet<string>(StringComparer.Ordinal);
        foreach (System.Text.RegularExpressions.Match m in
                 NodePilot.Engine.Execution.VariableResolver.GlobalsPattern.Matches(definitionJson))
        {
            var name = m.Groups[1].Value;
            if (unresolvable.Contains(name)) hit.Add(name);
        }
        // An unreadable global in a designer condition makes the comparison undecidable, and a
        // decision would then take its default branch as if the run were fine.
        foreach (var name in StructuredGlobalOperandNames(definitionJson))
        {
            if (unresolvable.Contains(name)) hit.Add(name);
        }
        if (hit.Count == 0) return null;

        return "Workflow references global variable(s) that exist in the database but " +
            "could not be decrypted on this host: " + string.Join(", ", hit) +
            ". Likely cause: DPAPI scope mismatch (e.g. clustered HA with DPAPI provider, " +
            "Service Account changed, DB restored from a different host). Re-enter the " +
            "value(s) or switch to a portable secret provider (Secrets:Provider=AesGcm).";
    }

    /// <summary>
    /// Names of every <c>{"kind":"variable","source":"global","name":…}</c> operand in the
    /// definition, on edges and in decision rules alike.
    /// </summary>
    private static IEnumerable<string> StructuredGlobalOperandNames(string definitionJson)
    {
        if (!definitionJson.Contains("\"global\"", StringComparison.OrdinalIgnoreCase)) return [];

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(definitionJson);
        }
        catch (JsonException)
        {
            // Not a valid definition: loading the graph right after reports it.
            return [];
        }

        using (document)
        {
            var names = new List<string>();
            Collect(document.RootElement);
            return names;

            void Collect(JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in element.EnumerateArray()) Collect(item);
                    return;
                }
                if (element.ValueKind != JsonValueKind.Object) return;

                if (element.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String
                    && string.Equals(kind.GetString(), "variable", StringComparison.Ordinal)
                    && element.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String
                    && string.Equals(source.GetString(), "global", StringComparison.OrdinalIgnoreCase)
                    && element.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                {
                    names.Add(name.GetString()!);
                }
                foreach (var property in element.EnumerateObject()) Collect(property.Value);
            }
        }
    }

    /// <summary>
    /// Emits a compact line to the support log (a second Serilog sink) when a run
    /// starts. Format: <c>EXECUTION_STARTED workflow=… exec=… trigger=… user=…</c>.
    /// Only called for top-level runs (callDepth==0).
    /// </summary>
    private void LogExecutionStartedAsSupport(WorkflowExecution execution, Workflow workflow, string triggeredBy)
    {
        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["workflow_execution_id"] = execution.Id,
            ["workflow_id"] = workflow.Id,
            ["workflow_name"] = workflow.Name,
            ["trigger"] = triggeredBy,
            ["SupportLog"] = true,
            ["support.event_type"] = "EXECUTION_STARTED",
            // Clean message for the DB projection — no duplicate workflow/exec info.
            ["support.message"] = $"trigger={triggeredBy} user={execution.StartedByUserId?.ToString() ?? "-"}",
        }))
        {
            _logger.LogInformation(
                "EXECUTION_STARTED workflow={WorkflowName} exec={ExecutionShort} trigger={Trigger} user={UserId}",
                workflow.Name,
                execution.Id.ToString("N")[..8],
                triggeredBy,
                execution.StartedByUserId?.ToString() ?? "-");
        }
    }

    /// <summary>
    /// Emits a compact line to the support log when a run reaches a terminal state. The
    /// status suffix carries the outcome, plus duration and step counts. Format:
    /// <c>EXECUTION_&lt;STATUS&gt; workflow=… exec=… duration=…s steps=ok:N/fail:M/skip:K</c>.
    /// </summary>
    private void LogExecutionTerminatedAsSupport(
        WorkflowExecution execution, Workflow workflow, TimeSpan duration,
        int okCount, int failCount, int skipCount)
    {
        var statusLabel = execution.Status switch
        {
            ExecutionStatus.Succeeded => "EXECUTION_SUCCEEDED",
            ExecutionStatus.Failed    => "EXECUTION_FAILED",
            ExecutionStatus.Cancelled => "EXECUTION_CANCELLED",
            _                         => "EXECUTION_COMPLETED",
        };
        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["workflow_execution_id"] = execution.Id,
            ["workflow_id"] = workflow.Id,
            ["workflow_name"] = workflow.Name,
            ["SupportLog"] = true,
            ["support.event_type"] = statusLabel,
            ["duration_sec"] = duration.TotalSeconds,
            ["steps_ok"] = okCount,
            ["steps_failed"] = failCount,
            ["steps_skipped"] = skipCount,
            // Clean message: duration + step counters (workflow/exec are their own columns).
            ["support.message"] = $"duration={duration.TotalSeconds:F1}s steps=ok:{okCount}/fail:{failCount}/skip:{skipCount}",
        }))
        {
            if (execution.Status == ExecutionStatus.Succeeded)
            {
                _logger.LogInformation(
                    "{StatusLabel} workflow={WorkflowName} exec={ExecutionShort} duration={DurationSec:F1}s steps=ok:{Ok}/fail:{Fail}/skip:{Skip}",
                    statusLabel, workflow.Name, execution.Id.ToString("N")[..8],
                    duration.TotalSeconds, okCount, failCount, skipCount);
            }
            else
            {
                _logger.LogWarning(
                    "{StatusLabel} workflow={WorkflowName} exec={ExecutionShort} duration={DurationSec:F1}s steps=ok:{Ok}/fail:{Fail}/skip:{Skip}",
                    statusLabel, workflow.Name, execution.Id.ToString("N")[..8],
                    duration.TotalSeconds, okCount, failCount, skipCount);
            }
        }
    }

    private static string? MapProviderName(string? efProviderName)
    {
        if (string.IsNullOrEmpty(efProviderName)) return null;
        if (efProviderName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)) return "sqlite";
        if (efProviderName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase)) return "sqlserver";
        if (efProviderName.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)) return "postgres";
        return efProviderName;
    }

    /// <summary>
    /// Per-run bundle handed between the <see cref="ExecuteAsync"/> phases so the phase
    /// methods don't each carry the same six telemetry/identity parameters. Owns nothing —
    /// the disposables (Activity, CTS, logger scope) stay owned by the orchestrator.
    /// </summary>
    private sealed record ExecutionRun(
        Workflow Workflow,
        WorkflowExecution Execution,
        Activity? Activity,
        Stopwatch Stopwatch,
        KeyValuePair<string, object?> WorkflowIdTag,
        KeyValuePair<string, object?> WorkflowNameTag,
        int CallDepth,
        string? ExpectedOwnerNodeId,
        long ExpectedLeaseEpoch,
        CancellationToken DurabilityCancellation);

    /// <summary>
    /// Orchestrates one workflow run. The phases live in dedicated methods (create/reset row,
    /// globals fail-fast, cancellation ceiling, debug handle, graph run, terminal handlers,
    /// runtime-state cleanup); this method owns the disposables, the capacity reservation and
    /// the single try/catch/finally that guarantees symmetric cleanup.
    /// </summary>
    public async Task<WorkflowExecution> ExecuteAsync(Workflow workflow, string triggeredBy, CancellationToken ct,
        Dictionary<string, string>? inputParameters = null,
        int? timeoutSeconds = null,
        bool debugEnabled = false,
        Guid? startedByUserId = null,
        Guid? parentExecutionId = null,
        int callDepth = 0,
        Guid? executionIdOverride = null,
        bool interactiveRun = false)
    {
        var executionId = executionIdOverride ?? Guid.NewGuid();
        var expectedOwnerNodeId = _cluster?.NodeId;
        var expectedLeaseEpoch = _cluster?.LeaseEpoch ?? 0;
        WorkflowExecution? existingExecution = null;
        using var cts = CreateRunCancellation(ct, timeoutSeconds);
        using var dispatchClaimRegistration = executionIdOverride is not null
            ? TryRegisterDispatchClaim(executionId, cts)
            : null;
        if (executionIdOverride is not null)
        {
            existingExecution = await _db.WorkflowExecutions.FindAsync([executionId], ct);
            if (existingExecution is not null)
            {
                if (existingExecution.WorkflowId != workflow.Id)
                    throw new InvalidOperationException("Execution id override belongs to a different workflow.");

                if (dispatchClaimRegistration is null)
                    return existingExecution;

                // Claim the queued row with a database-side compare-and-set. A tracked
                // Re-read the row because offboarding may have cancelled it through another
                // DbContext.
                // The conditional update prevents a stale Pending entity from starting the
                // workflow.
                var claimCandidates = _db.WorkflowExecutions
                    .Where(candidate => candidate.Id == executionId
                                     && candidate.WorkflowId == workflow.Id
                                     && candidate.Status == ExecutionStatus.Pending);
                claimCandidates = ApplyExecutionWriteFence(
                    _db, claimCandidates, expectedOwnerNodeId, expectedLeaseEpoch);
                var claimed = await ExecutionStateLifecycle.TryClaimPendingAsync(claimCandidates, ct);
                // The claim is committed; importing it must not depend on the caller's token.
                await _db.Entry(existingExecution).ReloadAsync(CancellationToken.None);
                if (claimed == 0)
                    return existingExecution;
            }
        }

        // H-3 (security-audit finding): concurrent-execution capacity caps. The slot is
        // reserved as the first guarded execution step so every reservation is released
        // by the finally path below.
        var perUserCounted = false;

        using var activity = EngineActivitySource.StartActivity("workflow.execute", ActivityKind.Internal);
        activity?.SetTag(TelemetryConstants.Attributes.WorkflowId, workflow.Id.ToString());
        activity?.SetTag(TelemetryConstants.Attributes.WorkflowName, workflow.Name);
        activity?.SetTag(TelemetryConstants.Attributes.ExecutionId, executionId.ToString());
        activity?.SetTag(TelemetryConstants.Attributes.ExecutionTrigger, triggeredBy);
        activity?.SetTag(TelemetryConstants.Attributes.WorkflowCallDepth, callDepth);
        if (parentExecutionId is { } pid)
            activity?.SetTag(TelemetryConstants.Attributes.WorkflowParentExecutionId, pid.ToString());
        if (_dbProviderTag is { } dbProv)
            activity?.SetTag(TelemetryConstants.Attributes.DatabaseProvider, dbProv);

        // Push run-wide properties into the logger scope so every nested step log (and
        // any user-authored log activity) carries them. The short run_id is the first 8
        // hex chars of the execution GUID — enough to eyeball-group entries in CMTrace
        // without the full GUID noise. workflow_name gives the human-readable handle in
        // the property dump.
        var runIdShort = executionId.ToString("N")[..8];
        using var runScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["workflow_name"] = workflow.Name,
            ["run_id"] = runIdShort,
        });

        var executionStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var workflowIdTag = new KeyValuePair<string, object?>("workflow_id", workflow.Id.ToString());
        var workflowNameTag = new KeyValuePair<string, object?>("workflow_name", workflow.Name);
        var triggerTag = new KeyValuePair<string, object?>("trigger_type", triggeredBy);

        // A declared parameter's default is part of the run's inputs, not just of the trigger
        // node's outputs. Applied here, before the execution row is written, so the recorded
        // InputParametersJson is what the run actually saw and a retry replays the same values.
        inputParameters = ApplyDeclaredParameterDefaults(workflow, inputParameters);

        var execution = CreateOrResetExecution(existingExecution, workflow, executionId, triggeredBy,
            inputParameters, startedByUserId, parentExecutionId, callDepth, activity);
        var run = new ExecutionRun(workflow, execution, activity, executionStopwatch,
            workflowIdTag, workflowNameTag, callDepth, expectedOwnerNodeId, expectedLeaseEpoch, _hostStopping);

        // From here on the try/finally below is the single cleanup path: it balances the active
        // gauge, releases capacity slots, running executions and debug handles, and gives every
        // failure or cancellation a terminal execution state.
        EngineMetrics.ExecutionsStarted.Add(1, workflowIdTag, workflowNameTag, triggerTag);
        EngineMetrics.ExecutionsActive.Add(1, workflowIdTag, workflowNameTag);
        var capacityReserved = false;
        try
        {
            // Interactive runs need the Pending to Running transition to land in the DB immediately
            // so dashboard/list views don't show "queued" while the engine is already executing.
            // A lifecycle write: a cancel after the commit must not leave the row Added.
            var persistExecutionStart = existingExecution is null || debugEnabled || interactiveRun;
            if (persistExecutionStart)
                await _db.SaveChangesMeasuredAsync("execution.start", CancellationToken.None);

            // Support log: one line per run start. Only for top-level runs (callDepth==0) —
            // sub-workflows are already covered by their parent and would otherwise double up
            // in the file. The format is human-readable; exec=<8-hex> lets you visually group
            // the start and terminal lines for the same run.
            if (callDepth == 0)
                LogExecutionStartedAsSupport(execution, workflow, triggeredBy);

            // Resolve global variables ONCE per run — one DB hit for all steps. The plaintext
            // values flow into every step's Variables dict as `globals.NAME`; OutputRedactor
            // still masks them before Output/ErrorOutput leaves the activity. See
            // ResolveGlobalVariablesAsync for the optimisation that skips the DB + DPAPI work
            // when the workflow contains neither global references nor custom activities.
            var (globalsResult, globalsLoadError) = await ResolveGlobalVariablesAsync(workflow.DefinitionJson, execution.Id, ct);

            if (await FailIfUnresolvableGlobalsAsync(run, globalsResult.Unresolvable, globalsLoadError))
                return execution;

            var debug = CreateDebugHandle(debugEnabled, timeoutSeconds);

            // H-4: Reserve capacity before registering runtime state.
            perUserCounted = CheckCapacityCaps(startedByUserId, callDepth, interactiveRun);
            capacityReserved = true;
            _runningExecutions[execution.Id] = cts;
            if (debug is not null)
                _debugHandles[execution.Id] = debug;

            return await RunGraphAsync(run, inputParameters, globalsResult.Resolved, debug, cts);
        }
        catch (NodePilot.Core.Exceptions.ExecutionCapacityException ex) when (!capacityReserved)
        {
            await CompleteAsFailedAsync(run, ex);
            throw;
        }
        catch (OperationCanceledException)
        {
            return await CompleteAsCancelledAsync(run);
        }
        catch (Exception ex)
        {
            return await CompleteAsFailedAsync(run, ex);
        }
        finally
        {
            CleanupRuntimeState(run, startedByUserId, perUserCounted, capacityReserved);
        }
    }

    /// <summary>
    /// Phase 1: builds the execution row for a fresh run, or resets the reused Pending row
    /// (dispatch-queue path with <c>executionIdOverride</c>) back to a clean Running state.
    /// </summary>
    private WorkflowExecution CreateOrResetExecution(
        WorkflowExecution? existingExecution, Workflow workflow, Guid executionId, string triggeredBy,
        Dictionary<string, string>? inputParameters, Guid? startedByUserId, Guid? parentExecutionId,
        int callDepth, Activity? activity)
    {
        var execution = existingExecution ?? new WorkflowExecution
        {
            Id = executionId,
            WorkflowId = workflow.Id,
            Status = ExecutionStatus.Running,
            StartedAt = DateTime.UtcNow,
            TriggeredBy = triggeredBy,
            TraceId = activity?.TraceId.ToString(),
            SpanId = activity?.SpanId.ToString(),
            // H-8 (security-audit finding): input parameter JSON may contain values
            // resolved from secrets/globals — run it through the redactor and cap it to
            // 32 KiB so a runaway caller can't blow up the DB row or the audit log.
            InputParametersJson = CapInputParameters(SerializeInputParameters(inputParameters, _redactor)),
            StartedByUserId = startedByUserId,
            ParentExecutionId = parentExecutionId,
            CallDepth = callDepth,
            // Cluster-failover bookkeeping: stamp the owning node so the recovery sweep
            // can distinguish our own in-flight runs from a dead leader's. Null in tests
            // that wire no cluster provider — recovery still works (NULL != self -> recovered).
            OwnerNodeId = _cluster?.NodeId,
        };

        if (existingExecution is not null)
        {
            execution.WorkflowId = workflow.Id;
            execution.Status = ExecutionStatus.Running;
            execution.StartedAt = DateTime.UtcNow;
            execution.CompletedAt = null;
            execution.TriggeredBy = triggeredBy;
            execution.ErrorMessage = null;
            execution.TraceId = activity?.TraceId.ToString();
            execution.SpanId = activity?.SpanId.ToString();
            execution.InputParametersJson = CapInputParameters(SerializeInputParameters(inputParameters, _redactor));
            execution.StartedByUserId = startedByUserId;
            execution.ParentExecutionId = parentExecutionId;
            execution.CallDepth = callDepth;
            execution.ReturnData = null;
        }
        else
        {
            _db.WorkflowExecutions.Add(execution);
        }

        return execution;
    }

    /// <summary>
    /// Phase 2: fail loudly when the globals could not be loaded at all, or when the workflow
    /// references a global that exists in the DB but can't be decrypted on this host — without
    /// this check the literal placeholder would silently leak into the activity's request payload
    /// (e.g. as the literal string "{{globals.STRIPE_KEY}}" in an Authorization header). Returns
    /// true when the run was failed and persisted (caller returns the execution as-is).
    /// </summary>
    private async Task<bool> FailIfUnresolvableGlobalsAsync(
        ExecutionRun run, IReadOnlySet<string> unresolvable, string? loadError)
    {
        var brokenRefError = loadError ?? FindUnresolvableGlobalReferences(run.Workflow.DefinitionJson, unresolvable);
        if (brokenRefError is null) return false;

        var execution = run.Execution;
        _logger.LogError(
            "Workflow {WorkflowName} ({WorkflowId}) references unresolvable global variables in execution {ExecutionId}. {Detail}",
            run.Workflow.Name, run.Workflow.Id, execution.Id, brokenRefError);
        await PersistTerminalStateResilientAsync(
            run,
            ExecutionStatus.Failed,
            brokenRefError,
            cancelledBy: null,
            "execution.fail.unresolvable-globals");
        return true;
    }

    /// <summary>
    /// Persists a terminal execution state with a database-side compare-and-set. The
    /// predicate is deliberately evaluated by the database, not against the tracked entity:
    /// an external offboarding writer or a failover recovery scope may already have made the
    /// row Cancelled while this DbContext still sees Running.
    /// </summary>
    private async Task<bool> PersistTerminalStateAsync(
        ExecutionRun run,
        ExecutionStatus desiredStatus,
        DateTime completedAt,
        string? errorMessage,
        string? cancelledBy,
        string operation,
        CancellationToken ct)
    {
        var execution = run.Execution;

        // Persist unrelated tracked rows (notably Skipped StepExecutions) before the CAS,
        // but never let a stale tracked execution state participate in this SaveChanges.
        var executionEntry = _db.Entry(execution);
        if (executionEntry.State == EntityState.Modified)
        {
            executionEntry.Property(candidate => candidate.Status).IsModified = false;
            executionEntry.Property(candidate => candidate.CompletedAt).IsModified = false;
            executionEntry.Property(candidate => candidate.ErrorMessage).IsModified = false;
            executionEntry.Property(candidate => candidate.CancelledBy).IsModified = false;
        }
        if (_db.ChangeTracker.HasChanges())
            await _db.SaveChangesMeasuredAsync($"{operation}.related", ct);

        var candidates = _db.WorkflowExecutions
            .Where(candidate => candidate.Id == execution.Id
                             && candidate.WorkflowId == execution.WorkflowId
                             && (candidate.Status == ExecutionStatus.Running
                                 || candidate.Status == ExecutionStatus.Paused));
        candidates = ApplyExecutionWriteFence(
            _db,
            candidates,
            run.ExpectedOwnerNodeId,
            run.ExpectedLeaseEpoch);

        var updated = await WorkflowDbWriteMetrics.ExecuteMeasuredAsync(
            operation,
            () => ExecutionStateLifecycle.TrySetTerminalAsync(
                candidates, desiredStatus, completedAt, errorMessage, cancelledBy, ct));

        // ExecuteUpdate bypasses the change tracker. Reload on both outcomes: on success it
        // makes the returned object reflect the committed values; on CAS loss it imports the
        // externally committed Cancelled state and prevents a later SaveChanges from reviving it.
        await executionEntry.ReloadAsync(CancellationToken.None);
        if (updated == 1)
            await CancelOrphanedStepsAsync(_db, execution.Id, desiredStatus, completedAt, ct);
        return updated == 1;
    }

    // Every started step has been awaited by the time the execution goes terminal, so a step row
    // still Running here is one whose terminal write failed. Nothing else ever revisits it. The
    // sweep is best-effort: the execution row is already terminal, and a failure here must not
    // turn a finished run into a Failed one or re-enter the terminal-write retry.
    private async Task CancelOrphanedStepsAsync(
        NodePilotDbContext db, Guid executionId, ExecutionStatus executionStatus, DateTime completedAt, CancellationToken ct)
    {
        try
        {
            await ExecutionStateLifecycle.CancelOrphanedStepsAsync(
                db.StepExecutions, executionId, completedAt,
                $"Step did not reach a terminal state before the execution ended ({executionStatus}).", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Could not sweep non-terminal steps of execution {ExecutionId}; the execution itself is terminal.",
                executionId);
        }
    }

    /// <summary>
    /// Writes the terminal execution state as a durability barrier. Three properties:
    ///  1) it is cancellation-independent (<see cref="CancellationToken.None"/>) — finalization is
    ///     exactly the operation that must complete even for a cancelled/timed-out run, so it must
    ///     never ride the run's own (possibly-tripped) token;
    ///  2) if the run's own <see cref="_db"/> is unusable (a prior write was cancelled/faulted and
    ///     poisoned the pooled connection, or the scope is torn down at host shutdown), the CAS is
    ///     retried on a FRESH DI scope + fresh <see cref="NodePilotDbContext"/>.
    ///  3) a confirmed outage waits and retries until probe recovery, and a busy database (no free
    ///     pooled connection, out of a server resource) is retried until it gets through; only host
    ///     shutdown releases either wait. Other failures propagate to the caller instead of
    ///     silently leaving Running.
    /// The single-node CAS predicate and cluster write-fence are preserved on every attempt, so
    /// this
    /// never clobbers a row a new leader legitimately owns.
    /// </summary>
    private async Task PersistTerminalStateResilientAsync(
        ExecutionRun run, ExecutionStatus desiredStatus, string? errorMessage, string? cancelledBy, string operation)
    {
        var completedAt = DateTime.UtcNow;

        // Fast path: the run's own context (also flushes tracked Skipped StepExecutions).
        try
        {
            await PersistTerminalStateAsync(run, desiredStatus, completedAt, errorMessage, cancelledBy, operation, CancellationToken.None);
            // Committed, OR lost the CAS to an authoritative external terminal write (already
            // terminal).
            if (IsTerminalStatus(run.Execution.Status))
                return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Terminal write for execution {ExecutionId} failed on the run context; retrying on a fresh scope",
                run.Execution.Id);

            if (IsConfirmedDatabaseOutage(ex)
                && !await WaitForTerminalWriteRecoveryAsync(run))
            {
                return;
            }
        }

        // Resilient path: a standalone CAS on a brand-new context, independent of _db's state.
        // Only the execution row is written here — Skipped-step rows are cosmetic UI state and are
        // best-effort on the fast path; the invariant that matters is that the run reaches
        // terminal.
        while (true)
        {
            try
            {
                await using var scope = _serviceProvider.CreateAsyncScope();
                var freshDb = scope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
                var candidates = freshDb.WorkflowExecutions
                    .Where(c => c.Id == run.Execution.Id
                             && c.WorkflowId == run.Execution.WorkflowId
                             && (c.Status == ExecutionStatus.Running || c.Status == ExecutionStatus.Paused));
                candidates = ApplyExecutionWriteFence(freshDb, candidates, run.ExpectedOwnerNodeId, run.ExpectedLeaseEpoch);
                var updated = await candidates.ExecuteUpdateAsync(setters => setters
                    .SetProperty(c => c.Status, desiredStatus)
                    .SetProperty(c => c.CompletedAt, completedAt)
                    .SetProperty(c => c.ErrorMessage, errorMessage)
                    .SetProperty(c => c.CancelledBy, cancelledBy), CancellationToken.None);
                if (updated == 1)
                {
                    // Reflect the committed values on the tracked entity so notifications and logs
                    // see the true terminal state.
                    run.Execution.Status = desiredStatus;
                    run.Execution.CompletedAt = completedAt;
                    run.Execution.ErrorMessage = errorMessage;
                    run.Execution.CancelledBy = cancelledBy;
                    await CancelOrphanedStepsAsync(freshDb, run.Execution.Id, desiredStatus, completedAt, CancellationToken.None);
                }
                else
                {
                    // 0 rows: the row is already terminal (a concurrent authoritative write won) or
                    // the fence legitimately rejected us (another cluster owner). Import that
                    // state.
                    var current = await freshDb.WorkflowExecutions.AsNoTracking()
                        .FirstOrDefaultAsync(c => c.Id == run.Execution.Id, CancellationToken.None);
                    if (current is not null)
                    {
                        run.Execution.Status = current.Status;
                        run.Execution.CompletedAt = current.CompletedAt;
                    }
                }

                return;
            }
            catch (Exception ex) when (IsConfirmedDatabaseOutage(ex))
            {
                _logger.LogWarning(ex,
                    "Terminal write for execution {ExecutionId} lost the database again; waiting for recovery",
                    run.Execution.Id);
                if (!await WaitForTerminalWriteRecoveryAsync(run))
                    return;
            }
            catch (Exception ex) when (DbErrorClassifier.IsCapacityBackpressure(ex))
            {
                _logger.LogWarning(ex,
                    "Terminal write for execution {ExecutionId} found the database busy; retrying",
                    run.Execution.Id);
                if (!await WaitBeforeBusyRetryAsync(run))
                    return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Terminal write for execution {ExecutionId} failed on a fresh scope with a non-outage error; propagating",
                    run.Execution.Id);
                throw;
            }
        }
    }

    private bool IsConfirmedDatabaseOutage(Exception exception)
        => _availability is { IsServable: false }
           && DbErrorClassifier.Classify(exception) is not DbFailureKind.None;

    /// <summary>The compact triage facts the workflow-level failure summary needs.</summary>
    private sealed record StepFailureSummary(string StepId, string? StepName, string? ErrorOutput);

    /// <summary>
    /// Reads the run's terminal verdict — how many steps failed, and the first of them — with the
    /// same confirmed-outage barrier the terminal WRITE uses.
    ///
    /// <para>Returns <c>null</c> only when the host stopped before the answer could be obtained.
    /// The
    /// caller must then leave the execution non-terminal: a verdict that cannot be read is not a
    /// verdict of success, and the startup reconciler exists for exactly this state.</para>
    ///
    /// <para>Runs on a fresh scope per attempt, like the resilient write: <c>_db</c> may hold a
    /// faulted connection and tracked Skipped rows, and neither belongs in a retry.</para>
    /// </summary>
    private async Task<(int FailedStepCount, StepFailureSummary? FirstFailure)?>
        ReadTerminalVerdictResilientAsync(ExecutionRun run)
    {
        while (true)
        {
            try
            {
                await using var scope = _serviceProvider.CreateAsyncScope();
                var freshDb = scope.ServiceProvider.GetRequiredService<NodePilotDbContext>();

                // Count instead of Any: same index seek on WorkflowExecutionId, but it also gives
                // the
                // exact failure count for the support log and the workflow-level summary.
                var failedStepCount = await freshDb.StepExecutions
                    .AsNoTracking()
                    .CountAsync(
                        s => s.WorkflowExecutionId == run.Execution.Id && s.Status == ExecutionStatus.Failed,
                        CancellationToken.None);

                if (failedStepCount == 0) return (0, null);

                // ErrorOutput remains authoritative on StepExecution.
                // WorkflowExecution.ErrorMessage
                // carries only a compact triage summary for lists, notifications, and sub-workflow
                // callers. StartedAt + Id makes the selected failure deterministic when branches
                // fail
                // concurrently.
                var firstFailure = await freshDb.StepExecutions
                    .AsNoTracking()
                    .Where(s => s.WorkflowExecutionId == run.Execution.Id && s.Status == ExecutionStatus.Failed)
                    .OrderBy(s => s.StartedAt)
                    .ThenBy(s => s.Id)
                    .Select(s => new StepFailureSummary(s.StepId, s.StepName, s.ErrorOutput))
                    .FirstAsync(CancellationToken.None);

                return (failedStepCount, firstFailure);
            }
            catch (Exception ex) when (IsConfirmedDatabaseOutage(ex))
            {
                _logger.LogWarning(ex,
                    "Terminal verdict for execution {ExecutionId} lost the database; waiting for recovery",
                    run.Execution.Id);
                if (!await WaitForTerminalWriteRecoveryAsync(run)) return null;
            }
            catch (Exception ex) when (DbErrorClassifier.IsCapacityBackpressure(ex))
            {
                _logger.LogWarning(ex,
                    "Terminal verdict for execution {ExecutionId} found the database busy; retrying",
                    run.Execution.Id);
                if (!await WaitBeforeBusyRetryAsync(run)) return null;
            }
        }
    }

    private async Task<bool> WaitForTerminalWriteRecoveryAsync(ExecutionRun run)
    {
        if (_availability is null)
            return false;

        var recovered = await _availability.WaitUntilServableAsync(run.DurabilityCancellation);
        if (!recovered)
        {
            _logger.LogInformation(
                "Host stopped while execution {ExecutionId} was waiting to persist terminal state; startup recovery will reconcile it",
                run.Execution.Id);
        }

        return recovered;
    }

    // False only when the host stops; the execution then stays non-terminal for startup recovery,
    // exactly as after an outage wait.
    private async Task<bool> WaitBeforeBusyRetryAsync(ExecutionRun run)
    {
        try
        {
            await Task.Delay(StepRunner.BusyRetryDelay, run.DurabilityCancellation);
            return true;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation(
                "Host stopped while execution {ExecutionId} was retrying against a busy database; startup recovery will reconcile it",
                run.Execution.Id);
            return false;
        }
    }

    private static IQueryable<WorkflowExecution> ApplyExecutionWriteFence(
        NodePilotDbContext db,
        IQueryable<WorkflowExecution> candidates,
        string? expectedOwnerNodeId,
        long expectedLeaseEpoch)
    {
        if (expectedOwnerNodeId is not null)
            candidates = candidates.Where(candidate => candidate.OwnerNodeId == expectedOwnerNodeId);

        // Epoch 0 is the single-node sentinel. In HA, validate owner, epoch and lease expiry
        // through an EXISTS predicate in the same UPDATE statement as the execution write.
        // A process paused by GC across a handoff therefore cannot commit after it resumes,
        // even if its in-memory IClusterStateProvider has not observed leadership loss yet.
        if (expectedLeaseEpoch > 0 && expectedOwnerNodeId is not null)
        {
            candidates = candidates.Where(_ => db.ClusterLeaders.Any(leader =>
                leader.Resource == "primary"
                && leader.OwnerNodeId == expectedOwnerNodeId
                && leader.LeaseEpoch == expectedLeaseEpoch
                // Keep UtcNow inside the expression tree. EF translates it to the
                // provider's database clock (GETUTCDATE/current_timestamp/strftime),
                // avoiding host-clock skew in the fencing predicate.
                && leader.ExpiresAt > DateTime.UtcNow));
        }

        return candidates;
    }

    /// <summary>
    /// Phase 3: linked CTS for the whole run, with the optional caller timeout as a ceiling.
    /// Trips the same token the engine uses for graceful step cancellation — step activities
    /// finish their current I/O, then the main loop observes the cancel and aggregates status
    /// as "Cancelled".
    /// </summary>
    private static CancellationTokenSource CreateRunCancellation(CancellationToken ct, int? timeoutSeconds)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // M-10 (security-audit finding): clamp to a 7-day maximum. Otherwise an untrusted
        // caller (webhook / external trigger) could pin a cancellation token forever and
        // leak tokens + DB rows.
        const int MaxTimeoutSeconds = 7 * 24 * 60 * 60; // 604800 = 7d
        if (timeoutSeconds is > 0)
        {
            var effectiveTimeout = timeoutSeconds.Value > MaxTimeoutSeconds
                ? MaxTimeoutSeconds : timeoutSeconds.Value;
            cts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeout));
        }
        return cts;
    }

    /// <summary>
    /// Makes an execution cancellable before its Pending row is claimed. This closes the
    /// in-memory/database hand-off gap: an offboarding writer either cancels Pending before
    /// the compare-and-set, or observes/signals this token after the engine starts claiming it.
    /// </summary>
    private static DispatchClaimRegistration? TryRegisterDispatchClaim(
        Guid executionId,
        CancellationTokenSource cts)
    {
        return _runningExecutions.TryAdd(executionId, cts)
            ? new DispatchClaimRegistration(executionId, cts)
            : null;
    }

    private sealed class DispatchClaimRegistration(
        Guid executionId,
        CancellationTokenSource cts) : IDisposable
    {
        public void Dispose()
        {
            if (_runningExecutions.TryGetValue(executionId, out var current)
                && ReferenceEquals(current, cts))
                _runningExecutions.TryRemove(executionId, out _);
        }
    }

    /// <summary>
    /// Phase 4: only creates a debug handle when the caller explicitly passes
    /// debugEnabled=true — breakpoints in the workflow JSON are consistently ignored on
    /// regular runs (Test/Scheduler/Webhook). The max-pause window comes from config;
    /// default 10 minutes, as a guard against zombie executions (e.g. the user closing
    /// their browser tab).
    /// </summary>
    private DebugHandle? CreateDebugHandle(bool debugEnabled, int? timeoutSeconds)
    {
        if (!debugEnabled) return null;

        // L-9 (security-audit finding): cap concurrent debug sessions so a malicious or
        // buggy caller can't exhaust memory by starting unlimited paused runs.
        const int MaxConcurrentDebugSessions = 50;
        if (_debugHandles.Count >= MaxConcurrentDebugSessions)
        {
            throw new InvalidOperationException(
                $"Maximum concurrent debug sessions ({MaxConcurrentDebugSessions}) reached. " +
                "Resume or cancel pending debug runs before starting a new one.");
        }
        return new DebugHandle
        {
            MaxPauseMinutes = _configuration?.GetValue("Engine:Debug:MaxPauseMinutes", 10) ?? 10,
            OriginalTimeoutSeconds = timeoutSeconds,
        };
    }

    /// <summary>
    /// Phase 5 (the run itself): compile the definition, verify the graph has an entry point,
    /// drive the event-driven scheduler, then persist the skipped/terminal state and emit the
    /// SignalR + telemetry signals. Cancellation and unexpected failures propagate to the
    /// orchestrator's catch handlers.
    /// </summary>
    private async Task<WorkflowExecution> RunGraphAsync(
        ExecutionRun run,
        Dictionary<string, string>? inputParameters,
        IReadOnlyDictionary<string, string> globalVariables,
        DebugHandle? debug,
        CancellationTokenSource cts)
    {
        var workflow = run.Workflow;
        var execution = run.Execution;
        var activity = run.Activity;

        var compiledDefinition = WorkflowDefinitionCache.GetOrCompile(workflow);
        var nodes = compiledDefinition.Nodes;

        // id -> node lookup built ONCE per execution. Scheduling, variable resolution,
        // and edge-condition evaluation all need "give me the node with id X"; the
        // previous List.FirstOrDefault loop was O(nodes) per lookup and dominated the
        // CPU time of wide fan-outs. The dict is a single pass + dict allocation.
        var nodesById = compiledDefinition.NodesById;
        var outputNameByStepId = compiledDefinition.OutputNameByStepId;
        var outputVariableToStepId = compiledDefinition.OutputVariableToStepId;

        // Reuse the compiled graph shape for this workflow version. Per-run state
        // stays below in results/completed/skipped; these graph collections are read-only.
        var adjacency = compiledDefinition.Adjacency;
        var reverseAdjacency = compiledDefinition.ReverseAdjacency;
        var incomingEdgesByTarget = compiledDefinition.IncomingEdgesByTarget;
        var activeEdgeByEndpoints = compiledDefinition.ActiveEdgeByEndpoints;
        var rootNodes = compiledDefinition.RootNodes;

        // Databus scoping: a step may only read results from its own graph ancestors. The
        // scheduler's result map is shared across all branches, so without this a step could
        // resolve a template from an unrelated parallel branch — and only when that branch
        // happened to finish first, which made the same definition succeed or fail depending on
        // timing. Computed once per run from the compiled reverse adjacency.
        var ancestorsByNode = AncestorIndex.Build(reverseAdjacency, cts.Token);

        // The out-of-scope gate asks "is this a node of the graph that I may not read", not "has
        // it run yet" — the latter made the check depend on which branch finished first. Built
        // from the node list rather than from the ancestor index because a root has no reverse
        // adjacency entry and would otherwise be invisible to the gate.
        var knownNodeIds = new HashSet<string>(nodesById.Keys, StringComparer.Ordinal);

        // Root selection and disabled-node/edge semantics are owned by
        // WorkflowDefinitionDocument. The engine only handles the execution-specific
        // failure mode when the compiled graph has no entry point.
        if (nodes.Count > 0 && rootNodes.Count == 0)
        {
            _logger.LogWarning(
                "Workflow {WorkflowId} has no root nodes — no enabled trigger/start activity (or only cycles). Marking execution as Failed.",
                workflow.Id);
            var errorMessage = "Workflow graph has no root nodes — it has no trigger / start activity (or the only trigger is disabled, or the remaining nodes form a cycle). Add a manual, schedule, webhook, file-watcher, database, or event-log trigger as the entry point.";
            await PersistTerminalStateResilientAsync(
                run,
                ExecutionStatus.Failed,
                errorMessage,
                cancelledBy: null,
                "execution.no_roots");
            await NotifyTerminalStateAsync(run);
            return execution;
        }

        // Execute using event-driven scheduling: as soon as ONE in-flight step completes,
        // evaluate its successors and enqueue ready ones. This enables true waitAny racing
        // (vs. the previous batch-WhenAll approach that waited for the slowest sibling).
        //
        // ConcurrentDictionary (not Dictionary): parallel branches can simultaneously read
        // results (via VariableResolver in StepRunner) while WorkflowScheduler writes the
        // result of a freshly-completed step. Plain Dictionary throws "Collection was
        // modified" on the reader side under that race; ConcurrentDictionary's enumerator
        // returns a moment-in-time snapshot that's safe under concurrent mutation.
        var results = new ConcurrentDictionary<string, ActivityResult>();
        var completed = new HashSet<string>();
        var skipped = new HashSet<string>();

        // Initial "Running" signal. The engine otherwise only notifies on terminal states, so
        // the live-ops feed could only ever REMOVE a workflow, never add one — short-lived runs
        // (especially sub-workflow children that start+finish between snapshot polls) would never
        // appear. Fired for top-level AND child executions (execution.WorkflowId is the child's
        // id for sub-workflows), right before scheduling so every path out of the try below still
        // emits a matching terminal event. Dropped cheaply by the notifier when nobody subscribes.
        await _notifier.ExecutionStatusChangedAsync(execution.Id, execution.WorkflowId, ExecutionStatus.Running, null, null);

        await WorkflowScheduler.RunAsync(rootNodes, nodesById, adjacency, reverseAdjacency,
            incomingEdgesByTarget, activeEdgeByEndpoints, outputVariableToStepId,
            results, completed, skipped,
            (node, stepCt) => _stepRunner.ExecuteAsync(execution, workflow.Name, node,
                ScopeResultsToAncestors(results, ancestorsByNode, knownNodeIds, node.Id),
                outputNameByStepId, outputVariableToStepId,
                inputParameters, globalVariables, compiledDefinition.RetryPolicies, debug, cts, stepCt,
                run.DurabilityCancellation),
            _logger,
            cts.Token,
            globalVariables,
            inputParameters);

        // The scheduler can return normally even when the run was cancelled (it lets in-flight
        // steps may observe the token and stop without throwing). Check it explicitly so
        // cancellation-independent finalization routes the execution to the Cancelled handler.
        cts.Token.ThrowIfCancellationRequested();

        // Anything that wasn't completed and isn't already in `skipped` is unreachable
        // (typically: only reachable via a disabled edge). Mark it as skipped so the UI
        // and downstream logic see a definitive state.
        foreach (var n in nodes)
        {
            if (!completed.Contains(n.Id)) skipped.Add(n.Id);
        }

        // Persist Skipped status for nodes that never ran + emit SignalR events so the
        // UI can color them grey/dashed live.
        var skippedForNotify = new List<(string id, string? label, string? type)>();
        foreach (var skippedId in skipped.Where(id => !completed.Contains(id)))
        {
            var skippedNode = nodesById[skippedId];
            var stepExec = new StepExecution
            {
                Id = Guid.NewGuid(),
                WorkflowExecutionId = execution.Id,
                StepId = skippedNode.Id,
                StepName = skippedNode.Data.Label ?? skippedNode.Id,
                StepType = skippedNode.Type ?? string.Empty,
                Status = ExecutionStatus.Skipped,
                StartedAt = DateTime.UtcNow,
                CompletedAt = DateTime.UtcNow,
            };
            _db.StepExecutions.Add(stepExec);
            skippedForNotify.Add((skippedNode.Id, skippedNode.Data.Label, skippedNode.Type));
        }
        // The verdict is READ from the database, so it needs the same outage barrier as the writes
        // around it. Unguarded, a connection that dies between the last step's terminal commit and
        // this query throws into the generic catch of the caller, which reliably persists Failed —
        // inverting the verdict of a run in which every step succeeded. A command timeout is enough
        // to trigger it: that only Arms the breaker, and Armed is servable, so nothing would park.
        var verdict = await ReadTerminalVerdictResilientAsync(run);
        if (verdict is null)
        {
            // Host stopped before the verdict could be determined. Deliberately leave the execution
            // row non-terminal rather than guess: the startup reconciler owns that state, and
            // guessing here is exactly the failure mode this method now guards against.
            _logger.LogInformation(
                "Host stopped before the terminal verdict for execution {ExecutionId} could be read; startup recovery will reconcile it",
                execution.Id);
            return execution;
        }

        var (failedStepCount, firstFailure) = verdict.Value;
        var desiredStatus = failedStepCount > 0 ? ExecutionStatus.Failed : ExecutionStatus.Succeeded;
        string? failureSummary = null;
        if (failedStepCount > 0 && firstFailure is not null)
        {
            var stepLabel = string.IsNullOrWhiteSpace(firstFailure.StepName)
                ? firstFailure.StepId
                : firstFailure.StepName;
            var errorDetail = string.IsNullOrWhiteSpace(firstFailure.ErrorOutput)
                ? string.Empty
                : $": {firstFailure.ErrorOutput}";
            var additionalFailures = failedStepCount > 1
                ? $" (+{failedStepCount - 1} more failed activities)"
                : string.Empty;

            failureSummary = _redactor.RedactAndCap(
                $"Activity \"{stepLabel}\" failed{errorDetail}{additionalFailures}",
                32 * 1024);
        }

        await PersistTerminalStateResilientAsync(
            run,
            desiredStatus,
            errorMessage: failureSummary,
            cancelledBy: null,
            "execution.terminal");

        if (run.CallDepth == 0 && IsTerminalStatus(execution.Status))
            LogExecutionTerminatedAsSupport(execution, workflow,
                run.Stopwatch.Elapsed,
                okCount: Math.Max(0, completed.Count - failedStepCount),
                failCount: failedStepCount,
                skipCount: skippedForNotify.Count);

        // Notify SignalR after the skipped rows and terminal execution state are persisted.
        foreach (var (id, label, type) in skippedForNotify)
        {
            await _notifier.StepCompletedAsync(execution.Id, execution.WorkflowId, id, label,
                ExecutionStatus.Skipped, null, null, DateTime.UtcNow, stepType: type);
        }

        await NotifyTerminalStateAsync(run);

        activity?.SetTag(TelemetryConstants.Attributes.ExecutionStatus, execution.Status.ToString());
        if (execution.Status == ExecutionStatus.Failed)
            activity?.SetStatus(ActivityStatusCode.Error, "one or more steps failed");
        else if (execution.Status == ExecutionStatus.Succeeded)
            activity?.SetStatus(ActivityStatusCode.Ok);
        else
            activity?.SetStatus(ActivityStatusCode.Error, "terminal write fenced by execution ownership/leader lease");

        var executedCount = completed.Count;
        var skippedCount = skippedForNotify.Count;
        EngineMetrics.ExecutionNodesExecuted.Record(executedCount, run.WorkflowIdTag, run.WorkflowNameTag);
        EngineMetrics.ExecutionNodesSkipped.Record(skippedCount, run.WorkflowIdTag, run.WorkflowNameTag);

        return execution;
    }

    /// <summary>
    /// Terminal handler for a cancelled run (user cancel, timeout ceiling, host shutdown).
    /// </summary>
    private async Task<WorkflowExecution> CompleteAsCancelledAsync(ExecutionRun run)
    {
        var execution = run.Execution;
        // Attribute the cancel: an explicit reason recorded by CancelAsync (e.g. "user") wins;
        // otherwise this is a timeout / host-shutdown / bare-token cancel -> "system".
        var cancelledBy = _cancelReasons.TryRemove(execution.Id, out var cancelReason) ? cancelReason : "system";
        await PersistTerminalStateResilientAsync(
            run,
            ExecutionStatus.Cancelled,
            errorMessage: null,
            cancelledBy,
            "execution.cancelled");
        await NotifyTerminalStateAsync(run);
        run.Activity?.SetTag(TelemetryConstants.Attributes.ExecutionStatus, execution.Status.ToString());
        run.Activity?.SetStatus(ActivityStatusCode.Error, "cancelled");
        EngineMetrics.Cancellations.Add(1, run.WorkflowIdTag, run.WorkflowNameTag, new KeyValuePair<string, object?>("reason", "user_or_token"));
        if (run.CallDepth == 0 && IsTerminalStatus(execution.Status))
            LogExecutionTerminatedAsSupport(execution, run.Workflow, run.Stopwatch.Elapsed, 0, 0, 0);
        return execution;
    }

    /// <summary>
    /// Terminal handler for an unexpected engine-level failure (step failures are aggregated
    /// in <see cref="RunGraphAsync"/>; this catches everything that escaped the scheduler).
    /// </summary>
    private async Task<WorkflowExecution> CompleteAsFailedAsync(ExecutionRun run, Exception ex)
    {
        var execution = run.Execution;
        // The exception may carry a secret from a child activity (an HTTP body echoed back in a
        // deserialization error, for example), so the log, the row and the span all get the
        // redacted text. The stack trace is kept for the log; the span records the type only.
        var errorMessage = _redactor.RedactAndCap(ex.Message, 32 * 1024);
        _logger.LogError("Workflow execution {ExecutionId} failed: {Error}",
            execution.Id, _redactor.RedactAndCap(ex.ToString(), 32 * 1024));
        await PersistTerminalStateResilientAsync(
            run,
            ExecutionStatus.Failed,
            errorMessage,
            cancelledBy: null,
            "execution.failed");
        await NotifyTerminalStateAsync(run);
        run.Activity?.SetTag(TelemetryConstants.Attributes.ExecutionStatus, execution.Status.ToString());
        run.Activity?.SetStatus(ActivityStatusCode.Error,
            execution.Status == ExecutionStatus.Cancelled ? "cancelled" : errorMessage);
        run.Activity?.SetTag("exception.type", ex.GetType().FullName);
        if (run.CallDepth == 0 && IsTerminalStatus(execution.Status))
            LogExecutionTerminatedAsSupport(execution, run.Workflow, run.Stopwatch.Elapsed, 0, 1, 0);
        return execution;
    }

    private static bool IsTerminalStatus(ExecutionStatus status) =>
        status is ExecutionStatus.Succeeded or ExecutionStatus.Failed or ExecutionStatus.Cancelled;

    /// <summary>
    /// Emits the terminal SignalR event — but only if the terminal write actually landed.
    /// A fenced write (execution ownership / leader lease lost) leaves the row non-terminal;
    /// announcing a status this node no longer owns would race the owning node, so we log instead.
    /// </summary>
    private async Task NotifyTerminalStateAsync(ExecutionRun run)
    {
        var execution = run.Execution;
        if (IsTerminalStatus(execution.Status))
        {
            await _notifier.ExecutionStatusChangedAsync(
                execution.Id, execution.WorkflowId, execution.Status, execution.ErrorMessage, execution.CompletedAt);
        }
        else
        {
            LogTerminalWriteFenced(run);
        }
    }

    private void LogTerminalWriteFenced(ExecutionRun run)
    {
        _logger.LogWarning(
            "Terminal write for execution {ExecutionId} was fenced; persisted status remains {Status}, expectedOwner={ExpectedOwner}, expectedLeaseEpoch={ExpectedEpoch}",
            run.Execution.Id,
            run.Execution.Status,
            run.ExpectedOwnerNodeId,
            run.ExpectedLeaseEpoch);
    }

    /// <summary>
    /// The single cleanup path (finally): releases the capacity slot, drops the per-run
    /// runtime state and records the run-duration metrics with the final status.
    /// </summary>
    private static void CleanupRuntimeState(
        ExecutionRun run, Guid? startedByUserId, bool perUserCounted, bool capacityReserved)
    {
        var execution = run.Execution;
        _runningExecutions.TryRemove(execution.Id, out _);
        // Cancel-reason hint is single-use; drop any leftover (e.g. cancel signalled but the run
        // finished normally first) so the dict can't grow unbounded across many executions.
        _cancelReasons.TryRemove(execution.Id, out _);
        // Clean up the debug handle together with the cancellation token source —
        // otherwise memory leaks per execution. Steps that are still paused (edge case:
        // an engine exception while paused) are not automatically released by this
        // TryRemove, but they're already dead anyway because the parent try block has
        // aborted.
        _debugHandles.TryRemove(execution.Id, out _);
        // Decrement the per-user counter and remove its zero entry atomically with concurrent
        // starts.
        if (capacityReserved) ReleaseCapacitySlot(startedByUserId, perUserCounted);

        run.Stopwatch.Stop();
        var statusTag = new KeyValuePair<string, object?>("status", execution.Status.ToString());
        EngineMetrics.ExecutionsActive.Add(-1, run.WorkflowIdTag, run.WorkflowNameTag);
        EngineMetrics.ExecutionsCompleted.Add(1, run.WorkflowIdTag, run.WorkflowNameTag, statusTag);
        EngineMetrics.ExecutionDuration.Record(run.Stopwatch.Elapsed.TotalMilliseconds, run.WorkflowIdTag, run.WorkflowNameTag, statusTag);
    }

    public Task<bool> CancelAsync(Guid executionId, string? cancelledBy = null, CancellationToken ct = default)
    {
        if (!_runningExecutions.TryGetValue(executionId, out var cts))
            return Task.FromResult(false);
        // Record attribution before cancellation so the engine thread sees it in the exception
        // path.
        // Explicit API cancellations default to "user"; timeouts cancel the token without a reason.
        _cancelReasons[executionId] = cancelledBy ?? "user";
        // If the execution is currently paused in a debug session: first resolve every
        // paused step's signal as Stop, otherwise the engine thread stays blocked in its
        // await until the pause guard's timeout eventually fires. Cancel normally after
        // that — the main loop takes care of propagating Skipped status downstream.
        if (_debugHandles.TryGetValue(executionId, out var debug))
            debug.ReleaseAllAsStop();
        // ReleaseAllAsStop unblocks the engine-thread, which may race ahead and dispose the
        // CTS (in the finally-block of ExecuteAsync) before we get here. Treat that as
        // "cancellation already handled" — caller still gets true because the engine WILL
        // wind down to Cancelled status either way.
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { /* CTS already disposed by ExecuteAsync's finally — race is benign */ }
        return Task.FromResult(true);
    }

    /// <summary>
    /// Cancels every workflow execution this process is currently running. Used by the
    /// cluster-leader fencing path: when this node loses the lease, its in-flight runs must
    /// stop touching the DB so the new leader's recovery sweep can adopt the orphaned rows
    /// safely. Returns the number of executions whose CTS was actually triggered.
    /// <para>
    /// Static because <see cref="_runningExecutions"/> is process-wide static state — the
    /// caller (singleton hosted service) doesn't need a scoped engine instance to fence.
    /// </para>
    /// </summary>
    public static Task<int> CancelAllLocalAsync()
    {
        var snapshot = _runningExecutions.ToArray();
        var count = 0;
        foreach (var kvp in snapshot)
        {
            if (_debugHandles.TryGetValue(kvp.Key, out var debug))
                debug.ReleaseAllAsStop();
            try { kvp.Value.Cancel(); count++; }
            catch (ObjectDisposedException) { /* CTS already disposed by ExecuteAsync's finally — race is benign */ }
        }
        return Task.FromResult(count);
    }

    /// <summary>Ids of the executions this process is currently running.</summary>
    internal static Guid[] LocalExecutionIds() => _runningExecutions.Keys.ToArray();

    /// <summary>
    /// Resume command for an execution paused at a breakpoint. Delegates to the
    /// <see cref="DebugHandle"/>, which holds a per-step signal — in parallel branches,
    /// each branch can be resumed independently of the others.
    /// Returns false when a) the execution isn't in memory (e.g. after an API restart —
    /// the row was persisted in the meantime and is now orphaned), or b) no step with
    /// that ID is currently paused and waiting.
    /// </summary>
    public bool Resume(Guid executionId, string stepId, DebugResumeCommand command,
        IReadOnlyDictionary<string, string>? overrides)
    {
        if (!_debugHandles.TryGetValue(executionId, out var debug)) return false;
        var engineCmd = command switch
        {
            DebugResumeCommand.Continue => ResumeCommand.Continue,
            DebugResumeCommand.StepOver => ResumeCommand.StepOver,
            DebugResumeCommand.Stop => ResumeCommand.Stop,
            _ => ResumeCommand.Continue,
        };
        return debug.Resume(stepId, new ResumeRequest(engineCmd, overrides));
    }

    /// <summary>Returns redacted snapshots of all steps currently waiting at a breakpoint.</summary>
    public IReadOnlyCollection<DebugPausedStepSnapshot> GetPausedSnapshots(Guid executionId)
        => _debugHandles.TryGetValue(executionId, out var debug) ? debug.PausedSnapshots : [];

    /// <summary>
    /// Restricts the run's shared result map to the graph ancestors of <paramref name="nodeId"/>.
    /// A node missing from the index (should not happen — the index covers every compiled node)
    /// falls back to an empty scope rather than to the unrestricted map: failing closed keeps the
    /// determinism guarantee, and the unresolved-template diagnostic then names the step.
    /// </summary>
    private static IReadOnlyDictionary<string, ActivityResult> ScopeResultsToAncestors(
        IReadOnlyDictionary<string, ActivityResult> results,
        IReadOnlyDictionary<string, IReadOnlySet<string>> ancestorsByNode,
        IReadOnlySet<string> knownNodeIds,
        string nodeId)
    {
        var ancestors = ancestorsByNode.TryGetValue(nodeId, out var set)
            ? set
            : new HashSet<string>(StringComparer.Ordinal);
        return new AncestorScopedResults(results, ancestors, knownNodeIds);
    }

    /// <summary>
    /// Fills the run's inputs with the defaults declared on its <c>manualTrigger</c> nodes, for
    /// every parameter the caller did not supply.
    ///
    /// <para>Writes declared defaults into the input dictionary so <c>param.*</c> and
    /// <c>manual.&lt;name&gt;</c> references resolve the same value.</para>
    ///
    /// <para>Skips conflicting defaults reported by
    /// <see cref="WorkflowContractInputDefinition.HasConflict"/> and leaves parameters without a
    /// default absent.</para>
    ///
    /// <para>Checks the definition text first to avoid parsing workflows without a manual
    /// trigger.</para>
    /// </summary>
    private static Dictionary<string, string>? ApplyDeclaredParameterDefaults(
        Workflow workflow, Dictionary<string, string>? inputParameters)
    {
        if (string.IsNullOrEmpty(workflow.DefinitionJson)
            || !workflow.DefinitionJson.Contains("manualTrigger", StringComparison.Ordinal))
        {
            return inputParameters;
        }

        var contract = WorkflowDefinitionContractDeriver.Derive(workflow.DefinitionJson);
        if (contract.Inputs.Count == 0) return inputParameters;

        // Case-insensitive, because that is how the value is looked up later: BuildStepVariables
        // keys the variables dict OrdinalIgnoreCase, so a caller-supplied "Ziel" already satisfies
        // a declared "ziel" and must not be overwritten by the default.
        var supplied = new HashSet<string>(
            inputParameters?.Keys ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        Dictionary<string, string>? seeded = null;
        foreach (var input in contract.Inputs)
        {
            if (input.Default is null || input.HasConflict) continue;
            if (!supplied.Add(input.Name)) continue;

            // Copied rather than mutated: the caller's dictionary is its own, and the trigger
            // sources hand the same instance to more than one place. The source comparer is
            // preserved so a caller that keys case-sensitively keeps its own semantics.
            seeded ??= inputParameters is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(inputParameters, inputParameters.Comparer);
            seeded[input.Name] = input.Default;
        }

        return seeded ?? inputParameters;
    }

    /// <summary>
    /// Serializes the run's input parameters with each value redacted individually.
    /// Redacting the finished document instead let a pattern whose value class does not stop at a
    /// quote (<c>Password=([^;]+)</c>) consume the closing quote and every remaining property,
    /// leaving a column that no longer parses — and this column is replayed on retry.
    /// The name-aware overload is used because a split key/value pair no longer looks like a
    /// secret to a value-only regex.
    /// </summary>
    private static string? SerializeInputParameters(
        Dictionary<string, string>? inputParameters, NodePilot.Engine.Security.OutputRedactor redactor)
    {
        if (inputParameters is null || inputParameters.Count == 0) return null;
        var filtered = inputParameters
            .Where(kv => !kv.Key.StartsWith("__", StringComparison.Ordinal))
            .ToDictionary(kv => kv.Key, kv => redactor.RedactNamedValue(kv.Key, kv.Value) ?? kv.Value);
        if (filtered.Count == 0) return null;
        return JsonSerializer.Serialize(filtered);
    }

    /// <summary>Length guard only — the values are already redacted.</summary>
    private static string? CapInputParameters(string? json)
        => json is null ? null : NodePilot.Engine.Security.OutputRedactor.Cap(json, 32 * 1024);
}
