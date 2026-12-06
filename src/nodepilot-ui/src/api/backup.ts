import { api, downloadFromApiPost } from './client';

// Mirrors src/NodePilot.Api/Dtos/BackupDtos.cs + the restore service result records — part
// of the system-configuration backup/restore feature (design decision ADR 0001).
export interface BackupSectionCount {
  section: string;
  count: number;
}
export interface BackupManifest {
  sections: BackupSectionCount[];
}

export interface BackupPreviewSection {
  section: string;
  inBackup: number;
  new: number;
  conflicts: number;
}
/**
 * Configuration keys an Overwrite of the settings section would change or remove. `etag` is the
 * version of the settings file the comparison was made against; a restore sends it back.
 */
export interface BackupSettingsChanges {
  changed: string[];
  removed: string[];
  etag: string;
}
export interface BackupPreviewResult {
  integrityVerified: boolean;
  appVersion: string | null;
  sections: BackupPreviewSection[];
  warnings: string[];
  settingsChanges: BackupSettingsChanges | null;
}

export type RestorePolicy = 'skip' | 'rename' | 'overwrite';

export interface SectionRestoreResult {
  section: string;
  created: number;
  overwritten: number;
  skipped: number;
  renamed: number;
}
export interface SettingsRestoreResult {
  applied: boolean;
  message: string | null;
}
export interface BackupRestoreResult {
  sections: SectionRestoreResult[];
  settings: SettingsRestoreResult | null;
  warnings: string[];
}

export const backupApi = {
  getManifest: () => api.get<BackupManifest>('/backup/manifest'),

  /** POSTs the export request and triggers a browser download of the sealed .npbackup. */
  download: (sections: string[], passphrase: string) =>
    downloadFromApiPost(
      '/backup/export',
      { sections, passphrase },
      `nodepilot-backup-${new Date().toISOString().slice(0, 10)}.npbackup`,
    ),

  preview: (file: File, passphrase: string) => {
    const form = new FormData();
    form.append('file', file);
    if (passphrase) form.append('passphrase', passphrase);
    return api.postForm<BackupPreviewResult>('/backup/preview', form);
  },

  restore: (file: File, passphrase: string, policy: string, settingsEtag: string | null) => {
    const form = new FormData();
    form.append('file', file);
    form.append('passphrase', passphrase);
    if (policy) form.append('policy', policy);
    if (settingsEtag) form.append('settingsEtag', settingsEtag);
    return api.postForm<BackupRestoreResult>('/backup/restore', form);
  },
};
