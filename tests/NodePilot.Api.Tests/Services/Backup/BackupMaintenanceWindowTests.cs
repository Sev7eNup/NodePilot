using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Api.Configuration;
using NodePilot.Api.Services.Backup;
using NodePilot.Api.Services.Backup.Parts;
using NodePilot.Core.Enums;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Data.Security;
using NodePilot.TestCommons;
using Xunit;

namespace NodePilot.Api.Tests.Services.Backup;

/// <summary>
/// Maintenance windows travel with the system backup so a restored schedule cannot start inside a
/// window that blocked it on the source (#912).
/// </summary>
public sealed class BackupMaintenanceWindowTests : IDisposable
{
    private const string Passphrase = "a-strong-backup-pass";
    private static readonly Guid RestoreActor = Guid.Parse("5a0c2f7e-1d3b-4e8a-9c61-2b7d4f9e0a13");
    private readonly AesGcmSecretProtector _atRest = new(Key());
    private readonly List<string> _tempFiles = [];

    private static byte[] Key()
    {
        var k = new byte[32];
        for (var i = 0; i < k.Length; i++) k[i] = (byte)(i + 29);
        return k;
    }

    private string TempPath()
    {
        var p = Path.Combine(Path.GetTempPath(), "np-maint-backup-" + Guid.NewGuid().ToString("N") + ".json");
        _tempFiles.Add(p);
        return p;
    }

    // Windows depend on folders and workflows, whose closure pulls the remaining sections.
    private IBackupPart[] Parts(NodePilotDbContext db) =>
    [
        new FolderBackupPart(db), new UserBackupPart(db), new CredentialBackupPart(db, _atRest),
        new MachineBackupPart(db), new GlobalVariableFolderBackupPart(db), new GlobalVariableBackupPart(new GlobalVariableStore(db, _atRest)),
        new CustomActivityBackupPart(new CustomActivityDefinitionStore(db)),
        new WorkflowBackupPart(db), new MaintenanceWindowBackupPart(db),
    ];

    private async Task<byte[]> ExportAsync(NodePilotDbContext db, List<string> sections)
        => (await new BackupService(Parts(db), db).ExportAsync(sections, Passphrase, "admin", CancellationToken.None)).Content;

    private BackupRestoreService Restore(NodePilotDbContext db, IMaintenanceWindowEvaluator? evaluator = null) =>
        new(db, _atRest, new RuntimeOverridesWriter(TempPath(), NullLogger<RuntimeOverridesWriter>.Instance),
            NullLogger<BackupRestoreService>.Instance,
            new NodePilot.Api.Services.WorkflowVersionDefinitionProtector(
                _atRest, NullLogger<NodePilot.Api.Services.WorkflowVersionDefinitionProtector>.Instance),
            maintenance: evaluator);

    private static Dictionary<string, RestoreConflictPolicy> Policies(
        RestoreConflictPolicy windows = RestoreConflictPolicy.Skip,
        RestoreConflictPolicy workflows = RestoreConflictPolicy.Skip)
    {
        var policies = BackupSections.All.ToDictionary(k => k, _ => RestoreConflictPolicy.Skip, StringComparer.Ordinal);
        policies[BackupSections.MaintenanceWindows] = windows;
        policies[BackupSections.Workflows] = workflows;
        return policies;
    }

    private static void SeedAdmin(NodePilotDbContext db) => db.Users.Add(new User
    {
        Id = Guid.NewGuid(), Username = "admin", Role = UserRole.Admin,
        PasswordHash = "$2a$hash", IsActive = true, IsBreakGlass = true,
    });

    private static MaintenanceWindow Window(string name, MaintenanceScopeKind scope, params MaintenanceWindowTarget[] targets)
    {
        var id = Guid.NewGuid();
        foreach (var t in targets) { t.Id = Guid.NewGuid(); t.MaintenanceWindowId = id; }
        return new MaintenanceWindow
        {
            Id = id, Name = name, ScopeKind = scope, Mode = MaintenanceMode.Blackout,
            Recurrence = MaintenanceRecurrenceKind.Weekly, WeeklyDaysMask = 0b0100100,
            WeeklyStartMinuteOfDay = 22 * 60, WeeklyEndMinuteOfDay = 23 * 60, TimeZoneId = "UTC",
            Targets = targets,
        };
    }

