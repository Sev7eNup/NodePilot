using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NodePilot.Api.Audit;
using NodePilot.Core.Audit;
using NodePilot.Api.Dtos;
using NodePilot.Api.Telemetry;
using NodePilot.Core.Enums;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Data.Availability;
using NodePilot.Core.Telemetry;
using NodePilot.Core.Validation;
using NodePilot.Core.Clients;

namespace NodePilot.Api.Controllers;

/// <summary>
/// Core workflow CRUD + lifecycle (Enable/Disable/Duplicate). Edit-lock + version-history
/// endpoints live on <see cref="WorkflowEditingController"/>; export/import on
/// <see cref="WorkflowImportExportController"/>. All three controllers share the
/// <c>api/workflows</c> route prefix and the shared helpers in
/// <see cref="WorkflowsControllerBase"/>.
/// </summary>
[ApiController]
[Route("api/workflows")]
[Authorize]
public class WorkflowsController : WorkflowsControllerBase
{
    private readonly NodePilot.Api.Services.IWorkflowContractDeriver _contractDeriver;
    private readonly NodePilot.Api.Services.WorkflowVersionDefinitionProtector _versionDefinitions;
    private readonly IWorkflowConcurrencyGate _concurrency;
    private readonly NodePilot.Api.Services.WorkflowDefinitionFactsCache _definitionFacts;

    public WorkflowsController(
        NodePilotDbContext db,
        ILogger<WorkflowsController> logger,
        IAuditWriter audit,
        IResourceAuthorizationService authz,
        NodePilot.Api.Services.IWorkflowContractDeriver contractDeriver,
        NodePilot.Api.Services.WorkflowVersionDefinitionProtector versionDefinitions,
        IWorkflowConcurrencyGate concurrency,
        NodePilot.Api.Services.WorkflowDefinitionFactsCache definitionFacts)
        : base(db, logger, audit, authz)
    {
        _contractDeriver = contractDeriver;
        _versionDefinitions = versionDefinitions;
        _concurrency = concurrency;
        _definitionFacts = definitionFacts;
    }

    /// <summary>
    /// Returns the calling-contract for a workflow — declared inputs from
    /// <c>manualTrigger.parameters</c> + downstream-available outputs from
    /// <c>returnData.data</c> keys + engine-injected system outputs.
    ///
    /// <para>Viewer role may read declarations. Literal defaults are masked unless the
    /// caller may edit this workflow, matching the workflow-definition read policy.</para>
    /// </summary>
    [HttpGet("{id:guid}/contract")]
    public async Task<ActionResult<WorkflowContractResponse>> GetContract(Guid id, CancellationToken ct)
    {
        var workflow = await _db.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
        if (workflow is null) return NotFound();
        if (await RequireWorkflowAccessAsync(workflow, ResourceOp.Read, ct) is { } denied) return denied;
        return Ok(await ScopedContractAsync(workflow, ct));
    }

