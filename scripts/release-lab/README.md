# Release lab: install matrix for the server and desktop setups

Every release runs this matrix **before it is published** (see `RELEASING.md`, step 6). It installs the
signed setups from the release build unattended on real Windows machines, the way an operator or a
software-distribution tool would, and fails the release if any path leaves an error behind.

It exists because the unit and contract tests stop at the scripts: until 1.4.1 no PostgreSQL server
installation could complete, LocalSystem against a local SQL Server rolled back, and the bundled
`psql` was never extracted — all green in CI, all found here.

## What is checked

Both setups must upgrade directly from **each of the five latest published stable versions before
the candidate** to the candidate. The five sources are release versions, not five consecutive patch
numbers; they may cross minor or major version boundaries. Each path starts from a clean checkpoint,
installs its source release and then the candidate. Do not chain intermediate upgrades.

The lab config's `upgradeReleases` array supplies exactly five distinct source versions and their
original published installers. Before each release, the operator checks this list against the
published releases; the scripts validate its count, distinct older versions and installer files,
but do not fetch the release history. Missing installers or a required upgrade that cannot run
block the release. N/A is not accepted for an upgrade case.

### Server setup (`server/Invoke-ServerMatrix.ps1`, lab server VM)

Each scenario starts from the clean checkpoint. U1-U4 run once per source version: **20 upgrade
cases**, with IDs such as `U1-from-1.4.5`. All other scenarios run once (32 server scenarios total).

| Id | Identity | Database | Path | Then |
|---|---|---|---|---|
| F1 | gMSA | SQL Server | fresh install | uninstall keeping data, install again over it |
| F2 | LocalSystem | SQL Server | fresh install | uninstall with `/PURGEDATA=1` |
| F3 | gMSA | PostgreSQL | fresh install | uninstall keeping data |
| F4 | LocalSystem | PostgreSQL, port omitted | fresh install | uninstall with `/PURGEDATA=1` |
| U1 | gMSA | SQL Server | each of the five source releases, then direct update | uninstall with `/PURGEDATA=1` |
| U2 | LocalSystem | SQL Server | each of the five source releases, then direct update | uninstall keeping data |
| U3 | gMSA | PostgreSQL | each of the five source releases, then direct update | uninstall with `/PURGEDATA=1` |
| U4 | LocalSystem | PostgreSQL | each of the five source releases, then direct update | uninstall keeping data |
| I1 | LocalSystem, then gMSA | SQL Server | fresh install | a second installation as the gMSA over it |
| I2 | gMSA, then a second gMSA | SQL Server | fresh install | a second installation as the second gMSA, which may not connect to SQL Server, must roll back |
| X1 | gMSA | SQL Server | fresh install | uninstall with `/PURGEDATA=1` while the service cannot be deleted, then the same uninstall again |
| S1 | LocalSystem | SQL Server on another host | fresh install | uninstall with `/PURGEDATA=1` |
| R1 | gMSA | SQL Server | fresh install | the VM restarts |
| A | gMSA | SQL Server | fresh install | database stopped, service started, database back |
| B | gMSA | PostgreSQL, CRL removed | fresh install | the pre-flight must refuse |
| P1 | gMSA | SQL Server | fresh install | machine policy `AllSigned`, then every local PowerShell path runs |

**Pass** for an install or update: setup exit 0, `/healthz/ready` 200, the bootstrap admin signs in,
a workflow (manual trigger + log step) runs to *Succeeded*, `GET /api/admin/settings/status` answers
200 with `canRestartService: true`, and the service log has **no error
entry** (CMTrace `type="3"`) for two minutes after the setup finished. On an update the count starts
at the new service's `NodePilot.Api started` line; what the previous release logged before is
reported as `errorsBeforeNewStart`.

**Pass** for an uninstall: service, program directory, installation marker, Apps & Features entry and
the product's firewall rules are gone; the database is still there; the data directory is kept, or gone
with `/PURGEDATA=1`. The reinstall in F1 must accept the kept data: no new admin, the old one signs
in, the imported workflow is still there.