    [Fact]
    public async Task Restore_RecreatesWindowsWithScheduleAndRemappedTargets()
    {
        var sourceFolderId = Guid.NewGuid();
        var sourceWorkflowId = Guid.NewGuid();
        byte[] bytes;
        await using (var src = TestDbFactory.Create())
        {
            SeedAdmin(src);
            src.SharedWorkflowFolders.Add(new SharedWorkflowFolder
            {
                Id = sourceFolderId, ParentFolderId = SharedWorkflowFolder.RootFolderId, Name = "ops", Path = "/ops", Depth = 1,
            });
            src.Workflows.Add(new Workflow { Id = sourceWorkflowId, Name = "Nightly", DefinitionJson = "{}", FolderId = sourceFolderId, IsEnabled = true });
            var patch = Window("Patch window", MaintenanceScopeKind.Workflows,
                new MaintenanceWindowTarget { TargetKind = MaintenanceTargetKind.Workflow, TargetId = sourceWorkflowId });
            patch.Description = "Second Tuesday";
            patch.Mode = MaintenanceMode.AllowOnly;
            patch.TimeZoneId = "Europe/Berlin";
            patch.DeferralPolicy = MaintenanceDeferralPolicy.RunOnceAfter;
            var freeze = Window("Year-end freeze", MaintenanceScopeKind.Folders,
                new MaintenanceWindowTarget { TargetKind = MaintenanceTargetKind.Folder, TargetId = sourceFolderId });
            freeze.Recurrence = MaintenanceRecurrenceKind.OneTime;
            freeze.OneTimeStartUtc = new DateTime(2026, 12, 23, 18, 0, 0, DateTimeKind.Utc);
            freeze.OneTimeEndUtc = new DateTime(2027, 1, 2, 6, 0, 0, DateTimeKind.Utc);
            freeze.IsEnabled = false;
            src.MaintenanceWindows.AddRange(patch, freeze);
            await src.SaveChangesAsync();
            bytes = await ExportAsync(src, [BackupSections.MaintenanceWindows]);
        }

        await using var dst = TestDbFactory.Create();
        // The target already owns the backup workflow's id and has its own "/ops" folder, so both
        // targets have to follow the restore's id maps instead of keeping the source ids.
        var targetFolderId = Guid.NewGuid();
        dst.SharedWorkflowFolders.Add(new SharedWorkflowFolder
        {
            Id = targetFolderId, ParentFolderId = SharedWorkflowFolder.RootFolderId, Name = "ops", Path = "/ops", Depth = 1,
        });
        dst.Workflows.Add(new Workflow { Id = sourceWorkflowId, Name = "Unrelated", DefinitionJson = "{}" });
        await dst.SaveChangesAsync();

        var result = await Restore(dst).RestoreAsync(
            bytes, Passphrase, Policies(workflows: RestoreConflictPolicy.Rename), RestoreActor, null, CancellationToken.None);

        result.Sections.Should().Contain(r => r.Section == BackupSections.MaintenanceWindows && r.Created == 2);
        var restoredWorkflow = await dst.Workflows.SingleAsync(w => w.Name == "Nightly");
        restoredWorkflow.Id.Should().NotBe(sourceWorkflowId);

        var patchWindow = await dst.MaintenanceWindows.Include(w => w.Targets).SingleAsync(w => w.Name == "Patch window");
        patchWindow.Should().BeEquivalentTo(new
        {
            Description = "Second Tuesday", IsEnabled = true, Mode = MaintenanceMode.AllowOnly,
            ScopeKind = MaintenanceScopeKind.Workflows, Recurrence = MaintenanceRecurrenceKind.Weekly,
            WeeklyDaysMask = 0b0100100, WeeklyStartMinuteOfDay = (int?)(22 * 60), WeeklyEndMinuteOfDay = (int?)(23 * 60),
            TimeZoneId = "Europe/Berlin", DeferralPolicy = MaintenanceDeferralPolicy.RunOnceAfter,
        }, o => o.ExcludingMissingMembers());
        patchWindow.Targets.Should().ContainSingle().Which.TargetId.Should().Be(restoredWorkflow.Id);

        var freezeWindow = await dst.MaintenanceWindows.Include(w => w.Targets).SingleAsync(w => w.Name == "Year-end freeze");
        freezeWindow.IsEnabled.Should().BeFalse();
        freezeWindow.Recurrence.Should().Be(MaintenanceRecurrenceKind.OneTime);
        freezeWindow.OneTimeStartUtc.Should().Be(new DateTime(2026, 12, 23, 18, 0, 0, DateTimeKind.Utc));
        freezeWindow.OneTimeEndUtc.Should().Be(new DateTime(2027, 1, 2, 6, 0, 0, DateTimeKind.Utc));
        freezeWindow.Targets.Should().ContainSingle().Which.TargetId.Should().Be(targetFolderId);
    }

