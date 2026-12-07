using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.SignalR;
using NodePilot.Api.Audit;
using NodePilot.Api.Hubs;
using NodePilot.Api.Security;
using NodePilot.Api.Services;
using NodePilot.Core.Audit;
using NodePilot.Api.Dtos;
using NodePilot.Core.Enums;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Data;

namespace NodePilot.Api.Controllers;

/// <summary>
/// CRUD + move endpoints for the org-level <see cref="SharedWorkflowFolder"/> tree.
/// </summary>
[ApiController]
[Route("api/shared-workflow-folders")]
[Authorize]
public class SharedWorkflowFoldersController : ControllerBase
{
    private readonly NodePilotDbContext _db;
    private readonly IAuditWriter _audit;
    private readonly IResourceAuthorizationService _authz;
    private readonly IHubContext<ExecutionHub> _hub;
    private readonly IWorkflowFolderProjection _folderProjection;
    private readonly DashboardAggregateCache? _aggregates;

    public SharedWorkflowFoldersController(
        NodePilotDbContext db,
        IAuditWriter audit,
        IResourceAuthorizationService authz,
        IHubContext<ExecutionHub> hub,
        IWorkflowFolderProjection folderProjection,
        DashboardAggregateCache? aggregates = null)
    {
        _db = db;
        _audit = audit;
        _authz = authz;
        _hub = hub;
        _folderProjection = folderProjection;
        _aggregates = aggregates;
    }

    /// <summary>
    /// Moving a folder changes the folder a workflow's RBAC is derived from. The REST surface
    /// picks that up on the next request, but two projections do not: SignalR group membership
    /// is authorized once at join, and the notifier caches workflow to folder for the live-ops
    /// filter. Both are corrected here so a listener who just lost Read stops receiving step
    /// output instead of streaming until they happen to disconnect.
    /// </summary>
    private Task<WorkflowLiveSubscriptions> CaptureLiveSubscriptionsAsync(IReadOnlyCollection<Guid> workflowIds, CancellationToken ct)
        => WorkflowLiveSubscriptions.CaptureAsync(_db, workflowIds, ct);

    private Task RevokeLiveSubscriptionsAsync(WorkflowLiveSubscriptions subscriptions)
        => subscriptions.RevokeAsync(_hub, _folderProjection, _aggregates);

    /// <summary>Returns the full folder tree the caller can read, plus per-folder
    /// capabilities for client-side affordance gating. Folders the caller can't read
    /// are filtered out — including their entire descendant subtree.</summary>
    [HttpGet]
    public async Task<ActionResult<List<SharedFolderResponse>>> GetAll(CancellationToken ct)
    {
        var folders = await _db.SharedWorkflowFolders.AsNoTracking()
            .OrderBy(f => f.Depth).ThenBy(f => f.Name)
            .ToListAsync(ct);

        // Workflow counts per folder for the tree display.
        var counts = await _db.Workflows.AsNoTracking()
            .GroupBy(w => w.FolderId)
            .Select(g => new { FolderId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.FolderId, x => x.Count, ct);

        var accessible = await _authz.GetAccessibleFolderIdsAsync(User, ct);

        var results = new List<SharedFolderResponse>();
        foreach (var f in folders)
        {
            if (!accessible.IsUnrestricted && !accessible.FolderIds.Contains(f.Id))
                continue;

            var caps = await _authz.GetFolderCapabilitiesAsync(User, f.Id, ct);
            results.Add(new SharedFolderResponse(
                f.Id, f.ParentFolderId, f.Name, f.Path, f.Depth,
                f.CreatedAt, f.CreatedByUserId,
                counts.GetValueOrDefault(f.Id, 0),
                new SharedFolderCapabilities(caps.CanRead, caps.CanRun, caps.CanEdit, caps.CanDelete, caps.CanAdmin)));
        }
        return Ok(results);
    }

    [HttpPost]
    public async Task<ActionResult<SharedFolderResponse>> Create(CreateSharedFolderRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name))
            return BadRequest(new { message = "Name is required" });
        if (req.Name.Length > 120)
            return BadRequest(new { message = "Name max length is 120 characters" });
        using var treeLock = await FolderTreeMutationLock.SharedWorkflowFolders.BeginMutationAsync(ct);

