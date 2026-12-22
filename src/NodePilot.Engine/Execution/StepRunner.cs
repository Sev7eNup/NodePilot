using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NodePilot.Core.Activities;
using NodePilot.Core.Enums;
using NodePilot.Core.Exceptions;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Engine.Debug;
using NodePilot.Engine.Security;
using NodePilot.Engine.Telemetry;
using NodePilot.Core.Telemetry;

namespace NodePilot.Engine.Execution;

internal sealed class StepRunner
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IExecutionNotifier _notifier;
    private readonly ILogger _logger;
    private readonly OutputRedactor _redactor;
    private readonly DebugCoordinator _debugCoordinator;
    private readonly bool _stepDetailEnabled;
    private readonly int _stepDetailMaxChars;

    // Top-level config fields the {{var}} resolver must never touch. The activity executor
    // then rejects "{{...}}" residue in the passthrough text, so an upstream contract change
    // fails closed instead of leaking attacker-controlled substrings into a raw CommandText.
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> FieldsNotToResolve =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["sql"] = new HashSet<string>(StringComparer.Ordinal) { "query" },
            ["databaseTrigger"] = new HashSet<string>(StringComparer.Ordinal) { "query" },
            // waitForCondition embeds the raw `script` text in a PowerShell `[bool](...)` cast.
            // A resolved value would land unquoted there, letting upstream output close the cast
            // and inject arbitrary PowerShell. The activity rejects `{{...}}` residue itself,
            // the same protection used for sql.query.
            ["waitForCondition"] = new HashSet<string>(StringComparer.Ordinal) { "script" },
        };

    internal static JsonElement ResolveConfigForExecution(
        string? activityType,
        JsonElement config,
        IReadOnlyDictionary<string, ActivityResult> previousResults,
        IReadOnlyDictionary<string, string> outputVariableToStepId,
        IReadOnlyDictionary<string, string> globalVariables,
        IReadOnlyDictionary<string, string>? manualParameters = null,
        ICollection<string>? unresolved = null)
    {
        // runScript AND custom:<key> activities resolve {{...}} inside their own executor with
        // PowerShell-safe single-quote quoting, so the generic resolver must leave their config
        // verbatim (a custom activity is a runScript preset).
        if (string.Equals(activityType, "runScript", StringComparison.OrdinalIgnoreCase)
            || CustomActivityType.IsCustomType(activityType))
        {
            if (unresolved is not null)
                foreach (var token in FindUnresolvedStepReferences(activityType, config)) unresolved.Add(token);
            return config;
        }

        if (FieldsNotToResolve.TryGetValue(activityType ?? string.Empty, out var protectedFields))
        {
            return VariableResolver.ResolveVariablesExcept(
                config, previousResults, outputVariableToStepId, globalVariables, protectedFields, manualParameters, unresolved);
        }

        return VariableResolver.ResolveVariables(
            config, previousResults, outputVariableToStepId, globalVariables, manualParameters, unresolved);
    }

    internal StepRunner(
        IServiceProvider serviceProvider,
        IExecutionNotifier notifier,
        ILogger logger,
        OutputRedactor redactor,
        bool stepDetailEnabled,
        int stepDetailMaxChars)
    {
        _serviceProvider = serviceProvider;
        _notifier = notifier;
        _logger = logger;
        _redactor = redactor;
        _debugCoordinator = new DebugCoordinator(redactor, notifier);
        _stepDetailEnabled = stepDetailEnabled;
        _stepDetailMaxChars = stepDetailMaxChars;
        // GetService, not GetRequiredService: engine unit tests build minimal providers without
        // the breaker, and the engine must keep working without one (null disables the step gate).
        _availability = serviceProvider.GetService(typeof(NodePilot.Data.Availability.IDatabaseAvailability))
            as NodePilot.Data.Availability.IDatabaseAvailability;
    }

    private readonly NodePilot.Data.Availability.IDatabaseAvailability? _availability;

    internal async Task<ActivityResult> ExecuteAsync(
        WorkflowExecution execution,
        string workflowName,
        WorkflowNode node,
        IReadOnlyDictionary<string, ActivityResult> previousResults,
        IReadOnlyDictionary<string, string> outputNameByStepId,
        IReadOnlyDictionary<string, string> outputVariableToStepId,
        Dictionary<string, string>? inputParameters,
        IReadOnlyDictionary<string, string> globalVariables,
        IReadOnlyDictionary<string, RetryPolicy> retryPolicies,
        DebugHandle? debug,
        CancellationTokenSource executionCts,
        CancellationToken ct,
        CancellationToken durabilityCancellation)
    {
        // Step-boundary pause: while the database is known to be gone, no new activity starts.
        // An already-running activity is never interrupted, since its side effects are already
        // in flight, but starting the next one would run real work such as WinRM commands or
        // file operations whose step rows cannot be persisted, meaning side effects with no
        // audit trail. Waiting here lets an in-flight execution park at its next step boundary
        // and resume by itself on recovery, matching the contract the breaker gives everything
        // else. The execution's own cancellation (timeout, user cancel, junction loss) still
        // fires through ct: WaitUntilServableAsync returns false on cancellation, and the throw
        // below routes into the existing cancellation handling.
        if (_availability is not null && !await _availability.WaitUntilServableAsync(ct))
            ct.ThrowIfCancellationRequested();

        var stepStopwatch = Stopwatch.StartNew();
        var activityTypeTag = new KeyValuePair<string, object?>("activity_type", node.Type);
        var finalStatus = "Failed";
        var terminalPersistenceInProgress = false;

        using var stepActivity = WorkflowEngine.EngineActivitySource.StartActivity("workflow.step", ActivityKind.Internal);
        stepActivity?.SetTag(TelemetryConstants.Attributes.StepId, node.Id);
        stepActivity?.SetTag(TelemetryConstants.Attributes.StepName, node.Data.Label ?? node.Id);
        stepActivity?.SetTag(TelemetryConstants.Attributes.StepActivityType, node.Type);
        stepActivity?.SetTag(TelemetryConstants.Attributes.ExecutionId, execution.Id.ToString());
        stepActivity?.SetTag(TelemetryConstants.Attributes.WorkflowId, execution.WorkflowId.ToString());

        using var stepLogScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["step_id"] = node.Id,
            ["step_label"] = node.Data.Label ?? node.Id,
            ["activity_type"] = node.Type,
        });

        await using var stepScope = _serviceProvider.CreateAsyncScope();
        var stepDb = stepScope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
        // ActivityRegistry is a singleton — the resolve below returns the same instance
        // across every step. The actual executor is resolved from the per-step scope
        // inside GetExecutor below.
        var stepRegistry = stepScope.ServiceProvider.GetRequiredService<ActivityRegistry>();

        var resolvedTargetMachine = VariableResolver.ResolveStringValue(node.Data.TargetMachineRaw, previousResults, outputVariableToStepId, globalVariables, inputParameters);
        var resolvedCredential = VariableResolver.ResolveStringValue(node.Data.CredentialRaw, previousResults, outputVariableToStepId, globalVariables, inputParameters);

        var credentialId = Guid.TryParse(resolvedCredential, out var credGuid) ? credGuid : (Guid?)null;

        if (!string.IsNullOrEmpty(resolvedTargetMachine))
            stepActivity?.SetTag(TelemetryConstants.Attributes.StepTargetMachine, resolvedTargetMachine);
        if (!string.IsNullOrEmpty(node.Data.OutputVariable))
            stepActivity?.SetTag(TelemetryConstants.Attributes.StepOutputVariable, node.Data.OutputVariable);

        var stepExecution = new StepExecution
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = execution.Id,
            StepId = node.Id,
            StepName = node.Data.Label ?? node.Id,
            StepType = node.Type ?? string.Empty,
            TargetMachine = resolvedTargetMachine,
            Status = ExecutionStatus.Running,
            StartedAt = DateTime.UtcNow
        };

        stepDb.StepExecutions.Add(stepExecution);
        // This is a durability barrier, not an optional live-view optimisation: no activity may
        // produce an external side effect before its stable step id and Running state are
        // committed.
        // CancellationToken.None deliberately — see the note on the terminal write below.
        await PersistStepStateDurablyAsync(
            stepDb, stepExecution, "step.running", durabilityCancellation);

        await _notifier.StepStartedAsync(execution.Id, execution.WorkflowId, node.Id, node.Data.Label, node.Type ?? "unknown", stepExecution.StartedAt ?? DateTime.UtcNow);

        // Machine lookup deliberately AFTER the durability barrier. It is a real database read, and
        // before the barrier it sat in the one window nothing guards: past the step-boundary
        // availability gate, before the Running row exists, and outside the try below. A failure
        // there escaped StepRunner entirely and failed the whole run WITHOUT ever writing a step
        // row - the exact inversion the barrier exists to prevent, one line too early. The Running
        // row first stores the target string and gets the machine ID once it resolves.
        ManagedMachine? resolvedMachine = null;
        AmbiguousMachineTargetException? ambiguousTarget = null;
        try
        {
            resolvedMachine = await MachineResolver.ResolveAsync(stepDb, resolvedTargetMachine, _logger, ct);
        }
        catch (AmbiguousMachineTargetException ex)
        {
            // Raised again inside the try below, so it is recorded as this step's failure.
            ambiguousTarget = ex;
        }
        var targetMachineId = resolvedMachine?.Id != Guid.Empty ? resolvedMachine?.Id : null;
        if (targetMachineId is { } registeredMachineId)
        {
            stepExecution.TargetMachine = registeredMachineId.ToString();
            await PersistStepStateDurablyAsync(
                stepDb, stepExecution, "step.running", durabilityCancellation);
        }
        stepActivity?.SetTag(
            TelemetryConstants.Attributes.StepHasCredential,
            credentialId.HasValue || resolvedMachine?.DefaultCredentialId is not null);

        try
        {
            if (ambiguousTarget is not null) throw ambiguousTarget;
            VariableResolver.RequireExplicitTarget(node.Data.TargetMachineRaw, resolvedTargetMachine);
            credentialId = VariableResolver.ParseExplicitCredentialId(node.Data.CredentialRaw, resolvedCredential);

            var executor = stepRegistry.GetExecutor(node.Type ?? "unknown", stepScope.ServiceProvider);
            var variables = VariableResolver.BuildStepVariables(inputParameters, globalVariables, previousResults, outputNameByStepId);

            var context = new StepExecutionContext
            {
                WorkflowExecutionId = execution.Id,
                StepId = node.Id,
                // StepLabel and WorkflowName are filled in here so that user log activities
                // can write a human-readable identifier to the support log without needing
                // a DB lookup (the plain-text sink doesn't render logger-scope properties).
                StepLabel = node.Data.Label ?? node.Id,
                WorkflowName = workflowName,
                TargetMachineId = targetMachineId,
                CredentialId = credentialId,
                Variables = variables,
                ResolvedMachine = resolvedMachine,
                PreviousResults = previousResults,
                OutputVariableToStepId = outputVariableToStepId.Count > 0 ? outputVariableToStepId : null,
                GlobalVariables = globalVariables.Count > 0 ? globalVariables : null,
                InputParameters = inputParameters,
            };

            // H-1 (security audit 2026-05-15): activities whose config carries a raw
            // SQL/script text are dangerous to template-expand — a substituted
            // {{manual.userId}} would land in CommandText. Those fields are listed below
            // and routed through ResolveVariablesExcept, which substitutes every OTHER
            // field but passes the protected ones through verbatim. The activity executor
            // then rejects the call if the protected text still carries {{...}} residue.
            var unresolved = new List<string>();
            var configForExecution = ResolveConfigForExecution(
                node.Type, node.Data.Config, previousResults, outputVariableToStepId, globalVariables,
                inputParameters, unresolved);

            // T-7.1: Fail the step early when step-pattern placeholders survive resolution
            // unsubstituted. This surfaces typos, deleted-step references, and wrong
            // outputVariable names as a clear error instead of silently passing the literal
            // {{...}} string to the activity.
            //
            // runScript and custom activities resolve their own variables inside the executor
            // (PowerShell-specific quoting), so they stay exempt from the general check — a
            // leftover {{...}} there may be legitimate script text. They are NOT exempt from the
            // out-of-scope case: a reference to a step that ran in THIS execution but off the
            // predecessor path is never legitimate script text, and letting it through is the
            // worst outcome available. The literal reaches PowerShell as code, the step
            // succeeds, and the run reports green having written a placeholder string wherever
            // the real value belonged — measured end to end as "Ergebnis: {sibling.output}".
            if (unresolved.Count > 0)
            {
                var resolvesItsOwnTemplates =
                    string.Equals(node.Type, "runScript", StringComparison.OrdinalIgnoreCase)
                    || CustomActivityType.IsCustomType(node.Type);

                // A global that does not exist is never legitimate script text either.
                List<string> fatal = resolvesItsOwnTemplates
                    ? [.. FindOutOfScopeReferences(unresolved, previousResults, outputVariableToStepId),
                       .. FindMissingGlobalReferences(unresolved, globalVariables)]
                    : unresolved;

                if (fatal.Count > 0)
                {
                    throw new InvalidOperationException(
                        FormatUnresolvedDiagnostic(fatal, previousResults, outputVariableToStepId));
                }
            }

            if (debug is not null && (node.Data.Breakpoint || debug.StepOverArmed))
            {
                var shouldPause = ShouldPauseForDebug(node, previousResults, outputVariableToStepId, globalVariables, debug, inputParameters);
                if (shouldPause)
                {
                    var overrides = await _debugCoordinator.HandlePauseAsync(
                        execution, node, stepExecution, stepDb, variables, debug, executionCts, ct);

                    // Re-resolve with the edited values. configForExecution was baked above, before
                    // the pause, and only runScript / custom activities read the live variable dict
                    // at execute time — so without this every other activity ran with the pre-edit
                    // value while the resume returned 204 and the step reported success.
                    if (overrides is { Count: > 0 })
                    {
                        var (overriddenResults, overriddenInputs) = ApplyDebugOverrides(
                            previousResults, inputParameters, overrides, outputVariableToStepId);
                        configForExecution = ResolveConfigForExecution(
                            node.Type, node.Data.Config, overriddenResults, outputVariableToStepId,
                            globalVariables, overriddenInputs);
                        context.PreviousResults = overriddenResults;
                        context.InputParameters = overriddenInputs;

                        // Scripts read one value under several names: alias, step id and short name.
                        // An edit reaches all of them; an edited name itself keeps what was typed.
                        foreach (var (name, value) in VariableResolver.BuildStepVariables(
                                     overriddenInputs, globalVariables, overriddenResults, outputNameByStepId))
                            variables[name] = value;
                        foreach (var (name, value) in overrides)
                            variables[name] = value;

                        // The edited value may name the target or the credential, so the step must
                        // run where the new value points, and its record must say so.
                        resolvedTargetMachine = VariableResolver.ResolveStringValue(
                            node.Data.TargetMachineRaw, overriddenResults, outputVariableToStepId,
                            globalVariables, overriddenInputs);
                        resolvedCredential = VariableResolver.ResolveStringValue(
                            node.Data.CredentialRaw, overriddenResults, outputVariableToStepId,
                            globalVariables, overriddenInputs);
                        stepExecution.TargetMachine = resolvedTargetMachine;
                        VariableResolver.RequireExplicitTarget(node.Data.TargetMachineRaw, resolvedTargetMachine);
                        context.CredentialId = VariableResolver.ParseExplicitCredentialId(
                            node.Data.CredentialRaw, resolvedCredential);

                        resolvedMachine = await MachineResolver.ResolveAsync(
                            stepDb, resolvedTargetMachine, _logger, ct);
                        targetMachineId = resolvedMachine?.Id != Guid.Empty ? resolvedMachine?.Id : null;
                        context.ResolvedMachine = resolvedMachine;
                        context.TargetMachineId = targetMachineId;
                        if (targetMachineId is { } overriddenMachineId)
                            stepExecution.TargetMachine = overriddenMachineId.ToString();
                        await PersistStepStateDurablyAsync(
                            stepDb, stepExecution, "step.running", durabilityCancellation);

                        stepActivity?.SetTag(TelemetryConstants.Attributes.StepTargetMachine, resolvedTargetMachine);
                        stepActivity?.SetTag(
                            TelemetryConstants.Attributes.StepHasCredential,
                            context.CredentialId.HasValue || resolvedMachine?.DefaultCredentialId is not null);
                    }
                }
            }

            // stepExecution is passed in so AttemptCount is recorded per attempt: when the final
            // attempt throws, the assignment below is never reached and the row claimed one
            // attempt for a step that made several.
            var (result, _) = await RunWithRetryAsync(
                node, executor, context, configForExecution, resolvedTargetMachine, retryPolicies,
                stepExecution, ct);

            var sanitized = _redactor.Redact(result);
            stepExecution.Status = result.Success ? ExecutionStatus.Succeeded : ExecutionStatus.Failed;
            stepExecution.Output = TruncateForPersist(sanitized.Output);
            stepExecution.ErrorOutput = TruncateForPersist(sanitized.ErrorOutput);
            stepExecution.TraceOutput = TruncateForPersist(sanitized.TraceOutput);
            // Persist OutputParameters as JSON so step-test/replay can reconstruct
            // {{step.param.x}} from a past run, and Coverage can answer "did this output
            // ever fire?". Only emit when non-empty to save row width on activities like
            // delay/log that never produce params. Already redacted by _redactor.Redact.
            stepExecution.OutputParametersJson = sanitized.OutputParameters is { Count: > 0 } op
                ? SerializeOutputParametersForPersist(op)
                : null;
            // Reproducibility snapshot for custom-activity steps: which definition key/version/hash
            // actually ran. Survives latest-wins edits + rollbacks of the live definition.
            // Provenance
            // carries no secrets, but it still flows through _redactor.Redact (which rebuilds the
            // result), so read it from `sanitized`.
            if (sanitized.CustomActivity is { } prov)
            {
                stepExecution.CustomActivityKey = prov.Key;
                stepExecution.CustomActivityVersion = prov.Version;
                stepExecution.CustomActivityHash = prov.Hash;
            }
            stepExecution.CompletedAt = DateTime.UtcNow;
            // CancellationToken.None, NOT ct — the step's own lifecycle row must be written
            // even while the branch is being torn down. Passing ct here caused duplicate
            // INSERTs in production (field finding 2026-08-02, ~1200 hits/day on SQL Server):
            // a junction cancels the losing branches, the token trips *inside* SaveChangesAsync
            // after the INSERT already committed, and EF then leaves the entity in the Added
            // state because it only accepts changes on successful completion. The cancellation
            // handler below saves again, EF re-issues the INSERT, and SQL Server rejects it with
            // a PK violation. Postgres never showed this because Npgsql actually aborts the
            // command server-side on cancel, so nothing was committed to collide with.
            // The two error handlers below already used CancellationToken.None for the same
            // reason; this write was the inconsistent one.
            // Do not return the activity result until its terminal row is durable. While the shared
            // breaker confirms an outage this parks on recovery and retries with a fresh context;
            // other persistence failures propagate instead of silently changing graph control flow.
            terminalPersistenceInProgress = true;
            await PersistStepStateDurablyAsync(
                stepDb, stepExecution, "step.terminal", durabilityCancellation);
            terminalPersistenceInProgress = false;

            stepActivity?.SetTag(TelemetryConstants.Attributes.StepStatus, stepExecution.Status.ToString());
            if (result.Success)
                stepActivity?.SetStatus(ActivityStatusCode.Ok);
            else
                stepActivity?.SetStatus(ActivityStatusCode.Error, sanitized.ErrorOutput);

            finalStatus = stepExecution.Status.ToString();
            LogStepDetail(execution, node, sanitized, stepStopwatch.Elapsed, resolvedTargetMachine);
            if (!result.Success)
                LogStepFailedAsSupport(execution, node, sanitized.ErrorOutput);

            await _notifier.StepCompletedAsync(execution.Id, execution.WorkflowId, node.Id, node.Data.Label,
                stepExecution.Status, sanitized.Output, sanitized.ErrorOutput, stepExecution.CompletedAt.Value,
                sanitized.OutputParameters.Count > 0 ? sanitized.OutputParameters : null,
                sanitized.TraceOutput, node.Type, stepExecution.StartedAt, node.Data.OutputVariable);

            return result;
        }
        catch (Exception) when (terminalPersistenceInProgress)
        {
            // A terminal persistence exception is not an activity failure. Let WorkflowEngine abort
            // the graph and apply its execution-level failure/cancellation policy; otherwise this
            // method would route a successful side effect down the workflow's failure edge.
            throw;
        }
        catch (OperationCanceledException) when (!executionCts.IsCancellationRequested && ct.IsCancellationRequested)
        {
            const string message = "Step cancelled because another branch already satisfied the workflow junction.";
            stepExecution.Status = ExecutionStatus.Cancelled;
            stepExecution.ErrorOutput = message;
            stepExecution.CompletedAt = DateTime.UtcNow;
            // Outage barrier kept, but a NON-outage failure is swallowed on this path only.
            // Rationale: this branch runs for the LOSING branches of a junction, and the Cancelled
            // row is load-bearing for nothing — the run's verdict counts Failed rows exclusively.
            // Letting a deadlock (40P01 classifies as None, i.e. not a confirmed outage) or a stray
            // command timeout escape here fails the whole execution, including the branch that WON
            // the junction and succeeded, and abandons the remaining in-flight steps.
            // step.running (the durability barrier) and step.failed (already failing the run) keep
            // propagating on purpose — only this one is cosmetic.
            try
            {
                await PersistStepStateDurablyAsync(
                    stepDb, stepExecution, "step.cancelled", durabilityCancellation);
            }
            catch (Exception dbEx) when (dbEx is not OperationCanceledException)
            {
                _logger.LogWarning(dbEx,
                    "Failed to persist Cancelled status for step {StepId}; the run's verdict is unaffected.",
                    node.Id);
            }

            stepActivity?.SetTag(TelemetryConstants.Attributes.StepStatus, "Cancelled");
            stepActivity?.SetStatus(ActivityStatusCode.Ok);
            finalStatus = "Cancelled";

            LogStepDetail(execution, node,
                new ActivityResult { Success = false, ErrorOutput = message },
                stepStopwatch.Elapsed, resolvedTargetMachine);

            await _notifier.StepCompletedAsync(execution.Id, execution.WorkflowId, node.Id, node.Data.Label,
                ExecutionStatus.Cancelled, null, message, stepExecution.CompletedAt.Value,
                stepType: node.Type, startedAt: stepExecution.StartedAt, outputVariable: node.Data.OutputVariable);

            return new ActivityResult { Success = false, ErrorOutput = message };
        }
        catch (OperationCanceledException) when (executionCts.IsCancellationRequested)
        {
            // The whole execution was cancelled (user cancel, run timeout, host shutdown, fencing).
            // The step was cancelled, it did not fail: no Failed row, no STEP_FAILED event. The
            // rethrow stops the scheduler instead of letting it evaluate this step's successors.
            const string message = "Step cancelled because the execution was cancelled.";
            stepExecution.Status = ExecutionStatus.Cancelled;
            stepExecution.ErrorOutput = message;
            stepExecution.CompletedAt = DateTime.UtcNow;
            try
            {
                await PersistStepStateDurablyAsync(
                    stepDb, stepExecution, "step.cancelled", durabilityCancellation);
            }
            catch (Exception dbEx) when (dbEx is not OperationCanceledException)
            {
                // The terminal execution write sweeps orphaned Running steps to Cancelled anyway.
                _logger.LogWarning(dbEx,
                    "Failed to persist Cancelled status for step {StepId}; the execution is being cancelled.",
                    node.Id);
            }

            stepActivity?.SetTag(TelemetryConstants.Attributes.StepStatus, "Cancelled");
            stepActivity?.SetStatus(ActivityStatusCode.Ok);
            finalStatus = "Cancelled";

            LogStepDetail(execution, node,
                new ActivityResult { Success = false, ErrorOutput = message },
                stepStopwatch.Elapsed, resolvedTargetMachine);

            await _notifier.StepCompletedAsync(execution.Id, execution.WorkflowId, node.Id, node.Data.Label,
                ExecutionStatus.Cancelled, null, message, stepExecution.CompletedAt.Value,
                stepType: node.Type, startedAt: stepExecution.StartedAt, outputVariable: node.Data.OutputVariable);

            throw;
        }
        catch (Exception ex)
        {
            // Describe, not ex.Message: wrapper exceptions carry the diagnosis one level down.
            // A DbUpdateException persisted only "See the inner exception for details", which
            // forced a server-log dive to learn that it was a primary-key violation.
            var sanitizedError = _redactor.Redact(ExceptionDetail.Describe(ex));
            stepExecution.Status = ExecutionStatus.Failed;
            stepExecution.ErrorOutput = TruncateForPersist(sanitizedError);
            stepExecution.CompletedAt = DateTime.UtcNow;
            await PersistStepStateDurablyAsync(
                stepDb, stepExecution, "step.failed", durabilityCancellation);

            stepActivity?.SetTag(TelemetryConstants.Attributes.StepStatus, "Failed");
            stepActivity?.SetStatus(ActivityStatusCode.Error, sanitizedError);
            stepActivity?.SetTag("exception.type", ex.GetType().FullName);
            finalStatus = "Failed";

            LogStepDetail(execution, node,
                new ActivityResult { Success = false, ErrorOutput = sanitizedError },
                stepStopwatch.Elapsed, resolvedTargetMachine);
            LogStepFailedAsSupport(execution, node, sanitizedError);

            await _notifier.StepCompletedAsync(execution.Id, execution.WorkflowId, node.Id, node.Data.Label,
                ExecutionStatus.Failed, null, sanitizedError, stepExecution.CompletedAt.Value,
                stepType: node.Type, startedAt: stepExecution.StartedAt, outputVariable: node.Data.OutputVariable);

            return new ActivityResult { Success = false, ErrorOutput = ex.Message };
        }
        finally
        {
            stepStopwatch.Stop();
            var statusTag = new KeyValuePair<string, object?>("status", finalStatus);
            EngineMetrics.StepsExecuted.Add(1, activityTypeTag, statusTag);
            EngineMetrics.StepDuration.Record(stepStopwatch.Elapsed.TotalMilliseconds, activityTypeTag, statusTag);
        }
    }

    /// <summary>
    /// Commits a step lifecycle state before control advances. Two failures are retried: a
    /// database-shaped failure accompanied by the process-wide open breaker (an outage), and a
    /// busy database (no free pooled connection, out of a server resource). Everything else
    /// propagates, so programming/model errors are not hidden behind a wait. Recovery always
    /// uses a fresh context, and the stable Guid is loaded before update so an unknown
    /// first-commit outcome is idempotent.
    /// </summary>
    private async Task PersistStepStateDurablyAsync(
        NodePilotDbContext primaryDb,
        StepExecution snapshot,
        string operation,
        CancellationToken durabilityCancellation)
    {
        try
        {
            await SaveTrackedStepStateAsync(primaryDb, operation);
            return;
        }
        catch (Exception ex) when (IsConfirmedDatabaseOutage(ex))
        {
            _logger.LogWarning(ex,
                "Lifecycle write for step {StepId} paused until database recovery.", snapshot.StepId);
        }
        catch (Exception ex) when (DbErrorClassifier.IsCapacityBackpressure(ex))
        {
            // Busy, not gone. Failing here would end the whole run over a moment of load.
            _logger.LogWarning(ex,
                "Lifecycle write for step {StepId} found the database busy; retrying until it gets through.",
                snapshot.StepId);
            await Task.Delay(BusyRetryDelay, durabilityCancellation);
        }

        var uniqueCollisionRetries = 0;
        while (true)
        {
            if (_availability is not null
                && !await _availability.WaitUntilServableAsync(durabilityCancellation))
            {
                throw new OperationCanceledException(
                    "Host stopped while waiting to make step lifecycle state durable.",
                    durabilityCancellation);
            }

            try
            {
                await using var recoveryScope = _serviceProvider.CreateAsyncScope();
                var recoveryDb = recoveryScope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
                var durable = await recoveryDb.StepExecutions
                    .SingleOrDefaultAsync(candidate => candidate.Id == snapshot.Id, CancellationToken.None);

                if (durable is null)
                {
                    durable = new StepExecution { Id = snapshot.Id };
                    recoveryDb.Entry(durable).CurrentValues.SetValues(snapshot);
                    recoveryDb.StepExecutions.Add(durable);
                }
                else
                {
                    recoveryDb.Entry(durable).CurrentValues.SetValues(snapshot);
                }

                await SaveTrackedStepStateAsync(recoveryDb, operation);
                // The recovery scope saved the row, so the step's own context has to treat it as
                // saved too; an entity left Added would be inserted a second time by the next
                // write. Unchanged alone puts a modified entity's old values back, so the saved
                // values become the original ones first.
                var entry = primaryDb.Entry(snapshot);
                entry.OriginalValues.SetValues(entry.CurrentValues);
                entry.State = EntityState.Unchanged;
                return;
            }
            catch (DbUpdateException ex)
                when (DbErrorClassifier.IsUniqueConstraintViolation(ex) && uniqueCollisionRetries++ == 0)
            {
                // The first attempt may have committed and then lost its acknowledgement, or
                // another
                // retry may have inserted the same stable Guid. A brand-new scope will now load it.
            }
            catch (Exception ex) when (IsConfirmedDatabaseOutage(ex))
            {
                // The database may fail again immediately after the probe closes the breaker.
                // Loop through the shared recovery gate and never spin on Armed.
            }
            catch (Exception ex) when (DbErrorClassifier.IsCapacityBackpressure(ex))
            {
                await Task.Delay(BusyRetryDelay, durabilityCancellation);
            }
        }
    }

    // Pause between attempts while the database is busy. A full connection pool already makes
    // each attempt wait for its own timeout; this only keeps a fast-failing provider from spinning.
    internal static readonly TimeSpan BusyRetryDelay = TimeSpan.FromSeconds(1);

    private bool IsConfirmedDatabaseOutage(Exception exception)
        => _availability is { IsServable: false }
           && DbErrorClassifier.Classify(exception) is not DbFailureKind.None;

    // Keep operation names explicit: besides stable metrics, the source-level cancellation
    // invariant verifies that no lifecycle write ever uses the branch cancellation token.
    private static Task<int> SaveTrackedStepStateAsync(NodePilotDbContext db, string operation)
        => operation switch
        {
            "step.running" => db.SaveChangesMeasuredAsync("step.running", CancellationToken.None),
            "step.terminal" => db.SaveChangesMeasuredAsync("step.terminal", CancellationToken.None),
            "step.cancelled" => db.SaveChangesMeasuredAsync("step.cancelled", CancellationToken.None),
            "step.failed" => db.SaveChangesMeasuredAsync("step.failed", CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unknown step state operation."),
        };

    private async Task<(ActivityResult result, int attemptsUsed)> RunWithRetryAsync(
        WorkflowNode node,
        IActivityExecutor executor,
        StepExecutionContext context,
        JsonElement configForExecution,
        string? resolvedTargetMachine,
        IReadOnlyDictionary<string, RetryPolicy> retryPolicies,
        StepExecution stepExecution,
        CancellationToken ct)
    {
        var retryPolicy = retryPolicies.TryGetValue(node.Id, out var p) ? p : RetryPolicy.Disabled;
        if (NodePilot.Core.Agents.AgentConfiguration.IsAgent(node.Type) || Agents.AgentReadOnlyWorkflowScope.IsActive) retryPolicy = RetryPolicy.Disabled;
        int attemptsUsed = 0;
        ActivityResult result = null!;

        using var activitySpan = WorkflowEngine.ActivitiesSource.StartActivity($"activity.{node.Type}", ActivityKind.Internal);
        activitySpan?.SetTag(TelemetryConstants.Attributes.StepActivityType, node.Type);
        activitySpan?.SetTag(TelemetryConstants.Attributes.StepId, node.Id);
        if (!string.IsNullOrEmpty(resolvedTargetMachine))
            activitySpan?.SetTag(TelemetryConstants.Attributes.StepTargetMachine, resolvedTargetMachine);

        for (int attempt = 1; attempt <= retryPolicy.MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 1)
            {
                var delay = retryPolicy.DelayFor(attempt);
                _logger.LogWarning(
                    "Step {StepId} ({ActivityType}) attempt {Attempt}/{Max} after failure; backing off {DelayMs} ms",
                    node.Id, node.Type, attempt, retryPolicy.MaxAttempts, (long)delay.TotalMilliseconds);
                EngineMetrics.RetryAttempts.Add(1,
                    new KeyValuePair<string, object?>("activity_type", node.Type));
                if (delay > TimeSpan.Zero)
                {
                    EngineMetrics.RetryBackoffDuration.Record(delay.TotalMilliseconds,
                        new KeyValuePair<string, object?>("backoff_kind", retryPolicy.Backoff.ToString()));
                    await Task.Delay(delay, ct);
                }
            }

            attemptsUsed = attempt;
            stepExecution.AttemptCount = attempt;
            try
            {
                if (Agents.AgentReadOnlyWorkflowScope.IsActive)
                {
                    Agents.AgentReadOnlyWorkflowScope.ValidateStep(node.Type, configForExecution);
                    if (executor.GetType().Assembly != typeof(StepRunner).Assembly)
                        throw new UnauthorizedAccessException("Agent child workflows require built-in executors.");
                }
                result = await executor.ExecuteAsync(context, configForExecution, ct);
            }
            // Remote activities signal failure by throwing, not by returning Success=false, so the
            // retry policy only covers them if the loop catches. NonRetryableRemoteException is
            // excluded: a denied logon or an unusable credential cannot be fixed by repeating, and
            // repeated logons against a domain account can lock it out.
            catch (Exception ex) when (ex is not OperationCanceledException
                                       && ex is not NonRetryableRemoteException
                                       && attempt < retryPolicy.MaxAttempts)
            {
                _logger.LogWarning(
                    "Step {StepId} ({ActivityType}) attempt {Attempt}/{Max} threw; retrying. {Error}",
                    node.Id, node.Type, attempt, retryPolicy.MaxAttempts,
                    _redactor.Redact(ExceptionDetail.Describe(ex)));
                result = new ActivityResult { Success = false, ErrorOutput = ex.Message };
                continue;
            }

            if (result.Success) break;
        }

        activitySpan?.SetTag(TelemetryConstants.Attributes.StepStatus, result.Success ? "Succeeded" : "Failed");
        activitySpan?.SetTag("retry.attempts_used", attemptsUsed);
        activitySpan?.SetTag("retry.max_attempts", retryPolicy.MaxAttempts);
        if (activitySpan is { IsAllDataRequested: true } && result.OutputParameters is { Count: > 0 } op)
        {
            foreach (var (rawKey, value) in op)
            {
                if (!ActivityTelemetryAllowList.IsExposable(node.Type, rawKey)) continue;
                var asString = value;
                if (asString.Length > 256) asString = asString.Substring(0, 256) + "...";
                activitySpan.SetTag($"nodepilot.activity.{node.Type}.{rawKey}", asString);
            }
        }

        // The result is still unredacted here; the parent step span gets the redacted text.
        if (result.Success)
            activitySpan?.SetStatus(ActivityStatusCode.Ok);
        else
            activitySpan?.SetStatus(ActivityStatusCode.Error, "activity_failed");

        return (result, attemptsUsed);
    }

    private static bool ShouldPauseForDebug(
        WorkflowNode node,
        IReadOnlyDictionary<string, ActivityResult> previousResults,
        IReadOnlyDictionary<string, string> outputVariableToStepId,
        IReadOnlyDictionary<string, string> globalVariables,
        DebugHandle debug,
        IReadOnlyDictionary<string, string>? inputParameters = null)
    {
        if (!node.Data.Breakpoint || debug.StepOverArmed)
            return true;
        if (string.IsNullOrWhiteSpace(node.Data.BreakpointCondition))
            return true;

        var resolved = VariableResolver.ResolveStringValue(node.Data.BreakpointCondition, previousResults, outputVariableToStepId, globalVariables, inputParameters) ?? "";
        return resolved.Length > 0
            && !resolved.Equals("false", StringComparison.OrdinalIgnoreCase)
            && !resolved.Equals("0", StringComparison.OrdinalIgnoreCase)
            && !resolved.Equals("no", StringComparison.OrdinalIgnoreCase);
    }

    private void LogStepDetail(WorkflowExecution execution, WorkflowNode node, ActivityResult result,
        TimeSpan duration, string? targetMachine)
    {
        if (!_stepDetailEnabled) return;
        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["workflow_execution_id"] = execution.Id,
            ["workflow_id"] = execution.WorkflowId,
            ["step_id"] = node.Id,
            ["step_label"] = node.Data.Label ?? node.Id,
            ["activity_type"] = node.Type,
            ["target_machine"] = string.IsNullOrEmpty(targetMachine) ? "engine-local" : targetMachine,
        }))
        {
            var output = Truncate(result.Output, _stepDetailMaxChars);
            var error = Truncate(result.ErrorOutput, _stepDetailMaxChars);
            if (result.Success)
            {
                _logger.LogInformation(
                    "Step {StepId} ({ActivityType}) succeeded in {DurationMs}ms. Output: {Output}",
                    node.Id, node.Type, duration.TotalMilliseconds, output);
            }
            else
            {
                _logger.LogWarning(
                    "Step {StepId} ({ActivityType}) failed in {DurationMs}ms. Error: {Error}. Output: {Output}",
                    node.Id, node.Type, duration.TotalMilliseconds, error, output);
            }

            if (!string.IsNullOrEmpty(result.TraceOutput))
            {
                var transcript = Truncate(result.TraceOutput, _stepDetailMaxChars);
                _logger.LogInformation(
                    "Step {StepId} ({ActivityType}) transcript:{Newline}{Transcript}",
                    node.Id, node.Type, Environment.NewLine, transcript);
            }
        }
    }

    private static string Truncate(string? s, int max)
        => string.IsNullOrEmpty(s) ? "" : OutputRedactor.Cap(s, max);

    /// <summary>
    /// Emits a compact line to the support log (a second Serilog sink) when a step
    /// genuinely failed (the activity returned Success=false or threw an exception).
    /// Deliberately NOT called for junction-race cancellations — those are expected
    /// behavior for waitAny branches and would flood the support log.
    ///
    /// Format: <c>STEP_FAILED exec=&lt;short&gt; step=&lt;label&gt; activity=&lt;type&gt;
    /// reason=&lt;...&gt;</c>.
    /// Reason is redacted (comes from _redactor.Redact output) and capped at 500 characters.
    /// </summary>
    private void LogStepFailedAsSupport(WorkflowExecution execution, WorkflowNode node, string? errorOutput)
    {
        var reason = string.IsNullOrEmpty(errorOutput)
            ? "(no error message)"
            : (errorOutput.Length > 500 ? errorOutput.Substring(0, 500) + "..." : errorOutput);
        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["workflow_execution_id"] = execution.Id,
            ["workflow_id"] = execution.WorkflowId,
            ["step_id"] = node.Id,
            ["step_label"] = node.Data.Label ?? node.Id,
            ["activity_type"] = node.Type ?? "unknown",
            ["SupportLog"] = true,
            ["support.event_type"] = "STEP_FAILED",
            // Clean message for the DB projection: just the failure reason. Exec/Step/Activity
            // are stored as separate columns.
            ["support.message"] = reason,
        }))
        {
            _logger.LogWarning(
                "STEP_FAILED exec={ExecutionShort} step={StepLabel} activity={ActivityType} reason={Reason}",
                execution.Id.ToString("N")[..8],
                node.Data.Label ?? node.Id,
                node.Type ?? "unknown",
                reason);
        }
    }

    private string? TruncateForPersist(string? value)
    {
        if (value is null) return null;
        if (_stepDetailMaxChars <= 0) return value;
        if (value.Length <= _stepDetailMaxChars) return value;
        return value.Substring(0, _stepDetailMaxChars)
             + $"\n\u2026 [truncated, full length was {value.Length} chars]";
    }

    /// <summary>
    /// Serializes the parameter map within the persist limit while keeping it valid JSON: small
    /// parameters stay whole, oversized values are cut and carry a visible truncation marker.
    /// The limit is shared evenly; space a small parameter does not use goes to larger ones.
    /// </summary>
    private string SerializeOutputParametersForPersist(IReadOnlyDictionary<string, string> parameters)
    {
        var json = JsonSerializer.Serialize(parameters);
        if (_stepDetailMaxChars <= 0 || json.Length <= _stepDetailMaxChars) return json;

        var bounded = new Dictionary<string, string>(parameters.Count, StringComparer.Ordinal);
        var remaining = _stepDetailMaxChars;
        var pending = parameters.Count;
        foreach (var (key, value) in parameters.OrderBy(p => p.Value.Length))
        {
            var share = remaining / pending--;
            var keyCost = JsonSerializer.Serialize(key).Length + 2;
            var text = value;
            var entryCost = keyCost + JsonSerializer.Serialize(text).Length;
            if (entryCost > share)
            {
                var keep = Math.Min(Math.Max(0, share - keyCost), value.Length);
                // A lone surrogate is not valid JSON text, so never cut inside a pair.
                if (keep > 0 && char.IsHighSurrogate(value[keep - 1])) keep--;
                text = value.Substring(0, keep) + $"\u2026 [truncated, full length was {value.Length} chars]";
                entryCost = keyCost + JsonSerializer.Serialize(text).Length;
            }
            bounded[key] = text;
            remaining = Math.Max(0, remaining - entryCost);
        }
        // Keep the activity's own parameter order rather than the size order used above.
        return JsonSerializer.Serialize(parameters.Keys.ToDictionary(k => k, k => bounded[k], StringComparer.Ordinal));
    }

    /// <summary>
    /// Builds an overridden view of the step results and trigger inputs from the values a user
    /// edited at a debug pause, so the node config can be resolved again against them.
    ///
    /// <para>Only the qualified template shapes are honoured — <c>{{step.output}}</c>,
    /// <c>{{step.error}}</c>, <c>{{step.success}}</c>, <c>{{step.param.x}}</c> and
    /// <c>{{manual.x}}</c> — because those are the forms a config can contain. An unqualified
    /// short name exists only for the PowerShell injection path, which reads the live dict and so
    /// already sees the edit. <c>globals.*</c> never appears here; the coordinator rejects it.</para>
    ///
    /// <para>The copy is taken from the caller's already ancestor-scoped view, so scoping is
    /// preserved: a non-predecessor step is not in the source map and cannot be introduced.</para>
    /// </summary>
    private static (IReadOnlyDictionary<string, ActivityResult> Results, Dictionary<string, string>? Inputs)
        ApplyDebugOverrides(
            IReadOnlyDictionary<string, ActivityResult> previousResults,
            Dictionary<string, string>? inputParameters,
            IReadOnlyDictionary<string, string> overrides,
            IReadOnlyDictionary<string, string> outputVariableToStepId)
    {
        Dictionary<string, ActivityResult>? results = null;
        Dictionary<string, string>? inputs = null;

        foreach (var (key, value) in overrides)
        {
            if (key.StartsWith("manual.", StringComparison.OrdinalIgnoreCase))
            {
                inputs ??= inputParameters is null
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(inputParameters, StringComparer.OrdinalIgnoreCase);
                inputs[key["manual.".Length..]] = value;
                continue;
            }

            var dot = key.IndexOf('.');
            if (dot <= 0) continue;

            var name = key[..dot];
            var tail = key[(dot + 1)..];
            var stepId = outputVariableToStepId.TryGetValue(name, out var mapped) ? mapped : name;

            results ??= new Dictionary<string, ActivityResult>(previousResults, StringComparer.OrdinalIgnoreCase);
            if (!results.TryGetValue(stepId, out var current)) continue;

            var overridden = OverrideResultTail(current, tail, value);
            if (!ReferenceEquals(overridden, current))
                results[stepId] = overridden;
        }

        return (results ?? previousResults, inputs ?? inputParameters);
    }

    /// <summary>
    /// Returns a copy of <paramref name="source"/> with one tail replaced, or the original when
    /// the tail is not one the template grammar knows.
    /// </summary>
    private static ActivityResult OverrideResultTail(ActivityResult source, string tail, string value)
    {
        var parameters = new Dictionary<string, string>(source.OutputParameters, StringComparer.OrdinalIgnoreCase);
        var output = source.Output;
        var error = source.ErrorOutput;
        var success = source.Success;

        if (tail.StartsWith("param.", StringComparison.OrdinalIgnoreCase))
            parameters[tail["param.".Length..]] = value;
        else if (string.Equals(tail, "output", StringComparison.OrdinalIgnoreCase))
            output = value;
        else if (string.Equals(tail, "error", StringComparison.OrdinalIgnoreCase))
            error = value;
        else if (string.Equals(tail, "success", StringComparison.OrdinalIgnoreCase))
            success = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        else
            return source;

        return new ActivityResult
        {
            Success = success,
            Output = output,
            ErrorOutput = error,
            Duration = source.Duration,
            OutputParameters = parameters,
            TraceOutput = source.TraceOutput,
            CustomActivity = source.CustomActivity,
        };
    }

    /// <summary>
    /// Narrows a set of unresolved template tokens to those naming a node of this workflow that is
    /// not on the referencing step's predecessor path. Those are the ones the databus deliberately
    /// hid — never legitimate leftover text, and therefore fatal even for the activities that
    /// otherwise tolerate unresolved placeholders.
    ///
    /// <para>Membership comes from the compiled graph, not from "has it produced a result yet".
    /// The result-map test made the gate a race: the identical reference on the identical graph
    /// was fatal when the sibling branch happened to finish first and tolerated otherwise, so the
    /// placeholder reached PowerShell verbatim on exactly the runs where it was hardest to spot.
    /// </para>
    /// </summary>
    internal static List<string> FindOutOfScopeReferences(
        IEnumerable<string> unresolved,
        IReadOnlyDictionary<string, ActivityResult> previousResults,
        IReadOnlyDictionary<string, string> outputVariableToStepId)
    {
        if (previousResults is not AncestorScopedResults scoped) return [];

        var outOfScope = new List<string>();
        foreach (var token in unresolved)
        {
            var match = VariableResolver.StepPattern.Match(token);
            if (!match.Success) continue;

            var name = match.Groups[1].Value;
            var stepId = outputVariableToStepId.TryGetValue(name, out var mapped) ? mapped : name;
            if (scoped.IsNonAncestorNode(stepId))
                outOfScope.Add(token);
        }

        return outOfScope;
    }

    /// <summary>
    /// Scans a resolved config element for placeholders that were not substituted: step
    /// patterns, trigger inputs and globals. Returns a deduplicated list of the remaining
    /// <c>{{...}}</c> tokens. Fields listed in <see cref="FieldsNotToResolve"/> for this
    /// activity type are skipped — their raw SQL / query text is intentionally left unresolved
    /// and validated by the executor.
    /// </summary>
    internal static List<string> FindUnresolvedStepReferences(string? activityType, JsonElement config)
    {
        FieldsNotToResolve.TryGetValue(activityType ?? string.Empty, out var protectedFields);

        if (protectedFields is { Count: > 0 } && config.ValueKind == JsonValueKind.Object)
        {
            var unresolved = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in config.EnumerateObject())
            {
                if (protectedFields.Contains(prop.Name)) continue;
                var raw = prop.Value.GetRawText();
                if (!raw.Contains("{{")) continue;
                CollectUnresolved(raw, unresolved);
            }
            return [..unresolved];
        }

        var fullRaw = config.GetRawText();
        if (!fullRaw.Contains("{{")) return [];
        var set = new HashSet<string>(StringComparer.Ordinal);
        CollectUnresolved(fullRaw, set);
        return [..set];
    }

    // A surviving {{manual.X}} or {{globals.X}} means the run carries no such value. Left
    // unchecked it renders as its own placeholder and the step still reports success, which is
    // the one outcome the T-7.1 check exists to prevent.
    private static void CollectUnresolved(string raw, HashSet<string> into)
    {
        foreach (Match m in VariableResolver.StepPattern.Matches(raw))
            into.Add(m.Value);
        foreach (Match m in VariableResolver.ManualPattern.Matches(raw))
            into.Add(m.Value);
        foreach (Match m in VariableResolver.GlobalsPattern.Matches(raw))
            into.Add(m.Value);
    }

    /// <summary>
    /// The <c>{{globals.X}}</c> tokens among <paramref name="unresolved"/> whose name is not a
    /// known global of this run. Used for activities that resolve their own templates, where a
    /// known global still shows up as unresolved at this point.
    /// </summary>
    internal static List<string> FindMissingGlobalReferences(
        IEnumerable<string> unresolved, IReadOnlyDictionary<string, string> globalVariables)
    {
        var missing = new List<string>();
        foreach (var token in unresolved)
        {
            var match = VariableResolver.GlobalsPattern.Match(token);
            if (match.Success && !globalVariables.ContainsKey(match.Groups[1].Value))
                missing.Add(token);
        }
        return missing;
    }

    /// <summary>
    /// Builds a granular diagnostic for the T-7.1 abort: splits unresolved
    /// <c>{{step.tail}}</c> patterns into three buckets so workflow authors can fix
    /// the right thing without a guessing game. Buckets:
    /// <list type="bullet">
    ///   <item><b>Step missing</b> \u2014 the prefix (alias or raw id) is not in any
    ///     prior step's results. Usually a typo or a deleted upstream node.</item>
    ///   <item><b>Param missing</b> \u2014 step ran, but <c>OutputParameters</c> has
    ///     no such key. Either the activity does not emit that param at all
    ///     (e.g. wmiQuery never had per-property params before captureProperties),
    ///     or the runScript producer never assigned <c>$paramName</c>.</item>
    ///   <item><b>Step did not produce a value</b> \u2014 step is in the result map but
    ///     the requested tail (.output/.error/.success) is empty. Rare \u2014 typically
    ///     means a step failed before producing output.</item>
    /// </list>
    /// The old message "Ensure the referenced step exists and has already run"
    /// conflated all three and sent authors hunting in the wrong place.
    /// </summary>
    internal static string FormatUnresolvedDiagnostic(
        IReadOnlyCollection<string> unresolved,
        IReadOnlyDictionary<string, ActivityResult> previousResults,
        IReadOnlyDictionary<string, string> outputVariableToStepId)
    {
        // Build a lookup that mirrors VariableResolver: alias OR raw stepId resolves
        // to the producing ActivityResult. OrdinalIgnoreCase to match the resolver.
        var nameToResult = new Dictionary<string, ActivityResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var (stepId, res) in previousResults)
            nameToResult[stepId] = res;
        foreach (var (alias, stepId) in outputVariableToStepId)
            if (previousResults.TryGetValue(stepId, out var res))
                nameToResult[alias] = res;

        var stepMissing = new List<string>();
        var outOfScope = new List<(string token, string step)>();
        var paramMissing = new List<(string token, string step, string param)>();
        var valueEmpty = new List<(string token, string step, string tail)>();
        var manualMissing = new List<string>();
        var globalsMissing = new List<string>();

        foreach (var token in unresolved)
        {
            // Trigger inputs and globals have their own namespaces and their own failure modes:
            // the name was never seeded into this run. Reporting either as a missing STEP would
            // send the author looking for a node that was never meant to exist.
            if (VariableResolver.ManualPattern.IsMatch(token))
            {
                manualMissing.Add(token);
                continue;
            }
            if (VariableResolver.GlobalsPattern.IsMatch(token))
            {
                globalsMissing.Add(token);
                continue;
            }

            var match = VariableResolver.StepPattern.Match(token);
            if (!match.Success)
            {
                // Pattern that doesn't even shape-match \u2014 surface verbatim so the author
                // sees what we choked on.
                stepMissing.Add(token);
                continue;
            }

            var stepName = match.Groups[1].Value;
            var tail = match.Groups[2].Value;

            if (!nameToResult.TryGetValue(stepName, out var result))
            {
                // Distinguish "hidden because it is not a predecessor" from "genuinely absent".
                // Both look identical from the scoped view, but they send the author to
                // completely different places: one is a wiring problem, the other a typo.
                var referencedStepId = outputVariableToStepId.TryGetValue(stepName, out var mapped)
                    ? mapped
                    : stepName;
                if (previousResults is AncestorScopedResults scoped && scoped.IsNonAncestorNode(referencedStepId))
                    outOfScope.Add((token, stepName));
                else
                    stepMissing.Add(token);
                continue;
            }

            if (tail.StartsWith("param.", StringComparison.Ordinal) && match.Groups[3].Success)
            {
                var paramKey = match.Groups[3].Value;
                if (!result.OutputParameters.ContainsKey(paramKey))
                {
                    paramMissing.Add((token, stepName, paramKey));
                    continue;
                }
                // Step + param both exist but resolver still left it unresolved \u2014 the
                // OutputParameters dict literally had the key set to null/empty. Surface
                // as a value-empty case so the author doesn't chase a phantom missing-key.
                valueEmpty.Add((token, stepName, $"param.{paramKey}"));
                continue;
            }

            valueEmpty.Add((token, stepName, tail));
        }

        var sb = new StringBuilder();
        sb.Append("Unresolved template variable(s): ").Append(string.Join(", ", unresolved)).Append('.');

        if (stepMissing.Count > 0)
        {
            sb.Append(" Missing step(s) \u2014 reference points to a step that has not run or does not exist: ")
              .Append(string.Join(", ", stepMissing))
              .Append('.');
        }

        if (manualMissing.Count > 0)
        {
            sb.Append(" Unknown trigger input(s) — this run carries no such value: ")
              .Append(string.Join(", ", manualMissing))
              .Append(". Declare the parameter on the trigger node (manualTrigger) or check the name against ")
              .Append("the keys the firing trigger seeds.");
        }

        if (globalsMissing.Count > 0)
        {
            sb.Append(" Unknown global variable(s) — no global with this name exists: ")
              .Append(string.Join(", ", globalsMissing))
              .Append(". Create it under Global Variables or correct the name.");
        }

        if (outOfScope.Count > 0)
        {
            var names = string.Join(", ", outOfScope.Select(o => $"'{o.step}'").Distinct(StringComparer.Ordinal));
            sb.Append(" Out-of-scope reference(s) \u2014 ")
              .Append(string.Join(", ", outOfScope.Select(o => o.token)))
              .Append(": ").Append(names)
              .Append(" is a node of this workflow but not on a predecessor path of this step. A step can only read ")
              .Append("outputs from steps it depends on \u2014 connect the branches with an edge, or move the reference ")
              .Append("to a step downstream of both.");
        }

        if (paramMissing.Count > 0)
        {
            // Group by stepName for readability when multiple params from the same step fail.
            var grouped = paramMissing
                .GroupBy(p => p.step, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var producedParams = nameToResult.TryGetValue(g.Key, out var res) && res.OutputParameters.Count > 0
                        ? string.Join(", ", res.OutputParameters.Keys)
                        : "(none)";
                    return $"step '{g.Key}' did not emit param(s) [{string.Join(", ", g.Select(p => p.param))}] (available: {producedParams})";
                });
            sb.Append(' ').Append(string.Join("; ", grouped)).Append('.');
        }

        if (valueEmpty.Count > 0)
        {
            var grouped = valueEmpty.GroupBy(v => v.step, StringComparer.OrdinalIgnoreCase)
                .Select(g => $"step '{g.Key}' has empty {string.Join("/", g.Select(v => v.tail))}");
            sb.Append(' ').Append(string.Join("; ", grouped)).Append('.');
        }

        return sb.ToString();
    }
}
