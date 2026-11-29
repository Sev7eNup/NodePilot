# Codebase-Lernplan

Systematischer Einstieg in die NodePilot-Codebase — von außen nach innen, von Modellen zum Runtime-Verhalten. Reihenfolge ist bewusst so gewählt, dass jede Schicht auf der vorherigen aufbaut, ohne dass du vorgreifen musst.

Zeitbudget realistisch: **2–3 Werktage** für ein solides Mental Model.

---

## Phase 0 — Lay of the Land (30–45 min)

Bevor du eine einzige Klasse liest, schau dir die Karte an:

1. [CLAUDE.md](../CLAUDE.md) — Tech-Stack, Modul-Graph, Activity-Typen-Tabelle, Edit-Lifecycle. **Wichtigster Single-Source-of-Truth-Read.**
2. [CONTEXT.md](../CONTEXT.md) — Glossar der Domänenbegriffe, die in Architekturdiskussionen und im Code verwendet werden.
3. [ADR-Index](adr/README.md) — Entscheidungen zu Backup, HA, Identität, API-Verträgen, Hosting und Engine-Semantik. Der Index führt die Records 0001–0018 und ihren jeweiligen Status; ADR 0003 wurde durch 0009 abgelöst, die sequenziellen Teams aus 0016 durch 0017. Für den Runtime-Einstieg besonders [0013 — Junction Fan-In](adr/0013-explicit-junction-fan-in.md), [0014 — Durable Execution Dispatch](adr/0014-durable-execution-dispatch.md) und [0015 — Fail-Closed Edge Conditions](adr/0015-fail-closed-edge-conditions.md) lesen.
4. Den Dependency-Graph aus CLAUDE.md einprägen, insbesondere: `Api → Ai, Engine, Scheduler, Data, Remote, Core, Telemetry`; `Ai → Core`. Core referenziert kein anderes NodePilot-Projekt, enthält aber gemeinsame Logik und Client-Infrastruktur.

**Ziel:** Du sollst auf „warum gibt es Engine **und** Scheduler separat?" und „wer kennt wen?" sofort antworten können.

---

## Phase 1 — Backend, Schicht für Schicht

### 1A. NodePilot.Core — die Sprache des Systems (1–2 h)

Core enthält Models, Enums und Interfaces sowie gemeinsam genutzte Logik: Workflow-Validierung und -Analyse unter `WorkflowDefinitions`, Performance-Sizing unter `Configuration` und HTTP-/Session-/TLS-Infrastruktur unter `Clients`. Es ist die gemeinsame Vertragsschicht und referenziert kein anderes NodePilot-Projekt.

**Reihenfolge:**

1. [src/NodePilot.Core/Enums/](../src/NodePilot.Core/Enums/) — zuerst `ExecutionStatus`, `UserRole`, `AuthProvider`, `FolderPrincipalType` und `SharedFolderRole` lesen; weitere Enums bei den zugehörigen Subsystemen nachschlagen.
2. Die zwei wichtigsten Aggregate:
   - [Workflow.cs](../src/NodePilot.Core/Models/Workflow.cs) — Was ist eine Workflow-Row? Achte auf `DefinitionJson`, `IsEnabled`, `CheckedOutByUserId`/`CheckedOutAt` (Edit-Lock).
   - [WorkflowExecution.cs](../src/NodePilot.Core/Models/WorkflowExecution.cs) + [StepExecution.cs](../src/NodePilot.Core/Models/StepExecution.cs) — Lauf-Historie.
3. Das JSON-Graph-Modell (das, was im `DefinitionJson` parst):
   - [WorkflowGraph.cs](../src/NodePilot.Core/Models/WorkflowGraph.cs) — die Klassen `WorkflowNode`, `WorkflowNodeData` und `WorkflowEdge`. **Hier liegt das eigentliche Workflow-Format**; geparst wird es in `WorkflowDefinitions/WorkflowDefinitionParser.cs`. Vergleiche mit dem JSON-Snippet in CLAUDE.md Abschnitt „Workflow JSON format".
4. Die zwei Engine-Interfaces:
   - [IWorkflowEngine.cs](../src/NodePilot.Core/Interfaces/IWorkflowEngine.cs) — Engine-Public-API.
   - [IActivityExecutor.cs](../src/NodePilot.Core/Interfaces/IActivityExecutor.cs) — Contract, das jede Activity erfüllt. **Eine `ActivityType`-Property und `ExecuteAsync` beschreiben den Executor-Vertrag; Ergebnis und Ausführungskontext stehen in derselben Datei.**
