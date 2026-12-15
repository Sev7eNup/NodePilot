using FluentAssertions;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NodePilot.Api.ExecutionDispatch;
using NodePilot.Core.Enums;
using NodePilot.Core.ExecutionDispatch;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Data.Availability;
using NodePilot.Engine.Security;
using Xunit;

namespace NodePilot.Api.Tests.ExecutionDispatch;

/// <summary>
/// Coverage for the dispatch worker pool — the loop that pulls items off the queue,
/// runs them, and emits success/failure metrics. Uses a real ExecutionDispatchQueue so
/// the worker-to-queue contract isn't mocked away.
/// </summary>
public class ExecutionDispatchWorkerTests
{
    [Fact]
    public async Task DurableWorker_ManyIdleWorkers_ShareOnePollAndWakeOnSignal()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var observer = new ClaimObserver();
        var signal = new ControlledPollSignal();
        var services = new ServiceCollection();
        services.AddDbContext<NodePilotDbContext>(options => options.UseSqlite(connection).AddInterceptors(observer));
        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<NodePilotDbContext>().Database.EnsureCreatedAsync();
        var worker = new ExecutionDispatchWorker(
            provider.GetRequiredService<IServiceScopeFactory>(), signal,
            Options.Create(new ExecutionDispatchOptions { WorkerCount = 20 }),
            new NodePilot.Engine.Cluster.SingleNodeClusterStateProvider(),
            new NodePilot.Engine.Activities.InMemoryWorkflowConcurrencyGate(),
            NullLogger<ExecutionDispatchWorker>.Instance,
            NodePilot.TestCommons.TestDatabaseAvailability.Available, new ExecutionDispatchHold());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await signal.WaitEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            signal.Waiters.Should().Be(1, "other idle workers must wait locally without polling");
            observer.Calls.Should().Be(1);
            signal.NextWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            signal.Pulse();
            await signal.NextWait.Task.WaitAsync(TimeSpan.FromSeconds(5));
            observer.Calls.Should().Be(2, "one pulse wakes exactly one empty-queue poll");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
        worker.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task DurableWorker_WhileDispatchIsHeld_ClaimsNothingUntilReleased()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var observer = new ClaimObserver();
        var signal = new ControlledPollSignal();
        var services = new ServiceCollection();
        services.AddDbContext<NodePilotDbContext>(options => options.UseSqlite(connection).AddInterceptors(observer));
        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<NodePilotDbContext>().Database.EnsureCreatedAsync();
        var hold = new ExecutionDispatchHold();
        hold.Hold();
        var worker = new ExecutionDispatchWorker(
            provider.GetRequiredService<IServiceScopeFactory>(), signal,
            Options.Create(new ExecutionDispatchOptions { WorkerCount = 1 }),
            new NodePilot.Engine.Cluster.SingleNodeClusterStateProvider(),
            new NodePilot.Engine.Activities.InMemoryWorkflowConcurrencyGate(),
            NullLogger<ExecutionDispatchWorker>.Instance,
            NodePilot.TestCommons.TestDatabaseAvailability.Available,
            hold);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await signal.WaitEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            observer.Calls.Should().Be(0, "a held dispatch does not claim from the outbox");

