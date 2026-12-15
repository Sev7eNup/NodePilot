using FluentAssertions;
using Microsoft.Extensions.Options;
using NodePilot.Api.Security;
using NodePilot.Api.Security.Ldap;
using NodePilot.Api.Security.Oidc;
using NodePilot.Core.Enums;
using NodePilot.Core.Models;
using NodePilot.TestCommons;
using Xunit;

namespace NodePilot.Api.Tests.Security;

public sealed class ExternalAuthorizationEvaluatorTests
{
    private const string Authority = "https://idp.example.test/tenant";
    private const string AllowedGroup = "nodepilot-users";

    [Fact]
    public async Task UnrelatedFreshGroup_DoesNotExtendStaleAllowedMembership()
    {
        await using var db = TestDbFactory.Create();
        var now = DateTime.UtcNow;
        var user = OidcUser(UserRole.Viewer);
        db.AddRange(user, Identity(user),
            Membership(user, AllowedGroup, now.AddMinutes(-16)),
            Membership(user, "unrelated-heartbeat", now));
        await db.SaveChangesAsync();

        var result = await Evaluator(db).EvaluateAsync(user, now, default);

        result.IsCurrent.Should().BeFalse();
        result.Reason.Should().Be("oidc_allowed_membership_stale_or_missing");
    }

    [Fact]
    public async Task StaleRoleMapping_DoesNotLeaveFreshAllowedUserAsAdmin()
    {
        await using var db = TestDbFactory.Create();
        var now = DateTime.UtcNow;
        var user = OidcUser(UserRole.Admin);
        db.AddRange(user, Identity(user),
            Membership(user, AllowedGroup, now),
            Membership(user, "nodepilot-admins", now.AddMinutes(-16)));
        await db.SaveChangesAsync();

        var result = await Evaluator(db).EvaluateAsync(user, now, default);

        result.IsCurrent.Should().BeFalse();
        result.EffectiveRole.Should().Be(UserRole.Viewer);
        result.Reason.Should().Be("oidc_effective_role_changed");
    }

    [Fact]
    public async Task FreshAllowedAndRoleMemberships_AreCurrentUntilEarliestExpiry()
    {
        await using var db = TestDbFactory.Create();
        var now = DateTime.UtcNow;
        var oldest = now.AddMinutes(-4);
        var user = OidcUser(UserRole.Admin);
        db.AddRange(user, Identity(user),
            Membership(user, AllowedGroup, oldest),
            Membership(user, "nodepilot-admins", now.AddMinutes(-2)));
        await db.SaveChangesAsync();

        var result = await Evaluator(db).EvaluateAsync(user, now, default);

        result.IsCurrent.Should().BeTrue();
        result.ValidUntil.Should().Be(oldest.AddMinutes(15));
    }

    [Fact]
    public async Task EvaluateAsync_AdSyncPassDueForEveryAcceptedConfiguration_IsCurrent()
    {
        await using var db = TestDbFactory.Create();
        var syncedAt = DateTime.UtcNow;
        for (var syncIntervalMinutes = 1; syncIntervalMinutes <= 5; syncIntervalMinutes++)
        {
            for (var stalenessMinutes = 1; stalenessMinutes <= 15; stalenessMinutes++)
            {
                // What the staleness sweep checks when the next healthy pass is due right now.
                var sweepCheckAt = syncedAt.AddMinutes(syncIntervalMinutes)
                    + ExternalAuthorizationStalenessService.DeadlineSafetyMargin;

                var result = await Evaluator(db, stalenessMinutes, syncIntervalMinutes)
                    .EvaluateAsync(AdUser(syncedAt), sweepCheckAt, default);

                result.IsCurrent.Should().BeTrue(
                    $"staleness {stalenessMinutes} min and sync interval {syncIntervalMinutes} min are both accepted");
            }
        }
    }

    [Fact]
    public async Task EvaluateAsync_AdSnapshotOlderThanTwoSyncIntervals_IsStale()
    {
        await using var db = TestDbFactory.Create();
        var syncedAt = DateTime.UtcNow;

        var result = await Evaluator(db, stalenessMinutes: 1, syncIntervalMinutes: 5)
            .EvaluateAsync(AdUser(syncedAt), syncedAt.AddMinutes(10), default);

        result.IsCurrent.Should().BeFalse();
        result.ValidUntil.Should().Be(syncedAt.AddMinutes(10));
        result.Reason.Should().Be("ad_snapshot_stale");
    }

    [Fact]
    public async Task EvaluateAsync_StalenessAboveTwoSyncIntervals_KeepsConfiguredAdWindow()
    {
        await using var db = TestDbFactory.Create();
        var syncedAt = DateTime.UtcNow;

        var result = await Evaluator(db, stalenessMinutes: 15, syncIntervalMinutes: 5)
            .EvaluateAsync(AdUser(syncedAt), syncedAt.AddMinutes(14), default);

        result.IsCurrent.Should().BeTrue();
        result.ValidUntil.Should().Be(syncedAt.AddMinutes(15));
    }

    [Fact]
    public async Task EvaluateAsync_OidcMembershipOlderThanStaleness_IgnoresAdSyncInterval()
    {
        await using var db = TestDbFactory.Create();
        var now = DateTime.UtcNow;
        var user = OidcUser(UserRole.Viewer);
        db.AddRange(user, Identity(user), Membership(user, AllowedGroup, now.AddMinutes(-2)));
        await db.SaveChangesAsync();

        var result = await Evaluator(db, stalenessMinutes: 1, syncIntervalMinutes: 5)
            .EvaluateAsync(user, now, default);

        result.IsCurrent.Should().BeFalse();
        result.Reason.Should().Be("oidc_allowed_membership_stale_or_missing");
    }

    private static ExternalAuthorizationEvaluator Evaluator(
        NodePilot.Data.NodePilotDbContext db,
        int stalenessMinutes = 15,
        int syncIntervalMinutes = 5) => new(
        db,
        Options.Create(new AuthenticationPolicyOptions { MaxAuthorizationStalenessMinutes = stalenessMinutes }),
        Options.Create(new EnterpriseOidcOptions
        {
            Enabled = true,
            Authority = Authority,
            AllowedGroupIds = [AllowedGroup],
            GlobalRoleMappings =
            [
                new OidcRoleMapping { GroupId = "nodepilot-admins", Role = UserRole.Admin },
            ],
        }),
        new ActiveDirectoryAuthenticationConfiguration(
            new LdapOptions { DirectorySyncIntervalMinutes = syncIntervalMinutes },
            new WindowsAuthOptions()));

    private static User AdUser(DateTime lastDirectorySyncAt) => new()
    {
        Id = Guid.NewGuid(), Username = "bob@example.test", Provider = AuthProvider.Ldap,
        Role = UserRole.Operator, IsActive = true, LastDirectorySyncAt = lastDirectorySyncAt,
    };

    private static User OidcUser(UserRole role) => new()
    {
        Id = Guid.NewGuid(), Username = "alice@example.test", Provider = AuthProvider.Oidc,
        ExternalId = "subject-1", Role = role, IsActive = true,
    };

    private static ExternalIdentity Identity(User user) => new()
    {
        Id = Guid.NewGuid(), UserId = user.Id, Authority = Authority, Subject = "subject-1",
    };

    private static DirectoryMembership Membership(User user, string group, DateTime observedAt) => new()
    {
        UserId = user.Id, Authority = Authority, GroupKey = group, LastSeenAt = observedAt,
    };
}
