# Changelog

All notable changes to NodePilot are recorded here.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Releases are
tagged `v<major>.<minor>.<patch>`. Each version heading links to its GitHub release, which carries
the full notes, the download table, and the checksum and signature details — this file is an index,
not a reprint.

Entries were reconstructed from the published release notes, so they are condensed rather than
exhaustive.

> [!IMPORTANT]
> **Desktop setup 1.5.1 to 1.5.5: a fresh installation cannot be completed.** After installing on
> a machine without NodePilot, the first-time setup window stays dark, so the first administrator
> cannot be created. Use the desktop setup 1.5.6 or later for new installations. Updating a desktop
> installation that already has an administrator is not affected, and neither is the server setup.

## [Unreleased]

Planned version: **1.5.8**.

### Fixed

- The WinRM session pool and the ad-hoc machine resolver cache no longer retain entries for
  hosts that are not in use. Idle queues, per-target throttle gates, and expired negative
  lookups are reclaimed once every checked-out session is returned and no caller is waiting.
- CLI table and detail views now print local timestamps with a numeric offset instead of
  appending a `Z` suffix to local clock times (`np` audit, execution, and cron output).

## [1.5.7] - 2026-12-17

### Changed

- Restoring a backup replaces the runtime settings only when `overwrite` is chosen for the
  settings section. With `skip`, the default, and with `rename` they stay as they are; before,
  they were replaced whatever was chosen. The preview names the configuration keys an overwrite
  would change or remove, and the restore is refused if the settings changed after that preview.
  On the command line, pass the value `np backup preview` prints as `--settings-etag`.
- The dashboard and the Executions page are easier to use with a keyboard and on small screens.
  The dashboard lists open a workflow through ordinary links, their labels are larger and keep
  enough contrast in both themes, and on a phone the steps of a run are shown as a list instead
  of a table.
- The documentation loads its chapters on demand, opens a full-text search result at the
  matching passage, and works with the keyboard, on phones and in print. Every chapter stays
  linked from the sidebar, also when its group is collapsed.
- `np alerting create` and the MCP tool `create_alerting_rule` create new rules disabled, as the
  web interface already did. Pass `--enabled` or `enabled=true` to switch a rule on right away;
  scripts that relied on an active rule need that flag now. Their help lists only the event types
  that custom rules accept.
- Manual trigger parameters no longer offer the type "select". There was no way to define its
  options, and the run dialog showed a text field for it, which existing parameters of that type
  keep doing.
- The list of LDAP domain controllers (`Authentication:Ldap:Endpoints`) now comes as a whole from
  the configuration source with the highest priority, like the other LDAP lists. A shorter list
  there, for example in the admin settings, removes the domain controllers it leaves out instead
  of keeping them from `appsettings.json`, and an environment variable such as
  `Authentication__Ldap__Endpoints__0` replaces the whole list. A single value without an index
  (`Authentication__Ldap__Endpoints=dc1`) used to be ignored and now stops the start with a
  message. A list defined in one place works as before.
- Updated dependencies.

### Fixed

- A cold first start no longer fails on the 30-second window Windows gives a service to report
  in. The service now reports to the service manager at the very start instead of after
  configuration and startup checks, and the server setup, server updates and the desktop setup
  wait up to 15 minutes for readiness instead of one to three. A configuration error found at
  startup stops the service with exit code 1064 and is written to the NodePilot log.
- The LLM connection test now proves inference access instead of reading a model list. Some
  endpoints serve that list without a key, so the test reported success while the key was
  rejected for real requests. It sends a small completion instead, capped at 16 output tokens;
  a reply without text still counts, because a reasoning model returns none at that budget.
- A step whose target machine is given as a variable no longer runs on the NodePilot server when
  that variable resolves to an empty value. The step fails with a target-resolution error
  instead. An empty target field still means local execution.
- Opening `C:\ProgramData\NodePilot` in Explorer no longer stops the next service start. Explorer
  offered an administrator without elevation "Continue", which gave that account full control of
  the data directory, and the service then refused to read its JWT key. The server setup, server
  updates and the desktop setup now let local users list the directory itself, without access to
  file contents and without write rights, so Explorer opens it without asking.
- Saving a section in the admin settings no longer removes options of that section that the
  form does not show, such as custom redaction patterns, allowed metric prefixes, SQL connection
  strings and the retention settings for support events.
- An unreadable value in the retention settings no longer stops the service. When
  `appsettings.runtime.json` was reloaded with, for example, text where a number belongs, the
  cleanup services took the whole service down, API and workflow execution included. They now
  keep the last valid settings and log the error. If no valid settings were ever read, the
  cleanups stay paused until the file is corrected.
- A PowerShell step whose process ends before the script does now fails. A local script killed
  after it had started, by an antivirus, a process-isolation memory limit or from outside, used
  to end green, and the following steps ran after incomplete work. A script that ends itself
  with `[Environment]::Exit()` now fails too; `exit N` behaves as before.
- A workflow with a pending, running or paused execution can no longer be deleted, neither on its
  own nor by deleting its folder with contents. The delete removed the execution records while
  the work went on, and it could no longer be cancelled. It now answers
  `409 workflow_has_active_executions`: disable the workflow, cancel its executions and delete it
  once they have ended.
- The service activity acts on exactly one service. A service name with `*`, `?`, `[` or `]`,
  typed or taken from a variable, made start, stop, restart, delete and the startup-type change
  act on every matching service. Such a name is now rejected before anything runs; `status` may
  still list several services.
- Comments and trailing commas in `appsettings.runtime.json` or one of its backups no longer stop
  the service from starting. The configuration accepted them, but the startup step that encrypts
  legacy plaintext secrets read the files more strictly, and re-encrypting the secrets skipped
  such files. A file that is really broken still stops the start, and the message names the file
  and the line.
- After switching back from SCOrch with the Engine Switcher, NodePilot starts right after boot
  again. The switcher set the service to delayed automatic start, about two minutes later; it now
  sets automatic start like the installer. NodePilot waits for its database itself
  (`Database:StartupWaitSeconds`, 300 seconds by default).
- The documentation is corrected where it no longer matched the product, among other things the
  role needed to export a workflow through the MCP server and the number of MCP tools.
- A machine named by text in a step, for example `Server01`, is found whatever its capitalisation
  on every database. If the text matches more than one registered machine, the step fails with a
  message naming both instead of silently using the first one. Targeting a machine by its ID is
  unchanged.
- The power management activity no longer shuts down or restarts the NodePilot host when the host
  is registered as a machine and reached by its computer name, DNS name or one of its own
  addresses. `PowerManagement:AllowLocalSelfShutdown` still allows it on purpose.
- Sending an alert email or the SMTP test in the admin settings no longer waits forever for a
  mail server that accepts the connection and never answers. Both give up after a fixed time
  (30 seconds for alerts, 10 seconds for the test) and report the timeout.
- Extracting a ZIP archive with overwrite no longer destroys an existing file when its archive
  entry cannot be read. The entry is written to a temporary file first and replaces the target
  only once it is complete.
- A workflow condition that compares a global variable which cannot be loaded now fails the run
  before the first step, like a `{{globals.NAME}}` reference in a step does. Before, the run
  failed only when it reached the condition.
- Renaming a credential with an empty password field no longer replaces its stored password. The
  password was overwritten with an empty one and every connection using the credential failed.
- `np backup export` keeps the previous backup file when the export is interrupted. The archive
  is written to a temporary file next to the target and replaces it only once complete.
- A step test finds a machine named by text in the same way as a real run, with the port and TLS
  setting of the registered machine, and refuses a name that matches several machines.
- A wait-for-condition step respects its timeout: a check never runs longer than the time left,
  and a result that arrives after the timeout is reported as a timeout, not as success. A very
  short timeout of one or two seconds now also limits a single check to that time.
- After a service restart in an HA cluster, a node that becomes leader again recovers the runs the
  previous process left `Running` or `Paused`. They stayed active forever because recovery
  skipped every run owned by the node's own ID.
- In an HA cluster, a leader whose clock runs ahead of the database server keeps starting runs.
  With a large enough difference it took its own lease for expired, started nothing, and the
  standby could not take over either.
- A file trigger no longer starts a workflow twice for one file. When its regular check and the
  file system notification both noticed the same change, each started a run.
- With Active Directory sign-in, sessions are no longer ended and running jobs cancelled at every
  directory sync when `Authentication:MaxAuthorizationStalenessMinutes` is set at or below
  `Authentication:Ldap:DirectorySyncIntervalMinutes`. Group information now stays valid for at
  least two sync intervals, at most 15 minutes. If the directory cannot be reached, access
  therefore ends after two sync intervals at the latest, even when the configured value is
  shorter.
- When the Engine Switcher hands control back to NodePilot, workflows left out of the switch no
  longer start runs during the switch. Their triggers could fire in the seconds between the
  service start and their deactivation. NodePilot now queues new runs until the Switcher has
  applied its list, and the queued runs of deactivated workflows are cancelled instead of
  started. Starting the service by the installer, by Windows or with `sc start` is not affected.

### Security

- The `***` that a workflow export puts in place of a webhook secret is never accepted as the
  secret. An imported workflow that still carries it cannot be enabled or published
  (`400 redacted_webhook_secret`), its webhook rejects every call, and the designer says that a
  new secret is needed. Workflows imported earlier with a header secret of `***` stop accepting
  webhooks until a real secret is set.
- Values in remote PowerShell steps and custom activities reach the target machine as separate
  arguments instead of being pasted into the script text, so a value can no longer change the
  script that runs. A remote script has to name each global it uses, for example
  `{{globals.Region}}` or `$Params['Region']`. If a script builds the name of a global while it
  runs, pass that global through a declared input or name it directly. Local scripts are
  unchanged.
- Child workflow calls in scheduled, webhook and external-trigger runs are checked against the
  user who last changed the workflow's content, no longer against whoever published it first.
  Locking, enabling and moving the workflow don't change that user. If such a call now fails for
  lack of rights, give that user access to the child workflow's folder, or have someone with
  access publish a change. A run queued by one of these triggers before the workflow changed is
  cancelled instead of starting with the new content; external-trigger runs still queued during
  the update may need to be sent again.
- Read queries on the Database tab of the admin settings, and the SQL tools of the MCP server and
  the AI assistant, run on PostgreSQL as exactly one statement in a read-only transaction, so a
  read can no longer change data.
- Webhooks in shared-secret mode keep credentials out of the run history. Only these headers
  still reach the workflow as `webhookHeader_<name>`: `Content-Type`, `User-Agent`,
  `X-Correlation-Id`, `X-Request-Id`, `X-GitHub-Event`, `X-Gitlab-Event`, `X-Event-Key` and
  `X-Event-Type`; authentication, signature and other headers are no longer passed on. Query
  parameters that look like credentials, such as `sig`, `auth` or `vendor_key`, still reach the
  workflow, but their values are masked in the run history, and such a run can no longer be
  retried from there; send the webhook again instead. Viewers see the inputs of older runs masked
  as well.
- CSV exports of the audit log and the support log put a tab in front of cells that Excel would
  treat as a formula, so opening the file runs nothing. Programs that import the CSV see the tab;
  use the NDJSON export when you need the exact values.
- The OIDC sign-in callback falls under the login rate limit, and a callback without a sign-in in
  progress no longer writes a failed sign-in to the audit log. `/healthz/ready` and
  `/healthz/directory` accept up to 120 requests per minute per source address and share their
  database and directory results for a few seconds, so anonymous callers cannot load the
  database or the directory. Keep load balancer probes below that limit.
- The preview of a system alert policy shows only runs from folders the user can read. Entries
  that belong to no workflow stay visible, and administrators still see everything.
- The Active Directory sync no longer gives a user back groups they have just lost. A sync that
  read the directory before the user's latest sign-in skips that user.
- A run paused in the debugger keeps only the global variables the paused step uses, with secret
  globals masked, and the snapshot is deleted however the pause ends.
- The ASP.NET Core, Entity Framework Core and `Microsoft.Extensions.*` packages move to 10.0.16.
  This also closes the high advisory GHSA-jhxf-6qff-p2jg in `Microsoft.Bcl.Cryptography` and
  GHSA-8965-ccpx-x224 in `System.Net.Http.WinHttpHandler`.
- The desktop package bundles .NET 10.0.16, which closes GHSA-jhxf-6qff-p2jg in the .NET runtime
  itself. The desktop app brings its own runtime, so an existing installation gets 10.0.16 only
  by installing the new package over it. The server setup installs 10.0.16 when it sets up .NET
  on a server that does not have it yet. A server that already runs .NET 10.0.11 or later keeps
  its version; update .NET there through Windows Update or from Microsoft's download page.
- The build tools of the desktop app move to vite 8.4.4, which closes the critical advisory
  GHSA-p4f5-76q4-ffq7 in vite 8.3.0 to 8.3.6. vite runs only while the desktop app is built and
  tested; installed NodePilot packages do not contain it, so existing installations are not
  affected.

## [1.5.6] - 2026-12-05

### Fixed

- The desktop app shows its first-time setup page again. Since 1.5.1 the window stayed dark after
  a fresh installation, so the first administrator could not be created there. Updating a desktop
  installation that already has an administrator was not affected.

### Security

- `dompurify` in the UI moves to 3.5.1, which closes the moderate advisory GHSA-qm7q-q8h9-jg8q
  in 3.4.17 and earlier and the high advisory GHSA-hrxw-jjj6-2g2j in versions before 3.5.0.
- The npm dependencies of the UI, the documentation and the desktop shell move to versions without
  known advisories.

## [1.5.5] - 2026-11-29

> [!WARNING]
> **Known issue:** a fresh installation with the desktop setup of this version cannot be completed,
> because the first-time setup window stays dark. Fixed in 1.5.6. Updating an existing desktop
> installation and the server setup are not affected.

### Added

- **Experimental mode** for local script steps (admin settings under Performance, off by default,
  takes effect after a restart). When many scripts start at once, they start faster, which helps
  most on servers whose antivirus software checks every new program start. The number of
  PowerShell processes running at the same time is limited, so a burst of scripts cannot exhaust
  the machine; further script steps wait for a free place. The web interface can answer more
  slowly while a burst lasts. The switch is meant for a transition period; the performance
  documentation explains when to use it.
- A warning in the server log and in the admin settings when the maximum number of concurrent
  steps is set by hand far above what automatic sizing would choose.

### Changed

- `startProgram` has no default timeout any more. Until now a step without `timeoutSeconds` ended
  the program after 300 seconds; now it waits until the program ends. Set `timeoutSeconds` on steps
  whose program must not run longer.
- The properties panels of nodes and edges are more compact. Explanatory hints open from an info
  button next to the field instead of taking permanent space. The script engine list of
  `runScript` no longer offers "Windows PowerShell 5.1", because it was the same as the default;
  existing workflows keep working unchanged.
- The AI chat input is calmer: a single frame shows focus, the send button is a plain icon until
  there is text to send, and the stop button is neutral.
- Updated dependencies.

### Fixed

- A run no longer fails with "Nullable object must have a value" after a database outage, and no
  longer fails when the database is only busy (for example a full connection pool under heavy
  load). NodePilot waits and saves the state again.
- `waitForCondition` in script mode on the local machine no longer fails when a single check is
  slow. It keeps checking until `timeoutSeconds` is over, as it already did on remote machines.
- The CLI help and the `emailNotification` reference now describe what the commands and the
  activity actually do.

### Security

- The desktop package bundles .NET 10.0.15, the security update of November 2026, for the API,
  `np` and `nodepilot-mcp`. The runtime is part of the package, so existing desktop installations
  get it only by installing the new package. The server setup carries the 10.0.15 installers for
  hosts without a .NET 10.0.11 or later runtime; a server with its own runtime is updated through
  Microsoft Update as before.

## [1.5.4] - 2026-11-10

> [!WARNING]
> **Known issue:** a fresh installation with the desktop setup of this version cannot be completed,
> because the first-time setup window stays dark. Fixed in 1.5.6. Updating an existing desktop
> installation and the server setup are not affected.

### Changed

