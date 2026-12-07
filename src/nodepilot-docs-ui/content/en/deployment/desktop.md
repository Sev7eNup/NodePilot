# Desktop app

The desktop app is a local NodePilot package for Windows 11 x64. One installer sets up the API, the product interface, the Electron shell and PostgreSQL. External runtimes, an external database and internet access are not required during installation.

## Where it fits

Suitable for:

- Productive automation on a single Windows system
- Local schedule, file, database and event-log triggers
- Outbound WinRM, REST, SQL, SMTP and alerting connections
- Offline installation

Not suitable for:

- Access from other systems
- Inbound webhooks
- An external REST or trigger API
- LDAP, Windows SSO, OIDC or SCIM
- High availability

## Runtime architecture

```text
Electron shell
      |
      | HTTPS on localhost, certificate pinned
      v
Windows service "NodePilot"      LocalSystem
      |
      v
Windows service "NodePilotDb"    NetworkService
      |
      v
PostgreSQL 16 on 127.0.0.1
```

The services start at system startup. Closing the Electron window stops no workflows or triggers.

If `NodePilotDb` stops or hangs during operation, the API stays reachable and the interface shows a
database outage. Database accesses answer quickly with 503, workflows wait at durable step
boundaries, and operation resumes automatically once the PostgreSQL check succeeds. Diagnosis:
`/healthz/ready` and `/healthz/database`. Details and timeout settings:
[Database providers](../configuration/database).

The window and tray icons follow the colour of the skin chosen in the interface. The icon of the executable, the installer and the Start-menu entry stays the blue default, because Windows resolves those icons from the file itself.

## Installed paths

| Path | Contents |
|---|---|
| `C:\Program Files\NodePilot\app` | The self-contained API and product interface |
| `C:\Program Files\NodePilot\desktop` | The Electron shell |
| `C:\Program Files\NodePilot\pgsql` | The PostgreSQL server runtime |
| `C:\Program Files\NodePilot\tools\np` | The `np` operations CLI (the desktop package does not add it to `PATH`) |
| `C:\Program Files\NodePilot\tools\mcp` | `nodepilot-mcp` — the MCP server for AI agents |
| `C:\ProgramData\NodePilot\pgdata` | PostgreSQL data |
| `C:\ProgramData\NodePilot\logs` | Application logs |
| `C:\ProgramData\NodePilot\backups` | Update backups |
| `C:\ProgramData\NodePilot\desktop.json` | The link between the shell and the backend |

## Security model

`Deployment:Mode=Desktop` applies the following rules:

- Kestrel binds to loopback only.
- No inbound firewall rule is created.
- PostgreSQL binds to `127.0.0.1` only.
- A self-signed certificate protects the local HTTPS connection.
- Electron verifies the certificate's SHA-256 fingerprint.
- The certificate is not installed as a global root CA.
- Electron uses `contextIsolation`, `sandbox` and `webSecurity`.
- Node integration, external navigation and permission requests are disabled. The product window has no preload bridge; only the first-run setup window has a narrow one that submits the username and password. The only pop-up allowed is the documentation window under `/docs`.
- Downloads are allowed only from the application's own origin; the native Save As dialog picks the destination.

An ordinary browser may show a certificate warning for the local URL. The supported access route is the Electron shell.

## Permissions for local and remote execution

The API runs as LocalSystem. Two distinct cases follow from that:

| Activity target | Identity |
|---|---|
| A local `runScript` activity without a machine | `NT AUTHORITY\SYSTEM` |
| Remote execution with a machine | The stored credential |

Credential-less Kerberos delegation is not provided for in desktop mode.

## Installer availability