        // Parent defaults to Root. Caller needs FolderEditor on the parent, since creating
        // a child is a parent-edit. Root carries the global Admin + bootstrap-default grants,
        // so non-Admin users with FolderEditor on Root can create top-level folders too.
        var parentId = req.ParentFolderId ?? SharedWorkflowFolder.RootFolderId;
        var parent = await _db.SharedWorkflowFolders.AsNoTracking().FirstOrDefaultAsync(f => f.Id == parentId, ct);
        if (parent is null) return BadRequest(new { message = "Parent folder not found" });
        if (await this.RequireFolderAccessAsync(_authz, parentId, ResourceOp.Edit, ct,
                "Insufficient folder permissions on the parent folder") is { } createDenied) return createDenied;

        if (parent.Depth + 1 > SharedWorkflowFolder.MaxDepth)
            return BadRequest(new { message = $"Folder depth limit ({SharedWorkflowFolder.MaxDepth}) would be exceeded" });

        // Sibling name uniqueness is also enforced at the DB level via the unique index;
        // the explicit check produces a cleaner 400 than translating the DbUpdateException.
        var siblingExists = await _db.SharedWorkflowFolders
            .AnyAsync(f => f.ParentFolderId == parentId && f.Name == req.Name, ct);
        if (siblingExists)
            return Conflict(new { message = $"A folder named '{req.Name}' already exists in the parent" });

        var folder = new SharedWorkflowFolder
        {
            Id = Guid.NewGuid(),
            ParentFolderId = parentId,
            Name = req.Name,
            Path = parent.Path == "/" ? $"/{req.Name}" : $"{parent.Path}/{req.Name}",
            Depth = parent.Depth + 1,
            CreatedAt = DateTime.UtcNow,
            CreatedByUserId = this.GetCurrentUserId(),
        };
        _db.SharedWorkflowFolders.Add(folder);
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(AuditActions.FolderCreated, "SharedWorkflowFolder", folder.Id,
            AuditDetails.Json(("name", folder.Name), ("path", folder.Path), ("parentId", parentId)), ct);

        // Drop the per-request authz cache: it was loaded before the new folder existed, so
        // the upcoming capability lookup would walk an ancestry chain that doesn't include
        // this row and return None — even though the new folder inherits Edit from its parent.
        _authz.InvalidateAll();
        var caps = await _authz.GetFolderCapabilitiesAsync(User, folder.Id, ct);
        return CreatedAtAction(nameof(GetAll), null,
            new SharedFolderResponse(folder.Id, folder.ParentFolderId, folder.Name, folder.Path,
                folder.Depth, folder.CreatedAt, folder.CreatedByUserId, 0,
                new SharedFolderCapabilities(caps.CanRead, caps.CanRun, caps.CanEdit, caps.CanDelete, caps.CanAdmin)));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Rename(Guid id, UpdateSharedFolderRequest req, CancellationToken ct)
    {
        if (id == SharedWorkflowFolder.RootFolderId)
            return BadRequest(new { message = "Root folder cannot be renamed" });
        if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Length > 120)
            return BadRequest(new { message = "Name is required and max 120 chars" });
        using var treeLock = await FolderTreeMutationLock.SharedWorkflowFolders.BeginMutationAsync(ct);

        var folder = await _db.SharedWorkflowFolders.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (folder is null) return NotFound();
        if (await this.RequireFolderAccessAsync(_authz, id, ResourceOp.Edit, ct) is { } renameDenied) return renameDenied;

        // Sibling-name uniqueness check before save.
        var clash = await _db.SharedWorkflowFolders
            .AnyAsync(f => f.ParentFolderId == folder.ParentFolderId && f.Name == req.Name && f.Id != id, ct);
        if (clash) return Conflict(new { message = $"A sibling folder named '{req.Name}' already exists" });

        var oldPath = folder.Path;
        folder.Name = req.Name;
        // Recompute Path for this folder + every descendant. Done in-memory + bulk update
        // because folder rename is admin-rare; no need for a tuned SQL pass.
        var allFolders = await _db.SharedWorkflowFolders.ToListAsync(ct);
        RecomputePathsRecursive(folder, allFolders);

