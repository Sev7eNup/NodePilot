# Security Policy

NodePilot executes PowerShell across a Windows estate and holds the credentials to do it. Reports about it are welcome and are taken seriously.

## Reporting a vulnerability

**Use GitHub's private vulnerability reporting:** [Report a vulnerability](https://github.com/Sev7eNup/NodePilot/security/advisories/new).

That channel remains private until an advisory is published. A suspected vulnerability does **not** belong in a public issue, a pull request or a discussion, because a public issue is a disclosure.

What helps a report land:

- affected version (`np --version`, the installer file name, or the commit)
- install shape: desktop app, Windows service, or from source
- what an attacker gains, not only what misbehaves
- the smallest reproduction you have: a request, a workflow JSON, a config snippet

NodePilot is a single-maintainer project. A first reply is to be expected within **7 days** and an assessment within **30 days**. Should a report be confirmed, the fix ships in the next release and the finding is recorded in [`docs/security-findings.md`](docs/security-findings.md) with its fix and test. Credit in the advisory if you want it, none if you prefer.

## Supported versions

| Version | Supported |
|---|---|
| Latest release | Yes |
| Anything older | No, upgrade first, then report if it persists |

Only the newest release receives fixes. There are no maintenance branches. NodePilot upgrades in place and rolls back on failure, which means that "upgrade first" is a realistic ask rather than a deflection.

## Scope, what is a vulnerability here, and what is not

The [threat model](docs/threat-model.md) collects trust boundaries, credential scope,
agent restrictions and their regression evidence. It also defines the remaining deployment
checks for an independent reviewer.

Some behaviour that looks like a hole is a documented product decision. Reporting these is fine, but they are closed as intended rather than fixed:

- **Operator can run code as the service identity.** `Operator` is deliberately a *trusted automation author*. A local activity without a target machine runs under the NodePilot service identity; its process/runspace depends on the activity and engine configuration. **Folder RBAC scopes supported workflow access. It is not a sandbox around the code an Operator writes.** Escalation from Viewer, or across a folder boundary the RBAC model claims to hold, *is* in scope.
- **Credentials are global automation resources.** Admin and Operator can list credential metadata, create and update credentials, and use them in automation; only Admin can delete them. Folder permissions do not partition this vault. Passwords are not returned by the credential API.
- **`localhost` / `127.0.0.1` / `::1` without credentials skips WinRM** and uses local execution under the service identity. Agent tools additionally require explicit service-identity selection and administrator opt-in.
- **The release installers are signed with a self-signed publisher certificate**, so Windows reports an untrusted root and SmartScreen warns on a downloaded file. This is a cost decision, not a defect. The thumbprint is published in the release notes, and the artifact is verified against a pinned thumbprint at install time. See [the deployment guide](docs/deployment-guide.md#first-run-the-smartscreen-prompt).
- **Development configuration is deliberately relaxed.** `appsettings.Development.json` turns the hardening flags off so that local iteration works without certificates. A finding that only reproduces under `ASPNETCORE_ENVIRONMENT=Development` is not a product vulnerability. A finding that a hardening flag *fails to hold* in production is.
- **Audit findings closed by maintainer decision.** Their fixes made, or would have made, existing usage stricter, so they were withdrawn, reverted or not started. The behaviour below is intended. Findings with the same root cause on the same surface are closed without a fix, also when they come from automated audits or PR reviews:
  - Connection tests (SMTP, LLM, LDAP) use the stored secret with the draft's destination and transport (#900). External MCP servers get their stored credentials over plain HTTP too (#903).
  - Passwords from `generateText` and OAuth tokens from `restApi` responses are ordinary values in output, history, logs and debug snapshots (#905, #901, #1142).
  - Synchronous child runs in the caller's own folder need no separate folder grant (#895).
  - An unreadable AD `userAccountControl` does not lock a user out (#892). A SCIM group `PATCH` refreshes every member of the group (#893).
  - Account changes made by a restore or through DB Admin revoke no sessions and cancel no running work (#894).
  - `Webhook:RequireSecret` is not validated as a boolean (#899).
  - The admin MCP SQL reader and the AI knowledge SQL results return workflow definitions unredacted (#902, #1135).
  - Dashboard failure causes keep their stored text and outlive execution retention (#904).
  - `waitForCondition` with `pathExists` checks any path, including UNC paths and junctions (#906).
  - The Engine Switcher confirms reconciliation against the workflows its CLI profile can see (#917).
  - Prometheus and OTLP endpoints accept plain `http://` to any host together with credentials or headers (#866).
  - DB Admin write mode protects audit storage through its statement check only, without a separate database login or a guard in the database (#861).
  - Agent results, journal content and live agent events are visible to everyone who can read the workflow, Viewers included. Tool content reaches the model with pattern-based redaction only (#788).
  - Workflow names and metric series on the observability routes are not filtered by folder access (#918).
  - Alerting rule views, delivery history and test summaries show the full webhook destination URL (#931).
  - Execution error search matches the stored text, not the text after the current redaction patterns (#929).
  - The workflow assistant may ask for and accept the real value of a masked field in chat (#928).
  - Edge conditions may name steps in parallel branches; save and publish do not reject them (#863).
  - A malformed `successExitCodes` value counts as empty (#975).
  - A provisioning seed without users is accepted; the first administrator then comes from the setup token or the `bootstrap` group (#977).
  - `np exec list` without `--limit` returns the complete execution history (#991).
  - After a waitAny or waitNofM decision, earlier steps on the discarded branch run to completion; only the immediate predecessor is cancelled (#955).
  - SQL activity results and the database trigger preview are limited by rows, not by bytes (#956). Prometheus range query responses are read without a size budget (#989).
  - OIDC identity and group lookups use the general database timeout, not the short authentication budget (#920).
  - Prometheus proxy queries are limited by metric name, not by application or instance labels (#924).

In scope, and worth reporting, apart from the decisions above: authentication and session handling, privilege escalation between roles, cross-tenant or cross-folder data exposure, SSRF and injection paths, secret leakage into logs, audit or output, credential handling at rest, as well as anything that lets an unauthenticated caller reach an authenticated surface.

## What NodePilot does on its own behalf

The following is context rather than a promise that it is sufficient. Every PR runs Gitleaks over the full reachable history and a transitive NuGet vulnerability gate, and `npm audit` covers the three Node workspaces on every PR that touches code. CodeQL is scoped per language: C# sources and the build inputs that shape their compilation trigger the C# analysis, TS/JS sources and `package-lock.json` trigger the TypeScript one, and a PR that changes neither triggers no analysis. Every failure path inside that detection step ends at analysing both languages, and every push to `main` that touches code, plus a weekly schedule, analyses both. Resolved findings are registered in [`docs/security-findings.md`](docs/security-findings.md). The security roadmap lives in [`docs/roadmap.md`](docs/roadmap.md).
