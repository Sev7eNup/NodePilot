# Artikelplan für die lokale SEO-Vorschau

## Current publication state: 2026-12-05

The site was deployed on 2026-12-05, so both articles of this round carry that date.
Execution Policy (`powershell-execution-policy`) took the deployment date in place of the
prepared 2026-12-01. AI Workflow Automation (`ai-workflows`) is published in German and
English and is now the featured article; its text was shortened to the same seven
sections beforehand. The production build (`NP_BLOG_PREVIEW=0`) lists thirteen published
articles and eight drafts.

## Publication state: 2026-12-01

The Execution Policy article (`powershell-execution-policy`), planned for November 22,
was prepared for publication in German and English and became the featured article. The
production build listed twelve published articles and nine drafts at that point. AI
Workflow Automation (`ai-workflows`, planned for November 29) was still a draft and was
rechecked against the product on 2026-12-01.

The four code blocks match between DE and EN and parse under Windows PowerShell
5.1.26100.10068. The read-only checks, the download marker and `Unblock-File` ran
against a temporary file; no execution policy was changed. All eleven external and
internal link targets returned HTTP 200.

## Publication state: 2026-11-20

The try/catch article (`powershell-try-catch`), originally planned for November 15,
was published in German and English on **2026-11-20** at the user's request. It is
the featured article. The catalog now contains eleven published articles and ten
drafts. Both gMSA publications remain available with their original publication
dates. The scheduled-task guide links to the new article and has a modification
date of 2026-11-20.

Execution Policy remains planned for **2026-11-22**, followed by AI Workflow
Automation on **2026-11-29**. Both remain drafts; no automatic deployment is set up.

The publication changes are committed together with this note. The verified build, previous live files,
source patch and checks are backed up in
`E:/NodePilot/out/website-publications/2026-11-20/`.
See the [publication record](testing/try-catch-publication-2026-11-20.md).
The older state and worktree notes below are historical.

## Confirmed publication sequence: 2026-11-09

The user accepted the following weekly sequence on 9 November 2026. Dates use Europe/Berlin; each release includes German and English together.

| Planned date | Article | Slug |
| --- | --- | --- |
| 2026-11-15 | PowerShell try/catch: Fehler erkennen und Aufträge zuverlässig abbrechen | `powershell-try-catch` |
| 2026-11-22 | PowerShell Execution Policy: warum ein Skript nicht startet | `powershell-execution-policy` |
| 2026-11-29 | AI Workflow Automation für Windows: vom Prompt zum geprüften PowerShell-Ablauf | `ai-workflows` |

All three bilingual articles and their example validation were prepared before this sequence was agreed. Try/catch was published first on November 20 because both later articles link to it. Before each remaining publication, review the current source and live state, check the article's examples and links, set the actual publication date, and run the production website checks. Before the AI article, recheck the described features against the current product. Preserve the user's preference for concise prose and omission of the introductory lab-date/environment paragraph.

The dates are the agreed editorial plan. Articles remain drafts until their publication step; no automatic deployment or reminder has been configured. Use the publication worktree identified below and preserve the 2 and 8 November changes. The suggested follow-up topics `verify-results` and `scorch-migration` have no confirmed dates.

## Publication state: 2026-11-08

The gMSA diagnosis (`gmsa-troubleshooting`) is published in German and English with the actual date **2026-11-08**. The scheduled-task guide (`gmsa-scheduled-task`) remains published with its original date **2026-11-02** and the introductory lab paragraph removed at the user's request. Both the foundation article and the scheduled-task guide now link to the diagnosis and carry an update date of 2026-11-08. The catalog contains ten published articles and eleven drafts; try/catch, AI workflows and Execution Policy remain drafts without a new publication date.

The current publication source is in `E:/NodePilot-worktrees/publish-gmsa-diagnosis-2026-11-08`, branch `docs/publish-gmsa-diagnosis-2026-11-08`, uncommitted and unpushed. This includes restoration of the 2 November changes, which were missing from the primary worktree. The restored baseline was verified against the live website before the new publication. Incorporate these changes before any future deployment from another checkout. A recovery patch and the publication record are also saved under `E:/NodePilot/out/website-publications/2026-11-08/`.