**I1** passes when the second installation runs as the gMSA, the signing key's owner moved to the
gMSA, the existing admin still signs in and no error entry appears. **I2** creates a SQL login for
the second gMSA and denies it `CONNECT SQL`, so its service never becomes ready and the setup has to
roll back. It passes when the second installation exits non-zero and the first gMSA is back: the
service runs as it and becomes ready, the existing admin signs in, the signing key belongs to it,
the install directory has the same access rules as before, the second gMSA's SID is on neither the
directory nor `NodePilot.Api.exe`, and no log reports `ROLLBACK ALSO FAILED`. **X1** denies
Administrators the right to delete the service before it uninstalls. It passes when that attempt
leaves the service, `deploy\Uninstall-NodePilot.ps1`, the installation marker, the Apps & Features
entry and the data directory in place and the setup log reports that the uninstall could not
finish, and when the same uninstall, with the right restored, meets the uninstall criteria above.
**S1** covers the
computer-account path (`DOMAIN\HOST$`), which only a SQL Server on another host sees; it needs the
optional `remoteSql` block in the config and reports N/A without it. That server is not restored by a
checkpoint, so the scenario refuses an existing database of the configured name and afterwards drops
its database, and the login only if it created it. **R1** passes when, after a restart, the service
comes up on its own (SQL Server starts delayed, so NodePilot boots before its database), becomes
ready within five minutes, and logs no error entry.

**A** passes when `Start-Service` returns within 30 s while the database is down, the wait line
names the connection error, and the service becomes ready on its own once the database is back,
without an error entry. **B** passes when the setup refuses before installing anything and its abort message
names the failed certificate revocation validation.

**P1** sets the machine execution policy to `AllSigned` the way a GPO does, then runs
`allsigned-workflow.json` instead of the smoke workflow: a script step in the default Windows
PowerShell process, an isolated one, one in the in-process pool, a `waitForCondition` script, a
`startProgram` that starts Windows PowerShell, and a built-in activity. It passes like an install:
the run *Succeeded* and no error entry. A failed run lists its failed steps in `failedSteps`.

### Desktop setup (`desktop/Invoke-DesktopMatrix.ps1`, lab client VM)

| Step | What happens | Checked |
|---|---|---|
| T1 | fresh install | services, `/healthz/ready`, certificate; the shell, started with a DevTools port, renders the first-run setup page, and submitting it creates the first admin and opens the app; a workflow runs, no error entry for two minutes |
| T1b | the VM restarts | services come up on their own, ready within five minutes, admin signs in, no error entry |
| T2 | same setup again with the shell open | services, admin still signs in, pre-update backup, no file-in-use errors, no error entry |
| T2b | staged update with `Update-Desktop.ps1` from a payload without `postgres.exe`, which fails after both services were removed | non-zero exit, rollback reported complete, both service registrations as before, services and `/healthz/ready`, admin signs in, a workflow runs |
| T3 | uninstall, keep data | services, certificate and private key, program files, Apps & Features entry gone; database kept |
| T4 | install again | old admin signs in, no setup page, a workflow runs, no error entry |
| T5 | uninstall, `/PURGEDATA=1` | additionally the data directory and every per-user NodePilot folder gone |
| T6 | install after the purge | setup token again, the old admin is gone |
| T7 | uninstall keeping data, install with `/DISCARDDATA=1` | fresh database, the previous admin is gone |
| T8a | uninstall, `/PURGEDATA=1`, while Administrators may not delete the API service | API service, program files with `deploy\Uninstall-Desktop.ps1` and the Apps & Features entry kept; the setup log reports the abort |
| T8 | the right restored, the same uninstall again | nothing left |
| U1 (five runs) | restore the clean checkpoint for each source release, install it, create an admin and a workflow, then install the candidate directly over it | the admin signs in, pre-update backup, a workflow runs, no error entry; uninstall with `/PURGEDATA=1` |

The five upgrade cases have IDs such as `U1-from-1.4.5`, with separate logs and source/target
versions in `summary.md`. Every phase must return a passing summary; missing output fails the run.

Interactive pages (uninstall question, leftover-data page, the wizard itself) are not reachable over
PowerShell Direct and are not covered.

### Optional server installer acceptance (`server-ui/`)

The [installer acceptance runbook](server-ui/README.md) adds reproducible native wizard tests to
this matrix: navigation and full prerequisite hints, automatic repairs, certificate variants,
PostgreSQL CRL/client failures, progress, real upgrade/rollback, silent commands, uninstall and
DPI. Each case specifies its starting state, actions and pass criteria. Reusable synthetic-worker,
CRL-generation and rollback fixtures are kept beside the runbook; no previous `out/` directory or
chat history is required. This is an optional step, not a new release gate. Record Not run when
omitted, and keep preview evidence separate from real candidate-installation evidence.

### Computer-Use UI acceptance (`computer-use/`, experimental)

This run is experimental and not a release gate. After both setup matrices and the workflow suite
pass, it tests the installed release as a human would use it. The disposable desktop target is driven through the Electron shell with mouse,
keyboard, screenshots and native dialogs; the disposable server target is driven in Edge. The
server target is normally `HYD-GW1`; `HYD-CM1` is used only when configured as the disposable server
and otherwise remains an external SQL/integration fixture.