            hold.Release();
            signal.NextWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            signal.Pulse();
            await signal.NextWait.Task.WaitAsync(TimeSpan.FromSeconds(5));
            observer.Calls.Should().Be(1, "the first poll after the release claims again");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableWorker_ClaimGateReleasesBeforeRun_AndDoesNotPrefetchBeyondWorkerCount()
    {
        // Two workers hit the database at once, and one SqliteConnection is not thread-safe.
        // Each context opens its own connection; this one only keeps the shared database alive.
        await using var connection = new SqliteConnection(
            $"Data Source=dispatch-claim-gate-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
        await connection.OpenAsync();
        var signal = new ExecutionDispatchSignal();
        var firstWave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new SemaphoreSlim(0);
        var calls = 0;
        var engine = new Mock<IWorkflowEngine>();
        engine.Setup(candidate => candidate.ExecuteAsync(
                It.IsAny<Workflow>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
                It.IsAny<Dictionary<string, string>?>(), It.IsAny<int?>(), It.IsAny<bool>(),
                It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<Guid?>(), It.IsAny<bool>()))
            .Returns(async (Workflow workflow, string _, CancellationToken ct, Dictionary<string, string>? _,
                int? _, bool _, Guid? _, Guid? _, int _, Guid? executionId, bool _) =>
            {
                var count = Interlocked.Increment(ref calls);
                if (count == 2) firstWave.TrySetResult();
                if (count == 3) nextStarted.TrySetResult();
                await release.WaitAsync(ct);
                return new WorkflowExecution { Id = executionId!.Value, WorkflowId = workflow.Id, Status = ExecutionStatus.Succeeded };
            });
        var cluster = new NodePilot.Engine.Cluster.SingleNodeClusterStateProvider();
        var concurrency = new NodePilot.Engine.Activities.InMemoryWorkflowConcurrencyGate();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<NodePilotDbContext>(options => options.UseSqlite(connection.ConnectionString));
        services.AddSingleton(engine.Object);
        services.AddSingleton<IClusterStateProvider>(cluster);
        services.AddSingleton<IMaintenanceWindowEvaluator>(NodePilot.TestCommons.StubMaintenanceWindowEvaluator.AllowAll);
        services.AddSingleton(new OutputRedactor(null));
        services.AddSingleton(signal);
        services.AddSingleton(new ExecutionDispatchCallbackRegistry());
        services.AddSingleton<IDatabaseAvailability>(NodePilot.TestCommons.TestDatabaseAvailability.Available);
        services.AddSingleton<IWorkflowConcurrencyGate>(concurrency);
        services.AddScoped<ExecutionDispatchService>();
        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
            await db.Database.EnsureCreatedAsync();
            var workflow = new Workflow { Id = Guid.NewGuid(), Name = "Capacity", DefinitionJson = "{}" };
            db.Workflows.Add(workflow);
            await db.SaveChangesAsync();
            var dispatcher = scope.ServiceProvider.GetRequiredService<ExecutionDispatchService>();
            for (var i = 0; i < 5; i++)
                await dispatcher.DispatchAsync(new WorkflowDispatchIntent(workflow.Id, "manual", null), CancellationToken.None);
        }
        var worker = new ExecutionDispatchWorker(provider.GetRequiredService<IServiceScopeFactory>(), signal,
            Options.Create(new ExecutionDispatchOptions { WorkerCount = 2 }), cluster, concurrency,
            NullLogger<ExecutionDispatchWorker>.Instance, NodePilot.TestCommons.TestDatabaseAvailability.Available, new ExecutionDispatchHold());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await firstWave.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
                (await db.ExecutionDispatchOutbox.CountAsync(x => x.AttemptCount == 0)).Should().Be(3);
            }
            release.Release();
            await nextStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            calls.Should().Be(3);
        }
        finally
        {
            release.Release(5);
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableWorker_PollsPersistedItemsAndHonorsInteractivePriority()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var cluster = new NodePilot.Engine.Cluster.SingleNodeClusterStateProvider();
        var signal = new ExecutionDispatchSignal();
        var callbacks = new ExecutionDispatchCallbackRegistry();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        ServiceProvider? provider = null;

        var engine = new Mock<IWorkflowEngine>();
        engine.Setup(candidate => candidate.ExecuteAsync(
                It.IsAny<Workflow>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
                It.IsAny<Dictionary<string, string>?>(), It.IsAny<int?>(), It.IsAny<bool>(),
                It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<Guid?>(),
                It.IsAny<bool>()))
            .Returns(async (Workflow workflow, string _, CancellationToken _, Dictionary<string, string>? _,
                int? _, bool _, Guid? _, Guid? _, int _, Guid? executionId, bool _) =>
            {
                order.Enqueue(executionId!.Value);
                await using var updateScope = provider!.CreateAsyncScope();
                var updateDb = updateScope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
                await ExecutionStateLifecycle.TrySetTerminalAsync(
                    updateDb.WorkflowExecutions.Where(item => item.Id == executionId.Value),
                    ExecutionStatus.Succeeded, DateTime.UtcNow, null, null, CancellationToken.None);
                if (order.Count == 2) completed.TrySetResult();
                return new WorkflowExecution
                {
                    Id = executionId.Value,
                    WorkflowId = workflow.Id,
                    Status = ExecutionStatus.Succeeded,
                };
            });

        var concurrencyGate = new NodePilot.Engine.Activities.InMemoryWorkflowConcurrencyGate();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<NodePilotDbContext>(options => options.UseSqlite(connection));
        services.AddSingleton<IWorkflowEngine>(engine.Object);
        services.AddSingleton<IClusterStateProvider>(cluster);
        services.AddSingleton<IMaintenanceWindowEvaluator>(
            NodePilot.TestCommons.StubMaintenanceWindowEvaluator.AllowAll);
        services.AddSingleton(new OutputRedactor(null));
        services.AddSingleton(signal);
        services.AddSingleton(callbacks);
        services.AddSingleton<IDatabaseAvailability>(
            NodePilot.TestCommons.TestDatabaseAvailability.Available);
        services.AddSingleton<IWorkflowConcurrencyGate>(concurrencyGate);
        services.AddScoped<ExecutionDispatchService>();
        provider = services.BuildServiceProvider();
        await using var providerLifetime = provider;

        Guid normalId;
        Guid interactiveId;
        await using (var setupScope = provider.CreateAsyncScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
            await db.Database.EnsureCreatedAsync();
            var workflow = new Workflow
            {
                Id = Guid.NewGuid(), Name = "Priority", DefinitionJson = "{}", IsEnabled = true,
            };
            db.Workflows.Add(workflow);
            await db.SaveChangesAsync();
            var dispatcher = setupScope.ServiceProvider.GetRequiredService<ExecutionDispatchService>();
            normalId = (await dispatcher.DispatchAsync(
                new WorkflowDispatchIntent(workflow.Id, "manual", null),
                CancellationToken.None)).Id;
            interactiveId = (await dispatcher.DispatchAsync(
                new WorkflowDispatchIntent(workflow.Id, "manual", null,
                    Priority: ExecutionDispatchPriority.Interactive),
                CancellationToken.None)).Id;
        }

        var worker = new ExecutionDispatchWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            signal,
            Options.Create(new ExecutionDispatchOptions { WorkerCount = 1 }),
            cluster,
            concurrencyGate,
            NullLogger<ExecutionDispatchWorker>.Instance,
            NodePilot.TestCommons.TestDatabaseAvailability.Available, new ExecutionDispatchHold());
        using var stopCts = new CancellationTokenSource();
        await worker.StartAsync(stopCts.Token);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        order.Should().ContainInOrder(interactiveId, normalId);
        await using (var verifyScope = provider.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
            (await db.ExecutionDispatchOutbox.CountAsync()).Should().Be(0);
            (await db.WorkflowExecutions.CountAsync(item => item.Status == ExecutionStatus.Succeeded))
                .Should().Be(2);
        }

        await stopCts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// The claim query orders by CreatedAt, so a saturated workflow's queued rows sit at the
    /// head. Without the blocked-set filter they fill every candidate slot and the workflow
    /// behind them is never seen.
    /// </summary>
    [Fact]
    public async Task DurableWorker_BlockedWorkflow_DoesNotStarveOtherWorkflows()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var cluster = new NodePilot.Engine.Cluster.SingleNodeClusterStateProvider();
        var signal = new ExecutionDispatchSignal();
        var ran = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        ServiceProvider? provider = null;

        var engine = new Mock<IWorkflowEngine>();
        engine.Setup(candidate => candidate.ExecuteAsync(
                It.IsAny<Workflow>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
                It.IsAny<Dictionary<string, string>?>(), It.IsAny<int?>(), It.IsAny<bool>(),
                It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<Guid?>(),
                It.IsAny<bool>()))
            .Returns(async (Workflow workflow, string _, CancellationToken _, Dictionary<string, string>? _,
                int? _, bool _, Guid? _, Guid? _, int _, Guid? executionId, bool _) =>
            {
                ran.TrySetResult(workflow.Id);
                await using var updateScope = provider!.CreateAsyncScope();
                var updateDb = updateScope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
                await ExecutionStateLifecycle.TrySetTerminalAsync(
                    updateDb.WorkflowExecutions.Where(item => item.Id == executionId!.Value),
                    ExecutionStatus.Succeeded, DateTime.UtcNow, null, null, CancellationToken.None);
                return new WorkflowExecution
                {
                    Id = executionId!.Value, WorkflowId = workflow.Id, Status = ExecutionStatus.Succeeded,
                };
            });

        var concurrencyGate = new NodePilot.Engine.Activities.InMemoryWorkflowConcurrencyGate();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<NodePilotDbContext>(options => options.UseSqlite(connection));
        services.AddSingleton<IWorkflowEngine>(engine.Object);
        services.AddSingleton<IClusterStateProvider>(cluster);
        services.AddSingleton<IMaintenanceWindowEvaluator>(
            NodePilot.TestCommons.StubMaintenanceWindowEvaluator.AllowAll);
        services.AddSingleton(new OutputRedactor(null));
        services.AddSingleton(signal);
        services.AddSingleton(new ExecutionDispatchCallbackRegistry());
        services.AddSingleton<IDatabaseAvailability>(
            NodePilot.TestCommons.TestDatabaseAvailability.Available);
        services.AddSingleton<IWorkflowConcurrencyGate>(concurrencyGate);
        services.AddScoped<ExecutionDispatchService>();
        provider = services.BuildServiceProvider();
        await using var providerLifetime = provider;

        Guid blockedWorkflowId;
        Guid freeWorkflowId;
        await using (var setupScope = provider.CreateAsyncScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
            await db.Database.EnsureCreatedAsync();
            var blocked = new Workflow
            {
                Id = Guid.NewGuid(), Name = "Saturated", DefinitionJson = "{}", IsEnabled = true,
                MaxConcurrentExecutions = 1,
            };
            var free = new Workflow
            {
                Id = Guid.NewGuid(), Name = "Free", DefinitionJson = "{}", IsEnabled = true,
            };
            db.Workflows.AddRange(blocked, free);
            await db.SaveChangesAsync();
            blockedWorkflowId = blocked.Id;
            freeWorkflowId = free.Id;

            // Saturate the limited workflow, then queue a backlog of its runs ahead of the
            // other workflow's single run.
            concurrencyGate.TryAcquire(blockedWorkflowId, 1).Should().BeTrue();
            var dispatcher = setupScope.ServiceProvider.GetRequiredService<ExecutionDispatchService>();
            for (var i = 0; i < 8; i++)
            {
                await dispatcher.DispatchAsync(
                    new WorkflowDispatchIntent(blockedWorkflowId, "manual", null), CancellationToken.None);
            }
            await dispatcher.DispatchAsync(
                new WorkflowDispatchIntent(freeWorkflowId, "manual", null), CancellationToken.None);
        }

        var worker = new ExecutionDispatchWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            signal,
            Options.Create(new ExecutionDispatchOptions { WorkerCount = 1 }),
            cluster,
            concurrencyGate,
            NullLogger<ExecutionDispatchWorker>.Instance,
            NodePilot.TestCommons.TestDatabaseAvailability.Available, new ExecutionDispatchHold());
        using var stopCts = new CancellationTokenSource();
        await worker.StartAsync(stopCts.Token);

        (await ran.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(freeWorkflowId);

        await stopCts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);

        await using var verifyScope = provider.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
        // The saturated workflow's backlog is untouched and still queued.
        (await verifyDb.ExecutionDispatchOutbox.CountAsync(item => item.WorkflowId == blockedWorkflowId))
            .Should().Be(8);
    }

    /// <summary>
    /// The database dying mid-dispatch must not take the worker down with it. The failure handler
    /// answers a processing error with a second database write (releasing the lease); unguarded,
    /// that write threw out of the catch block, faulted the worker task and — because
    /// BackgroundServiceExceptionBehavior is deliberately StopHost — ended the API process,
    /// instead of shedding load and recovering as ADR 0011 requires.
    /// </summary>
    [Fact]
    public async Task DurableWorker_DatabaseDiesMidDispatch_WorkerKeepsRunning()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var cluster = new NodePilot.Engine.Cluster.SingleNodeClusterStateProvider();
        var signal = new ExecutionDispatchSignal();
        var callbacks = new ExecutionDispatchCallbackRegistry();
        var engineCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var engine = new Mock<IWorkflowEngine>();
        engine.Setup(candidate => candidate.ExecuteAsync(
                It.IsAny<Workflow>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
                It.IsAny<Dictionary<string, string>?>(), It.IsAny<int?>(), It.IsAny<bool>(),
                It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<Guid?>(),
                It.IsAny<bool>()))
            .Returns<Workflow, string, CancellationToken, Dictionary<string, string>?, int?, bool,
                Guid?, Guid?, int, Guid?, bool>((_, _, _, _, _, _, _, _, _, _, _) =>
            {
                // Kill the database first, so the failure handler's own write fails too.
                connection.Close();
                engineCalled.TrySetResult();
                throw new InvalidOperationException("engine blew up");
            });

        var concurrencyGate = new NodePilot.Engine.Activities.InMemoryWorkflowConcurrencyGate();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<NodePilotDbContext>(options => options.UseSqlite(connection));
        services.AddSingleton<IWorkflowEngine>(engine.Object);
        services.AddSingleton<IClusterStateProvider>(cluster);
        services.AddSingleton<IMaintenanceWindowEvaluator>(
            NodePilot.TestCommons.StubMaintenanceWindowEvaluator.AllowAll);
        services.AddSingleton(new OutputRedactor(null));
        services.AddSingleton(signal);
        services.AddSingleton(callbacks);
        services.AddSingleton<IDatabaseAvailability>(
            NodePilot.TestCommons.TestDatabaseAvailability.Available);
        services.AddSingleton<IWorkflowConcurrencyGate>(concurrencyGate);
        services.AddScoped<ExecutionDispatchService>();
        await using var provider = services.BuildServiceProvider();

        await using (var setupScope = provider.CreateAsyncScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
            await db.Database.EnsureCreatedAsync();
            var workflow = new Workflow
            {
                Id = Guid.NewGuid(), Name = "Doomed", DefinitionJson = "{}", IsEnabled = true,
            };
            db.Workflows.Add(workflow);
            await db.SaveChangesAsync();
            var dispatcher = setupScope.ServiceProvider.GetRequiredService<ExecutionDispatchService>();
            await dispatcher.DispatchAsync(
                new WorkflowDispatchIntent(workflow.Id, "manual", null), CancellationToken.None);
        }

        var worker = new ExecutionDispatchWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            signal,
            Options.Create(new ExecutionDispatchOptions { WorkerCount = 1 }),
            cluster,
            concurrencyGate,
            NullLogger<ExecutionDispatchWorker>.Instance,
            NodePilot.TestCommons.TestDatabaseAvailability.Available, new ExecutionDispatchHold());
        using var stopCts = new CancellationTokenSource();
        await worker.StartAsync(stopCts.Token);

        await engineCalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Long enough for the failure handler and at least one further poll to run.
        await Task.Delay(TimeSpan.FromSeconds(2));

        worker.ExecuteTask.Should().NotBeNull();
        worker.ExecuteTask!.IsFaulted.Should().BeFalse(
            "a faulted worker task stops the host under BackgroundServiceExceptionBehavior.StopHost");
        worker.ExecuteTask.IsCompleted.Should().BeFalse("the worker pool must still be polling");

        await stopCts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);
        await connection.DisposeAsync();
    }

    /// <summary>
    /// The last-resort back-off must wait on the stopping token. On CancellationToken.None an
    /// error in the final loop iteration holds shutdown for the full poll interval.
    /// </summary>
    [Fact]
    public async Task DurableWorker_UnexpectedLoopError_BacksOffOnTheStoppingToken()
    {
        var signal = new TokenRecordingDispatchSignal();
        var cluster = new Mock<IClusterStateProvider>();
        cluster.SetupGet(candidate => candidate.NodeId).Returns("test-node");
        // IsLeader is read on every poll once the database is servable, so every back-off the
        // worker performs comes from the last-resort catch.
        cluster.SetupGet(candidate => candidate.IsLeader)
            .Throws(new InvalidOperationException("cluster read blew up"));

        var services = new ServiceCollection();
        services.AddLogging();
        await using var provider = services.BuildServiceProvider();

        var worker = new ExecutionDispatchWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            signal,
            Options.Create(new ExecutionDispatchOptions { WorkerCount = 1 }),
            cluster.Object,
            new NodePilot.Engine.Activities.InMemoryWorkflowConcurrencyGate(),
            NullLogger<ExecutionDispatchWorker>.Instance,
            NodePilot.TestCommons.TestDatabaseAvailability.Available, new ExecutionDispatchHold());
        using var stopCts = new CancellationTokenSource();
        await worker.StartAsync(stopCts.Token);

        await signal.FirstWait.Task.WaitAsync(TimeSpan.FromSeconds(10));
        signal.LastToken.CanBeCanceled.Should().BeTrue(
            "the last-resort back-off must observe the stopping token, or shutdown waits a full poll interval");

        await stopCts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);
        worker.ExecuteTask!.Status.Should().Be(TaskStatus.RanToCompletion,
            "the cancelled back-off must be absorbed by the host-shutdown catch, not fault the worker");
    }

    /// <summary>
    /// The availability gate sits above the leader check, so a follower parks during an outage
    /// instead of polling a database that cannot answer.
    /// </summary>
    [Fact]
    public async Task DurableWorker_DatabaseUnavailable_ParksBeforeTheLeaderCheck()
    {
        var cluster = new Mock<IClusterStateProvider>();
        cluster.SetupGet(candidate => candidate.NodeId).Returns("test-node");
        cluster.SetupGet(candidate => candidate.IsLeader).Returns(false);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var availability = new Mock<IDatabaseAvailability>();
        availability.Setup(a => a.WaitUntilServableAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken token) =>
            {
                parked.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return true;
            });

        var services = new ServiceCollection();
        services.AddLogging();
        await using var provider = services.BuildServiceProvider();
        var worker = new ExecutionDispatchWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new ExecutionDispatchSignal(),
            Options.Create(new ExecutionDispatchOptions { WorkerCount = 1 }),
            cluster.Object,
            new NodePilot.Engine.Activities.InMemoryWorkflowConcurrencyGate(),
            NullLogger<ExecutionDispatchWorker>.Instance,
            availability.Object, new ExecutionDispatchHold());
        using var stopCts = new CancellationTokenSource();
        await worker.StartAsync(stopCts.Token);

        await parked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cluster.VerifyGet(candidate => candidate.IsLeader, Times.Never());

        await stopCts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// Records the token of every back-off. The worker loops, so later iterations rewrite
    /// <see cref="LastToken"/> with the same value.
    /// </summary>
    private sealed class TokenRecordingDispatchSignal : ExecutionDispatchSignal
    {
        public CancellationToken LastToken { get; private set; }

        public TaskCompletionSource FirstWait { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task WaitAsync(TimeSpan pollInterval, CancellationToken ct)
        {
            LastToken = ct;
            FirstWait.TrySetResult();
            return base.WaitAsync(pollInterval, ct);
        }
    }

    private sealed class ClaimObserver : DbCommandInterceptor
    {
        public int Calls;

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("NodePilot:ExecutionDispatchClaim", StringComparison.Ordinal))
                Interlocked.Increment(ref Calls);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class ControlledPollSignal : ExecutionDispatchSignal
    {
        private readonly SemaphoreSlim _ticks = new(0);
        public int Waiters;
        public TaskCompletionSource WaitEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? NextWait { get; set; }
        public override void Pulse() => _ticks.Release();

        public override async Task WaitAsync(TimeSpan pollInterval, CancellationToken ct)
        {
            Interlocked.Increment(ref Waiters);
            WaitEntered.TrySetResult();
            NextWait?.TrySetResult();
            try { await _ticks.WaitAsync(ct); }
            finally { Interlocked.Decrement(ref Waiters); }
        }
    }
}