    [Fact]
    public async Task Restore_ActiveBlackout_GatesTheRestoredWorkflowRightAfterTheRestore()
    {
        var workflowId = Guid.NewGuid();
        byte[] bytes;
        await using (var src = TestDbFactory.Create())
        {
            SeedAdmin(src);
            src.Workflows.Add(new Workflow { Id = workflowId, Name = "Scheduled", DefinitionJson = "{}", IsEnabled = true });
            var blackout = Window("Running now", MaintenanceScopeKind.Global);
            blackout.Recurrence = MaintenanceRecurrenceKind.OneTime;
            blackout.OneTimeStartUtc = DateTime.UtcNow.AddHours(-1);
            blackout.OneTimeEndUtc = DateTime.UtcNow.AddHours(1);
            src.MaintenanceWindows.Add(blackout);
            await src.SaveChangesAsync();
            bytes = await ExportAsync(src, [BackupSections.MaintenanceWindows]);
        }

        await using var dst = TestDbFactory.Create();
        var evaluator = new MaintenanceWindowEvaluator(
            new SingleContextScopeFactory(dst), NullLogger<MaintenanceWindowEvaluator>.Instance);
        await evaluator.RefreshAsync(CancellationToken.None);

        await Restore(dst, evaluator).RestoreAsync(bytes, Passphrase, Policies(), RestoreActor, null, CancellationToken.None);

        var restored = await dst.Workflows.SingleAsync(w => w.Name == "Scheduled");
        restored.IsEnabled.Should().BeTrue();
        evaluator.Evaluate(restored.Id, restored.FolderId, DateTime.UtcNow).Blocked.Should().BeTrue(
            "the restored window applies from the first trigger fire, not from the next periodic refresh");
    }

