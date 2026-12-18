using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Api.Configuration;
using NodePilot.Api.Services.Backup;
using NodePilot.Api.Services.Backup.Parts;
using NodePilot.Core.Enums;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Data.Security;
using NodePilot.TestCommons;
using Xunit;

namespace NodePilot.Api.Tests.Services.Backup;

/// <summary>
/// Restore remaps id references but not name references, so the preview reports globals and child
/// workflows that a restored workflow reaches by name and that collide or are missing (#914).
/// The restore itself is unchanged and never blocked by these warnings.
/// </summary>
public sealed class BackupNameReferenceWarningTests : IDisposable
{
    private const string Passphrase = "a-strong-backup-pass";
    private static readonly Guid RestoreActor = Guid.Parse("7e3a9c41-0b52-4d1f-8a6e-3c9b2f7d1e05");
    private readonly AesGcmSecretProtector _atRest = new(Key());
    private readonly List<string> _tempFiles = [];

    private static byte[] Key()
    {
        var k = new byte[32];
        for (var i = 0; i < k.Length; i++) k[i] = (byte)(i + 41);
        return k;
    }

    private string TempPath()
    {
        var p = Path.Combine(Path.GetTempPath(), "np-nameref-backup-" + Guid.NewGuid().ToString("N") + ".json");
        _tempFiles.Add(p);
        return p;
    }

    private IBackupPart[] Parts(NodePilotDbContext db) =>
    [
        new FolderBackupPart(db), new UserBackupPart(db), new CredentialBackupPart(db, _atRest),
        new MachineBackupPart(db), new GlobalVariableFolderBackupPart(db), new GlobalVariableBackupPart(new GlobalVariableStore(db, _atRest)),
        new CustomActivityBackupPart(new CustomActivityDefinitionStore(db)), new WorkflowBackupPart(db),
    ];

    private async Task<byte[]> ExportAsync(NodePilotDbContext db, List<string> sections)
        => (await new BackupService(Parts(db), db).ExportAsync(sections, Passphrase, "admin", CancellationToken.None)).Content;

    private BackupRestoreService Restore(NodePilotDbContext db) =>
        new(db, _atRest, new RuntimeOverridesWriter(TempPath(), NullLogger<RuntimeOverridesWriter>.Instance),
            NullLogger<BackupRestoreService>.Instance,
            new NodePilot.Api.Services.WorkflowVersionDefinitionProtector(
                _atRest, NullLogger<NodePilot.Api.Services.WorkflowVersionDefinitionProtector>.Instance));

    private static string Definition(params object[] nodes) =>
        JsonSerializer.Serialize(new { nodes, edges = Array.Empty<object>() });

    private static object Node(string id, string type, object config, bool disabled = false) =>
        new { id, type = "activity", position = new { x = 0, y = 0 }, data = new { activityType = type, label = id, config, disabled } };

    private static object Script(string id, string script, bool disabled = false) =>
        Node(id, "runScript", new { script }, disabled);

    private static object Call(string id, string child, bool disabled = false) =>
        Node(id, "startWorkflow", new { workflowNameOrId = child }, disabled);

    private static Workflow Workflow(string name, string definition, Guid? folderId = null) => new()
    {
        Id = Guid.NewGuid(), Name = name, DefinitionJson = definition,
        FolderId = folderId ?? SharedWorkflowFolder.RootFolderId,
    };

    private static GlobalVariable Global(string name) => new() { Id = Guid.NewGuid(), Name = name, Value = "v" };

    private async Task<IReadOnlyList<string>> PreviewWarningsAsync(
        Action<NodePilotDbContext> source, List<string> sections, Action<NodePilotDbContext>? target = null)
    {
        byte[] bytes;
        await using (var src = TestDbFactory.Create())
        {
            source(src);
            await src.SaveChangesAsync();
            bytes = await ExportAsync(src, sections);
        }
        await using var dst = TestDbFactory.Create();
        target?.Invoke(dst);
        await dst.SaveChangesAsync();
        return (await Restore(dst).PreviewAsync(bytes, Passphrase, CancellationToken.None)).Warnings;
    }

    [Fact]
    public async Task Preview_GlobalInBackupAndHere_WarnsThatRenameKeepsTheExistingOne()
    {
        var warnings = await PreviewWarningsAsync(src =>
            {
                src.GlobalVariables.Add(Global("API_URL"));
                src.Workflows.Add(Workflow("Caller", Definition(Script("s", "Invoke-RestMethod {{globals.API_URL}}"))));
            },
            [BackupSections.Workflows, BackupSections.GlobalVariables],
            dst => dst.GlobalVariables.Add(Global("API_URL")));

        warnings.Should().ContainSingle().Which.Should()
            .Contain("Global variable 'API_URL' already exists here").And.Contain("Only Overwrite").And.Contain("'Caller'");
    }

