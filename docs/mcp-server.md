# NodePilot MCP Server (`nodepilot-mcp`)

A [Model Context Protocol](https://modelcontextprotocol.io) server that lets an AI agent (Claude
Desktop/Code, or any MCP client) **drive and edit NodePilot workflows and read data** through a
curated set of tools. It is a thin HTTP client against the existing NodePilot REST API — exactly
like the `np` CLI — so it adds no new backend surface; every tool calls an existing endpoint (or
computes in-process against `NodePilot.Core`).

- **Project:** `src/NodePilot.Mcp/` (`net10.0-windows`, executable `nodepilot-mcp.exe`, distributed via `dotnet publish`; not a dotnet tool).
- **Transport:** stdio (default). Streamable HTTP is a documented future option (see [Transport](#transport)).
- **Tests:** `tests/NodePilot.Mcp.Tests/` (xUnit + WireMock.Net + a stdio-process MCP smoke test).

## Install & run

```powershell
# From the repo. Not a dotnet global tool: PackAsTool rejects the net10.0-windows TFM this
# project inherits (NETSDK1146), so `dotnet pack` fails. Publish and reference the .exe.
# Both installers already ship the server: <install>\tools\mcp\nodepilot-mcp.exe.
# Build it yourself only from a source checkout:
dotnet publish src/NodePilot.Mcp -c Release -o C:\Tools\NodePilot-Mcp
```

Authenticate once with the CLI (the MCP server reuses that session):

```powershell
np auth login            # stores a DPAPI-encrypted session under %APPDATA%\NodePilot
```

Then point an MCP client at the `nodepilot-mcp` command.

### `.mcp.json` example

```json
{
  "mcpServers": {
    "nodepilot": {
      "command": "C:\\Tools\\NodePilot-Mcp\\nodepilot-mcp.exe",
      "env": {
        "NODEPILOT_MCP_SERVER": "https://nodepilot.example.com",
        "NODEPILOT_MCP_PROFILE": "default"
      }
    }
  }
}
```

## Configuration & auth

The server is headless (launched by an MCP client, cannot prompt). It resolves everything from
environment variables, falling back to the CLI's on-disk config/session:

| What | Precedence (first wins) |
|---|---|
| Server URL | `NODEPILOT_MCP_SERVER` › `NODEPILOT_SERVER` › CLI `config.json` profile |
| Profile | `NODEPILOT_MCP_PROFILE` › `NODEPILOT_PROFILE` › CLI default profile › `default` |
| Token | `NODEPILOT_MCP_TOKEN` (raw bearer, CI/headless escape — no refresh) › DPAPI `np auth login` session (cross-process single-flight rotation shared with CLI before its server-issued absolute expiry; transient proactive failures use a 15-second token-bound cooldown; re-login after expiry) |
| TLS pin | `NODEPILOT_MCP_TLS_THUMBPRINT` › `NODEPILOT_TLS_THUMBPRINT` › CLI `config.json` profile (`tlsThumbprint`) |
| TLS bypass | `NODEPILOT_MCP_TLS_NO_VERIFY` › `NODEPILOT_TLS_NO_VERIFY` (`1`/`true`) — emergency only, never stored |

**TLS.** Successful certificate validation (chain and hostname) is accepted even when a pin
is also configured. If TLS validation fails, a configured SHA-256 pin decides: a match accepts
the certificate, including a hostname mismatch; a mismatch rejects it even with the bypass set.
Only when no pin is configured can `NODEPILOT_MCP_TLS_NO_VERIFY` bypass a validation error.
A matching pin does not repair the name mismatch; it explicitly accepts that certificate despite
it. A URL using a name on the certificate remains the normal path.

A CLI profile's pin applies only to its server origin. An invalid fingerprint format causes a
repairable configuration error on tool calls (`np config set tls-thumbprint <SHA256>`, or `none`
to clear it). The generic `NODEPILOT_TLS_*` variables are shared by CLI and MCP server.

The server starts even when unconfigured/unauthenticated; tools then return an actionable error
(`run np auth login`, or set `NODEPILOT_MCP_SERVER`). Without `NODEPILOT_MCP_TOKEN` the DPAPI
session is read on every request, so a later `np auth login` (including its server, if none was
configured at startup) takes effect on the next tool call without restarting the server.
Removing the local session also takes effect immediately, including after an offline CLI logout.
Session filenames use a hash of the case-insensitive profile identity. After upgrading from the
older sanitized filenames, run `np auth login` once for each profile; old files are not reused.
Authenticated HTTP requests do not follow redirects. Configure the final HTTPS server URL directly.

> **Windows-only.** Like the rest of NodePilot, the MCP server is `net10.0-windows` and uses DPAPI
> for the session store. `NODEPILOT_MCP_TOKEN` exists for Windows CI/headless runs without a DPAPI
> session — it is not a cross-platform path.

## Safety: the destructive-tool gate

Destructive/admin tools are **not registered at all** unless `NODEPILOT_MCP_ALLOW_DESTRUCTIVE=true`
— so by default the agent never even sees them in `tools/list` and cannot "try" them. Call
`get_safety_status` to see the active mode and which tools are gated. Gated tools:

`delete_workflow`, `force_unlock_workflow`, `cancel_all_executions`, `test_step`, `delete_machine`,
`delete_credential`, `delete_global_variable`, `delete_global_variable_folder`,
`delete_alerting_rule`, `delete_system_alert_policy`, `delete_agent_mcp_server`, `delete_agent_skill`,
`restart_service`.

Every tool also carries MCP annotations: read tools are `readOnly`, the gated ones are
`destructive`, and `enable`/`disable`/`lock`/`unlock`/`cancel` are `idempotent`.
`execute_workflow` is **not idempotent**: a repeated call starts another run. Check executions
before retrying a start whose response was lost.

## Secret handling

- Workflow definitions are **redacted** before they reach the agent. Named secret keys plus opaque
  executable/runtime payloads (scripts, bodies, headers, arguments, queries, prompts, condition
  literals and Custom-Activity string inputs) are masked to `***`. The API only redacts by role;
  MCP re-applies the shared `WorkflowSecretRedactor` for everyone, including definitions in
  `run_readonly_sql` results.
- Calling-contract input defaults are also masked as `***`, including for editors. The input
  names, types and required flags remain visible. Never send the mask as an execution parameter;
  omit that parameter to use the real default stored on the server.
- On `publish_workflow`/`update_workflow_definition`/`apply_workflow_patch`, real secrets are
  **restored from the stored version** by node id (including masks nested in condition/case arrays)
  — the agent's `***` never overwrites them, and a
  secret the agent invents on a new node is rejected (masked + noted). A `***` with no stored
  value behind it (for example a condition literal copied onto a new edge id) rejects the whole
  operation, because it would otherwise be saved as the literal `***`. So does any change to a
  condition or case array that contains a mask: items have no stable id to restore against, so
  such edits are made in the designer.
- Credentials carry no password field; secret global values arrive masked. Create/update accept
  secrets write-only.
- `publish_workflow`/`update_workflow_definition` require `expectedVersion`, the version
  `get_workflow_definition` returned for the edited definition. If someone saved in between, the
  server answers `409 workflow_version_conflict` and the newer workflow stays untouched.

## Token budget

Large free-text fields (stdout/stderr, return data, audit details, diagnostics) are truncated to
~4 KB with an explicit marker. List tools return slim summaries (no `DefinitionJson`) and respect a
`limit`; the audit log is cursor-paginated; `get_workflow_definition` supports `nodeIdsOnly`.

## Tool catalog

The dependency group adds three read-only tools: `list_dependency_objects`, `get_dependencies`
and `get_dependency_evidence`. They expose the same permission-filtered static reports as
the UI, including per-object usage and problem counts, the `problems`/`unused` filters,
direct/indirect relationships, possible agent calls, evidence, bounded
analysis and revision-bound pagination. See [Dependencies](dependencies.md) for the scope
and CLI/API mapping. They never return credential values or script bodies.

103 default tools across 12 groups, plus 13 gated destructive tools (116 total). (Roles refer to the
authenticated user.)

### Discovery
`whoami` · `get_safety_status` · `list_activity_types` · `get_activity_config_reference` · `validate_cron`

### Workflow read (Viewer+)
`list_workflows` · `get_workflow` · `get_workflow_definition` (redacted) · `get_workflow_contract` ·
`list_workflow_versions` · `get_workflow_version` · `export_workflow` (Admin/Operator)

### Workflow editing (Operator+, lock→edit→publish)
`validate_workflow_definition` (in-proc) · `lock_workflow` · `unlock_workflow` · `publish_workflow` ·
`update_workflow_definition` · `preview_workflow_patch` · `apply_workflow_patch` (merge-by-id,
secrets protected, validate-before-save) · `create_workflow` · `duplicate_workflow` ·
`enable_workflow` · `disable_workflow` · `set_workflow_concurrency_limit` ·
`rollback_workflow` · `import_workflow` ·
`import_scorch_workflow` · `list_step_test_runs` · `get_step_test_context`

`import_scorch_workflow.xmlBase64` is the base64 representation of the original export bytes, not
decoded XML text. This preserves UTF-16 BOMs and declarations end to end.

### Executions (Operator+ for control)
`list_executions` · `get_execution` · `get_execution_steps` · `list_paused_steps` ·
`execute_workflow` · `cancel_execution` · `retry_execution` · `resume_execution` ·
`trigger_external_workflow` (X-Api-Key)

### Telemetry / data
`get_dashboard_stats` · `get_failure_causes` · `get_operations_graph` · `get_workflow_coverage` ·
`get_workflow_step_health` · `get_workflow_step_stats` · `query_audit_log` (Admin) ·
`get_support_diagnostics` (Admin)

`get_failure_causes` groups recent failed runs by their normalized message — the server folds out
GUIDs, timestamps and whitespace before grouping, so one recurring fault is one group instead of a
page of near-identical lines. Each group carries the most recent execution id, which
`get_execution_steps` can open.

`get_operations_graph` caps `recent` to the **most recent 200** on top of the server cap and reports
the truncation in `meta.recentToolCap` / `meta.recentWithheldByTool`. The server cap (4,000) is a
render budget for a timeline that draws every bar — for an agent's context window that would be
~900 KB of GUIDs and ISO timestamps. `running` is **never** truncated: that is the answer to "what is
running right now". Windowed totals come from `density[]` anyway, not from the bar list.

### DB / text2sql (Admin; read-only)
`list_db_tables` · `get_db_info` · `run_readonly_sql`. Schema discovery + single read-only SQL
statement against the NodePilot App-DB (the agent does the NL→SQL translation). Read keyword
whitelist + rollback enforced server-side; no write tool. `list_db_tables` hides secret columns
(`PasswordHash`/`EncryptedPassword`) and masks `GlobalVariable.Value`. PostgreSQL `U&"…"` identifiers
and dynamic XML exporters (`query_to_xml` and friends) are blocked outright in the server-side read
guard.

`Workflows`, `WorkflowVersions` and the custom-activity tables are **deliberately not** blocked: the
tools are admin-only, and an admin reads the same rows through DbAdmin anyway. Blocking them would
only have made inventory questions ("which workflows exist?") unanswerable. Every workflow definition
in a `run_readonly_sql` result is redacted on the MCP side exactly like `get_workflow_definition`.
Detection is by content (a JSON object with a `nodes` or `edges` array), so it applies under any
column alias and inside aggregates such as `array_agg`/`json_agg`; a cut-off definition that no longer
parses (`left(...)`, `string_agg`) is masked whole as `***`. Other cells are returned unchanged. For a
whole definition, `get_workflow_definition` remains the more convenient route.

Blocking `DefinitionJson` on the model-facing SQL paths (MCP and the AI chat) was considered and
rejected, because SQL analysis of workflows must keep working there. The accepted limit: a value a
query extracts from inside a definition (JSON path, substring) is no longer a recognisable
definition and is not redacted.

For the remaining secret columns, the following server-side layers apply in the `DbAdminSecretColumns`
contract:

1. If the statement names a protected column → rejection (`protected_column`).
2. Result columns with protected names are masked as `***` as defense in depth.
3. Wildcard projections (`SELECT *`, `alias.*`) and PostgreSQL `TABLE relation` over tables with
   secret columns are rejected, including inside CTEs, derived tables and UNION branches.
   Positional aliases can erase the original column names, so masking alone cannot protect them.
   List the required unprotected columns explicitly; `COUNT(*)` and multiplication remain supported.
4. If the statement serializes a **whole row** of a table with a secret column
   (`to_json`/`row_to_json`/`to_jsonb`/`json_agg`/`::text`/`FOR JSON`/`FOR XML`) → rejection
   (`protected_row_projection`). Layers 1 and 2 both work through **names**; a row serialization never
   names the column and returns it under an innocuous result-column name — so it bypassed both at
   once (security audit 2026-07-26).

These lexical protections are deliberately coarse and also reject harmless casts against secret
tables; explicitly named, unprotected columns work fine. They are not a complete SQL sandbox or a
replacement for database permissions against every provider extension.

### Supporting resources (secrets never surfaced)
`list_machines` · `get_machine` · `create_machine` · `update_machine` · `test_machine` ·
`list_credentials` · `get_credential` · `create_credential` · `update_credential` ·
`list_global_variables` · `create_global_variable` · `update_global_variable` ·
`list_global_variable_folders` · `create_global_variable_folder` · `rename_global_variable_folder` ·
`move_global_variable_folder` · `move_global_variable_to_folder`

### Alerting (notification rules; route secrets never surfaced)
`get_alerting_catalog` · `list_alerting_rules` · `get_alerting_rule` · `create_alerting_rule` ·
`update_alerting_rule` · `test_fire_alerting_rule` · `list_alerting_deliveries`

Webhook route targets in rule, policy, delivery and test-fire output are reduced to scheme, host
and port (`https://hooks.example.com/***`), because user info, path and query can carry tokens.
Updates without `emails`/`webhooks` keep the stored routes; a redacted URL passed back as a
webhook is rejected.

### System alerts (ADR 0008; catalog-driven policies)
`get_system_alert_catalog` · `list_system_alert_policies` · `get_system_alert_policy` ·
`create_system_alert_policy` · `update_system_alert_policy` · `enable_system_alert_policy` ·
`disable_system_alert_policy` · `test_fire_system_alert_policy`

### Canvas assistant (for the in-designer chat — mostly in-process, work on the unsaved definition)
`analyze_workflow` (unreachable nodes / no-trigger / cycles / remote-without-machine / unresolvable
`{{…}}` references / duplicate edges + output variables / `Start-Job` in a hosted runspace; the same
`NodePilot.Core.WorkflowAnalyzer` the AI chat calls, so both surfaces report identical codes; on very
large graphs the duplicate published-name check stops after 2,000,000 ancestor visits and reports
`analysis-budget-exceeded`) ·
`find_unresolved_references` · `get_available_variables` · `check_styleguide` ·
`validate_edge_condition` · `validate_activity_config` · `preview_template_resolution` ·
`suggest_layout` · `diff_workflow_definition` · `get_workflow_node` · `get_failure_context`

### Gated destructive (only when `NODEPILOT_MCP_ALLOW_DESTRUCTIVE=true`)
`test_step` (Operator+, executes a real activity; config override also requires Edit + own lock) ·
`delete_workflow` (Admin) · `force_unlock_workflow` (Admin) · `cancel_all_executions` ·
`delete_machine` (Admin) · `delete_credential` (Admin) · `delete_global_variable` (Admin) ·
`delete_global_variable_folder` (Admin, `recursive=true` also removes subfolders + variables) ·
`delete_alerting_rule` (Admin) · `delete_system_alert_policy` (Admin) ·
`delete_agent_mcp_server` (Admin) · `delete_agent_skill` (Admin) ·
`restart_service` (Admin, `confirm=true`, restarts the Windows service; 409 when it cannot self-restart)

## Agent activities and registries

`list_agent_runs(executionId)` and `get_agent_events(runId, after, pageSize)` read durable
agent history with the owning workflow's read permission. Registry tools are
`list_agent_mcp_servers`, `discover_agent_mcp_tools`, `save_agent_mcp_server`,
`list_agent_skills`, `import_agent_skill`, `set_agent_skill_enabled`,
`delete_agent_mcp_server` and `delete_agent_skill`. Lists/discovery require Admin or
Operator; changes require Admin. Deletes additionally require the destructive-tool gate.
Discovery can start the fixed registered stdio executable. Credentials are write-only.
This MCP server remains stdio; the separate agent MCP client supports stdio and
Streamable HTTP. See [agent activities](ai-agents.md).

## Resources

| URI | Content |
|---|---|
| `nodepilot://activity-catalog` | All activity/trigger types with categories, isTrigger/isRemote flags and output params (in-process). |
| `nodepilot://activity-config-reference` | Curated per-activity purpose + **config-key** schema (key/type/required/description, plus `promptNotes`) — the schema the backend catalog does not carry. Served from `NodePilot.Core` (`Activities/Embedded/activity-config-reference.json`), which is also what the AI prompts render their activity catalog from. |
| `nodepilot://styleguide` | The workflow layout/naming styleguide (`docs/workflow-styleguide.md`), embedded. |

The config-reference is also exposed as the `get_activity_config_reference` tool (client resource
support varies). It is hand-maintained from `src/nodepilot-ui/src/lib/activityConfigFacts.ts` and
the activity config components — keep it in sync when activity configs change.

## Transport

Default is **stdio**: stdout is the JSON-RPC channel, so all logging goes to **stderr** (a stray
`Console.WriteLine` would corrupt the protocol). Tools are registered **explicitly**
(`WithTools<T>()`, never `WithToolsFromAssembly()`) so the gated destructive tools can never be
pulled in by an assembly scan.

**Streamable HTTP (future option):** add the `ModelContextProtocol.AspNetCore` package, build a
`WebApplication`, call `.WithHttpTransport()` and `app.MapMcp()`, and gate it behind a
`NODEPILOT_MCP_TRANSPORT=http` switch in `Program.cs`. Bind to loopback by default. Not built today
(NodePilot's MCP use is local/stdio); the registration code is structured so this drops in without
touching the tools.

## Development

```powershell
dotnet build src/NodePilot.Mcp
dotnet test  tests/NodePilot.Mcp.Tests          # xUnit + WireMock + stdio-process smoke test
```

Architecture mirrors the CLI: `Api/NodePilotApiClient.cs` (one method per endpoint, every non-2xx →
`ApiException`), the DPAPI session store and token refresh from `NodePilot.Core.Clients`
(`TokenStore`, `TokenRefreshHandler`, one implementation for both clients), `Config/` (env-first
resolution). Tools live in `Tools/`, in-process graph/databus analysis in `Analysis/`, mapping
helpers (error mapping, redaction, payload shaping, patch engine) in `Mapping/`.

**New endpoint → new tool:** add the method to `NodePilotApiClient`, add a `[McpServerTool]` method
to the right `Tools/*Tools.cs` class (or `DestructiveTools` if destructive), register the tool type
in `Program.cs` if it is a new class, and add a WireMock-backed test.