    /// <summary>
    /// Same as <see cref="GetContract"/> but looks up by <c>Name</c> — exact-case wins,
    /// otherwise case-insensitive; ambiguous names (only possible because Workflow.Name
    /// has no unique index) return 409 instead of silently picking one. Mirrors the
    /// engine's resolution in <c>StartWorkflowActivity</c>/<c>ForEachActivity</c> so the UI
    /// never shows a contract for a workflow the runtime won't actually find.
    /// </summary>
    [HttpGet("by-name/{name}/contract")]
    public async Task<ActionResult<WorkflowContractResponse>> GetContractByName(string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) return NotFound();
        var accessible = await _authz.GetAccessibleFolderIdsAsync(User, ct);
        var query = _db.Workflows.AsNoTracking().ScopeToAccessibleFolders(accessible);
        if (query is null) return NotFound();
        var result = await WorkflowNameResolver.ResolveByNameAsync(query, name, ct);
        if (result.Outcome == WorkflowNameResolver.Outcome.Ambiguous)
            return Conflict(new { message = $"Multiple workflows named '{name.Trim()}' — disambiguate with the GUID." });
        if (result.Workflow is not { } workflow) return NotFound();
        if (await RequireWorkflowAccessAsync(workflow, ResourceOp.Read, ct) is { } denied) return denied;
        return Ok(await ScopedContractAsync(workflow, ct));
    }

    private async Task<WorkflowContractResponse> ScopedContractAsync(Workflow workflow, CancellationToken ct)
    {
        var contract = _contractDeriver.Derive(workflow);
        if (await _authz.CanAccessWorkflowAsync(User, workflow.FolderId, ResourceOp.Edit, ct))
            return contract;

        // Keep null distinct from a present default: callers omit unset parameters so the
        // runtime can use its original value. The mask is a display hint, not a replacement
        // persisted into the definition or sent as an execution input.
        return contract with
        {
            Inputs = contract.Inputs.Select(input => input.Default is null
                ? input
                : input with { Default = "***" }).ToList(),
        };
    }

    /// <summary>
    /// Id + name for every workflow the caller may read, ordered by name.
    ///
    /// <para>Exists because the executions page needs names for its filter dropdown and was
    /// pulling the full list to get them — paying for the execution-history window query, a
    /// permission lookup per folder and a definition-facts resolve, then using two columns. The
    /// dropdown must offer workflows that have no run on the current result page, so it cannot be
    /// served from the executions response.</para>
    /// </summary>
    [HttpGet("names")]
    public async Task<ActionResult<List<WorkflowNameItem>>> GetNames(CancellationToken ct)
    {
        var accessibleFolders = await _authz.GetAccessibleFolderIdsAsync(User, ct);
        var query = _db.Workflows.AsNoTracking().ScopeToAccessibleFolders(accessibleFolders);
        if (query is null) return Ok(new List<WorkflowNameItem>());

        return Ok(await query
            .OrderBy(w => w.Name)
            .Select(w => new WorkflowNameItem(w.Id, w.Name))
            .ToListAsync(ct));
    }

    [HttpGet("paged")]
    public async Task<ActionResult<PagedResponse<WorkflowListItemResponse>>> GetPaged(
        CancellationToken ct = default, [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        [FromQuery] Guid? folderId = null, [FromQuery] string? search = null,
        [FromQuery] string sortBy = "updated", [FromQuery] string sortDir = "desc",
        [FromQuery] Guid[]? ids = null)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        if (ids is { Length: > 10 }) return BadRequest("At most 10 workflow IDs may be requested.");
        var accessible = await _authz.GetAccessibleFolderIdsAsync(User, ct);
        var query = _db.Workflows.AsNoTracking().ScopeToAccessibleFolders(accessible);
        if (query is null)
            return Ok(new PagedResponse<WorkflowListItemResponse>([], page, pageSize, 0, 0));
        if (folderId.HasValue) query = query.Where(w => w.FolderId == folderId.Value);
        if (ids is { Length: > 0 }) query = query.Where(w => ids.Contains(w.Id));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(w => w.Name.ToLower().Contains(term)
                || (w.Description != null && w.Description.ToLower().Contains(term)));
        }
        using var budget = DatabaseCommandBudget.Apply(_db, 15);
        var total = await query.LongCountAsync(ct);
        var ordered = NodePilot.Api.Services.WorkflowListOrdering.Apply(_db, query, sortBy, sortDir == "asc");
        var skip = (int)Math.Min((long)(page - 1) * pageSize, int.MaxValue);
        var rows = await ReadListAsync(ordered.Skip(skip).Take(pageSize), ct);
        return Ok(new PagedResponse<WorkflowListItemResponse>(rows, page, pageSize, total,
            total == 0 ? 0 : (int)Math.Ceiling(total / (double)pageSize)));
    }

    [HttpGet]
    public async Task<ActionResult<List<WorkflowListItemResponse>>> GetAll(CancellationToken ct)
    {
        // Existing CLI/MCP clients consume this bounded array contract. Interactive lists use
        // /paged so older rows stay reachable without loading the full catalogue into memory.
        const int HardLimitWorkflows = 500;

        // RBAC list-filter: collapse to "every workflow whose folder I can read". Global
        // Admin gets the unrestricted set and skips the IN-clause.
        var accessibleFolders = await _authz.GetAccessibleFolderIdsAsync(User, ct);
        var query = _db.Workflows.AsNoTracking().ScopeToAccessibleFolders(accessibleFolders);
        if (query is null)
            return Ok(new List<WorkflowListItemResponse>());
        return Ok(await ReadListAsync(query.OrderByDescending(w => w.UpdatedAt).ThenBy(w => w.Id)
            .Take(HardLimitWorkflows), ct));
    }

    private async Task<List<WorkflowListItemResponse>> ReadListAsync(IQueryable<Workflow> query, CancellationToken ct)
    {
        const int StatsWindow = 20;
        // Column projection, deliberately without DefinitionJson: it is unbounded text including
        // every inline script, and no surface that reads this list renders it. What the list did
        // need from it — whether starting the workflow asks for input — comes from the
        // revision-keyed facts cache below instead.
        var workflows = await query
            .Select(w => new WorkflowListRow(
                w.Id, w.Name, w.Description, w.Version, w.IsEnabled, w.CreatedAt, w.UpdatedAt,
                w.CreatedBy, w.UpdatedBy, w.ActivityCount, w.TriggerTypesJson,
                w.MaxConcurrentExecutions, w.CheckedOutByUserId, w.CheckedOutAt, w.FolderId))
            .ToListAsync(ct);

        var wfIds = workflows.Select(w => w.Id).ToList();
        List<WorkflowExecutionListRow> executionWindow;
        if (wfIds.Count == 0)
        {
            executionWindow = [];
        }
        else
        {
            // Replaces an O(M^2) correlated subquery with a ROW_NUMBER window function.
            // Old shape:
            //
            //   SELECT … FROM WorkflowExecutions e
            //   WHERE e.WorkflowId IN (…)
            //     AND (SELECT COUNT(*) FROM WorkflowExecutions
            //          WHERE WorkflowId = e.WorkflowId AND StartedAt > e.StartedAt) < 20
            //
            // …grew quadratically with the executions table (45k rows in the user's setup
            // -> ~14 s response time). The window function does a single ranked scan,
            // emitting only the top-20 per workflow.
            //
            // Window functions are supported by SQL Server ≥ 2012 and PostgreSQL ≥ 8.4 —
            // both supported App-DB-Provider. Status is mapped to a string column
            // (HasConversion<string>()), so the raw query returns it as string and we
            // re-parse to the enum after fetching.
            // Identifiers are double-quoted so PostgreSQL preserves the PascalCase table/column
            // names emitted by EF (unquoted PG identifiers fold to lowercase, which would point
            // at a non-existent `workflowexecutions` relation). SQL Server also accepts
            // double-quoted identifiers (as long as QUOTED_IDENTIFIER is ON, which is the default).
            var idPlaceholders = string.Join(",", wfIds.Select((_, i) => $"{{{i + 1}}}"));
            var sql = $@"
                SELECT ""Id"", ""WorkflowId"", ""Status"", ""StartedAt"", ""CompletedAt""
                FROM (
                    SELECT ""Id"", ""WorkflowId"", ""Status"", ""StartedAt"", ""CompletedAt"",
                           ROW_NUMBER() OVER (PARTITION BY ""WorkflowId"" ORDER BY ""StartedAt"" DESC, ""Id"" DESC) AS rn
                    FROM ""WorkflowExecutions""
                    WHERE ""WorkflowId"" IN ({idPlaceholders})
                ) AS ranked
                WHERE rn <= {{0}}";
            var sqlParams = new object[] { StatsWindow }.Concat(wfIds.Cast<object>()).ToArray();

            // Bounded well below the 120 s context default (Database:CommandTimeoutSeconds).
            //
            // This is an interactive list; nobody is helped by waiting two minutes for it. Worse,
            // EF's retrying execution strategy treats a timeout as transient and retries it, so
            // the context default turns one slow query into up to six full timeouts back to back
            // — in the field that produced a page that spun for minutes and then claimed there
            // were no workflows. Failing in seconds and saying so is strictly more useful.
            //
            // The query itself is cheap: measured at 85 ms of CPU and 2,585 logical reads. When it
            // exceeds this budget the cause is contention on the database, not the statement, and
            // waiting longer does not fix contention.
            const int InteractiveReadTimeoutSeconds = 15;
            List<WorkflowExecutionListRowRaw> raw;
            using (DatabaseCommandBudget.Apply(_db, InteractiveReadTimeoutSeconds))
            {
                raw = await _db.Database
                    .SqlQueryRaw<WorkflowExecutionListRowRaw>(sql, sqlParams)
                    .ToListAsync(ct);
            }

            executionWindow = raw
                .Select(r => new WorkflowExecutionListRow(
                    r.Id, r.WorkflowId, ParseStatus(r.Status),
                    DateTime.SpecifyKind(r.StartedAt, DateTimeKind.Utc),
                    r.CompletedAt.HasValue ? DateTime.SpecifyKind(r.CompletedAt.Value, DateTimeKind.Utc) : null))
                .ToList();
        }

        var execsByWf = executionWindow
            .GroupBy(e => e.WorkflowId)
            .ToDictionary(g => g.Key, g => g
                .OrderByDescending(e => e.StartedAt)
                .ThenByDescending(e => e.Id)
                .Take(StatsWindow)
                .ToList());

        // Resolve all distinct lock-owner ids in a single query — O(1) DB roundtrip
        // regardless of workflow count.
        var lockOwnerIds = workflows
            .Where(w => w.CheckedOutByUserId.HasValue)
            .Select(w => w.CheckedOutByUserId!.Value)
            .Distinct()
            .ToList();
        var lockOwnerNames = lockOwnerIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.Users.AsNoTracking()
                .Where(u => lockOwnerIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.Username, ct);

        // RBAC: pre-resolve capabilities + paths for every distinct folder appearing in
        // the result set. The per-request cache in ResourceAuthorizationService ensures
        // each folder is walked at most once. Resolving up front keeps the per-row Select()
        // purely synchronous.
        var distinctFolderIds = workflows.Select(w => w.FolderId).Distinct().ToList();
        var folderCaps = new Dictionary<Guid, ResourceCapabilities>();
        foreach (var fid in distinctFolderIds)
            folderCaps[fid] = await _authz.GetWorkflowCapabilitiesAsync(User, fid, ct);
        var pathLookup = await _db.SharedWorkflowFolders.AsNoTracking()
            .Where(f => distinctFolderIds.Contains(f.Id))
            .Select(f => new { f.Id, f.Path })
            .ToDictionaryAsync(x => x.Id, x => x.Path, ct);

        // Whether starting a workflow prompts for parameters. Cached against UpdatedAt, so the
        // steady state reads no definitions at all.
        var facts = await _definitionFacts.ResolveAsync(
            workflows.Select(w => (w.Id, w.UpdatedAt)).ToList(),
            async (ids, token) => await _db.Workflows.AsNoTracking()
                .Where(w => ids.Contains(w.Id))
                .Select(w => new NodePilot.Api.Services.WorkflowDefinitionRow(w.Id, w.UpdatedAt, w.DefinitionJson))
                .ToListAsync(token),
            ct);

        var responses = workflows.Select(w =>
        {
            var activityCount = w.ActivityCount;
            List<string> triggerTypes;
            try { triggerTypes = w.TriggerTypesJson is null ? [] : JsonSerializer.Deserialize<List<string>>(w.TriggerTypesJson) ?? []; }
            catch { triggerTypes = []; }
            execsByWf.TryGetValue(w.Id, out var wfExecs);
            wfExecs ??= new();

            var latest = wfExecs.FirstOrDefault();
            LastExecutionInfo? lastInfo = latest is null ? null : new LastExecutionInfo(
                latest.Id,
                latest.Status.ToString(),
                latest.StartedAt,
                latest.CompletedAt,
                latest.CompletedAt.HasValue
                    ? (long?)(latest.CompletedAt.Value - latest.StartedAt).TotalMilliseconds
                    : null);

            var window = wfExecs.Take(StatsWindow).ToList();
            var terminal = window
                .Where(e => e.Status == ExecutionStatus.Succeeded
                         || e.Status == ExecutionStatus.Failed
                         || e.Status == ExecutionStatus.Cancelled)
                .ToList();
            int successCount = terminal.Count(e => e.Status == ExecutionStatus.Succeeded);
            int totalCount = terminal.Count;

            var succWithDuration = terminal
                .Where(e => e.Status == ExecutionStatus.Succeeded && e.CompletedAt.HasValue)
                .Select(e => (e.CompletedAt!.Value - e.StartedAt).TotalMilliseconds)
                .ToList();
            double? avgMs = succWithDuration.Count > 0 ? succWithDuration.Average() : null;

            string? lockOwnerName = null;
            if (w.CheckedOutByUserId.HasValue)
                lockOwnerNames.TryGetValue(w.CheckedOutByUserId.Value, out lockOwnerName);

            folderCaps.TryGetValue(w.FolderId, out var caps);
            pathLookup.TryGetValue(w.FolderId, out var path);
            return new WorkflowListItemResponse(
                w.Id, w.Name, w.Description, w.Version, w.IsEnabled,
                w.CreatedAt, w.UpdatedAt, w.CreatedBy, w.UpdatedBy)
            {
                ActivityCount = activityCount,
                TriggerTypes = triggerTypes,
                LastExecution = lastInfo,
                SuccessCount = successCount,
                TotalCount = totalCount,
                AvgDurationMs = avgMs,
                HasManualTriggerParameters = facts[w.Id].HasManualTriggerParameters,
                MaxConcurrentExecutions = w.MaxConcurrentExecutions,
                CheckedOutByUserId = w.CheckedOutByUserId,
                CheckedOutByUserName = lockOwnerName,
                CheckedOutAt = w.CheckedOutAt,
                FolderId = w.FolderId,
                FolderPath = path,
                // Default-deny mirrors ToScopedResponse: a missing capability set must not ship
                // permissive flags.
                Capabilities = caps is null
                    ? new WorkflowCapabilities(false, false, false, false, false)
                    : new WorkflowCapabilities(caps.CanRead, caps.CanRun, caps.CanEdit, caps.CanDelete, caps.CanAdmin),
            };
        }).ToList();

        return responses;
    }

    /// <summary>The columns <see cref="GetAll"/> reads. Notably not DefinitionJson.</summary>
    private sealed record WorkflowListRow(
        Guid Id, string Name, string? Description, int Version, bool IsEnabled,
        DateTime CreatedAt, DateTime UpdatedAt, string? CreatedBy, string? UpdatedBy,
        int ActivityCount, string? TriggerTypesJson, int? MaxConcurrentExecutions,
        Guid? CheckedOutByUserId, DateTime? CheckedOutAt, Guid FolderId);

    private sealed record WorkflowExecutionListRow(
        Guid Id,
        Guid WorkflowId,
        ExecutionStatus Status,
        DateTime StartedAt,
        DateTime? CompletedAt);

    /// <summary>
    /// Raw projection used for the ROW_NUMBER raw-SQL query. Status is read as a string
    /// because EF's HasConversion mapping does not apply to <c>SqlQueryRaw&lt;T&gt;</c>
    /// result types. Status is re-parsed via <see cref="ParseStatus"/> and stored UTC
    /// timestamps are tagged explicitly, preserving the JSON 'Z' suffix on SQL Server.
    /// </summary>
    private sealed record WorkflowExecutionListRowRaw(
        Guid Id,
        Guid WorkflowId,
        string Status,
        DateTime StartedAt,
        DateTime? CompletedAt);

    private static ExecutionStatus ParseStatus(string value) => value switch
    {
        "Pending" => ExecutionStatus.Pending,
        "Running" => ExecutionStatus.Running,
        "Succeeded" => ExecutionStatus.Succeeded,
        "Failed" => ExecutionStatus.Failed,
        "Cancelled" => ExecutionStatus.Cancelled,
        "Paused" => ExecutionStatus.Paused,
        "Skipped" => ExecutionStatus.Skipped,
        _ => Enum.TryParse<ExecutionStatus>(value, ignoreCase: true, out var parsed)
            ? parsed
            : ExecutionStatus.Pending,
    };

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<WorkflowResponse>> GetById(Guid id, CancellationToken ct)
    {
        var w = await _db.Workflows.FindAsync([id], ct);
        if (w is null) return NotFound();
        if (await RequireWorkflowAccessAsync(w, ResourceOp.Read, ct) is { } denied) return denied;

        var lockOwnerName = await ResolveLockOwnerNameAsync(w, ct);
        return Ok(await ToScopedResponseAsync(w, lockOwnerName, ct));
    }

    /// <summary>
    /// Lookup a workflow by its name — exact-case wins, otherwise case-insensitive;
    /// ambiguous names return 409. Used by the designer's sub-workflow inline preview
    /// when a startWorkflow node references a child by name rather than GUID.
    /// </summary>
    [HttpGet("by-name/{name}")]
    public async Task<ActionResult<WorkflowResponse>> GetByName(string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) return NotFound();
        var accessible = await _authz.GetAccessibleFolderIdsAsync(User, ct);
        var query = _db.Workflows.AsNoTracking().ScopeToAccessibleFolders(accessible);
        if (query is null) return NotFound();
        var result = await WorkflowNameResolver.ResolveByNameAsync(query, name, ct);
        if (result.Outcome == WorkflowNameResolver.Outcome.Ambiguous)
            return Conflict(new { message = $"Multiple workflows named '{name.Trim()}' — disambiguate with the GUID." });
        if (result.Workflow is not { } w) return NotFound();
        if (await RequireWorkflowAccessAsync(w, ResourceOp.Read, ct) is { } denied) return denied;

        var lockOwnerName = await ResolveLockOwnerNameAsync(w, ct);
        return Ok(await ToScopedResponseAsync(w, lockOwnerName, ct));
    }

    [HttpPost]
    [Authorize(Roles = "Admin,Operator")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBodyBytes, ValueLengthLimit = (int)MaxRequestBodyBytes)]
    public async Task<ActionResult<WorkflowResponse>> Create(CreateWorkflowRequest request, CancellationToken ct)
    {
        if (ValidateDefinitionJson(request.DefinitionJson) is { } sizeError) return sizeError;
        LintAndLogWarnings(request.DefinitionJson);

        // RBAC Stufe A — pin the target folder and verify Edit on it before persisting.
        // Without this check a global Operator with no FolderEditor grant on Root would
        // still be able to drop a workflow into Root just by hitting POST /api/workflows.
        var folderId = request.FolderId ?? SharedWorkflowFolder.RootFolderId;
        if (await RequireFolderAccessAsync(folderId, ResourceOp.Edit, ct) is { } folderDenied)
            return folderDenied;
        if (request.FolderId is not null
            && !await _db.SharedWorkflowFolders.AsNoTracking().AnyAsync(f => f.Id == folderId, ct))
        {
            return BadRequest(new { message = "folderId does not exist" });
        }
        // A freshly created workflow has nothing to fire on yet, so we treat it as a draft:
        // disabled and already locked-by-creator. The editor opens straight in edit mode
        // (no extra POST /lock roundtrip, no race where the user briefly sees a read-only
        // canvas before the auto-lock effect runs). User publishes when ready.
        var creatorId = this.GetCurrentUserId();
        var creatorUsername = this.GetCurrentUsername();
        var now = DateTime.UtcNow;
        var workflow = new Workflow
        {
            Id = Guid.NewGuid(),
            Name = request.Name,
            Description = request.Description,
            DefinitionJson = request.DefinitionJson,
            FolderId = folderId,
            IsEnabled = false,
            CheckedOutByUserId = creatorId,
            CheckedOutAt = creatorId is null ? null : now,
            CreatedBy = creatorUsername
        };
        PopulateComputedColumns(workflow);

        _db.Workflows.Add(workflow);
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(AuditActions.WorkflowCreated, "Workflow", workflow.Id,
            AuditDetails.Json(("name", workflow.Name), ("folderId", folderId.ToString())), ct);

        ApiMetrics.WorkflowOperations.Add(1,
            new(TelemetryConstants.Attributes.WorkflowOperation, "create"),
            new("result", "success"));

        return CreatedAtAction(nameof(GetById), new { id = workflow.Id },
            await ToScopedResponseAsync(workflow, creatorId is null ? null : creatorUsername, ct));
    }

    [HttpPut("{id:guid}")]
    [Authorize(Roles = "Admin,Operator")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBodyBytes, ValueLengthLimit = (int)MaxRequestBodyBytes)]
    public async Task<IActionResult> Update(Guid id, UpdateWorkflowRequest request, CancellationToken ct)
    {
        var workflow = await _db.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
        if (workflow is null) return NotFound();
        if (await RequireWorkflowAccessAsync(workflow, ResourceOp.Edit, ct) is { } denied) return denied;

        if (await EnsureWriteLockAsync(workflow, ct) is { } locked) return locked;
        // The guarded update below also matches on workflow.Version, so this check is atomic.
        if (request.ExpectedVersion != workflow.Version) return await WorkflowMutationConflictAsync(id, ct);
        var lockOwnerId = this.GetCurrentUserId();

        var sizeError = ValidateDefinitionJson(request.DefinitionJson);
        if (sizeError is not null) return sizeError;
        LintAndLogWarnings(request.DefinitionJson);

        // Snapshot the pre-update state and mutate as one transaction. The guarded update
        // includes both the edit-lock owner and observed version, closing the load/check/write
        // race without relying on the EF change tracker.
        var updatedAt = DateTime.UtcNow;
        var updatedBy = this.GetCurrentUsername();
        var computed = new Workflow { DefinitionJson = request.DefinitionJson };
        PopulateComputedColumns(computed);

        int affected;
        try
        {
            var strategy = _db.Database.CreateExecutionStrategy();
            affected = await strategy.ExecuteAsync(async () =>
            {
                _db.ChangeTracker.Clear(); // retry-safe: drop any snapshot added by a prior attempt
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                _db.WorkflowVersions.Add(new WorkflowVersion
                {
                    Id = Guid.NewGuid(),
                    WorkflowId = workflow.Id,
                    Version = workflow.Version,
                    Name = workflow.Name,
                    Description = workflow.Description,
                    DefinitionJson = _versionDefinitions.Protect(workflow.DefinitionJson),
                    CreatedAt = updatedAt,
                    CreatedBy = workflow.CreatedBy ?? updatedBy,
                });
                await _db.SaveChangesAsync(ct);

                var rows = await _db.Workflows
                    .Where(w => w.Id == id
                                && w.CheckedOutByUserId == lockOwnerId
                                && w.CheckedOutAt == workflow.CheckedOutAt
                                && w.FolderId == workflow.FolderId
                                && w.Version == workflow.Version)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(w => w.Name, request.Name)
                        .SetProperty(w => w.Description, request.Description)
                        .SetProperty(w => w.DefinitionJson, request.DefinitionJson)
                        .SetProperty(w => w.PublishedByUserId, workflow.DefinitionJson == request.DefinitionJson ? workflow.PublishedByUserId : lockOwnerId)
                        .SetProperty(w => w.Version, workflow.Version + 1)
                        .SetProperty(w => w.UpdatedAt, updatedAt)
                        .SetProperty(w => w.UpdatedBy, updatedBy)
                        .SetProperty(w => w.TriggerTypesJson, computed.TriggerTypesJson)
                        .SetProperty(w => w.ActivityCount, computed.ActivityCount), ct);

                if (rows == 0)
                {
                    await tx.RollbackAsync(ct);
                    return 0;
                }

                await tx.CommitAsync(ct);
                return rows;
            });
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            _db.ChangeTracker.Clear();
            // Snapshot already captured by a concurrent request. Do not write over it; force
            // the editor to reload so the user sees the current version.
            return Conflict(new
            {
                code = "workflow_version_conflict",
                message = "Workflow was updated concurrently. Reload the workflow and retry your change.",
                currentVersion = await _db.Workflows.AsNoTracking()
                    .Where(w => w.Id == id)
                    .Select(w => w.Version)
                    .FirstOrDefaultAsync(ct),
            });
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }

        if (affected == 0)
        {
            return await WorkflowMutationConflictAsync(id, ct);
        }

        await _audit.LogAsync(AuditActions.WorkflowUpdated, "Workflow", workflow.Id,
            AuditDetails.Json(("version", (workflow.Version + 1).ToString()), ("name", request.Name)), ct);

        ApiMetrics.WorkflowOperations.Add(1,
            new(TelemetryConstants.Attributes.WorkflowOperation, "update"),
            new("result", "success"));

        return NoContent();
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var workflow = await _db.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
        if (workflow is null) return NotFound();
        if (await RequireWorkflowAccessAsync(workflow, ResourceOp.Edit, ct) is { } denied) return denied;

        // M-3 (security audit 2026-05-15): atomic guarded delete. A row is removed only when
        // nobody holds the lock OR the caller is the lock owner — the WHERE guard closes the
        // load to EnsureWriteLockAsync to SaveChanges TOCTOU window where a foreign lock could be
        // acquired between the in-memory check and the write. Child rows (executions, versions,
        // stats) cascade at the DB level, exactly as the previous Remove()+SaveChanges did.
        // A workflow with active executions is kept: the cascade would delete their rows while
        // the work runs on, and nothing could cancel it afterwards.
        var meId = this.GetCurrentUserId();
        var deleted = await _db.Workflows
            .Where(w => w.Id == id
                        && w.FolderId == workflow.FolderId
                        && w.CheckedOutByUserId == workflow.CheckedOutByUserId
                        && w.CheckedOutAt == workflow.CheckedOutAt
                        && (w.CheckedOutByUserId == null || w.CheckedOutByUserId == meId)
                        && !_db.WorkflowExecutions.Any(e => e.WorkflowId == w.Id
                            && (e.Status == ExecutionStatus.Pending
                                || e.Status == ExecutionStatus.Running
                                || e.Status == ExecutionStatus.Paused)))
            .ExecuteDeleteAsync(ct);

        if (deleted == 0)
        {
            // It vanished, a foreign lock was taken between the read and the delete, or it has
            // active executions.
            var current = await _db.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
            if (current is null) return NotFound();
            if (await RequireWorkflowAccessAsync(current, ResourceOp.Edit, ct) is { } deniedNow) return deniedNow;
            var active = await _db.WorkflowExecutions.CountAsync(e => e.WorkflowId == id
                && (e.Status == ExecutionStatus.Pending
                    || e.Status == ExecutionStatus.Running
                    || e.Status == ExecutionStatus.Paused), ct);
            if (active > 0)
            {
                return Conflict(new
                {
                    code = "workflow_has_active_executions",
                    message = $"The workflow has {active} active execution(s). Disable it, cancel them and delete it once they have ended.",
                    activeExecutions = active,
                });
            }
            if (await EnsureWriteLockAsync(current, ct) is { } locked) return locked;
            return NotFound();
        }

        await _audit.LogAsync(AuditActions.WorkflowDeleted, "Workflow", id,
            AuditDetails.Json(("name", workflow.Name)), ct);

        ApiMetrics.WorkflowOperations.Add(1,
            new(TelemetryConstants.Attributes.WorkflowOperation, "delete"),
            new("result", "success"));

        return NoContent();
    }

    /// <summary>
    /// Enables a workflow — flipping <c>IsEnabled=true</c>. Trigger Orchestrator picks it
    /// up on the next 5-second sync and starts honoring the workflow's triggers.
    /// Idempotent: returning 204 whether the workflow was already enabled or just flipped.
    /// Rejects with 423 if any user (including the caller) currently has the workflow
    /// checked out for editing — Enable-while-locked is semantically nonsense (locked = disabled).
    /// <para>
    /// Establishes the runtime principal (<see cref="Workflow.PublishedByUserId"/>) when the
    /// workflow has none, so a never-published workflow can actually fire; an existing publisher
    /// is never replaced. 401 if the caller has no user id and the column is still unset.
    /// </para>
    /// </summary>
    [HttpPost("{id:guid}/enable")]
    [Authorize(Roles = "Admin,Operator")]
    public async Task<IActionResult> Enable(Guid id, CancellationToken ct)
    {
        var workflow = await _db.Workflows.FindAsync([id], ct);
        if (workflow is null) return NotFound();
        if (await RequireWorkflowAccessAsync(workflow, ResourceOp.Edit, ct) is { } denied) return denied;
        if (workflow.CheckedOutByUserId is not null)
        {
            return await EnableLockedResultAsync(workflow, ct);
        }
        // Same activation checks as publish, applied to the stored definition.
        if (NodePilot.Api.Security.WorkflowActivationValidation.Validate(workflow.DefinitionJson) is { } activationError)
            return BadRequest(new { code = activationError.Code, message = activationError.Message });
        return await SetEnabled(workflow, true, requireUnlocked: true, ct);
    }

    /// <summary>
    /// Disables a workflow — flipping <c>IsEnabled=false</c>. External triggers stop firing
    /// within 5 s (Orchestrator sync window); in-flight executions keep running to completion.
    /// Manual <c>/execute</c> calls refuse to dispatch a disabled workflow — this is the kill
    /// switch for incident response ("stop that thing from firing again, fix it later").
    /// </summary>
    [HttpPost("{id:guid}/disable")]
    [Authorize(Roles = "Admin,Operator")]
    public async Task<IActionResult> Disable(Guid id, CancellationToken ct)
    {
        var workflow = await _db.Workflows.FindAsync([id], ct);
        if (workflow is null) return NotFound();
        if (await RequireWorkflowAccessAsync(workflow, ResourceOp.Edit, ct) is { } denied) return denied;
        return await SetEnabled(workflow, false, requireUnlocked: false, ct);
    }

    /// <summary>
    /// Sets the workflow's concurrency limit — how many of its executions may run at once
    /// across every caller. Null clears it (unlimited). Reaching the limit queues further runs
    /// instead of rejecting them.
    /// <para>
    /// Deliberately its own endpoint rather than a field on the update/publish body: those are
    /// full-replace bodies, so any client that omitted the field would silently reset the limit
    /// on its next save. Like enable/disable, this is an operational change — no edit lock, no
    /// version bump, no version-history snapshot.
    /// </para>
    /// </summary>
    [HttpPut("{id:guid}/concurrency-limit")]
    [Authorize(Roles = "Admin,Operator")]
    public async Task<IActionResult> SetConcurrencyLimit(
        Guid id, [FromBody] SetWorkflowConcurrencyLimitRequest request, CancellationToken ct)
    {
        var workflow = await _db.Workflows.FindAsync([id], ct);
        if (workflow is null) return NotFound();
        if (await RequireWorkflowAccessAsync(workflow, ResourceOp.Edit, ct) is { } denied) return denied;

        var limit = request.MaxConcurrentExecutions;
        if (WorkflowConcurrency.Validate(limit) is { } validationError)
            return BadRequest(new { code = "invalid_concurrency_limit", message = validationError });

        if (workflow.MaxConcurrentExecutions == limit)
            return NoContent(); // no-op; don't audit

        var updatedAt = DateTime.UtcNow;
        var updatedBy = this.GetCurrentUsername();
        var previous = workflow.MaxConcurrentExecutions;
        var affected = await _db.Workflows
            .Where(w => w.Id == workflow.Id && w.FolderId == workflow.FolderId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(w => w.MaxConcurrentExecutions, limit)
                .SetProperty(w => w.UpdatedAt, updatedAt)
                .SetProperty(w => w.UpdatedBy, updatedBy), ct);

        if (affected == 0) return NotFound();
        _db.ChangeTracker.Clear();

        // Tell the running gate immediately. Without this the dispatcher skips a saturated
        // workflow when claiming, so a raised limit would not be re-read until the workflow
        // went idle. Safe on any node: LeaderRequiredMiddleware refuses mutating requests on
        // followers, so this always runs in the process that owns the gate.
        _concurrency.SetLimit(workflow.Id, limit);

        await _audit.LogAsync(AuditActions.WorkflowConcurrencyLimitChanged, "Workflow", workflow.Id,
            AuditDetails.Json(("name", workflow.Name), ("previous", previous), ("limit", limit)), ct);

        return NoContent();
    }

    private async Task<IActionResult> SetEnabled(Workflow workflow, bool enabled, bool requireUnlocked, CancellationToken ct)
    {
        if (workflow.IsEnabled == enabled)
            return NoContent(); // already in desired state; don't audit a no-op

        // A workflow going live needs a runtime principal: every automated dispatch resolves it
        // from PublishedByUserId, and a null one gets each fire cancelled as
        // "missing_effective_principal". Refuse rather than enable a workflow that can never fire.
        var actorId = this.GetCurrentUserId();
        if (enabled && workflow.PublishedByUserId is null && actorId is null)
            return Unauthorized();

        // Filled only when unset, in the same statement as the flip; an enable must never move
        // authority away from the publisher. Null on disable, so the COALESCE keeps the column.
        Guid? principalFill = enabled ? actorId : null;
        var establishedPrincipal = enabled && workflow.PublishedByUserId is null && actorId is not null;

        var updatedAt = DateTime.UtcNow;
        var updatedBy = this.GetCurrentUsername();
        var query = _db.Workflows.Where(w => w.Id == workflow.Id
                                             && w.FolderId == workflow.FolderId
                                             && w.IsEnabled != enabled);
        if (requireUnlocked)
            query = query.Where(w => w.CheckedOutByUserId == null);

        var affected = await query.ExecuteUpdateAsync(setters => setters
            .SetProperty(w => w.IsEnabled, enabled)
            .SetProperty(w => w.PublishedByUserId, w => w.PublishedByUserId ?? principalFill)
            .SetProperty(w => w.UpdatedAt, updatedAt)
            .SetProperty(w => w.UpdatedBy, updatedBy), ct);

        if (affected == 0)
        {
            var current = await _db.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workflow.Id, ct);
            if (current is null) return NotFound();
            if (await RequireWorkflowAccessAsync(current, ResourceOp.Edit, ct) is { } deniedNow) return deniedNow;
            if (current.IsEnabled == enabled) return NoContent();
            if (requireUnlocked && current.CheckedOutByUserId is not null)
                return await EnableLockedResultAsync(current, ct);

            return Conflict(new
            {
                code = "workflow_state_conflict",
                message = "Workflow state changed concurrently. Reload the workflow and retry.",
            });
        }

        _db.ChangeTracker.Clear();

        // The established flag records that this call silently assigned runtime authority.
        await _audit.LogAsync(
            enabled ? AuditActions.WorkflowEnabled : AuditActions.WorkflowDisabled,
            "Workflow", workflow.Id,
            AuditDetails.Json(
                ("name", workflow.Name),
                ("effectivePrincipalEstablished", establishedPrincipal)), ct);

        ApiMetrics.WorkflowOperations.Add(1,
            new(TelemetryConstants.Attributes.WorkflowOperation, enabled ? "enable" : "disable"),
            new("result", "success"));

        return NoContent();
    }

    private async Task<IActionResult> WorkflowMutationConflictAsync(Guid id, CancellationToken ct)
    {
        var current = await _db.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
        if (current is null) return NotFound();
        if (await RequireWorkflowAccessAsync(current, ResourceOp.Edit, ct) is { } deniedNow) return deniedNow;
        if (await EnsureWriteLockAsync(current, ct) is { } locked) return locked;

        return Conflict(new
        {
            code = "workflow_version_conflict",
            message = "Workflow was updated concurrently. Reload the workflow and retry your change.",
            currentVersion = current.Version,
        });
    }

    private async Task<IActionResult> EnableLockedResultAsync(Workflow workflow, CancellationToken ct)
    {
        var ownerName = await ResolveLockOwnerNameAsync(workflow, ct);
        return new ObjectResult(new
        {
            message = $"Cannot enable while workflow is checked out for editing (by {ownerName ?? "another user"}). Publish or check in first.",
            lockedByUserId = workflow.CheckedOutByUserId,
            lockedByUserName = ownerName,
            lockedAt = workflow.CheckedOutAt,
        }) { StatusCode = StatusCodes.Status423Locked };
    }

    /// <summary>
    /// Delegates to the shared classifier, which reads the provider's error code instead of
    /// substring-matching the message. The old text match depended on the server's message
    /// locale and would also have fired on unrelated errors containing "duplicate".
    /// </summary>
    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
        => NodePilot.Data.DbErrorClassifier.IsUniqueConstraintViolation(ex);

    [HttpPost("{id:guid}/duplicate")]
    [Authorize(Roles = "Admin,Operator")]
    public async Task<ActionResult<WorkflowResponse>> Duplicate(Guid id, CancellationToken ct)
    {
        var source = await _db.Workflows.FindAsync([id], ct);
        if (source is null) return NotFound();
        // Duplicate = read source + create new in same folder; both checks against the
        // same folder. The new workflow lands in the source's folder, so Edit on that
        // folder is the right gate.
        if (await RequireWorkflowAccessAsync(source, ResourceOp.Edit, ct) is { } denied) return denied;

        var copy = new Workflow
        {
            Id = Guid.NewGuid(),
            Name = source.Name + " (Copy)",
            Description = source.Description,
            DefinitionJson = source.DefinitionJson,
            FolderId = source.FolderId,
            Version = 1,
            // L-6 (security audit 2026-05-15): a duplicate is always born disabled, regardless
            // of the source's state. Copying IsEnabled=true would let a user clone a locked /
            // under-review workflow into an immediately-firing one, side-stepping the edit-lock.
            // The operator must explicitly Enable/Publish the copy after reviewing it.
            IsEnabled = false,
            // Copied: the limit protects whatever the workflow talks to, and the copy talks to
            // the same thing. Unlike IsEnabled it cannot make the copy do more than the source.
            MaxConcurrentExecutions = source.MaxConcurrentExecutions,
            // Runtime authority for the copy: every automated dispatch resolves its principal from
            // this column. Stamped here so the copy carries the duplicating user rather than
            // whoever later enables it.
            PublishedByUserId = this.GetCurrentUserId(),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };

        copy.CreatedBy = this.GetCurrentUsername();
        PopulateComputedColumns(copy);
        _db.Workflows.Add(copy);
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(AuditActions.WorkflowDuplicated, "Workflow", copy.Id,
            AuditDetails.Json(("sourceId", source.Id), ("name", copy.Name)), ct);

        ApiMetrics.WorkflowOperations.Add(1,
            new(TelemetryConstants.Attributes.WorkflowOperation, "duplicate"),
            new("result", "success"));

        // Build with the async-scoped helper so capabilities/folderPath are correctly
        // populated for the duplicate (default-deny otherwise — see WorkflowResponse).
        var response = await ToScopedResponseAsync(copy, lockOwnerUserName: null, ct);
        return CreatedAtAction(nameof(GetById), new { id = copy.Id }, response);
    }
}
