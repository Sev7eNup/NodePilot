using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using NodePilot.Api.Audit;
using NodePilot.Api.Dtos;
using NodePilot.Api.Services.Backup;
using NodePilot.Core.Audit;

namespace NodePilot.Api.Controllers;

/// <summary>
/// System-configuration backup (ADR 0001). Admin-only — an export reads every secret-bearing
/// resource (credentials, secret globals, user password hashes) and seals them behind a passphrase.
/// </summary>
[ApiController]
[Route("api/backup")]
[Authorize(Roles = "Admin")]
[EnableRateLimiting("backup")]
public sealed class BackupController : ControllerBase
{
    private readonly BackupService _backup;
    private readonly BackupRestoreService _restore;
    private readonly IAuditWriter _audit;
    private readonly ILogger<BackupController> _logger;

    public BackupController(BackupService backup, BackupRestoreService restore, IAuditWriter audit, ILogger<BackupController> logger)
    {
        _backup = backup;
        _restore = restore;
        _audit = audit;
        _logger = logger;
    }

    /// <summary>What a backup could contain, with row counts per section.</summary>
    [HttpGet("manifest")]
    public async Task<ActionResult<BackupManifestResponse>> Manifest(CancellationToken ct)
    {
        var manifest = await _backup.GetManifestAsync(ct);
        return Ok(new BackupManifestResponse(
            manifest.Sections.Select(s => new BackupSectionCountDto(s.Section, s.Count)).ToList()));
    }

