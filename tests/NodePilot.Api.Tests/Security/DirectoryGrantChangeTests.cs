using FluentAssertions;
using NodePilot.Api.Security;
using NodePilot.Core.Enums;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.TestCommons;
using Xunit;

namespace NodePilot.Api.Tests.Security;

public sealed class DirectoryGrantChangeTests : IDisposable
{
    private const string Authority = "https://idp.example.test/tenant";
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection;
    private readonly NodePilotDbContext _db;
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _finance = Guid.NewGuid();
    private readonly Guid _reports = Guid.NewGuid();

    public DirectoryGrantChangeTests()
    {
        (_connection, _db) = TestDbFactory.CreateWithConnection();
        _db.SharedWorkflowFolders.AddRange(
            new SharedWorkflowFolder
            {
                Id = _finance, ParentFolderId = SharedWorkflowFolder.RootFolderId,
                Name = "Finance", Path = "/Finance", Depth = 1,
            },
            new SharedWorkflowFolder
            {
                Id = _reports, ParentFolderId = _finance, Name = "Reports", Path = "/Finance/Reports", Depth = 2,
            });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Compare_GroupsWithoutGrants_IsUnchanged()
    {
        await GrantAsync(_finance, "finance", SharedFolderRole.FolderEditor);

        (await CompareAsync(["finance", "canteen"], ["finance", "parking"]))
            .Should().Be(new DirectoryGrantChange(Changed: false, Reduced: false));
    }

    [Fact]
    public async Task Compare_LostGrant_IsReduced()
    {
        await GrantAsync(_finance, "finance", SharedFolderRole.FolderViewer);

        (await CompareAsync(["finance"], [])).Should().Be(new DirectoryGrantChange(Changed: true, Reduced: true));
    }

    [Fact]
    public async Task Compare_GainedGrant_IsChangedButNotReduced()
    {
        await GrantAsync(_finance, "finance", SharedFolderRole.FolderViewer);

        (await CompareAsync([], ["finance"])).Should().Be(new DirectoryGrantChange(Changed: true, Reduced: false));
    }

    [Fact]
    public async Task Compare_LowerRoleInTheReplacementGroup_IsReduced()
    {
        await GrantAsync(_finance, "editors", SharedFolderRole.FolderEditor);
        await GrantAsync(_finance, "viewers", SharedFolderRole.FolderViewer);

        (await CompareAsync(["editors"], ["viewers"])).Reduced.Should().BeTrue();
        (await CompareAsync(["viewers"], ["editors"])).Should().Be(new DirectoryGrantChange(Changed: true, Reduced: false));
    }

    [Fact]
    public async Task Compare_OneFolderGainedAndAnotherLost_IsReduced()
    {
        await GrantAsync(_finance, "finance", SharedFolderRole.FolderAdmin);
        await GrantAsync(_reports, "reports", SharedFolderRole.FolderViewer);
        var sales = new SharedWorkflowFolder
        {
            Id = Guid.NewGuid(), ParentFolderId = SharedWorkflowFolder.RootFolderId,
            Name = "Sales", Path = "/Sales", Depth = 1,
        };
        _db.Add(sales);
        await GrantAsync(sales.Id, "sales", SharedFolderRole.FolderAdmin);

        (await CompareAsync(["reports"], ["sales"])).Reduced.Should().BeTrue();
    }

    [Fact]
    public async Task Compare_LostGrantStillCoveredByParentOrOwnGrant_IsUnchanged()
    {
        await GrantAsync(_reports, "reports", SharedFolderRole.FolderViewer);
        await GrantAsync(_finance, "finance", SharedFolderRole.FolderEditor);
        (await CompareAsync(["reports", "finance"], ["finance"])).Changed.Should().BeFalse("the parent grants more");

        _db.SharedFolderPermissions.Add(new SharedFolderPermission
        {
            Id = Guid.NewGuid(), FolderId = _finance, PrincipalType = FolderPrincipalType.User,
            PrincipalKey = _userId.ToString("D"), Role = SharedFolderRole.FolderEditor,
        });
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        (await CompareAsync(["finance"], [])).Changed.Should().BeFalse("the user holds the same role directly");
    }

    [Theory]
    [InlineData(UserRole.Operator, SharedFolderRole.FolderAdmin, SharedFolderRole.FolderEditor, false)]
    [InlineData(UserRole.Operator, SharedFolderRole.FolderEditor, SharedFolderRole.FolderOperator, true)]
    [InlineData(UserRole.Viewer, SharedFolderRole.FolderEditor, SharedFolderRole.FolderViewer, false)]
    public async Task Compare_LowerFolderRole_CountsOnlyIfTheGlobalRoleCouldUseIt(
        UserRole globalRole, SharedFolderRole before, SharedFolderRole after, bool reduced)
    {
        await GrantAsync(_finance, "before", before);
        await GrantAsync(_finance, "after", after);

        (await CompareAsync(["before"], ["after"], globalRole))
            .Should().Be(new DirectoryGrantChange(Changed: reduced, Reduced: reduced));
    }

    [Fact]
    public async Task Compare_SameGroupKeyFromAnotherAuthority_IsIgnored()
    {
        await GrantAsync(_finance, "finance", SharedFolderRole.FolderViewer, "https://other.example.test");

        (await CompareAsync(["finance"], [])).Changed.Should().BeFalse();
    }

    private Task<DirectoryGrantChange> CompareAsync(
        string[] before, string[] after, UserRole globalRole = UserRole.Operator) =>
        DirectoryGrantChange.CompareAsync(
            _db, _userId, Authority, before, after, globalRole, globalRole,
            TestContext.Current.CancellationToken);

    private async Task GrantAsync(Guid folderId, string group, SharedFolderRole role, string authority = Authority)
    {
        _db.SharedFolderPermissions.Add(new SharedFolderPermission
        {
            Id = Guid.NewGuid(), FolderId = folderId, PrincipalType = FolderPrincipalType.Group,
            PrincipalAuthority = authority, PrincipalKey = group, Role = role,
        });
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
