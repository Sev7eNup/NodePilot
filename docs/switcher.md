# NodePilot Switcher

The NodePilot Switcher is a small, local Windows utility for machines that host both
NodePilot and Microsoft System Center Orchestrator. It ensures that only one orchestration stack
is configured to run after a restart and that the selected stack uses an exact workload allowlist.

## Managed services

- NodePilot: resolved from the server installation marker, the desktop handoff, or the default
  service name `NodePilot`. The resolved service must run `NodePilot.Api.exe`.
- System Center Orchestrator: the exact local service names `omanagement`, `oremoting`, `omonitor`,
  and `orunbook`, when installed.

`NodePilotDb`, SQL Server, PostgreSQL, IIS, and remote services are never controlled. The utility
requires elevation and does not expose a network API.

## Switching behavior

Before a switch, the app asks for confirmation because running workflows can be interrupted. It
sets all managed services to manual start, stops the old side, and only then configures and starts
the target side. NodePilot and the installed System Center services are restored as automatic,
the same start mode the NodePilot installer sets. NodePilot waits for its database at startup
itself (`Database:StartupWaitSeconds`, 300 seconds by default), so a delayed start is not needed.

Each service gets 30 seconds for a graceful stop, except `oremoting` and `omonitor`: Microsoft
documents that these SCOrch services do not exit cleanly, so the switcher force-stops them
immediately. In both the immediate and fallback force-stop paths, the utility re-queries the Service
Control Manager and terminates only the process id currently owned by that allowlisted service. It
never matches arbitrary processes by name. A service that is still starting or already stopping
cannot accept the stop request; it goes through the same graceful wait and forced-stop fallback
instead of failing the stop.

The switch completes as soon as the live service states, persisted start modes, and exact workload
allowlist have been verified. There is no fixed post-switch delay. If stopping, starting, or final
verification fails, the app attempts to stop every managed service and leaves their start modes set
to manual. It never starts the target before the source is fully stopped and it never automatically
rolls back to the old orchestrator.

Before any start mode or service is changed, the switcher reads and validates the target's
allowlist. An unavailable, unreadable, empty, ambiguous, or incomplete list aborts the switch
without changing a service. Entries may be separated by commas, semicolons, or line breaks.
A name containing a separator is wrapped in `"..."` or `'...'` (a doubled quote is a literal quote,
e.g. `'Bob''s Job'`); a quote inside a name, such as `Bob's Job`, needs no wrapping. A quoted name
must stay on one line, and malformed quoting aborts the switch.
Whitespace and case-insensitive duplicates are removed. Each entry is either a GUID or an exact,
unique name; use the GUID when names are duplicated.

Switching to NodePilot is also rejected before any service mutation while the interactive SCOrch
Runbook Designer is open. The designer reconnects by restarting `omanagement`; terminating it
automatically could discard unsaved runbook edits, so the operator must save and close it first.

When switching to NodePilot, the switcher also stops and verifies every pending, queued, or running
SCOrch job before it stops the SCOrch services. This prevents a job that SCOrch still records as
active from resuming the next time its runbook server starts.

After the target services are running:

- NodePilot permanently enables every listed workflow, disables every unlisted workflow, cancels
  running or pending executions of unlisted workflows, and then verifies that the enabled set
  exactly matches the allowlist. This covers every workflow, also on servers with more than 500. A single live operations snapshot identifies which unlisted
  workflows actually have active executions; inactive workflows no longer cause one redundant
  `cancel-all` process each. The switcher uses `np.exe` and its DPAPI-protected named session;
  the profile therefore needs an Admin or Operator login with access to every workflow.
- The switcher starts NodePilot with the service start parameter `--hold-dispatch`. Triggers fire
  and runs are queued as usual, but none starts until the allowlist is applied; queued runs of
  workflows the switch disabled are then cancelled instead of started. The hold lasts 30 seconds
  and the switcher extends it every 10 seconds (service control code 200) until the allowlist is
  verified, then releases it (code 201). If the switcher stops or a control code fails, the hold
  ends on its own after at most 30 seconds, and never later than 10 minutes after the start;
  NodePilot then dispatches as it does without a hold. A failed control code does not fail the
  switch. Any other start of the service, by the installer, Windows or `sc start`, is never held.
- SCOrch stops every pending or running job whose runbook is not listed, starts one job for each
  listed runbook that has no active job, and verifies the result: no unlisted job is active, and
  every listed runbook is either running or the job this switch found running or started has left
  the active set. The calls use
  the current elevated Windows identity against the .NET Web API. Listed runbooks must be published
  and must not require input parameters, because the allowlist only supplies identities.

Any reconciliation or verification failure occurs after service mutation has begun and therefore
uses the same fail-closed cleanup as a service failure. That includes reconciliation running out of
`reconciliationTimeoutSeconds`: the switch fails with an error naming what did not settle, and the
managed services are stopped and left on manual start.

