using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Scheduler;
using NodePilot.Scheduler.Sources;
using Xunit;

namespace NodePilot.Engine.Tests.Triggers;

/// <summary>
/// Black-box tests for <see cref="DatabaseTriggerSource"/>. Uses a real shared-cache
/// SQLite DB as the watch target so we can mutate the sentinel between polls and verify
/// OnFire semantics. Config validation paths are isolated and don't require the DB.
/// </summary>
public class DatabaseTriggerSourceTests
{
    private static JsonElement ParseConfig(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static IConfiguration EmptyConfig() =>
        new ConfigurationBuilder().AddInMemoryCollection().Build();

    private static IConfiguration PermissiveConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Trigger:Database:RequireConnectionRef"] = "false",
        })
        .Build();

    private static IConfiguration RequireRefConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Trigger:Database:RequireConnectionRef"] = "true",
        })
        .Build();

    private static IConfiguration WithRegisteredConnection(string name, string connStr) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Trigger:Database:Connections:{name}"] = connStr,
        })
        .Build();

    [Fact]
    public async Task StartAsync_Throws_WhenQueryMissing()
    {
        var src = new DatabaseTriggerSource(NullLogger<DatabaseTriggerSource>.Instance, EmptyConfig());
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig("""{"connectionString":"DataSource=:memory:"}"""),
            OnFire = _ => Task.CompletedTask,
        };

        var act = () => src.StartAsync(ctx, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'query' is required*");
    }

    [Fact]
    public async Task StartAsync_Throws_WhenNeitherConnectionStringNorRefProvided()
    {
        var src = new DatabaseTriggerSource(NullLogger<DatabaseTriggerSource>.Instance, EmptyConfig());
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig("""{"query":"SELECT 1"}"""),
            OnFire = _ => Task.CompletedTask,
        };

        var act = () => src.StartAsync(ctx, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*either 'connectionRef'*");
    }

    [Fact]
    public async Task StartAsync_Throws_WhenQueryContainsTemplate()
    {
        // H-1 (security audit 2026-05-15): the trigger fires before any workflow run,
        // so {{var}} placeholders have no context to substitute. A literal placeholder
        // would either break the DB syntax at runtime or — if a future engine grows
        // pre-fire resolution — turn into an injection vector. Reject at registration time.
        var src = new DatabaseTriggerSource(NullLogger<DatabaseTriggerSource>.Instance, PermissiveConfig());
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig("""{"connectionString":"DataSource=:memory:","query":"SELECT MAX(Id) FROM T WHERE Tag = {{globals.WATCH_TAG}}"}"""),
            OnFire = _ => Task.CompletedTask,
        };

        var act = () => src.StartAsync(ctx, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*{{...}} templates*");
    }

    [Fact]
    public async Task StartAsync_Throws_WhenInlineConnectionUsedButRequireRefIsTrue()
    {
        var src = new DatabaseTriggerSource(NullLogger<DatabaseTriggerSource>.Instance, RequireRefConfig());
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig("""{"connectionString":"DataSource=:memory:","query":"SELECT 1"}"""),
            OnFire = _ => Task.CompletedTask,
        };

        var act = () => src.StartAsync(ctx, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*RequireConnectionRef=true*");
    }

    [Fact]
    public async Task StartAsync_Throws_WhenInlineConnectionUsedAndRequireRefIsMissing()
    {
        var src = new DatabaseTriggerSource(NullLogger<DatabaseTriggerSource>.Instance, EmptyConfig());
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig("""{"connectionString":"DataSource=:memory:","query":"SELECT 1"}"""),
            OnFire = _ => Task.CompletedTask,
        };

        var act = () => src.StartAsync(ctx, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*RequireConnectionRef=true*");
    }

    [Fact]
    public async Task StartAsync_AllowsInlineConnection_WhenRequireRefIsExplicitlyFalse()
    {
        var dbName = "trg-inline-" + Guid.NewGuid().ToString("N");
        var connStr = $"DataSource={dbName};Mode=Memory;Cache=Shared";
        await using var holder = new SqliteConnection(connStr);
        await holder.OpenAsync();
        await using (var ddl = holder.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE Marker (Id INTEGER PRIMARY KEY); INSERT INTO Marker VALUES (1);";
            await ddl.ExecuteNonQueryAsync();
        }

        var src = new DatabaseTriggerSource(NullLogger<DatabaseTriggerSource>.Instance, PermissiveConfig());
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig($$"""{"connectionString":"{{connStr}}","provider":"sqlite","query":"SELECT MAX(Id) FROM Marker","pollingIntervalSeconds":5}"""),
            OnFire = _ => Task.CompletedTask,
        };

        await src.StartAsync(ctx, CancellationToken.None);
        await src.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_Throws_WhenConnectionRefIsNotRegistered()
    {
        var src = new DatabaseTriggerSource(NullLogger<DatabaseTriggerSource>.Instance, EmptyConfig());
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig("""{"connectionRef":"GhostRef","query":"SELECT 1"}"""),
            OnFire = _ => Task.CompletedTask,
        };

        var act = () => src.StartAsync(ctx, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*connectionRef 'GhostRef' is not defined*");
    }

    [Fact]
    public async Task StartAsync_AcceptsRegisteredConnectionRef_AndStartsPolling()
    {
        // Use a shared-cache sqlite DB so the source's poll connection sees the same data as
        // the test setup. Plain DataSource=:memory: gives each connection its own fresh DB.
        var dbName = "trg-ref-" + Guid.NewGuid().ToString("N");
        var connStr = $"DataSource={dbName};Mode=Memory;Cache=Shared";

        // Hold one connection open for the duration so the shared in-memory DB persists.
        await using var holder = new SqliteConnection(connStr);
        await holder.OpenAsync();
        await using (var ddl = holder.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE Marker (Id INTEGER PRIMARY KEY); INSERT INTO Marker VALUES (1);";
            await ddl.ExecuteNonQueryAsync();
        }

        var src = new DatabaseTriggerSource(
            NullLogger<DatabaseTriggerSource>.Instance,
            WithRegisteredConnection("Marker", connStr));
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig("""{"connectionRef":"Marker","provider":"sqlite","query":"SELECT MAX(Id) FROM Marker","pollingIntervalSeconds":5}"""),
            OnFire = _ => Task.CompletedTask,
        };

        await src.StartAsync(ctx, CancellationToken.None);
        await src.DisposeAsync();
    }

    [Fact]
    public async Task PollLoop_FiresOnce_WhenSentinelChangesBetweenPolls()
    {
        var dbName = "trg-fire-" + Guid.NewGuid().ToString("N");
        var connStr = $"DataSource={dbName};Mode=Memory;Cache=Shared";
        await using var holder = new SqliteConnection(connStr);
        await holder.OpenAsync();
        await using (var ddl = holder.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE Q (Id INTEGER PRIMARY KEY AUTOINCREMENT, V TEXT); INSERT INTO Q (V) VALUES ('a');";
            await ddl.ExecuteNonQueryAsync();
        }

        var fires = new List<Dictionary<string, string>>();
        var fireGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // pollingIntervalSeconds is clamped to a 5s minimum by the shared settings. We use the
        // OnPollCompletedForTest hook to wait deterministically until the first poll
        // has seeded lastSentinel — mutating the table only AFTER that — so the
        // total wall time is dominated by a single 5s poll-interval, not by a
        // pessimistic 7s sleep that runs even when the poll completed in 50ms.
        var src = new DatabaseTriggerSource(
            NullLogger<DatabaseTriggerSource>.Instance,
            PermissiveConfig());

        var firstPollDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        src.OnPollCompletedForTest = () => firstPollDone.TrySetResult();

        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig($$"""{"connectionString":"{{connStr}}","provider":"sqlite","query":"SELECT MAX(Id) FROM Q","pollingIntervalSeconds":5}"""),
            OnFire = parameters =>
            {
                lock (fires) fires.Add(parameters);
                fireGate.TrySetResult();
                return Task.CompletedTask;
            },
        };

        try
        {
            await src.StartAsync(ctx, TestContext.Current.CancellationToken);

            // Mutate only after the first poll has seeded the sentinel.
            await firstPollDone.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            await using (var insert = holder.CreateCommand())
            {
                insert.CommandText = "INSERT INTO Q (V) VALUES ('b');";
                await insert.ExecuteNonQueryAsync();
            }

            await fireGate.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
        finally { await src.DisposeAsync(); }

        fires.Should().HaveCount(1);
        fires[0].Should().ContainKey("dbSentinel");
        fires[0].Should().ContainKey("dbPrevious");
        fires[0]["dbSentinel"].Should().NotBe(fires[0]["dbPrevious"]);
    }

    [Fact]
    public async Task PollLoop_BinarySentinel_FiresOnContentChangeOnly()
    {
        var connStr = $"DataSource=trg-binary-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var holder = new SqliteConnection(connStr);
        await holder.OpenAsync(TestContext.Current.CancellationToken);
        async Task Exec(string sql)
        {
            await using var cmd = holder.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        await Exec("CREATE TABLE Q (V BLOB); INSERT INTO Q VALUES (X'01AB');");

        var fires = new System.Collections.Concurrent.ConcurrentQueue<Dictionary<string, string>>();
        var saved = new System.Collections.Concurrent.ConcurrentQueue<TriggerCheckpoint>();
        using var polls = new SemaphoreSlim(0);
        await using var src = new DatabaseTriggerSource(
            NullLogger<DatabaseTriggerSource>.Instance, PermissiveConfig())
        {
            OnPollCompletedForTest = () => polls.Release(),
        };
        async Task NextPoll() =>
            (await polls.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();

        await src.StartAsync(new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig($$"""{"connectionString":"{{connStr}}","provider":"sqlite","query":"SELECT V FROM Q","pollingIntervalSeconds":5}"""),
            OnFire = parameters => { fires.Enqueue(parameters); return Task.CompletedTask; },
            // The checkpoint an older version stored for any binary value.
            ReadCheckpoint = () => Task.FromResult<TriggerCheckpoint?>(new TriggerCheckpoint("System.Byte[]", "prev")),
            SaveCheckpoint = cp => { saved.Enqueue(cp); return Task.FromResult(true); },
        }, TestContext.Current.CancellationToken);

        await NextPoll();
        fires.Should().BeEmpty("the first poll only takes the current value as the baseline");
        saved.Should().ContainSingle().Which.Position.Should().Be("0x01AB");

        await Exec("UPDATE Q SET V = X'01AC';");
        await NextPoll();
        await NextPoll();

        var fire = fires.Should().ContainSingle("the second poll after the change sees the same value").Subject;
        fire["dbSentinel"].Should().Be("0x01AC");
        fire["dbPrevious"].Should().Be("0x01AB");
    }

    [Fact]
    public async Task DisposeAsync_StopsPollLoop_GracefullyWithoutPriorStart()
    {
        var src = new DatabaseTriggerSource(NullLogger<DatabaseTriggerSource>.Instance, EmptyConfig());

        // Should not throw even though StartAsync was never called.
        await src.DisposeAsync();
    }

    // ---- liveness ----

    [Fact]
    public async Task Health_IsHealthy_WhilePollLoopRuns()
    {
        var dbName = "trg-health-" + Guid.NewGuid().ToString("N");
        var connStr = $"DataSource={dbName};Mode=Memory;Cache=Shared";
        await using var holder = new SqliteConnection(connStr);
        await holder.OpenAsync();
        await using (var ddl = holder.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE Marker (Id INTEGER PRIMARY KEY); INSERT INTO Marker VALUES (1);";
            await ddl.ExecuteNonQueryAsync();
        }

        var src = new DatabaseTriggerSource(
            NullLogger<DatabaseTriggerSource>.Instance,
            WithRegisteredConnection("Marker", connStr));
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig("""{"connectionRef":"Marker","provider":"sqlite","query":"SELECT MAX(Id) FROM Marker","pollingIntervalSeconds":5}"""),
            OnFire = _ => Task.CompletedTask,
        };

        await src.StartAsync(ctx, CancellationToken.None);
        try
        {
            src.Health.IsHealthy.Should().BeTrue();
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task Health_IsHealthy_AfterDispose()
    {
        // The poll loop is completed after disposal, which the liveness check must not read as a
        // fault — the orchestrator disposes on its own teardown paths (leadership loss, shutdown,
        // config change) and would otherwise try to re-register everything it just tore down.
        var src = new DatabaseTriggerSource(NullLogger<DatabaseTriggerSource>.Instance, EmptyConfig());

        await src.DisposeAsync();

        src.Health.IsHealthy.Should().BeTrue();
    }

    [Fact]
    public async Task PollLoop_WhenSentinelMovedWhileDown_RebaselinesInsteadOfFiring()
    {
        // A stored sentinel that no longer matches means the value changed while this source was
        // not running. That is a missed window, and missed windows are never replayed — the first
        // successful poll takes the current value as the new baseline instead of firing.
        var dbName = "trg-rebaseline-" + Guid.NewGuid().ToString("N");
        var connStr = $"DataSource={dbName};Mode=Memory;Cache=Shared";
        await using var holder = new SqliteConnection(connStr);
        await holder.OpenAsync();
        await using (var ddl = holder.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE Q (Id INTEGER PRIMARY KEY AUTOINCREMENT, V TEXT); INSERT INTO Q (V) VALUES ('a');";
            await ddl.ExecuteNonQueryAsync();
        }

        var fires = 0;
        var saved = new List<TriggerCheckpoint>();
        var src = new DatabaseTriggerSource(
            NullLogger<DatabaseTriggerSource>.Instance, PermissiveConfig());
        var firstPollDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        src.OnPollCompletedForTest = () => firstPollDone.TrySetResult();

        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig($$"""{"connectionString":"{{connStr}}","provider":"sqlite","query":"SELECT MAX(Id) FROM Q","pollingIntervalSeconds":5}"""),
            OnFire = _ => Task.CompletedTask,
            OnDurableFire = _ => { Interlocked.Increment(ref fires); return Task.FromResult(true); },
            // Stored sentinel is stale: the table has moved on since it was written.
            ReadCheckpoint = () => Task.FromResult<TriggerCheckpoint?>(
                new TriggerCheckpoint("-1", "prev")),
            SaveCheckpoint = cp => { lock (saved) saved.Add(cp); return Task.FromResult(true); },
        };

        await src.StartAsync(ctx, CancellationToken.None);
        var completed = await Task.WhenAny(firstPollDone.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        completed.Should().Be(firstPollDone.Task);
        await src.DisposeAsync();

        Volatile.Read(ref fires).Should().Be(0, "the change happened while the source was down");
        saved.Should().ContainSingle().Which.Position.Should().Be("1",
            "the current value becomes the new baseline");
    }

    [Fact]
    public async Task PollLoop_PollsKeepFailing_ReportsThemUntilOneSucceeds()
    {
        var connStr = $"DataSource=trg-failing-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var holder = new SqliteConnection(connStr);
        await holder.OpenAsync(TestContext.Current.CancellationToken);
        async Task Exec(string sql)
        {
            await using var cmd = holder.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        using var polls = new SemaphoreSlim(0);
        await using var src = new DatabaseTriggerSource(
            NullLogger<DatabaseTriggerSource>.Instance, PermissiveConfig())
        {
            OnPollCompletedForTest = () => polls.Release(),
        };
        async Task NextPoll() =>
            (await polls.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();

        // The table does not exist yet, so every poll fails.
        await src.StartAsync(new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig($$"""{"connectionString":"{{connStr}}","provider":"sqlite","query":"SELECT V FROM Q","pollingIntervalSeconds":5}"""),
            OnFire = _ => Task.CompletedTask,
        }, TestContext.Current.CancellationToken);

        await NextPoll();
        src.PollFailure.Should().BeNull("a single failed poll can be a brief network problem");
        await NextPoll();
        src.PollFailure!.ConsecutiveFailures.Should().Be(2);
        src.PollFailure.Reason.Should().Contain("no such table").And.NotContain(connStr);
        src.Health.IsHealthy.Should().BeTrue("a restart would drop a change that is still to be delivered");

        await Exec("CREATE TABLE Q (V TEXT); INSERT INTO Q VALUES ('idle');");
        await NextPoll();
        src.PollFailure.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PollLoop_DeliveryFailsAndValueChangesBack_DeliversTheObservedChangeOnce(bool deliveryThrows)
    {
        var connStr = $"DataSource=trg-pending-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var holder = new SqliteConnection(connStr);
        await holder.OpenAsync(TestContext.Current.CancellationToken);
        async Task Exec(string sql)
        {
            await using var cmd = holder.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        await Exec("CREATE TABLE Q (V TEXT); INSERT INTO Q VALUES ('idle');");

        var attempts = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var admitted = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var available = false;
        using var polls = new SemaphoreSlim(0);
        await using var src = new DatabaseTriggerSource(
            NullLogger<DatabaseTriggerSource>.Instance, PermissiveConfig())
        {
            OnPollCompletedForTest = () => polls.Release(),
        };
        async Task NextPoll() =>
            (await polls.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();

        await src.StartAsync(new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = ParseConfig($$"""{"connectionString":"{{connStr}}","provider":"sqlite","query":"SELECT V FROM Q","pollingIntervalSeconds":5}"""),
            OnFire = _ => Task.CompletedTask,
            OnDurableFire = signal =>
            {
                attempts.Enqueue(signal);
                if (Volatile.Read(ref available))
                {
                    admitted.Enqueue(signal);
                    return Task.FromResult(true);
                }
                return deliveryThrows
                    ? Task.FromException<bool>(new TimeoutException("synthetic outage"))
                    : Task.FromResult(false);
            },
            ReadCheckpoint = () => Task.FromResult<TriggerCheckpoint?>(new TriggerCheckpoint("idle", "v0")),
        }, TestContext.Current.CancellationToken);

        await NextPoll();
        await Exec("UPDATE Q SET V = 'order-1';");
        await NextPoll();
        attempts.Should().ContainSingle("the change is detected, but its start fails");

        await Exec("UPDATE Q SET V = 'idle';");
        Volatile.Write(ref available, true);
        await NextPoll();
        await NextPoll();

        admitted.Select(s => (s.Parameters["dbPrevious"], s.Parameters["dbSentinel"]))
            .Should().Equal(("idle", "order-1"), ("order-1", "idle"));
        admitted.First().EventKey.Should().Be(attempts.First().EventKey,
            "a repeated delivery must be recognisable as the same event");
    }
}
