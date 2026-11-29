# DB schema audit — open follow-ups

> The three findings below are tracked as trigger-gated items in [`roadmap.md`](roadmap.md).
> This file holds the depth: measurement query per provider, threshold, fix and resumption condition.

Result of the DB schema audit of **2026-07-14**. The implemented findings **F1** (CompletedAt index),
**F2** (committed secrets removed), **F4** (orphan-table cleanup migration) and **F6** (bounded
startup recovery) reached `main` through **PR #153**. Two of them have changed since:

- **F1:** `TrackTerminalNotificationCollection` (2026-10-28) dropped `IX_WorkflowExecutions_CompletedAt_Id`.
  `IX_WorkflowExecutions_NotificationCollection (TerminalNotificationCollected, CompletedAt, Id)` replaces it.
- **F4:** the cleanup migration is folded into `InitialBaseline`. `Baseline_DoesNotCreateRetiredTables_OnSqlite`
  checks that the baseline does not create the retired tables.

This document records the **unvalidated, deferred** findings.

The three findings below are **measure-first**: they were found statically but **not validated against a
live DB** (the audit ran static-only). Measure first, then decide — each with a measurement query,
provider, threshold and resumption condition.

> **Prerequisite for all three:** enable observability — `pg_stat_statements` (PostgreSQL) or
> Query Store (SQL Server) — and collect at least ~30 days of representative production traffic before
> deriving an index or schema change. Without real statistics every one of these changes stays speculation.

---

## F3 — SupportEvents free-text search is a full scan · Medium

- **Evidence:** `DiagnosticsController.cs:225` `LOWER(Message) LIKE '%q%'` on an unindexed
  `nvarchar(8000)`; `:215` `LOWER(UserName)` (no index); `:207` `LOWER(WorkflowName)` (index neutralised by
  `LOWER()` and the leading `%`). SupportEvents is the table with the highest insert rate
  (90-day retention).
- **Measurement query (PostgreSQL):**
  ```sql
  SELECT calls, mean_exec_time, max_exec_time, rows
  FROM pg_stat_statements
  WHERE query ILIKE '%SupportEvents%' AND query ILIKE '%LIKE%'
  ORDER BY mean_exec_time DESC;
  SELECT reltuples::bigint AS approx_rows FROM pg_class WHERE relname = 'SupportEvents';
  ```
  **SQL Server:** Query Store → the same query by `avg_duration`/`execution_count`; rows via
  `sys.dm_db_partition_stats`.
- **Threshold (act when):** the `?q=` diagnostics query p95 > ~500 ms **or** SupportEvents > ~5 million
  rows in the retention window, **and** the search is actually used (`calls` not ~0).
- **Fix (provider-specific):** **PostgreSQL** — a `pg_trgm` GIN index on `lower("Message")` / `lower("UserName")`
  (genuinely serves `LIKE '%…%'`). **SQL Server** — real full-text search (`CONTAINS`/`FREETEXT`, **needs a
  code change**, different query semantics); a computed lowercase column plus an index does **not** help with
  the **leading** `%`. Cheapest interim fix: a mandatory time filter and/or a minimum length
  for `q`, so a bare unbounded scan is impossible.
- **Resumption:** as soon as the SupportEvents row count or query latency crosses the threshold, or a user
  reports a slow diagnostics search.

## F7 — AuditLog: 6 indexes, some probably unused · Low (provisional)

- **Evidence:** `NodePilotDbContext.cs:342-372` — 6 indexes; `(IpAddress,Timestamp)` and
  `(Username,Timestamp)` are plausibly unused and cost write amplification (AuditLog writes
  synchronously per mutating action — that is intended durability, **not** a defect).
- **Measurement query (PostgreSQL):**
  ```sql
  SELECT indexrelname, idx_scan, idx_tup_read
  FROM pg_stat_user_indexes
  WHERE relname = 'AuditLog'
  ORDER BY idx_scan;
  ```
  **SQL Server:** `sys.dm_db_index_usage_stats` (joined on `sys.indexes`) by `user_seeks + user_scans`
  per AuditLog index.
- **Threshold (act when):** `idx_scan = 0` (or `user_seeks+user_scans = 0`) over ≥30 days of
  real traffic for a specific composite. Note when the statistics were reset (`pg_stat_reset` and
  a server restart reset the counters).
- **Fix:** drop only the composite **confirmed** as unused (a single migration). Drop nothing that
  serves the audit filters (`GET /api/audit?ipAddress=…` and `/api/audit/export?ipAddress=…`); the audit API
  offers no `username` filter.
- **Resumption:** after ≥30 days of production traffic with usage statistics enabled.

## F9 — Random GUID PKs and clustered-index fragmentation · Low (provisional, SQL Server only)

- **Evidence:** all hot-insert tables (StepExecution, WorkflowExecution, AuditLog, SupportEvent) use
  random `Guid.NewGuid()` PKs. On **SQL Server** the PK is the **clustered index** by default →
  random inserts at random positions → page splits and fragmentation. **PostgreSQL**: the PK is
  non-clustered (heap) → only index bloat, much milder → **n/a** for PostgreSQL.
- **Measurement query (SQL Server only):**
  ```sql
  SELECT OBJECT_NAME(ips.object_id) AS table_name, i.name AS index_name,
         ips.avg_fragmentation_in_percent, ips.page_count
  FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'SAMPLED') ips
  JOIN sys.indexes i ON i.object_id = ips.object_id AND i.index_id = ips.index_id
  WHERE OBJECT_NAME(ips.object_id) IN
        ('StepExecutions','WorkflowExecutions','AuditLog','SupportEvents')
    AND ips.index_id = 1;  -- clustered
  ```
  Page splits additionally via `sys.dm_db_index_operational_stats(...).leaf_allocation_count`.
- **Threshold (act when):** sustained `avg_fragmentation_in_percent` > ~30 % on the hot tables
  **despite** regular index rebuilds, plus a measurable insert-latency regression.
- **Fix:** sequential GUIDs (`NEWSEQUENTIALID()` default) **or** keep the PK non-clustered and cluster on a
  monotonic key. Provider-gated: touch **only** SQL Server.
- **Resumption:** only on a **SQL Server** deployment with measured material fragmentation
  (irrelevant on the default PostgreSQL).

---

## Further notes

- **F2 addendum — rotate the password:** the dev Postgres password was removed from `HEAD` (PR #153) but
  remains in the **Git history**. Rotation makes the old secret useless; a history rewrite
  (`git filter-repo`/BFG) would be a separate, coordinated operation if the repo is shared.

- **Dev secret hygiene — `.claude/settings.local.json` instead of `settings.json`:** machine-specific commands
  with credentials (e.g. `PGPASSWORD=… psql …`) belong in the **already gitignored**
  `.claude/settings.local.json`, **not** in `.claude/settings.json` (now also gitignored and no longer tracked).
  For API calls in allowlist commands do not use embedded bearer tokens; use a dynamic login or a
  `$TOKEN` variable — embedded JWTs stay readable (claims) and trigger secret scanners
  even after they have expired.

- **Related guardrail (top recommendation of the audit):** run the migration path against real databases,
  not just `GenerateScript`. Part of this exists: `MigrationDriftTests` run up/down/up on SQLite, and
  `ProviderMigrationTests` apply the baseline and a full down/up round trip on a real PostgreSQL in the CI
  `database` job. Still missing: SQL Server in CI (its cases skip there, see #577) and an **upgrade** from an
  older or diverged real database — the class of runtime errors such as an unguarded `DropTable` on a
  diverged DB (the F4 class).
