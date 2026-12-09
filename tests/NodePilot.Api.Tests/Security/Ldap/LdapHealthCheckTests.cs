using FluentAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NodePilot.Api.Security.Ldap;
using NodePilot.Api.HealthChecks;
using NodePilot.TestCommons;
using Xunit;

namespace NodePilot.Api.Tests.Security.Ldap;

public sealed class LdapHealthCheckTests
{
    [Fact]
    public async Task OneOfTwoEndpointsUnavailable_ReportsDegradedFailoverCapacity()
    {
        var adapter = new HealthAdapter(new LdapEndpointHealth(
            Healthy: true,
            Endpoint: "dc1.example.test:636",
            ErrorCode: "partial_endpoint_failure",
            Degraded: true,
            HealthyEndpoints: ["dc1.example.test:636"],
            FailedEndpoints: ["dc2.example.test:636"]));
        var options = new StaticOptionsMonitor<LdapOptions>(new LdapOptions { Enabled = true });
        var check = new LdapHealthCheck(adapter, options, new DependencyHealthProbeCache());

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Data["healthyEndpoints"].Should().BeEquivalentTo(new[] { "dc1.example.test:636" });
        result.Data["failedEndpoints"].Should().BeEquivalentTo(new[] { "dc2.example.test:636" });
    }

    [Fact]
    public async Task ConcurrentDirectoryChecks_ReuseOneLdapProbe()
    {
        var adapter = new HealthAdapter(new LdapEndpointHealth(Healthy: true, Endpoint: "dc1:636", ErrorCode: null));
        var options = new StaticOptionsMonitor<LdapOptions>(new LdapOptions { Enabled = true });
        using var cache = new DependencyHealthProbeCache();
        var checks = Enumerable.Range(0, 20)
            .Select(_ => new LdapHealthCheck(adapter, options, cache));

        var results = await Task.WhenAll(checks.Select(check =>
            check.CheckHealthAsync(new HealthCheckContext())));

        results.Should().OnlyContain(result => result.Status == HealthStatus.Healthy);
        adapter.HealthCalls.Should().Be(1);
    }

    private sealed class HealthAdapter(LdapEndpointHealth health) : ILdapConnectionAdapter
    {
        private int _healthCalls;
        public int HealthCalls => Volatile.Read(ref _healthCalls);

        public Task<LdapAuthResult?> AuthenticateAsync(string upn, string password, CancellationToken ct) =>
            Task.FromResult<LdapAuthResult?>(null);

        public Task<LdapEndpointHealth> CheckHealthAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _healthCalls);
            return Task.FromResult(health);
        }
    }
}
