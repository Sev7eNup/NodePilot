namespace NodePilot.Api.Services.Backup;

/// <summary>
/// How a restore treats an item whose natural key already exists in the target DB.
/// </summary>
public enum RestoreConflictPolicy
{
    /// <summary>Keep the existing row untouched; map the backup id onto it. Default.</summary>
    Skip,

    /// <summary>
    /// Create the backup row under a suffixed name, leaving the existing one intact.
    /// </summary>
    Rename,

    /// <summary>Update the existing row from the backup.</summary>
    Overwrite,
}

/// <summary>
/// Per-section preview diff from an authenticated, successfully decrypted backup (K10).
/// </summary>
public sealed record BackupPreviewSection(string Section, int InBackup, int New, int Conflicts);

/// <summary>
/// Preview of what a restore would do. A successful v4 preview has already authenticated and
/// decrypted the complete payload, so <see cref="IntegrityVerified"/> is true (K5/K10).
/// </summary>
public sealed record BackupPreviewResult(
    bool IntegrityVerified,
    string? AppVersion,
    IReadOnlyList<BackupPreviewSection> Sections,
    IReadOnlyList<string> Warnings,
    BackupSettingsChanges? SettingsChanges);

/// <summary>
/// Configuration keys of the runtime settings file that an Overwrite of the settings section
/// would change or remove. Names only, never values. Null when the backup has no settings.
/// <see cref="Etag"/> is the version of the file the comparison was made against; an overwrite
/// must send it back and is refused when the file has changed since.
/// </summary>
public sealed record BackupSettingsChanges(IReadOnlyList<string> Changed, IReadOnlyList<string> Removed, string Etag);

/// <summary>Outcome for one restored section.</summary>
public sealed record SectionRestoreResult(
    string Section, int Created, int Overwritten, int Skipped, int Renamed);

/// <summary>Settings-file restore is reported separately and compensated if the DB commit fails (K8).</summary>
public sealed record SettingsRestoreResult(bool Applied, string? Message);

/// <summary>Full restore outcome.</summary>
public sealed record BackupRestoreResult(
    IReadOnlyList<SectionRestoreResult> Sections,
    SettingsRestoreResult? Settings,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Raised when a restore must abort (wrong passphrase, failed authentication, unresolvable refs, last-admin).
/// </summary>
public sealed class BackupRestoreException(string message) : Exception(message);
