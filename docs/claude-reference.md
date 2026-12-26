# Technical Reference

This reference records the runtime contracts to keep in mind when changing NodePilot.
Working rules are in [CLAUDE.md](../CLAUDE.md), decisions in the [ADRs](adr/), and
usage in the [Designer overview](workflow-designer-features.md).

## Activities and script execution

Activity types and their inputs are defined in the [configuration catalog](../src/NodePilot.Core/Activities/Embedded/activity-config-reference.json).
The [activity reference](../src/nodepilot-docs-ui/content/en/activities-reference.md)
describes their use. New types are discovered through `IActivityExecutor`.

`runScript`, `waitForCondition`, `xmlQuery` and `jsonQuery` are hybrid: without a target machine they run
on the API host, with a target machine over WinRM. For `xmlQuery` and `jsonQuery` the file is read where
the step executes; UNC paths stay rejected everywhere.

### runScript: execution location

With a non-local machine or a credential, `runScript` uses the managed WinRM path.
Without a machine, or on loopback without a credential, it runs locally on the API
host. `engine: auto` starts user scripts in Windows PowerShell 5.1. Built-in
activities use the in-process pool locally.

On the WinRM path, `runScript` and custom activities pass resolved values as PowerShell
arguments (`RemoteScriptArguments`) instead of script text and bind only what the script
references. Dynamic access (`$Params[$name]`, `$Params.Keys`, `Get-Variable` with an
expression) still binds every non-global value but never a global, so a global the script
does not name literally is unavailable remotely; local execution still binds it.

`Engine:MaxCapturedOutputChars` caps the output collected during one script execution
across all streams at 16,777,216 characters in total (positive value, restart required).
The default leaves room for the two `startProgram` outputs, each capped at 1 MiB,
including JSON escaping. Smaller values limit that activity accordingly as well.
The shared limit applies to process, runspace and WinRM execution. Exceeding it
ends the step with an output-limit error; later truncation of stored results is
independent of this. Process pipes keep being drained after the limit is reached.

Remoting that a local script sets up itself lies outside the managed WinRM
connection. It loses that connection's credential binding, target mapping,
telemetry and transport hardening. The script must manage and clean up its
connections itself.

The in-process pool uses the PowerShell SDK with bundled modules. Implicit
Windows PowerShell compatibility is disabled. Compatibility sessions the script
creates explicitly belong to the script. With `engine: runspace`, PowerShell
processes started through `cmd`, `Start-Process` or `Process` can inherit the
module path modified by the SDK. A direct `& powershell.exe` call handles that path itself.

`config.isolated: true` runs local scripts in their own process with a Windows
Job Object. `memoryLimitMb` and `maxProcesses` limit its resources.
Remote execution does not use this local isolation.

Error records decide script success. `successExitCodes` adds an exit-code check.
A script's own `exit N` is observable on the process path, not in the runspace
pool. Parse errors stay errors in both cases.

## Variables and control flow

A step sees only the results of its graph ancestors. Missing results stay
unresolved, even if another parallel branch has already finished.
A new variable namespace needs its own parser and resolver support.

| Expression | Meaning |
|---|---|
| `{{step.output}}`, `{{step.error}}` | Standard and error output. |
| `{{step.success}}` | Success as a string. |
| `{{step.param.name}}` | Published parameter of this step. |
| `{{globals.NAME}}` | Global variable. |
| `{{manual.NAME}}` | Trigger or call parameter. |

`outputVariable` can replace the step ID. An unqualified `$name` in the script
is bound only when there is exactly one publisher. Variables the script assigns itself
appear as `param.*`; passed-through variables and PowerShell automatic variables do not.
Templates are already quoted inside scripts: use `$x = {{step.output}}`.

Only active triggers are workflow roots. Missing triggers make the execution
fail. Multiple incoming edges require a junction. Invalid conditions are rejected
on save and publish. A missing variable value satisfies no condition, not even
under NOT. Details: [ADR 0006](adr/0006-trigger-only-workflow-roots.md),
[ADR 0013](adr/0013-explicit-junction-fan-in.md) and [ADR 0015](adr/0015-fail-closed-edge-conditions.md).

## Triggers and child workflows

Each trigger type has a node executor in Engine and a background source in Scheduler.
Both read only the keys in the configuration catalog; `eventLogTrigger` and
`databaseTrigger` also parse through a shared settings class in `Core/Triggers/`.
The fileWatcher filter defaults are spelled `*.*` and `*`; both match every file.

Trigger liveness: on every scan the orchestrator reads each source's in-memory `Health`.
An unhealthy source is evicted and registered again; failed registrations retry with
a backoff that doubles up to 5 minutes. The `trigger-unhealthy` system alert reports
triggers stuck in that state, and also a registered `databaseTrigger` whose last two or
more polls failed; such a source keeps polling and is not re-created.