5. Restliche Models nur überfliegen: [Credential.cs](../src/NodePilot.Core/Models/Credential.cs), [ManagedMachine.cs](../src/NodePilot.Core/Models/ManagedMachine.cs), [GlobalVariable.cs](../src/NodePilot.Core/Models/GlobalVariable.cs), [AuditLogEntry.cs](../src/NodePilot.Core/Models/AuditLogEntry.cs).

**Verständnis-Check:** Skizziere auf Papier das ERD von Workflow → WorkflowExecution → StepExecution. Wenn du das ohne IDE-Hilfe kannst, sitzt es.

---

### 1B. NodePilot.Data — Persistenz (45 min)

1. [src/NodePilot.Data/NodePilotDbContext.cs](../src/NodePilot.Data/NodePilotDbContext.cs) — alle `DbSet<>`s + `OnModelCreating` für Indexes/Constraints überfliegen. **Achte auf composite Indexes und Unique-Constraints** — die erzählen die Geschäftsregeln.
2. [src/NodePilot.Data/MigrationBootstrapper.cs](../src/NodePilot.Data/MigrationBootstrapper.cs) — wie wird die DB beim Start aktualisiert. Kurz.
3. [src/NodePilot.Data/CredentialStore.cs](../src/NodePilot.Data/CredentialStore.cs) — Ver-/Entschlüsselung über den konfigurierten `ISecretProtector` (`Secrets:Provider` = `Dpapi`|`AesGcm`). Hier werden die Credential-Passwörter ver- und entschlüsselt (globale Variablen und Notification-Regeln nutzen denselben `ISecretProtector`).
4. [src/NodePilot.Data/Migrations/](../src/NodePilot.Data/Migrations/) — nur die **drei jüngsten** Migrations öffnen, nicht alle. Du willst nur ein Gefühl bekommen, wie EF-Migrations hier aussehen (provider-agnostisch — siehe CLAUDE.md „Database").

---

### 1C. NodePilot.Remote — WinRM in einem Satz (15 min)

1. [IRemoteSessionFactory.cs](../src/NodePilot.Core/Interfaces/IRemoteSessionFactory.cs) (liegt in Core).
2. [src/NodePilot.Remote/WinRmSessionFactory.cs](../src/NodePilot.Remote/WinRmSessionFactory.cs) — wie wird eine PowerShell-Session aufgebaut. Reicht zum Überfliegen.

Mehr brauchst du anfangs nicht. WinRM-Tiefe lohnt erst, wenn du an `runScript` o.ä. baust.

---

### 1D. NodePilot.Engine — das Herzstück (3–4 h, der wichtigste Block)

**Schritt 1 — eine simple Activity lesen, um den `IActivityExecutor`-Vertrag zu verinnerlichen:**

- [DelayActivity.cs](../src/NodePilot.Engine/Activities/DelayActivity.cs) — 30 Zeilen, trivial.
- [LogActivity.cs](../src/NodePilot.Engine/Activities/LogActivity.cs) — minimal, zeigt Logging-Pattern.

**Schritt 2 — eine komplexe Activity, um Variable-Resolution + Result-Shape zu sehen:**

- [RunScriptActivity.cs](../src/NodePilot.Engine/Activities/RunScriptActivity.cs) — Auto-Quoting, strukturierter Output-Capture, Remote-Session-Nutzung. **Das hier ist der Lehrling-Killer-Test** — wenn du verstehst, was hier passiert, hast du 70 % der Engine.
- [BaseActivity.cs](../src/NodePilot.Engine/Activities/BaseActivity.cs) — geteilte Helpers.
- [ConfigExtensions.cs](../src/NodePilot.Engine/Activities/ConfigExtensions.cs) — wie wird `data.config` aus JSON gelesen.

**Schritt 3 — Variable-Resolution + Retry, die quer durch alle Activities laufen:**

- [VariableResolver.cs](../src/NodePilot.Engine/Execution/VariableResolver.cs) — `{{step.output}}`-Auflösung.
- [RetryPolicy.cs](../src/NodePilot.Engine/Execution/RetryPolicy.cs) — backoff-Modi.

**Schritt 4 — der Orchestrator:**

- [StepRunner.cs](../src/NodePilot.Engine/Execution/StepRunner.cs) — führt **einen** Step aus (Retry-Loop, Redaction, Persist); Step-Timeouts setzen die Activities selbst um (z. B. `config.timeoutSeconds` in `RunScriptActivity`).
- [WorkflowEngine.cs](../src/NodePilot.Engine/WorkflowEngine.cs) — **die Datei**, die du dir Zeit nehmen musst. Such gezielt nach:
  - `ExecuteAsync` — Entry-Point eines Laufs.
  - Wie wird die Ready-Queue gefüllt, was sind „Roots"? (siehe CLAUDE.md → „WorkflowEngine — execution model").
  - Wie funktioniert das `inFlight`-Dict? (liegt in `Execution/WorkflowScheduler.cs`)
  - Per-Step-DI-Scope: such die Stelle, an der pro Step ein neuer `IServiceScope` erzeugt wird (`CreateAsyncScope` in `Execution/StepRunner.cs`).
