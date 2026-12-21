using Microsoft.EntityFrameworkCore;
using NodePilot.Core.Enums;
using NodePilot.Core.Models;
using NodePilot.Data;

namespace NodePilot.Api.Security;

/// <summary>
/// What a change of directory groups does to a user's effective folder roles. Most directory
/// groups carry no NodePilot permission, so losing one is no reason to end sessions or jobs.
/// Application access and the global role are compared by the callers.
/// </summary>
internal readonly record struct DirectoryGrantChange(bool Changed, bool Reduced)
{
    /// <summary>
    /// Compares the folder roles before and after the group change. A role counts as the highest
    /// one granted on the folder or its ancestors, by a group or by the user's own grants, and never
    /// as more than the global role allows, as in <see cref="ResourceAuthorizationService"/>.
    /// </summary>
    public static async Task<DirectoryGrantChange> CompareAsync(
        NodePilotDbContext db,
        Guid userId,
        string authority,
        IReadOnlyCollection<string> oldGroups,
        IReadOnlyCollection<string> newGroups,
        UserRole oldGlobalRole,
        UserRole newGlobalRole,
        CancellationToken ct)
    {
        var before = ToPrincipals(authority, oldGroups);
        var after = ToPrincipals(authority, newGroups);
        var candidates = await db.SharedFolderPermissions.AsNoTracking()
            .Where(DirectoryGroupPrincipal.GrantPredicate(userId, before.Union(after).ToList()))
            .ToListAsync(ct);
        var grantsBefore = DirectoryGroupPrincipal.ExactMatches(candidates, before);
        var grantsAfter = DirectoryGroupPrincipal.ExactMatches(candidates, after);
        if (grantsBefore.Select(grant => grant.Id).ToHashSet()
            .SetEquals(grantsAfter.Select(grant => grant.Id)))
            return default;

        var parents = await db.SharedWorkflowFolders.AsNoTracking()
            .ToDictionaryAsync(folder => folder.Id, folder => folder.ParentFolderId, ct);
        var changed = false;
        var reduced = false;
        // A role can only change on or below a folder that carries one of these grants, and a
        // change below always shows on the granted folder too.
        foreach (var folderId in candidates.Select(grant => grant.FolderId).Distinct())
        {
            var oldRole = EffectiveRole(folderId, grantsBefore, parents, HighestUsableRole(oldGlobalRole));
            var newRole = EffectiveRole(folderId, grantsAfter, parents, HighestUsableRole(newGlobalRole));
            changed |= oldRole != newRole;
            reduced |= oldRole is not null && (newRole is null || newRole < oldRole);
        }
        return new DirectoryGrantChange(changed, reduced);
    }

    private static List<DirectoryGroupPrincipal> ToPrincipals(string authority, IEnumerable<string> groups) =>
        groups.Select(group => new DirectoryGroupPrincipal(authority, group)).ToList();

    // An operator cannot administer folders and a viewer can only read, whatever a grant says.
    private static SharedFolderRole HighestUsableRole(UserRole globalRole) => globalRole switch
    {
        UserRole.Admin => SharedFolderRole.FolderAdmin,
        UserRole.Operator => SharedFolderRole.FolderEditor,
        _ => SharedFolderRole.FolderViewer,
    };

    private static SharedFolderRole? EffectiveRole(
        Guid folderId,
        List<SharedFolderPermission> grants,
        Dictionary<Guid, Guid?> parents,
        SharedFolderRole highestUsable)
    {
        SharedFolderRole? role = null;
        Guid? current = folderId;
        for (var depth = 0; current is { } id && depth <= SharedWorkflowFolder.MaxDepth + 1; depth++)
        {
            foreach (var grant in grants)
                if (grant.FolderId == id && (role is null || grant.Role > role)) role = grant.Role;
            current = parents.GetValueOrDefault(id);
        }
        return role > highestUsable ? highestUsable : role;
    }
}