Before the source engine's services are touched, the switcher first stops the source workload's
own jobs. That step begins with a query, and a failure up to the first stopped job changes nothing
and leaves every service as it was; from the first stopped job onwards it is a mutation like any
other and arms the fail-closed cleanup. A SCOrch response that is not a readable collection — a
truncated body under HTTP 200, an error page, an unsupported `$filter` — is reported with the
request URL and the beginning of the body, because the parser message alone does not say which
call broke.

## Configuration and allowlist paths

The switcher loads the first applicable configuration source:

1. `--config <absolute-file-path>`
2. `%ProgramData%\NodePilot\Switcher\switcher.json`
3. `switcher.json` next to the executable

When no configuration exists, the error names every location that was checked.

Both the server artifact and the standalone zip include a template next to the executable, so the
utility is configurable wherever it is unpacked. For a machine-wide configuration, copy the
template to `%ProgramData%\NodePilot\Switcher`.

Any user may create folders under `%ProgramData%`, and the switcher runs elevated, so the
machine-wide file is used only while administrators alone control it: `switcher.json`,
`%ProgramData%\NodePilot\Switcher` and `%ProgramData%\NodePilot` must be owned by Administrators or
SYSTEM, and no other account may hold write, delete or permission rights on them, inherited entries
included (TrustedInstaller is accepted as well). Otherwise the system check reports the folder or
file and the account, both switch buttons stay disabled, and the switcher does **not** fall back to
the template next to the executable. The switcher creates both folders that way itself and takes
ownership of its own folder at every start; a folder created by hand inherits write access for
`BUILTIN\Users` from `%ProgramData%`. On a machine without a NodePilot server installation, repair
it like this:

```powershell
$folder = "$env:ProgramData\NodePilot"
icacls $folder /setowner '*S-1-5-32-544'
icacls $folder /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F'
```

Do not run this on a NodePilot server: there `%ProgramData%\NodePilot` is the service's data
directory. When the service runs under its own account (gMSA), that directory grants the account
write access by design, so a machine-wide configuration is rejected; use the configuration next to
the executable, which the installer fills in, or `--config`.

`cliPath` is optional. Left at `null`, the switcher locates `np.exe` through the installation
marker `HKLM\SOFTWARE\NodePilot\Server` (`InstallPath` plus `tools\np`) and then through the machine
PATH; a configured value wins and stays relative to the configuration file. Only the machine PATH
counts, not the PATH of the elevated session, which also contains the approving administrator's
user PATH; relative entries are skipped. The template ships without a `cliPath` because a relative
path only points at the installation while the configuration sits inside it. When no `np.exe` is
found, only the switch to NodePilot is unavailable; the way back to System Center does not use it.

Whichever `np.exe` is used, it and its folder must meet the same rule as the machine-wide
configuration (owned by Administrators or SYSTEM, writable by nobody else) and must be on a local
drive. Otherwise a switch to NodePilot stops in its preflight, before any service is changed, with
an error naming the path and the account. The installation directory meets the rule.

`serverUrl` is filled in by the server installer from the hostname and HTTPS port it just
configured, so the switcher passes `--server` on every `np` call. It is written only into the copy
next to the executable; a machine-wide configuration under `%ProgramData%\NodePilot\Switcher`
wins at load time and stays untouched. Left empty, `np` falls back to its own configuration, which
is stored per user - the account that ran setup is not the account that runs the switcher, so that
fallback usually fails with "No server URL configured".

An update preserves the entire configuration beside the executable, including SCOrch endpoints,
allowlists and profiles. It reads and validates the file before replacing any files, then restores
the original bytes after verifying the new artifact. An unreadable or invalid file aborts the update
before the replacement. If the server URL is unset, the update derives one from the installed
`AllowedHosts` and Kestrel HTTPS port. Install and update share the URL helper,
`deploy/SwitcherConfig.ps1`.

After the NodePilot service reaches SCM Running, the API may still be preparing its database.
The switcher retries only its initial workflow inventory read when `np` reports connection
refused or HTTP 503 (exit code 5), within one `commandTimeoutSeconds` budget. Authentication,
certificate, configuration and other errors still stop the switch immediately. Workflow changes
and the final verification read are never replayed by this startup wait.

Both allowlist paths must be absolute paths and may point either to a local file (`C:\...`) or to a
UNC share (`\\server\share\...`). Relative allowlist paths are rejected. The account that starts the
elevated switcher must have read access to the files or shares.

JSON escapes every backslash, so the doubled form below is the correct one and stays recommended.
Because the file is edited by hand on the machine, `workflowAllowListPath`, `runbookAllowListPath`,
`cliPath` and `switcherKeyPath` also accept paths written with single backslashes — `"D:\Scripts\runbooks.txt"` and
`"\\fileserver\automation\runbooks.txt"` load as written. The tolerance is limited to those four
properties; a stray backslash anywhere else, for instance in `profile`, remains a load error.