Event data appears under `manual.*` and as parameters of the trigger.
`databaseTrigger` reacts to a change of the sentinel value. The trigger scan runs
every 5 seconds. Downtime is not replayed as events afterwards.

`startWorkflow` can call any enabled workflow. `parameters` become `manual.*`.
With `waitForCompletion=true` the caller waits and takes over the
`returnData` output. The maximum call depth is 10, including `forEach`.
The shared slot management is described in [ADR 0018](adr/0018-active-subworkflow-capacity.md).

The derived contract considers active `manualTrigger` and `returnData` nodes.
Multiple return nodes do not guarantee every declared output: the last complete
JSON value written wins. Conflicts between input declarations are flagged,
`required` is merged. Reserved outputs such as `__executionId` and `__status`
are set by the engine itself.

Without folder Edit, input defaults are masked in the contract view; at runtime
the real values apply. Name resolution prefers an exact-case match, then a unique
case-insensitive match. Ambiguous names are rejected. Security-protected external
routes can hide this rejection as a 404.

## Execution and concurrency

`Workflow.MaxConcurrentExecutions` allows 1 to 1000, or `null` for unlimited.
All start paths share the counter. Dispatch jobs stay `Pending` at the limit,
synchronous child calls wait. `PUT /concurrency-limit` requires the field
`maxConcurrentExecutions`, even when it is `null`. The limit is part of neither
the graph save nor versioning, and a graph rollback does not change it.

Local scripts run one PowerShell process each. `Engine:ExperimentalMode` (default off, read at
startup, `PerformancePlan.ExperimentalMode`) switches two things together: the host starts with
the same command line for every script (script path in `NODEPILOT_SCRIPT_PATH`), and the
processes are bounded by the script process limit (`PerformancePlan.MaxScriptProcesses`,
`Engine:MaxScriptProcesses`). Off, local scripts start as they did up to 1.5.4 and there is no
limit. A script beyond the limit waits inside its step: the step stays `Running`, keeps its
place in the step limit, and its own `timeoutSeconds` starts with the process.
`waitForCondition` in script mode does not charge the wait before its first check to its
timeout. In both modes a local check that runs out of its own time limit is polled again
instead of failing the step. Operator view: `docs/performance-improvements.md` § Experimental
mode, § When the script process limit is reached.

A step row is persisted before the activity executes. Terminal executions
end any remaining running or paused steps. `StepsTotal` counts the rows
materialised so far and is not a reliable progress denominator while a workflow
runs. Loops and later branches can create further steps.

`WorkflowExecution.ErrorMessage` is a masked, bounded summary for lists and
notifications. Error analysis uses `StepExecution.ErrorOutput`.
With multiple errors, the order by `StartedAt` and `Id` decides.

## Database and background services

`DatabaseTlsBootValidator` stops the boot unless the connection verifies the server:
SQL Server needs `Encrypt=Strict` and `TrustServerCertificate=False`, PostgreSQL
`SSL Mode=VerifyFull` and `Check Certificate Revocation=true`. The only escape is
`Database:AllowInsecureTls=true`. It is accepted only when every database host
(including a SQL Server failover partner) is loopback and the host runs in the
Development environment or with `Deployment:Mode=Desktop`; the boot then logs a warning.
Certificates: [Database certificates](../src/nodepilot-docs-ui/content/en/deployment/database-tls.md).

Retention runs in seven services: the six `LeaderGatedRetentionService` subclasses
(executions, audit log, notifications, support events, trigger receipts, workflow
versions), which sweep only on the cluster leader and take their windows from
`Retention:*`, and `IdempotencyKeyCleanupService`, which also sweeps only on the leader
but has no `Enabled` switch and no setting.

All other hosted loops are `BackgroundService` subclasses in `NodePilot.Api` and
`NodePilot.Scheduler`. Those that use the database wait in `WaitUntilServableAsync`
during an outage ([ADR 0011](adr/0011-database-availability-breaker.md)).

## Step test

`POST /api/workflows/{id}/steps/{stepId}/test` executes a single activity
without creating a WorkflowExecution. `mockVariables` supplies synthetic
step results. `stepOverride` passes the complete current `node.data` state,
including activity type, configuration, machine, credential and output variable.
The three test actions in the Designer use this consistent snapshot.
Alternatively, `configOverride` replaces only `data.config` of the saved node.
The two overrides are mutually exclusive and require an active edit lock of your own.
A selected machine target that no longer exists is rejected.

`test-context` returns ancestor values from a chosen run or the last terminal
run. For ancestors that did not execute, only the schema remains. Globals come from
the GlobalVariableStore and must not be sent back as mocks.
Implementation: [StepTester.cs](../src/NodePilot.Engine/StepTester.cs).

