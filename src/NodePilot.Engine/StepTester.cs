using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Core.Enums;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Core.WorkflowDefinitions;
using NodePilot.Data;
using NodePilot.Engine.Execution;
using NodePilot.Engine.Security;

namespace NodePilot.Engine;

public interface IStepTester
{
    Task<StepTestResult> TestStepAsync(
        Guid workflowId,
        string stepId,
        StepTestAuthorizationSnapshot authorizationSnapshot,
        Dictionary<string, string>? mockVariables,
        JsonElement? configOverride,
        CancellationToken ct,
        JsonElement? stepOverride = null);
}

/// <summary>
/// Workflow state observed by the API authorization gate. StepTester revalidates this snapshot
/// before any activity side effects so a concurrent folder move, definition update, or lock
/// replacement cannot change the resource after the caller was authorized.
/// </summary>
public sealed record StepTestAuthorizationSnapshot(
    Guid FolderId,
    int Version,
    Guid? CheckedOutByUserId,
    DateTime? CheckedOutAt)
{
    public static StepTestAuthorizationSnapshot Capture(Workflow workflow) => new(
        workflow.FolderId,
        workflow.Version,
        workflow.CheckedOutByUserId,
        workflow.CheckedOutAt);
}

/// <summary>
/// What a step test is about to run, for the audit row. Holds a hash instead of the config,
/// because the config can contain script text and secrets.
/// </summary>
public sealed record StepTestSubject(
    string ActivityType,
    string? Target,
    string? CredentialId,
    string ConfigSha256);

public record StepTestResult(
    bool Success,
    string? Output,
    string? ErrorOutput,
    Dictionary<string, string> OutputParameters,
    double DurationMs,
    string? ErrorMessage);

public class StepTester : IStepTester
{
    private readonly NodePilotDbContext _db;
    private readonly ActivityRegistry _registry;
    private readonly IGlobalVariableStore _globals;
    private readonly IServiceProvider _serviceProvider;
    private readonly OutputRedactor _redactor;

    public StepTester(NodePilotDbContext db, ActivityRegistry registry, IGlobalVariableStore globals, IServiceProvider serviceProvider, OutputRedactor redactor)
    {
        _db = db;
        _registry = registry;
        _globals = globals;
        _serviceProvider = serviceProvider;
        _redactor = redactor;
    }