- [StartupRecovery.cs](../src/NodePilot.Engine/Execution/StartupRecovery.cs) — Crash-Recovery beim Boot.

**Schritt 5 — DI-Registrierung:**

- [Program.cs](../src/NodePilot.Api/Program.cs) ruft `AddNodePilotActivities()` auf. Lies den Assembly-Scan in [ServiceCollectionExtensions.cs](../src/NodePilot.Engine/ServiceCollectionExtensions.cs): konkrete `IActivityExecutor`-Typen werden automatisch als scoped Services registriert. Die Metadaten des Activity-Katalogs liegen getrennt davon in `NodePilot.Core/Activities`.

**Verständnis-Check:** Trace gedanklich einen Workflow mit 3 Nodes (Trigger → runScript → returnData). Wo entsteht der `ExecutionId`, welcher Code persistiert den ersten `StepExecution`-Row, wer markiert den letzten Step als `Succeeded`?

---

### 1E. NodePilot.Scheduler — Trigger (30 min)

Nur kurz, weil meiste Logik in Engine bleibt:

1. [src/NodePilot.Scheduler/](../src/NodePilot.Scheduler/) — Ordnerstruktur ansehen.
2. `TriggerOrchestrator` (BackgroundService, 5s-Scan-Loop) — die einzige Klasse, die du wirklich lesen musst.
3. Eine `ITriggerSource`-Implementierung als Beispiel: Schedule oder FileWatcher (Webhooks laufen über den `WebhooksController`, nicht über eine Trigger-Source).

---

### 1F. NodePilot.Api — der HTTP-Layer (2 h)

**Schritt 1 — Host-Setup:**

- [Program.cs](../src/NodePilot.Api/Program.cs) — **lange Datei, aber nicht komplex**. Von oben nach unten lesen:
  - DI-Registrierungen (DbContext-Provider-Switch, Activities, Engine, Stores)
  - Auth-Konfiguration (JWT + optional LDAP/Windows)
  - SignalR-Hub-Mapping (`/hubs/execution`)
  - SPA-Fallback (`MapFallbackToFile("index.html")`)
- [AuthenticationSetup.cs](../src/NodePilot.Api/Hosting/AuthenticationSetup.cs) — JWT-Cookie + Bearer; CSRF liegt in `Api/Security/CsrfMiddleware.cs`.

**Schritt 2 — DTOs (vor den Controllern!):**

- [src/NodePilot.Api/Dtos/](../src/NodePilot.Api/Dtos/) — überfliegen. Sind die Request/Response-Shapes für REST.

**Schritt 3 — Controller in der **richtigen** Reihenfolge:**

1. [AuthController.cs](../src/NodePilot.Api/Controllers/AuthController.cs) — Login/Logout/Me, JWT-Cookie-Setting.
2. [WorkflowsController.cs](../src/NodePilot.Api/Controllers/WorkflowsController.cs) — der Brot-und-Butter-Controller. CRUD + `/duplicate` + `/enable`/`/disable` + `/concurrency-limit` + `/contract`. Die Edit-Lock-Endpoints (`/lock`, `/unlock`, `/publish`, `/force-unlock`) liegen in `WorkflowEditingController.cs`.
3. [WorkflowEditingController.cs](../src/NodePilot.Api/Controllers/WorkflowEditingController.cs) — Edit-Lock-Lifecycle. Lies parallel CLAUDE.md → „Edit lifecycle (SCOrch-style edit lock)".
4. [ExecutionsController.cs](../src/NodePilot.Api/Controllers/ExecutionsController.cs) — List, `/execute`, Cancel, `/cancel-all`, Retry; Resume liegt in `ExecutionDebugController.cs`.
5. [WebhooksController.cs](../src/NodePilot.Api/Controllers/WebhooksController.cs) + [ExternalTriggerController.cs](../src/NodePilot.Api/Controllers/ExternalTriggerController.cs) — anonyme Eingangstore.
6. Den Rest überfliegen — sind alle nach gleichem Muster gebaut.