The configuration is loaded at every system check, not only when a switch starts. An unusable file
is reported in the activity history with its path and disables both switch buttons; correcting the
file releases them without restarting the switcher.

```json
{
  "nodePilot": {
    "workflowAllowListPath": "C:\\ProgramData\\NodePilot\\Switcher\\nodepilot-workflows.txt",
    "cliPath": null,
    "profile": "switcher",
    "serverUrl": null,
    "commandTimeoutSeconds": 30
  },
  "systemCenterOrchestrator": {
    "runbookAllowListPath": "\\\\fileserver\\automation\\scorch-runbooks.txt",
    "apiBaseUrl": "http://localhost:81",
    "runbooksPath": "api/runbooks",
    "runbookServersPath": "api/runbookServers",
    "jobsPath": "api/jobs",
    "activeJobsPath": "api/jobs?$select=Id,RunbookId,Status&$filter=Status eq 'Pending' or Status eq 'Running'",
    "stopJobPathTemplate": "api/jobs/{id}",
    "stopJobMethod": "PATCH",
    "requestTimeoutSeconds": 30,
    "reconciliationTimeoutSeconds": 60
  }
}
```

SCOrch's Web API uses Windows Authentication. Plain HTTP is accepted only for a loopback API URL;
a remote URL must use HTTPS. The endpoint fields are configurable because supported SCOrch web
component builds publish their exact contract in the OpenAPI file shipped with the Web API.

`activeJobsPath` deliberately avoids the OData `in` operator. Some Web API builds answer
`$filter=Status in ('Pending','Running')` with an HTTP 200 whose body ends after `"value":[`,
because the collection query is only evaluated once the response has already been committed and
the error can then no longer be reported. The equivalent `eq`/`or` filter works across builds, and
`$select` keeps the response to the three fields the switcher reads.

When starting a runbook, the switcher reads the available runbook servers from
`runbookServersPath` and sends their names with the job request. A listed runbook is settled once
its job is running, or once the job this switch found running or started has left the active set -
a runbook that completes in seconds would otherwise never satisfy the check, because a finished job
is no longer active. The active-jobs query cannot tell a completed job from one that failed or was
cancelled elsewhere, so a job that leaves the set for any reason counts as settled. A stale
`Pending`/`Queued` job is stopped and restarted on an available runbook server, and a job that stays
`Pending` until `reconciliationTimeoutSeconds` expires fails the switch and is named in the error.

Where the server has Windows authentication enabled (`Authentication:Windows:Enabled`, a
registered SPN, Kerberos rather than NTLM), the switcher needs no stored session and no typing at
all: whenever the CLI reports an expired session it first runs `np auth login --windows`, which
authenticates the account the switcher runs under, and then retries the interrupted command. The
attempt is logged in the activity panel; where Windows authentication is unavailable it fails
immediately and the sign-in dialog below takes over.

Note that the switcher requires elevation. Approving the UAC prompt with a *different* administrator
account runs it as that account - Kerberos then authenticates that account, and `%APPDATA%`, where
the CLI session lives, is that account's profile as well.

### Machine key for local administrators

On the NodePilot server itself the switcher needs no NodePilot account at all. The service creates
`switcher.key` next to `admin-setup.token` (override: `Security:SwitcherKeyPath`; disable:
`Security:SwitcherKey:Enabled=false`). Only the local Administrators group can read it - not the
service identity that wrote it, which keeps just a SHA-256 hash (`switcher.key.sha256`). Because the
switcher runs elevated, a member of the local Administrators group (directly or through an AD group)
can switch without a domain, Kerberos or a NodePilot password.