    [Fact]
    public async Task Restore_FailedSnapshotReload_StillReportsTheCommittedRestore()
    {
        byte[] bytes;
        await using (var src = TestDbFactory.Create())
        {
            SeedAdmin(src);
            src.MaintenanceWindows.Add(Window("Weekend", MaintenanceScopeKind.Global));
            await src.SaveChangesAsync();
            bytes = await ExportAsync(src, [BackupSections.MaintenanceWindows]);
        }

        await using var dst = TestDbFactory.Create();
        var result = await Restore(dst, new FailingRefreshEvaluator()).RestoreAsync(
            bytes, Passphrase, Policies(), RestoreActor, null, CancellationToken.None);

        result.Sections.Should().Contain(r => r.Section == BackupSections.MaintenanceWindows && r.Created == 1);
        (await dst.MaintenanceWindows.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Preview_CountsNewWindowsAndNameConflicts()
    {
        byte[] bytes;
        await using (var src = TestDbFactory.Create())
        {
            src.MaintenanceWindows.AddRange(
                Window("Weekend", MaintenanceScopeKind.Global),
                Window("Patch window", MaintenanceScopeKind.Global),
                Window("Freeze", MaintenanceScopeKind.Global));
            await src.SaveChangesAsync();
            bytes = await ExportAsync(src, [BackupSections.MaintenanceWindows]);
        }

        await using var dst = TestDbFactory.Create();
        dst.MaintenanceWindows.Add(Window("Weekend", MaintenanceScopeKind.Global));
        await dst.SaveChangesAsync();

        var preview = await Restore(dst).PreviewAsync(bytes, Passphrase, CancellationToken.None);

        var section = preview.Sections.Single(s => s.Section == BackupSections.MaintenanceWindows);
        (section.InBackup, section.New, section.Conflicts).Should().Be((3, 2, 1));
    }

    [Theory]
    [InlineData(RestoreConflictPolicy.Overwrite)]
    [InlineData(RestoreConflictPolicy.Skip)]
    [InlineData(RestoreConflictPolicy.Rename)]
    public async Task Restore_ExistingWindow_FollowsTheSectionPolicy(RestoreConflictPolicy policy)
    {
        var workflowId = Guid.NewGuid();
        byte[] bytes;
        await using (var src = TestDbFactory.Create())
        {
            SeedAdmin(src);
            src.Workflows.Add(new Workflow { Id = workflowId, Name = "Backup scope", DefinitionJson = "{}" });
            var window = Window("Weekend", MaintenanceScopeKind.Workflows,
                new MaintenanceWindowTarget { TargetKind = MaintenanceTargetKind.Workflow, TargetId = workflowId });
            window.Mode = MaintenanceMode.AllowOnly;
            src.MaintenanceWindows.Add(window);
            await src.SaveChangesAsync();
            bytes = await ExportAsync(src, [BackupSections.MaintenanceWindows]);
        }

        await using var dst = TestDbFactory.Create();
        var existingScope = new Workflow { Id = Guid.NewGuid(), Name = "Existing scope", DefinitionJson = "{}" };
        dst.Workflows.Add(existingScope);
        var existing = Window("Weekend", MaintenanceScopeKind.Workflows,
            new MaintenanceWindowTarget { TargetKind = MaintenanceTargetKind.Workflow, TargetId = existingScope.Id });
        dst.MaintenanceWindows.Add(existing);
        await dst.SaveChangesAsync();
        dst.ChangeTracker.Clear();

        await Restore(dst).RestoreAsync(bytes, Passphrase, Policies(windows: policy), RestoreActor, null, CancellationToken.None);

        dst.ChangeTracker.Clear();
        var kept = await dst.MaintenanceWindows.Include(w => w.Targets).SingleAsync(w => w.Id == existing.Id);
        kept.Mode.Should().Be(policy == RestoreConflictPolicy.Overwrite ? MaintenanceMode.AllowOnly : MaintenanceMode.Blackout);
        kept.Targets.Should().ContainSingle().Which.TargetId.Should().Be(
            policy == RestoreConflictPolicy.Overwrite ? workflowId : existingScope.Id);
        (await dst.MaintenanceWindows.CountAsync()).Should().Be(policy == RestoreConflictPolicy.Rename ? 2 : 1);
        if (policy == RestoreConflictPolicy.Rename)
            (await dst.MaintenanceWindows.Include(w => w.Targets).SingleAsync(w => w.Id != existing.Id))
                .Targets.Should().ContainSingle().Which.TargetId.Should().Be(workflowId);
    }

    [Fact]
    public async Task Restore_NameDifferingOnlyInCase_CountsAsTheSameWindow()
    {
        // SQL Server's unique name index ignores case, so creating "weekend" next to "Weekend" would abort the restore there.
        byte[] bytes;
        await using (var src = TestDbFactory.Create())
        {
            SeedAdmin(src);
            src.MaintenanceWindows.Add(Window("weekend", MaintenanceScopeKind.Global));
            await src.SaveChangesAsync();
            bytes = await ExportAsync(src, [BackupSections.MaintenanceWindows]);
        }

        await using var dst = TestDbFactory.Create();
        dst.MaintenanceWindows.Add(Window("Weekend", MaintenanceScopeKind.Global));
        await dst.SaveChangesAsync();

        var section = (await Restore(dst).PreviewAsync(bytes, Passphrase, CancellationToken.None))
            .Sections.Single(s => s.Section == BackupSections.MaintenanceWindows);
        (section.New, section.Conflicts).Should().Be((0, 1));

        var result = await Restore(dst).RestoreAsync(bytes, Passphrase, Policies(), RestoreActor, null, CancellationToken.None);

        result.Sections.Should().Contain(r => r.Section == BackupSections.MaintenanceWindows && r.Skipped == 1 && r.Created == 0);
        (await dst.MaintenanceWindows.SingleAsync()).Name.Should().Be("Weekend");
    }

    [Fact]
    public async Task Restore_WindowsDifferingOnlyInCase_EachOverwriteTheirExactNamesake()
    {
        // PostgreSQL's unique index is case-sensitive, so both names can exist side by side.
        byte[] bytes;
        await using (var src = TestDbFactory.Create())
        {
            SeedAdmin(src);
            var upper = Window("Weekend", MaintenanceScopeKind.Global);
            var lower = Window("weekend", MaintenanceScopeKind.Global);
            lower.Mode = MaintenanceMode.AllowOnly;
            src.MaintenanceWindows.AddRange(upper, lower);
            await src.SaveChangesAsync();
            bytes = await ExportAsync(src, [BackupSections.MaintenanceWindows]);
        }

        await using var dst = TestDbFactory.Create();
        var existingUpper = Window("Weekend", MaintenanceScopeKind.Global);
        existingUpper.Mode = MaintenanceMode.AllowOnly;
        var existingLower = Window("weekend", MaintenanceScopeKind.Global);
        dst.MaintenanceWindows.AddRange(existingUpper, existingLower);
        await dst.SaveChangesAsync();
        dst.ChangeTracker.Clear();

        await Restore(dst).RestoreAsync(
            bytes, Passphrase, Policies(windows: RestoreConflictPolicy.Overwrite), RestoreActor, null, CancellationToken.None);

        dst.ChangeTracker.Clear();
        (await dst.MaintenanceWindows.SingleAsync(w => w.Id == existingUpper.Id)).Mode.Should().Be(MaintenanceMode.Blackout);
        (await dst.MaintenanceWindows.SingleAsync(w => w.Id == existingLower.Id)).Mode.Should().Be(MaintenanceMode.AllowOnly);
        (await dst.MaintenanceWindows.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Restore_TargetThatResolvesToNothing_IsDroppedWithoutAbortingTheRestore()
    {
        byte[] bytes;
        await using (var src = TestDbFactory.Create())
        {
            SeedAdmin(src);
            src.MaintenanceWindows.Add(Window("Orphaned", MaintenanceScopeKind.Workflows,
                new MaintenanceWindowTarget { TargetKind = MaintenanceTargetKind.Workflow, TargetId = Guid.NewGuid() }));
            await src.SaveChangesAsync();
            bytes = await ExportAsync(src, [BackupSections.MaintenanceWindows]);
        }

        await using var dst = TestDbFactory.Create();
        var result = await Restore(dst).RestoreAsync(bytes, Passphrase, Policies(), RestoreActor, null, CancellationToken.None);

        result.Warnings.Should().BeEmpty();
        (await dst.MaintenanceWindows.Include(w => w.Targets).SingleAsync(w => w.Name == "Orphaned"))
            .Targets.Should().BeEmpty("the source target pointed at a deleted workflow, so the window gated nothing there either");
    }

    [Fact]
    public async Task Restore_ArchiveWithoutWindowSection_LeavesExistingWindowsAlone()
    {
        byte[] bytes;
        await using (var src = TestDbFactory.Create())
        {
            SeedAdmin(src);
            src.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Only workflows", DefinitionJson = "{}" });
            await src.SaveChangesAsync();
            bytes = await ExportAsync(src, [BackupSections.Workflows]);
        }
        BackupFileReader.Parse(bytes).Sections[BackupSections.MaintenanceWindows].Should().BeNull();

        await using var dst = TestDbFactory.Create();
        dst.MaintenanceWindows.Add(Window("Weekend", MaintenanceScopeKind.Global));
        await dst.SaveChangesAsync();

        var result = await Restore(dst).RestoreAsync(bytes, Passphrase, Policies(), RestoreActor, null, CancellationToken.None);

        result.Sections.Should().NotContain(r => r.Section == BackupSections.MaintenanceWindows);
        (await dst.MaintenanceWindows.SingleAsync()).Name.Should().Be("Weekend");
    }

    private sealed class SingleContextScopeFactory(NodePilotDbContext db)
        : IServiceScopeFactory, IServiceScope, IServiceProvider
    {
        public IServiceScope CreateScope() => this;
        public IServiceProvider ServiceProvider => this;
        public object? GetService(Type t) => t == typeof(NodePilotDbContext) ? db : null;
        public void Dispose() { }
    }

    private sealed class FailingRefreshEvaluator : IMaintenanceWindowEvaluator
    {
        public MaintenanceEvaluation Evaluate(Guid workflowId, Guid folderId, DateTime nowUtc) => MaintenanceEvaluation.Allowed;
        public IReadOnlyList<MaintenanceWindowSummary> GetWindowsAffecting(Guid workflowId, Guid folderId, DateTime nowUtc) => [];
        public Task RefreshAsync(CancellationToken ct) => throw new InvalidOperationException("database unavailable");
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles) { try { File.Delete(f); } catch { /* best effort */ } }
    }
}
