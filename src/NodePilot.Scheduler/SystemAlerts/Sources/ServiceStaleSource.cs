using Microsoft.EntityFrameworkCore;
using NodePilot.Core.Enums;
using NodePilot.Core.Models;
using NodePilot.Data;

namespace NodePilot.Scheduler.SystemAlerts.Sources;

/// <summary>
/// Per-service health source: one observation per background service, keyed by service name,
/// exposing <c>staleSeconds</c> (heartbeat age), <c>expectedIntervalSeconds</c> and
/// <c>overdue</c>, which compares the two. The preset uses <c>overdue</c>, because retention
/// services report hours apart; a policy can still set a fixed limit on <c>staleSeconds</c>.
/// </summary>
public sealed class ServiceStaleSource : ISystemAlertSource
{
    /// <summary>Same factor as the stale marker on the dashboard.</summary>
    private const int OverdueIntervalFactor = 3;
    /// <summary>Keeps services that report every few seconds from alerting on a short delay.</summary>
    private const int MinOverdueSeconds = 180;

    public string SourceId => "service-stale";

    public SystemAlertSourceDescriptor Describe() => new(
        SourceId, SystemAlertCategory.Health, SystemAlertScopeCapability.GlobalOnly, NotificationSeverity.Warning,
        Fields:
        [
            SystemAlertField.Of("staleSeconds", SystemAlertFieldType.Number, unit: "seconds"),
            SystemAlertField.Of("expectedIntervalSeconds", SystemAlertFieldType.Number, unit: "seconds"),
            SystemAlertField.Of("overdue", SystemAlertFieldType.Boolean),
        ],
        Parameters: [],
        Presets: [new SystemAlertPreset("stale", NotificationSeverity.Warning, 0, SystemAlertConditions.Unary("overdue", "isTrue"))]);

    public async Task<bool> IsAvailableAsync(NodePilotDbContext db, CancellationToken ct)
        => await db.SystemHealth.AsNoTracking().AnyAsync(ct);

    public async Task<IReadOnlyList<SystemAlertObservation>> ObserveAsync(NodePilotDbContext db, SystemAlertQuery query, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var rows = await db.SystemHealth.AsNoTracking()
            .Select(h => new { h.ServiceName, h.LastHeartbeatAt, h.ExpectedIntervalSeconds })
            .OrderBy(h => h.ServiceName)
            .ToListAsync(ct);

        return rows.Select(h =>
        {
            var staleSeconds = (long)Math.Max(0, (now - h.LastHeartbeatAt).TotalSeconds);
            var overdue = staleSeconds > Math.Max(MinOverdueSeconds, (long)h.ExpectedIntervalSeconds * OverdueIntervalFactor);
            return new SystemAlertObservation(SourceId, h.ServiceName, NotificationSeverity.Warning,
                $"Service heartbeat age: {h.ServiceName} ({staleSeconds}s)",
                $"Background service '{h.ServiceName}' last reported {staleSeconds}s ago (expected every {h.ExpectedIntervalSeconds}s).",
                "/",
                new Dictionary<string, object?>
                {
                    ["staleSeconds"] = staleSeconds,
                    ["expectedIntervalSeconds"] = (long)h.ExpectedIntervalSeconds,
                    ["overdue"] = overdue,
                },
                TargetMachine: null, SignalValue: staleSeconds);
        }).ToList();
    }
}
