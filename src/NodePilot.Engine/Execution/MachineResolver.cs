using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NodePilot.Core.Models;
using NodePilot.Data;

namespace NodePilot.Engine.Execution;

internal static class MachineResolver
{
    // Process-wide cache of "this string resolves to no registered machine" — i.e. callers
    // hit the ad-hoc fallback. Repeated lookups for the same unregistered name (e.g.
    // "localhost") skip the DB roundtrip instead of always returning nothing. TTL keeps the
    // cache from going stale when an operator registers a new machine while traffic is hot.
    // A registered machine is never cached, since EF tracking semantics require fresh
    // per-context entities.
    private static readonly ConcurrentDictionary<string, DateTime> _adHocCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan AdHocCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly Timer NegativeCacheSweeper = new(_ => PurgeExpiredNegativeCache());

    static MachineResolver()
    {
        // Expire negative lookups even when the same hostname is not queried again.
        var sweepSeconds = Math.Max(5, (int)AdHocCacheTtl.TotalSeconds / 2);
        NegativeCacheSweeper.Change(TimeSpan.FromSeconds(sweepSeconds), TimeSpan.FromSeconds(sweepSeconds));
    }

    /// <summary>
    /// Resolves a raw target machine value to a <see cref="ManagedMachine"/> instance.
    /// Supports: GUID lookup, hostname/name lookup, or ad-hoc machine from hostname.
    /// Returns null only if the input is empty. Throws <see cref="AmbiguousMachineTargetException"/>
    /// when the text matches more than one registered machine.
    /// Uses the supplied DbContext — callers from parallel step-paths pass a scope-local
    /// context to avoid racing on the engine's shared DbContext.
    /// </summary>
    internal static async Task<ManagedMachine?> ResolveAsync(
        NodePilotDbContext db, string? resolved, ILogger logger, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(resolved))
            return null;

        // Skip the DB roundtrip entirely when we recently confirmed this string maps to
        // no registered machine. The resulting ad-hoc machine is purely synthesized from
        // the hostname, so there's nothing to refresh from the database.
        if (_adHocCache.TryGetValue(resolved, out var expires))
        {
            if (expires > DateTime.UtcNow)
                return AdHoc(resolved);
            _adHocCache.TryRemove(resolved, out _);
        }

        // Direct GUID lookup
        if (Guid.TryParse(resolved, out var guid))
        {
            var found = await db.ManagedMachines.FindAsync(new object[] { guid }, ct);
            if (found is not null) return found;
        }

        // Lookup by hostname or name, case-insensitive on every provider: DNS names are, and the
        // negative cache above is too, so a case-only variation must not miss the registered
        // machine and fall back to the ad-hoc profile.
        var key = resolved.ToLowerInvariant();
        var matches = await db.ManagedMachines
            .Where(m => m.Hostname.ToLower() == key || m.Name.ToLower() == key)
            .Take(2)
            .ToListAsync(ct);

        if (matches.Count > 1)
        {
            throw new AmbiguousMachineTargetException(
                $"The target machine '{resolved}' matches more than one managed machine " +
                $"('{matches[0].Name}', '{matches[1].Name}') by hostname or name. The step was not run. " +
                "Target the machine by its ID, or give each machine a unique name and hostname.");
        }

        if (matches.Count == 1)
            return matches[0];

        // Not registered — build ad-hoc machine from hostname; remember the negative result
        // so the next 30 seconds of identical lookups skip the two SELECTs above.
        _adHocCache[resolved] = DateTime.UtcNow.Add(AdHocCacheTtl);
        logger.LogInformation("Machine '{Value}' not registered, using ad-hoc hostname", resolved);
        return AdHoc(resolved);
    }

    private static ManagedMachine AdHoc(string resolved) => new()
    {
        Id = Guid.Empty, // marker: ad-hoc
        Name = resolved,
        Hostname = resolved,
        WinRmPort = 5985,
        UseSsl = false,
    };

    /// <summary>
    /// Test/admin hook: drop the negative cache, e.g. after registering a new machine via
    /// the API so the next workflow step picks it up without waiting for the TTL.
    /// </summary>
    internal static void InvalidateCache() => _adHocCache.Clear();

    internal static void PurgeExpiredNegativeCache()
    {
        var now = DateTime.UtcNow;
        foreach (var (key, expires) in _adHocCache)
        {
            if (expires <= now)
                _adHocCache.TryRemove(key, out _);
        }
    }
}

/// <summary>A target text that matches several registered machines; the step fails without running.</summary>
internal sealed class AmbiguousMachineTargetException(string message) : InvalidOperationException(message);
