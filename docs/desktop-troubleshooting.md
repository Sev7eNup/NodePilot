# NodePilot Desktop — Troubleshooting

For the desktop app (`NodePilot-Desktop-Setup-<version>.exe`). The server rollout has its own
troubleshooting section in [deployment-guide.md](deployment-guide.md#troubleshooting) — that guide
is written for the Windows-service install and its steps do not apply here.

## Where things are

| What | Path |
|---|---|
| Installation log (one run of the installer) | `%TEMP%\nodepilot-provision.log` |
| Application log (full diagnostics, 7 files) | `C:\ProgramData\NodePilot\logs\nodepilot-<date>.log` |
| Support log (curated extract, 90 files) | `C:\ProgramData\NodePilot\logs\nodepilot-support-<date>.log` |
| Database cluster | `C:\ProgramData\NodePilot\pgdata` |
| Shell configuration (origin + pinned certificate) | `C:\ProgramData\NodePilot\desktop.json` |
| Services | `NodePilot` (API) and `NodePilotDb` (PostgreSQL) |

Two notes that cost people time:

- **The files in `C:\ProgramData\NodePilot` are readable by administrators only.** Local users may
  list the folder itself, so Explorer opens it without a prompt; opening `logs\` or a file gives
  "access denied" — that is the intended ACL, not damage. Use an elevated terminal. If Explorer
  offers **Continue** on a subfolder, confirming it gives your account permanent full control
  there. Never grant yourself write access on `C:\ProgramData\NodePilot` itself: the backend then
  refuses to read its JWT key at the next start. Remove only the account the error names with
  `icacls C:\ProgramData\NodePilot /remove:g "<account>"`, and leave `BUILTIN\Users` in place.
- **`%TEMP%` is the temp folder of whoever the installer ran as.** If you elevated with a different
  administrator account, the log is in *that* account's temp directory, not yours.

## The first-run window stays dark after a fresh install (1.5.1 to 1.5.5)

The desktop setups 1.5.1 to 1.5.5 cannot show the first-time setup page: after a fresh installation
the window stays dark and shows `chrome-error://chromewebdata/`, so the first administrator cannot
be created there. Updating an installation that already has an administrator is not affected. Fixed
in 1.5.6.

Install the desktop setup 1.5.6 or later over the affected installation. The data is kept, and
because no administrator exists yet, the setup page appears on the next start (Option A below).

## The app opens a login form instead of "create administrator"

**First check whether this is a reinstall.** NodePilot has no default account and no default
password. If an earlier installation was uninstalled with *Keep data* (or setup was told to keep the
existing data), the database still holds the administrator created back then — the login form is
correct, and that account's password is the one to use. To start over with a new administrator,
uninstall with *Delete everything*, or install with the *Delete the existing data* option.

On a first install NodePilot should show a local setup page that creates the first administrator.
It appears because the installer leaves a one-shot token at
`%LOCALAPPDATA%\NodePilot\admin-setup.handoff` for the user the app runs as.

**Before 1.2.11 this could land in the wrong profile.** The installer runs elevated; if a standard
user started it and entered a *different* administrator's credentials at the UAC prompt, the token
went to the administrator's profile while the app ran as the standard user, which never found it.
From 1.2.11 the installer resolved the interactive console user, which is still a different account
under RDP or a switched user. Setup now passes the SID of the account that started it to the
provisioner and fails explicitly when that account has no profile, instead of picking another one.
Setup run as SYSTEM by software distribution hands the token to the user signed in at the console;
with nobody signed in it stays with SYSTEM, and Option B below recovers it.

If you are on an affected installation, recover it in one of two ways.

**Option A — reinstall (simplest).** The setup token only exists while no user account exists, so
re-running a current installer puts the handoff in the right place. Nothing is lost:
the database is preserved across a reinstall.

**Option B — read the token by hand.** In an **elevated** PowerShell:

```powershell
$token = 'C:\ProgramData\NodePilot\admin-setup.token'
takeown.exe /f $token /a
icacls.exe $token /grant '*S-1-5-32-544:(R)'
Get-Content $token
```

Then sign in with the username and password you want, and paste that value into the **Setup token**
field the login page reveals on the first attempt.

> **Do not loosen the permissions any further than the two commands above.** The backend validates
> the token file's ACL before it accepts the value, and it only trusts SYSTEM, Administrators,
> TrustedInstaller and CreatorOwner. Granting your own user account or `Everyone` access makes the
> file fail that check, and **every subsequent token entry is rejected** — including the correct
> one. If that has already happened, Option A is the way out.

## "Setup completed" but the app does not start

Installers of 1.2.11 and later report a failed provisioning with a dialog naming the log. Older
ones reported success regardless, so an app that never starts after an older installer usually
means provisioning failed silently.

Read `%TEMP%\nodepilot-provision.log` — it is a full transcript of the run and ends at the failing
step. The common causes:

| In the log | Cause | Fix |
|---|---|---|
| `No free port available in range 47000-47049` (or `47100-47149`) | Every port in the pool is taken | Free some, or find the offender with `Get-NetTCPConnection -LocalPort 47000..47049` |
| `Re-install with a clean DataPath` | `pgdata` exists but `secrets\pg-superuser.secret` is gone, so the cluster's password is unrecoverable | Back up `C:\ProgramData\NodePilot\pgdata` if you need the data, then remove `C:\ProgramData\NodePilot` and reinstall |
| `API did not report /healthz/ready within the timeout` | The API service started but did not become healthy within 15 minutes | Check `C:\ProgramData\NodePilot\logs`; the first start migrates the database and is the slowest one |
| `The 'NodePilot' service stopped while starting. Starting it again.` | Setup found the API service stopped while it waited for it: Windows ended a start that had not reported back within 30 seconds, or the service crashed | Nothing, if a later start succeeds. Setup waits up to 15 minutes for the first start |
| `The 'NodePilot' service stopped with a startup error.` or `... is stopped again after 3 restarts.` | The service cannot start: its configuration failed a startup check, or it keeps crashing | See the newest file in `C:\ProgramData\NodePilot\logs` and the Application event log (source `.NET Runtime`); for a slow first start also [av-exclusions.md](av-exclusions.md) |
| `Setup could not stop the NodePilot installation that is already on this computer` (dialog; details in `%TEMP%\nodepilot-setup-prepare.log`) | A process under `C:\Program Files\NodePilot` could not be ended, or a service stayed "marked for deletion" | Close the Services console and any tool holding a NodePilot file open, or restart Windows, then run setup again. No program file was changed |
| `Required path not found` | The installation is incomplete | Reinstall |

## The window says the backend did not become ready

The shell waits 240 seconds for the API. The first start after an install is the slow one — it
creates the schema against a brand-new cluster.

1. Close the window and start NodePilot again. If the service simply needed longer, this is enough.
2. Otherwise check the services:

```powershell
Get-Service NodePilot, NodePilotDb
```

`NodePilotDb` must be running before `NodePilot` can be. If `NodePilotDb` is stopped, start it and
then start `NodePilot`. If the API is running but unhealthy, the reason is in
`C:\ProgramData\NodePilot\logs`.

While the database is down the API deliberately stays up and answers `503 DATABASE_UNAVAILABLE`
rather than hanging, so a NodePilot window that loads and then reports database errors means the
`NodePilotDb` service — not the app.

## The browser warns about the certificate

Expected. NodePilot terminates HTTPS on a loopback certificate that is **pinned by SHA-256 in the
Electron shell**, deliberately not installed into a system trust store. The shell trusts it; an
ordinary browser pointed at the same URL has no reason to, and will warn.

## Removing NodePilot completely

Uninstall from "Apps & features" and choose **Delete everything** when the uninstaller asks about
the data. That removes the services, the certificate with its private key, the program files,
`C:\ProgramData\NodePilot` including the database, and the `NodePilot` folders in every user
profile. Unattended: `unins000.exe /VERYSILENT /SUPPRESSMSGBOXES /PURGEDATA=1`. Afterwards a new
installation starts empty.

If the uninstaller reports that something could not be removed, the details are in
`%TEMP%\nodepilot-uninstall.log`.

**If the uninstaller did not ask about the data,** the installation predates that question: its
uninstaller always keeps `C:\ProgramData\NodePilot`, and the leftover folder's ACL excludes your own
account. Install the
current version over the old one and uninstall that, or take ownership and delete the folder by hand
in an elevated shell:

```powershell
takeown.exe /f 'C:\ProgramData\NodePilot' /r /a
icacls.exe 'C:\ProgramData\NodePilot' /grant '*S-1-5-32-544:(F)' /t
Remove-Item 'C:\ProgramData\NodePilot' -Recurse -Force
```

## Antivirus

The installer sets no antivirus exclusions. NodePilot starts PowerShell child processes and runs
generated scripts out of `%TEMP%`, which endpoint protection may block. The hand-off document for a
security team is [av-exclusions.md](av-exclusions.md).

Note that this is separate from the blue **"Windows protected your PC"** dialog on first launch of
a downloaded installer — that is SmartScreen, which ignores antivirus exclusion lists entirely. See
[First run: the SmartScreen prompt](deployment-guide.md#first-run-the-smartscreen-prompt).

## Still stuck

Open an issue at [github.com/Sev7eNup/NodePilot/issues](https://github.com/Sev7eNup/NodePilot/issues)
with the version, the last ~50 lines of `%TEMP%\nodepilot-provision.log`, and the output of
`Get-Service NodePilot, NodePilotDb`. If the app started at all, attach the application log around
the time of the problem as well — it keeps only seven files and rolls again at 100 MB, so secure it
before it ages out. The full inventory, including what NodePilot deliberately does not log, is at
[Logs & diagnostics](https://www.nodepilot.run/docs/en/deployment/logs/).

For anything security-relevant use the private channel in [SECURITY.md](../SECURITY.md) instead.
