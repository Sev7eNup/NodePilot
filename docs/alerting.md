# Alerting (Notification-Rules)

User-authored rules that deliver notifications through one or more channels when a matching event
occurs. **Opt-in by data** — the dispatcher is always registered but does nothing until at least one
`NotificationRule` exists. Covers execution events, live execution-state events, and signal events
(service/machine/backlog/schedule/workflow-health), delivered via the Email + generic-webhook channels.

## Concepts

A **rule** answers: *"when an event of one of these `EventTypes` happens, that is in this `Scope`,
and matches this optional `Filter`, deliver via these `Routes` — unless suppressed by cooldown/flap."*

| Piece | Meaning |
|---|---|
| `EventTypes` | Coarse pre-filter for custom rules: comma-separated `NotificationEventType` names. Supported: `ExecutionFailed`, `ExecutionSucceeded`, `ExecutionCancelled`, `ExecutionRunningLong`, `ExecutionQueuedLong`, `CredentialFailure`. Infrastructure, credential-expiry and schedule-health signals are configured as system policies, not custom-rule event types (see below). |
| `ScopeKind` | `Global` (all workflows), `Folders` (rule's folder targets), or `Workflows` (rule's workflow targets). |
| `Filter` | Optional composable AND/OR/NOT expression over event fields — the **same condition AST** the designer uses for edge conditions, with operands of `source: "event"`. Empty = match every event of the configured types in scope. |
| `DedupKeyTemplate` | Optional grouping template for cooldown/flap state, e.g. `{{eventType}}:{{workflowId}}`; empty uses the default workflow/source grouping. |
| `Routes` | One delivery target each: a `Channel` (`Email` / `GenericWebhook`) + a `Target` (recipient / URL) + an optional encrypted `Secret` (webhook HMAC). Each route can also carry its own event-field condition, so one rule may notify different channels for different severities or thresholds. |
| Throttle | `CooldownMinutes` (rate-limit per dedup key), `MinOccurrences` + `OccurrenceWindowMinutes` (flap suppression). |

## Data model (`NodePilot.Core.Models`)

- `NotificationRule` (+ `NotificationRoute`, `NotificationRuleTarget`) — the rule and its children
  (cascade-delete). Targets are soft references (no hard FK) to folders/workflows, like
  `MaintenanceWindowTarget`.
- **State tables, kept separate from the rule on purpose:**
  - `NotificationSuppressionState` — cooldown/flap state, one row per `(RuleId, DedupKey)`. Answers
    "may this rule fire again for this key yet?".
  - `NotificationOccurrenceState` — event identities already counted toward `MinOccurrences`,
    unique on `(RuleId, EventKey)`, including events below the delivery threshold. Repeated
    samples refresh `LastObservedAt` without increasing the count; retention removes stale identities.
  - `NotificationDeliveryAttempt` — the per-occurrence, per-route ledger **and** the idempotency
    guard, unique on `(RuleId, RouteId, EventKey)`. `IsTest` marks test-fires (they never touch
    suppression). While an attempt is `Pending`, `ContextJson` holds the event as first observed, so
    a retry reports that state and time instead of the current ones; it is cleared once the attempt
    is `Sent` or `Failed`.
  - `NotificationDispatcherState` — initialization timestamp for terminal collection.
    `WorkflowExecution.TerminalNotificationCollected` records each consumed execution durably.
- Store `INotificationRuleStore` → `NotificationRuleStore` (`NodePilot.Data`). Route secrets are
  encrypted at rest via `ISecretProtector`; an `__unchanged__` sentinel lets an edit keep a stored
  secret without re-sending it. `UpdateAsync` **diffs** routes (matched-by-id updated in place, new
  added via the `DbSet`, dropped removed) so the EF ChangeTracker never sees a duplicate key, and
  `DeleteAsync` also clears occurrence, suppression and attempt rows (no FK from those to the rule).
- Migration: part of `InitialBaseline` (provider-agnostic; `type:` annotations stripped per repo rule).

## Matching + dispatch

`NodePilot.Scheduler.NotificationDispatcher` — a **leader-gated** `BackgroundService` (~30 s cadence),
so in an HA cluster only the leader dispatches. Each pass:

1. **Recover** Pending delivery attempts that are due: those orphaned by a crash (never tried) and
   failed tries whose backoff has elapsed (see [Delivery ledger & retention](#delivery-ledger--retention)).
   Each collector reconstructs the contexts of its own `EventKey` form via `TryReconstructContextAsync`.
   System execution/audit sources recover a retained event by identity, independently of the
   sampling lookback, while the policy is active. If the referenced execution, policy or instance is
   gone, the attempt is failed out with that reason; a system-alert source that throws while
   re-reading counts as a failed try and is logged (first failure, then every 20th in a row).
2. **Collect** terminal executions whose collection flag is false, ordered by `(CompletedAt, Id)`.
   The first run marks currently visible terminal history collected without alerting. Later commits
   remain eligible regardless of their completion timestamp, including commits delayed by an outage.
   A pass reads pages of 200 and keeps going while a page is full, up to 10 pages or 30 seconds, so a
   backlog drains without holding up the other alert sources; the next pass continues from there.
3. **Match** each event against enabled rules: event-type pre-filter → scope → filter AST (via the
   shared `ConditionEvaluator`, `EventFields` = `NotificationContext.ToFieldMap()`) → route-local filters.
4. **Suppress** after excluding routes with an existing delivery attempt for this occurrence.
   Cooldown skips events within `CooldownMinutes` of the dedup key's last fire. Flap suppression
   counts distinct event identities toward `MinOccurrences` within `OccurrenceWindowMinutes`,
   including across dispatcher restarts. Re-reading one event cannot renew cooldown or count again.
5. **Persist** a Pending `NotificationDeliveryAttempt` per route **before any network I/O**
   (idempotent on `(RuleId, RouteId, EventKey)`), mark the executions collected in the same save, **then**
   send. Delivery is **at-least-once**: a crash after the receiver accepted the message but before
   the final `Sent` update committed leaves a replayable Pending row and can produce a duplicate.
   `EventKey` is included in generic-webhook JSON and in `X-NodePilot-Event-Key`, so receivers can
   deduplicate. The unique ledger key prevents creating a second attempt for the same occurrence;
   it cannot make external network I/O exactly-once.

The dispatcher writes a `SystemHealthWriter` heartbeat (`NotificationDispatcher`) each pass, so the
dashboard's service-freshness view tracks it like the other scheduler services. Execution and gauge
contexts use the shared `StageOccurrenceAsync` and `PersistAndSendAsync` pipeline after matching.

**Database outages are monitored externally, not by a system-alert source:** rules and the delivery
ledger need the unavailable database themselves. Use `/healthz/database` or the
`nodepilot.database.*` Prometheus metrics; rationale and recovery audit are in
[ADR 0011](adr/0011-database-availability-breaker.md).

### Signal events → system policies (ADR 0008)

State-degradation alerts (backlog/pending depth, cancel rate, machine reachability, service-heartbeat
staleness, credential expiry, schedule-missed, no-recent-success) are **no longer** a gauge collector. The
legacy `GaugeSignalCollector` + eight `IGaugeSignalProvider`s were **removed** once the modular
`ISystemAlertSource` catalog covered them; those signals are now **system policies** — see the
[System alerts](#system-alerts--modular-sources-adr-0008) section below, which lists the 14
sources and how a policy sets its own threshold/duration/severity/scope. Their `NotificationEventType`
values (`ServiceStale`, `BacklogHigh`, …) remain as an append-only persisted contract but were dropped from
`SupportedEventTypes`, so a **custom** rule no longer reacts to them (only execution-family events do).

### Live execution-state events

A third collector (`LongRunningExecutionCollector`) alerts on a **still-running** execution that has been
running longer than `Alerting:LongRunningSeconds` (default 600) — a **live** signal, unlike the
after-the-fact `durationMs` filter on terminal events. It scans `Running` rows and emits one context
per execution keyed `runlong:{executionId}`; the per-`(rule,route,EventKey)` existence-check creates one
durable attempt per execution (no new alert every pass, no per-execution signal-state row to leak),
with the at-least-once transport semantics above.
Unlike gauge events it is **execution-scoped** — it carries a real `WorkflowId`, so a rule may be
`Global`, `Folders`, or `Workflows`. `durationMs` = elapsed ms. The scan is skipped when no enabled rule
references `ExecutionRunningLong`.

`ExecutionQueuedLong` is the pending-side companion: it scans `Pending` rows older than
`Alerting:QueuedLongSeconds` (default 300), emits one workflow-scoped context keyed
`queuedlong:{executionId}`, and sets `status = Pending` plus elapsed `durationMs`.

`CredentialFailure` is derived from terminal failed executions whose error message indicates an
authentication/credential problem (for example access denied, unauthorized, logon failure, invalid
password, Kerberos/NTLM). It is emitted in addition to the normal `ExecutionFailed` event, with its own
`EventKey` (`exec:{executionId}:CredentialFailure`), so generic failure rules and credential-specific
rules can coexist.

### Event fields (`source: "event"`)

The filter AST resolves `event` operands against `NotificationContext.ToFieldMap()`. Keys (mirrored on
the frontend `lib/eventFields.ts` `EVENT_FIELD_CATALOG`, which is **adaptive**: global-only signal rules
show signal fields, workflow-scoped signal rules show both workflow context and signal fields):

`eventType`, `severity`, `workflowName`, `folderPath`, `status`, `errorMessage`, `durationMs`,
`triggeredBy`, `callDepth`, `isSubWorkflow`, `cancelledBy` (execution/workflow context) · `sourceKey`,
`signalValue` (signal context) · `targetMachine` (both: gauge signals carry the signal source's
machine name; terminal execution events carry the resolved machine name of the **last-failing step**
— empty for successes/cancels and for failures without a remote target).

`cancelledBy` is set only for `ExecutionCancelled` events and records what initiated the cancel:
`user` (a single manual `POST /executions/{id}/cancel`), `cancelAll`, `failover`,
`failover-pending`, `reconciler`, `reconciler-pending`, `dispatch`, or `system` (a timeout /
host-shutdown / bare-token cancel). The `*-pending` values identify accepted work that never
crossed engine ownership. A rule targeting **manual** cancels filters `cancelledBy == "user"`.

Implementation: the value is persisted in `WorkflowExecution.CancelledBy` (schema in
`InitialBaseline`), set in every cancel path. For a live cancel the engine thread writes the
terminal status inside its `catch (OperationCanceledException)` — attribution is threaded in via
`IWorkflowEngine.CancelAsync(id, cancelledBy)` → an internal `_cancelReasons` dictionary that the
catch block reads.

## Sinks (`NodePilot.Engine.Notifications`)

`INotificationSink` (one per `NotificationChannel`); resolved by the dispatcher + the test-fire
endpoint. Self-isolating — any failure returns a failed result, never throws, so one bad route can't
break a dispatch pass.

- **`SmtpNotificationSink`** (Email) — reuses the configured `SmtpOptions` and the same hardening as
  `EmailActivity`: default-on TLS, single recipient (no comma/semicolon lists), header-injection
  guard, bounded send timeout. The wait for the relay ends after 30 seconds even when the SMTP
  client does not honour its cancellation, so a stalled relay cannot hold back other routes or
  later dispatch passes.
- **`WebhookNotificationSink`** (GenericWebhook) — POSTs the rendered JSON through the SSRF-guarded
  `"NodePilot"` named `HttpClient` (URL validated up front by `NetworkGuard.ValidateUrl` and again at
  TCP-connect time). If the route carries a secret, the body is signed with HMAC-SHA256 in an
  `X-NodePilot-Signature: sha256=…` header.
- `NotificationRenderer` (pure) builds the title / plain-text email body / webhook JSON — separated so
  payload shape is unit-testable without SMTP/HTTP.

> Follow-up: PagerDuty / Opsgenie channels can reuse this sink + signal-state machinery.

## Governance & security

- **Authorization:** read is Admin/Operator; create/edit/delete/enable/disable/test-fire is **Admin-only**
  (mirrors `MaintenanceWindowsController`).
- **Secrets:** route secrets are encrypted at rest and **redacted in every API response** (the
  unchanged-sentinel, never the cipher). Webhook URLs are SSRF-filtered; email is single-recipient +
  header-injection-guarded.
- **Audit:** `ALERT_RULE_CREATED`, `ALERT_RULE_UPDATED`, `ALERT_RULE_DELETED`, `ALERT_RULE_ENABLED`, `ALERT_RULE_DISABLED`, `ALERT_RULE_TEST_FIRED`.

## Surfaces

### REST API (`/api/alerting`)

| Endpoint | Role | Notes |
|---|---|---|
| `GET /rules`, `GET /rules/{id}` | Admin/Op | Routes redacted. |
| `GET /deliveries` | Admin/Op | Delivery ledger (newest first); optional `?ruleId=`/`?status=`/`?limit=` (max 500). No secrets — only channel + target. |
| `POST /rules`, `PUT /rules/{id}`, `DELETE /rules/{id}` | Admin | `isEnabled` is required in the body; the UI, `np` and the MCP server create new rules **disabled** (opt-in). |
| `POST /rules/{id}/enable`, `POST /rules/{id}/disable` | Admin | Per-row toggle in the UI actions — flips `IsEnabled` without re-submitting the full draft; kind-scoped (a system-policy id 404s). |
| `POST /rules/{id}/test-fire` | Admin | Sends a synthetic notification through every route now; returns per-route success; records `IsTest` attempts. |
| `POST /preview-filter` | Admin/Op | Stateless dry-run: does a filter expression match a sample event-field map? |
| `GET /catalog` | Admin/Op | Lists supported event types, event fields, channels, and dedup-template fields for clients/builders. |
| `POST /preview-rule` | Admin/Op | Stateless dry-run of a whole rule against sample event fields; returns rule match, rendered dedup key, and route match results. |

### UI (`/alerts`)

`AlertingPage` (list + search + role-gated CRUD) and `AlertingRuleEditor` — a single-page form
(name/events → scope → filter → routes → throttle) with an inline **test-fire**. The filter editor is
the designer's **`ConditionBuilder`** reused via a new optional `eventFields` prop (event-field
operand mode; the globals query is disabled in that mode). A **Deliveries** button opens the
`DeliveriesModal` — the delivery ledger (recent attempts, status filter). i18n namespace `alerts` (DE/EN).

### CLI

```
np alerting catalog                                     # event types, filter fields, channels
np alerting list
np alerting get <rule-id>
np alerting create --name "Prod failures" --event-types ExecutionFailed,ExecutionCancelled \
                   --email ops@example.com --webhook https://hooks.example.com/np --cooldown-minutes 30
                                                        # created disabled; add --enabled to switch it on
np alerting update <rule-id> --name "Renamed"          # read-modify-write; unset fields preserved
np alerting update <rule-id> --enabled                 # switch on after a test-fire
np alerting delete <rule-id>
np alerting test-fire <rule-id>                         # prints per-route results; non-zero exit if any failed
np alerting deliveries --status Failed                 # delivery ledger; filter by --rule / --status / --limit
```

Routes are given with `--email` / `--webhook` (repeatable); scope targets with `--folder` /
`--workflow`.

### MCP

`get_alerting_catalog`, `list_alerting_rules`, `get_alerting_rule`, `list_alerting_deliveries`, `create_alerting_rule`,
`update_alerting_rule`, `test_fire_alerting_rule` (read + write); `delete_alerting_rule` lives in the
gated `DestructiveTools` (only registered when `NODEPILOT_MCP_ALLOW_DESTRUCTIVE=true`; listed in
`get_safety_status`). Route secrets are never surfaced in tool output. Like the UI and the CLI,
`create_alerting_rule` creates the rule disabled unless `enabled=true` is passed.

## System alerts — modular sources (ADR 0008)

A second alerting generation runs alongside the rules above: a **catalog-driven** system-alert
area where each built-in producer (backlog, machine health, execution results, …) is a self-describing
**source**, and one source can carry several independent **policies** with their own threshold, sustain
window, scope, and routes. See [ADR 0008](adr/0008-modular-system-alert-sources.md) for the model
(source / observation / policy, source-vs-policy state separation, one-pipeline decision, phasing) and the
rationale for choosing compiled modules over a text query language.

The catalog currently ships **14** sources: `backlog`, `pending`, `cancel-rate`, `machine-unreachable`,
`service-stale`, `credential-expiring`, `workflow-no-recent-success`, `schedule-missed`, `execution-result`,
`execution-stuck` (live-hang detection), `workflow-health` (rolling failure-rate / p95 from `WorkflowStats`),
`alert-delivery-failed` (self-monitoring: the alarm about broken alarms), `trigger-unhealthy`, and
`audit-event` (security: the audit log, category `Security`).

`service-stale` exposes `staleSeconds`, `expectedIntervalSeconds` and `overdue`. The shipped preset uses
`overdue`: the heartbeat is older than three expected intervals, and at least 180 seconds. A policy
created from the earlier preset keeps its fixed `staleSeconds > 180` until the preset is applied again.

`trigger-unhealthy` reports triggers the orchestrator cannot keep registered — a `fileWatcherTrigger`
whose UNC share went away, a cron the scheduler rejects — and registered `databaseTrigger`s whose last
two or more polls failed (these keep polling and are not re-created), exposing `unhealthySeconds`,
`consecutiveFailures` and `triggerType`, scoped to the owning workflow. Nothing else sees this state:
`schedule-missed` only walks cron triggers and needs an expected fire time, which an event-driven
trigger has none of, and `service-stale` only measures heartbeat age — the orchestrator keeps beating
because its own sync pass succeeds even while every trigger it manages is broken. The shipped preset
fires at `unhealthySeconds > 60`, past the point where a share restart or a brief network blip
explains it. A `fileWatcherTrigger` whose first directory scan is still running is listed too, with
`consecutiveFailures` at 0 unless earlier attempts failed. Runtime mechanics: "Trigger liveness" in `docs/claude-reference.md` § Triggers and child workflows.

> **Two caveats specific to this source.** It is the only one reading process memory instead of the
> database, because trigger registrations are process-local: a persisted row would outlive the
> process that owns it. Consequence in an HA pair: the catalog and the policy preview are served by
> whichever node answers the request, so a **follower** — which runs no triggers — shows this source
> as *unavailable* even while the leader alerts correctly. A leader with an empty registry is
> available and healthy: its complete snapshot ends prior trigger-failure episodes so a later
> failure can alert again. Single-node deployments always own this registry.

`schedule-missed` judges every `scheduleTrigger` node on its own: a run started by one schedule of a
workflow does not hide that another one stopped firing. Fires skipped while the service was down are
not replayed, and are reported only as long as the workflow had no scheduled run since.

`audit-event` makes the audit log alertable in-product — before it, a failed login, a lockout, a
break-glass sign-in or a role change reached an operator only through the ECS-JSON SIEM stream, an OTLP
collector, or the aggregate `nodepilot_auth_*` Prometheus counters (which cannot say *who*). It is the
second event-style source after `execution-result` and follows the same stateless lookback pattern:
each pass reads the `AuditLog` rows of the last `lookbackSeconds` (default 300), one observation per
row, `InstanceKey` = row id, `OccurredAt` = the row's timestamp, so the per-policy activation watermark
and the delivery ledger keep a row from alerting twice. Fields: `action` (the `AuditActions` code — a
free string, not an enum, so the 170 codes are not duplicated into the descriptor), `outcome`
(`success`/`failure`/`unknown`) and `category` (`iam`/`process`/`configuration`) via the same
`AuditEventClassification` the SIEM forwarder uses, `username`, `ipAddress`, `resourceType`, and
`details` — the write-side redacted details JSON, which lets a condition match what a code alone
cannot express (`contains "\"source\":\"Ldap\""`, `contains "\"breakGlass\":true"`). For sign-in
codes (`LOGIN_*`, `BREAK_GLASS_LOGIN_SUCCESS`) `username` is the account being signed into
(`Details.username`), not the request's actor — the actor column is empty for the usual anonymous
`LOGIN_FAILED`, and when a browser that still holds a session fails a login as someone else it would
name the wrong account. Every other code keeps the actor. Presets: `failed-login`, `account-locked` (Critical), `break-glass-login`
(Critical), `privileged-change` (role/break-glass/password-reset/deactivate/delete, credential delete,
force-unlock, backup restore, authentication-settings change). Scope is global only.

Two knobs bound the scan. `actions` (optional, comma-separated codes, case-insensitive) is applied in
the query, not the condition, so non-matching rows never become observations; left empty it reads
every code **except** `CREDENTIAL_DECRYPTED` (one per credential-resolving step), `TOKEN_REFRESHED`
(one per session rotation) and `WORKFLOW_STEP_TEST_ATTEMPTED` (written next to every
`WORKFLOW_STEP_TESTED`) — naming one explicitly includes it. `lookbackSeconds` is capped at
86 400 (a day), so one sample never reads more than a day of rows. There is deliberately **no per-pass
row cap**: over a sliding window an oldest-first cap is a cliff, not a load guard — once rows arrive
faster than the cap per 30-second dispatcher pass, a growing band of them ages past the prefix and out
of the window without ever being observed, and unlike a gauge an event row is observable exactly once.
The scan cost is therefore "rows in the window", served by the `Timestamp` index; on an
automation-heavy install (`WEBHOOK_TRIGGERED` at tens per second) `actions` is the way to keep it small.
Presets deliberately ship a condition only and no `actions` value — a pre-filter that silently
contradicts a later-edited condition would be a policy that looks right and never fires.

> **What leaves the system.** Username, IP, resource id and the first 200 characters of the details
> JSON are part of the alert's title and summary, so they go to whatever route an Admin configured
> (email recipient, webhook URL). "Redacted" means what the audit write applies: `OutputRedactor`
> scrubs secret-shaped values (passwords, tokens, connection-string credentials) on write, best-effort
> — the rest of the details is operational data, and for `SETTINGS_*_UPDATED` rows that is the
> before/after diff of a settings section (LDAP host, bind DN, OIDC issuer …). Route the
> `privileged-change` preset to a third-party webhook with that in mind. The `sourceKey` /
> `X-NodePilot-Event-Key` header carry the row id only, never the username. The webhook's `occurredAt` is the evaluation time; the audit
> timestamp is in the summary. And because `POST /api/alerting/system/preview` echoes sampled rows back
> to the caller, it answers **403 for `Security` sources unless the caller is Admin** — the audit log is
> Admin-only everywhere else, and the policy editor that drives the preview is Admin-only in the UI.

Adding this source also removed a cost every source paid: the evaluator no longer creates a
`SystemAlertPolicyStates` row for an observation whose condition does not hold (it only resets an
existing one). Before, every non-matching observation — every succeeded execution, every audit row —
left a state row behind until the 90-day retention sweep. Its live test also surfaced a duplicate
delivery every source had on PostgreSQL: the episode start's ticks are part of the `EventKey`, and
Postgres stores timestamps at microsecond precision — pass 1 keyed the attempt on the in-memory
100-ns value, pass 2 on the rounded value read back, so one episode produced two attempts. The episode
start is now millisecond-aligned (`SystemAlertEvaluator.TruncateToMilliseconds`), which both providers
round-trip intact.

Delivered so far (foundation phase, non-destructive — the custom rules above are unchanged):

- The `ISystemAlertSource` seam (`NodePilot.Scheduler.SystemAlerts`): each source publishes a pure-metadata
  `SystemAlertSourceDescriptor` (`NodePilot.Core.Models`) — stable `SourceId`, category, scope capability,
  default severity, a field schema (name / type / unit / operators), query parameters, and presets — and
  yields raw `SystemAlertObservation`s without deciding health.
- `SystemAlertCatalog` aggregates the DI-registered sources and enforces unique/consistent source ids at boot.
- Read-only endpoint `GET /api/alerting/system/catalog` (Admin/Operator) — the single server-owned source of
  truth the UI localizes and renders from (i18n stays a frontend concern; descriptors carry keys, not text).
- Schema (part of `InitialBaseline`): `NotificationRule` gains `Kind` (existing rows
  backfilled `Kind=Custom` — nothing is wiped), `SystemSourceId`, `SystemPresetId`, `SourceParametersJson`,
  `SustainForSeconds`, `SeverityOverride`, `ActivatedAt`, plus the `SystemAlertPolicyStates` /
  `SystemAlertSourceStates` tables.
- `SystemAlertEvaluator` (in `NotificationDispatcher`): each pass it groups enabled `Kind=System` policies by
  source + normalized parameters, samples each source once, and runs each policy's condition + sustain window
  against every applicable observation — keeping per-(policy, source, instance) match/episode state and
  emitting through the shared suppress → persist-Pending → send pipeline (episode-keyed `system:` EventKeys,
  including crash recovery). Event sources honour a per-policy `ActivatedAt` watermark so
  a late-activated policy never back-alerts history; recovery is silent (no "resolved" alert in v1).
  `NotificationRetentionService` prunes stale `SystemAlertPolicyStates` (unobserved instances), and the
  evaluator drops state for disabled/removed policies each pass.
- A new `NotificationEventType.SystemAlert` family carries every system alert (the producer is identified by
  `NotificationContext.SourceId`, not a per-source enum value) — deliberately excluded from
  `SupportedEventTypes`, so the custom-rule surface never offers it.
- REST under `/api/alerting/system` (Admin/Operator read; Admin-only mutate — audited
  `SYSTEM_ALERT_POLICY_*`): `GET /catalog`, `GET/POST /policies`, `GET/PUT/DELETE /policies/{id}`,
  `POST /policies/{id}/enable|disable`, `POST /preview` (stateless — samples the source now and reports which
  current instances match; rate-limited `alerting-heavy`; rows tied to a workflow are limited to the caller's
  readable folders before the 100-row cap), `POST /policies/{id}/test-fire` (route delivery
  test, writes `IsTest` attempts; rate-limited). Kind isolation is enforced both ways: the custom
  `/api/alerting/rules` endpoints only see/mutate `Kind=Custom`, the system endpoints only `Kind=System`.
- A strict alert-specific AST validator (`SystemAlertConditionValidator`) gates a policy's condition at save:
  known fields, operator/type compatibility, operand arity, numeric-literal parseability, depth/node/regex
  caps — returning field-level RFC-7807 (`ValidationProblemDetails`) errors. It does **not** touch the
  runtime evaluator; the workflow-edge counterpart is `EdgeConditionValidator` in Core (ADR 0015).
- Source query parameters are descriptor-validated (declared names, required present, numeric bounds) and
  stored as `SourceParametersJson`. Enabling a policy stamps `ActivatedAt`; changing a policy's
  source/params/filter/scope/duration resets its transient state.

- UI: `/alerts` is split into two tabs — **System alerts** (default) renders the server catalog as cards
  grouped by category, each showing per-source status (Not configured / Active / Disabled / Unavailable) and
  its policies with inline enable/disable/edit/delete; **Custom rules** keeps the existing table. The
  descriptor-driven `SystemPolicyEditor` builds the condition with the shared `ConditionBuilder` (fed the
  source's fields), renders typed source-parameter inputs, sustain/severity/scope/cooldown/routes, a preset
  picker, and a live "check current values" preview. Catalog hydrated via `useSystemAlertCatalog`
  (React-Query, 60s staleness). New i18n keys under the `alerts:system.*` namespace (DE + EN).

All phases are delivered: REST/UI split + strict AST validator, CLI (`np system-alert`) + MCP tools, backup
format v2 (the `alerting` section), and the one-pipeline end state — the legacy gauge collector/providers
were removed once the sources covered them (see the "Signal events → system policies" note above). No legacy
gauge state remains; the `NotificationSignalState` table is gone.

## Follow-ups

Tracked in [`roadmap.md`](roadmap.md) (PagerDuty/Opsgenie sinks, "resolved" recovery notifications,
escalation policies, `sourceKey` for execution events — `targetMachine`
is already populated since v1c, joined from the last-failing step). The routing of a matched alert
into a **workflow** is a committed roadmap item, not a follow-up.

## Delivery ledger & retention

Every occurrence writes the at-least-once ledger row described under [Matching + dispatch](#matching--dispatch).
A **bounded retry with backoff** keeps a failed attempt `Pending` and retries it once the delay for its
try count has passed since the last try (`SentAt`): 30 s, 2 min, 10 min, 30 min. After `MaxAttempts` (5)
it is marked `Failed`, so the last try lands about 42 minutes (plus up to one 30 s pass per step) after
the first — a receiver that is down for less than that still gets the alert. The `alert-delivery-failed`
source counts failures by that last try. The ledger is read via `GET /api/alerting/deliveries`
(UI **Deliveries** modal, `np alerting deliveries`, MCP `list_alerting_deliveries`). To keep the table
from growing unbounded, `NotificationRetentionService` (leader-gated, config `Retention:Notifications:*`,
default 90 days / every 6 h, opt-out via `Enabled:false`) deletes terminal attempts past the cutoff and
prunes stale suppression rows — never a `Pending` row (in-flight retries are safe).