The switcher uses the key when the file exists and `serverUrl` is empty or an `https` URL whose host
resolves only to addresses of this machine (`localhost`, a loopback literal or the machine's own
name). The key is never sent over plain http, so a stray local listener cannot capture it - TLS
validation has to succeed first. With `serverUrl` empty, the CLI profile's server must meet the same
rule. The default key location is the NodePilot data directory
(`%ProgramData%\NodePilot`); set `switcherKeyPath` when the service stores it elsewhere. In an HA
cluster every node issues its own key, so run the switcher on the node it talks to. It
passes the file *path* to `np` in `NODEPILOT_SWITCHER_KEY_FILE` (never the key), and `np` sends it
as `X-Switcher-Key`. The server accepts it only from this machine (a loopback connection, or one
whose source address is the server's own) without forwarding headers, and only for
`GET /api/workflows`, `GET /api/operations/graph` and
`POST /api/workflows/{id}/enable|disable|cancel-all`; everything else answers 403. With the key `np`
takes a workflow GUID as given and does not look the workflow up, because the key may not read
workflow definitions; a workflow *name* therefore fails with 403. A rejected key stops the switch -
it never falls back to another sign-in. `enable` still needs a workflow that already has a
publisher; the key carries no user identity to assign. `switcherKeyPath` in `switcher.json`
overrides the default `%ProgramData%\NodePilot\switcher.key`.

**What this loosens - read before enabling on a shared server:**

1. **The actor is anonymous.** Switcher changes are audited as `switcher`, not as the administrator
   who ran it, and there is no per-person session to revoke. The key proves possession of the file,
   not current membership of the Administrators group: a copied key keeps working until the pair is
   replaced. Revoke it by deleting `switcher.key`; it stops working within seconds and the next
   service start creates a new one.
2. **Folder permissions do not apply to it.** The key acts as a global Admin for the five requests
   above, so it lists, enables, disables and cancels workflows in every folder regardless of
   folder grants. It cannot change workflows or reach credentials, machines or any other endpoint.

The hash keeps the plaintext key away from processes running as a service identity that is *not* a
local administrator. It does not make the service identity untrusted: code that runs as the service
(local workflow scripts) can already reach the JWT signing key and the database, which is the
existing Operator-trust boundary in the [threat model](threat-model.md). A service identity that
*is* a local administrator (or LocalSystem) can read the key like any administrator.

Without Kerberos or the machine key, the configured NodePilot CLI profile can be authenticated once under the same
Windows account that runs the switcher:

```powershell
& 'C:\Program Files\NodePilot\tools\np\np.exe' auth login `
  --profile switcher --server https://nodepilot.example.test
```

If that session later reaches its absolute server lifetime, the switcher opens an in-app NodePilot
sign-in dialog and automatically retries the interrupted reconciliation after a successful login.
It invokes `np auth login --username <name> --password-stdin`; the password is never placed in the
process arguments, configuration, activity history, or persistent switcher log, and is not stored by
the switcher.

Example list contents:

```text
Daily Maintenance; 4f12e199-bbcf-45d5-bca1-9e4e478d1202
Monitor Incoming Incidents
```

## Logs and installation

The scrollable activity panel shows the complete history for the current app session, with the
newest action first. Its Copy action copies the complete visible history. The persistent rolling
log is stored under `%ProgramData%\NodePilot\Switcher`, which is owned by Administrators and
restricted to Administrators and SYSTEM.
The title-bar toggle switches between light and dark mode; the selected theme is stored per user.
Engine activation confirmations use the same themed in-app dialog design as NodePilot reauthentication
and show the services that will be stopped and activated before the switch begins.

The server installer adds **NodePilot Switcher** to the Start menu. In a scripted ZIP
installation, run:

```text
C:\Program Files\NodePilot\tools\switcher\NodePilot.Switcher.exe
```

Release builds also publish `NodePilot-Switcher-<version>-win-x64.zip`, containing the
self-contained executable and the configuration template, so the utility needs neither the .NET
Desktop Runtime nor a NodePilot installation to take a template from. Unpack it and fill in the two
allowlist paths. `np.exe` stays a dependency for NodePilot authentication and workflow
administration; it is located automatically while `cliPath` is unset.

## Migrating a machine installed before the rename

The utility was called *Service Switcher*, then *Engine Switcher*, and is now the *Switcher*. Each
rename moved every persisted name. The installer places the new files, but nothing carries the old
state over — on a machine that already ran a previous version, do this once after updating:

```powershell
$new = "$env:ProgramData\NodePilot\Switcher"
foreach ($old in "$env:ProgramData\NodePilot\EngineSwitcher", "$env:ProgramData\NodePilot\ServiceSwitcher") {
    if ((Test-Path $old) -and -not (Test-Path $new)) { Rename-Item -LiteralPath $old -NewName 'Switcher' }
}
foreach ($name in 'engine-switcher.json', 'service-switcher.json') {
    $config = Join-Path $new $name
    if (Test-Path $config) { Rename-Item -LiteralPath $config -NewName 'switcher.json' }
}
```

A configuration that sits next to the executable instead needs the same rename in
`{app}\tools\switcher`. The old `{app}\tools\engine-switcher` and `{app}\tools\service-switcher`
directories and the previous Start-menu entries are left behind by the update and can be deleted.

The CLI profile in the shipped template is now `switcher`. An existing installation may keep
its old profile name — `cliPath` and `profile` are read verbatim — or authenticate the new one:

```powershell
& 'C:\Program Files\NodePilot\tools\np\np.exe' auth login `
  --profile switcher --server https://nodepilot.example.test
```

The theme preference moves to `HKCU\Software\NodePilot\Switcher`; the old keys are ignored and
the switcher starts in light mode once until the toggle is used again.
