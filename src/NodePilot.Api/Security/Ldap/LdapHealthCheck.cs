using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using NodePilot.Api.HealthChecks;

namespace NodePilot.Api.Security.Ldap;

public sealed class LdapHealthCheck(
    ILdapConnectionAdapter adapter,
    IOptionsMonitor<LdapOptions> options,
    DependencyHealthProbeCache cache,
    ActiveDirectoryAuthenticationConfiguration? activeConfiguration = null) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (!(activeConfiguration?.DirectorySyncEnabled
              ?? options.CurrentValue.Enabled))
            return HealthCheckResult.Healthy("LDAP disabled");
        return await cache.DirectoryAsync(async () =>
        {
            // The result is shared across callers; disconnecting one must not cancel the probe.
            var health = await adapter.CheckHealthAsync(CancellationToken.None);
            var data = new Dictionary<string, object>
            {
                ["endpoint"] = health.Endpoint ?? "unknown",
                ["errorCode"] = health.ErrorCode ?? "none",
                ["healthyEndpoints"] = health.HealthyEndpoints ?? [],
                ["failedEndpoints"] = health.FailedEndpoints ?? [],
            };
            if (health.Degraded)
                return HealthCheckResult.Degraded(
                    "LDAPS failover capacity is degraded", data: data);
            return health.Healthy
                ? HealthCheckResult.Healthy("LDAPS service bind succeeded", data)
                : HealthCheckResult.Unhealthy("LDAPS service bind failed", data: data);
        }, cancellationToken);
    }
}