    /// <summary>
    /// Produces a sealed <c>.npbackup</c> file for the selected sections. The passphrase is never
    /// logged; the audit row records only which sections were exported and how many secrets.
    /// </summary>
    [HttpPost("export")]
    public async Task<IActionResult> Export(BackupExportRequest request, CancellationToken ct)
    {
        if (request is null || request.Sections is null)
            return BadRequest(new { error = "Sections are required." });

        BackupExportResult result;
        try
        {
            result = await _backup.ExportAsync(request.Sections, request.Passphrase ?? "", User.Identity?.Name, ct);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (BackupExportException ex)
        {
            return Conflict(new { error = ex.Message });
        }

        await _audit.LogAsync(AuditActions.BackupExported, "Backup", null,
            AuditDetails.Json(
                ("sections", string.Join(",", result.IncludedSections)),
                ("autoIncluded", string.Join(",", result.AutoIncludedSections)),
                ("counts", string.Join(",", result.Counts.Select(count => $"{count.Section}:{count.Count}"))),
                ("containsSecrets", result.ContainsSecrets.ToString()),
                ("warnings", "0")),
            ct);

        var filename = $"nodepilot-backup-{DateTime.UtcNow:yyyyMMdd-HHmmss}.npbackup";
        return File(result.Content, "application/octet-stream", filename);
    }

    /// <summary>
    /// Dry-run a restore: authenticates and decrypts the complete archive, then reports
    /// per-section new/conflict counts without writing.
    /// </summary>
    [HttpPost("preview")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(BackupSections.MaximumUploadBytes)]
    public async Task<ActionResult<BackupPreviewResult>> Preview(
        IFormFile file, [FromForm] string? passphrase, CancellationToken ct)
    {
        if (file is null || file.Length == 0) return BadRequest(new { error = "Backup file is required." });
        if (file.Length > BackupSections.MaximumArchiveBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = "Backup files must not exceed 64 MiB." });
        var bytes = await ReadAllAsync(file, ct);
        try
        {
            return Ok(await _restore.PreviewAsync(bytes, passphrase, ct));
        }
        catch (BackupFormatException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (BackupRestoreException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (Exception ex) when (IsMalformedContent(ex))
        {
            // Security: don't append raw ex.Message — a malformed file surfaces parser / crypto
            // internals. The curated reason is enough; full detail goes to the server log.
            _logger.LogWarning(ex, "Backup preview rejected malformed content");
            return BadRequest(new { error = "Malformed backup content." });
        }
    }

    /// <summary>
    /// Applies a restore. Requires the passphrase, authenticates the encrypted payload, validates
    /// references, and writes all DB sections in one transaction. Runtime settings use an atomic
    /// file replacement with compensation if the database commit fails.
    /// </summary>
    [HttpPost("restore")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(BackupSections.MaximumUploadBytes)]
    public async Task<ActionResult<BackupRestoreResult>> Restore(
        IFormFile file, [FromForm] string passphrase, [FromForm] string? policy,
        [FromForm] string? settingsEtag, CancellationToken ct)
    {
        if (file is null || file.Length == 0) return BadRequest(new { error = "Backup file is required." });
        if (file.Length > BackupSections.MaximumArchiveBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = "Backup files must not exceed 64 MiB." });
        if (string.IsNullOrEmpty(passphrase)) return BadRequest(new { error = "Passphrase is required for restore." });

        if (ParsePolicies(policy, out var policyError) is not { } policies)
            return BadRequest(new { error = policyError });

        var bytes = await ReadAllAsync(file, ct);
        BackupRestoreResult result;
        try
        {
            result = await _restore.RestoreAsync(bytes, passphrase, policies, this.GetCurrentUserId(), settingsEtag, ct);
        }
        catch (BackupFormatException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (BackupRestoreException ex)
        {
            // Conflict: wrong passphrase, incomplete restore, unresolvable refs, or last-admin guard.
            return Conflict(new { error = ex.Message });
        }
        catch (Exception ex) when (IsMalformedContent(ex))
        {
            // An authenticated but structurally malformed file (e.g. one with a non-GUID id)
            // with a non-GUID id) must surface as a clean 400, not a 500. Security: don't append
            // raw ex.Message — it surfaces parser / crypto internals; detail goes to the log.
            _logger.LogWarning(ex, "Backup restore rejected malformed content");
            return BadRequest(new { error = "Malformed backup content." });
        }

        await _audit.LogAsync(AuditActions.BackupRestored, "Backup", null,
            AuditDetails.Json(
                ("sections", string.Join(",", result.Sections.Select(r => $"{r.Section}:+{r.Created}/~{r.Overwritten}/={r.Skipped}/»{r.Renamed}"))),
                ("policies", string.Join(",", result.Sections.Select(section =>
                    $"{section.Section}:{policies.GetValueOrDefault(section.Section, RestoreConflictPolicy.Skip)}"))),
                ("settings", result.Settings?.Applied.ToString() ?? "n/a"),
                ("warnings", result.Warnings.Count.ToString())),
            ct);

        if (result.Warnings.Count > 0)
            _logger.LogWarning("Backup restore completed with {Count} warning(s): {Warnings}",
                result.Warnings.Count, string.Join(" | ", result.Warnings));
        return Ok(result);
    }

    // Exceptions that indicate the authenticated file's JSON is structurally wrong — a bad GUID,
    // wrong value kind, unknown enum, etc. — rather than a server fault. Mapped to 400.
    private static bool IsMalformedContent(Exception ex) =>
        ex is FormatException or System.Text.Json.JsonException or ArgumentException
            or InvalidOperationException or OverflowException;

    private static async Task<byte[]> ReadAllAsync(IFormFile file, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    /// <summary>
    /// Parses the policy string: comma-separated <c>section=policy</c> pairs, plus an optional bare
    /// token (e.g. <c>overwrite</c>) that sets the default for every section. An unknown policy or
    /// section key returns null with an error, because restore is fail-closed (ADR 0001).
    /// </summary>
    private static Dictionary<string, RestoreConflictPolicy>? ParsePolicies(string? policy, out string? error)
    {
        error = null;
        var result = new Dictionary<string, RestoreConflictPolicy>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(policy)) return result;

        // Use BackupSections.All, not a local copy, so a bare global token like "overwrite"
        // applies to every section instead of silently missing newly added ones.
        var allSections = BackupSections.All;
        foreach (var token in policy.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = token.IndexOf('=');
            var value = eq < 0 ? token : token[(eq + 1)..].Trim();
            var name = Enum.GetNames<RestoreConflictPolicy>()
                .FirstOrDefault(candidate => string.Equals(candidate, value, StringComparison.OrdinalIgnoreCase));
            if (name is null)
            {
                error = $"Unknown restore policy '{value}'. Allowed: skip, rename, overwrite.";
                return null;
            }
            var parsed = Enum.Parse<RestoreConflictPolicy>(name);

            if (eq < 0)
            {
                foreach (var s in allSections) result[s] = parsed;
                continue;
            }
            var key = token[..eq].Trim();
            var section = allSections.FirstOrDefault(
                candidate => string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase));
            if (section is null)
            {
                error = $"Unknown backup section '{key}'. Allowed: {string.Join(", ", allSections)}.";
                return null;
            }
            result[section] = parsed;
        }
        return result;
    }
}