The worktree references, draft statuses and counts below describe the historical preparation. The original four-article patch must not be applied unchanged. See the [8 November publication record](testing/gmsa-publication-2026-11-08.md).

## Wiederaufnahme am 01.11. und 08.11.2026

Am 25.10.2026 hat der Nutzer den vorbereiteten Stand bestätigt: „merke dir jetzt alles und wir machen das dann am 01. und 08.“ Beide Termine beziehen sich auf Europe/Berlin. Bis zur gemeinsamen Wiederaufnahme bleiben die Artikel Entwürfe; es ist keine automatische Veröffentlichung oder Erinnerung eingerichtet.

- **Arbeitsstand:** `E:/NodePilot-worktrees/seo-gmsa`, Branch `docs/seo-gmsa-expansion`. Die Änderungen sind lokal und nicht committed oder gepusht. Den vorhandenen Arbeitsbaum einschließlich neuer Dateien erhalten; nicht vom gemeinsamen Git-Basisstand neu beginnen.
- **01.11.2026:** Vier Artikel jeweils DE/EN: gMSA-Aufgabenplanung, PowerShell try/catch, AI Workflow Automation und PowerShell Execution Policy. Einstieg: [vollständiges Artikelpaket](seo-release-2026-11-01.md). Der [Veröffentlichungspatch](seo-release-2026-11-01.patch) liegt bereit und ist nicht angewendet. Vor Übernahme Änderungen seit dem 25.10. prüfen, dann die beschriebenen Build-/Linkprüfungen ausführen. Das Paket enthält auch Kontextlinks und Aktualisierungsdaten bestehender Beiträge.
- **08.11.2026:** gMSA-Diagnose `gmsa-troubleshooting`, DE/EN. Beide Texte sind bereits geschrieben und im Labor geprüft. Am Veröffentlichungstag Status und tatsächliches Datum setzen, Kontextlinks aus gMSA-Grundlagen und Aufgabenanleitung ergänzen und die Website-Prüfungen ausführen. Dafür liegt noch kein eigener Veröffentlichungspatch vor.
- **Validierung:** [neue November-Artikel](testing/seo-november-content-validation.md): zwölf Skriptprüfungen unter Windows PowerShell 5.1, 34 Website-Tests, vier Browserprüfungen, TypeScript und Lint bestanden. [gMSA-Laborbericht](testing/gmsa-content-validation.md) separat beachten. PowerShell 7 und ein modellgestützter Remote-Workflow wurden für die neuen Beispiele nicht ausgeführt.
- **Recherche:** [70 kostenlose Keyword-Prüfungen](seo-free-keywords-2026-10-25.md), jeweils USA und Deutschland, mit 61 exakten Formulierungen samt Volumenklasse je Land. Klassen sind keine exakten Suchzahlen; Fehlwerte sind nicht null. Execution Policy wurde später auf Nutzerhinweis ergänzt und hat noch keinen gemessenen Volumenwert. Der vollständige Bericht liegt außerdem in [OpenSEO](http://localhost:3001/p/2e3743a3-2a45-4077-b238-6f207f6971fa/reports/677b1064-423f-4ec9-9ff4-53f9fca8d9dd).
- **Weitere SEO-/LLM-Arbeit:** [LLM-Auffindbarkeit](llm-discoverability-2026-10-25.md) und [GSC-/Indexierungsstand](seo-research-2026-10-25.md) bei Wiederaufnahme heranziehen. Keine neuen Ranking- oder Indexierungsbehauptungen ohne neue Messung. Die genannte gMSA-Position 17 war eine einzelne SERP-Beobachtung, kein stabiler GSC-Durchschnitt.
- **Rahmen:** Nur kostenlose SEO-Dienste; keine neuen DataForSEO-Aufrufe. Wiederholte Ahrefs-CAPTCHAs begrenzten die Erhebung zeitweise. Produktionsabrufe von nodepilot.run waren wegen 503 ausgesetzt; keine automatischen Abfrageserien bei Wiederaufnahme starten. Ein dauerhafter lokaler Vorschauprozess konnte wegen einer automatischen Sicherheitsablehnung nicht gestartet werden; die Build-/Browserprüfungen waren zuvor erfolgreich.

Die Terminbestätigung hält die geplante gemeinsame Durchführung fest. Sie startet heute weder Deployment noch Git-Übertragung. Für die Veröffentlichung am jeweiligen Tag den vorhandenen Prozess mit dem dann aktuellen Stand verwenden.

Stand 25.10.2026: Alle 21 Beiträge sind zweisprachig eingebunden. Acht Beiträge sind veröffentlicht, zuletzt PowerShell 5.1 und 7 am 25.10.2026. Die übrigen 13 Beiträge bleiben Entwürfe und erscheinen nur in der lokalen Vorschau. Das [vorbereitete Paket für den 01.11.2026](seo-release-2026-11-01.md) enthält gMSA-Aufgabenplanung, den neuen try/catch-Artikel, den überarbeiteten AI-Workflow-Beitrag und den ergänzten Artikel zu Execution Policy, jeweils DE/EN. Der Nutzer hat die vollständige Vorbereitung einschließlich Schreiben und Anpassen beauftragt; heute erfolgt keine Veröffentlichung.

Die Suchfragen beschreiben die Absicht der Artikel. Nicht alle Fragen sind nach Suchvolumen validiert. Die [Erhebung vom 25.10.2026](seo-research-2026-10-25.md) dokumentiert die geprüften gMSA-/PowerShell-Detailfragen, ihre Grenzen und die nächsten Messungen. Nach Veröffentlichung in Search Console nach Sprach-URL, Artikel, Land und Einstiegsseite auswerten.

Jeder Artikel hat im Katalog zusätzlich einen Such-Titel (`seoTitle`, höchstens 60 Zeichen, Suchbegriff vorn) für `<title>` und Schema sowie eine Meta-Beschreibung (`summary`, 120–160 Zeichen). Die sichtbare H1 bleibt der redaktionelle `title`. Längen und Eindeutigkeit prüft `src/site/blog-build.test.mjs`.

| Beitrag / Pfad | Hauptfrage (DE / EN) | Zielgruppe | Einstiegsseite | Doku-Kapitel | Stand |
| --- | --- | --- | --- | --- | --- |
| [Warum NodePilot: von PowerShell-Skripten zu Windows-Workflows](https://www.nodepilot.run/blog/why-nodepilot/) | Warum braucht eine Skriptsammlung einen Workflow-Orchestrator? / Why does a script collection need workflow orchestration? | Windows-/PowerShell-Admins | `powershell-automation` | `getting-started/introduction` | Veröffentlicht: 2026-09-20 |
| [SCOrch-Runbooks importieren und das Ergebnis prüfen](https://www.nodepilot.run/blog/scorch-import/) | Was übernimmt der SCOrch-Import und was muss ich nacharbeiten? / What does the SCOrch import preserve and what needs review? | SCOrch-Anwender | `scorch-alternative` | `import-export` | Veröffentlicht: 2026-09-20 |
| [Einen ersten Workflow mit NodePilot erstellen](https://www.nodepilot.run/blog/first-workflow/) | Wie führe ich meinen ersten PowerShell-Workflow aus und prüfe sein Ergebnis? / How do I run and verify my first PowerShell workflow? | Windows-/PowerShell-Admins | `powershell-automation` | `getting-started/quickstart` | Veröffentlicht: 2026-09-27 |
| [Ein grüner Status ist noch kein erfolgreicher Auftrag](http://127.0.0.1:5190/blog/verify-results/) | Welche Nachweise zeigen, dass ein Auftrag fachlich erfolgreich war? / What evidence proves that an automation task achieved its outcome? | Windows-/PowerShell-Admins | `powershell-automation` | `observability` | Lokale Vorschau |
| [Was von einem SCOrch-Runbook beim Umzug erhalten bleiben muss](http://127.0.0.1:5190/blog/scorch-migration/) | Wie bleiben Datenübergaben und Fehlerpfade bei einer Migration erhalten? / How do data contracts and failure paths survive a migration? | SCOrch-Anwender | `scorch-alternative` | `import-export` | Lokale Vorschau |
| [gMSA: Dienstkonten ohne manuell verteilte Kennwörter](https://www.nodepilot.run/blog/gmsa-service-accounts/) | Wie prüfe ich gMSA-Dienstkonten und ihre tatsächlichen Zugriffsrechte? / How do I verify gMSA service accounts and their actual permissions? | Windows-Administratoren und Betreiber | `self-hosted-automation` | `configuration/remote-execution` | Veröffentlicht: 2026-10-18 |
| [PowerShell 5.1 und 7: Die Laufzeit gehört zum Auftrag](https://www.nodepilot.run/blog/powershell-51-and-7/) | Was muss ich beim Wechsel zwischen PowerShell 5.1 und 7 testen? / What should I test when switching between PowerShell 5.1 and 7? | Windows-/PowerShell-Admins | `powershell-automation` | `activities-reference` | Veröffentlicht: 2026-10-25 |
| [Ein PowerShell-Skript als geplante Aufgabe mit gMSA ausführen](https://www.nodepilot.run/blog/gmsa-scheduled-task/) | Wie führe ich eine geplante PowerShell-Aufgabe mit gMSA aus und prüfe ihren Zugriff? / How do I run a scheduled PowerShell task with a gMSA and verify its access? | Windows-/PowerShell-Admins | `powershell-automation` | `configuration/remote-execution` | Veröffentlicht: 2026-11-02 |
| [Test-ADServiceAccount liefert False: das gMSA auf dem Host prüfen](https://www.nodepilot.run/blog/gmsa-troubleshooting/) | Was prüfe ich, wenn Test-ADServiceAccount False liefert? / What should I check when Test-ADServiceAccount returns False? | Windows-Administratoren und Betreiber | `self-hosted-automation` | `configuration/remote-execution` | Veröffentlicht: 2026-11-08 |
| [Ein Wartungsfenster ist eine Betriebsvereinbarung](http://127.0.0.1:5190/blog/maintenance-windows/) | Welche Starts sperrt ein Wartungsfenster und was passiert mit laufender Arbeit? / Which starts does a maintenance window block and what happens to running work? | Betreiber und Administratoren | `self-hosted-automation` | `triggers` | Lokale Vorschau |
| [Ein fehlgeschlagener Lauf, vollständig rekonstruiert](http://127.0.0.1:5190/blog/failure-analysis/) | Wie rekonstruiere ich einen fehlgeschlagenen Lauf bis zur Ursache? / How do I reconstruct a failed execution from start to cause? | Windows-/PowerShell-Admins | `powershell-automation` | `deployment/logs` | Lokale Vorschau |
| [Automatisierung braucht einen Ausschalter](http://127.0.0.1:5190/blog/stopping-automation/) | Welche Wirkung haben Abbruch, Startsperre und das Stoppen entfernter Arbeit? / What do cancellation, start blocking and stopping remote work actually do? | Betreiber und Administratoren | `self-hosted-automation` | `api/workflow-control` | Lokale Vorschau |
| [Welche Aufgaben bewusst manuell bleiben dürfen](http://127.0.0.1:5190/blog/when-to-stay-manual/) | Welche Arbeit sollte bewusst manuell bleiben? / Which tasks should deliberately remain manual? | Verantwortliche für Automatisierung | `self-hosted-automation` | `concepts/workflows` | Lokale Vorschau |
| AI Workflow Automation für Windows (`ai-workflows`) | Wie wird aus einem KI-Prompt ein überprüfbarer PowerShell-Workflow? / How do you turn an AI prompt into a verifiable PowerShell workflow? | Windows-/PowerShell-Admins | `powershell-automation` | `ai-features` | DE/EN überarbeitet; Dienstcheck lokal geprüft; Paket 01.11. |
| [PowerShell try/catch: Fehler erkennen und Aufträge zuverlässig abbrechen](https://www.nodepilot.run/blog/powershell-try-catch/) | Warum läuft ein PowerShell-Skript trotz Fehlermeldung weiter? / Why does a PowerShell script continue after an error? | Windows-/PowerShell-Admins | `powershell-automation` | `activities-reference` | Veröffentlicht: 2026-11-20 |
| PowerShell Execution Policy (`powershell-execution-policy`) | Welche Execution Policy blockiert mein PowerShell-Skript? / Which execution policy is blocking my PowerShell script? | Windows-/PowerShell-Admins | `powershell-automation` | `activities-reference` | Neuer Entwurf DE/EN; Diagnose und Downloadmarkierung geprüft; Paket 01.11. |
| [WinRM verstehen: Was eine erfolgreiche Verbindung tatsächlich belegt](https://www.nodepilot.run/blog/winrm/) | Was belegt ein erfolgreicher WinRM-Verbindungstest tatsächlich? / What does a successful WinRM connection test actually prove? | Windows-Administratoren und Betreiber | `self-hosted-automation` | `configuration/remote-execution` | Veröffentlicht: 2026-10-18 |
| [Einen bestehenden WinRM-Zugang um HTTPS erweitern](https://www.nodepilot.run/blog/winrm-https/) | Wie erweitere ich einen bestehenden WinRM-Zugang um HTTPS? / How do I add HTTPS to an existing WinRM connection? | Windows-Administratoren und Betreiber | `self-hosted-automation` | `security/hardening` | Veröffentlicht: 2026-10-18 |
| [Automatisierung im Windows-Betrieb: Welche Arbeit den Aufwand lohnt](http://127.0.0.1:5190/blog/windows-automation/) | Welche Windows-Aufgaben rechtfertigen den Aufwand der Automatisierung? / Which Windows tasks justify the cost of automation? | Windows-/PowerShell-Admins | `powershell-automation` | `concepts/workflows` | Lokale Vorschau |
| [System Center 2016 Orchestrator: Das Supportende am 11. Januar 2027 planen](https://www.nodepilot.run/blog/orchestrator-2016-end-of-support/) | Was bedeutet das Supportende von SCOrch 2016 und welche Wege gibt es? / What does the end of support for SCOrch 2016 mean, and which paths exist? | SCOrch-Anwender | `scorch-alternative` | `import-export` | Veröffentlicht: 2026-10-07 |
| [Workflow-Automatisierung: vom Runbook zum ausführbaren Ablauf](http://127.0.0.1:5190/blog/workflow-automation/) | Wie wird aus einem dokumentierten Runbook ein automatisierter Workflow? / How does a documented runbook become an automated workflow? | Windows-Administratoren und SCOrch-Anwender | `powershell-automation` | `designer/overview` | Lokale Vorschau |

## Freigabe und Daten

- Redaktionelle Quellen: `src/nodepilot-docs-ui/content/blog/`. Die vorhandenen Inhalte und Quellen wurden übernommen; Hinweise auf konstruierte Beispiele und abweichende Screenshots bleiben sichtbar.
- Katalog: `src/nodepilot-docs-ui/src/site/blog-catalog.json`. Er enthält Frage, Zielgruppe, Sprache, verwandte Beiträge, Einstieg und Doku-Ziel pro Beitrag.
- `NP_BLOG_PREVIEW=1` schaltet alle Vorschauen beim Build frei. Vorschauartikel tragen `noindex, follow` und stehen nicht in der Sitemap. Ohne diese Variable enthält der Build nur freigegebene Artikel und verlinkt keine Entwürfe.
- Zur tatsächlichen Veröffentlichung den geprüften Beitrag auf `published` setzen und `publishedAt` mit dem wirklichen Datum befüllen. Erst dann den Produktionsbuild für nodepilot.run erstellen. Datum und Status werden beim Build validiert.
- `modifiedAt` nur bei einer tatsächlichen inhaltlichen Aktualisierung bereits veröffentlichter Artikel setzen, nicht bei jedem Build. Die redaktionelle Aktualisierung der beiden bestehenden Artikel ist auf den 27.09.2026 datiert.
- Die Daten der beiden bestehenden Artikel beruhen auf dem ersten erfolgreichen Pages-Deployment mit Website-Inhalt: Commit `62341af11a2b227a026c12e9448dc28f2f8c791c`, abgeschlossen am 20.09.2026 um 21:49:07 UTC. Der frühere erfolgreiche Lauf vom 17.09. enthielt die Projektwebsite noch nicht.
- Der sichtbare Urheber und das Schema nennen vorerst das Projekt NodePilot. Eine persönliche Autorenangabe wird erst nach Bestätigung verwendet.

## Sinnvolle nächste Reihenfolge

Die aktuelle [kostenlose Keyword-Auswertung vom 25.10.2026](seo-free-keywords-2026-10-25.md) umfasst 70 Begriffe für USA und Deutschland. PowerShell try/catch und AI workflow automation zeigen jeweils >1.000 in den USA und >100 in Deutschland. Die daraus abgeleiteten Artikel sind für das Paket am 01.11. ausgearbeitet. „PowerShell execution policy“ kam anschließend auf Nutzerhinweis hinzu; für diese genaue Formulierung wurde noch kein Suchvolumen gemessen. Sie wird nicht nachträglich als Teil der 70er-Erhebung ausgegeben.

Die frühere [Prüfung von 50 Suchbegriffen](seo-50-keywords-2026-10-25.md) bleibt als qualitative Grundlage erhalten; die neuere Erhebung ergänzt ihre damaligen Fehlwerte. Weitere Themen nach dem vorbereiteten Paket sind Ergebnisprüfung und allgemeine Aufgabenplanungsprobleme; WinRM und Automatisierungseinstiege gezielt im Bestand verbessern.

Grundlage sind die DataForSEO-Erhebung vom 18.10.2026 und die Detailrecherche vom 25.10.2026. Die neuen Detailfragen besitzen wesentlich weniger messbare Nachfrage als „gMSA“ insgesamt; die Reihenfolge berücksichtigt zusätzlich Zielgruppenpassung und eigene überprüfte Beispiele. Ein Beitrag pro Woche ist ein redaktioneller Arbeitsrhythmus, kein Rankingfaktor und kein Beleg kausaler Wirkung.

1. Erschienen: Erster Workflow (27.09.2026), Supportende SCOrch 2016 (07.10.2026), WinRM-Grundlagen, WinRM über HTTPS und gMSA (18.10.2026), PowerShell 5.1 und 7 (25.10.2026), gMSA-Aufgabenplanung (02.11.2026), gMSA-Diagnose (08.11.2026), PowerShell try/catch (20.11.2026).
2. Offen aus dem Paket vom 01.11.2026: Execution Policy (`powershell-execution-policy`) und AI Workflow Automation (`ai-workflows`), jeweils DE/EN vorbereitet. Termine siehe „Confirmed publication sequence“.
3. Exit-Code (`verify-results`), anhand neuer Suchdaten und Überschneidung mit dem Aufgabenartikel überarbeiten.
4. PowerShell-7-Aufgabenplanung beziehungsweise Modulkompatibilität nur nach zusätzlicher Nachfrage-/Inhaltsprüfung als eigene Beiträge aufnehmen; bislang keine bestätigte starke Nachfrage für die abgefragten Detailformulierungen.
5. Windows-Automatisierung, SCOrch-Migration und Workflow-Automatisierung nach tatsächlichen Suchanfragen priorisieren. SCOrch-Migration erreicht trotz geringer gemessener Nachfrage eine passende Zielgruppe.

Beide gMSA-Vertiefungen sind veröffentlicht; ihre Kontextlinks beschreibt der Abschnitt „Publication state: 2026-11-08“. Für künftige Artikel gilt weiter: Kontextlinks im Fließtext veröffentlichter Artikel erst zusammen mit dem Zielartikel ergänzen, damit vorher keine Entwurfs-URLs öffentlich verlinkt werden.

Die Search-Console-Verbindung wurde am 25.10.2026 erneuert. Für 25.09.–22.10. liegen 11 Klicks und 360 Property-Impressionen vor; unter den sichtbaren Nichtmarken-Suchanfragen wurden keine Klicks gemeldet. Beide gMSA-Sprachversionen sind indexiert; sechs der 16 veröffentlichten Blog-URLs fehlen noch im Index. HTTP-Erreichbarkeit ist kein Indexierungsnachweis. Nach Veröffentlichung wöchentlich beobachten und nach vier sowie acht Wochen je Beitrag auswerten; Details und offene Indexierungsschritte im Erhebungsprotokoll.
