namespace NodePilot.Api.Security.Ldap;

/// <summary>AD account state read from <c>userAccountControl</c>.</summary>
public enum LdapAccountStatus
{
    /// <summary>The attribute was missing or not an integer; the state is not verified.</summary>
    Unknown = 0,
    Active,
    Disabled,
}

public sealed record LdapDirectorySnapshot(
    string Subject,
    LdapAccountStatus AccountStatus,
    string Upn,
    string DisplayName,
    IReadOnlyList<string> GroupSids);

public sealed record LdapEndpointHealth(
    bool Healthy,
    string? Endpoint,
    string? ErrorCode,
    bool Degraded = false,
    IReadOnlyList<string>? HealthyEndpoints = null,
    IReadOnlyList<string>? FailedEndpoints = null);
