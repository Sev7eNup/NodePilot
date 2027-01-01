using System.Management.Automation.Runspaces;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NodePilot.Core.Agents;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Remote;
using NodePilot.Engine.Agents;
using NodePilot.Engine.PowerShell;
using Xunit;

namespace NodePilot.Engine.Tests.Remote;

/// <summary>
/// Behavior of the <see cref="WinRmSessionPool"/> under concurrent calls. We bypass the real
/// WinRM stack by swapping in a test subclass of <see cref="WinRmSessionFactory"/> that returns
/// a local runspace instead — the pool still sees real <see cref="WinRmSession"/> instances and
/// exercises its lease/throttle logic without any network traffic.
/// </summary>
public class WinRmSessionPoolTests
{
    [Fact]
    public async Task AgentMembers_ReleaseSessionCapacityBetweenDelegationBatches()
    {
        var (pool, factory) = BuildPool();
        await using var ownedPool = pool;
        var options = new Mock<IOptionsMonitor<AgentOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new AgentOptions());
        var machine = Machine();
        var credential = new Credential { Id = Guid.NewGuid(), Username = "team-reader" };
        var engine = Mock.Of<IPowerShellExecutionEngine>();
        var engines = new PowerShellEngineFactory(engine, engine, engine);
        var targets = Enumerable.Range(0, 6).Select(_ => new AgentTarget(machine, credential, false,
            pool, engines, options.Object, "team", NullLogger.Instance)).ToArray();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            foreach (var batch in targets.Chunk(3))
            {
                var results = await Task.WhenAll(batch.Select(t => t.ExecuteAsync("'read completed'", deadline.Token)));
                results.Should().OnlyContain(result => result == "read completed");
            }
            factory.CreateCount.Should().BeLessThanOrEqualTo(3,
                "finished members return their leases while the pool retains reusable connections");
        }
        finally
        {
            foreach (var target in targets) await target.DisposeAsync();
        }
    }

    /// <summary>
    /// Test factory: creates a local runspace on each call and counts how many times it was
    /// invoked — the pool still gets real <see cref="WinRmSession"/> instances without needing
    /// an actual WinRM server. A local runspace stands in for a WinRM connection with zero
    /// network use.
    /// </summary>
    private sealed class StubFactory : WinRmSessionFactory
    {
        public int CreateCount;

        public StubFactory() : base(Mock.Of<ICredentialStore>()) { }

        public override Task<IRemoteSession> CreateSessionAsync(ManagedMachine machine, Credential? credential, CancellationToken ct)
        {
            Interlocked.Increment(ref CreateCount);
            var rs = RunspaceFactory.CreateRunspace();
            rs.Open();
            return Task.FromResult<IRemoteSession>(new WinRmSession(rs, machine.Hostname));
        }
    }

    private static (WinRmSessionPool pool, StubFactory factory) BuildPool(
        IConfiguration? config = null, Microsoft.Extensions.Logging.ILogger<WinRmSessionPool>? logger = null)
    {
        var factory = new StubFactory();
        var services = new ServiceCollection();
        services.AddSingleton<WinRmSessionFactory>(factory);
        var sp = services.BuildServiceProvider();
        var pool = new WinRmSessionPool(
            sp.GetRequiredService<IServiceScopeFactory>(),
            config ?? new ConfigurationBuilder().AddInMemoryCollection().Build(),
            logger ?? NullLogger<WinRmSessionPool>.Instance);
        return (pool, factory);
    }

    private static ManagedMachine Machine(string hostname = "h.example.net") => new()
    {
        Id = Guid.NewGuid(),
        Name = "T",
        Hostname = hostname,
        WinRmPort = 5985,
        UseSsl = false,
    };

    [Fact]
    public async Task CreateSessionAsync_PerTargetSemaphore_BlocksBeyondConfiguredLimit()
    {
        // The core fix for the enterprise scalability gap: a 6th concurrent lease against the
        // same host may only start once a previous caller has disposed its session. Without this
        // throttle, all 6 connects would fire at the WinRM server simultaneously and blow past
        // its connection quota.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Remote:Pool:MaxConcurrentPerMachine"] = "5",
        }).Build();
        var (pool, factory) = BuildPool(config);
        await using var _ = pool;

        var machine = Machine();
        var leases = new List<IRemoteSession>();
        for (var i = 0; i < 5; i++)
            leases.Add(await pool.CreateSessionAsync(machine, null, CancellationToken.None));

        factory.CreateCount.Should().Be(5, "die ersten fünf Leases dürfen sofort durch");

        // The 6th lease must block until an existing lease is released.
        var sixthTask = pool.CreateSessionAsync(machine, null, CancellationToken.None);
        await Task.Delay(100);
        sixthTask.IsCompleted.Should().BeFalse("der 6. Caller muss durch das Per-Machine-Semaphor blockiert sein");

        await leases[0].DisposeAsync();
        var sixth = await sixthTask.WaitAsync(TimeSpan.FromSeconds(2));
        sixth.Should().NotBeNull();

        foreach (var s in leases.Skip(1))
            await s.DisposeAsync();
        await sixth.DisposeAsync();
    }

    [Fact]
    public async Task CreateSessionAsync_PerTargetSemaphore_DifferentMachinesShareNoBudget()
    {
        // Sanity check: the throttle is scoped *per* pool key (machine + credential +
        // transport). Two different hosts must each be able to use their own full budget.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Remote:Pool:MaxConcurrentPerMachine"] = "2",
        }).Build();
        var (pool, factory) = BuildPool(config);
        await using var _ = pool;

        var leases = new List<IRemoteSession>();
        leases.Add(await pool.CreateSessionAsync(Machine("a.example.net"), null, CancellationToken.None));
        leases.Add(await pool.CreateSessionAsync(Machine("a.example.net"), null, CancellationToken.None));
        leases.Add(await pool.CreateSessionAsync(Machine("b.example.net"), null, CancellationToken.None));
        leases.Add(await pool.CreateSessionAsync(Machine("b.example.net"), null, CancellationToken.None));

        factory.CreateCount.Should().Be(4);
        foreach (var s in leases) await s.DisposeAsync();
    }

    [Fact]
    public async Task CreateSessionAsync_OpenFailsAfterGateAcquired_ReleasesGate()
    {
        // If Open() crashes (e.g. the WinRM server is unreachable), the per-machine slot must
        // not stay stuck — otherwise a single failed connect would permanently block a quota
        // slot and leave every subsequent caller hanging.
        var failingFactory = new Mock<WinRmSessionFactory>(MockBehavior.Loose, Mock.Of<ICredentialStore>());
        failingFactory.Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential?>(), It.IsAny<CancellationToken>()))
                      .ThrowsAsync(new InvalidOperationException("connect refused"));

        var services = new ServiceCollection();
        services.AddSingleton(failingFactory.Object);
        var sp = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Remote:Pool:MaxConcurrentPerMachine"] = "1",
        }).Build();
        await using var pool = new WinRmSessionPool(
            sp.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<WinRmSessionPool>.Instance);

        var machine = Machine();

        // First attempt crashes.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => pool.CreateSessionAsync(machine, null, CancellationToken.None));

        // Second attempt must NOT hang — the slot must have been released after the failure.
        var secondAttempt = pool.CreateSessionAsync(machine, null, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => secondAttempt.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task CreateSessionAsync_PoolDisabled_BypassesThrottle()
    {
        // Opt-out path: disabling the pool (Remote:Pool:Enabled=false) also disables the
        // throttle. This lets NoOp tests / load tests scale up unlimited parallel calls
        // without any quota bookkeeping getting in the way.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Remote:Pool:Enabled"] = "false",
            ["Remote:Pool:MaxConcurrentPerMachine"] = "1",
        }).Build();
        var (pool, factory) = BuildPool(config);
        await using var _ = pool;

        var machine = Machine();
        var leases = new List<IRemoteSession>();
        for (var i = 0; i < 10; i++)
            leases.Add(await pool.CreateSessionAsync(machine, null, CancellationToken.None));

        factory.CreateCount.Should().Be(10, "ohne Pool gibt es auch keinen Throttle — Caller bekommt direkten Factory-Zugriff");
        foreach (var s in leases) await s.DisposeAsync();
    }

    [Fact]
    public async Task Return_PooledSession_ReusedOnNextCheckout()
    {
        // Reuse path: after Dispose, the session lands in the idle pool and is handed back on
        // the next checkout without reopening. Without this cache the whole point of pooling
        // would be lost — the auth handshake is the most expensive part of a connection.
        var (pool, factory) = BuildPool();
        await using var _ = pool;

        var machine = Machine();
        var first = await pool.CreateSessionAsync(machine, null, CancellationToken.None);
        await first.DisposeAsync();
        var second = await pool.CreateSessionAsync(machine, null, CancellationToken.None);

        factory.CreateCount.Should().Be(1, "die zweite Anforderung muss aus dem Pool bedient werden");
        await second.DisposeAsync();
    }

    [Fact]
    public async Task CreateSessionAsync_CallerCancelDuringWait_DoesNotLeakSlot()
    {
        // If a caller is cancelled while still waiting on the per-machine gate, the slot must
        // not be consumed — otherwise the quota counter would drift over time and eventually
        // cause a total stall. WaitAsync(ct) propagates OperationCanceledException BEFORE the
        // try/catch in CreateSessionAsync gets a chance to run.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Remote:Pool:MaxConcurrentPerMachine"] = "1",
        }).Build();
        var (pool, factory) = BuildPool(config);
        await using var _ = pool;

        var machine = Machine();
        var blocking = await pool.CreateSessionAsync(machine, null, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pool.CreateSessionAsync(machine, null, cts.Token));

        // The original lease is still alive, so the slot stays occupied. After it's released,
        // the next caller MUST go through immediately — the cancelled caller must not have
        // accidentally consumed the counter.
        await blocking.DisposeAsync();
        var nextTask = pool.CreateSessionAsync(machine, null, CancellationToken.None);
        var next = await nextTask.WaitAsync(TimeSpan.FromSeconds(2));
        await next.DisposeAsync();
    }

    // A local loopback runspace produces a real WinRmSession instance without touching the network
    // (see StubFactory).
    private static WinRmSession LiveSession(string host = "h.example.net")
    {
        var rs = RunspaceFactory.CreateRunspace();
        rs.Open();
        return new WinRmSession(rs, host);
    }

    private static WinRmSessionPool.PoolKey KeyFor(ManagedMachine m) =>
        new(m.Id, Guid.Empty, string.Empty, m.Hostname ?? string.Empty, m.WinRmPort, m.UseSsl);

    [Theory]
    [InlineData("password")]
    [InlineData("username")]
    [InlineData("domain")]
    public async Task CreateSessionAsync_AfterCredentialRotation_OpensAFreshSession(string rotatedField)
    {
        // The pool key carries a fingerprint of the credential, so a session opened under the
        // previous password, username or domain is never handed to a step that runs after the
        // credential was edited. The stale session stays idle until the TTL sweep closes it.
        var (pool, factory) = BuildPool();
        await using var _ = pool;
        var machine = Machine();
        var credentialId = Guid.NewGuid();
        var original = new Credential { Id = credentialId, Username = "svc", Domain = "CORP", EncryptedPassword = [1, 2, 3] };

        var first = await pool.CreateSessionAsync(machine, original, CancellationToken.None);
        await first.DisposeAsync();
        var reused = await pool.CreateSessionAsync(machine, original, CancellationToken.None);
        await reused.DisposeAsync();
        factory.CreateCount.Should().Be(1, "an unchanged credential reuses the parked session");

        var rotated = new Credential
        {
            Id = credentialId,
            Username = rotatedField == "username" ? "svc2" : original.Username,
            Domain = rotatedField == "domain" ? "CORP2" : original.Domain,
            EncryptedPassword = rotatedField == "password" ? [9, 9, 9] : original.EncryptedPassword,
        };
        var fresh = await pool.CreateSessionAsync(machine, rotated, CancellationToken.None);
        await fresh.DisposeAsync();

        factory.CreateCount.Should().Be(2, "the rotated credential must not reuse the old session");
    }

    [Fact]
    public async Task Return_SurplusBeyondIdleCap_DisposesSurplusSession()
    {
        // Idle-cap guard: the pool must not grow without bound. Once the idle slot for a given
        // key is full, a returned session is actually closed instead of being cached.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Remote:Pool:MaxConcurrentPerMachine"] = "1", // -> MaxIdlePerKey = max(1, default) = 1
        }).Build();
        var (pool, _) = BuildPool(config);
        await using var _p = pool;

        var machine = Machine();
        var key = KeyFor(machine);
        var s1 = LiveSession(machine.Hostname!);
        var s2 = LiveSession(machine.Hostname!);

        pool.Return(key, s1); // fits into the idle pool
        pool.Return(key, s2); // idle pool already at capacity -> actually disposed

        s1.IsAlive.Should().BeTrue("die erste Session bleibt für Reuse im Idle-Pool");
        s2.IsAlive.Should().BeFalse("die überzählige Session wird geschlossen statt gepoolt");
    }

    [Fact]
    public async Task Return_DeadSession_IsDisposedNotPooled()
    {
        // A session that's already dead (poisoned/closed) must never end up in the idle pool —
        // otherwise the next checkout would hand a dead runspace to a step.
        var (pool, factory) = BuildPool();
        await using var _p = pool;

        var machine = Machine();
        var key = KeyFor(machine);
        var dead = LiveSession(machine.Hostname!);
        dead.DisposeUnpooled();
        dead.IsAlive.Should().BeFalse();

        pool.Return(key, dead); // not-alive short-circuit: dispose it, don't enqueue it, don't throw

        // The next checkout must open a fresh session (the dead one was not pooled).
        var next = await pool.CreateSessionAsync(machine, null, CancellationToken.None);
        factory.CreateCount.Should().Be(1);
        await next.DisposeAsync();
    }

    [Fact]
    public async Task Return_CloseFails_IsLoggedInsteadOfSwallowed()
    {
        // The close runs synchronously inside Return; a failure must surface in the log, since
        // the remote shell then stays open until the server's idle timeout.
        var logger = new NodePilot.TestCommons.CapturingLogger<WinRmSessionPool>();
        var (pool, _) = BuildPool(logger: logger);
        var machine = Machine();
        var broken = LiveSession(machine.Hostname!);
        var runspace = (Runspace)typeof(WinRmSession)
            .GetField("_runspace", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(broken)!;
        typeof(WinRmSession).GetField("_runspace", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(broken, null); // makes the close throw
        await pool.DisposeAsync(); // a disposed pool closes every returned session

        pool.Return(KeyFor(machine), broken);

        logger.Entries.Should().ContainSingle(e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Exception != null);
        runspace.Dispose();
    }

    [Fact]
    public async Task Sweep_EvictsStaleIdleSessions()
    {
        // The TTL sweeper (timer-driven in production) closes idle sessions whose time in the
        // pool exceeds IdleTtl. Here we trigger it deterministically via the private Sweep()
        // entry point instead of waiting for the 15-second timer.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Remote:Pool:IdleTtlSeconds"] = "0", // Every returned session expires immediately.
        }).Build();
        var (pool, _) = BuildPool(config);
        await using var _p = pool;

        var machine = Machine();
        var session = LiveSession(machine.Hostname!);
        pool.Return(KeyFor(machine), session);
        session.IsAlive.Should().BeTrue("frisch zurückgelegt, noch nicht gesweept");

        await Task.Delay(50); // make sure the cutoff is strictly after ReturnedAt

        var sweep = typeof(WinRmSessionPool).GetMethod("Sweep", BindingFlags.NonPublic | BindingFlags.Instance)!;
        sweep.Invoke(pool, null);

        session.IsAlive.Should().BeFalse("abgelaufene Idle-Session wird vom Sweeper geschlossen");
    }

    [Fact]
    public async Task Sweep_AllSessionsEvicted_RemovesIdleQueuesAndPoolKeys()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Remote:Pool:IdleTtlSeconds"] = "0",
        }).Build();
        var (pool, _) = BuildPool(config);
        await using var _p = pool;

        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 12; i++)
        {
            var machine = Machine($"ephemeral-{i}.example.net");
            var session = await pool.CreateSessionAsync(machine, null, ct);
            await session.DisposeAsync();
        }

        await Task.Delay(50, ct);

        var sweep = typeof(WinRmSessionPool).GetMethod("Sweep", BindingFlags.NonPublic | BindingFlags.Instance)!;
        sweep.Invoke(pool, null);

        GetDictionaryCount(pool, "_idle").Should().Be(0,
            "empty idle queues for retired targets must not be retained after sweep");
        GetGateDictionaryCount(pool).Should().Be(0,
            "per-target gates with no checked-out sessions or waiters must be released after sweep");
    }

    [Fact]
    public async Task CreateSessionAsync_ConcurrentConnectionFailures_DoNotThrowObjectDisposedException()
    {
        var failingFactory = new Mock<WinRmSessionFactory>(MockBehavior.Loose, Mock.Of<ICredentialStore>());
        failingFactory.Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connect refused"));

        var services = new ServiceCollection();
        services.AddSingleton(failingFactory.Object);
        var sp = services.BuildServiceProvider();
        await using var pool = new WinRmSessionPool(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Remote:Pool:MaxConcurrentPerMachine"] = "3",
            }).Build(),
            NullLogger<WinRmSessionPool>.Instance);

        var machine = Machine();
        var ct = TestContext.Current.CancellationToken;
        const int workers = 2;
        const int calls = 4000;
        using var start = new Barrier(workers);
        var failures = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        await Task.WhenAll(Enumerable.Range(0, workers).Select(worker => Task.Run(async () =>
        {
            start.SignalAndWait(ct);
            for (var i = worker; i < calls; i += workers)
            {
                try
                {
                    await pool.CreateSessionAsync(machine, null, ct);
                    failures.Add(new Exception("the connection was expected to fail"));
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                }
            }
        }, ct)));

        failures.Should().HaveCount(calls);
        failures.Should().OnlyContain(ex => ex.GetType() == typeof(InvalidOperationException) && ex.Message == "connect refused",
            "gate teardown must not surface as ObjectDisposedException to concurrent callers");
        GetGateDictionaryCount(pool).Should().Be(0);
    }

    [Fact]
    public async Task CreateSessionAsync_CancelBeforeAcquire_RemovesUnusedPoolKey()
    {
        var (pool, _) = BuildPool();
        await using var _p = pool;

        var machine = Machine();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pool.CreateSessionAsync(machine, null, cts.Token));

        GetGateDictionaryCount(pool).Should().Be(0,
            "a cancelled wait that never acquired a lease must not leave an orphaned pool key");
    }

    [Fact]
    public async Task CreateSessionAsync_CancelWhileWaiting_DoesNotLeaveExtraPoolKey()
    {
        var slowFactory = new Mock<WinRmSessionFactory>(MockBehavior.Loose, Mock.Of<ICredentialStore>());
        slowFactory.Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential?>(), It.IsAny<CancellationToken>()))
            .Returns(async (ManagedMachine _, Credential? _, CancellationToken token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
                var rs = RunspaceFactory.CreateRunspace();
                rs.Open();
                return (IRemoteSession)new WinRmSession(rs, "held");
            });

        var services = new ServiceCollection();
        services.AddSingleton(slowFactory.Object);
        var sp = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Remote:Pool:MaxConcurrentPerMachine"] = "1",
        }).Build();
        await using var pool = new WinRmSessionPool(
            sp.GetRequiredService<IServiceScopeFactory>(),
            config,
            NullLogger<WinRmSessionPool>.Instance);

        var machine = Machine();
        await using var holder = await pool.CreateSessionAsync(machine, null, CancellationToken.None);

        using var waiterCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        waiterCts.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pool.CreateSessionAsync(machine, null, waiterCts.Token));

        GetGateDictionaryCount(pool).Should().Be(1,
            "the holder still owns the lone lease; only the cancelled waiter must not leave a second key");
        await holder.DisposeAsync();
        GetGateDictionaryCount(pool).Should().Be(1,
            "the holder returns its session to the idle pool under the same key");
    }

    [Fact]
    public async Task CreateSessionAsync_ConnectionFailure_RemovesUnusedPoolKey()
    {
        var failingFactory = new Mock<WinRmSessionFactory>(MockBehavior.Loose, Mock.Of<ICredentialStore>());
        failingFactory.Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connect refused"));

        var services = new ServiceCollection();
        services.AddSingleton(failingFactory.Object);
        var sp = services.BuildServiceProvider();
        await using var pool = new WinRmSessionPool(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().AddInMemoryCollection().Build(),
            NullLogger<WinRmSessionPool>.Instance);

        var machine = Machine();
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => pool.CreateSessionAsync(machine, null, ct));

        GetGateDictionaryCount(pool).Should().Be(0,
            "a gate created for a failed connect must be reclaimed once the waiter leaves");
    }

    private static int GetDictionaryCount(WinRmSessionPool pool, string fieldName)
    {
        var field = typeof(WinRmSessionPool).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!;
        var dict = (System.Collections.ICollection)field.GetValue(pool)!;
        return dict.Count;
    }

    private static int GetGateDictionaryCount(WinRmSessionPool pool)
    {
        foreach (var fieldName in new[] { "_keyStates", "_machineGates" })
        {
            var field = typeof(WinRmSessionPool).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
            if (field is not null)
                return ((System.Collections.ICollection)field.GetValue(pool)!).Count;
        }

        throw new InvalidOperationException("WinRmSessionPool gate dictionary field not found");
    }
}
