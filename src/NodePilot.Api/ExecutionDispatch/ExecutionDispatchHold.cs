namespace NodePilot.Api.ExecutionDispatch;

/// <summary>
/// Keeps durable dispatch from starting runs while the Engine Switcher reconciles the workflow
/// allowlist after it started the service. The hold is a lease: it lapses unless the Switcher
/// extends it and never outlasts <see cref="MaxHold"/>, so a crashed Switcher leaves dispatch as
/// it is without a hold. Only a service start with <see cref="StartArgument"/> sets it.
/// </summary>
public sealed class ExecutionDispatchHold
{
    /// <summary>Service start parameter that sets the hold. Mirrored in the Switcher.</summary>
    public const string StartArgument = "--hold-dispatch";

    /// <summary>Custom service control code that extends the lease. Mirrored in the Switcher.</summary>
    public const int ExtendCommand = 200;

    /// <summary>Custom service control code that ends the hold. Mirrored in the Switcher.</summary>
    public const int ReleaseCommand = 201;

    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxHold = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private DateTimeOffset? _heldUntil;
    private DateTimeOffset _holdLimit;

    public ExecutionDispatchHold(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>True when the service start parameters ask for a hold.</summary>
    public static bool IsRequested(IEnumerable<string> startArguments) =>
        startArguments.Any(argument => string.Equals(argument, StartArgument, StringComparison.OrdinalIgnoreCase));

    /// <summary>True while the hold is set, not released and its lease has not lapsed.</summary>
    public bool IsHeld
    {
        get
        {
            lock (_gate)
                return _heldUntil is { } until && _time.GetUtcNow() < until;
        }
    }

    /// <summary>True when a set hold ended by lapsing rather than by a release.</summary>
    public bool Lapsed
    {
        get
        {
            lock (_gate)
                return _heldUntil is { } until && _time.GetUtcNow() >= until;
        }
    }

    public void Hold()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            _holdLimit = now + MaxHold;
            _heldUntil = now + Lease;
        }
    }

    /// <summary>Applies a custom service control code. Unknown codes are ignored.</summary>
    public void HandleCommand(int command)
    {
        if (command == ExtendCommand) Extend();
        else if (command == ReleaseCommand) Release();
    }

    /// <summary>Renews the lease of an active hold, capped at <see cref="MaxHold"/> after it was set.</summary>
    public void Extend()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (_heldUntil is not { } until || now >= until) return;
            var renewed = now + Lease;
            _heldUntil = renewed < _holdLimit ? renewed : _holdLimit;
        }
    }

    public void Release()
    {
        lock (_gate)
            _heldUntil = null;
    }
}