## SCOrch import

`POST /api/workflows/import-scorch` creates disabled workflows and returns their
IDs in the import report. Enable them only after a functional review. The limit is
300 MiB per request and 500 imported workflows and variables combined.
Large XML files need considerably more memory while parsing than their file size.

`MaxParallelRequests` is carried over as the workflow limit, including `1`.
Missing values mean no limit; unusable values produce a warning.
Runbooks without a trigger get a manual trigger. Target names are resolved through
the MachineResolver. Connection strings are not carried over.
Global variable names are converted to the ASCII grammar of `{{globals.NAME}}` (`Größe` becomes
`Groesse`), unique within the file, with a warning per rename.
A monitor whose conditions cannot all be mapped is imported as a disabled trigger with a warning.

The import must preserve execution intent and data flow. Report semantics that
cannot be mapped instead of producing a replacement that only appears to work.
`Run Program` stays `startProgram`; embedded scripts are mapped separately.
Child references use folder path and name, so renames during import do not
point at the wrong workflow. External or ambiguous references are reported.

Format handling and synthetic fixtures are in
[ScorchImporter.cs](../src/NodePilot.Engine/Scorch/ScorchImporter.cs),
[ScorchActivityMapper.cs](../src/NodePilot.Engine/Scorch/ScorchActivityMapper.cs) and
[the import tests](../tests/NodePilot.Engine.Tests/Scorch/).
Real customer data does not belong in fixtures.

## Settings, statistics and operations

Settings saves write atomically to `appsettings.runtime.json`. The
`IsHotReloadable` flag in [SettingsSchema.cs](../src/NodePilot.Api/Configuration/SettingsSchema.cs)
decides the restart notice. Mixed sections stay restart-required when part of
their values is bound at boot. A save rewrites only the keys its form manages
(the adapter's `ConfigKeys`); every other option stored in the same section of
the runtime file is kept (`SettingsSectionOwnership`).

| Behaviour | Sections |
|---|---|
| Hot reload | `Smtp`, `Llm`, `AiKnowledge`, `Retention`, `Stats`, `Threading`, `FileSystemOperation`, `WaitForCondition`, `SqlActivity`, `StartProgram`, `Webhook`, `ExternalTrigger`, `DbAdmin` |
| Restart | `Authentication`, `Logging`, `OpenTelemetry`, `Security`, `RestApi`, `Remote`, `Performance`, `Engine`, `ExecutionDispatch`, `Agents` |

`Threading` takes changes only when sizing is set to manual.
`Agents` contains a run limit bound at boot, despite some values being read live.
Effective sizing: [Performance](performance-improvements.md).
Restarting the service from the UI requires SCM recovery with restart actions only.

The dashboard and workflow lists read precomputed statistics. By default
`WorkflowStatsRefresher` refreshes a 7-day window every 5 minutes and uses
at most 1000 duration samples per workflow. Live Ops keeps running executions
visible regardless of the chosen history window. Capped aggregates mark missing
coverage; they must not be shown as complete totals.

The support log exists as a file and as the `SupportEvents` projection. Both have
90 days of retention by default. The full diagnostic log rotates daily and
at 100 MB, keeping at most 7 files. Save it early when handling an incident.

## Further references

| Topic | Authoritative source |
|---|---|
| Edit lock, publish and canvas | [Designer](workflow-designer-features.md) |
| AI and tool access | [AI features](ai-features.md), [agents](ai-agents.md) |
| Authentication and hardening | [Threat model](threat-model.md), [LDAP/SSO](ldap-windows-sso.md) |
| Audit codes | [AuditActions.cs](../src/NodePilot.Core/Audit/AuditActions.cs) |
| Deployment and troubleshooting | [Deployment guide](deployment-guide.md), [Desktop](../deploy/desktop/README.md) |
| Configuration backup | [ADR 0001](adr/0001-system-configuration-backup-restore.md), plus native DB and key backups for a full restore |
| HA and maintenance | [Enterprise features](enterprise-features.md), [HA](ha-active-passive.md) |
| Coverage | [coverage.runsettings](../coverage.runsettings), [CI](../.github/workflows/ci.yml) |

When merging coverage, include the assemblies `np` and `nodepilot-mcp`, as the CI
`reportgenerator` step does. A script that reads the raw Cobertura files itself must strip the
`src/` prefix first: the same source file appears as both `NodePilot.Core/…` and
`src/NodePilot.Core/…`. Migrations and generated code are excluded
through the runsettings. Code that cannot run in-process (a live SignalR connection,
real cluster leadership, process-global state) carries
`[ExcludeFromCodeCoverage(Justification = "...")]` and is excluded the same way. Scheduler and Remote tests live in
Engine.Tests, Telemetry tests in Api.Tests.