The catalog and gate live in `computer-use/README.md`, `catalog.py` and `gate.py`. It includes all
current routes, 35 node types (29 activities + 6 triggers), 23 settings sections, 10 skins + system, both locales, role boundaries,
backup/restore, integrations, tray actions and resilience cases. The complete catalog currently
contains 167 human-operated cases. `--pilot` selects a small diagnostic subset only. Every passed case requires a native Computer-Use session receipt,
screenshots, explicit checkpoint assertions, timing counters and cleanup evidence. Missing
integrations, an interrupted session, an incomplete catalog or changed release bytes blocks the run.

## Running it

```powershell
# once: copy the example, fill in the lab values; keep it outside the repository
Copy-Item scripts\release-lab\release-lab.example.json C:\lab-cred\release-lab.json

# after deploy\Build-Artifact.ps1 has written .\out
.\scripts\release-lab\server\Invoke-ServerMatrix.ps1  -ConfigPath C:\lab-cred\release-lab.json -ArtifactDir .\out -Version 1.4.6
.\scripts\release-lab\desktop\Invoke-DesktopMatrix.ps1 -ConfigPath C:\lab-cred\release-lab.json -ArtifactDir .\out -Version 1.4.6
```

Both need an elevated session on the Hyper-V host (checkpoint restore) and run independently, so
they can run at the same time. Plan for 32 server scenarios and the desktop lifecycle plus five
independent upgrade runs, including the two-minute observation windows. Results, logs and a
`summary.md` with source version, target version and verdict land in
`%TEMP%\nodepilot-release-lab\<version>\`. Either script exits nonzero if anything required failed.

Server `-Only F1,A` runs a subset while fixing something; `-Only U1` runs U1 for all five sources.
Subset summaries are marked diagnostic; the release itself needs the full run.

## Lab prerequisites

- **Server VM**: domain member, SQL Server 2022 CU1+ (default instance), PostgreSQL 16 with TLS on
  the same host, a gMSA the host may retrieve, the Kestrel certificate in `LocalMachine\My`, no .NET
  and no NodePilot. The checkpoint must be taken **with the VM off** — online checkpoints in this lab
  could not be restored.
- **PostgreSQL TLS**: the server certificate needs a CRL the service can check (the service verifies
  revocation). In the lab the CA's CRL is imported into the server VM's `LocalMachine\CA` store;
  scenario B removes it to prove the pre-flight notices.
- **Second gMSA** (for I2): another gMSA the server VM may retrieve, named in
  `server.secondGmsaAccount`. The server matrix refuses to start without it. Create it once on a
  domain controller and keep it, for example
  `New-ADServiceAccount -Name np-lab-gmsa-b -DNSHostName np-lab-gmsa-b.corp.contoso.com -PrincipalsAllowedToRetrieveManagedPassword (Get-ADComputer GW1)`.
- **Client VM**: Windows 11, no .NET, no PostgreSQL, clean checkpoint.
- **Remote SQL Server** (optional, for S1): another lab host with SQL Server 2022 CU1+ on which the
  account running the matrix is sysadmin. If its TLS certificate is self-signed, export the public
  part and name it in `remoteSql.trustCertificate`; the matrix imports it into the server VM's
  `LocalMachine\Root` after each restore, so the checkpoint stays untouched.
- **Five source releases**: the original server and desktop installers from the five latest
  published stable releases before the candidate, configured in `upgradeReleases` (replaces the
  single `previousRelease` object). The example versions 1.4.5 through 1.4.1 illustrate a 1.4.6
  candidate; replace them with the actual five releases for each run. Each entry has a `version`,
  `serverSetup`, `desktopSetup`, and the boolean flags `preinstallRuntimes`,
  `preGrantSystemForLocalSql`, `canInstallPostgres` describing that source release. The scripts
  reject fewer or more than five entries, duplicate/current/newer versions, reused installer paths
  and missing installer files before changing a VM. A source that cannot complete its PostgreSQL
  installation (`canInstallPostgres=false`) fails U3/U4 instead of skipping them.

## Known lab quirks

- `curl.exe` (Schannel) and `Invoke-WebRequest` fail against Kestrel on the server VM, a raw
  `SslStream` works; the server scripts therefore speak HTTP/1.1 by hand.
- SQL Server starts delayed-automatic; the scripts wait for it before installing.
- `unins000.exe` relaunches itself from `%TEMP%` and returns at once; the scripts wait for the `_iu*`
  process.
- `Start-Process -PassThru` reports no exit code inside a PowerShell Direct session; the scripts use
  `System.Diagnostics.Process`.