    public async Task<StepTestResult> TestStepAsync(
        Guid workflowId, string stepId, StepTestAuthorizationSnapshot authorizationSnapshot,
        Dictionary<string, string>? mockVariables,
        JsonElement? configOverride, CancellationToken ct, JsonElement? stepOverride = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (configOverride.HasValue && stepOverride.HasValue)
            return Fail("Config override and step override cannot be combined", sw);

        var hasOverride = configOverride.HasValue || stepOverride.HasValue;
        if (hasOverride
            && (authorizationSnapshot.CheckedOutByUserId is null
                || authorizationSnapshot.CheckedOutAt is null))
        {
            return Fail("An override requires an active edit-lock authorization snapshot", sw);
        }

        var authorizedWorkflow = _db.Workflows.AsNoTracking()
            .Where(w => w.Id == workflowId
                        && w.FolderId == authorizationSnapshot.FolderId
                        && w.Version == authorizationSnapshot.Version);
        if (hasOverride)
        {
            authorizedWorkflow = authorizedWorkflow.Where(w =>
                w.CheckedOutByUserId == authorizationSnapshot.CheckedOutByUserId
                && w.CheckedOutAt == authorizationSnapshot.CheckedOutAt);
        }

        var workflow = await authorizedWorkflow.FirstOrDefaultAsync(ct);
        if (workflow is null)
            return Fail("Workflow changed after authorization — reload and retry the step test", sw);

        if (!WorkflowDefinitionDocument.TryParse(workflow.DefinitionJson, out var definition) || definition is null)
            return Fail("Invalid workflow definition JSON", sw);

        var node = ResolveEffectiveNode(definition, stepId, configOverride, stepOverride, out var nodeError);
        if (node is null)
            return Fail(nodeError!, sw);

        if (node.Data.Disabled)
            return Fail("Step is disabled — enable it before testing", sw);

        // Step tests have no persisted parent execution for the sub-workflow RBAC gate.
        if (string.Equals(node.Type, "startWorkflow", StringComparison.OrdinalIgnoreCase)
            || string.Equals(node.Type, "forEach", StringComparison.OrdinalIgnoreCase))
        {
            return Fail($"{node.Type} cannot be step-tested — run the full workflow to validate sub-workflow calls.", sw);
        }

        // Resolve machine + credential from node config (raw GUID or literal hostname)
        ManagedMachine? machine = null;
        if (Guid.TryParse(node.Data.TargetMachineRaw, out var machineId))
        {
            machine = await _db.ManagedMachines.AsNoTracking().FirstOrDefaultAsync(m => m.Id == machineId, ct);
            if (machine is null)
                return Fail($"Target machine '{machineId}' was not found — select an existing machine before testing", sw);
        }
        else if (!string.IsNullOrWhiteSpace(node.Data.TargetMachineRaw))
        {
            // Same lookup as a production run, so a registered machine keeps its port and TLS settings.
            try
            {
                machine = await MachineResolver.ResolveAsync(_db, node.Data.TargetMachineRaw, NullLogger.Instance, ct);
            }
            catch (AmbiguousMachineTargetException ex)
            {
                return Fail(ex.Message, sw);
            }
        }

        var globalVars = await _globals.GetAllResolvedAsync(ct);

        // Convert flat mock dict to ActivityResult dict for JSON config resolution
        var fakeResults = BuildFakeResults(mockVariables ?? []);
        var manualInputs = ExtractManualInputs(mockVariables ?? []);
        Guid? credentialId;
        try
        {
            var resolvedCredential = VariableResolver.ResolveStringValue(node.Data.CredentialRaw,
                fakeResults, definition.OutputVariableToStepId, globalVars, manualInputs);
            credentialId = VariableResolver.ParseExplicitCredentialId(node.Data.CredentialRaw, resolvedCredential);
        }
        catch (InvalidOperationException ex) { return Fail(ex.Message, sw); }

        // Build variables through the production resolver so step tests share alias, success,
        // and sensitive-name behavior. Reapply mock-only keys so explicit overrides still win.
        var variables = VariableResolver.BuildStepVariables(
            inputParameters: manualInputs,
            globalVariables: globalVars,
            previousResults: fakeResults,
            outputNameByStepId: definition.OutputNameByStepId);
        if (mockVariables is not null)
            foreach (var (k, v) in mockVariables)
                variables[k] = v;

        IActivityExecutor executor;
        try { executor = _registry.GetExecutor(node.Type, _serviceProvider); }
        catch (Exception ex) { return Fail($"No executor for activity type '{node.Type}': {ex.Message}", sw); }

        // Resolve config through the same policy as production StepRunner. In particular,
        // sql/databaseTrigger query text must not be template-expanded in step-test mode.
        var configForExecution = StepRunner.ResolveConfigForExecution(
            node.Type, node.Data.Config, fakeResults, definition.OutputVariableToStepId, globalVars, manualInputs);

        var context = new StepExecutionContext
        {
            WorkflowExecutionId = Guid.NewGuid(),
            StepId = stepId,
            // Provide a meaningful workflow/step context in the step-test path too, so
            // that user log activities write the same support-log line during a test run
            // as they would in a real run.
            StepLabel = node.Data.Label ?? stepId,
            WorkflowName = workflow.Name,
            TargetMachineId = machine?.Id == Guid.Empty ? null : machine?.Id,
            CredentialId = credentialId,
            Variables = variables,
            ResolvedMachine = machine,
            // Thread the same condition-evaluation context the production StepRunner provides,
            // so a decision step under test resolves upstream/global/manual operands identically
            // instead of silently falling back to empty values.
            PreviousResults = fakeResults,
            OutputVariableToStepId = definition.OutputVariableToStepId,
            GlobalVariables = globalVars,
            InputParameters = manualInputs,
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));

