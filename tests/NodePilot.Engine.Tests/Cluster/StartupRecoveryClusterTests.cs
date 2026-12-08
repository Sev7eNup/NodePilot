using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Core.Audit;
using NodePilot.Core.Enums;
using NodePilot.Core.Models;
using NodePilot.Engine.Execution;
using NodePilot.TestCommons;
using Xunit;

namespace NodePilot.Engine.Tests.Cluster;

/// <summary>
/// Cluster-failover semantics for <see cref="StartupRecovery"/>: when called with a
/// <c>ourNodeId</c>, only rows whose <c>OwnerNodeId</c> does not match are recovered.
/// This is what makes a freshly-promoted leader's recovery sweep safe to run
/// repeatedly — it never touches its own in-flight work.
/// </summary>
public sealed class StartupRecoveryClusterTests : IDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection;
    private readonly Data.NodePilotDbContext _db;

    public StartupRecoveryClusterTests()
    {
        var (conn, db) = TestDbFactory.CreateWithConnection();
        _connection = conn;
        _db = db;
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    private Workflow SeedWorkflow()
    {
        var wf = new Workflow
        {
            Id = Guid.NewGuid(),
            Name = "wf",
            DefinitionJson = "{\"nodes\":[],\"edges\":[]}",
            IsEnabled = true,
            Version = 1
        };
        _db.Workflows.Add(wf);
        _db.SaveChanges();
        return wf;
    }

    private Guid SeedExecution(Guid workflowId, ExecutionStatus status, string? ownerNodeId)
    {
        var id = Guid.NewGuid();
        _db.WorkflowExecutions.Add(new WorkflowExecution
        {
            Id = id,
            WorkflowId = workflowId,
            Status = status,
            StartedAt = DateTime.UtcNow.AddMinutes(-5),
            OwnerNodeId = ownerNodeId
        });
        _db.SaveChanges();
        return id;
    }

    private void SetLease(string ownerNodeId, long leaseEpoch)
    {
        var existing = _db.ClusterLeaders.SingleOrDefault(candidate => candidate.Resource == "primary");
        if (existing is null)
        {
            existing = new ClusterLeader { Resource = "primary" };
            _db.ClusterLeaders.Add(existing);
        }
        var now = DateTime.UtcNow;
        existing.OwnerNodeId = ownerNodeId;
        existing.LeaseEpoch = leaseEpoch;
        existing.AcquiredAt = now;
        existing.LastRenewedAt = now;
        existing.ExpiresAt = now.AddMinutes(1);
        _db.SaveChanges();
    }

    [Fact]
    public async Task ClusterMode_RecoversRowsOwnedByOtherNodes_LeavesOurOwnAlone()
    {
        var wf = SeedWorkflow();
        var ours = SeedExecution(wf.Id, ExecutionStatus.Running, ownerNodeId: "node-a");
        var theirs = SeedExecution(wf.Id, ExecutionStatus.Running, ownerNodeId: "node-b");
        SetLease("node-a", 5);

        var recovered = await StartupRecovery.RecoverOrphanedExecutionsAsync(
            _db, NullLogger.Instance, ourNodeId: "node-a", leaseEpoch: 5, liveExecutionIds: [ours]);

        recovered.Should().Be(1);
        (await _db.WorkflowExecutions.FindAsync(ours))!.Status.Should().Be(ExecutionStatus.Running,
            "a row this process is still executing must NOT be cancelled by failover recovery");
        var theirRow = await _db.WorkflowExecutions.FindAsync(theirs);
        theirRow!.Status.Should().Be(ExecutionStatus.Cancelled);
        theirRow.ErrorMessage.Should().Contain("node-a", "audit trail must mention which node recovered");
        theirRow.ErrorMessage.Should().Contain("leaseEpoch=5");
        var audit = _db.AuditLog.Single(entry =>
            entry.Action == AuditActions.ExecutionRecoveredFailover
            && entry.ResourceId == theirs);
        audit.Details.Should().Contain("\"originalOwnerNodeId\":\"node-b\"");
        audit.Details.Should().Contain("\"recoveredByNodeId\":\"node-a\"");
        audit.Details.Should().Contain("\"leaseEpoch\":5");
    }

    [Fact]
    public async Task ClusterMode_RecoversOwnRunningAndPausedRowsThatThisProcessIsNotExecuting()
    {
        // The service restarted and took leadership again under the same node id: the rows of the
        // previous process carry our node id but no run in this process executes them.
        var wf = SeedWorkflow();
        var live = SeedExecution(wf.Id, ExecutionStatus.Running, ownerNodeId: "node-a");
        var staleRunning = SeedExecution(wf.Id, ExecutionStatus.Running, ownerNodeId: "node-a");
        var stalePaused = SeedExecution(wf.Id, ExecutionStatus.Paused, ownerNodeId: "node-a");
        _db.StepExecutions.Add(new StepExecution
        {
            Id = Guid.NewGuid(), WorkflowExecutionId = staleRunning, StepId = "step",
            Status = ExecutionStatus.Running, StartedAt = DateTime.UtcNow.AddMinutes(-5),
        });
        await _db.SaveChangesAsync();
        SetLease("node-a", 7);

        var recovered = await StartupRecovery.RecoverOrphanedExecutionsAsync(
            _db, NullLogger.Instance, ourNodeId: "node-a", leaseEpoch: 7, liveExecutionIds: [live]);

        recovered.Should().Be(2);
        _db.ChangeTracker.Clear();
        (await _db.WorkflowExecutions.FindAsync(live))!.Status.Should().Be(ExecutionStatus.Running);
        foreach (var id in new[] { staleRunning, stalePaused })
        {
            var row = (await _db.WorkflowExecutions.FindAsync(id))!;
            row.Status.Should().Be(ExecutionStatus.Cancelled);
            row.CancelledBy.Should().Be("failover");
        }
        (await _db.StepExecutions.SingleAsync(s => s.WorkflowExecutionId == staleRunning))
            .Status.Should().Be(ExecutionStatus.Cancelled);
    }

    [Fact]
    public async Task ClusterMode_OwnPendingRowIsNotRecoveredEvenWhenNoRunIsLive()
    {
        var wf = SeedWorkflow();
        var pending = SeedExecution(wf.Id, ExecutionStatus.Pending, ownerNodeId: "node-a");
        _db.ExecutionDispatchOutbox.Add(new ExecutionDispatchOutboxItem
        {
            ExecutionId = pending, WorkflowId = wf.Id, TriggeredBy = "manual",
            MissingWorkflowMessage = "missing", PreOwnershipFailurePrefix = "failed",
        });
        await _db.SaveChangesAsync();
        SetLease("node-a", 8);

        var recovered = await StartupRecovery.RecoverOrphanedExecutionsAsync(
            _db, NullLogger.Instance, ourNodeId: "node-a", leaseEpoch: 8, liveExecutionIds: []);

        recovered.Should().Be(0);
        _db.ChangeTracker.Clear();
        (await _db.WorkflowExecutions.FindAsync(pending))!.Status.Should().Be(ExecutionStatus.Pending);
    }

    [Fact]
    public async Task ClusterMode_RecoversLegacyRowsWithNullOwner()
    {
        // Pre-cluster rows with OwnerNodeId=NULL must be recovered the first time too —
        // they are by definition not "ours" and must not stay forever Running.
        var wf = SeedWorkflow();
        var legacy = SeedExecution(wf.Id, ExecutionStatus.Running, ownerNodeId: null);
        SetLease("node-a", 1);

        var recovered = await StartupRecovery.RecoverOrphanedExecutionsAsync(
            _db, NullLogger.Instance, ourNodeId: "node-a", leaseEpoch: 1);

        recovered.Should().Be(1);
        var row = await _db.WorkflowExecutions.FindAsync(legacy);
        row!.Status.Should().Be(ExecutionStatus.Cancelled);
        row.ErrorMessage.Should().Contain("<null>");
    }

    [Fact]
    public async Task ClusterMode_RecoversPendingAndPaused()
    {
        var wf = SeedWorkflow();
        var pending = SeedExecution(wf.Id, ExecutionStatus.Pending, ownerNodeId: "dead-leader");
        var paused = SeedExecution(wf.Id, ExecutionStatus.Paused, ownerNodeId: "dead-leader");
        _db.IdempotencyKeys.AddRange(
            new IdempotencyKey
            {
                Id = Guid.NewGuid(), Key = "pending-key", WorkflowId = wf.Id,
                ExecutionId = pending, ExpiresAt = DateTime.UtcNow.AddHours(1)
            },
            new IdempotencyKey
            {
                Id = Guid.NewGuid(), Key = "paused-key", WorkflowId = wf.Id,
                ExecutionId = paused, ExpiresAt = DateTime.UtcNow.AddHours(1)
            });
        await _db.SaveChangesAsync();
        SetLease("node-a", 2);

        var recovered = await StartupRecovery.RecoverOrphanedExecutionsAsync(
            _db, NullLogger.Instance, ourNodeId: "node-a", leaseEpoch: 2);

        recovered.Should().Be(2);
        var pendingRow = (await _db.WorkflowExecutions.FindAsync(pending))!;
        pendingRow.Status.Should().Be(ExecutionStatus.Cancelled);
        pendingRow.CancelledBy.Should().Be("failover-pending");
        var pausedRow = (await _db.WorkflowExecutions.FindAsync(paused))!;
        pausedRow.Status.Should().Be(ExecutionStatus.Cancelled);
        pausedRow.CancelledBy.Should().Be("failover");
        var keys = await _db.IdempotencyKeys.AsNoTracking().OrderBy(key => key.Key).ToListAsync();
        keys.Should().ContainSingle().Which.Key.Should().Be("paused-key",
            "paused work may already have external side effects and must remain deduplicated");
    }

    [Fact]
    public async Task ClusterMode_ReassignsDurablePendingWorkWithoutCancellingOrReleasingReservation()
    {
        var wf = SeedWorkflow();
        var pending = SeedExecution(wf.Id, ExecutionStatus.Pending, ownerNodeId: "dead-leader");
        _db.ExecutionDispatchOutbox.Add(new ExecutionDispatchOutboxItem
        {
            ExecutionId = pending,
            WorkflowId = wf.Id,
            TriggeredBy = "manual",
            MissingWorkflowMessage = "missing",
            PreOwnershipFailurePrefix = "failed",
            LeaseOwner = "dead-leader:worker-1",
            LeaseExpiresAt = DateTime.UtcNow.AddMinutes(10),
        });
        _db.IdempotencyKeys.Add(new IdempotencyKey
        {
            Id = Guid.NewGuid(),
            Key = "durable-pending-key",
            WorkflowId = wf.Id,
            ExecutionId = pending,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
        });
        await _db.SaveChangesAsync();
        SetLease("node-a", 3);
        _db.ChangeTracker.Clear();

        var recovered = await StartupRecovery.RecoverOrphanedExecutionsAsync(
            _db, NullLogger.Instance, ourNodeId: "node-a", leaseEpoch: 3);

        recovered.Should().Be(0, "durably accepted work must be resumed, not reported as an orphan");
        var row = await _db.WorkflowExecutions.AsNoTracking().SingleAsync(x => x.Id == pending);
        row.Status.Should().Be(ExecutionStatus.Pending);
        row.OwnerNodeId.Should().Be("node-a");
        var intent = await _db.ExecutionDispatchOutbox.AsNoTracking()
            .SingleAsync(x => x.ExecutionId == pending);
        intent.LeaseOwner.Should().BeNull();
        intent.LeaseExpiresAt.Should().BeNull();
        (await _db.IdempotencyKeys.CountAsync(x => x.ExecutionId == pending)).Should().Be(1);
        (await _db.AuditLog.CountAsync(x => x.ResourceId == pending)).Should().Be(0);
    }

    [Fact]
    public async Task ClusterMode_TerminalRowsAreNotTouched()
    {
        var wf = SeedWorkflow();
        var done = SeedExecution(wf.Id, ExecutionStatus.Succeeded, ownerNodeId: "node-b");
        var failed = SeedExecution(wf.Id, ExecutionStatus.Failed, ownerNodeId: "node-b");
        SetLease("node-a", 7);

        var recovered = await StartupRecovery.RecoverOrphanedExecutionsAsync(
            _db, NullLogger.Instance, ourNodeId: "node-a", leaseEpoch: 7);

        recovered.Should().Be(0);
        (await _db.WorkflowExecutions.FindAsync(done))!.Status.Should().Be(ExecutionStatus.Succeeded);
        (await _db.WorkflowExecutions.FindAsync(failed))!.Status.Should().Be(ExecutionStatus.Failed);
    }

    [Fact]
    public async Task ClusterMode_DelayedOldEpochRecovery_CannotCancelNewLeaderRows()
    {
        var wf = SeedWorkflow();
        var newLeaderExecution = SeedExecution(
            wf.Id, ExecutionStatus.Running, ownerNodeId: "node-b");
        var oldOrphan = SeedExecution(
            wf.Id, ExecutionStatus.Running, ownerNodeId: "node-c");
        SetLease("node-b", 8);

        var recovered = await StartupRecovery.RecoverOrphanedExecutionsAsync(
            _db, NullLogger.Instance, ourNodeId: "node-a", leaseEpoch: 7);

        recovered.Should().Be(0);
        (await _db.WorkflowExecutions.FindAsync(newLeaderExecution))!.Status
            .Should().Be(ExecutionStatus.Running);
        (await _db.WorkflowExecutions.FindAsync(oldOrphan))!.Status
            .Should().Be(ExecutionStatus.Running,
                "only the current leader may perform orphan recovery");
    }
}