`NodePilot-Desktop-Setup-<version>.exe` is an asset on the [latest release](https://github.com/Sev7eNup/NodePilot/releases/latest); the matching checksums are in `NodePilot-<version>.SHA256SUMS.txt`.

Even the signed installer triggers SmartScreen on first launch once it has been downloaded — the certificate is self-signed and carries no reputation. Explanation and procedure: [First launch: the blue SmartScreen window](./production#first-launch-the-blue-smartscreen-window).

The installer also remains a build target of the repository — the section below describes how to produce it yourself. A self-built `.exe` is additionally **unsigned** until it is signed with your own Authenticode certificate.

## Building the installer

### Prerequisites on the build system

- .NET 10 SDK
- Node.js and npm
- Inno Setup 6 with `ISCC.exe`
- A PostgreSQL 16 binaries directory `pgsql`
- An Authenticode certificate for distribution

Build from `deploy\desktop`:

```powershell
Set-Location deploy\desktop
.\Build-DesktopInstaller.ps1 `
  -PgBinariesPath "C:\Packages\pgsql" `
  -Version <version>
```

Result:

```text
out\NodePilot-Desktop-Setup-<version>.exe
```

The build:

1. publishes the API self-contained for `win-x64`,
2. publishes the operator clients (`np`, `nodepilot-mcp`) self-contained to `tools\np` and `tools\mcp`,
3. builds the React interface,
4. copies the required PowerShell modules,
5. packages the Electron shell,
6. takes over the required part of PostgreSQL,
7. produces the Inno Setup installer.

The resulting installer has to be Authenticode-signed before distribution.

## Installation

1. Transfer the signed installer to the Windows 11 target system.
2. Start the installer and confirm the UAC prompt.
3. Let the provisioning finish completely.
4. Start the Electron shell.
5. Create a local admin account in the setup dialog.

NodePilot has **no default account and no default password**. The name and password entered in the
setup dialog (at least 8 characters) are the administrator's sign-in from then on.

If data from an earlier, uninstalled NodePilot is still on the computer, setup asks what to do with it:

| Choice | Effect |
|---|---|
| Keep the existing data | Continues with the old database. The setup dialog does not appear; sign in with the administrator account created back then. |
| Delete the existing data and start fresh | Deletes `C:\ProgramData\NodePilot` before installing. The shell asks for a new administrator. |

Unattended, setup keeps the data; `/DISCARDDATA=1` deletes it.

The installer:

- installs the files,
- initializes PostgreSQL,
- registers `NodePilotDb` and `NodePilot`,
- creates the loopback certificate,
- writes the production configuration,
- sets the ACLs,
- creates `desktop.json`,
- hands the one-time setup token to the Electron shell in a protected way.

The setup token goes to the profile of the user who **started** the installer — the user the shell
then runs as. That is not necessarily the account the installer runs under: the installer runs
elevated, and if a standard user enters the credentials of a *different* administrator account at
the UAC prompt, those are two different profiles. The console user is no substitute either, since
under Remote Desktop or a switched user it is someone else. The installer therefore identifies the
account that started it and hands the token to exactly that account. If that account cannot be
determined, provisioning fails with a message instead of handing the token to another profile.
When software distribution runs the installer as SYSTEM, no shell runs as that account; the token
then goes to the user signed in at the console, or stays with SYSTEM when nobody is signed in.

If the provisioning fails, the installer reports it with a pointer to its log at
`%TEMP%\nodepilot-provision.log` and does not start the shell — rather than reporting a successful
installation that then does not start. Causes and remedies are in
[desktop troubleshooting](https://github.com/Sev7eNup/NodePilot/blob/main/docs/desktop-troubleshooting.md),
and an overview of every log file is under [Logs & diagnostics](logs).

The desktop setups 1.5.1 to 1.5.5 show a dark window instead of the first-time setup after a fresh
installation, so the first administrator cannot be created there. Install the desktop setup 1.5.6
or later over the affected installation. The data is kept, and because no administrator exists yet,
the setup page appears on the next start.

## The documentation on the machine

The package ships this documentation with it; the API serves it at `/docs`. The documentation
button at the bottom left of the sidebar, next to the skin and language controls, opens it in a
window of its own — without signing in and without internet
access, matching the installed version. Links that lead out of the documentation (GitHub,
releases) are handed to the system browser; the shell never renders foreign content itself.

It is available while the `NodePilot` service is running — including when the database is
temporarily unreachable. If the service does not start at all, only the provisioning log helps.

## Verifying the installation

```powershell
Get-Service NodePilotDb, NodePilot
Get-Content "$env:ProgramData\NodePilot\desktop.json"
```

Expected results:

| Check | Expectation |
|---|---|
| `NodePilotDb` | `Running` |
| `NodePilot` | `Running` |
| The Electron shell | The product interface with no certificate dialog |
| Admin setup | A local account can be created |
| Reboot | Both services start automatically |

The origin from `desktop.json` can be checked locally:

```powershell
$desktop = Get-Content "$env:ProgramData\NodePilot\desktop.json" | ConvertFrom-Json
Invoke-WebRequest "$($desktop.origin)/healthz/ready" -SkipCertificateCheck
```

`-SkipCertificateCheck` is available in PowerShell 7 and is intended here only for local diagnosis of the self-signed certificate that Electron pins.

## Update

A new signed installer can be run over the existing installation, and so can the same version again.
The shell may stay open; setup closes it.

The update sequence:

1. Create an ACL-protected `pg_dump` under `C:\ProgramData\NodePilot\backups` (the newest three are kept).
2. End the shell and the `np`/`nodepilot-mcp` clients, stop both services and wait until their
   processes have exited — before any file is replaced.
3. Replace the binaries.
4. Reuse the existing PostgreSQL data directory: accounts, workflows and settings are kept.
5. Re-provision the services.
6. Check the health endpoint. If Windows ends a slow first start of the API service, setup starts it again.

If the running installation cannot be stopped, setup aborts before it changes any program file and
names its log, `%TEMP%\nodepilot-setup-prepare.log`.

`Update-Desktop.ps1` additionally offers a staged update with rollback for binaries, configuration and database.

**Runtime security updates come with the desktop package.** The API, `np` and `nodepilot-mcp` carry
their own .NET runtime. A machine-wide .NET or Windows update does not replace it, so an existing
installation receives a patched runtime only by installing a new desktop package over it. Desktop
packages from 1.5.5 on bundle .NET 10.0.15, the security update of November 2026. Packages from
1.5.4 on already close the Kestrel advisories CVE-2026-88092 and CVE-2026-70188 that affect 10.0.12
and earlier. Update every older desktop installation with such a package.

PostgreSQL major upgrades and Electron auto-update are not part of the current desktop version.

## Uninstalling

Uninstall NodePilot from *Apps & features*. The uninstall always removes:

- the shell and the `np`/`nodepilot-mcp` clients, if they are running,
- both Windows services,
- the loopback certificate including its private key,
- the files under `C:\Program Files\NodePilot`.

It then asks about the data:

| Choice | Effect |
|---|---|
| Keep data | `C:\ProgramData\NodePilot` stays: database, keys, settings, logs and backups. A later installation continues with it; sign in with the existing account. |
| Delete everything | Also deletes `C:\ProgramData\NodePilot` and the `NodePilot` folders in every user profile (`%APPDATA%`, `%LOCALAPPDATA%`: the shell's session and the `np`/`nodepilot-mcp` configuration). Cannot be undone. The next installation starts with an empty database and asks for a new administrator. |
| Cancel | Nothing is removed. |

Unattended, the data is kept:

```powershell
& 'C:\Program Files\NodePilot\unins000.exe' /VERYSILENT /SUPPRESSMSGBOXES               # keep data
& 'C:\Program Files\NodePilot\unins000.exe' /VERYSILENT /SUPPRESSMSGBOXES /PURGEDATA=1  # delete everything
```

"Delete everything" cannot be undone. Create a backup beforehand if the data may still be needed.

If something could not be removed, the uninstaller says so and names its log,
`%TEMP%\nodepilot-uninstall.log`.

## Backup and moving systems

To protect the configuration:

1. Create a system configuration backup in NodePilot.
2. Store the backup file and the passphrase separately.
3. For a complete history, also back up PostgreSQL.

Copying `pgdata` to another machine is not a supported migration route. With DPAPI in use, credentials are bound to the machine. The supported move uses the system configuration backup, so that secrets are re-encrypted on the target system.

## Known limits

- The installer has to be signed as part of the release process.
- PostgreSQL major upgrades are not automated.
- Electron has no auto-updater.
- Installation and rollback need a test on a clean Windows 11 VM.
- Desktop mode is deliberately limited to a local single machine.

The complete build and validation details are in `deploy\desktop\README.md`.
