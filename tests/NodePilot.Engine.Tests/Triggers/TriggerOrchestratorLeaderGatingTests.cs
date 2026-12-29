using FluentAssertions;
using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Scheduler;
using Xunit;

namespace NodePilot.Engine.Tests.Triggers;

/// <summary>
/// Verifies that <see cref="TriggerOrchestrator"/> obeys cluster leadership: a follower
/// node never registers trigger sources, never fires, and immediately tears down whatever
/// was active when leadership is lost.
/// </summary>
public sealed class TriggerOrchestratorLeaderGatingTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly NodePilotDbContext _db;
    private readonly ServiceProvider _services;

    public TriggerOrchestratorLeaderGatingTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddDbContext<NodePilotDbContext>(opts => opts.UseSqlite(_connection),
            ServiceLifetime.Transient);
        _services = services.BuildServiceProvider();

        _db = new NodePilotDbContext(new DbContextOptionsBuilder<NodePilotDbContext>()
            .UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    public async ValueTask DisposeAsync()
    {
        _db.Dispose();
        await _services.DisposeAsync();
        _connection.Dispose();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task SyncAsync_AsFollower_DoesNotTouchDb_ZeroSourcesActive()
    {
        // A workflow with a scheduleTrigger exists in the DB.
        _db.Workflows.Add(new Workflow
        {
            Id = Guid.NewGuid(),
            Name = "scheduled-job",
            DefinitionJson = """
            {"nodes":[{"id":"n1","data":{"activityType":"scheduleTrigger","config":{"cronExpression":"0 0 * * * ? *"}}}],"edges":[]}
            """,
            IsEnabled = true,
            Version = 1
        });
        _db.SaveChanges();

        var orchestrator = new TriggerOrchestrator(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _services,
            new FollowerCluster(),
            NullLogger<TriggerOrchestrator>.Instance,
            NodePilot.TestCommons.TestDatabaseAvailability.Available,
            new TriggerHealthRegistry());

        // Act — a sync tick on a follower must early-out and leave no sources registered.
        await orchestrator.SyncAsync(CancellationToken.None);

        var activeField = typeof(TriggerOrchestrator).GetField("_active",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var active = (System.Collections.IDictionary)activeField.GetValue(orchestrator)!;
        active.Count.Should().Be(0, "a follower must never register a trigger source");
    }

    [Fact]
    public async Task SyncAsync_AsFollower_LeavesTheLeadersHealthRowUntouched()
    {
        var lastBeat = DateTime.UtcNow.AddMinutes(-20);
        _db.SystemHealth.Add(new SystemHealthHeartbeat
        {
            ServiceName = "TriggerOrchestrator", LastHeartbeatAt = lastBeat,
            ExpectedIntervalSeconds = 30, Status = "degraded: 2 trigger(s) retrying",
        });
        await _db.SaveChangesAsync();
        // A beat from another test inside the debounce window would hide the write under test.
        SystemHealthWriter.ResetDebounceForTests();
        var orchestrator = new TriggerOrchestrator(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _services,
            new FollowerCluster(),
            NullLogger<TriggerOrchestrator>.Instance,
            NodePilot.TestCommons.TestDatabaseAvailability.Available,
            new TriggerHealthRegistry());

        await orchestrator.SyncAsync(CancellationToken.None);

        var row = await _db.SystemHealth.AsNoTracking().SingleAsync();
        row.Status.Should().Be("degraded: 2 trigger(s) retrying");
        row.LastHeartbeatAt.Should().BeCloseTo(lastBeat, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task FireAsync_AsFollower_IsNoOp()
    {
        var orchestrator = new TriggerOrchestrator(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _services,
            new FollowerCluster(),
            NullLogger<TriggerOrchestrator>.Instance,
            NodePilot.TestCommons.TestDatabaseAvailability.Available,
            new TriggerHealthRegistry());

        // Even if a source somehow fired (race during disposal), FireAsync must drop it
        // because the cluster gate flipped to follower.
        await orchestrator.FireAsync(Guid.NewGuid(), "scheduleTrigger", new Dictionary<string, string>());

        // No execution row was created.
        _db.WorkflowExecutions.Should().BeEmpty();
    }

    [Fact]
    public async Task LeadershipLoss_DuringDatabaseOutage_DisposesActiveSourcesImmediately()
    {
        var cluster = new MutableCluster();
        var orchestrator = new TriggerOrchestrator(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _services,
            cluster,
            NullLogger<TriggerOrchestrator>.Instance,
            NodePilot.TestCommons.TestDatabaseAvailability.Unavailable,
            new TriggerHealthRegistry());
        var source = new RecordingSource();
        var activeField = typeof(TriggerOrchestrator).GetField("_active",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var active = (ConcurrentDictionary<string, (ITriggerSource source, string configHash)>)
            activeField.GetValue(orchestrator)!;
        active["workflow:node"] = (source, "hash");

        await orchestrator.StartAsync(CancellationToken.None);
        cluster.LoseLeadership();

        await WaitForAsync(() => source.DisposeCalls > 0);
        await orchestrator.StopAsync(CancellationToken.None);

        source.DisposeCalls.Should().Be(1);
        active.Should().BeEmpty();
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
            await Task.Delay(10);
    }

    private sealed class FollowerCluster : IClusterStateProvider
    {
        public bool IsLeader => false;
        public string NodeId => "follower";
        public DateTime? LeaseExpiresAt => null;
        public long LeaseEpoch => 0;
        public DateTime? LastSuccessfulRenewAt => null;
        public event Action<long>? OnLeadershipAcquired { add { } remove { } }
        public event Action? OnLeadershipLost { add { } remove { } }
    }

    private sealed class MutableCluster : IClusterStateProvider
    {
        private bool _isLeader = true;
        public bool IsLeader => _isLeader;
        public string NodeId => "mutable";
        public DateTime? LeaseExpiresAt => DateTime.UtcNow.AddMinutes(1);
        public long LeaseEpoch => 7;
        public DateTime? LastSuccessfulRenewAt => DateTime.UtcNow;
        public event Action<long>? OnLeadershipAcquired;
        public event Action? OnLeadershipLost;

        public void LoseLeadership()
        {
            _isLeader = false;
            OnLeadershipLost?.Invoke();
        }
    }

    private sealed class RecordingSource : ITriggerSource
    {
        public string ActivityType => "test";
        public int DisposeCalls { get; private set; }
        public TriggerHealth Health => TriggerHealth.Healthy;
        public Task StartAsync(TriggerContext context, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return ValueTask.CompletedTask;
        }
    }
}
