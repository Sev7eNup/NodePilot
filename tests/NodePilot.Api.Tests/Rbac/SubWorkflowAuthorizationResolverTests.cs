using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NodePilot.Api.Security;
using NodePilot.Core.Enums;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Engine.Activities;
using NodePilot.TestCommons;
using Xunit;

namespace NodePilot.Api.Tests.Rbac;

/// <summary>
/// Engine-side runtime gate for sub-workflow calls. Backstop for the publish-time
/// PrePublishChecklist check, since folder permissions can be revoked between publish
/// and run.
/// </summary>
public sealed class SubWorkflowAuthorizationResolverTests : IDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _conn;
    private readonly Data.NodePilotDbContext _db;
    private readonly Guid _financeId = Guid.NewGuid();
    private readonly Guid _salesId = Guid.NewGuid();
    private readonly User _adminUser = new() { Id = Guid.NewGuid(), Username = "admin", PasswordHash = "x", Role = UserRole.Admin };
    private readonly User _editorUser = new() { Id = Guid.NewGuid(), Username = "editor", PasswordHash = "x", Role = UserRole.Operator };
    private readonly User _strangerUser = new() { Id = Guid.NewGuid(), Username = "stranger", PasswordHash = "x", Role = UserRole.Operator };
    private readonly SharedFolderPermission _editorFinanceGrant;
    private readonly Workflow _financeParent;
    private readonly Workflow _salesChild;

    public SubWorkflowAuthorizationResolverTests()
    {
        var (conn, db) = TestDbFactory.CreateWithConnection();
        _conn = conn;
        _db = db;

        var rootId = SharedWorkflowFolder.RootFolderId;
        _db.SharedWorkflowFolders.AddRange(
            new SharedWorkflowFolder { Id = _financeId, ParentFolderId = rootId, Name = "Finance", Path = "/Finance", Depth = 1 },
            new SharedWorkflowFolder { Id = _salesId, ParentFolderId = rootId, Name = "Sales", Path = "/Sales", Depth = 1 });
        _editorFinanceGrant = new SharedFolderPermission
        {
            Id = Guid.NewGuid(), FolderId = _financeId,
            PrincipalType = FolderPrincipalType.User, PrincipalKey = _editorUser.Id.ToString("D"),
            Role = SharedFolderRole.FolderEditor,
        };
        _db.SharedFolderPermissions.Add(_editorFinanceGrant);

        _db.Users.AddRange(_adminUser, _editorUser, _strangerUser);
        _financeParent = new Workflow { Id = Guid.NewGuid(), Name = "fwf", DefinitionJson = "{}", FolderId = _financeId, Version = 1, IsEnabled = true };
        _salesChild = new Workflow { Id = Guid.NewGuid(), Name = "swf", DefinitionJson = "{}", FolderId = _salesId, Version = 1, IsEnabled = true };
        _db.Workflows.AddRange(_financeParent, _salesChild);
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedDefinitionUsesItsEditorsCrossFolderGrants(bool rollback)
    {
        const string definition = """{"nodes":[],"edges":[]}""";
        var ct = TestContext.Current.CancellationToken;
        _financeParent.IsEnabled = false;
        _financeParent.Version = 2;
        _financeParent.CheckedOutByUserId = _editorUser.Id;
        _financeParent.CheckedOutAt = DateTime.UtcNow;
        _financeParent.PublishedByUserId = _adminUser.Id;
        _db.WorkflowVersions.Add(new WorkflowVersion
        {
            Id = Guid.NewGuid(), WorkflowId = _financeParent.Id, Version = 1, Name = "old", DefinitionJson = definition,
        });
        await _db.SaveChangesAsync(ct);
        var harness = Controllers.WorkflowControllerHarnessFactory.Build(_db, null, "Operator", _editorUser.Id, null);
        var resolver = new SubWorkflowAuthorizationResolver(_db);
        var automated = new WorkflowExecution { WorkflowId = _financeParent.Id };
        (await resolver.IsBlockedAsync(automated, _salesChild, ct)).Should().BeNull();

        if (rollback)
            await harness.Editing.Rollback(_financeParent.Id, 1, null, ct);
        else
            await harness.Workflows.Update(_financeParent.Id,
                new NodePilot.Api.Dtos.UpdateWorkflowRequest("edited", null, definition, ExpectedVersion: 2), ct);

        (await resolver.IsBlockedAsync(automated, _salesChild, ct)).Should().NotBeNull();
    }

    [Fact]
    public async Task IsBlockedAsync_SameFolderAdminWithoutGrant_IsAllowed()
    {
        var ct = TestContext.Current.CancellationToken;
        var sibling = await AddFinanceSiblingAsync(ct);

        var blocked = await new SubWorkflowAuthorizationResolver(_db)
            .IsBlockedAsync(RunningParentExecution(_adminUser.Id), sibling, ct);

        blocked.Should().BeNull();
    }

    [Fact]
    public async Task IsBlockedAsync_SameFolderOperatorWithoutGrant_IsBlocked()
    {
        var ct = TestContext.Current.CancellationToken;
        var sibling = await AddFinanceSiblingAsync(ct);

        var blocked = await new SubWorkflowAuthorizationResolver(_db)
            .IsBlockedAsync(RunningParentExecution(_strangerUser.Id), sibling, ct);

        blocked.Should().Contain("stranger").And.Contain("no folder-permission grant");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsBlockedAsync_SameFolderGrantLostDuringRun_BlocksTheNextCall(bool downgradeToViewer)
    {
        var ct = TestContext.Current.CancellationToken;
        var sibling = await AddFinanceSiblingAsync(ct);
        var execution = RunningParentExecution(_editorUser.Id);
        var resolver = new SubWorkflowAuthorizationResolver(_db);
        (await resolver.IsBlockedAsync(execution, sibling, ct)).Should().BeNull();

        if (downgradeToViewer) _editorFinanceGrant.Role = SharedFolderRole.FolderViewer;
        else _db.SharedFolderPermissions.Remove(_editorFinanceGrant);
        await _db.SaveChangesAsync(ct);

        var blocked = await resolver.IsBlockedAsync(execution, sibling, ct);
        blocked.Should().Contain(downgradeToViewer ? "only 'FolderViewer'" : "no folder-permission grant");
    }

    [Fact]
    public async Task StartWorkflowExecuteAsync_SameFolderGrantRevokedDuringRun_DoesNotStartChild()
    {
        var ct = TestContext.Current.CancellationToken;
        var sibling = await AddFinanceSiblingAsync(ct);
        var execution = await AddRunningParentExecutionAsync(_editorUser.Id, ct);
        _db.SharedFolderPermissions.Remove(_editorFinanceGrant);
        await _db.SaveChangesAsync(ct);
        var engine = SucceedingChildEngine(sibling.Id);
        await using var services = BuildChildScopeServices(engine.Object);
        using var gate = new InMemorySubWorkflowGate();
        var activity = new StartWorkflowActivity(services.GetRequiredService<IServiceScopeFactory>(), _db,
            gate, new InMemoryWorkflowConcurrencyGate(), null, new SubWorkflowAuthorizationResolver(_db));

        var result = await activity.ExecuteAsync(
            new StepExecutionContext { WorkflowExecutionId = execution.Id, StepId = "call" },
            Config(new { workflowNameOrId = sibling.Id.ToString(), waitForCompletion = true }), ct);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().Contain("no folder-permission grant");
        engine.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task ForEachExecuteAsync_SameFolderGrantRevokedAfterFirstChild_BlocksLaterIterations()
    {
        var ct = TestContext.Current.CancellationToken;
        var sibling = await AddFinanceSiblingAsync(ct);
        var execution = await AddRunningParentExecutionAsync(_editorUser.Id, ct);
        var revoked = false;
        var engine = SucceedingChildEngine(sibling.Id, onStart: () =>
        {
            // The operator loses the folder grant while the loop's first child runs.
            if (revoked) return;
            revoked = true;
            _db.SharedFolderPermissions.Remove(_editorFinanceGrant);
            _db.SaveChanges();
        });
        await using var services = BuildChildScopeServices(engine.Object);
        using var gate = new InMemorySubWorkflowGate();
        var activity = new ForEachActivity(services.GetRequiredService<IServiceScopeFactory>(), _db,
            gate, new InMemoryWorkflowConcurrencyGate(), new SubWorkflowAuthorizationResolver(_db));

        var result = await activity.ExecuteAsync(
            new StepExecutionContext { WorkflowExecutionId = execution.Id, StepId = "loop" },
            Config(new { childWorkflowNameOrId = sibling.Id.ToString(), items = "one\ntwo\nthree", itemsFormat = "lines" }),
            ct);

        result.Success.Should().BeFalse();
        result.OutputParameters["firstError"].Should().Contain("no folder-permission grant");
        engine.Invocations.Should().ContainSingle();
    }

    private async Task<Workflow> AddFinanceSiblingAsync(CancellationToken ct)
    {
        var sibling = new Workflow { Id = Guid.NewGuid(), Name = "fwf2", DefinitionJson = "{}", FolderId = _financeId, Version = 1, IsEnabled = true };
        _db.Workflows.Add(sibling);
        await _db.SaveChangesAsync(ct);
        return sibling;
    }

    private WorkflowExecution RunningParentExecution(Guid startedByUserId) => new()
    {
        Id = Guid.NewGuid(), WorkflowId = _financeParent.Id,
        Status = ExecutionStatus.Running, StartedAt = DateTime.UtcNow, StartedByUserId = startedByUserId,
    };

    private async Task<WorkflowExecution> AddRunningParentExecutionAsync(Guid startedByUserId, CancellationToken ct)
    {
        var execution = RunningParentExecution(startedByUserId);
        _db.WorkflowExecutions.Add(execution);
        await _db.SaveChangesAsync(ct);
        return execution;
    }

    private static Mock<IWorkflowEngine> SucceedingChildEngine(Guid childId, Action? onStart = null)
    {
        var engine = new Mock<IWorkflowEngine>();
        engine.Setup(e => e.ExecuteAsync(It.IsAny<Workflow>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
                It.IsAny<Dictionary<string, string>?>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<Guid?>(),
                It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<Guid?>(), It.IsAny<bool>()))
            .Callback(() => onStart?.Invoke())
            .ReturnsAsync(() => new WorkflowExecution
            {
                Id = Guid.NewGuid(), WorkflowId = childId, Status = ExecutionStatus.Succeeded,
            });
        return engine;
    }

    // Child admission resolves its DbContext and authorization resolver from a fresh scope.
    private ServiceProvider BuildChildScopeServices(IWorkflowEngine engine)
    {
        var services = new ServiceCollection();
        services.AddDbContext<Data.NodePilotDbContext>(options => options.UseSqlite(_conn));
        services.AddScoped<ISubWorkflowAuthorizationResolver>(sp =>
            new SubWorkflowAuthorizationResolver(sp.GetRequiredService<Data.NodePilotDbContext>()));
        services.AddSingleton(engine);
        return services.BuildServiceProvider();
    }

    private static JsonElement Config(object value) => JsonSerializer.SerializeToElement(value);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameFolder_PrincipalDemotedDuringRun_IsBlocked(bool triggerDriven)
    {
        _financeParent.PublishedByUserId = _editorUser.Id;
        var execution = new WorkflowExecution
        {
            Id = Guid.NewGuid(), WorkflowId = _financeParent.Id,
            Status = ExecutionStatus.Running,
            StartedByUserId = triggerDriven ? null : _editorUser.Id,
        };
        await _db.SaveChangesAsync();
        var resolver = new SubWorkflowAuthorizationResolver(_db);
        (await resolver.IsBlockedAsync(execution, _financeParent, CancellationToken.None)).Should().BeNull();

        _editorUser.Role = UserRole.Viewer;
        await _db.SaveChangesAsync();

        var blocked = await resolver.IsBlockedAsync(execution, _financeParent, CancellationToken.None);
        blocked.Should().Contain("global role 'Viewer'");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameFolder_InactiveOrTombstonedAdmin_IsBlocked(bool tombstoned)
    {
        _adminUser.IsActive = tombstoned;
        _adminUser.IsTombstoned = tombstoned;
        await _db.SaveChangesAsync();
        var execution = new WorkflowExecution
        {
            Id = Guid.NewGuid(), WorkflowId = _financeParent.Id,
            Status = ExecutionStatus.Running, StartedByUserId = _adminUser.Id,
        };

        var blocked = await new SubWorkflowAuthorizationResolver(_db)
            .IsBlockedAsync(execution, _financeParent, CancellationToken.None);

        blocked.Should().Contain("inactive");
    }

    [Fact]
    public async Task SameFolder_StaleExternalPrincipal_IsBlocked()
    {
        _adminUser.Provider = AuthProvider.Ldap;
        _adminUser.LastDirectorySyncAt = DateTime.UtcNow.AddMinutes(-16);
        _db.SaveChanges();
        var sibling = new Workflow
        {
            Id = Guid.NewGuid(), Name = "fwf2", DefinitionJson = "{}",
            FolderId = _financeId, Version = 1, IsEnabled = true,
        };
        _db.Workflows.Add(sibling);
        _db.SaveChanges();
        var exec = new WorkflowExecution
        {
            Id = Guid.NewGuid(), WorkflowId = _financeParent.Id,
            Status = ExecutionStatus.Running, StartedByUserId = _adminUser.Id,
        };

        var blocked = await new SubWorkflowAuthorizationResolver(_db)
            .IsBlockedAsync(exec, sibling, CancellationToken.None);

        blocked.Should().Contain("stale directory authorization snapshot");
    }

    [Fact]
    public async Task CrossFolder_AdminPrincipal_IsAllowed()
    {
        var exec = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowId = _financeParent.Id, Status = ExecutionStatus.Running, StartedByUserId = _adminUser.Id };
        var resolver = new SubWorkflowAuthorizationResolver(_db);
        (await resolver.IsBlockedAsync(exec, _salesChild, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task CrossFolder_InactiveAdminPrincipal_IsBlocked()
    {
        _adminUser.IsActive = false;
        _db.SaveChanges();

        var exec = new WorkflowExecution
        {
            Id = Guid.NewGuid(), WorkflowId = _financeParent.Id,
            Status = ExecutionStatus.Running, StartedByUserId = _adminUser.Id,
        };
        var resolver = new SubWorkflowAuthorizationResolver(_db);

        var msg = await resolver.IsBlockedAsync(exec, _salesChild, CancellationToken.None);

        msg.Should().Contain("inactive");
    }

    [Fact]
    public async Task TriggerDrivenRun_StaleExternalAdmin_IsBlockedFailClosed()
    {
        _adminUser.Provider = AuthProvider.Ldap;
        _adminUser.LastDirectorySyncAt = DateTime.UtcNow.AddMinutes(-16);
        _adminUser.DirectorySyncStatus = "Stale";
        _financeParent.PublishedByUserId = _adminUser.Id;
        _db.SaveChanges();
        var exec = new WorkflowExecution
        {
            Id = Guid.NewGuid(), WorkflowId = _financeParent.Id,
            Status = ExecutionStatus.Running, StartedByUserId = null,
        };

        var msg = await new SubWorkflowAuthorizationResolver(_db)
            .IsBlockedAsync(exec, _salesChild, CancellationToken.None);

        msg.Should().Contain("stale directory authorization snapshot");
    }

    [Fact]
    public async Task CrossFolder_PrincipalWithoutGrant_IsBlocked()
    {
        var exec = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowId = _financeParent.Id, Status = ExecutionStatus.Running, StartedByUserId = _strangerUser.Id };
        var resolver = new SubWorkflowAuthorizationResolver(_db);
        var msg = await resolver.IsBlockedAsync(exec, _salesChild, CancellationToken.None);
        msg.Should().NotBeNull();
        msg.Should().Contain("stranger");
        msg.Should().Contain("no folder-permission grant");
    }

    [Fact]
    public async Task CrossFolder_PrincipalWithFolderViewerOnly_IsBlocked()
    {
        // Editor on /Finance has no grant on /Sales, so the cross-folder call to /Sales fails.
        var exec = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowId = _financeParent.Id, Status = ExecutionStatus.Running, StartedByUserId = _editorUser.Id };
        var resolver = new SubWorkflowAuthorizationResolver(_db);
        var msg = await resolver.IsBlockedAsync(exec, _salesChild, CancellationToken.None);
        msg.Should().NotBeNull();
        msg.Should().Contain("editor");
    }

    [Fact]
    public async Task CrossFolder_PrincipalWithFolderOperator_IsAllowed()
    {
        // Add a FolderOperator grant on /Sales for editorUser.
        _db.SharedFolderPermissions.Add(new SharedFolderPermission
        {
            Id = Guid.NewGuid(), FolderId = _salesId,
            PrincipalType = FolderPrincipalType.User, PrincipalKey = _editorUser.Id.ToString("D"),
            Role = SharedFolderRole.FolderOperator,
        });
        _db.SaveChanges();

        var exec = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowId = _financeParent.Id, Status = ExecutionStatus.Running, StartedByUserId = _editorUser.Id };
        var resolver = new SubWorkflowAuthorizationResolver(_db);
        (await resolver.IsBlockedAsync(exec, _salesChild, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task CrossFolder_OidcGroupGrant_UsesExactIssuerMembership()
    {
        const string issuer = "https://login.example.test/tenant/v2.0";
        const string group = "automation-operators";
        var oidcUser = new User
        {
            Id = Guid.NewGuid(), Username = "oidc@example.test", Provider = AuthProvider.Oidc,
            Role = UserRole.Operator, IsActive = true,
            LastDirectorySyncAt = DateTime.UtcNow,
        };
        _db.AddRange(
            oidcUser,
            new ExternalIdentity
            {
                Id = Guid.NewGuid(), UserId = oidcUser.Id,
                Authority = issuer, Subject = "oidc-subject",
            },
            new DirectoryMembership
            {
                UserId = oidcUser.Id, Authority = issuer, GroupKey = group,
                LastSeenAt = DateTime.UtcNow,
            },
            new SharedFolderPermission
            {
                Id = Guid.NewGuid(), FolderId = _salesId,
                PrincipalType = FolderPrincipalType.Group,
                PrincipalAuthority = issuer,
                PrincipalKey = group,
                Role = SharedFolderRole.FolderOperator,
            });
        await _db.SaveChangesAsync();
        var execution = new WorkflowExecution
        {
            Id = Guid.NewGuid(), WorkflowId = _financeParent.Id,
            Status = ExecutionStatus.Running, StartedByUserId = oidcUser.Id,
        };

        var blocked = await new SubWorkflowAuthorizationResolver(_db)
            .IsBlockedAsync(execution, _salesChild, CancellationToken.None);

        blocked.Should().BeNull();
    }

    [Fact]
    public async Task CrossFolder_GlobalViewerWithFolderOperator_IsBlockedByGlobalRoleCap()
    {
        _editorUser.Role = UserRole.Viewer;
        _db.SharedFolderPermissions.Add(new SharedFolderPermission
        {
            Id = Guid.NewGuid(), FolderId = _salesId,
            PrincipalType = FolderPrincipalType.User, PrincipalKey = _editorUser.Id.ToString("D"),
            Role = SharedFolderRole.FolderOperator,
        });
        _db.SaveChanges();

        var exec = new WorkflowExecution
        {
            Id = Guid.NewGuid(), WorkflowId = _financeParent.Id,
            Status = ExecutionStatus.Running, StartedByUserId = _editorUser.Id,
        };
        var resolver = new SubWorkflowAuthorizationResolver(_db);

        var msg = await resolver.IsBlockedAsync(exec, _salesChild, CancellationToken.None);

        msg.Should().Contain("global role");
        msg.Should().Contain("Viewer");
    }

    [Fact]
    public async Task TriggerDrivenRun_UsesStablePublishedByPrincipal()
    {
        _financeParent.PublishedByUserId = _editorUser.Id;
        // A later administrative move/update must not replace the publisher's authority.
        _financeParent.UpdatedBy = _adminUser.Username;
        _db.SharedFolderPermissions.Add(new SharedFolderPermission
        {
            Id = Guid.NewGuid(), FolderId = _salesId,
            PrincipalType = FolderPrincipalType.User, PrincipalKey = _editorUser.Id.ToString("D"),
            Role = SharedFolderRole.FolderOperator,
        });
        _db.SaveChanges();

        var exec = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowId = _financeParent.Id, Status = ExecutionStatus.Running, StartedByUserId = null };
        var resolver = new SubWorkflowAuthorizationResolver(_db);
        (await resolver.IsBlockedAsync(exec, _salesChild, CancellationToken.None))
            .Should().BeNull("trigger-driven run uses the stable publish principal");
    }

    [Fact]
    public async Task NestedExecution_PreservedInitiator_CannotBorrowItsWorkflowPublishersAdminRole()
    {
        _financeParent.PublishedByUserId = _adminUser.Id;
        await _db.SaveChangesAsync();
        var nestedExecution = new WorkflowExecution
        {
            Id = Guid.NewGuid(), WorkflowId = _financeParent.Id,
            Status = ExecutionStatus.Running, StartedByUserId = _editorUser.Id,
        };

        var blocked = await new SubWorkflowAuthorizationResolver(_db)
            .IsBlockedAsync(nestedExecution, _salesChild, TestContext.Current.CancellationToken);

        blocked.Should().Contain("editor").And.Contain("no folder-permission grant");
    }

    [Fact]
    public async Task TriggerDrivenRun_NoPublishedBy_IsBlockedEvenWhenUpdatedByResolves()
    {
        _financeParent.PublishedByUserId = null;
        _financeParent.UpdatedBy = _adminUser.Username;
        _financeParent.CreatedBy = _adminUser.Username;
        _db.SaveChanges();

        var exec = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowId = _financeParent.Id, Status = ExecutionStatus.Running, StartedByUserId = null };
        var resolver = new SubWorkflowAuthorizationResolver(_db);
        var msg = await resolver.IsBlockedAsync(exec, _salesChild, CancellationToken.None);
        msg.Should().NotBeNull();
        msg.Should().Contain("requires an effective principal");
    }
}
