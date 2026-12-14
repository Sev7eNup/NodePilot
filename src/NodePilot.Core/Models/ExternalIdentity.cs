namespace NodePilot.Core.Models;

/// <summary>
/// A stable identity issued by an external authority. The authentication transport (LDAP
/// simple-bind or Windows Negotiate) is not part of the key: both expose the same Active
/// Directory account SID and therefore resolve to the same NodePilot user.
/// </summary>
public sealed class ExternalIdentity
{
    /// <summary>Canonical authority used for Active Directory identities.</summary>
    public const string ActiveDirectoryAuthority = "urn:nodepilot:identity:active-directory";

    /// <summary>
    /// Transitional authority for LDAP objectGUID values. A successful LDAP login replaces
/// this key with the canonical AD SID; it must never merge users.
    /// </summary>
    public const string LegacyLdapAuthority = "urn:nodepilot:identity:legacy-ldap-object-guid";

    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;

    /// <summary>
    /// Namespace that issued <see cref="Subject"/>. OIDC uses the issuer URI, Active Directory
    /// uses <see cref="ActiveDirectoryAuthority"/>.
    /// </summary>
    public string Authority { get; set; } = string.Empty;

    /// <summary>
    /// Immutable subject within <see cref="Authority"/>. Active Directory subjects are canonical
    /// user SIDs for both LDAP and Windows Negotiate.
    /// </summary>
    public string Subject { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Latest accepted group observation for this authority (OIDC, SCIM, AD sign-in or AD sync).
    /// </summary>
    public DateTime? GroupsObservedAt { get; set; }
}