        await _db.SaveChangesAsync(ct);
        _authz.InvalidateAll();
        await _audit.LogAsync(AuditActions.FolderUpdated, "SharedWorkflowFolder", folder.Id,
            AuditDetails.Json(("oldPath", oldPath), ("newPath", folder.Path)), ct);
        return NoContent();
    }

    [HttpPost("{id:guid}/move")]
    public async Task<IActionResult> Move(Guid id, MoveSharedFolderRequest req, CancellationToken ct)
    {
        if (id == SharedWorkflowFolder.RootFolderId)
            return BadRequest(new { message = "Root folder cannot be moved" });
        // Taken before the first read: the cycle and depth checks below are only valid against
        // a tree nobody else is changing at the same time.
        using var treeLock = await FolderTreeMutationLock.SharedWorkflowFolders.BeginMutationAsync(ct);

        var folder = await _db.SharedWorkflowFolders.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (folder is null) return NotFound();
        if (await this.RequireFolderAccessAsync(_authz, id, ResourceOp.Edit, ct,
                "Insufficient permissions on source folder") is { } sourceDenied) return sourceDenied;

        var newParentId = req.NewParentFolderId ?? SharedWorkflowFolder.RootFolderId;
        if (newParentId == folder.Id)
            return BadRequest(new { message = "A folder cannot be its own parent" });
        if (await this.RequireFolderAccessAsync(_authz, newParentId, ResourceOp.Edit, ct,
                "Insufficient permissions on destination folder") is { } destDenied) return destDenied;

        var newParent = await _db.SharedWorkflowFolders.FirstOrDefaultAsync(f => f.Id == newParentId, ct);
        if (newParent is null) return BadRequest(new { message = "Destination folder not found" });

        // Cycle check: the destination must not be a descendant of the moved folder.
        var allFolders = await _db.SharedWorkflowFolders.ToListAsync(ct);
        if (IsDescendant(allFolders, ancestor: folder.Id, candidate: newParentId))
            return BadRequest(new { message = "Cannot move a folder into its own descendant" });
        if (newParent.Depth + 1 + DescendantMaxDepth(allFolders, folder.Id) > SharedWorkflowFolder.MaxDepth)
            return BadRequest(new { message = $"Move would exceed folder depth limit ({SharedWorkflowFolder.MaxDepth})" });

        // Moving a subtree changes the inherited permissions of every workflow below it, so a
        // co-editor must not move a workflow that another user has checked out from under them.
        // The caller's own locks stay safe: Edit is required on both source and destination.
        var subtreeFolderIds = DescendantFolderIds(allFolders, folder.Id);
        var callerId = this.GetCurrentUserId();
        var containsForeignLock = await _db.Workflows.AsNoTracking()
            .AnyAsync(w => subtreeFolderIds.Contains(w.FolderId)
                           && w.CheckedOutByUserId != null
                           && w.CheckedOutByUserId != callerId, ct);
        if (containsForeignLock)
        {
            return new ObjectResult(new
            {
                message = "Folder subtree contains a workflow checked out by another user and cannot be moved.",
            }) { StatusCode = StatusCodes.Status423Locked };
        }

        // Sibling name uniqueness in the new location.
        if (allFolders.Any(f => f.ParentFolderId == newParentId && f.Name == folder.Name && f.Id != id))
            return Conflict(new { message = $"A sibling named '{folder.Name}' already exists in the destination" });

        var subtreeWorkflowIds = await _db.Workflows.AsNoTracking()
            .Where(w => subtreeFolderIds.Contains(w.FolderId))
            .Select(w => w.Id)
            .ToListAsync(ct);
        var subscriptions = await CaptureLiveSubscriptionsAsync(subtreeWorkflowIds, ct);
        var oldPath = folder.Path;
        folder.ParentFolderId = newParentId;
        folder.Depth = newParent.Depth + 1;
        RecomputePathsRecursive(folder, allFolders);

        await _db.SaveChangesAsync(ct);
        _authz.InvalidateAll();
        await RevokeLiveSubscriptionsAsync(subscriptions);
        // Authorization changes survive a cancelled HTTP request, including moves of empty
        // folders that may receive workflows later.
        await ExecutionHub.RefreshOperationsFeedScopesAsync(_authz, CancellationToken.None);

        await _audit.LogAsync(AuditActions.FolderMoved, "SharedWorkflowFolder", folder.Id,
            AuditDetails.Json(("oldPath", oldPath), ("newPath", folder.Path),
                ("newParentId", newParentId)), ct);
        return NoContent();
    }

    /// <summary>
    /// Deletes a folder. Without <paramref name="recursive"/> the folder must be empty,
    /// returning 409 otherwise. With it, the whole subtree goes: every descendant folder and
    /// every workflow in it, along with what cascades off a workflow (executions, step
    /// executions, versions, stats).
    /// </summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct, [FromQuery] bool recursive = false)
    {
        // Recursive deletion crosses the same destructive boundary as workflow DELETE: it removes
        // every Workflow in the subtree plus its execution history. Folder Edit remains sufficient
        // for deleting an empty folder, but must never be an indirect workflow-delete capability.
        if (recursive && !User.IsInRole(nameof(UserRole.Admin)))
            return Forbid();

        if (id == SharedWorkflowFolder.RootFolderId)
            return BadRequest(new { message = "Root folder cannot be deleted" });
        using var treeLock = await FolderTreeMutationLock.SharedWorkflowFolders.BeginMutationAsync(ct);

        var folder = await _db.SharedWorkflowFolders.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (folder is null) return NotFound();
        if (await this.RequireFolderAccessAsync(_authz, id, ResourceOp.Edit, ct) is { } deleteDenied) return deleteDenied;

        if (recursive) return await DeleteRecursiveAsync(folder, ct);

        // Delete is allowed only if the folder is empty (no workflows, no sub-folders).
        // Forces the operator to move/delete contents explicitly — better than
        // accidentally cascading workflows to nowhere.
        var hasChildren = await _db.SharedWorkflowFolders.AnyAsync(f => f.ParentFolderId == id, ct);
        var hasWorkflows = await _db.Workflows.AnyAsync(w => w.FolderId == id, ct);
        if (hasChildren || hasWorkflows)
            return Conflict(new { message = "Folder is not empty — move or delete sub-folders and workflows first" });

        var path = folder.Path;
        _db.SharedWorkflowFolders.Remove(folder);
        await _db.SaveChangesAsync(ct);
        _authz.InvalidateAll();
        await _audit.LogAsync(AuditActions.FolderDeleted, "SharedWorkflowFolder", id,
            AuditDetails.Json(("path", path)), ct);
        return NoContent();
    }

    /// <summary>
    /// Subtree delete. Edit on <paramref name="folder"/>, already established by the caller,
    /// covers every descendant because grants resolve along the ancestry chain with
    /// highest-role-wins. The lock check happens inside the guarded <c>ExecuteDeleteAsync</c>,
    /// not before it, because under ReadCommitted a workflow could be checked out in between;
    /// a short row count means that happened, so the transaction rolls back with 423.
    /// </summary>
    private async Task<IActionResult> DeleteRecursiveAsync(SharedWorkflowFolder folder, CancellationToken ct)
    {
        var allFolders = await _db.SharedWorkflowFolders.ToListAsync(ct);
        var subtreeIds = DescendantFolderIds(allFolders, folder.Id);
        var callerId = this.GetCurrentUserId();

        var doomedFolders = allFolders
            .Where(f => subtreeIds.Contains(f.Id))
            .OrderByDescending(f => f.Depth)   // bottom-up: Folder-to-Folder is Restrict, not Cascade
            .ToList();

        // Best-effort and deliberately outside the transaction: revoking a subscription for a
        // workflow that survives a rollback only costs the viewer a re-join, while leaving one
        // attached to a deleted execution would leak it. Not the audit source, which is
        // snapshotted inside the transaction below.
        var watchedWorkflowIds = await _db.Workflows.AsNoTracking()
            .Where(w => subtreeIds.Contains(w.FolderId))
            .Select(w => w.Id)
            .ToListAsync(ct);
        if (await _db.WorkflowExecutions.AnyAsync(e => watchedWorkflowIds.Contains(e.WorkflowId)
                && (e.Status == ExecutionStatus.Pending
                    || e.Status == ExecutionStatus.Running
                    || e.Status == ExecutionStatus.Paused), ct))
        {
            return ActiveExecutionsConflict();
        }
        await RevokeLiveSubscriptionsAsync(await CaptureLiveSubscriptionsAsync(watchedWorkflowIds, ct));

        var strategy = _db.Database.CreateExecutionStrategy();
        var outcome = await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);

            // The snapshot is taken inside the transaction, and the delete is keyed on its ids.
            // Deleting by `FolderId` alone would also catch rows inserted after the snapshot;
            // they would vanish without an audit row, and the reported count would be short.
            var snapshot = await _db.Workflows.AsNoTracking()
                .Where(w => subtreeIds.Contains(w.FolderId))
                .Select(w => new DeletedWorkflowRow(w.Id, w.Name))
                .ToListAsync(ct);
            var snapshotIds = snapshot.Select(w => w.Id).ToList();

            // `subtreeIds.Contains` stays as a second condition: the row must still be where we
            // saw it, so one moved out from under us is not deleted by its stale id. A workflow
            // that started an execution since the check above is kept as well.
            var deleted = await _db.Workflows
                .Where(w => snapshotIds.Contains(w.Id)
                            && subtreeIds.Contains(w.FolderId)
                            && (w.CheckedOutByUserId == null || w.CheckedOutByUserId == callerId)
                            && !_db.WorkflowExecutions.Any(e => e.WorkflowId == w.Id
                                && (e.Status == ExecutionStatus.Pending
                                    || e.Status == ExecutionStatus.Running
                                    || e.Status == ExecutionStatus.Paused)))
                .ExecuteDeleteAsync(ct);

            if (deleted != snapshotIds.Count)
            {
                // Different causes, and reporting the wrong one is misleading: a foreign lock is
                // "wait for that person", active executions are "cancel them first", a concurrent
                // move is "try again". Ask which it was — these queries only run on the failure path.
                var survivors = await _db.Workflows.AsNoTracking()
                    .Where(w => snapshotIds.Contains(w.Id))
                    .Select(w => new { w.CheckedOutByUserId })
                    .ToListAsync(ct);
                var active = await _db.WorkflowExecutions.AnyAsync(e => snapshotIds.Contains(e.WorkflowId)
                    && (e.Status == ExecutionStatus.Pending
                        || e.Status == ExecutionStatus.Running
                        || e.Status == ExecutionStatus.Paused), ct);
                await tx.RollbackAsync(ct);
                if (survivors.Any(s => s.CheckedOutByUserId != null && s.CheckedOutByUserId != callerId))
                    return new RecursiveDeleteOutcome(RecursiveDeleteStatus.Locked, []);
                return new RecursiveDeleteOutcome(
                    active ? RecursiveDeleteStatus.ActiveExecutions : RecursiveDeleteStatus.Changed, []);
            }

            // Anything that entered the subtree after the snapshot is still there because the
            // delete is keyed on snapshot ids on purpose. This explicit check does not rely on
            // the Restrict FK firing, which is provider-dependent; the catch below is the backstop.
            var leftover = await _db.Workflows.CountAsync(w => subtreeIds.Contains(w.FolderId), ct);
            if (leftover > 0)
            {
                await tx.RollbackAsync(ct);
                return new RecursiveDeleteOutcome(RecursiveDeleteStatus.Changed, []);
            }

            try
            {
                foreach (var doomed in doomedFolders)
                {
                    // Guarded on the parent we saw: a folder moved out of the subtree in the
                    // meantime must not be deleted by its stale id.
                    var removed = await _db.SharedWorkflowFolders
                        .Where(f => f.Id == doomed.Id && f.ParentFolderId == doomed.ParentFolderId)
                        .ExecuteDeleteAsync(ct);
                    if (removed != 1)
                    {
                        await tx.RollbackAsync(ct);
                        return new RecursiveDeleteOutcome(RecursiveDeleteStatus.Changed, []);
                    }
                }
                await tx.CommitAsync(ct);
            }
            catch (DbUpdateException)
            {
                // A workflow or sub-folder was created inside the subtree while we were deleting
                // it — it is not in `snapshotIds`, survived, and the Restrict FK now bites. That
                // is a race, not a server fault.
                await tx.RollbackAsync(ct);
                return new RecursiveDeleteOutcome(RecursiveDeleteStatus.Changed, []);
            }

            return new RecursiveDeleteOutcome(RecursiveDeleteStatus.Deleted, snapshot);
        });

        if (outcome.Status == RecursiveDeleteStatus.Locked)
        {
            return new ObjectResult(new
            {
                message = "Folder subtree contains a workflow checked out by another user and cannot be deleted.",
            })
            { StatusCode = StatusCodes.Status423Locked };
        }

        if (outcome.Status == RecursiveDeleteStatus.ActiveExecutions) return ActiveExecutionsConflict();

        if (outcome.Status == RecursiveDeleteStatus.Changed)
        {
            return Conflict(new
            {
                message = "Folder contents changed while deleting — nothing was deleted, please try again",
            });
        }

        _authz.InvalidateAll();

        // One row per object, not one per call: "who deleted workflow X" has to stay answerable.
        // Driven by the committed snapshot, so the rows and the counts describe the same set.
        foreach (var workflow in outcome.Workflows)
        {
            await _audit.LogAsync(AuditActions.WorkflowDeleted, "Workflow", workflow.Id,
                AuditDetails.Json(("name", workflow.Name), ("viaFolder", folder.Path)), ct);
        }
        foreach (var doomed in doomedFolders)
        {
            await _audit.LogAsync(AuditActions.FolderDeleted, "SharedWorkflowFolder", doomed.Id,
                AuditDetails.Json(("path", doomed.Path), ("recursive", true)), ct);
        }

        return Ok(new RecursiveFolderDeleteResponse(doomedFolders.Count, outcome.Workflows.Count));
    }

    private sealed record DeletedWorkflowRow(Guid Id, string Name);

    private enum RecursiveDeleteStatus { Deleted, Locked, ActiveExecutions, Changed }

    // Deleting would cascade to the execution rows while the work runs on, out of reach of cancel.
    private ConflictObjectResult ActiveExecutionsConflict() => Conflict(new
    {
        code = "workflow_has_active_executions",
        message = "Folder subtree contains workflows with active executions. Disable them, cancel the executions and delete the folder once they have ended.",
    });

    private sealed record RecursiveDeleteOutcome(
        RecursiveDeleteStatus Status,
        IReadOnlyList<DeletedWorkflowRow> Workflows);


    /// <summary>Move a workflow into a different shared folder. Requires FolderEditor on
    /// both source and destination.</summary>
    [HttpPost("/api/workflows/{workflowId:guid}/move-folder")]
    public async Task<IActionResult> MoveWorkflow(Guid workflowId, MoveWorkflowToFolderRequest req, CancellationToken ct)
    {
        using var treeLock = await FolderTreeMutationLock.SharedWorkflowFolders.BeginMutationAsync(ct);
        var workflow = await _db.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workflowId, ct);
        if (workflow is null) return NotFound();
        if (await this.RequireWorkflowAccessAsync(_authz, workflow, ResourceOp.Edit, ct,
                "Insufficient permissions on source folder") is { } wfSourceDenied) return wfSourceDenied;
        if (await this.RequireFolderAccessAsync(_authz, req.TargetFolderId, ResourceOp.Edit, ct,
                "Insufficient permissions on destination folder") is { } wfDestDenied) return wfDestDenied;

        var callerId = this.GetCurrentUserId();
        if (workflow.CheckedOutByUserId is not null && workflow.CheckedOutByUserId != callerId)
        {
            return new ObjectResult(new
            {
                message = "Workflow is checked out by another user and cannot be moved.",
                lockedByUserId = workflow.CheckedOutByUserId,
                lockedAt = workflow.CheckedOutAt,
            }) { StatusCode = StatusCodes.Status423Locked };
        }

        var dest = await _db.SharedWorkflowFolders.AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == req.TargetFolderId, ct);
        if (dest is null) return BadRequest(new { message = "Destination folder not found" });

        var oldFolderId = workflow.FolderId;
        var subscriptions = await CaptureLiveSubscriptionsAsync([workflowId], ct);
        var updatedAt = DateTime.UtcNow;
        var updatedBy = this.GetCurrentUsername();
        var moved = await _db.Workflows
            .Where(w => w.Id == workflowId
                        && w.FolderId == oldFolderId
                        && w.Version == workflow.Version
                        && w.CheckedOutByUserId == workflow.CheckedOutByUserId
                        && w.CheckedOutAt == workflow.CheckedOutAt)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(w => w.FolderId, req.TargetFolderId)
                .SetProperty(w => w.UpdatedAt, updatedAt)
                .SetProperty(w => w.UpdatedBy, updatedBy), ct);

        if (moved == 0)
        {
            var current = await _db.Workflows.AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == workflowId, ct);
            if (current is null) return NotFound();
            if (await this.RequireWorkflowAccessAsync(_authz, current, ResourceOp.Edit, ct,
                    "Insufficient permissions on the workflow's current folder") is { } bulkDenied) return bulkDenied;
            if (current.CheckedOutByUserId is not null && current.CheckedOutByUserId != callerId)
            {
                return new ObjectResult(new
                {
                    message = "Workflow is checked out by another user and cannot be moved.",
                    lockedByUserId = current.CheckedOutByUserId,
                    lockedAt = current.CheckedOutAt,
                }) { StatusCode = StatusCodes.Status423Locked };
            }

            return Conflict(new
            {
                code = "workflow_move_conflict",
                message = "Workflow changed concurrently. Reload the workflow and retry the move.",
            });
        }

        await RevokeLiveSubscriptionsAsync(subscriptions);

        await _audit.LogAsync(AuditActions.WorkflowMoved, "Workflow", workflow.Id,
            AuditDetails.Json(("fromFolderId", oldFolderId), ("toFolderId", req.TargetFolderId),
                ("name", workflow.Name)), ct);
        return NoContent();
    }

    private static void RecomputePathsRecursive(SharedWorkflowFolder folder, List<SharedWorkflowFolder> all)
    {
        var byParent = all.GroupBy(f => f.ParentFolderId).ToDictionary(g => g.Key ?? Guid.Empty, g => g.ToList());
        var stack = new Stack<SharedWorkflowFolder>();
        var visited = new HashSet<Guid>();
        stack.Push(folder);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            // A corrupted tree (a parent cycle) must not turn this walk into an endless loop.
            if (!visited.Add(current.Id)) continue;
            // Recompute current.Path from parent.Path + Name.
            if (current.ParentFolderId is null)
                current.Path = "/";
            else
            {
                var parent = all.FirstOrDefault(f => f.Id == current.ParentFolderId.Value);
                if (parent is not null)
                {
                    current.Path = parent.Path == "/" ? $"/{current.Name}" : $"{parent.Path}/{current.Name}";
                    current.Depth = parent.Depth + 1;
                }
            }
            if (byParent.TryGetValue(current.Id, out var children))
                foreach (var c in children) stack.Push(c);
        }
    }

    private static bool IsDescendant(List<SharedWorkflowFolder> all, Guid ancestor, Guid candidate)
    {
        var byId = all.ToDictionary(f => f.Id);
        var current = candidate;
        var depth = 0;
        while (depth <= SharedWorkflowFolder.MaxDepth + 1 && byId.TryGetValue(current, out var folder))
        {
            if (folder.ParentFolderId is null) return false;
            if (folder.ParentFolderId.Value == ancestor) return true;
            current = folder.ParentFolderId.Value;
            depth++;
        }
        return false;
    }

    private static int DescendantMaxDepth(List<SharedWorkflowFolder> all, Guid rootId)
    {
        var byParent = all.GroupBy(f => f.ParentFolderId).ToDictionary(g => g.Key ?? Guid.Empty, g => g.ToList());
        var max = 0;
        var stack = new Stack<(Guid id, int depth)>();
        var visited = new HashSet<Guid>();
        stack.Push((rootId, 0));
        while (stack.Count > 0)
        {
            var (id, d) = stack.Pop();
            if (!visited.Add(id)) continue;
            if (d > max) max = d;
            if (byParent.TryGetValue(id, out var children))
                foreach (var c in children) stack.Push((c.Id, d + 1));
        }
        return max;
    }

    private static HashSet<Guid> DescendantFolderIds(List<SharedWorkflowFolder> all, Guid rootId)
    {
        var byParent = all.GroupBy(f => f.ParentFolderId)
            .ToDictionary(g => g.Key ?? Guid.Empty, g => g.ToList());
        var result = new HashSet<Guid>();
        var stack = new Stack<Guid>();
        stack.Push(rootId);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!result.Add(current)) continue;
            if (byParent.TryGetValue(current, out var children))
                foreach (var child in children) stack.Push(child.Id);
        }
        return result;
    }
}
