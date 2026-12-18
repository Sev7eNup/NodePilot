using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using NodePilot.Data;

namespace NodePilot.Api.Services.Backup.Parts;

/// <summary>
/// Exports maintenance windows with their folder and workflow targets. DependsOn Folders +
/// Workflows so the targets remap on restore.
/// </summary>
public sealed class MaintenanceWindowBackupPart(NodePilotDbContext db) : IBackupPart
{
    public string Key => BackupSections.MaintenanceWindows;
    public IReadOnlyList<string> DependsOn => [BackupSections.Folders, BackupSections.Workflows];

    public Task<int> CountAsync(CancellationToken ct) => db.MaintenanceWindows.CountAsync(ct);

    public async Task<JsonNode> ExportAsync(BackupExportContext ctx, CancellationToken ct)
    {
        var windows = await db.MaintenanceWindows.AsNoTracking()
            .Include(w => w.Targets)
            .OrderBy(w => w.Name).ThenBy(w => w.Id)
            .ToListAsync(ct);

        var items = new JsonArray();
        foreach (var w in windows)
        {
            var targets = new JsonArray();
            foreach (var t in w.Targets.OrderBy(t => t.TargetKind).ThenBy(t => t.TargetId))
                targets.Add(new JsonObject { ["targetKind"] = t.TargetKind.ToString(), ["targetId"] = t.TargetId.ToString() });

            items.Add(new JsonObject
            {
                ["name"] = w.Name,
                ["description"] = w.Description,
                ["isEnabled"] = w.IsEnabled,
                ["mode"] = w.Mode.ToString(),
                ["scopeKind"] = w.ScopeKind.ToString(),
                ["recurrence"] = w.Recurrence.ToString(),
                ["oneTimeStartUtc"] = Utc(w.OneTimeStartUtc),
                ["oneTimeEndUtc"] = Utc(w.OneTimeEndUtc),
                ["weeklyDaysMask"] = w.WeeklyDaysMask,
                ["weeklyStartMinuteOfDay"] = w.WeeklyStartMinuteOfDay,
                ["weeklyEndMinuteOfDay"] = w.WeeklyEndMinuteOfDay,
                ["cronExpression"] = w.CronExpression,
                ["durationMinutes"] = w.DurationMinutes,
                ["timeZoneId"] = w.TimeZoneId,
                ["deferralPolicy"] = w.DeferralPolicy.ToString(),
                ["targets"] = targets,
            });
        }
        return new JsonObject { ["items"] = items };
    }

    // The columns hold UTC; the database can hand them back unspecified.
    private static DateTime? Utc(DateTime? value) =>
        value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
