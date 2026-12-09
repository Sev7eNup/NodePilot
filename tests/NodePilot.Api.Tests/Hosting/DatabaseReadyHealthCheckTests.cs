using System.Data.Common;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Api.Hosting;
using NodePilot.Api.HealthChecks;
using NodePilot.Data;
using NodePilot.Data.Availability;
using Xunit;

namespace NodePilot.Api.Tests.Hosting;

public sealed class DatabaseReadyHealthCheckTests
{
    [Fact]
    public async Task SharedReadinessResult_ExpiresAndRunsTheProbeAgain()
    {
        var clock = new ManualClock();
        using var cache = new DependencyHealthProbeCache(clock);
        var calls = 0;
        Task<HealthCheckResult> Probe()
        {
            calls++;
            return Task.FromResult(HealthCheckResult.Healthy());
        }

        await cache.ReadyAsync(Probe, TestContext.Current.CancellationToken);
        await cache.ReadyAsync(Probe, TestContext.Current.CancellationToken);
        calls.Should().Be(1);

        clock.Advance(TimeSpan.FromSeconds(2));
        await cache.ReadyAsync(Probe, TestContext.Current.CancellationToken);
        calls.Should().Be(2);
    }

    [Fact]
    public async Task ConcurrentReadinessChecks_ReuseOneDatabaseRoundTrip()
    {
        var availability = new DatabaseAvailabilityTracker(
            NullLogger<DatabaseAvailabilityTracker>.Instance);
        availability.MarkBootComplete();
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var counter = new ReadinessCommandCounter();
        var dbOptions = new DbContextOptionsBuilder<NodePilotDbContext>()
            .UseSqlite(connection).AddInterceptors(counter).Options;
        await using var db = new NodePilotDbContext(dbOptions);
        using var cache = new DependencyHealthProbeCache();
        var checks = Enumerable.Range(0, 20)
            .Select(_ => new DatabaseReadyHealthCheck(
                availability, db, new DatabaseAvailabilityOptions(), cache));

        var results = await Task.WhenAll(checks.Select(check =>
            check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)));

        results.Should().OnlyContain(result => result.Status == HealthStatus.Healthy);
        counter.Calls.Should().Be(1);
    }

    [Fact]
    public async Task CheckHealthAsync_Armed_ReturnsUnhealthyWithoutTouchingDatabase()
    {
        var availability = new DatabaseAvailabilityTracker(
            NullLogger<DatabaseAvailabilityTracker>.Instance);
        availability.MarkBootComplete();
        availability.Arm();
        await using var db = new NodePilotDbContext(
            new DbContextOptionsBuilder<NodePilotDbContext>().Options);
        var check = new DatabaseReadyHealthCheck(
            availability,
            db,
            new DatabaseAvailabilityOptions(),
            new DependencyHealthProbeCache());

        var result = await check.CheckHealthAsync(
            new HealthCheckContext(), TestContext.Current.CancellationToken);

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Contain("adjudicat");
        result.Exception.Should().BeNull("Armed readiness is answered from memory");
    }

    private sealed class ReadinessCommandCounter : DbCommandInterceptor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText == "SELECT 1") Interlocked.Increment(ref _calls);
            return new ValueTask<InterceptionResult<int>>(result);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
