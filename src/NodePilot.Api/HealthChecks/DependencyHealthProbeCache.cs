using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace NodePilot.Api.HealthChecks;

/// <summary>
/// Shares a short-lived dependency result across anonymous health requests. A burst of
/// concurrent probes runs one database or directory operation instead of one per caller.
/// </summary>
public sealed class DependencyHealthProbeCache(TimeProvider? clock = null) : IDisposable
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Probe _ready = new(TimeSpan.FromSeconds(1));
    private readonly Probe _directory = new(TimeSpan.FromSeconds(3));

    public Task<HealthCheckResult> ReadyAsync(
        Func<Task<HealthCheckResult>> check, CancellationToken ct)
        => _ready.GetAsync(_clock, check, ct);

    public Task<HealthCheckResult> DirectoryAsync(
        Func<Task<HealthCheckResult>> check, CancellationToken ct)
        => _directory.GetAsync(_clock, check, ct);

    public void Dispose()
    {
        _ready.Dispose();
        _directory.Dispose();
    }

    private sealed class Probe(TimeSpan lifetime) : IDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private HealthCheckResult? _cached;
        private DateTimeOffset _validUntil;

        public async Task<HealthCheckResult> GetAsync(
            TimeProvider clock, Func<Task<HealthCheckResult>> check, CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (_cached is { } cached && clock.GetUtcNow() < _validUntil)
                    return cached;

                var result = await check();
                _cached = result;
                _validUntil = clock.GetUtcNow() + lifetime;
                return result;
            }
            finally
            {
                _gate.Release();
            }
        }

        public void Dispose() => _gate.Dispose();
    }
}