        try
        {
            var result = await executor.ExecuteAsync(context, configForExecution, cts.Token);
            // Mirror StepRunner.cs: every result that leaves the engine — persist, SignalR,
            // log, OR step-test response — must pass through OutputRedactor first. Otherwise a
            // step-test caller can interpolate a secret global / credential into a runScript
            // body and read the plaintext back, bypassing the always-on redaction contract.
            var sanitized = _redactor.Redact(result);
            return new StepTestResult(
                sanitized.Success, sanitized.Output, sanitized.ErrorOutput,
                sanitized.OutputParameters, sw.Elapsed.TotalMilliseconds, null);
        }
        catch (OperationCanceledException)
        {
            return new StepTestResult(false, null, "Step test timed out after 60 seconds.",
                [], sw.Elapsed.TotalMilliseconds, "Timeout");
        }
        catch (Exception ex)
        {
            var redacted = _redactor.Redact(ex.Message);
            return new StepTestResult(false, null, redacted, [], sw.Elapsed.TotalMilliseconds, redacted);
        }
    }

    /// <summary>
    /// Describes the node <see cref="TestStepAsync"/> would run for the same arguments, or null
    /// when they do not resolve to a node and nothing can run.
    /// </summary>
    public static StepTestSubject? DescribeSubject(
        string definitionJson, string stepId, JsonElement? configOverride, JsonElement? stepOverride)
    {
        if (!WorkflowDefinitionDocument.TryParse(definitionJson, out var definition) || definition is null
            || ResolveEffectiveNode(definition, stepId, configOverride, stepOverride, out _) is not { } node)
            return null;

        var config = node.Data.Config.ValueKind == JsonValueKind.Undefined
            ? []
            : JsonSerializer.SerializeToUtf8Bytes(node.Data.Config);
        return new StepTestSubject(
            node.Type,
            string.IsNullOrWhiteSpace(node.Data.TargetMachineRaw) ? null : node.Data.TargetMachineRaw,
            string.IsNullOrWhiteSpace(node.Data.CredentialRaw) ? null : node.Data.CredentialRaw,
            Convert.ToHexString(SHA256.HashData(config)).ToLowerInvariant());
    }

    /// <summary>The persisted node with the caller's unsaved editor state applied.</summary>
    private static WorkflowNode? ResolveEffectiveNode(
        WorkflowDefinitionDocument definition, string stepId,
        JsonElement? configOverride, JsonElement? stepOverride, out string? error)
    {
        error = null;
        var node = definition.FindNode(stepId);
        if (node is null)
        {
            error = $"Step '{stepId}' not found in workflow";
            return null;
        }

        if (stepOverride is { } liveData)
        {
            if (TryParseStepOverride(stepId, liveData, out var liveNode) && liveNode is not null)
                return liveNode;
            error = "Step override requires an activityType string, a config object and valid node fields";
            return null;
        }

        if (configOverride is not { ValueKind: JsonValueKind.Object } overrideElement)
            return node;

        // Config overrides change only activity configuration. Target, credential and other
        // node metadata come from the authorized persisted definition.
        return new WorkflowNode
        {
            Id = node.Id,
            Type = node.Type,
            Data = new WorkflowNodeData
            {
                Label = node.Data.Label,
                OutputVariable = node.Data.OutputVariable,
                TargetMachineRaw = node.Data.TargetMachineRaw,
                CredentialRaw = node.Data.CredentialRaw,
                Config = overrideElement.Clone(),
                Disabled = node.Data.Disabled,
                Breakpoint = node.Data.Breakpoint,
                BreakpointCondition = node.Data.BreakpointCondition,
            }
        };
    }

    private static StepTestResult Fail(string msg, System.Diagnostics.Stopwatch sw)
        => new(false, null, msg, [], sw.Elapsed.TotalMilliseconds, msg);

    private static bool TryParseStepOverride(string stepId, JsonElement data, out WorkflowNode? node)
    {
        node = null;
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("activityType", out var type)
            || type.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(type.GetString())
            || !data.TryGetProperty("config", out var config) || config.ValueKind != JsonValueKind.Object
            || !IsOptionalString(data, "label") || !IsOptionalString(data, "outputVariable")
            || !IsOptionalString(data, "targetMachineId") || !IsOptionalString(data, "credentialId")
            || !IsOptionalString(data, "breakpointCondition")
            || !IsOptionalBoolean(data, "disabled") || !IsOptionalBoolean(data, "breakpoint"))
            return false;

        if (data.TryGetProperty("credentialId", out var credential)
            && credential.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(credential.GetString())
            && !Guid.TryParse(credential.GetString(), out _))
            return false;

        var definition = JsonSerializer.SerializeToElement(new
        {
            nodes = new[] { new { id = stepId, type = "activity", data } },
        });
        node = WorkflowDefinitionParser.ParseNodes(definition)[0];
        return true;
    }

    private static bool IsOptionalString(JsonElement data, string name)
        => !data.TryGetProperty(name, out var value)
           || value.ValueKind is JsonValueKind.String or JsonValueKind.Null;

    private static bool IsOptionalBoolean(JsonElement data, string name)
        => !data.TryGetProperty(name, out var value)
           || value.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null;

    private static Dictionary<string, ActivityResult> BuildFakeResults(Dictionary<string, string> mockVars)
    {
        var results = new Dictionary<string, ActivityResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in mockVars)
        {
            var parts = key.Split('.', 3);
            if (parts.Length < 2) continue;
            var name = parts[0];
            // manual.* is trigger input, not a step result; see ExtractManualInputs.
            if (string.Equals(name, ManualPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!results.TryGetValue(name, out var ar))
                results[name] = ar = new ActivityResult { Success = true };

            if (parts[1] == "output") ar.Output = value;
            else if (parts[1] == "error") ar.ErrorOutput = value;
            else if (parts[1] == "success" && bool.TryParse(value.Trim(), out var success)) ar.Success = success;
            else if (parts[1] == "param" && parts.Length == 3) ar.OutputParameters[parts[2]] = value;
        }
        return results;
    }

    private const string ManualPrefix = "manual";

    /// <summary>Mocked <c>manual.X</c> keys become the run's input parameters, as in production.</summary>
    private static Dictionary<string, string>? ExtractManualInputs(Dictionary<string, string> mockVars)
    {
        Dictionary<string, string>? inputs = null;
        foreach (var (key, value) in mockVars)
        {
            var parts = key.Split('.', 2);
            if (parts.Length != 2 || parts[1].Length == 0
                || !string.Equals(parts[0], ManualPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            inputs ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            inputs[parts[1]] = value;
        }
        return inputs;
    }
}

/// <summary>
/// Variable + sample value the mock-editor pre-fills with. Mirrors the API DTO
/// <c>StepTestContextVariable</c> but lives in the engine so the API can stay free
/// of engine internals like <see cref="WorkflowNode"/> traversal.
/// </summary>
public record StepTestContextEntry(string Key, string Origin, string Source, string? Value);

/// <summary>
/// Returned from <see cref="IStepTestContextProvider.GetContextAsync"/> — describes the
/// concrete execution behind the variable dump (so the UI can show its run and outcome) plus
/// the variables themselves. <c>ExecutionId</c> is
/// null when no historical run was found and we fell back to a schema-only suggestion list
/// derived from the static graph.
/// </summary>
public record StepTestContext(
    Guid? ExecutionId,
    DateTime? ExecutedAt,
    string? Status,
    IReadOnlyList<StepTestContextEntry> Variables);

public interface IStepTestContextProvider
{
    /// <summary>
    /// Builds the upstream variable suggestions for the step-test "with last run context"
    /// mode. When <paramref name="executionId"/> is null, the latest non-debug execution of
    /// the workflow is used. Returns a context with empty variables when no run exists yet.
    /// </summary>
    Task<StepTestContext> GetContextAsync(Guid workflowId, string stepId, Guid? executionId, CancellationToken ct);

    /// <summary>List recent executions for the workflow's "Pick a run" dropdown.</summary>
    Task<IReadOnlyList<StepTestContextRunInfoEntry>> ListRunsAsync(Guid workflowId, string stepId, int limit, CancellationToken ct);
}

public record StepTestContextRunInfoEntry(
    Guid ExecutionId,
    DateTime StartedAt,
    string Status,
    string? TriggeredBy,
    bool StepRan);

public sealed class StepTestContextProvider : IStepTestContextProvider
{
    private readonly NodePilotDbContext _db;
    private readonly IGlobalVariableStore _globals;

    public StepTestContextProvider(NodePilotDbContext db, IGlobalVariableStore globals)
    {
        _db = db;
        _globals = globals;
    }

    public async Task<IReadOnlyList<StepTestContextRunInfoEntry>> ListRunsAsync(
        Guid workflowId, string stepId, int limit, CancellationToken ct)
    {
        if (limit <= 0) limit = 10;
        if (limit > 50) limit = 50;

        // Take a few extra so we can backfill after filtering — debug runs often outnumber
        // useful ones and we want at least `limit` real candidates. The 4× headroom is
        // arbitrary but keeps a single round-trip to the DB cheap.
        var raw = await _db.WorkflowExecutions.AsNoTracking()
            .Where(e => e.WorkflowId == workflowId && e.CompletedAt != null)
            .OrderByDescending(e => e.StartedAt)
            .Take(limit * 4)
            .Select(e => new { e.Id, e.StartedAt, e.Status, e.TriggeredBy })
            .ToListAsync(ct);

        if (raw.Count == 0) return Array.Empty<StepTestContextRunInfoEntry>();

        var ids = raw.Select(r => r.Id).ToList();
        var stepRanLookup = await _db.StepExecutions.AsNoTracking()
            .Where(s => ids.Contains(s.WorkflowExecutionId) && s.StepId == stepId)
            .Select(s => s.WorkflowExecutionId)
            .ToListAsync(ct);
        var stepRanSet = new HashSet<Guid>(stepRanLookup);

        return raw
            .Select(r => new StepTestContextRunInfoEntry(
                r.Id, r.StartedAt, r.Status.ToString(), r.TriggeredBy, stepRanSet.Contains(r.Id)))
            .Take(limit)
            .ToList();
    }

    public async Task<StepTestContext> GetContextAsync(Guid workflowId, string stepId, Guid? executionId, CancellationToken ct)
    {
        var workflow = await _db.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workflowId, ct);
        if (workflow is null)
            return new StepTestContext(null, null, null, Array.Empty<StepTestContextEntry>());

        if (!WorkflowDefinitionDocument.TryParse(workflow.DefinitionJson, out var definition) || definition is null)
            return new StepTestContext(null, null, null, Array.Empty<StepTestContextEntry>());

        // Disabled edges still propagate context here: the user might be testing exactly
        // that "what if I re-enable this edge" scenario, so include their sources too.
        var ancestors = definition.FindAncestorNodeIds(stepId, includeDisabledEdges: true);

        // Pick the source execution. When the caller passes a specific id, honour it (lets
        // them pin to a known-good run for repeatable testing). Otherwise grab the most
        // recent terminal run of the workflow — null is fine, we then return a schema-only
        // dump derived from the static graph.
        var candidate = executionId is { } eid
            ? await _db.WorkflowExecutions.AsNoTracking().FirstOrDefaultAsync(e => e.Id == eid && e.WorkflowId == workflowId, ct)
            : await _db.WorkflowExecutions.AsNoTracking()
                .Where(e => e.WorkflowId == workflowId && e.CompletedAt != null)
                .OrderByDescending(e => e.StartedAt)
                .FirstOrDefaultAsync(ct);

        var globals = await _globals.GetAllResolvedAsync(ct);
        var entries = new List<StepTestContextEntry>();

        // globals.* — these are reachable from every step, regardless of upstream wiring.
        // IsSecret globals are masked to "***" before they leave the API, matching the
        // /api/global-variables projection (GlobalVariablesController.Project) so the
        // step-test-context endpoint can't be used as a back-door to exfiltrate secret
        // values that the dedicated globals endpoint already redacts. The engine path
        // (StepTester.TestStepAsync) still uses the plaintext values to actually run
        // the step — only the context-preview surface that the UI displays is masked.
        var globalMeta = await _globals.GetAllAsync(ct);
        var secretNames = new HashSet<string>(
            globalMeta.Where(g => g.IsSecret).Select(g => g.Name),
            StringComparer.Ordinal);
        foreach (var (k, v) in globals.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var display = secretNames.Contains(k) ? "***" : v;
            entries.Add(new StepTestContextEntry($"globals.{k}", "globals", "global", display));
        }

        if (candidate is null)
        {
            // No execution available -> dump just the schema (handle names + null values),
            // computed from the static graph. The user still gets autocomplete-style guidance.
            foreach (var ancestorId in ancestors)
            {
                var node = definition.FindNode(ancestorId);
                if (node is null) continue;
                var handle = definition.OutputNameByStepId.TryGetValue(ancestorId, out var alias) ? alias : ancestorId;
                entries.Add(new StepTestContextEntry($"{handle}.output", ancestorId, "output", null));
                entries.Add(new StepTestContextEntry($"{handle}.error", ancestorId, "error", null));
                entries.Add(new StepTestContextEntry($"{handle}.success", ancestorId, "success", null));
            }
            return new StepTestContext(null, null, null, entries);
        }

        var stepRows = await _db.StepExecutions.AsNoTracking()
            .Where(s => s.WorkflowExecutionId == candidate.Id && ancestors.Contains(s.StepId))
            .Select(s => new { s.StepId, s.Output, s.ErrorOutput, s.Status, s.OutputParametersJson })
            .ToListAsync(ct);

        var rowByStepId = stepRows.ToDictionary(r => r.StepId, StringComparer.Ordinal);

        foreach (var ancestorId in ancestors)
        {
            var handle = definition.OutputNameByStepId.TryGetValue(ancestorId, out var alias) ? alias : ancestorId;
            if (!rowByStepId.TryGetValue(ancestorId, out var row))
            {
                // Step never ran in this execution (skipped, or graph branch wasn't taken).
                // Emit schema-only entries so the user can still mock them by hand.
                entries.Add(new StepTestContextEntry($"{handle}.output", ancestorId, "output", null));
                entries.Add(new StepTestContextEntry($"{handle}.error", ancestorId, "error", null));
                entries.Add(new StepTestContextEntry($"{handle}.success", ancestorId, "success", null));
                continue;
            }

            entries.Add(new StepTestContextEntry($"{handle}.output", ancestorId, "output", row.Output));
            entries.Add(new StepTestContextEntry($"{handle}.error", ancestorId, "error", row.ErrorOutput));
            entries.Add(new StepTestContextEntry($"{handle}.success", ancestorId, "success",
                row.Status == ExecutionStatus.Succeeded ? "true" : "false"));

            if (string.IsNullOrEmpty(row.OutputParametersJson)) continue;
            try
            {
                using var doc = JsonDocument.Parse(row.OutputParametersJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    var v = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString()
                        : prop.Value.GetRawText();
                    entries.Add(new StepTestContextEntry(
                        $"{handle}.param.{prop.Name}", ancestorId, "param", v));
                }
            }
            catch (JsonException)
            {
                // Corrupt OutputParametersJson — we don't want to fail the whole context
                // build over one bad row. Emit a marker entry so the user can spot it in
                // the UI and ignore the rest.
                entries.Add(new StepTestContextEntry(
                    $"{handle}.param.<invalid>", ancestorId, "param", null));
            }
        }

        return new StepTestContext(candidate.Id, candidate.StartedAt, candidate.Status.ToString(), entries);
    }

}