- **`np workflow publish` requires `--expected-version`**, and the MCP tools `publish_workflow` and
  `update_workflow_definition` require `expectedVersion`. A version that is out of date is rejected
  with `409 workflow_version_conflict` instead of overwriting newer changes. Scripts and agent
  prompts must pass it (#708).
- **Sign in once more per profile with `np auth login` after the update.** Every profile now has its
  own session file, so profiles such as `prod.a` and `prod_a` no longer share one login (#620).
- A `matches` condition with an invalid pattern, a regex timeout or an input longer than 1,048,576
  characters fails the run and names the edge, instead of counting as "no match" (#680).
- Two active nodes can no longer share an output variable, regardless of case: saving, importing
  or an MCP change with such a pair is rejected. A disabled node is ignored, so a disabled copy can
  no longer take over the alias of the active one. A workflow saved earlier with such a pair keeps
  running and triggering as before, with the last node holding the alias; the designer flags the
  pair, and it must be resolved before the next save. An older export with such a pair is
  rejected on import and names the alias (#703, #789).
- `GET /api/executions/{id}/paused-steps`, `np exec paused-steps` and the MCP tool
  `list_paused_steps` return one snapshot per paused step (step id, label, pause time, reason and
  redacted variables) instead of a list of step ids. The MCP result field is now `pausedSteps`
  (#606).
- Folder and workflow lists reuse one set of permission data per user and request, avoiding an
  additional database query for each folder while preserving access rules (#576).

### Fixed

- **Designer**
  - Read-only workflows keep note and group editing controls disabled. Collapsing or expanding a
    group changes only the local view, without autosave or an unsaved-changes warning. Save and
    publish also stop queuing writes when the edit lock is lost (#584).
  - Renaming an output variable updates every reference to it: templates in any field, a dynamic
    target machine or credential, breakpoint conditions, decision cases and edge conditions,
    including templates in their fixed comparison values (#689, #789).
  - Copying, pasting and duplicating give each copy its own output variable (`name_2`) and rewrite
    the references inside the copy, so it no longer takes over the original's bindings (#703).
  - Inserting an activity on a conditional edge keeps the condition in front of the new activity,
    so the branch still runs only when the condition holds (#693).
  - Deleting an edge from the command palette marks the workflow as changed and can be undone
    (#694).
  - Undo right after typing in a property field restores the value from before the edit (#595).
  - A save, lock change, publish or run that finishes after you switched to another workflow no
    longer acts on the workflow you opened in the meantime (#692).
  - Undo and a restored draft also update open property panels: an edge switches back to its
    expression, an agent's host list shows the restored values (#695).
  - Text-file delete can switch to line-range and pattern mode again (#601).
  - `waitForCondition` in `portOpen` mode saves the default port 443 it shows, and a probe without
    host or valid port is flagged. A port given as a template or as a number in quotes is accepted,
    as the engine accepts it (#702, #790).
  - `scheduledTask` registration accepts only built-in or managed service accounts and no longer
    suggests ordinary domain users with delegation. A task registered for a managed service account
    (`DOMAIN\gmsa$`) now runs under it; before, it was registered but never started (#705, #790).
  - The step details of a past run label the workflow's current configuration as such and show the
    target machine the run actually used (#603).
  - A `forEach` parallelism of 0 is saved as 0 (parallel up to the engine limit) instead of 1 (#602).
  - After a reconnect or a reload, the designer shows a paused debug step with its variables again
    and catches up on steps that changed during the disconnect (#606).
  - Variable edits at a breakpoint belong to that one pause and are dropped when another step
    pauses. Global variables and engine keys are read-only in the inspector, and the API rejects
    such overrides with 400 while the step stays paused, instead of failing the run after the
    resume (#696, #697).
- **Management pages and settings**
  - Saving credentials, machines, users, global variables, maintenance windows, custom activities,
    alerting rules and policies or a settings section locks the form until the server answers. A
    late answer no longer closes or resets a record opened in the meantime (#690).
- **AI**
  - The AI chats keep working when browser storage is full or blocked. A note says what survives a
    reload; once the storage budget is reached, only the newest history is kept (#701).
  - Switching between conversations or regenerating an answer in the designer's AI chat no longer
    carries a proposal's discarded, applied or deselected state over to a different proposal
    (#815).
- **Running workflows**
  - A breakpoint condition can use the run's inputs (`{{manual.*}}`) (#685).
  - Input values that look like `{{…}}` stay plain text and no longer fail the step as unresolved
    references (#686).
  - Editing a text file keeps its permissions (#683).
  - `wmiQuery` method calls pass their arguments in the types the CIM method declares, so a UInt32
    above 2147483647 such as `hDefKey` 2147483649 (HKCU) works. A value outside the declared range
    fails the step with a message that names the argument (#616).
  - A `fileWatcherTrigger` on a busy server no longer reports its directory as unreachable when the
    check simply waited for a free worker thread. The time limit now covers only the directory
    access itself.
- **Notifications**
  - A run that finishes while the database is briefly unavailable still triggers its notification
    rules once the commit arrives, even when other runs finished later (#678).
  - The call depth in notifications of nested sub-workflows is the real depth, not just 0 or 1
    (#679).
- **CLI and MCP**
  - `np exec --watch` shows the final state even when the live connection drops the last event
    (#725).
  - The MCP server rejects broken nodes and edges before it merges a workflow change (#726).
  - All MCP requests, including dependency queries, wait until the server connection is ready
    (#727).
  - `np auth login --password-stdin` sends the password as read, including leading and trailing
    spaces, so the CLI and the Engine Switcher sign in with such passwords again (#617).
  - `np backup manifest`, `preview` and `restore` honour `-o json` and `-o yaml` (#618).
  - `np machine create --ssl` without `--port` and the MCP tool `create_machine` with `useSsl` and no
    port use the HTTPS port 5986 (#619).
  - `-o yaml` keeps multiline strings, empty lists and objects, and strings such as `null`, `yes`
    or a date as they are when the output is parsed again (#621).
- **Setup and uninstall**
  - A server uninstall whose cleanup fails stops before the "Apps & features" entry is removed,
    keeps the installation marker and the deploy scripts and exits with a non-zero code, so the
    same uninstall can be run again. A failed service deletion stops it before any file is removed.
    The desktop uninstaller stops the same way and keeps NodePilot installed (#714).
  - A desktop update keeps a custom data path and custom service names (#709).
  - When a desktop update fails after its services were removed, the rollback registers both
    services again with their previous settings and folder permissions, so the old version starts
    again (#710).
  - Deleting the data on uninstall (`-PurgeData`, `/PURGEDATA=1`) also works on German Windows. If
    ownership of an item cannot be taken, nothing under the data directory is deleted (#731).
  - When a reinstall that changes the service account fails, the rollback gives the previous
    account its access to the install directory back, so the restored service starts (#735).
  - The gMSA repair command suggested by the setup check adds this host to the existing principals
    instead of replacing them. The deploy README no longer suggests delegation on every target
    (#713).
  - A manual update with `Update-NodePilot.ps1` keeps the server setup's uninstaller and its
    `deploy\` scripts, so "Apps & features" can still uninstall an installation updated that way
    (#622).
  - The **Create administrator** button of the desktop first-time setup has readable text contrast
    and a visible keyboard focus ring (#817).
- **Monitoring**
  - The observability summary queries the counter names the exporter actually publishes, so
    executions per minute, success rate and failures show values again. The Grafana CPU panels use
    `dotnet_process_cpu_count` (#736).
  - The Grafana reliability ranking also lists workflows that never succeeded (#737).
  - The dashboard, Live-Ops and the execution pages update live again instead of waiting for their
    polling interval, and catch up after a reconnect (#706).
- **Examples, test suite and tooling**
  - CLI tests now verify write requests and their payloads. Telemetry
    tests verify actual log delivery over HTTP and gRPC, including collector headers and disabled
    export settings.
  - The Windows Update health example applies `freshnessDays` (#734). The temp-file cleanup
    example writes a new archive per run and keeps the earlier ones (#723). The README showcase
    reports a failed probe instead of success (#724). The tech demo uses one name for its child
    workflow (#722). The SCCM/AD example of the browser demo is valid PowerShell again, and CI
    parses every demo fixture script (#698).
  - The `powerManagement` test moves to the invasive set and needs a disposable host, because
    `abort` cancels a pending host restart (#720). Acknowledgement files accept only GUID
    correlation IDs (#721). Verification checks every run in the window and fails when required
    workflows are missing (#718, #719). A first install already enables the two webhook
    workflows, and the release check verifies the integration workflows it installs (#776).
  - Nightly retention deletes only the run folders it created (#716). The failover drill restarts
    the original leader also after a failed takeover (#715).
  - The failover drill recognises a healthy leader again. Its HTTP 200 answer has no `reason`, and
    reading that field stopped the drill before the takeover (#624).
  - The SSO lab drills check the requested run and use the configured account prefix throughout
    (#717, #645). Their database checks for refused logins, deprovisioning and JIT creation can
    pass again, because they match the audit columns the server actually fills (#775).
  - CI classifies changed files through `scripts/classify-changes.sh`, also for long file lists
    (#729).
  - The release lab also runs the failure paths: a reinstall with another service account that
    must roll back, an uninstall that must stop and stay repeatable on server and desktop, and a
    failed staged desktop update. The account change needs a second lab gMSA in
    `server.secondGmsaAccount`.

### Security

- Copying nodes to the clipboard also masks recognised secrets in edge conditions and in lists, not
  only in node fields (#574).
- Script generation sends the current script only to the AI profile the approval was given for. If
  the profile, its endpoint or model changed in between, the request fails with
  `409 LLM_RECIPIENT_CHANGED` and the dialog asks again. The workflow assistant also treats a model
  change as a new recipient for its chat history (#688).
- A write query in the database viewer runs only after the confirmation phrase is typed; pressing
  Run again while the confirmation is open no longer starts it (#691).
- The CLI, the MCP server and the Python admin scripts under `scripts/` no longer follow redirects
  with the login token, so the token is never sent to another host (#711).
- Logging out with the CLI also ends the MCP server's session right away (#712).
- The server setup accepts only the configured certificate, by thumbprint, for its health probe and
  the first login, does not follow redirects there and no longer turns off certificate validation
  for the whole process.
- `Update-NodePilot.ps1` does the same for its health probe: it reads the thumbprint from the
  installed `Kestrel:Https` configuration, so nothing new has to be passed, and no longer turns off
  certificate validation for the whole process. If that configuration cannot be read, the update
  warns and checks the one probe request without the thumbprint.
- The desktop package bundles .NET 10.0.14 for the API, `np` and `nodepilot-mcp`; 10.0.12 and
  earlier are affected by the Kestrel advisories CVE-2026-88092 and CVE-2026-70188. The build
  refuses a stage whose framework declaration or runtime binaries are older. The runtime is part of
  the package, so existing desktop installations get it only by installing the new package (#787).
- The desktop build extracts Electron with `@electron-internal/extract-zip` 1.0.8, which carries the
  fixes for RUSTSEC-2026-0367, -0368 and -0369 (#773).
- The desktop setup hands the first-login token to the account that started setup, also under
  Remote Desktop or a switched user, and to the user signed in at the console when software
  distribution runs setup as SYSTEM. If the starting account cannot be determined, provisioning stops
  instead of handing the token to another profile (#732).
- The Switcher checks the SCOrch connection in both switch directions and rejects plain HTTP to a
  remote SCOrch, because it signs in there with Windows credentials (#728).
- MCP alerting output shows webhook targets only as scheme, host and port, because the rest of the
  URL can contain tokens (#730).
- GitHub tokens in step output are masked except for their prefix such as `ghp_`; before, the whole
  token stayed visible (#681).
- Log steps and returned data mask private keys before long values are shortened, also when the end
  marker is missing (#682).
- An OIDC login with an older group list no longer overrides a newer SCIM change, such as a revoked
  group. A token issued before the update is rejected; signing in again with a fresh token works.
- `minimatch` moves to 11.0.4 in all three npm trees (GHSA-g3hv-75wg-m249, denial of service through
  glob patterns). In the UI and the documentation site it is only used by ESLint; in the desktop project
  only desktop packaging uses it, through `@electron/asar`, which now gets `glob` 14 as well. None of it
  ships in a bundle; the CI audit step rejects it all the same.

## [1.5.3] - 2026-10-30

> [!WARNING]
> **Known issue:** a fresh installation with the desktop setup of this version cannot be completed,
> because the first-time setup window stays dark. Fixed in 1.5.6. Updating an existing desktop
> installation and the server setup are not affected.

### Added

- **Dependencies page** under Monitoring. It shows which workflows, machines, credentials, global
  variables and custom activities use each other, down to the step. Also available through the API,
  `np dependencies` and the MCP server.

### Changed

- **Saving an outdated draft is rejected**, for example from a second browser tab, instead of
  overwriting newer changes. Your own scripts that call `PUT /api/workflows/{id}` or `publish` must
  now send `expectedVersion` (#609).
- Credentials have their own menu entry under Infrastructure, with a badge for expiring accounts.
- Script output is limited to 16 million characters per execution (`Engine:MaxCapturedOutputChars`).
  A step that exceeds it fails (#572).
- A delayed shutdown or restart requires "Force close applications", because Windows closes
  applications anyway. To wait without forcing, put a Delay step in front (#613).

### Fixed

- **Designer**
  - Ending an edit or restoring a version no longer brings the discarded draft back (#596).
  - Find and replace changes only the selected field, and Replace All changes every match, not just
    the first 50 (#597, #598).
  - Typing a new parameter name no longer overwrites an existing parameter (#600).
  - Narrowing the browser window no longer discards unsaved changes (#604).
  - Publishing rejects a "wait for N of M" junction that can never be satisfied (#586).
- **Running workflows**
  - Registry activities with paths such as `HKEY_LOCAL_MACHINE\…` work on the registry instead of
    the file system (#614).
  - Machines with an IPv6 address connect over WinRM (#615).
  - A file watcher starts its workflow only once per change (#583).
  - Very large output parameters no longer make a step's outputs unreadable (#573).
  - Steps on a machine addressed by name count in that machine's statistics (#664).
  - The live view of a run keeps updating when another viewer leaves at the same moment (#666).
  - In the debugger, the run's timeout stays paused until every paused branch has resumed (#676).
  - Step tests use mocked trigger inputs and failed predecessors like a real run (#605).
- **Backup and restore**
  - Backups stay consistent when the configuration changes during the export (#608).
  - Exports larger than the 64 MiB restore limit fail right away instead of at restore (#665).
  - Restore keeps machines and credentials with the same name apart (#660), gives renamed global
    variables a usable name (#667), saves overwritten custom activities as a new version (#668) and
    no longer undoes settings saved while a failed restore ran (#669).
- **Settings**
  - Saving settings no longer produces a file that fails at the next start (#611, #663), reverts a
    change made in the meantime or rejects an inherited LDAP password (#661, #662).
  - The settings status and the service restart work when the service runs under a gMSA (#580).
- **AI and MCP**
  - AI generation reports an error when the answer was cut off, instead of returning it as complete
    (#610, #684, thanks to mikemikimike).
  - The AI chat and the MCP server no longer write masked values (`***`) or half-applied conditions
    into workflows (#582, #581).
  - Workflow analysis stays fast on very large workflows and says when it had to stop early (#673).
- **Other**
  - Custom activities reject reserved PowerShell names such as `Host` or `PID` as parameters (#672).
  - A SCIM update that only adds permissions no longer cancels the user's running executions (#607).
  - Changes to notification rules are no longer lost after a brief database error (#670).
  - The audit log's time filter no longer shifts by the time-zone offset (#599).
  - One-time maintenance windows that end before they start are always rejected (#659).
  - `np maintenance --days` rejects unknown day names (#623).

### Security

- Logging out ends the session reliably, even during a token refresh (#658).
- A step whose credential does not resolve fails instead of running under the default or service
  account (#677).
- The global AI chat sends earlier messages only to the AI provider and model they were written for
  (#674, thanks to mikemikimike).
- Error messages from the AI provider and from retried steps no longer reach the log with secrets in
  them (#675).
- Refused LDAP, Windows and directory logins count as failures in the audit log and SIEM forwarding
  (#671).
- Read-only SQL queries reject PostgreSQL escape strings that could hide protected columns (#612).

## [1.5.2] - 2026-10-24

> [!WARNING]
> **Known issue:** a fresh installation with the desktop setup of this version cannot be completed,
> because the first-time setup window stays dark. Fixed in 1.5.6. Updating an existing desktop
> installation and the server setup are not affected.

### Added

- XML and JSON queries can read files and evaluate XPath/JSONPath on a WinRM target, including
  inline content, target credentials and execution timeouts. Without a target they run locally.
- **Restart the service from the settings banner.** When a saved setting needs a restart, an
  administrator can restart the Windows service from the "restart required" banner. The button only
  shows when the server runs as a Windows service whose recovery actions all restart it
  (`canRestartService` in `GET /api/admin/settings/status`); otherwise
  `POST /api/admin/settings/restart-service` answers `409 SERVICE_RESTART_UNAVAILABLE`. Running
  executions are cancelled. The request is audited as `SETTINGS_SERVICE_RESTART_REQUESTED`. Also
  available as `np settings restart-service` and the destructive MCP tool `restart_service`.
- Designer: Ctrl+C puts the selected nodes, the nodes of selected groups and the edges between them on
  the system clipboard as workflow JSON, and Ctrl+V inserts such JSON with fresh IDs, also from a text
  editor. Ctrl+D duplicates without the clipboard. Inline secrets are copied as `***`.
- `np auth login` says that the server needs its first administrator when none exists, and points to
  `--setup-token` and where the token is found. A wrong token is reported as rejected. The login page
  names the setup's finish page and the default token path.
- The project website has a light mode, a GitHub link in the header, and articles on WinRM and gMSA.

### Changed

- `xmlQuery` and `jsonQuery` run on a step's target machine when one is set. A target left on such a
  node from before (for example through bulk edit or imported JSON) used to be ignored; the query now
  runs on that machine and reads files from there. Nodes without a target, or with a loopback
  machine and no credential, behave as before.
- Designer connection ports are easier to hit: each handle has an invisible hit zone three times the
  size of its dot, and a dragged edge snaps to a port within about 24 screen pixels at any zoom.
  Dropping on another port of the same node no longer creates a self-loop. To move the end of an
  edge, select the edge first or use "Detach target".
- Viewers can no longer paste, duplicate or group with the keyboard in the designer and get no node
  context menu.
- The server setup wizard was reworked: readiness page, certificate guidance and host defaults. The
  release acceptance checks for the setup are reproducible scripts under `scripts/release-lab/`.
- The desktop app moves to Electron 44.9.3 (embedded Node 24.22.0) with matching manifest, lockfile and
  runtime contract pins. Minor and patch updates of the NuGet packages, the UI, the documentation site
  and the desktop dependencies; the coordinated runtime pins stay as they were.
- German website pages are no longer redirected to English by the browser language, only by a language
  the visitor saved with the switch.

### Fixed

- The dashboard's Recent Executions table shows 10 rows again when child runs of one workflow are
  grouped. The API returns the latest 50 runs, and the table shows the first 10 rows after grouping.
- The server update no longer aborts because of the Switcher configuration. It used to refuse an
  existing `switcher.json` that Windows PowerShell could not parse, although the Switcher itself loads
  comments, trailing commas and single backslashes in paths. The file is now carried across unchanged
  and a warning replaces the abort; the server URL is only filled in when the file parses.
- The server setup's "Next" on the readiness page refuses to continue while a fix is still ticked
  instead of dropping it silently (#536).
- Step test: the test runs the step as it is in the editor, including a changed target machine, instead of
  the machine it had before (#587). A step whose target machine no longer exists is refused instead of
  running on the NodePilot server (#588).
- The temporary-file cleanup example keeps the originals when archiving fails (#589).
- Audit log retention no longer deletes both the database rows and their archive when the outcome of the
  delete is unknown. The archive is only removed after a read confirms that every archived row is still in
  the database; otherwise it is kept, and a retry may write duplicate entries, which share their audit
  entry id (#590).
- Designer: opening a second tab no longer discards unsaved work in the first one (#591), "Save & Close"
  in the script editor persists the script (#592), and Enter on "Export PNG" in the command palette no
  longer publishes the workflow (#593).
- A `waitAny` cancellation no longer skips another join that is ready, and its downstream work (#594).
  Valid graphs no longer trigger exponential preprocessing that ignores cancellation (#575).
- The copied-secret masking also covers credential headers with Windows line endings.

### Security

- **Electron 44.9.3.** The desktop runtime moves from 44.9.0 to 44.9.3, which carries the mitigation for
  the compromised eMudhra intermediate certificates (GHSA-jr5w-w6x2-84p9).
- `zod` moves to 4.6.7 in the UI and the documentation site (GHSA-mrhx-c7xc-m3w5, memory exhaustion on
  oversized collections). It is only a development dependency through the ESLint React hooks plugin and
  is not part of the shipped bundles; the CI audit step rejects it all the same.
- `undici` moves to 8.12.3 in the UI test environment (through jsdom) and to 7.30.1 in the desktop packaging
  tree (through `@electron/get`) after three advisories for versions up to 8.12.1 and 7.30.0 (unbounded
  memory in the EventSource parser, an SRI bypass, an unhandled error on excessive content encodings). Neither
  copy is part of the shipped bundles.
- `dompurify` in the UI moves to 3.4.17, which closes three critical advisories in 3.4.16 and earlier
  (`SAFE_FOR_TEMPLATES` bypass in shadow roots, `IN_PLACE` hook leaving event handlers armed, SMIL `href`
  guard skipped for XHTML).

## [1.5.1] - 2026-10-16

> [!WARNING]
> **Known issue:** a fresh installation with the desktop setup of this version cannot be completed,
> because the first-time setup window stays dark. Fixed in 1.5.6. Updating an existing desktop
> installation and the server setup are not affected.

### Added

- **Server log on the log page.** The application log, where platform errors land, is a second
  tab next to the workflow events. Repeated warnings and errors are grouped, the page says how much
  of the requested window it could read, and the daily download is a redacted export (audited as
  `APP_LOG_DOWNLOADED`). The MCP tool `get_support_diagnostics` reads it with `kind='server'`.
- **The Engine Switcher works without a NodePilot account.** A local administrator can switch
  workflows with a machine key that only administrators can read and that the server accepts only
  from the same machine. Allowlist entries may now be quoted.
- The executions list sorts on the server (`sortBy`, `sortDir`) across all pages and updates live.
- The designer has a button back to the workflow list. The AI chat in the designer sees the lint
  findings of the canvas and reads scripts, SQL queries and program arguments in clear; values that
  look like secrets stay masked, and an administrator can switch this off per LLM profile.
- `Update-NodePilot.ps1 -AllowDowngrade`: an update to an older version is refused without it.

### Changed

- The dashboard's running and recent-executions lists are denser: trigger badges, grouped child
  runs, duration bars, who started a run and step progress. The Prometheus telemetry tile is gone;
  `/observability/summary` stays.
- The metrics pages use Grafana's 24-column grid correctly, so KPIs sit in one strip and charts are
  smaller and sorted.
- Designer group boxes are quiet tinted frames with a corner label and nine colours instead of five.
- `enable` runs the same checks as publish, including the agent configuration
  (`400 invalid_agent_configuration`).
- A system restore rejects an unknown policy or section with 400 instead of skipping it.
- Junction `mode` and `requiredCount` are validated on save (`400 invalid-junction-config`).
- An invalid pattern under `Logging:Redaction:Patterns` now stops the start instead of being ignored.
- Failed alert deliveries are retried after 30 s, 2, 10 and 30 minutes and keep the real failure
  reason. The "alert delivery failed" policy counts by the last try.
- A step retry with `maxDelayMs` of 0 or less waits at most 30 seconds.
- The workflow editor page was split into smaller parts; behaviour is unchanged.

### Fixed

- Cancelling a run records the running step as Cancelled and starts no follow-up step.
- A trigger value or step output containing `{{...}}` is no longer resolved a second time.
- A `restApi` step that hits its own timeout fails instead of cancelling the whole run.
- Failed actions in the UI (cancel, resume, PNG export and others) show an error instead of nothing.
- Run status, critical path and coverage in the designer survive lock, unlock and publish refetches.
- The OIDC role mapping no longer loses focus on every keystroke; the system alert editor can clear
  a route secret; the condition builder shows `not(group)`, trigger inputs and stale references
  instead of dropping them; the connection test resets when node, machine or credential changes.
- The dashboard shows a retry instead of loading forever when its first request fails; errors in a
  page show the localized error screen.
- The MCP server picks up a later `np auth login` without a restart.
- The file watcher trigger no longer writes its checkpoint for every ignored file event.
- SCIM can deprovision an administrator account that is already inactive. OIDC account creation is
  audited (`USER_OIDC_JIT_CREATED`).
- The SCOrch import warns when a step with several conditional incoming links changes meaning.
- Selection in the designer, the workflow table's sort order and the folder counts of global
  variables survive navigation and refetches.

### Security

- **.NET security update.** The ASP.NET Core and .NET packages move to 10.0.13 and the server setup
  bundles runtime 10.0.13. This closes the advisories Microsoft published on 2026-10-13:
  CVE-2026-70179 (Windows authentication), CVE-2026-70159 (SignalR), CVE-2026-84008 and
  CVE-2026-70162 (`System.Security.Cryptography.Pkcs`) and CVE-2026-96958, -96959 and -96960
  (`System.Security.Cryptography.Xml`). NodePilot 1.5.0 is affected; update to 1.5.1.
- UNC paths written with mixed separators (`\/server\share`) are rejected by the path guards.
- The SSRF guards always block the IPv6 cloud metadata endpoints (`fd00:ec2::254`, `fd20:ce::254`),
  also when private networks are allowed.
- `llmQuery` no longer sends the profile's API key to a `baseUrl` that a node points elsewhere.
- Secrets that are not strings (numbers, objects) are masked before AI calls and protected in the
  AI chat and MCP merges.
- `serviceManagement` validates the service name before it reaches `sc.exe`.
- `StartProgram:DisallowShellExecute` is read the same way everywhere; only an explicit `false`
  turns it off.
- Audit and lifecycle writes land even when the request is cancelled, and audit events reach the
  SIEM only after their transaction commits.
- The server setup no longer prints the trigger key or setup token into its log when the setup
  adapter runs it.
- The desktop app's Electron fuses are hardened: no Node mode, no `NODE_OPTIONS` or inspector
  flags, cookies encrypted, and the app loads only from its integrity-checked archive.
- The Switcher uses its configuration and the `np` CLI only from locations that only administrators
  can write.
- CI runs with a read-only token.

## [1.5.0] - 2026-10-11

The AI agent features and the architecture and security audit below make this a minor release.

### Release highlight: AI Agent & AI Agent Team

> **Give your workflow a task in plain language.**
> “Investigate this server's update errors, check the relevant logs and services,
> and report the likely cause with supporting evidence.”

**AI Agent** uses selected tools, inspects results and follows up before returning a
text or JSON report. **AI Agent Team** adds a supervisor, parallel specialists and
reviewers to investigate together inside one workflow step. Actions are currently
**read-only**: agents investigate and recommend repairs.

Requires an AI profile with tool calling and explicitly selected tools and target
identities. [Learn how to configure agents and teams →](docs/ai-agents.md)

### Added

- Follow agent assignments, observations and reviews in the designer and execution history,
  and export the journal. Results distinguish technical success from `completed`, `partial`
  or `blocked` work; interrupted runs retain preliminary findings. Reviews make the basis
  of an answer inspectable but do not guarantee a correct diagnosis.
- Versioned agent skills, approved external MCP tools, and administration through REST,
  CLI and MCP. Example skills cover Windows and SCCM troubleshooting. Agent registries
  require native database and secret-key backups; portable configuration exports omit them.
- Configurable agent budgets and optional **Power mode**, which removes call, delegation
  and overall agent-time budgets. Permissions, cancellation and workflow timeouts still
  apply. Power mode is off by default and can increase runtime and provider costs.
- Draft an AI Agent Team from a description: the server resolves machines and credentials
  by name against your inventory, and unresolved ones block adoption until you pick them.
  A preview is required before anything is applied. The agent run history is grouped so
  assignments, observations and reviews are easier to follow.
- Workflow imports can map referenced resources to matching destination resources and
  workflows imported together. Missing or ambiguous references are reported for correction.

### Changed

- Four English IT examples replace the old starter workflows: Server Overview (5 activities),
  Event Log Review (10), Diagnostic Package (18), and System Health Observatory (45).
  All run on `localhost`, include the trigger in their counts, and need neither email nor AI.
  See the [sample guide](samples/README.md).
- Agent settings use searchable lists. Browser-demo links support `?lang=de` and `?lang=en`.
- Expanded agent documentation and clarified workflow terminology; added an Orchestrator
  2016 end-of-support article. Removed unused palette files and local skill-lock tracking.
- The dashboard replaces its Scheduler and HA tiles, which the status bar already shows, with
  **Active triggers** (count and next scheduled start) and **Services** (healthy background
  services out of all heartbeats, with the stale ones named).
- The dashboard duration trend (median and P95) for 24 hours and longer comes from
  precomputed hourly histograms and is accurate to within a few percent. The upgrade
  rebuilds the dashboard history once; until it finishes, the dashboard reads raw executions.
- The desktop app runs on Electron 44.5.1 (Chromium 152, Node 24).
- **Upgrade note:** custom activity keys are now unique among all non-deleted definitions,
  drafts included. If a database already holds duplicates, the first start of the new
  version stops without changing anything and the updater rolls back. The conflict query and
  the procedure are on the Production deployment page of the documentation website.
- Several configuration lists are read whole from the highest-priority provider instead of
  being merged entry by entry: `RestApi:AllowedHosts`, `WaitForCondition:AllowedHosts`,
  the proxy bypass lists, the LDAP and OIDC group and role lists, and
  `Agents:ReadOnlyMcpTools`. An override must repeat every entry that should remain.
- Schedule triggers and cron maintenance windows already run on Quartz 4 (see 1.4.4); the
  documentation website now describes the daylight saving behaviour.

### Fixed

- Event Log triggers no longer read the same log concurrently, avoiding recurring
  out-of-range errors. They read entries newer than the saved cursor.
- Execution history pages full records only after selecting their keys, reducing SQL Server
  timeouts. Unchanged search text no longer resets the selected page.
- The 7- and 30-day dashboard views use the precomputed hourly history even when the
  execution history is younger than the window; before, every cache miss scanned raw
  executions. Dashboard aggregates stay warm after idle periods and folder changes, and a
  failing history backfill no longer makes the shorter windows fall back to raw scans.
- The 1-hour dashboard view and the dashboard history rebuild no longer scan every step
  execution to count retried runs; a small filtered index serves the lookup. The index is
  built once on the first start after the upgrade.
- Workflow activity counts include triggers, and Last Run timestamps preserve UTC.
- Grouped canvas nodes no longer cause false overlap warnings. AI agent nodes have their
  intended shapes and colors.
- Agent investigations preserve evidence across context compaction, detect stalled progress
  and avoid repeating completed tools when retrying transient model failures. Exhausting
  the investigation model-call budget uses the reserved final report and retains unresolved work.
- Stabilized asynchronous regression tests and CI test isolation and reporting.

### Security

- **Agent actions are currently read-only.** Agents can investigate and recommend repairs;
  tools, targets, paths and invoked workflows are checked before execution. Skills and
  Power mode grant no extra permissions. External MCP tools require administrator approval;
  changed connections or tool contracts require renewed approval. Selected calls execute
  without individual approval dialogs. Regular workflow behavior is unchanged.
- Agent skill scripts use checked commands; PowerShell retains target signature and
  execution-policy checks. The CMD bootstrap prevents package-local command shadowing.
- Server upgrades repair data-directory permissions that could otherwise prevent the service
  from reading its JWT key and force an update rollback.
- Updated DOMPurify to 3.4.16 and patched locked build dependencies, including `source-map-js`.

### Architecture and security audit

An audit of the whole product, from the engine and API to the clients, installers and
documentation, ran in several rounds. It led to **more than 120 fixes**. Most are corrections
in edge cases. The full list, written for operators, is in
[docs/audit-rounds/fix-list.md](docs/audit-rounds/fix-list.md). The main themes:

- **Permissions stay current.** Sub-workflows run as the actual caller and are checked again
  before they start, also from manual queues. Moving a workflow, a SCIM group removal, a
  restore, or a change of folder in the database editor now ends live subscriptions the user
  may no longer hold. Removed login groups, roles, MCP read grants and network exceptions
  stay removed.
- **Secrets stay hidden.** Contract defaults, secret return fields in history, SQL star
  queries over renamed columns, and database passwords in provisioning arguments or SQL
  errors no longer reveal protected values. Key rotation covers every stored secret area
  and its rollback files, and CLI export and import keep global secrets intact.
- **Outbound calls and files are checked the same way everywhere.** HTTP callers share one
  target check, SCOrch redirects and follow-up pages stay on the configured server, LLM
  responses are size-limited while they are read, and file watchers, archive checks and the
  knowledge search no longer follow links out of their folder.
- **Backup, restore and upgrades fail safely.** A failed ZIP backup keeps the previous
  archive, a failed SQL preflight never drops an existing database, a lost commit
  acknowledgement no longer undoes a finished restore, restored agents use the machines
  and credentials created by the restore, and desktop rollbacks and full updates replace
  the whole delivery. Installer directories need a trusted owner.
- **Execution state is consistent.** Paused steps finish cleanly after a restart, rejected
  starts are not stored as running, nested workflows no longer block themselves at the
  execution limit, PowerShell output that was already received is not lost, and scripts
  are not retried silently by PowerShell or WinRM.
- **Alerting and triggers are reliable.** The alert for missed schedules detects frequent
  schedules, a trigger that fails again alerts again, disabled notifications are not
  delivered, retries keep their filter and urgency, and the event log trigger skips old
  events on start.
- **The interface matches what runs.** The script editor's Run executes the text you see,
  read-only views offer no paste, search and paging cover large installations, dialogs
  close on Escape from their input field, and the schedule preview shows the times the
  server computes.

## [1.4.4] - 2026-10-03

### Added

- A documentation page on creating the TLS certificates for PostgreSQL and SQL Server.
- The website publishes an `llms.txt` at its root: a short English index of the site and the
  documentation for AI assistants.

### Changed

- **Quartz 4.** Schedule triggers and cron maintenance windows run on Quartz 4.2. Two daylight saving
  cases behave differently: a time that does not exist when clocks spring forward now fires at the
  end of the gap (03:00 instead of 03:30 for a 02:30 schedule), and schedules that repeat every hour
  or more often keep firing through the repeated hour when clocks fall back instead of skipping it.
- Cron expressions with both day fields set to `*` (such as `0 0 2 * * *`) are now accepted. A
  step width of 0 (`0/0`) and years after 2199 are rejected when a workflow is published.
- `GET /api/triggers/schedule/next-fires`, `np cron next` and the MCP tool `validate_cron` no longer
  return a `summary`. Quartz 4 dropped it; the next fire times are unchanged.
- The desktop app runs on Electron 44.4.5 (Chromium 152, Node 24).

### Fixed

- The prerequisites page of the server setup no longer hides rows behind the instructions box when
  many checks fail or warn. If space runs short, rows are shortened to one line and show their full
  text when selected: passing rows first, then warning and skipped ones, failing rows only last.
- **Output redaction could let secrets through.** A redaction pass that ran into its time limit was
  skipped as a whole, so a heavily loaded host, or output with many unclosed PEM markers after a
  private key, could pass a secret on unmasked. The built-in patterns now always run to completion.
  Patterns you add under `Logging:Redaction:Patterns` keep their time limit and still fail open.
- A step in the in-process PowerShell engine that ignores cancellation no longer holds the run
  forever. After 60 seconds the step is reported as cancelled, or as timed out when its own limit
  was reached; the statement it was running may keep going in the background, and the log says so.

## [1.4.3] - 2026-09-30

### Changed

- **The `np` command line speaks English throughout.** Messages such as "Logged in as …",
  "Execution started" or network errors used to be German while the help text was English.
- The English interface says "Workflow is live" instead of "Workflow is running productive".
- The browser demo uses ordinary paths such as `/demo/workflows`; old hash links still work.
- GitHub Pages forwards old website, documentation and demo links to their matching pages on
  `www.nodepilot.run`. Public links, canonical URLs and sitemaps use this single origin.

### Fixed

- Updated Electron and locked npm dependencies to patched versions after the release security audit.
- Server upgrades now read UTF-8 configuration files with a byte-order mark correctly and wait for
  service processes to release DLLs before a rollback.
- Workflow exports and configuration backup downloads were blocked in the desktop app. They now
  open the native Save As dialog.
- PNG exports from the workflow designer now use the same desktop-compatible download path.
- The backup page now confirms that the download has started instead of claiming the file was
  saved before the download finishes.
- Custom Nodes left global-variable references unresolved when they appeared only in the script
  template or an input's default value. These references now resolve on both desktop and server;
  missing or undecryptable values fail the step before the script runs.
- The desktop tray menu now says "Quit NodePilot" instead of "Quit Electron".
- The restore preview of a configuration backup always showed 0 for alert rules. It now counts new
  rules and name conflicts the same way the restore does.
- The folder counts on the Workflows page stayed outdated after an import.
- Folder counts also stayed outdated after creating, duplicating or deleting workflows, including bulk deletion.
- The German login showed the browser's English required-field tooltip; required fields now use the selected interface language.
- Parts of the English interface showed German text, for example the settings of "Start Workflow",
  the folder tree, several activity fields and the log details. Snippets placed in the designer now
  use the interface language too.
- German texts on the Alerting page were written without umlauts ("Ausfuehrung").
- Counts read "1 errors" or "1 Workflows"; singular and plural are now correct.
- The expanded step list of an execution showed the raw status ("Succeeded") in the German
  interface.
- The backup page showed raw keys instead of names for the Alerting and global-variable folder
  sections.
- In dark skins the connection test result, the sub-workflow input table and its warnings were hard
  to read.

## [1.4.2] - 2026-09-26

Scripts that run on the NodePilot server itself now behave exactly like scripts on a target
machine. This release also fixes umlauts and timeouts in `startProgram` and closes a few gaps in the
designer. **If your workflows run scripts without a target machine, read "Check before upgrading"
first.**

### Check before upgrading

Only script steps without a target machine are affected; remote steps behave as before.

- **They now run in Windows PowerShell 5.1**, not PowerShell 7. A script that uses PowerShell 7
  syntax (such as `? :` or `??`) or a module installed only for PowerShell 7 needs the engine set
  to `pwsh` or `runspace`. The designer warns about such scripts.
- **Errors count as on a target machine.** Every PowerShell error fails the step, and error output
  from a program such as `git` or `robocopy` stops the script. If a program writes harmless text to
  its error output, call it as `cmd /c "tool.exe 2>&1"`.
- **`Write-Host` text is no longer part of the step output.**
- **Relative paths** point to the NodePilot service folder instead of the temp folder.
- **`Write-Output {{step.output}}.Length`** now writes the text followed by `.Length`, the way
  `{{step.param.name}}.txt` becomes a file name. `{{step.output}}.Trim()` and
  `$n = {{step.output}}.Length` work as before.

### Added

- **Retry settings for a single step** in the properties panel.
- **A warning in the designer** when a script uses PowerShell 7 syntax but runs in Windows
  PowerShell.
- **Engine option "In-process"** (`runspace`): the previous fast engine with PowerShell 7, for
  scripts that need neither Windows-only modules nor background jobs.

### Fixed — PowerShell and scripts

- `New-Guid`, `Get-FileHash` and similar commands were missing in scripts on the NodePilot server,
  also when `startProgram` started PowerShell there.
- Windows modules such as Defender, WindowsUpdate or WebAdministration and background jobs
  (`Start-Job`, `Get-WindowsUpdateLog`) did not work in scripts on the NodePilot server.
- A machine policy that allows only signed scripts (`AllSigned`) blocked scripts on the NodePilot
  server.
- A program started by a script in the background kept the step running until the program ended.
- Umlauts were garbled in scripts on the NodePilot server.
- Values a script had set were lost when it ended with `exit`, `return` or an error.
- The exit code was reported as 0 when a script ended with `return` after a failed program.
- A template inside a path such as `C:\logs\{{step.param.name}}.txt` or `$dir\{{step.param.name}}.txt`,
  or at the start of one such as `{{step.param.dir}}\app.txt`, was rejected or split into two
  arguments.
- A template after a type such as `[int]{{step.param.count}}` was rejected.
- A `waitForCondition` script that cannot run waited until the timeout instead of failing at once.
- `startProgram` showed umlauts in the program output as garbled characters.
- A `startProgram` timeout on a target machine showed "The remote pipeline has been stopped."
  instead of the timeout and the output so far.

### Fixed — designer

- The condition builder and the script editor were partly untranslated in German.
- Test results and the connection panel were hard to read in the Minimal Dark skin.
- Variable autocomplete left an extra `}}` behind.
- Exporting a workflow did not work in the browser demo.

### Fixed — server

- With SQL Server on the same machine, NodePilot could fail to start after a restart, because SQL
  Server starts a few minutes later. NodePilot now waits up to five minutes.

## [1.4.1] - 2026-09-23

A server-setup release. Every identity/database combination (gMSA or LocalSystem, SQL Server or
PostgreSQL) now installs unattended on a clean Windows Server 2025 and runs without an error in its
log; the SQL Server combinations also update cleanly from 1.4.0. **Earlier releases carry the
setup defects listed below; 1.4.1 replaces them.** WinRM no longer requires HTTPS by default.

### Fixed — server setup

- **Workflow dispatch stalled after an install or a user change.** SQL Server keeps a pooled
  connection's isolation level, so a Serializable transaction (bootstrap admin, user creation, LDAP
  sync) left the next outbox claim at Serializable, where `READPAST` is rejected. The dispatch loop
  logged "could not poll the outbox" once a second and dispatched nothing until the connection left
  the pool. The claim now sets `READ COMMITTED` itself.
- **LocalSystem with SQL Server on the same host could not install.** The setup granted the computer
  account (`DOMAIN\HOST$`), but a local SQL Server sees a LocalSystem service as
  `NT AUTHORITY\SYSTEM`. The service never got a login, missed the 30-second start window, and the
  installation rolled back. The login is now chosen by where SQL Server runs; the provisioning also
  accepts the (localised) SYSTEM name. A remote SQL Server was not affected.
- **PostgreSQL installations always failed.** Rendering the connection string rejected the root
  certificate path, so no PostgreSQL installation could complete, through the setup or the ZIP route.
- **The bundled psql client was never extracted,** so the setup could not create the PostgreSQL role
  and database it offered to create. An omitted `postgresPort` also reached provisioning as port 0.
- **The service gave up when the database was late.** The database wait (up to
  `Database:StartupWaitSeconds`, 120 s) ran before the Windows service reported "running", and the
  service control manager stops waiting after 30 s. It now runs after the service has started and
  before the web server does; a boot failure still stops the service.
- **"Waiting for the database" now says why.** Each wait line names the last connection error, such
  as a rejected TLS certificate, instead of only counting seconds, and a database that is down no
  longer logs an error with a stack trace on every poll.
- **The pre-flight now checks the PostgreSQL certificate's revocation status.** The service checks
  revocation; the pre-flight's `psql` login did not, so a certificate whose CRL could not be reached
  passed the setup and failed at service start. The row now fails up front and says why.
- **No error on the first start against an empty PostgreSQL database.** EF read the migration
  history table before creating it and logged that as an error on every fresh install.
- **Unattended provisioning keys work.** `installDotnetRuntime` installs the .NET runtime as well as
  ASP.NET Core and is judged by re-running the readiness check; the database is created again with
  a per-statement outcome; an expired Kestrel certificate warns instead of blocking.

### Changed

- **WinRM no longer requires HTTPS by default.** `Remote:RequireWinRmSsl` now defaults to `false`.
  WinRM over HTTP keeps using Negotiate — Kerberos in a domain, NTLM in a workgroup — so domain
  setups keep mutual authentication and message encryption without certificates. HTTPS stays
  available per machine, and setting the flag to `true` still forbids HTTP everywhere.
- **Documentation under real addresses.** Every docs page has its own URL (`/docs/<lang>/<page>/`)
  instead of a hash route, in the product and on the website; old `#/` links are redirected.

### Added

- **Project website.** <https://www.nodepilot.run/> now shows a project website in
  English and German, and the documentation moves to <https://www.nodepilot.run/docs/>.
  Old documentation links are forwarded to their new address automatically; the product video link
  stays the same.
- **ION dark skin** across the web UI and the workflow designer; the skin picker pairs each base
  with its variants.
- **Browser demo** of the web UI on the project website.

### Fixed

- **Custom nodes survive an import.** Imported workflows relink custom nodes by their key; a key
  without a definition on the target instance is reported instead of producing a node that fails
  at run time.
- **Failed actions are reported.** Mutations and downloads that the server refuses show the
  server's reason instead of failing silently.
- **Windows sign-in.** A handshake that SSPI rejects returns `401 WINDOWS_AUTHENTICATION_FAILED`
  instead of a 500.
- **English UI.** The remaining hard-coded German texts (performance settings, linter messages,
  properties panel, workflow browser, pre-publish checks) are translated.
- **Dashboard 1 h window.** The executions chart draws the same area chart as the other windows,
  from 30 two-minute buckets, instead of a single stacked bar. The 1 h figures (success rate, run
  status, retry share, failure causes) no longer include runs from up to an hour before the window.

## [1.4.0] - 2026-09-16

The dashboard answers its history from precomputed hourly buckets and charts execution durations
instead of a success-rate trend, the web UI gains minimal light and dark skins, HA recovery and
execution dispatch hold up on real PostgreSQL and SQL Server, and the desktop package can be
installed over itself, uninstalled completely and installed again. The database migration history
was consolidated into one baseline, which is why this is a minor release: **a 1.3.0 database
cannot be upgraded** (see below).

### Upgrading from 1.3.0

- **There is no automatic upgrade path from 1.3.0 or earlier.** The development-era migration
  history was replaced by a single baseline (`20260915180058_InitialBaseline`). A database created
  by 1.3.0 does not know that migration, so 1.4.0 tries to create the schema again and the API stops
  at start-up with `relation "AuditLog" already exists`. The server update rolls back and keeps
  1.3.0 running; the desktop setup reports the failed provisioning. To move to 1.4.0: export a
  system configuration backup (`.npbackup`) on 1.3.0, install 1.4.0 against a new, empty database
  — on the desktop, uninstall with *Delete everything* first — and restore the backup. Workflows,
  folders, machines, credentials, globals, users, custom activities, alerting and settings come
  across; execution history, audit log and statistics do not. Databases created by 1.4.0 upgrade
  normally from here on.

### Added

- **Execution duration on the dashboard.** The success-rate trend is replaced by median and P95
  execution duration per time bucket, for all workflows or one selected workflow, backed by
  `GET /api/stats/duration-trend`. Hours without runs stay gaps, and a window with a single bucket
  shows its counts as a stacked bar.
- **Minimal light and dark skins** across the web UI, with an isolated preview, flat shared
  surfaces, and accessible designer and editor colours.
- **Resizable AI chat.** The chat page column can be dragged wider from either edge and the floating
  widget from its left edge; widths are remembered per browser and a double-click restores the
  default. The global launcher no longer appears inside the workflow designer, which has its own
  assistant.
- **Branded installer wizards.** The server and desktop setups show the NodePilot logo.

### Changed

- **Dashboard history from hourly buckets.** Historical figures (status counts, retry share,
  duration, failure causes) are summarised once per hour and workflow and then only summed, so a
  30-day window no longer scans millions of rows. An hour stays provisional while runs started in it
  are still open. The dashboard falls back to computing from raw rows while the initial backfill
  runs, and also when the buckets stop being updated (rollup disabled with
  `Stats:Rollup:Enabled=false`, or failing). Buckets older than 32 days are deleted by the rollup
  itself. Live values are never precomputed.
- **HA recovery works in bounded batches.** A new leader recovers orphaned executions at most 100 at
  a time, re-checking lease owner, epoch and expiry per batch and releasing the lease lock between
  batches, so a large backlog no longer holds the lease or times it out.
- **Atomic dispatch claims.** Coordinated execution dispatch claims its next item atomically
  (`FOR UPDATE SKIP LOCKED` on PostgreSQL, `UPDLOCK, READPAST` on SQL Server); new metrics
  `nodepilot_dispatch_claims_total` and `nodepilot_dispatch_claim_duration_milliseconds`.
- **`llmQuery` retries without `temperature`** when a reasoning model rejects the parameter as
  unsupported, in both wire dialects, and remembers that per endpoint and model.
- **Desktop setup:** there is no default account or password — the setup page says so; the first
  administrator is created there. Data left behind by an uninstall is offered for keeping or
  deleting on the next install (`/DISCARDDATA=1` unattended).

### Fixed

- **The desktop uninstall asks about the data and can remove everything.** It used to keep the
  database unconditionally, so a reinstall landed on a login form for an account the user no
  longer remembered. It now offers *Keep data* / *Delete everything* / *Cancel*
  (`/PURGEDATA=1` unattended). *Delete everything* also removes `C:\ProgramData\NodePilot`, the
  per-user NodePilot folders and the certificate's private key; a run that leaves something behind
  is reported.
- **Installing the desktop package over a running installation no longer copies over files in
  use.** Setup backs up the database and stops the shell, the clients, both services and any
  surviving PostgreSQL process before copying, and aborts before touching a program file if that
  fails. Services are removed only once Windows has really deleted them, so re-registration no
  longer fails with "marked for deletion".
- **The desktop API service starts on slow machines.** Windows ends a service that has not
  reported back within 30 seconds; the provisioner now warms the binaries, waits for PostgreSQL and
  starts the API again if Windows ended the first attempt. A failed provisioning exits with code 20
  instead of 0 and no longer blocks an unattended install on a hidden message box.
- **The service's early start-up configuration is read from the installation.** It was read from
  the working directory, which is `System32` for a Windows service: the first log lines landed in
  `C:\Windows\System32\logs` and performance sizing ignored the installed settings, including
  `Performance:ManualTuning`. It now follows `--contentRoot`.
- **`/metrics` works again.** A dependency update moved the stable OpenTelemetry packages to 1.18
  while the Prometheus exporter stayed on 1.17, and every scrape containing a histogram answered
  HTTP 500 (since 1.2.15). The prerelease packages now match, and a test serves a real scrape.
- **The REST activity reaches hosts whose DNS records mix blocked and usable addresses.** A
  domain-joined Windows host registers IPv6 link-local addresses next to its routable ones, and the
  SSRF pre-check rejected it outright. It now requires one usable address — the rule the connect
  callback already applied — and still never connects to a blocked one.
- **An install or update no longer takes a working installation apart to find out the host cannot
  run the new binaries.** The server artifact is framework-dependent, so a build made against a
  newer .NET patch than the target machine carries dies at the apphost — before managed code, with
  no exception in the event log — and all the SCM reports is `The service cannot be started on
  computer .`. The readiness page never saw it coming: it checks a fixed floor, and only for
  `Microsoft.AspNetCore.App`, so a host whose web framework was patched past its base runtime
  passed and then failed to start. Both scripts now read the frameworks the extracted artifact
  actually names and match every one of them against what the host reports, before the service is
  stopped, anything is backed up and the install directory is touched. A shortfall aborts naming
  the framework, the version needed and the versions present, and leaves the machine untouched.
- **A failed update says why.** `Show-NodePilotServiceStartDiagnostics` — recent Application and
  SCM errors plus the tail of the NodePilot log — existed only in the installer, so an update that
  could not start the service rolled back and reported the SCM's own message and nothing else. It
  is now shared by both, and runs before the rollback wipes the evidence. The setup wizard's own
  one-line cause, previously limited to unhandled managed exceptions, also reads the apphost's
  *You must install or update .NET to run this application* event and what the SCM recorded.

- **A finished `startProgram` no longer fails on the step timeout because a surviving child holds
  its output pipe.** `cmd /c start …` and its relatives hand the inherited stdout and stderr handles
  to a detached grandchild, so neither pipe reaches end-of-file even after the launched program has
  exited. The capture loop was bounded by `timeoutSeconds` alone, so it burned the whole budget —
  five minutes by default — and then reported `Process or output capture timed out` for a program
  that had completed successfully. Once the process has exited, the remaining drain is now bounded
  by `Engine:IsolatedDrainGraceSeconds` (default 5 s), the same convention the isolated `runScript`
  path already uses for the identical problem; the step returns the buffered output, notes on its
  meta line that the capture was cut short, and succeeds or fails on the exit code as it should.
  `timeoutSeconds` keeps its meaning for the process that is still running.

## [1.3.0] - 2026-09-13

The first minor release since 1.2.0, cut from thirteen development builds. The designer stops
losing work and stops linting on every frame of a drag, the knowledge assistant is reachable from
every page, Live-Ops and the dashboard were reworked, `startProgram` stopped leaking runspace
resources, and the `np` CLI and the MCP server pin the server certificate. Sixty-five commits
since 1.2.26.

### Fixed

- **A TLS error no longer suggests a remedy that cannot help it.** The `np` CLI and the MCP server
  printed the same three remedies for every certificate failure, so a host that is simply not among
  the certificate's names was answered with a `LocalMachine\Root` import, which does not fix a name
  mismatch — while the one thing that does, pointing the client at a name the certificate carries,
  went unmentioned. Both clients now compose the remedies from what was actually diagnosed and lead
  a name mismatch with the ready-made `np config set server <url>` (`NODEPILOT_MCP_SERVER=<url>` for
  the MCP server). A second cause is no longer swallowed either: .NET raises the name and chain
  policy errors independently, and an untrusted chain used to hide a name mismatch behind it.

### Added

- **The knowledge assistant is reachable from every page, not only from `/ai-chat`.** A launcher in
  the bottom right corner opens the same conversation as a widget, so a question about a concept or
  a count no longer costs the page someone is working on. One component renders both views and a
  session store keeps the conversation, the draft and any in-flight request alive across route
  changes: minimising does not interrupt a running stream, a finished answer marks the launcher, and
  "open the large chat" hands both conversation and draft over to the page. The widget and the
  workflow assistant open exclusively of one another and keep separate conversations. Visibility
  follows the existing capabilities response, and the backend endpoints, source permissions and
  audit entries are unchanged — history stays in per-user `sessionStorage`, drafts and running
  requests in memory only, and signing out aborts requests and discards late stream callbacks.

- **Six activity property panels stop rendering German to English users.** The i18n sweep left
  literals behind in the `startProgram`, `startWorkflow`, `waitForCondition`, `wmiQuery`,
  `zipOperation` and `powerManagement` configs — checkbox explanations, condition-type options,
  field labels and the WMI validation messages. All of them now go through translation keys, with
  the markup-bearing hints using `Trans` so the inline `<code>` elements survive translation.

- **`startProgram` stopped leaking two PowerShell jobs per call, and stopped pretending to capture
  output it never collected.** Every call registered two `Register-ObjectEvent` handlers for the
  output streams and never unregistered them, so a long-lived runspace accumulated jobs and event
  subscribers until the pool was recycled. Both pipes are now read concurrently with bounded
  `ReadAsync` calls and nothing is registered. In the same move the capture contract was made
  honest: redirection is set up only when `waitForExit: true` **and** `useShellExecute: false`, so a
  fire-and-forget step returns `param.stdout` and `param.stderr` reliably empty instead of racily
  partial — previously the redirection was set up and then abandoned with nobody draining it. The
  timeout failure message changed accordingly from `Process timed out and was killed.` to
  `Process or output capture timed out.`

- **`startProgram` accepts `cmd.exe` again — by completing it, not by loosening the rule.** The
  engine launches through CreateProcess and never searches the target's PATH, so `filePath` has to
  be absolute: a bare name would resolve differently per machine and could not be checked against
  `FileSystemOperation:AllowedRoots`. That was only discoverable at runtime. The designer now
  completes the four unambiguous system launchers (`cmd`, `powershell`, `cscript`, `wscript`) to
  their absolute paths when the field loses focus — the same list and the same rule the SCOrch
  import has always used — and reports anything else that is not absolute while authoring, with its
  own message for a UNC path. The stored definition still carries nothing but absolute paths.

- **`np auth login --windows` — and with it a Switcher that stops asking for a password.** The
  Kerberos endpoint existed but was reachable only from a browser, because it returns the JWT
  exclusively in the httpOnly session cookie. A native client can read that cookie, so the CLI now
  signs in with the account it runs under, and the Switcher tries exactly that before it opens its
  credential dialog: where Windows authentication is enabled, an expired session is renewed without
  anyone typing anything. Where it is not, the attempt fails immediately and the dialog appears as
  before. The API is unchanged — the browser hardening that withholds the token from the body stays
  exactly as it was.

### Changed

- **The bundled ASP.NET Core runtime moves to 10.0.12.** The server installer picks the newest
  pinned payload, and the desktop package now names the same version, so both shipping targets
  carry one runtime. 10.0.11 stays in the lock file; the documented 10.0.11 floor is unchanged.

- **The dashboard's run-status donut is a readable summary instead.** The ring carried five slices,
  a centre total and a legend, and still made the two numbers an operator actually reads — how many
  runs, and what share failed — the hardest to get out of it: small slices were unhoverable and the
  legend repeated what the ring already showed. The panel now leads with the total, keeps a single
  proportion bar and lists every status with its count and its share. Selecting a status still
  filters the Recent Executions table, now as a real button with a pressed state, so the filter is
  reachable by keyboard and announced by a screen reader.

- **The Engine Switcher is now simply the Switcher.** The name moved everywhere it is persisted:
  the project and assembly (`NodePilot.Switcher`), the executable, the installation folder
  (`tools\switcher`), the configuration file (`switcher.json`), the data directory
  (`%ProgramData%\NodePilot\Switcher`), the theme registry key, the shipped CLI profile
  (`switcher`) and the standalone drop (`NodePilot-Switcher-<version>-win-x64.zip`). A machine
  installed under either older name keeps its old state until it is moved by hand — the one-time
  steps are in [docs/switcher.md](docs/switcher.md).

### Removed

- **The classic workflow-designer look is gone; Atelier is the only design language.** The header
  switch (`Brush` icon) and the `designerTheme` setting were removed, and a persisted profile drops
  the key on migration. Colour skins adapt Atelier exactly as before, so a skin choice is
  unaffected; the toolbar-layout switch (compact versus the classic inline button row) is a
  separate setting and stays.

### Fixed

- **The installer's closing summary prints an address that works.** The app, the API documentation,
  the health probe and the first-login bootstrap were all printed as `https://<host>/`, so on an
  installation that does not listen on 443 — the documented example uses 8443 — none of them could
  be opened as printed. All four now come from one public URL that carries the port the service was
  configured with.

- **Isolated hours are visible in the success-rate trend.** Hours without runs stay gaps rather than
  being connected, which is correct — but the series drew no symbols, so an hour whose neighbours
  were empty had neither a line segment nor a point and simply did not appear. On a mostly idle
  installation the whole trend could read as empty while runs existed. The series now draws a point
  per observed hour.

- **The automatic sizing documentation had the memory formula backwards.** Both language versions of
  the performance page subtracted the 512 MB base requirement before applying the 60 % share; the
  algorithm takes the share first and subtracts afterwards.

- **Workflow input data can no longer end up as PowerShell code.** The escaping on the way into a
  generated script only handled the ASCII quote characters, while the PowerShell parser recognises
  several typographic ones as well — a value carrying one could leave the literal it was placed in.
  Quoting now goes through the parser's own escaper, and template substitution resolves each
  placeholder for the string context it actually sits in. Admins and Operators remain trusted
  automation authors; this concerns data those authors' workflows consume from elsewhere.
- **`dup-published-param` no longer fires on names the author cannot change, and no longer blocks
  publishing.** A `registryOperation`'s outputs follow from its `operation` — nobody types
  `value` — so two registry reads on one path collided by construction, exactly the way two
  `runScript` steps collide on `exitCode`, which is exempt. The same held for the `count` a
  `wmiQuery` emits next to its captured properties. The rule now reports a clash only where at
  least one publisher named the value itself, so a script assigning `$value` next to a registry
  read is still flagged and still has a fix. Two further defects in the canvas linter: the finding
  went into the error bucket despite its warning severity, which disabled the confirm button in the
  pre-publish modal, and publishers were collected across the whole graph instead of the ancestor
  path, so two steps on branches that never meet were reported. The analyzer had neither.
- **A missing global variable fails the step instead of travelling on as text.** A
  `{{globals.NAME}}` with no such global left the literal placeholder in the config — in a REST
  header, a mail body, a `runScript` — and the step reported success, the same silent outcome
  closed for `{{manual.NAME}}` in 1.2.7. The unresolved-template check now covers globals with its
  own diagnostic, and a workflow that references globals fails before its first step when the
  variable store cannot be loaded at all.
- **Edge conditions fail closed.** An unknown condition type or operator, a group without
  children, a shortcut other than `<step>.success|failed` and a reference to a step that does not
  exist all evaluated to `true` and opened the edge; `!=`, `isEmpty` and `contains` against a value
  that never arrived did the same. Save, publish and import now reject such conditions
  (`invalid-edge-condition`), a run that still meets one fails and names the edge, and a comparison
  on a missing value never holds, not even behind `not` (ADR 0015).
- **A step no longer stays Running under a finished execution.** When a step's terminal write
  failed, or a zombie execution was force-cancelled through `/cancel-all` or user offboarding, its
  step rows kept `Running` forever: the execution panel spun, the live timeline kept ticking and the
  machine page's active-run badge stayed inflated. Every terminal execution write now sweeps the
  execution's non-terminal steps to `Cancelled`.
- **The dashboard's long-running count uses the alerting threshold.** It counted runs older than a
  fixed 30 minutes while the operations console and the long-running alert used
  `Alerting:LongRunningSeconds`, so the two surfaces disagreed.
- **The hardening page no longer contradicts the deployment guide on `db_owner`.** It asked for a
  login without `db_owner` while the installer and the migration bootstrapper require it on the
  NodePilot database; the least-privilege boundary is the server level.
- **Numbers no longer change meaning with the server's locale.** Activities rendered scalars with
  the host culture while edge conditions parsed them invariantly with `NumberStyles.Any`, where
  `,` is the group separator — so a `sql`, `jsonQuery`, `xmlQuery` or webhook value of `1.5`
  became `"1,5"` on a German host and was read back as `15`, silently taking the wrong branch.
  Producers now format invariantly, the condition parser no longer accepts group separators, and
  an ISO-8601 timestamp survives as the text it was.
- **A `runScript` step that never ran no longer reports success.** The out-of-process engines
  decided success from the absence of an error marker, but PowerShell parses a whole script before
  its first statement, so a syntax error left stdout empty and the step green. The wrapper now
  emits a start marker whose absence means "did not execute".
- **Threshold conditions no longer fire on missing data.** `<`, `<=` and `isFalse` fell back to a
  string comparison against the empty string, which sorts before every digit — the guarded branch
  ran precisely when the measured value was absent.
- **A global picked from the condition builder resolves.** The per-run load was armed by a text
  scan for `{{globals.`, which the structured operand does not contain, so the comparison was
  false on arrival.
- **A join is re-evaluated when a predecessor is skipped late.** A `waitAll` junction whose second
  input was skipped after the first had finished was never asked again, so it and everything
  behind it were written off as Skipped while the run reported success — decided by edge order.
- **A database outage no longer stops the API.** The dispatch worker answered a failure with a
  second, unguarded write to the same database; the escaping exception faulted the worker task and
  ended the process instead of shedding load.
- **A `SELECT` that matches nothing keeps the SELECT shape** (`[]`, no `rowsAffected`), rather than
  reporting itself as a DML statement.
- **`serviceManagement` fails when `sc.exe` fails.** Its exit code was never checked, and it
  reports errors on stdout, so a refused delete reported success and the next step ran.
- **A registry `MultiString` keeps its entries** instead of collapsing into one joined value.
- **A sub-workflow's `returnData` survives redaction.** The redactor ran over the finished JSON and
  could swallow every key after the masked one; it now redacts per value before serialization.
- **Debug overrides reach every activity**, not only the PowerShell-backed ones.
- **`config.retry` applies to remote activities**, which signal failure by throwing — every WinRM
  connect or authentication failure previously bypassed the policy.
- **An invalid cron is refused at publish and enable**, by the scheduler's own parser, instead of
  looking valid everywhere and never firing.
- **A duplicated or restored workflow can fire its triggers.** Neither path set the runtime
  principal, so every automated start was rejected while the workflow displayed itself as active.
- **A workflow that was never published can fire its triggers.** The runtime principal was written
  only by publish, import, duplicate and restore, so a workflow created and enabled without a
  publish went live without one and every automated fire was cancelled as
  `missing_effective_principal` while the workflow displayed itself as active. Enable now
  establishes the principal when none is set, and never moves it away from an existing publisher.
  A workflow that is *already* enabled without one is not repaired by this — disable and re-enable
  it, or publish once. A fire can still be cancelled over its principal: when the publisher's
  account is deactivated (`effective_principal_inactive`), and when a first-boot provisioning
  restore brings a workflow up enabled and unstamped.
- **A step retry no longer repeats a permanent remote failure.** A denied WinRM logon (rejected
  password, expired or locked-out account), a credential that cannot be decrypted and a session
  refused by the SSL policy are now raised as non-retryable, so `config.retry` stops after the
  first attempt instead of producing one failed logon per attempt — enough of them to trip an
  account-lockout policy on the target. Transient rejections stay retryable, WinRM's own shell
  quota among them.
- **A SCOrch runbook that was already running when the switch began can settle.** Verification
  accounted only for the jobs this switch started itself, so a runbook that was already active and
  whose job left the active set during verification was counted as missing until
  `reconciliationTimeoutSeconds` expired and failed the switch. A listed runbook now settles once
  its job is running, or once the job this switch found running or started has left the active set
  — the active-job list cannot tell a finished job from one that failed or was cancelled
  elsewhere, so either counts.
- **A dispatch worker error no longer delays shutdown.** The last-resort back-off in the durable
  dispatch loop waited on a token that shutdown cannot cancel, so an unexpected error in the final
  iteration held the host for the full poll interval; it now observes the stopping token.
- **`restApi` can send a non-JSON body**, `xmlQuery`'s `resultMode` changes only the cardinality,
  a cleared timeout field no longer breaks `llmQuery` or shortens `waitForCondition` to one second,
  a templated `"false"` is no longer read as true, and maintenance-window timestamps are stored as
  the UTC instants they claim to be.
- **A step that fails to persist no longer leaves its siblings running.** When a step's terminal
  write failed, the scheduler propagated the error while the other in-flight steps kept running:
  the execution was finalised and its capacity released with steps still active, and their rows
  landed in a terminal execution nobody could cancel. The scheduler now cancels and awaits every
  started step before the error propagates.
- **A backup that carries two workflows of the same name restores both.** Workflow names are not
  unique, but restore matched workflows by name alone, so the second one was skipped under the
  default policy or overwrote the first under `overwrite`, and references to it were silently
  rewired to the first. A backup workflow now stands for a target row by id first, then by name
  within its target folder; the preview counts conflicts the same way.
- **Trace spans and the engine log carry no unredacted error text.** The remote span carried the
  raw PowerShell error stream, the activity span the unredacted step error, and an engine-level
  failure logged and traced the raw exception. Spans now name the failure class and the exception
  type; the engine log and the root span carry the redacted message.
- **The desktop tray's restart item works.** Its elevated PowerShell command nested single quotes
  and never parsed, so the item did nothing; a restart that fails is now reported. The readiness
  probe also bounds every request, so a backend that accepts the connection but never answers no
  longer holds the splash screen past its deadline.
- **`forEach` children record their parent execution.** The loop started each item without the
  parent id and call depth, so the children showed as top-level runs in the execution list, the
  operations timeline and the alerting classifier, and the support log wrote start and end lines
  per item.
- **An oversized LLM stream is cut off at the byte cap while it is read.** The streaming reader
  checked the cap only after a complete line had been buffered, so a line-less response was held
  in memory in full first.
- **Two folder moves can no longer form a cycle together.** Each move checked the tree it had
  read and then wrote, so two concurrent moves of A under B and B under A both passed and
  committed a parent cycle, after which the next rename or move in that subtree walked the cycle
  forever. Structural changes to a folder tree are now serialised within the process, and every
  tree walk skips a folder it has already visited. Both the workflow-folder and the
  global-variable-folder tree.
- **An edited credential takes effect on the next remote step.** The WinRM session pool keyed
  its sessions by credential id only, and a reused session's idle timer restarted on every use,
  so a rotated password, username or domain kept running under the previous identity for as long
  as the target stayed busy. The pool key now carries a fingerprint of the credential; sessions
  opened under the old one idle out and are never handed out again.
- **The updater's rollback reports what it verified.** After restoring the previous binaries it
  now probes `/healthz/ready` again and warns when the service does not come up, instead of
  reporting the rollback as complete on the strength of a service start. A binary rollback does
  not roll back the database schema; the update scripts and the deployment guide say so and point
  to the database backup taken before the update.

## [1.2.26] - 2026-09-01

One fix, found while installing 1.2.25 on the lab machine: that release covered a fresh install
but not an upgrade.

### Fixed

- **An update no longer reverts the Engine Switcher's server URL.** The update wipes and
  repopulates the install directory, so `tools\engine-switcher\engine-switcher.json` fell back
  to the shipped template on every upgrade and the switch to NodePilot failed again with "No
  server URL configured" — the 1.2.25 fix only covered a fresh install. The update now carries
  the previous value across, and derives one from the installed `AllowedHosts` and Kestrel port
  when upgrading an installation that predates the setting. Install and update share one
  implementation (`deploy/SwitcherConfig.ps1`) rather than two copies of the same string surgery.

## [1.2.25] - 2026-09-01

Four defects from running the Engine Switcher against a real System Center Orchestrator
installation, and from installing NodePilot with the GUI setup rather than the deployment
scripts. Two of them ended a switch that had already started services.

### Fixed

- **A stalled SCOrch reconciliation no longer terminates the Engine Switcher.** The switch
  runs the workload reconciliation under its own deadline. When that deadline expired the
  resulting cancellation passed straight through the coordinator, which excluded every
  `OperationCanceledException` from its error handling, and then out of an `async void`
  command handler — so the process died without a dialog, without the fail-closed cleanup, and
  with the target services left running. The deadline is now reported like any other failure,
  names the runbooks or jobs that did not settle, and runs the cleanup.
- **A listed SCOrch runbook that finishes quickly no longer blocks the switch.** Verification
  required every listed runbook to be running at the same moment, which only a long-lived
  monitor runbook can satisfy; an ordinary runbook completed within seconds, left the active
  job set, and was counted as missing until the deadline expired. A runbook now settles once
  its job is running or once the job this switch started has finished.
- **The server installer fills in the Engine Switcher server URL.** `serverUrl` shipped empty,
  so `np` fell back to its own per-user configuration and the switch to NodePilot failed with
  "No server URL configured". The installer writes the hostname and HTTPS port it just
  configured into the copy next to the executable; a machine-wide configuration under
  `%ProgramData%` still wins and is left untouched.
- **The GUI server setup puts `np` on the machine PATH again.** Setup runs the installer from a
  payload staged by `deploy/server/Build-ServerInstaller.ps1`, and that script list was missing
  `MachinePath.ps1` — the helper the PATH block dot-sources. The block is wrapped in `try/catch`,
  so the failed dot-source degraded to a warning, the installation reported success, and `np.exe`
  sat in `<install>\tools\np` unreachable from cmd or PowerShell. Installations driven by the
  deployment scripts shipped the helper and were never affected. A contract test now derives the
  required helpers from the entry points, so the two staging lists cannot drift apart again.
- **Install and update now verify that `np` reached the machine PATH.** Every step in that block
  is a warning at worst, so an entry that never landed left the operator reading "Installation
  complete" and finding no `np` — which is how a line-break slip went unnoticed through 1.2.8 and
  1.2.9. Both scripts read the value back, and the installer states the outcome in its closing
  summary, including the reminder that an already-open console keeps its old environment.

## [1.2.24] - 2026-08-31

A single fix, found by running the Engine Switcher against a System Center Orchestrator
installation whose Web API build rejects the OData `in` operator in a way that cannot be
reported as an error.

### Fixed

- **The Engine Switcher no longer uses the OData `in` operator for active SCOrch jobs.** Some
  SCOrch Web API builds begin an HTTP 200 collection response and then abort it before the first
  job when this operator is used. The equivalent `eq`/`or` filter works across those builds, and
  the request now selects only the three job fields the switcher consumes.

## [1.2.23] - 2026-08-31

The Service Switcher became the Engine Switcher in more than its window title, and the utility got
three fixes that came out of running it against a real System Center installation.

### Changed

- **The Service Switcher is now the Engine Switcher everywhere, not just in its window title.** The
  project, its namespace, assembly, test project, documentation and build artifacts were renamed,
  and so was every name it persists: the configuration file (`engine-switcher.json`), the data
  directory (`%ProgramData%\NodePilot\EngineSwitcher`), the theme registry key, the installation
  folder (`tools\engine-switcher`), the executable and the standalone drop. A machine installed
  before the rename keeps its old files and needs a one-time rename — the steps are in
  [docs/switcher.md](docs/switcher.md).

### Fixed

- **Windows paths in the configuration no longer have to be escaped, and a broken file is caught
  before the switch.** JSON requires doubled backslashes, so a hand-edited
  `"D:\Scripts\runbooks.txt"` aborted the switch with an invalid-escape message — while the system
  check had reported success and both buttons stayed enabled, because the file was only read once a
  switch had already started. The three path properties now accept single backslashes and restore a
  UNC prefix written with one backslash per separator; the doubled form is unchanged and remains the
  correct one, and a stray backslash outside those properties is still an error. The configuration
  is loaded at every system check, an unusable file is reported with its path and disables both
  buttons, and repairing it releases them without a restart.
- **A failed SCOrch query no longer stops every managed service.** Deactivating the source workload
  begins by reading the active jobs, but the fail-closed cleanup was armed before that read — a web
  service that answered with a truncated body under HTTP 200 therefore took down all four services
  although nothing had been changed. The cleanup is now armed by the first job that is actually
  stopped. An unreadable SCOrch response is reported with the request URL and the beginning of the
  body instead of a bare JSON parser message, which never said which call broke.
- **The standalone Engine Switcher ships with its configuration template.** The release drop was
  the bare executable, while the template stayed behind in the server artifact — so the one
  audience the standalone copy exists for, a machine with no NodePilot installation to take a
  template from, had nothing to configure and every switch aborted with "Switcher configuration not
  found". It is now a zip carrying the executable and the template together. `cliPath` became
  optional and resolves through the installation marker and the machine PATH, because a relative
  path only points at `np.exe` while the configuration sits in the install directory. A missing
  configuration now names every location that was searched instead of only the machine-wide one,
  which is the single location nothing ever creates.

## [1.2.22] - 2026-08-30

An update can now repair an install directory it would previously have refused, and the help
button reaches the documentation on a development server.

### Fixed

- **An update no longer dead-ends on an install directory that someone widened.** The install
  directory must not grant write access to anyone but SYSTEM, Administrators and TrustedInstaller,
  because the service executes those binaries — but the updater only *verified* that, and refused
  when it did not hold. The refusal came after the binaries had already been replaced, so it cost
  a rollback and left the host on the old version with no route forward, over a condition an
  update can simply fix. The updater now repairs the directory once, using the same protected DACL
  the installer applies — inheritance dropped, every explicit ACE wiped, owner forced back to
  Administrators — and then checks again. The guarantee is unchanged: if the directory is still
  writable by an untrusted principal after the repair, the update fails and rolls back. Observed on
  a host whose install directory had picked up a `FullControl` entry for an administrator account
  some time after it was installed; nothing reads that ACL between updates, so it stayed invisible
  until the next one.

- **The help button reaches the documentation on a development server.** In production the API
  serves the documentation site from `wwwroot/docs` at `/docs`; in development nothing answered
  that path, so it fell through to the application's own index.html and the router replied with
  its not-found screen — the question mark in the header led into an error page. The app dev
  server now proxies `/docs` to the documentation dev server, which serves under `/docs/` itself
  so its entry module stays inside the proxied prefix. Nothing changes for an installation, where
  the path was already served correctly.

## [1.2.21] - 2026-08-30

A `runScript` step now publishes exactly the values its own script assigned, and a generated test
suite exercises every activity variation against a running engine on a cadence.

### Added

- **A generated test suite that runs every activity variation against the engine.** 46 workflows in
  a `Test_Workflows` folder cover 356 manifest cases on a staggered 5/10/15/30-minute cadence, and
  replace three earlier generations that had stopped doing the job: one was never imported, one only
  ever ran through `manualTrigger`, and one started its children fire-and-forget, so a failing child
  left its orchestrator green. Coverage was thin exactly where the variants live — `scheduledTask`
  exercised one of seven actions, `powerManagement` one of five — and nothing checked a *result*.
  The generator is the source and the workflow JSON is an artefact, so layout, cadence and the
  coverage manifest cannot drift apart. Two contracts, because the engine has no handled failure: a
  positive workflow asserts inside itself and must end `Succeeded`, a negative one must end `Failed`
  with exactly the set of failed step ids the manifest declares, so a run that fails for a different
  reason is reported as a defect rather than counted as a pass. `suite-manifest.json` is the
  coverage source rather than the files themselves: four profiles decide what runs where, and the
  cases that cannot run in-product — `delay > 86400`, four `powerManagement` actions,
  `scheduledTask runLevel: highest` — are named there together with the unit test that covers them
  instead of being quietly absent. The five passive triggers are fired for real by a driver that
  pokes each source with a correlation id and waits for an acknowledgement file, with no
  authenticated callback involved. `TestSuiteCoverageTests` guards reachability rather than
  presence: it walks the graph from an active trigger, refuses disabled nodes and edges, and
  requires that something actually reads each case's output. It found around thirty cases in this
  very suite where a variant ran but nothing read its result.
- **The product source code is optional at install time.** The server artifact carries a snapshot
  of the source under `knowledge\source` (~2500 files, 27 MB) for the AI assistant's source-code
  knowledge source. The setup now offers a checkbox for it, ticked by default so an operator who
  clicks through gets what every earlier version installed; unattended the same choice is
  `"includeSourceSnapshot": false` in the answer file or `-OmitSourceSnapshot` on
  `Install-NodePilot.ps1`. The snapshot is deleted *after* the artifact has been verified rather
  than skipped while copying — the installation is checked against the signed manifest and has to
  hold exactly its contents, so removing files earlier would fail the install and weakening that
  check was not worth the few seconds the files exist. An update preserves the choice by
  reproducing the state it finds on disk, so a declined source tree never comes back.

### Changed

- **A published value now has exactly one owner.** When two activities publish the same name, the
  engine binds no unqualified variable at all instead of picking a winner. The winner used to come
  out of `HashSet` enumeration over the ancestor set, and because .NET randomises string hashing per
  process, it could change between restarts. This is how System Center Orchestrator subscribes to
  published data — through the activity that produced it — and the qualified form
  `{{step.param.name}}` has always resolved at every descendant, not only at the direct successor.
  The canvas linter reports the collision as `dup-published-param`. Static catalog outputs are
  exempt, since every `runScript` publishes `exitCode` and flagging that would fire on nearly every
  workflow. **Breaking:** `{{stepB.param.x}}` where `x` was produced by `stepA` no longer resolves —
  for `log`, `restApi`, `sql` and edge conditions that is a fatal unresolved-template error, and the
  fix is to reference the producing step. Bare `$output` and `$success`, and step-scoped short keys
  in `$Params`, are gone; `$Params['stepA.param.x']` replaces them, and templating
  `{{stepA.param.x}}` into the script text was already the documented way.
  `PowerShellReservedVariables` in Core is now the shared contract for the automatic and preference
  variables an upstream value may never bind: an upstream parameter named `error` used to replace
  `$Error` for the whole script, and one named `VerbosePreference` would have rewritten how every
  cmdlet behaved.
- **The server setup's command line is documented.** Everything is configurable through the answer
  file, which is a superset of the wizard's pages — every value they collect, plus seven keys the
  wizard never offers. There are deliberately no per-setting switches, because a second way to say
  the same thing is a second thing that can disagree with the first, and the answer file is
  validated strictly enough that a misspelled key is rejected before anything is installed. The
  three switches that do exist decide which run this is rather than how it is configured. The `/DIR`
  trap is written down as well: under `/ANSWERFILE` the directory page never runs, so pointing
  `/DIR` and `installPath` at different places leaves the uninstaller sitting apart from the product
  it removes.

### Fixed

- **A step could report an exit code produced by an unrelated execution.** `$LASTEXITCODE` and
  `$Error` live in the runspace's global session state, which the script wrapper's child scope did
  not isolate, and pool runspaces are never recycled. Measured: a workflow containing no native
  command at all reported `exitCode 3`, left behind by `cmd /c exit 3` in a *different* workflow —
  and `successExitCodes` gates on exactly that value, so a step could go red because of another
  workflow's command. Both variables are now reset before the user script, which is what the engine
  already claimed to do. The transcript preamble clears `$Error` a second time, because its guarded
  `Stop-Transcript` records an entry before the author's script begins. The fix sits in the one
  place where every engine builds its script, so it reaches the runspace pool, the process engine,
  the isolated path and WinRM alike.
- **A step published its ancestors' values as its own.** The capture sweep exported every injected
  upstream parameter as an output of the step that had merely received it. Those outputs are
  re-injected downstream, so the set compounded along the chain: measured on one run, a step stored
  24 parameters, three of which it had produced. Beyond the wrong attribution and the growth in
  stored data, it meant `{{stepB.param.hostName}}` resolved although `stepB` never set it. Injection
  and capture now sit in two nested scopes — a PowerShell assignment in a child scope creates a new
  local rather than writing through, so the captured set is exactly what the script assigned. No
  value comparison is involved, so a case-only edit or a deliberate re-assignment of the same value
  still publishes.

## [1.2.20] - 2026-08-30

A machine can now be switched between NodePilot and System Center Orchestrator, and the
documentation travels with the product instead of living only on the internet.

### Added

- **NodePilot Engine Switcher.** A small elevated WPF utility switches a local machine exclusively
  between NodePilot and the installed System Center Orchestrator services, persists the selected
  side across reboots, handles stuck SCOrch service processes through verified SCM process IDs, and
  fails closed when a transition cannot complete. The server installer adds its Start-menu entry;
  release builds also ship it as a self-contained single-file executable. Local- or UNC-backed exact
  allowlists extend the switch to workloads: NodePilot permanently enables only listed workflows
  and cancels unlisted executions, while SCOrch starts only listed runbooks and stops every
  unlisted active job. NodePilot cancellation is driven by a live operations snapshot instead of
  launching one redundant command for every inactive workflow, and an open SCOrch Runbook Designer
  now blocks a NodePilot switch before service mutation because it restarts `omanagement`. An
  expired NodePilot CLI session can be renewed in the switcher without abandoning the transition;
  the interrupted command is retried and the password is passed only through standard input. Engine
  activation confirmations now use the switcher's themed dialog design instead of system message boxes.
- The documentation site now ships with the product. Both installers stage it into
  `wwwroot/docs`, and the API serves it at `/docs` — without a login, independent of the
  database, and at the version actually installed. NodePilot installs offline on both paths,
  while its own deployment and troubleshooting guides pointed at a site on the internet; on a
  disconnected server that left no manual. GitHub Pages continues to serve the same site for
  everyone who has not installed anything yet. A question mark in the application header opens
  the local copy; in the desktop shell it gets its own window, pinned to `/docs`, with outbound
  links handed to the system browser.

### Changed

- **The documentation now says which log files exist, where they are, and which one to read when.**
  A new page carries the inventory — every artifact with its pattern, its location on server,
  desktop and a development instance, its contents and its retention — plus a symptom-to-source
  table and what belongs in a support ticket. It also states what NodePilot deliberately does *not*
  write, because time was being lost searching there too: the Electron shell, `np` and
  `nodepilot-mcp` keep no log files, the bundled desktop PostgreSQL runs without a logging
  collector, and the service redirects no standard output. Three facts had never been written down
  anywhere: the application log keeps seven files and rolls again at 100 MB, so an incident older
  than a few days may already have aged out; the server setup writes a transcript to `%TEMP%`; and
  the retention archives are not logs. The deployment guide's troubleshooting table, which referred
  to "the log" about twenty times without naming a file, now names them.

## [1.2.19] - 2026-08-28

A workflow can now cap how many of its executions run at once, trigger deliveries survive a
restart, and the code comments were rewritten across the repository.

### Added

- **Per-workflow concurrency limit.** `Workflow.MaxConcurrentExecutions` caps how many executions
  of one workflow may run at the same time, across every caller — manual runs, schedule, file,
  database and event-log triggers, webhooks, external triggers, and sub-workflow calls from
  `startWorkflow` and `forEach`. This is the System Center Orchestrator "maximum number of running
  instances" behaviour: reaching the limit **queues** rather than rejects, so a run beyond the cap
  stays `Pending` and starts on its own as soon as a slot frees. Nothing is lost and no run is
  marked failed. A `forEach` loop's `maxParallelism` still bounds that one loop; the workflow limit
  bounds the child across all of them, and the tighter of the two wins. Set through
  `PUT /api/workflows/{id}/concurrency-limit`, `np workflow concurrency-limit`, the
  `set_workflow_concurrency_limit` MCP tool, or the workflow list in the UI. It needs no edit lock
  and creates no new workflow version, because it is an operational control rather than a change to
  the workflow definition.
- **SCOrch job concurrency is imported.** A runbook's `MaxParallelRequests` becomes the workflow's
  concurrency limit verbatim, the value `1` included — that means "one at a time" in Orchestrator
  and is its default, so an imported runbook keeps the behaviour it had. Because that default is so
  common, the import report says how many workflows arrived limited, so nothing serializes
  unnoticed after a migration.
- **Durable trigger delivery.** An externally observed trigger signal is acknowledged by a
  `TriggerDeliveryReceipt` committed in the same transaction as the dispatch outbox entry (or a
  deliberate suppression), so a source may retry until that acknowledgement exists without risking a
  duplicate run. A `TriggerDeliveryCheckpoint` records the last acknowledged source cursor, which
  lets a source reconcile after a restart, a failover, a watcher overflow or a database outage
  instead of silently losing signals.

### Changed

- **Backup and import hardening.** The backup envelope reader, the restore models and the backup
  service were tightened, with the workflow import/export surface and the CLI following.
- **Code comments rewritten across the repository.** Comments now state what the code does and why,
  in plain English, without the narrative, the retrospectives on earlier attempts, or measured
  numbers quoted as evidence. Comments that had outgrown the code beneath them were cut back. No
  behaviour changes.
- The findings from the POC audit pass were remediated.

## [1.2.18] - 2026-08-26

Folders can be deleted with everything inside them, and several at a time — in the workflow tree
and in the global-variable tree.

### Added

- **Delete a folder with its contents.** `DELETE /api/shared-workflow-folders/{id}?recursive=true`
  and `DELETE /api/global-variable-folders/{id}?recursive=true` remove every descendant folder and
  the workflows or variables in them. The previous rule — a folder had to be empty — meant emptying
  it by hand first, which is the same deletion with more steps. Authorization is unchanged: folder
  `Edit` for workflows, Admin for globals.
- **Multi-select in both folder trees.** Every row but Root carries a checkbox, `Shift` selects a
  range, and only what is on screen can be selected — collapsing a branch takes its children out of
  the selection, which costs nothing because deleting the parent takes them anyway. The selection is
  reduced to its cover set, so a parent and its child cost one request rather than two.
- **Multi-select in the global-variable list**, matching the workflow list: header checkbox for all
  visible rows, `Shift` for a range, delete over the selection. The confirmation names the variables
  rather than counting them — with secrets on the list, a number is not something you can check.
- `np globals folder delete --recursive --yes`, mirroring `np shared-folder delete`. The MCP tool
  `delete_global_variable_folder` gained a `recursive` parameter.

### Fixed

- **A bulk Delete button that did nothing at all.** The action bar counted the raw selection while
  every bulk action operates on the selected rows that are actually rendered. Those two diverge when
  a row leaves the list — a collapsed branch, a folder switch, a refetch — and the bar then stayed
  open offering to delete rows the action could not see. Clicking it produced no request, no change
  and no message, which reads exactly like a delete that failed. Affected the folder trees and both
  list pages.
- **A recursive folder delete could remove a workflow without recording it.** The audit snapshot was
  taken before the transaction while the expected count was taken inside it, so a workflow created
  in that window was deleted with no audit row and an understated count in the response. Snapshot
  and delete now describe the same set, and a subtree that changed mid-run is refused with `409`
  instead — `423` stays reserved for a genuine foreign edit lock, which asks the user for something
  different.

## [1.2.17] - 2026-08-25

Detaching an edge now lets you say *where* on the target it lands, and every node offers all four
connection points to everyone.

### Changed

- **The detach drops an edge on the port nearest the click** instead of keeping whichever side the
  edge used before. The old behaviour re-attached at a port that no longer matched the new geometry,
  so the edge looked as if it had picked a side at random. The preview line now docks visibly onto
  that port while the pointer is over a node, and the highlight ring marks only nodes the click will
  actually accept — the edge's own source, a node it already reaches, a group or a sticky note stay
  unmarked and are refused with a message. Preview and click ask the same resolver, so the line
  cannot promise a connection the click will not make.
- **The edge's current target counts as a valid drop.** Clicking it used to read as "put it back"
  and cancel; it now re-docks the edge at the nearest port on that same node, which is the only way
  to move a connection point without deleting the edge and redrawing it with its condition. Landing
  on the same node *and* the same port changes nothing and leaves no history entry.
- **A right-click cancels an active detach** anywhere on the canvas — over a node, over an edge, or
  on empty space, which had no handler at all before. The click is consumed by the cancel, so no
  context menu opens on top of it.
- **All four connection points are now always available.** The "flexible ports" toggle is gone: it
  only ever gated the mouse, while the workflow JSON always allowed any of the four sides and the
  properties panel already showed a port selector for edges that used them. An imported or
  AI-generated workflow could therefore contain edges nobody could reproduce by hand. Ports still
  stay hidden until the pointer nears a node, so the canvas looks the same at rest.

### Fixed

- Undoing a re-pointed edge left it visible but unclickable until the page was reloaded. The undo
  history records the graph as it is *drawn*, so the marker that dims a detached edge and turns off
  its pointer events was written back into the saved graph and stayed there.
- Designer: an edge without a condition no longer shows an `Always` label. The properties panel used
  to write that word into the edge when a condition was cleared, so the same state looked different
  depending on whether anyone had been through the panel — in one sample workflow 42 of 50 edges
  carried it, crowding out the four labels that said something. An edge that runs always is now shown
  by having no label, which is the convention elsewhere, and the state is still stated explicitly in
  the properties panel. Saved workflows are not rewritten: an existing `Always` stays in the JSON and
  is only skipped when drawing.

## [1.2.16] - 2026-08-25

SCOrch import stops second-guessing the export: a *Run Program* activity is a program call, whatever
its program field holds. The designer gains a way to re-point an edge without redrawing it.

### Added

- **Detach target** in the edge context menu lifts an edge's target end; the next click on a node
  drops it there, with a preview line following the pointer in between. Re-pointing an edge
  previously meant deleting it and drawing a new one, which loses its label and condition. The edge
  is not mutated while detached — the state is transient — so Escape, a click on the pane and a
  right-click all simply drop it, leaving no history entry and no dirty flag. Clicking the edge's
  existing target reads as "put it back" and cancels silently; the source node reports a self-loop,
  a node the source already reaches reports a duplicate, and groups and sticky notes are refused.

### Fixed

- SCOrch import: a *Run Program* activity now always becomes a `startProgram` node. The export
  already distinguishes an external call from an embedded script — *Run .Net Script*, which
  continues to become `runScript` — and that distinction is now taken as given. Two earlier attempts
  had decided the node type from the shape of the program field instead, and both got it wrong: a
  space first (any path under `C:\Program Files\`), then a shell metacharacter, which fired on the
  `&` of an ordinary `powershell.exe -Command "& 'script.ps1'"` and on SCOrch's own field separator.
  Either way whole runbooks came back with their program calls turned into script nodes.

  What is left is filling the node's two fields, because `startProgram` keeps `filePath` and
  `arguments` apart while SCOrch's command-line mode puts both in one field, separated by a `|`.
  That separator is now recognised and removed, a command line that genuinely needs a shell — a pipe
  into a second program, a redirect — runs through `cmd.exe /C` the way SCOrch runs one itself, and
  a bare launcher name such as `cmd` is completed to its absolute path because the engine does not
  search `PATH`. Every reconstruction is named in the import report. Workflows imported before this
  release are unchanged — re-import to apply the new mapping.

  Two further defects in the same builder went with it. The executable is now taken from the first
  match by POSITION rather than by extension type, so `wrapper.cmd payload.exe /S` no longer hands
  its own payload to `filePath`, and an extension only counts when nothing before it is a switch, so
  the `.com` of a hostname at the end of a command line no longer swallows the whole value as the
  path. And a script in the program field — a `.ps1`, a `.vbs` — now gets its real interpreter in
  `filePath`: the engine launches through `CreateProcess`, which cannot start a script at all, so
  such a node could never have run.

## [1.2.15] - 2026-08-24

The workflow list gains multi-select, so clearing out or reorganising a folder is no longer one
trash click and one confirm per workflow.

### Added

- The workflow list supports selecting multiple rows — a checkbox per row, a header checkbox for
  every visible row of the filtered folder, and `Shift`-click for ranges. An action bar appears
  with the first selection and offers move, enable, disable, export and delete. Moving works
  through a destination dialog or by dragging a selected row onto a folder, which takes the whole
  selection with it; deleting asks once for the batch; exporting writes all selected workflows
  into one `nodepilot-workflow-export/v1` file that the existing import reads back unchanged.

  There is no bulk endpoint behind this. Each action runs the same single-workflow requests one
  after another, so every workflow keeps its own permission check, edit-lock check and audit
  entry, and a bulk run can never reach past a permission the single action would have refused.
  A button is therefore enabled only when the entire selection qualifies, with the reason in its
  tooltip — notably, enable stays disabled while any selected workflow is checked out, because
  that request rejects every lock, including the caller's own. A failure does not abandon the
  batch: the remaining workflows are processed, the summary names the ones that refused, and
  exactly those stay selected so a retry is a single click.

### Changed

- The desktop shell moves to Electron 43.4.1 (still on Node 24.18.1). Dependency groups for npm
  and NuGet are refreshed across the API, the SPA and the documentation site.

## [1.2.14] - 2026-08-24

SCOrch import maps *Run Program* activities to `startProgram` instead of `runScript` in the common
case of a program path containing spaces. The workflow designer adopts the application's
ground/chrome relationship in the three light skins.

### Changed

- The workflow designer uses the same surface tokens as the rest of the application in the three
  light skins: the canvas is the page ground (`--color-surface-low`) and the floating chrome —
  header, node library, inspector, run dock — is the plate colour (`--color-surface-lowest`).
  Previously both designer looks inverted this, Atelier on a separate warm paper ramp and Classic
  on the inherited tokens in cool grey. The change applies to both looks, since the relationship
  belongs to the light base rather than to one design language, and each skin keeps its own ramp.
  The dark skins are unchanged.

### Fixed

- SCOrch import mapped *Run Program* activities to `runScript` whenever the program field
  contained a space and no separate arguments — for example any path under `C:\Program Files\`.
  The classifier treated a space as evidence of a command line; `startProgram.filePath` requires an
  absolute path, not a space-free one. A program field that does hold a command line is now split
  into executable and arguments. `runScript` remains for shell syntax a single process cannot
  express (pipe, redirect, command chaining) and for a value with no identifiable executable in it;
  both are named in the import report, as is a program given without a directory. Workflows
  imported before this release are unchanged — re-import to apply the new mapping.
- The "Calls →" pills in the editor status strip showed only their rounded ends in the light skins.
  Their outline was a 1 px ring on the outside of a box with a fractional height, so the top and
  bottom lines split across two device pixels and lost contrast against the near-white strip. The
  pills now have a fixed even height and draw the outline inside their own fill, in every skin.
- The designer canvas dot grid used a hardcoded 42 % black in every light skin, and the minimap
  mask carried two further colour literals. All three are design tokens now, declared for the light
  and dark bases, so the grid follows the active skin.

## [1.2.13] - 2026-08-23

Two views that a phone could not use, and a crash that only ever happened on one. NodePilot served
over a plain-HTTP LAN address is not a browser *secure context*, which removes `crypto.randomUUID`
— the AI chat page died on mount and the designer on the first node. Live-Ops and the AI chat then
got layouts a 390 px screen can actually carry.

### Added

- Live-Ops is usable on a phone. Below the `lg` breakpoint the Gantt timeline is replaced by a run
  list — a counter line, then stuck runs, then failures in a box of their own, then everything
  running with its full name and ticking elapsed time, then what just finished — and the departure
  board stacks each start over its workflow name. Failures get their own section rather than a
  colour among the successes because on a busy estate "just finished" is thousands of runs long:
  the newest ten are all green, and a counter saying "3 failed" would point at rows the list could
  never reach. Tapping a run opens the same drilldown as on a desktop, hosted as a full-height
  sheet, so cancel, retry, cancel-all and quarantine are all reachable from a phone. The timeline
  itself is unchanged and still what a desktop gets: measured at 390 px it left ~190 px of track,
  which draws a typical run as a 4 px sliver, and no lane-label width fixes that.
- System-alert source `audit-event` (category *Security*): the audit log is alertable in-product.
  A policy filters on the audit code, outcome, category, user, IP address or the redacted details
  JSON and delivers by email or webhook; presets cover failed logins, lockouts, break-glass sign-ins
  and privilege changes. An optional `actions` parameter narrows the scan server-side. Previously a
  failed login reached an operator only through the SIEM stream or aggregate Prometheus counters.

### Changed

- The AI chat page trims its empty state below the `lg` breakpoint: the subtitle, the source-badge
  row and the intro line are hidden, and four of the eight starter prompts are shown. Together they
  filled a phone screen before the first prompt, leaving the composer as the only thing a thumb
  could reach. On a desktop everything is unchanged.
- The system-alert evaluator no longer persists a policy-state row for an observation whose
  condition does not hold; non-matching observations used to leave one row each until the 90-day
  retention sweep.

### Fixed

- Opening the UI over a plain-HTTP address other than `localhost` — a phone pointed at the server's
  LAN IP, for instance — is not a browser *secure context*, and there `crypto.randomUUID` does not
  exist. The AI chat page crashed on mount with `crypto.randomUUID is not a function`, and the
  designer did the same on the first node, paste or snippet insert. Id generation now falls back to
  `crypto.getRandomValues`, which carries no such gate.
- The AI chat's empty state was centred with `justify-center`, which overflows a too-short scroll
  port on *both* sides — on a phone the icon, the heading and all but the last line of the intro
  sat above the scroll origin, unreachable, leaving a dangling "…so nothing changes." at the top.
  It now falls back to top-aligned once it no longer fits. Same fix in the designer's chat panel.
- On PostgreSQL every system-alert episode produced two delivery attempts: the episode start's
  100-ns ticks are part of the event key, but the stored timestamp comes back at microsecond
  precision, so the second dispatcher pass keyed the same episode differently. The episode start is
  now millisecond-aligned, which both database providers round-trip intact.

## [1.2.12] - 2026-08-22

Everything here is the SCOrch import, measured against a real 2016 export rather than against the
format the importer had assumed. Of 47 activities, 11 were usable and not one of the 147 Published
Data references was translated.

### Added

- The file-watcher trigger publishes `fileNameWithoutExtension` and `fileDirectory` alongside
  `filePath` and `fileName`. Both are trivially derived from the path — but not inside a `{{…}}`
  template, which has no expression language, so "name the output after the dropped file with a
  different extension" or "work in the folder it landed in" previously needed a script step for
  what is really just addressing the event. It is also what lets a SCOrch import map Monitor File's
  `FileName` (extension-less) and `Path` (the watched folder) instead of reporting them as having
  no counterpart.

### Fixed


- **SCOrch import, measured against a real export.** The importer was written against an assumed
  file format, and a real 2016 runbook showed how far that had drifted: of 47 activities only 11
  were usable, and not one of the 147 Published Data references was translated — every marker in a
  real export is written backslash-backtick, which neither rewrite pattern matched. Encrypted global
  variables were classified as plaintext for the same reason and imported with their ciphertext as
  the value.
- Activity mapping now uses the names and properties SCOrch actually writes. *Invoke Runbook* is
  `Trigger Policy` on the wire (a third of that runbook) and its child arguments were dropped;
  *Run Program* carries `Program`/`Parameters`/`StartupDir`, so every imported node had an empty
  path. *Query XML*, *Delete File*, *Delete Folder*, *Generate Random Text* and the file, folder,
  archive, text-file, WMI and power activities are mapped as well. A mapping that cannot fill a
  required setting now degrades to a placeholder instead of shipping a node that looks configured
  and does nothing, and placeholders are disabled — an enabled one let a half-translated runbook run
  green from end to end.
- Runbooks without a trigger of their own get one. NodePilot starts from trigger nodes, so a
  faithfully translated SCOrch runbook invoked by another runbook imported as something that failed
  on every run.
- On-success and on-failure links survive. SCOrch writes them with a bare GUID and an outcome *set*
  (`warning#failed`), both of which the parser rejected, so the links routing a runbook's failures
  came out unconditional. `does not contain` no longer maps to `contains`, which made an edge fire
  under exactly the opposite condition.
- Imported graphs keep their original arrangement. SCOrch's coordinates cannot be copied as they
  are - it draws small icons on a 75 px grid where NodePilot draws cards several times that size,
  so verbatim positions overlapped nearly everywhere and started off-canvas. The graph is scaled
  uniformly instead, which is a similarity transform: every distance keeps its ratio, so it is the
  same picture at a larger size. The factor is sized against the designer's default rendering - the
  icon view, where the label column sets the footprint - not against the card view, which spread the
  reference export over 6900x3000 with more air between nodes than the nodes were wide. It now lands
  on 3460x1500, small enough to take in at once. Where no scale works - activities sharing a
  position, or spaced too tightly for a usable canvas - the import reports it and falls back to a
  left-to-right layout.
- Sub-runbook calls follow their child through the rename an import may give it. SCOrch scopes
  runbook names per folder and NodePilot's are global, so a whole-estate export routinely holds two
  runbooks with the same name in different folders — one is renamed on the way in, while the call
  into it still carried the original name and resolved to the other one, or to nothing. Silently, at
  run time, in a workflow that looked correct. Calls are now matched to their child by the full path
  SCOrch stores, not by the last segment of it, and re-pointed at the name that was actually
  assigned; the report says which. A call into a runbook that is in neither the file nor NodePilot
  is reported too — only the import knows both halves of that.
- The SCOrch import accepts bodies up to 300 MiB, raised from 50. The XML reader's own document
  ceiling moves with it — it was pinned to the old 50 MiB and would have rejected anything past it
  as "Failed to parse XML" after the endpoint had already accepted the upload. The two limits live
  in different projects and are now held together by a test rather than by a comment. A whole-estate export is a single
  file and at a measured ~6.5 KiB per activity the old ceiling stopped at roughly 160 runbooks. The
  500-item cap on what one import may create is unchanged and now binds first.
- The folder tree an export carries is rebuilt instead of flattened. SCOrch files both runbooks and
  global variables in folders, and the importer read neither — every workflow landed in the one
  folder chosen at import time and every variable in the root, so a whole-estate migration arrived
  as a flat list to re-file by hand. Both trees are now recreated below the destination, with
  existing folders reused (matched ignoring case, so an import cannot produce `SCCM` next to
  `sccm`). Names over 120 characters are shortened and a tree deeper than NodePilot's five levels is
  merged into the deepest that fits, both reported. No new permission is involved: everything
  created sits under the destination the caller already needs edit rights on and inherits its
  access, and each new shared folder is audited like a hand-created one.
- The case-sensitivity warning names the comparisons it is about. SCOrch compares case-insensitively
  by default and NodePilot's `==` does not, so a branch that took there goes quiet here with no
  error anywhere — a bare count of affected nodes left the operator hunting for which ones.
- Imported links are drawn as curves rather than rectangular loops. Scaling a graph faithfully keeps
  every edge pointing the way it did, and that includes backwards: the designer routes a backward
  right-to-left edge as an angular U below both nodes, and because the offset is measured between
  ports rather than nodes, two activities in the same column trip it just by being a node wide. On
  the reference export that was 15 of 49 links, 13 of them stacked pairs, and clearing them by hand
  took five minutes of dragging. Such a pair now docks top-to-bottom, which fixes the edge without
  moving either node; a link no dock can help has its target nudged right until the edge reads
  forward. Rows are never touched, a genuine loop back to an earlier step keeps its loop so it still
  stands out, and disabled links count too - they are drawn, so they are part of the picture. The
  reference export comes out with none of its 49 links angular, on the same 3460x1500 canvas.
- The import report says what the translation lost: references to fields the target activity does
  not publish, references across parallel branches, remote steps without a target machine, dropped
  run-as accounts, approximated schedules and links that ended up unconditional.
- Values a step writes to the bus at run time are recognised. The check asked the static activity
  catalog what a step publishes, which for a runScript is only its exit code, so every reference to
  a value a script produced was reported as broken. Link conditions are checked as well — a filter
  reading a value its source never publishes makes the edge silently never match.
- *Compare Values* becomes a `decision` instead of a `log`, and the links reading its result are
  re-pointed at the decision's case. As a log it published nothing those links could read, so every
  branch behind a comparison was dead — eleven of them in the reference runbook.
- Published-data field names are translated where the two products name the same value differently
  (`Query XML`'s `queryResult` is `xmlQuery`'s `result`). Only the exact equivalents are mapped:
  SCOrch's `Monitor File` publishes the watched folder and the extension-less file name, and
  NodePilot has neither, so those stay reported rather than bent onto the nearest-looking name.

## [1.2.11] - 2026-08-21

The release 1.2.10 should have been. Everything below was on `main` while 1.2.10 was the only
download, including an unlicensed image in the shipped bundle, an SSRF bypass, three desktop
first-run blockers, and the two release assets the deployment guide tells people to verify against.

### Added

- **The documentation website is published** at <https://www.nodepilot.run/> and is now
  **bilingual** — all 42 pages exist in English and German, with the language in the route
  (`#/en/…`, `#/de/…`), a language switcher, browser-language detection, and search over the active
  language. A parity test fails the build if a page or navigation title is added in only one
  language.
- `SECURITY.md` with a private vulnerability-reporting path, supported versions, and an explicit
  scope section naming the behaviours that are intended by design (operator trust, the localhost
  bypass, self-signed release signing) so they are not reported as findings.
- `CODE_OF_CONDUCT.md`, `CHANGELOG.md`, `RELEASING.md` and `.github/CODEOWNERS`.
- A release checklist (`RELEASING.md`) covering the two things that actually went wrong before: the
  publisher certificate silently stopping after 1.2.8, and the npm manifests drifting from the
  product version.
- The publisher certificate and the deployment scripts are now build outputs covered by
  `SHA256SUMS` rather than manual uploads — the verification path the deployment guide describes
  can be followed end to end.
- A desktop-installer troubleshooting guide (`docs/desktop-troubleshooting.md`), in English.
- The desktop build asserts the bundled PostgreSQL major version by reading it out of the binary; a
  17.x payload used to produce an installer that failed against every existing database.
- The desktop installer's shortcut is now an opt-out task rather than unconditional.

### Fixed

- **Desktop first run under a separate admin account.** The setup token was written to the elevated
  account's profile while the app looked in the interacting user's, so anyone installing with
  different admin credentials — the norm in managed environments — reached a login form for an
  account that did not exist, with no documented way out.
- A failed desktop provisioning step no longer reports success; the installer surfaces the error and
  names the log.
- The SSRF guard treats the unspecified addresses `0.0.0.0` and `::` as loopback. They are a plain
  spelling of the local host that `IPAddress.IsLoopback` does not recognise, so
  `http://0.0.0.0:5000/` walked straight through `RestApi:BlockPrivateNetworks`.
- 56 broken relative links across `docs/`, and the version placeholders in the deployment guide that
  told readers to download files that never existed under that name.
- The three npm manifests carried 1.2.5 while the product was on 1.2.10, so "Programs and Features"
  and the executable's file properties disagreed. A parity test now enforces all four version
  sources.
- The schedule preview reads a five-field Unix cron the way the user means it. Shorter expressions
  were padded from the wrong end, so the seconds default landed last instead of first and
  `20 15 * *` previewed as "every second". Fixed by cron-parser 5.10.0 and pinned by two tests —
  every existing case used six or seven fields, which is why it stayed invisible.

### Changed

- The README is a front door again: 1,428 lines down to about 540. The feature inventory it carried
  duplicated the documentation site and is replaced by links to it; the SCOrch import path, the
  strongest reason for a System Center Orchestrator user to look at this at all, moved from
  undocumented to a section of its own.
- Documentation aimed at people outside the project is English throughout — the deployment scripts'
  READMEs, the antivirus-exclusion handover document, the HA guide.
- Documentation for the SmartScreen prompt a downloaded installer raises: why it appears
  (Mark of the Web plus a self-signed publisher with no reputation), how to verify the checksum and
  the certificate thumbprint before dismissing it, and why unblocking a ZIP has to happen before
  extraction. Covers the README, the deployment guide, `docs/av-exclusions.md` and the
  documentation site.
- The Windows Server walkthrough exists once, on the documentation site. Two full walkthroughs had
  drifted: the deployment guide's database chapter was SQL Server end to end while PostgreSQL — the
  default provider — got one sentence. The guide keeps what only it does: verifying the artifact
  against its checksums and publisher, SmartScreen, building it yourself, and troubleshooting.
- Every getting-started link in the README points at Installation rather than Quick start, which
  lists a running instance as a prerequisite.
- PowerShell SDK 7.6.5 — it ships inside the artifact — plus frontend and documentation-site
  dependency updates.
- A pull request that touches only Markdown or documentation images skips the frontend, desktop and
  E2E jobs. Backend and the documentation site still run: Markdown is an input to both, and a blunt
  `paths-ignore` would have let through exactly the README breakages CI has caught.

### Removed

- Two easter eggs and the image one of them shipped in every build.
- The public roadmap no longer names file and class locations for open security work.

## [1.2.10] - 2026-08-16

### Fixed

- `np` reaches the machine PATH again. The tools-directory literal in `Install-`, `Update-` and
  `Uninstall-NodePilot.ps1` was split across two lines, so the string carried a real newline,
  `Test-Path` rejected the resulting path, and the surrounding `catch` downgraded that to a warning
  — install and update both finished green with no PATH entry. Present in 1.2.8 and 1.2.9. The
  clients themselves were never affected; `np.exe` and `nodepilot-mcp.exe` land under `tools\`
  regardless.

### Changed

- The deployment template contract check pins the directory literal on one line in all three
  scripts. It previously asserted only that each script calls the shared PATH helper, which a
  mangled argument satisfies.

## [1.2.9] - 2026-08-16

### Fixed

- A `manualTrigger` parameter declared with a default now seeds `{{manual.NAME}}` when the caller
  omits it, instead of failing the step. The engine fills the run's inputs from the declared
  defaults before the execution row is written, so the recorded input is what the run saw and a
  retry replays the same values. A supplied value still wins; a parameter declared *without* a
  default stays absent and a reference to it still fails loudly.

### Changed

- `analyze_workflow` has one implementation in `NodePilot.Core` backing both the AI chat and the
  MCP tool. The two copies had drifted: `cycle` was an error on one side and a warning on the
  other, the chat copy flagged `missing-target-machine` on `runScript` and `waitForCondition`
  (valid under the localhost bypass) and did not know unresolvable `{{...}}` references at all. A
  parity test now guards the mirror against the canvas linter. `unknown-activity-type` is no longer
  reported separately — the structural pre-check already names the node index and the offending
  type.

## [1.2.8] - 2026-08-16

Found on a real 1.2.6 installation during an end-to-end test of the API, engine, CLI and MCP
server. Every item has the same shape: the run reported success while doing the wrong thing.

### Added

- `np` and `nodepilot-mcp` ship in both installers: `<install>\tools\np\np.exe`, added to the
  machine PATH by install and update and removed on uninstall, and
  `<install>\tools\mcp\nodepilot-mcp.exe`, which `.mcp.json` points at. The desktop package ships
  them self-contained.

### Fixed

- `{{manual.NAME}}` resolves. The resolver had no pattern for the trigger namespace — the name
  after the dot is user-chosen, not one of the four fixed step tails — so the placeholder survived
  untouched *and* slipped past the unresolved-template check, which scans step patterns only. An
  unknown trigger input now fails the step with its own diagnostic.
- A cross-branch reference no longer depends on which branch finishes first. The gate asked whether
  the referenced step had already produced a value, which made it a race: fatal when the sibling
  had finished, tolerated when it was still running, in which case `$wert = {{sibling.output}}`
  reached PowerShell verbatim and the step reported success. Membership now comes from the graph.
- Unmatched `/api` paths answer `404 application/problem+json`. The SPA fallback claimed anything
  no endpoint matched, so a typo, a moved endpoint, or a route parameter failing its type
  constraint returned `200 text/html` with the SPA bundle.
- `analyze_workflow` reports unresolvable template references. The check existed only behind
  `find_unresolved_references`, so the tool agents actually call answered `ok` for a workflow that
  fails on its first run.
- Two activity-reference entries described a shape the executor rejects:
  `wmiQuery.captureProperties` needs a JSON array, and `startProgram.filePath` needs an absolute
  local path.

## [1.2.7] - 2026-08-16

### Fixed

- The Add/Remove Programs entry names the directory NodePilot is actually in. `/ANSWERFILE` skips
  the wizard's directory page, so Inno's `{app}` kept its default while the installer went to the
  answer file's `installPath`. `InstallLocation` is now corrected from the installation marker.
- Installing from the ZIP over a setup installation no longer leaves an entry that cannot be
  removed. The GUI setup keeps its uninstaller inside the install directory, which
  `Install-NodePilot.ps1` empties; the dead entry is now removed, and only when its uninstaller
  lived in the emptied directory and is really gone.
- `Update-NodePilot.ps1` refreshes the installation marker, so a script-driven update is visible to
  the setup wizard's mode page instead of leaving `Version` naming the last install.

## [1.2.6] - 2026-08-15

Field test on a lab server: a real uninstall, every answer-file combination the machine could
express, then 174 imported workflows executed.

### Fixed

- An unattended install no longer skips provisioning on a host that already has NodePilot.
  `/ANSWERFILE` never shows the mode page, but the mode was read from that page's default, so a
  file saying `"mode": "install"` was treated as an update and every `provisioning.*` key was
  accepted, validated and then ignored.
- Database provisioning is given the certificate host name. `database.sqlCertificateHostName` now
  reaches the provisioner, so `localhost` against a SQL Server whose certificate names the FQDN no
  longer fails with "The target principal name is incorrect".
- A failed provisioning stops an unattended run and says why, reading the result out of
  `provision.ini` the way the readiness page always has.
- The uninstaller removes the installation, not just the record of it. `serviceName`, `installPath`
  and `dataPath` are read back from the installation marker instead of using the wizard defaults,
  and `/PURGEDATA=1` reaches the right directory.
- A `waitAny` or `waitNofM` junction no longer fails the run it just completed correctly. Branches
  built from `runScript` had their cancellation converted into an ordinary failed step; remote
  (WinRM) branches are covered too, and a genuine timeout remains a failure. This also corrects
  `GET /api/workflows/{id}/coverage`, which now counts junction-race cancellations as skipped
  rather than failed.
- Long Active Directory passphrases are no longer rejected before the LDAP bind (#209).
- A client-side wildcard route no longer covers literal endpoint routes (#210).

## [1.2.5] - 2026-08-15

### Security

- External trigger keys are scoped per key. `X-Api-Key` is matched against SHA-256 hashes under
  `ExternalTrigger:Keys:<id>`, each with its own GUID-only `AllowedWorkflowIds` list. The whole
  `Keys` map is taken atomically from the highest-priority provider that declares it, so
  `Keys: {}` revokes lower-priority keys instead of merging with them. Legacy `ApiKey` is inert
  without its own scope list.
- Historic workflow definitions are protected at rest: `WorkflowVersions.DefinitionJson` is stored
  as an opaque envelope rather than plaintext, decrypted on read through authorised API paths.
  Legacy plaintext rows stay readable during a rolling upgrade.
- Desktop key rings fail closed — an exposed key ring aborts the boot instead of running with
  weakened protection — and the desktop data root is read-restricted.
- Hardened production publish and tightened desktop data ACLs.
- Read-only agent SQL rejects dynamic XML exporters (`query_to_xml` and relatives), which take
  their target as a string and so defeat identifier-based checks, and PostgreSQL `U&"..."` escaped
  identifiers, which spell a protected column name without writing it.

### Changed

- CLI and MCP share one session state: the API returns `ExpiresAt`, tokens rotate proactively,
  refresh runs as a single flight, and an expired session is reported as an explicit re-login state
  instead of a generic failure. A cross-process lock plus atomic replacement keeps the shared DPAPI
  session file consistent between both clients.
- The workflow editor tracks a save revision, so an edit made while a save is in flight is no
  longer silently dropped by the response that lands afterwards.
- Orchestrator runbook import brings global variables along. An existing variable of the same name
  is never overwritten.
- LLM `MaxTokens` ceiling raised from 128k to 1M.
- System settings tabs are grouped by topic; the LLM outbound-proxy block moved into a disclosure
  panel.
- Live Ops timeline: bounded lane height, shrinking label column, and window coverage backed by
  real runs.

## [1.2.4] - 2026-08-11

### Fixed

- An install could fail at the first service start because of an ACL left behind by an *earlier*
  installation that ran under a different service identity: the trusted set for the directory
  holding the JWT signing key includes the identity the service actually runs as, so A's leftover
  ACE is a stranger with write access once the service runs as B. The installer now asks the
  directory the same question the service will, using the same rule and SIDs, immediately after
  applying the ACL and **before the artifact is extracted**; it repairs and re-checks once, then
  stops. The security check itself is unchanged.
- The rejection message names the culprit — `…to DOMAIN\account (S-1-5-21-…)`, or the bare SID with
  *account no longer exists*, which is what `icacls` needs to remove it — instead of "an untrusted
  principal".

## [1.2.3] - 2026-08-11

### Changed

- Reaching an LLM endpoint no longer shares the model's answer budget. Name resolution (15 s), the
  TCP connection (15 s) and the TLS handshake (30 s) have their own deadlines and their own message
  prefixes (`LLM endpoint DNS:` / `TCP:` / `TLS:`); TCP distinguishes dropped from refused and
  lists the addresses tried, and the certificate case names the **machine** trust store.
  `TimeoutSeconds` is now purely an answer budget, so an unreachable endpoint fails in seconds
  rather than after minutes of blaming the model. No new configuration key.
- Resolved addresses and per-stage timings log at `Debug` under `NodePilot.Ai.LlmConnect`, which
  can be raised on its own via `Serilog:MinimumLevel:Override`.

### Fixed

- The settings **Test connection** button kept only the generic "An error occurred while sending
  the request" and discarded the inner exception, which is where the stage or the certificate error
  lives. It now shows both.

## [1.2.2] - 2026-08-11

### Added

- `Llm:Proxy` — one outbound proxy block covering every LLM call, including both chats, script and
  workflow generation, the `llmQuery` activity and the settings probe. Keys: `Mode`
  (`Off` / `System` / `Custom`), `Address`, `BypassList`, `Username` / `Password`,
  `UseDefaultCredentials`. The LLM `HttpClient` hard-coded `UseProxy = false`, so on a network
  where outbound traffic only leaves through a proxy every AI call ran into its timeout, with no
  configuration key and no workaround short of a code change. It stays hot-reloadable:
  `LlmConfiguredProxy` implements `IWebProxy` and resolves the live configuration per request
  rather than binding into the `SocketsHttpHandler`. `Mode: Off` is byte-for-byte the previous
  direct connection.

### Changed

- The server updater announces `Extracting artifact` before it expands, instead of sitting on a
  motionless bar for minutes while signature verification, extraction and the first hash pass ran
  with nothing to display.
- Extraction moved from `Expand-Archive` to `ZipFile.ExtractToDirectory` — measured faster
  everywhere, though the margin varies by machine. Equivalence was verified rather than assumed,
  and zip-slip is still rejected.
- `docs/av-exclusions.md` documents `%TEMP%\nodepilot-artifact-*`, the directory a real-time
  scanner turns into the dominant cost of an update.
- The prerequisites page got room for the remediation box, which had been clipped to about one line.
- Bundled runtime moves to ASP.NET Core 10.0.11 from 10.0.10, pinned by hash in a committed lock
  file.

## [1.2.1] - 2026-08-09

### Fixed

- Trigger configuration is parsed once, in `NodePilot.Core/Triggers`, by both the node executor
  behind the manual sample run and the background source that actually fires. Nothing had compared
  them and they had drifted, silently: an event-id filter set in the designer was ignored by the
  live listener, the poll loop read `intervalSeconds` while the designer, docs and node executor
  wrote `pollingIntervalSeconds`, and `messagePattern` existed only on the listener. Nothing was
  taken away — `intervalSeconds` remains a documented alias, the 30-second default is unchanged, a
  missing `logName` defaults to `Application`, and a configured `AllowedLogs` list extends the
  defaults on the manual path instead of replacing them.
- Three shipped lockfiles carried corrupt data: cutting 1.1.2 replaced every `"version": "1.1.1"`
  in the tree, so six transitive entries declared a version that does not exist and did not match
  the tarball they resolved to, breaking `npm ci`.
- Every download instruction named `SHA256SUMS.txt`, which the build has never emitted — it emits
  `NodePilot-<version>.SHA256SUMS.txt`. The contract check now pins the exact filename across all
  seven guides that name it.
- The deployment guide presented importing the publisher certificate as a prerequisite for the
  artifact check. It is optional and unrelated: the installer pins the thumbprint passed on the
  command line and builds no chain (ADR 0012).
- `performance-improvements.md` presented its numbers as the live configuration, although
  `Performance:ManualTuning` defaults to `false` and the effective values are derived from detected
  hardware at boot.
- The heatmap axis-ordering fix from the SonarQube sweep gained the regression test it shipped
  without.

### Added

- `np settings effective-sizing` — `GET /api/admin/settings/effective-sizing` had a frontend client
  only, so "what is this host actually sized to?" could not be answered without a browser, and
  `np settings get Engine` answers it wrongly under automatic tuning. Each resolved value is shown
  next to the constraint that produced it (`Cpu`, `Ram`, `Floor`, `Ceiling`, `Manual`). The docs
  site gains a Performance page covering the formulas, floors and ceilings.

### Security

- Security-audit follow-up: install-directory ACLs, log redaction, pre-auth request limits, SignalR
  connection scoping and HSTS header ordering, plus an API pipeline smoke layer that pins auth
  gating, the role matrix and CSRF behaviour at the request level.

### Changed

- `TriggerContractParityTests` fails the build if either runtime reads a key the reference does not
  document. The reference also stopped mis-describing `databaseTrigger`, which fires on a sentinel
  change — the first column of the first row — not once per returned row.
- The Live-Ops page gained a manual test plan entry derived from what its Playwright spec asserts,
  with the retry path explicitly marked as not automated.
- Dependency updates across all three npm trees and the NuGet graph.

## [1.2.0] - 2026-08-07

The first release that keeps running when something underneath it stops. Also carries the 1.1.2
setup fixes, which only ever shipped as a server installer attached to the 1.1.1 release.

### Added

- Database availability breaker (ADR 0011). A wedged database used to wedge the process: every
  `DbContext` carried `EnableRetryOnFailure(5)` over a 120-second command timeout, and token
  validation ran ahead of every authenticated request, so *every* request burned roughly twelve
  minutes — while the header's status pill polled `/healthz/live`, which is 200 by design. A
  process-wide breaker now owns that state under one rule: after boot, only the recovery probe may
  publish `Available`; interceptors may only degrade. The API answers `503 DATABASE_UNAVAILABLE`
  with `Retry-After` immediately, background services park instead of throwing, the engine pauses
  before starting a new step rather than finalising a failed one as succeeded, and recovery is
  automatic after two clean reads. A command timeout never opens the breaker directly — a slow
  query is not an outage; it only arms the probe.
- Health surface: `/healthz/ready` fails fast for a load balancer, `/healthz/database` always
  answers 200 with a status the SPA renders as a banner and a traffic light.
- Trigger self-healing. `ITriggerSource` answers `Health`, contractually a pure in-memory read
  because the orchestrator evaluates it for every trigger in its five-second pass. An unhealthy
  source is evicted and routed back through the existing registration path, which retries with
  exponential backoff up to five minutes, indefinitely — so a `fileWatcherTrigger` whose UNC share
  went away resumes when the share returns, instead of staying dead until a restart. A
  `FileSystemWatcher` cannot be re-armed in place, so a fresh instance is created; a buffer
  overflow is deliberately not a fault.
- `trigger-unhealthy` system-alert policy, firing past 60 seconds, so a registration that keeps
  failing is no longer silent while a drop folder goes unwatched.

### Fixed

- A first installation no longer fails after nine green prerequisite rows. `Install-NodePilot.ps1`
  verifies the artifact signature against the pinned, self-signed publisher; the readiness page had
  no row for the signer and the wizard wrote `trustArtifactSigner: false` as a constant, so the
  remedy could not be reached from the interface at all.
- The trust decision is now unnecessary: chain validation is dropped, since it only confirmed what
  the thumbprint pin already established, at the price of a permanent machine-wide change. What it
  enforced is now explicit — KeyUsage must permit signing, EKU must be code-signing, validity
  checked against the signing time.
- 32-bit .NET hosts are reported red by path and architecture. NodePilot ships as win-x64, and a
  machine whose only `dotnet.exe` was 32-bit passed the runtime row and then failed to start the
  service. The pre-flight reads the machine type out of the PE header, because `dotnet --info` is
  localised.
- AI buttons render only when there is an LLM. The designer assistant, the script-editor generate
  button and the AI workflow generation button rendered unconditionally and failed with a 503 when
  no endpoint was configured; all three are gated on a shared capability query, and the
  script-editor button is hidden for Viewers to match its Admin/Operator endpoint.
- `waitForCondition` can probe localhost. The `httpOk` probe ran through the `restApi` SSRF guard
  before consulting its own allow-list, so the shipped `["localhost"]` default was inert on every
  non-Development instance. The probe path has its own validation; link-local and cloud-metadata
  addresses stay blocked for both probe types.
- The 1.1.2 setup fixes: the empty-certificate-field fix, fix checkboxes that had no clickable
  place on the page, and a setup log that narrated steps it had not taken.
- Locale-dependent formatting is routed through one module, so dates and numbers no longer differ
  between components.

### Changed

- Coherence pass with no user-visible trace: controller DTOs moved out of controller files, folder
  RBAC routed through one authorization gate, LLM error mapping and the agentic tool loop
  deduplicated, scheduler telemetry names and the DPAPI session entropy single-sourced, and
  `ExternalIdentityResolutionController` removed. Three new guard tests pin the dependency
  direction, endpoint parity across API/CLI/MCP, and the deployment template grammar. Coverage now
  has exactly one authoritative gate, in CI.

### Security

- `nanoid` to 3.3.18 across all three npm trees (GHSA-2v37-7h3g-55p8, build-time only) — a lockfile
  refresh, since the range that pulls it in already allowed the fixed version.

## [1.1.1] - 2026-08-05

### Fixed

- The TLS page accepts an empty thumbprint field, meaning what it has always meant in an answer
  file: *I do not have one yet*. It previously demanded exactly 40 hexadecimal characters while its
  own error box told you to leave the field as it is if you wanted the next page to create a
  certificate for you — so on a machine with no certificate at all, the only route to the offer was
  to invent a thumbprint. The prerequisite page now reports "No certificate selected" and offers to
  create one, offered rather than pre-ticked. Nothing was loosened: a thumbprint you do type is
  still checked, and the certificate row still blocks the install until something real is in
  `LocalMachine\My`.
- The documentation site's installation page described only the ZIP and the PowerShell scripts,
  while its own comparison table already promised an installer.
- The README told readers to pass `-DesktopSigningCertificateThumbprint` to
  `Build-DesktopInstaller.ps1`, which has no signing parameter; signing happens in
  `Build-Artifact.ps1` via `-InstallerSigningCertificateThumbprint`, before the checksums are
  written.

## [1.1.0] - 2026-08-05

### Added

- **NodePilot-Server-Setup** — a signed GUI installer for the Windows service. Installing the
  1.0.1 artifacts still meant reading the deployment guide, creating a SQL login by hand, granting
  the service account access to a certificate's private key, and getting a dozen
  `Install-NodePilot.ps1` parameters right on the first try. The setup runs those same scripts and:
  - checks the host first and says why — administrator rights, ports (naming HTTP.SYS when the
    kernel, not IIS, holds 443), the .NET runtime, the TLS certificate, the service account, and
    whether the database is reachable — changing nothing until every blocking item is green;
  - creates the database access it needs (SQL Server login and database with `db_owner`;
    PostgreSQL role and database from superuser credentials), skipping what exists and naming the
    missing privilege when it may not proceed;
  - picks the certificate from a list rather than asking for a thumbprint — expired blocks, a name
    mismatch is an overridable warning, because split-DNS deployments are legitimate;
  - grants the private key to the service account, sets ACLs and the firewall rule, installs and
    starts the service, and waits for `/healthz/ready`;
  - shows the setup token and the external-trigger API key on the finish page, the only place they
    are ever shown;
  - runs unattended for SCCM or GPO
    (`/VERYSILENT /SUPPRESSMSGBOXES /ANSWERFILE=answers.json`), where the answer file can create
    the first administrator and seed from a configuration backup;
  - upgrades in place, keeping the existing configuration, with the service down for roughly half a
    minute.

### Fixed

- Changing the service identity no longer bricks the installation it replaces. Installing over an
  existing instance under a different account (LocalSystem to gMSA) left the identity-bound secrets
  readable by nobody; they are handed over to the new identity, and a failed switch rolls the
  directory ACL back instead of leaving a half-migrated install.
- An update leaves the service running. It used to stop the service and hand it back stopped.
- The uninstaller waits for the service process instead of orphaning a still-running one.
- The service waits for its database at boot rather than crash-looping past it, in both the server
  and desktop postures.
- `AllowedHosts` derived from the public hostname no longer excludes `localhost`, which broke the
  installer's own health probe.
- Registry ACLs are addressed by path, not by a literal that drifted.
- The global query-error toast no longer fires every fifteen seconds while a background refresh
  retries.

### Changed

- The installer pre-flight was extracted so it can run without side effects, so the wizard and the
  scripts check the same way. The setup's PowerShell adapter and the deployment templates gained
  contract tests.

## [1.0.1] - 2026-08-02

The first release you can actually download — `v1.0.0` shipped as source only, so both product
install paths started with "build it yourself".

### Added

- Release artifacts: the desktop installer, the server ZIP with its `.manifest.json` and detached
  `.p7s`, a `SHA256SUMS.txt` covering everything a build produced, and the public signing
  certificate.
- One command produces both shipping targets under one version
  (`Build-Artifact.ps1 -IncludeDesktopInstaller -PgBinariesPath <pgsql>`). Two scripts previously
  wrote to two directories with two hand-typed version strings and had already drifted apart;
  missing Inno Setup or Postgres binaries now skip the desktop step with a warning instead of
  failing the run.
- `docs/av-exclusions.md` — antivirus exclusions as a hand-off list for a security team. The
  service spawns PowerShell and runs generated scripts out of `%TEMP%`, and nothing said so.
- The OpenAI Responses API dialect for the LLM stack, hardware-adaptive engine sizing, the Live-Ops
  run-density strips, and the AD SSO lab harness with Kerberos field-test results, among the 130
  commits merged since `v1.0.0`.

### Changed

- The product version has one declaration (`Directory.Build.props`) instead of five, and
  `np --version` reads it from the assembly rather than a literal — which is why it used to answer
  `1.0.0` indefinitely.
- `np` and the MCP server are installed with `dotnet publish` plus a `PATH` entry. They were
  documented as `dotnet tool install -g` installs, which never worked: `PackAsTool` rejects the
  `net10.0-windows` target these projects inherit, so `dotnet pack` fails outright. The dead csproj
  properties that made the wrong instructions look plausible are gone.
- Backend line coverage raised to 89%, and the test suite moved to xunit.v3.

### Fixed

- `dotnet run` binds port 5000, the port every doc and the Vite proxy already assumed;
  `launchSettings.json` said 5068, so a plain `dotnet run` produced a backend the frontend never
  talked to.
- An unreachable database fails with a message naming the provider, server and database instead of
  an unhandled provider stack trace. The password is never part of that message.
- `appsettings.Development.json` no longer carries a developer's checkout path.
- Local logins are enabled in Development. The `BreakGlassOnly` production default silently
  rejected every additional local user a developer created.
- A WinPSCompat session leak in the in-process runspace pool.
- The installer warns when the host is not domain-joined, where its Domain-profile firewall rules
  apply to no active profile.
- Inno Setup is found in its per-user install location, not just under Program Files.

## [1.0.0] - 2026-07-21

### Added

First public release — agentless Windows workflow orchestration over WinRM, a modern, open
replacement for Microsoft System Center Orchestrator. Design, schedule, debug and observe
multi-step automation in the browser, with no agents on the targets.

- Visual workflow designer (React Flow) with live execution status and a step debugger
- 27 activity types and 6 triggers, sub-workflows, per-step retries, conditional edges
- Agentless remote execution via WinRM / PowerShell SDK
- Scheduling (Quartz), webhooks (HMAC), file, database and event-log triggers
- REST API, `np` CLI, and an opt-in MCP server for AI-driven workflow editing
- JWT auth (Admin / Operator / Viewer), audit log, alerting, system backup and restore
- PostgreSQL or SQL Server; optional HA, LDAP / Windows SSO, ECS/SIEM logging
- Licensed under Apache-2.0

[Unreleased]: https://github.com/Sev7eNup/NodePilot/compare/v1.5.7...main
[1.5.7]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.5.7
[1.5.6]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.5.6
[1.5.5]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.5.5
[1.5.4]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.5.4
[1.5.3]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.5.3
[1.5.2]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.5.2
[1.5.1]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.5.1
[1.5.0]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.5.0
[1.4.4]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.4.4
[1.4.3]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.4.3
[1.4.2]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.4.2
[1.4.1]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.4.1
[1.4.0]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.4.0
[1.3.0]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.3.0
[1.2.26]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.26
[1.2.25]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.25
[1.2.24]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.24
[1.2.23]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.23
[1.2.22]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.22
[1.2.21]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.21
[1.2.20]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.20
[1.2.19]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.19
[1.2.18]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.18
[1.2.17]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.17
[1.2.16]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.16
[1.2.15]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.15
[1.2.14]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.14
[1.2.13]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.13
[1.2.12]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.12
[1.2.11]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.11
[1.2.10]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.10
[1.2.9]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.9
[1.2.8]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.8
[1.2.7]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.7
[1.2.6]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.6
[1.2.5]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.5
[1.2.4]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.4
[1.2.3]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.3
[1.2.2]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.2
[1.2.1]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.1
[1.2.0]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.2.0
[1.1.1]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.1.1
[1.1.0]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.1.0
[1.0.1]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.0.1
[1.0.0]: https://github.com/Sev7eNup/NodePilot/releases/tag/v1.0.0
