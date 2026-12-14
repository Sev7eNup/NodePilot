using NodePilot.Api.Security.Ldap;

namespace NodePilot.Api.Tests.TestSupport;

/// <summary>
/// Programmable <see cref="ILdapConnectionAdapter"/> so LDAP tests can script directory
/// verdicts deterministically without a real domain controller. Combines authenticate and
/// lookup fakes in one type: the authenticate side serves <see cref="Result"/> or throws per
/// the <c>Throw*</c> switches, the lookup side (background directory sync) serves
/// <see cref="Snapshot"/>/<see cref="Snapshots"/>.
/// </summary>
public sealed class FakeLdapConnectionAdapter : ILdapConnectionAdapter
{
    // --- AuthenticateAsync (interactive login) ---------------------------------------

    /// <summary>Verdict returned on bind; null models a clean credential rejection.</summary>
    public LdapAuthResult? Result { get; set; }

    /// <summary>Throw <see cref="LdapInfrastructureException"/> on authenticate (DC
    /// offline).</summary>
    public bool ThrowInfra { get; set; }

    /// <summary>Throw <see cref="LdapUserObjectNotFoundException"/> on authenticate.</summary>
    public bool ThrowUserObjectMissing { get; set; }

    /// <summary>Throw <see cref="OperationCanceledException"/> on authenticate.</summary>
    public bool ThrowCancellation { get; set; }

    /// <summary>Arbitrary exception thrown on authenticate; takes precedence over the
    /// switches.</summary>
    public Exception? ExceptionToThrow { get; set; }

    /// <summary>Number of authenticate attempts observed (lockout/breaker assertions).</summary>
    public int Calls { get; private set; }

    /// <summary>The UPN of the most recent authenticate attempt.</summary>
    public string? LastUpn { get; private set; }

    /// <summary>
    /// The password of the most recent authenticate attempt — the bind sees whatever the caller
    /// typed, so this is what proves a long AD passphrase arrives at the directory unshortened.
    /// </summary>
    public string? LastPassword { get; private set; }

    // --- LookupBySubjectAsync (background directory synchronization) -----------------

    /// <summary>Snapshot served for any subject without a <see cref="Snapshots"/> entry.</summary>
    public LdapDirectorySnapshot? Snapshot { get; set; }

    /// <summary>Per-subject snapshots; falls back to <see cref="Snapshot"/> on a miss.</summary>
    public IReadOnlyDictionary<string, LdapDirectorySnapshot?>? Snapshots { get; set; }

    /// <summary>Throw <see cref="LdapInfrastructureException"/> on lookup (sync-side
    /// outage).</summary>
    public bool ThrowInfrastructureOnLookup { get; set; }

    /// <summary>Hook invoked on every lookup to inject leadership changes mid-sync.</summary>
    public Action? OnLookup { get; set; }

    /// <summary>
    /// Async hook awaited on every lookup, after the sync pass started and before its
    /// snapshot is applied (e.g. a sign-in that commits a newer observation).
    /// </summary>
    public Func<Task>? OnLookupAsync { get; set; }

    public Task<LdapAuthResult?> AuthenticateAsync(string upn, string password, CancellationToken ct)
    {
        Calls++;
        LastUpn = upn;
        LastPassword = password;
        if (ExceptionToThrow is not null) throw ExceptionToThrow;
        if (ThrowCancellation) throw new OperationCanceledException(ct);
        if (ThrowUserObjectMissing)
            throw new LdapUserObjectNotFoundException("simulated missing userPrincipalName");
        if (ThrowInfra) throw new LdapInfrastructureException("simulated DC offline");
        return Task.FromResult(Result);
    }

    public async Task<LdapDirectorySnapshot?> LookupBySubjectAsync(string subject, CancellationToken ct)
    {
        OnLookup?.Invoke();
        if (OnLookupAsync is not null) await OnLookupAsync();
        if (ThrowInfrastructureOnLookup) throw new LdapInfrastructureException("offline");
        return Snapshots is not null && Snapshots.TryGetValue(subject, out var snapshot)
            ? snapshot
            : Snapshot;
    }
}