**Schritt 4 — SignalR Real-time:**

- Such nach `ExecutionHub` (vermutlich `src/NodePilot.Api/Hubs/`). Wer schreibt rein? → der `IExecutionNotifier` (Interface in Core, Impl in Api). Find Usages auf `IExecutionNotifier` zeigt dir alle Event-Quellen.

---

## Phase 2 — Frontend (2–3 h)

### 2A. Bootstrap

1. [main.tsx](../src/nodepilot-ui/src/main.tsx) — Vite-Entry (CSS, i18n, Telemetrie-Bootstrap); der Provider-Stack liegt in `App.tsx`.
2. [App.tsx](../src/nodepilot-ui/src/App.tsx) — **die Routing-Karte**. Hier siehst du alle Pages auf einen Blick.
3. [vite.config.ts](../src/nodepilot-ui/vite.config.ts) — Proxy-Konfiguration (5173 → 5000).

### 2B. Pages in Lern-Reihenfolge

Starte mit **einfach**, eskaliere zu **komplex**:

1. [LoginPage.tsx](../src/nodepilot-ui/src/pages/LoginPage.tsx) — einfaches Form + Auth-Flow. Sieh, wie `methods` discovered wird.
2. [MachinesPage.tsx](../src/nodepilot-ui/src/pages/MachinesPage.tsx) — klassisches CRUD-Pattern. Stellvertretend auch für CredentialsPage, GlobalVariablesPage, UsersPage — alle nach gleichem Schema.
3. [DashboardPage.tsx](../src/nodepilot-ui/src/pages/DashboardPage.tsx) — wie werden Stats aggregiert dargestellt.
4. [ExecutionsPage.tsx](../src/nodepilot-ui/src/pages/ExecutionsPage.tsx) — Listen + SignalR-Live-Updates.
5. [WorkflowsPage.tsx](../src/nodepilot-ui/src/pages/WorkflowsPage.tsx) — Folders + KI-Generierung.
6. [WorkflowEditorPage.tsx](../src/nodepilot-ui/src/pages/WorkflowEditorPage.tsx) — **die Hammer-Seite**. React Flow, Drag&Drop, History/Undo, Edit-Lock-UX, Properties-Panel. Plane dafür einen separaten Nachmittag ein. Stelle dir explizit diese Fragen beim Lesen:
   - Wo lebt der React-Flow-State (`nodes`, `edges`)?
   - Was tut `useWorkflowHistory`?
   - Wie wird `canWrite` berechnet, wie greift es in `nodesDraggable` / `nodesConnectable`?
   - Wo passiert Save (PUT) vs. Publish (atomar)?

### 2C. Designer-Komponenten (nur wenn du am Editor arbeitest)

- [src/nodepilot-ui/src/components/designer/nodes/](../src/nodepilot-ui/src/components/designer/nodes/) — `ActivityNode` (rendert auch Trigger und Junctions), `AgentTeamNode`, `GroupNode`, `StickyNoteNode`.
- [src/nodepilot-ui/src/components/designer/edges/](../src/nodepilot-ui/src/components/designer/edges/) — Custom Edge mit Label und dem Pen-Tool (siehe [Styleguide § 7.2](workflow-styleguide.md)).
- [src/nodepilot-ui/src/components/designer/properties/](../src/nodepilot-ui/src/components/designer/properties/) — per-Activity- und per-Trigger-Config-Komponenten; das `PropertiesPanel` selbst liegt in `components/designer/PropertiesPanel.tsx`.

### 2D. API-Client & State

- [src/nodepilot-ui/src/api/](../src/nodepilot-ui/src/api/) — wie wird HTTP gegen Backend aufgerufen, wo lebt der Auth-Header.
- `src/stores/` zeigt dir, was global im Zustand liegt vs. was per-Page-State ist (`useDesignStore` hält nur die gespeicherten Designer-Darstellungseinstellungen).

---

## Phase 3 — End-to-End-Trace eines konkreten Falls

**Das ist der wichtigste Schritt — er bindet Backend und Frontend zusammen.**

Nimm dir den User-Flow „User klickt **Run** auf einen Workflow" und folge dem Pfad:

1. **UI:** Run-Button in WorkflowEditorPage oder WorkflowsPage → API-Call `POST /api/workflows/{id}/execute`.
2. **Controller:** `ExecutionsController.Execute(...)` → erzeugt über die Execution-Dispatch die `WorkflowExecution`-Row mit Status=`Pending` → returnt 202.
3. **Dispatch:** Verfolge `ExecutionDispatchOutboxItem` vom atomaren Admission-Commit über `ExecutionDispatchWorker` bis zum `IWorkflowEngine`.
4. **Engine:** `WorkflowEngine.ExecuteAsync` → Roots ermitteln → Ready-Queue füllen → `StepRunner` pro Node → Activity-Resolution via DI-Scope.
5. **Activity:** `RunScriptActivity.ExecuteAsync` → Variable-Resolution → lokaler PowerShell-Prozess oder (mit Zielmaschine) WinRM-Session → Result; die Output-Redaction erfolgt danach im `StepRunner`.
6. **Persist:** `StepExecution` wird mit Output + ErrorOutput + OutputParametersJson geschrieben.
7. **Notify:** `IExecutionNotifier.StepCompletedAsync` → SignalR-Push an `/hubs/execution`.
8. **UI:** ExecutionsPage / WorkflowEditorPage hört SignalR-Events ab und re-rendert.

Mach dir dabei eine handschriftliche Skizze (oder draw.io). **Wer eine eigene Skizze hat, hat verstanden.**

---

## Phase 4 — Hands-on Übungen (optional, aber stark empfohlen)

Wenn du nur liest, vergisst du. Drei kleine Aufgaben, sortiert nach steigender Tiefe:

1. **Trivial:** Setze einen Breakpoint in `RunScriptActivity.ExecuteAsync`, starte API+UI lokal (Postgres-Cluster vorher hochfahren, siehe CLAUDE.md „Running the project"), trigger einen Test-Workflow, beobachte die Variable-Resolution.
2. **Mittel:** Füge eine neue Activity hinzu — z.B. `currentTime` die einfach `DateTime.UtcNow` als Output liefert. Folge der Checkliste in CLAUDE.md → „Architecture conventions → New activity". Du wirst genau einmal an jeder relevanten Stelle vorbeikommen.
3. **Anspruchsvoll:** Lies einen offenen Issue im GitHub-Tracker ([docs/agents/issue-tracker.md](agents/issue-tracker.md) für Setup) und versuche, ohne zu coden, allein aus dem Wissen welche Files angefasst werden müssten.

---

## Phase 5 — Speziell-Themen (nur on demand)

Diese liest du, wenn du sie wirklich brauchst — nicht prophylaktisch:

- **Sicherheit/Auth:** [docs/ldap-windows-sso.md](ldap-windows-sso.md), [src/NodePilot.Api/Security/](../src/NodePilot.Api/Security/)
- **HA Active/Passive:** Cluster-Leader-Election ([ADR 0002](adr/0002-active-passive-ha.md), [enterprise-features.md](enterprise-features.md))
- **Audit-Pipeline:** [src/NodePilot.Core/Audit/](../src/NodePilot.Core/Audit/) (`IAuditStager`) + [src/NodePilot.Api/Audit/](../src/NodePilot.Api/Audit/) (`AuditWriter`)
- **KI-Features:** [docs/ai-features.md](ai-features.md), [src/NodePilot.Ai/](../src/NodePilot.Ai/) (LLM-Stack) + [src/NodePilot.Api/Ai/](../src/NodePilot.Api/Ai/) (HTTP-Glue: SSE-Writer, Error-Codes, plus die Knowledge-Reader für SQL/Settings und die Agent-Team-Draft-Auflösung)
- **Deployment:** [deploy/README.md](../deploy/README.md)
- **CLI:** [src/NodePilot.Cli/](../src/NodePilot.Cli/) — komplett eigenständig, nur HTTP-Client
- **Testing-Patterns:** [tests/NodePilot.Engine.Tests/](../tests/NodePilot.Engine.Tests/) — schau dir 2–3 Tests an, dann hast du das Naming + Mocking-Pattern

---

## Praktische Tipps

- **Reading-Tool:** Nutz VSCode's „Find All References" (F12 + Shift+F12) — gerade in Engine ist sie Gold wert.
- **Don't go alphabetic.** Ordnerinhalte alphabetisch durchzulesen funktioniert nie. Folge Aufruf-Pfaden.
- **JSON-Fühlung:** Öffne [scripts/test-master-all-activities.json](../scripts/test-master-all-activities.json) und [workflow-example.json](../src/NodePilot.Ai/Prompts/workflow-example.json) parallel zur Engine — das gibt dir Input/Output-Beispiele direkt vor Augen.
- **Zeitbudget:** Plane **realistisch 2–3 Werktage** für ein solides Mental Model. Die WorkflowEngine + WorkflowEditorPage sind je 1–2 Stunden, nicht 10 Minuten.