    [Fact]
    public async Task Preview_GlobalNotInTheBackupButHere_WarnsThatTheRestoredWorkflowsUseIt()
    {
        // A workflow-only backup carries no globals, so the restored workflows bind to this instance's values.
        var warnings = await PreviewWarningsAsync(src =>
                src.Workflows.Add(Workflow("Caller", Definition(Script("s", "Connect {{globals.DB_HOST}}")))),
            [BackupSections.Workflows],
            dst => dst.GlobalVariables.Add(Global("DB_HOST")));

        warnings.Should().ContainSingle().Which.Should()
            .Contain("Global variable 'DB_HOST' is not in the backup").And.Contain("'Caller'");
    }

    [Fact]
    public async Task Preview_GlobalOnNeitherSide_WarnsThatItIsMissing()
    {
        var warnings = await PreviewWarningsAsync(src =>
                src.Workflows.Add(Workflow("Caller", Definition(Script("s", "Write-Output {{globals.GONE}}")))),
            [BackupSections.Workflows]);

        warnings.Should().ContainSingle().Which.Should()
            .Contain("Global variable 'GONE' is neither in the backup nor on this instance").And.Contain("'Caller'");
    }

    [Fact]
    public async Task Preview_GlobalOnlyInTheBackup_IsNoFinding()
    {
        var warnings = await PreviewWarningsAsync(src =>
            {
                src.GlobalVariables.Add(Global("FROM_BACKUP"));
                src.Workflows.Add(Workflow("Caller", Definition(Script("s", "{{globals.FROM_BACKUP}}"))));
            },
            [BackupSections.Workflows, BackupSections.GlobalVariables]);

        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Preview_ChildMatchingAnExistingWorkflow_WarnsThatRenameKeepsCallingTheExistingOne()
    {
        var warnings = await PreviewWarningsAsync(src =>
            {
                src.Workflows.Add(Workflow("Child", Definition()));
                src.Workflows.Add(Workflow("Parent", Definition(Call("c", "Child"))));
            },
            [BackupSections.Workflows],
            dst => dst.Workflows.Add(Workflow("Child", Definition())));

        warnings.Should().ContainSingle().Which.Should()
            .Contain("Workflow 'Child' already exists here").And.Contain("Rename").And.Contain("'Parent'");
    }

    private static void AddOtherFolder(NodePilotDbContext db, Guid id) => db.SharedWorkflowFolders.Add(new SharedWorkflowFolder
    {
        Id = id, ParentFolderId = SharedWorkflowFolder.RootFolderId, Name = "other", Path = "/other", Depth = 1,
    });

    private static void AddParentAndChild(NodePilotDbContext src, Workflow child)
    {
        src.Workflows.Add(child);
        src.Workflows.Add(Workflow("Parent", Definition(Call("c", "Child"))));
    }

    [Fact]
    public async Task Preview_SameChildNameInAnotherFolderHere_WarnsThatTheCallBecomesAmbiguous()
    {
        var otherFolder = Guid.NewGuid();
        var warnings = await PreviewWarningsAsync(
            src => AddParentAndChild(src, Workflow("Child", Definition())),
            [BackupSections.Workflows],
            dst =>
            {
                AddOtherFolder(dst, otherFolder);
                dst.Workflows.Add(Workflow("Child", Definition(), otherFolder));
            });

        warnings.Should().ContainSingle().Which.Should()
            .Contain("more than one workflow is named 'Child'").And.Contain("ambiguous").And.Contain("'Parent'");
    }

    [Fact]
    public async Task Preview_OnlyACaseVariantHere_IsNoFindingBecauseTheExactNameWins()
    {
        var otherFolder = Guid.NewGuid();
        var warnings = await PreviewWarningsAsync(
            src => AddParentAndChild(src, Workflow("Child", Definition())),
            [BackupSections.Workflows],
            dst =>
            {
                AddOtherFolder(dst, otherFolder);
                dst.Workflows.Add(Workflow("CHILD", Definition(), otherFolder));
            });

        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Preview_ChildMatchedToAWorkflowWithAnotherName_WarnsThatSkipLosesTheName()
    {
        var child = Workflow("Child", Definition());
        var warnings = await PreviewWarningsAsync(
            src => AddParentAndChild(src, child),
            [BackupSections.Workflows],
            // Same id, renamed here: Skip keeps "Child v2", so nothing is named "Child" afterwards.
            dst => dst.Workflows.Add(new Workflow { Id = child.Id, Name = "Child v2", DefinitionJson = Definition() }));

        warnings.Should().ContainSingle().Which.Should()
            .Contain("The backup's workflow 'Child' matches a workflow here that has a different name").And.Contain("'Parent'");
    }

    [Fact]
    public async Task Preview_UnrelatedWorkflowWithTheNameHere_WarnsThatTheCallReachesIt()
    {
        var child = Workflow("Child", Definition());
        var otherFolder = Guid.NewGuid();
        var warnings = await PreviewWarningsAsync(
            src => AddParentAndChild(src, child),
            [BackupSections.Workflows],
            dst =>
            {
                dst.Workflows.Add(new Workflow { Id = child.Id, Name = "Child v2", DefinitionJson = Definition() });
                AddOtherFolder(dst, otherFolder);
                dst.Workflows.Add(Workflow("Child", Definition(), otherFolder));
            });

        warnings.Should().ContainSingle().Which.Should()
            .Contain("A different workflow named 'Child' already exists here").And.Contain("'Parent'");
    }

    [Fact]
    public async Task Preview_ChildMissingByNameOrId_WarnsThatItIsMissing()
    {
        var missingId = Guid.NewGuid();
        var warnings = await PreviewWarningsAsync(src =>
                src.Workflows.Add(Workflow("Parent", Definition(Call("a", "Gone"), Call("b", missingId.ToString())))),
            [BackupSections.Workflows]);

        warnings.Should().HaveCount(2);
        warnings.Should().Contain(w => w.Contains("Child workflow 'Gone' is neither in the backup nor on this instance"));
        warnings.Should().Contain(w => w.Contains($"Child workflow '{missingId}' is neither in the backup nor on this instance"));
    }

    [Fact]
    public async Task Preview_ResolvableIdDisabledNodeAndTemplatedCall_AreNoFindings()
    {
        var child = Workflow("Child", Definition());
        var warnings = await PreviewWarningsAsync(src =>
            {
                src.Workflows.Add(child);
                src.Workflows.Add(Workflow("Parent", Definition(
                    Call("byId", child.Id.ToString()),
                    Call("templated", "{{manual.target}}"),
                    Call("off", "Gone", disabled: true),
                    Script("offScript", "{{globals.GONE}}", disabled: true))));
            },
            [BackupSections.Workflows]);

        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Preview_ManyCallers_AreListedOnceAndCapped()
    {
        var warnings = await PreviewWarningsAsync(src =>
            {
                for (var i = 1; i <= 7; i++)
                    src.Workflows.Add(Workflow($"Caller {i}", Definition(Script("s", "{{globals.GONE}}"))));
            },
            [BackupSections.Workflows]);

        warnings.Should().ContainSingle().Which.Should()
            .Contain("'Caller 1', 'Caller 2', 'Caller 3', 'Caller 4', 'Caller 5' and 2 more");
    }

    [Fact]
    public async Task Restore_WithNameReferenceFindings_IsNotBlocked()
    {
        byte[] bytes;
        await using (var src = TestDbFactory.Create())
        {
            src.Users.Add(new User
            {
                Id = Guid.NewGuid(), Username = "admin", Role = UserRole.Admin,
                PasswordHash = "$2a$hash", IsActive = true, IsBreakGlass = true,
            });
            src.GlobalVariables.Add(Global("API_URL"));
            src.Workflows.Add(Workflow("Caller", Definition(Script("s", "{{globals.API_URL}} {{globals.GONE}}"))));
            await src.SaveChangesAsync();
            bytes = await ExportAsync(src, [BackupSections.Workflows, BackupSections.GlobalVariables]);
        }
        await using var dst = TestDbFactory.Create();
        dst.GlobalVariables.Add(Global("API_URL"));
        await dst.SaveChangesAsync();

        (await Restore(dst).PreviewAsync(bytes, Passphrase, CancellationToken.None)).Warnings.Should().HaveCount(2);

        var policies = BackupSections.All.ToDictionary(k => k, _ => RestoreConflictPolicy.Rename, StringComparer.Ordinal);
        policies[BackupSections.Settings] = RestoreConflictPolicy.Skip;
        var result = await Restore(dst).RestoreAsync(bytes, Passphrase, policies, RestoreActor, null, CancellationToken.None);

        result.Warnings.Should().BeEmpty();
        result.Sections.Should().Contain(r => r.Section == BackupSections.Workflows && r.Created == 1);
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles) { try { File.Delete(f); } catch { /* best effort */ } }
    }
}
