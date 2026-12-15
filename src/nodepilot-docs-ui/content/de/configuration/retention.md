# Retention-Services

Retention-Services löschen oder archivieren historische Daten nach einer Aufbewahrungsfrist. Einzelne Services lassen sich mit `Retention:*:Enabled=false` deaktivieren. Idempotency-Keys besitzen immer eine feste Lebensdauer von 24 Stunden.

## Übersicht

| Service | Zweck | Default | Gating |
|---|---|---|---|
| `ExecutionRetentionService` | Trimt `WorkflowExecutions` und die daraus abgeleiteten Fehlerursachen-Buckets des Dashboards | 30 d | `Retention:Executions:Enabled`, leader-only |
| `AuditLogRetentionService` | Trimt `AuditLogs` + gzip/SHA-256-Archive | 365 d | `Retention:AuditLog:Enabled`, leader-only |
| `WorkflowVersionsRetentionService` | Behält N Versionen pro Workflow | 50 | `Retention:WorkflowVersions:Enabled`, leader-only |
| `SupportEventRetentionService` | Trimt `SupportEvents` | 90 d | `Retention:SupportEvents:Enabled`, leader-only |
| `NotificationRetentionService` | Trimt terminale `NotificationDeliveryAttempt` + verwaiste `NotificationSuppressionState` | 90 d | `Retention:Notifications:Enabled`, leader-only |
| `TriggerReceiptRetentionService` | Trimt `TriggerDeliveryReceipts` — eine Zeile je beobachtetem Trigger-Signal und damit die am schnellsten wachsende Tabelle hier. `TriggerDeliveryCheckpoints` wird nie abgeräumt: eine Zeile je Trigger-Node, in-place aktualisiert | 7 d | `Retention:TriggerReceipts:Enabled`, leader-only |
| `IdempotencyKeyCleanupService` | Trimt Idempotency-Keys nach 24 h TTL | 24 h | immer an (nicht disablebar), leader-only |

## Andere Background-Services

| Service | Zweck | Gating |
|---|---|---|
| `TriggerOrchestrator` + Quartz | Trigger-Scan (5 s) + Quartz-Cron für `scheduleTrigger` | leader-only (im Cluster) |
| `ExecutionDispatchWorker` | Geleaster Dispatch persistierter `Pending` Executions aus der DB-Outbox | leader-only (im Cluster) |
| `MaintenanceWindowSnapshotService` | Hält Maintenance-Window-Snapshot pro Node aktuell | immer an |
| `WorkflowStatsRefresher` | Berechnet `WorkflowStats`-Aggregate | leader-only (im Cluster) |
| `ExecutionStatsRollupService` | Schreibt die Stunden-Buckets der Dashboard-Historie fort (`ExecutionHourlyStat` inkl. Laufzeit-Histogramm, `FailureCauseHourlyStat`); Sweep alle 60 s, Erstbefüllung in Tages-Chunks | `Stats:Rollup:Enabled` (default an), leader-only |
| `DashboardAggregateWarmup` | Berechnet die Dashboard-Aggregate für 24 h / 7 d / 30 d nach dem Start und nach Ordner-Änderungen vor, damit auch der erste Aufruf den Cache trifft | `Dashboard:Warmup:Enabled` (default an), pro Node |
| `RevokedTokensCleanupService` | Daily Sweep von `RevokedTokens` | leader-only (im Cluster) |
| `HubRevocationSweeper` | Schließt SignalR-Connections bei Logout/Deactivation | immer an |
| `SupportEventFlushService` | Gepufferter Flush von Support-Events in DB | immer an (wenn DB-Projektion an) |
| `ClusterLeaderService` / `ClusterFencingHost` / `ClusterFailoverRecoveryHost` | Leader-Lease, Fencing, Failover-Recovery | nur `Cluster:Enabled` |

## Stats-Aggregate

Dashboard und Workflow-Listen lesen ein **precomputed** `WorkflowStats`-Aggregate statt `WorkflowExecutions` pro Request zu scannen. Refresh durch `WorkflowStatsRefresher`.

| Key | Default | Effect |
|---|---|---|
| `Stats:RefreshIntervalMinutes` | `5` | Aggregate-Refresh-Interval (1–1440; ein nicht lesbarer Wert lässt nur den Durchlauf scheitern, der nächste folgt nach 5 Minuten) |
| `Stats:WindowDays` | `7` | Zeitfenster der aggregierten KPIs |
| `Stats:Rollup:Enabled` | `true` | Vorberechnete Stunden-Buckets für die Dashboard-Historie. Aus geschaltet rechnet das Dashboard jedes Fenster wieder aus den Rohzeilen — korrekt, aber auf großen Beständen deutlich langsamer |

Die Stunden-Buckets tragen die historischen Dashboard-Zahlen (Status-Zähler, Retry-Anteil, Dauer, Fehlerursachen). Median und P95 der Laufzeit kommen aus Histogrammen und sind auf wenige Prozent genau. Ist die Erstbefüllung abgeschlossen, deckt sie jedes Fenster, auch wenn die Historie kürzer als das Fenster ist. Laufende Werte — aktive Läufe, Queue-Tiefe, Heartbeats — werden nie vorberechnet. Fenster unter einem Tag (das 1-h-Fenster des Dashboards) rechnet das Dashboard immer aus den Rohläufen, weil Stunden-Buckets bis zu eine Stunde an Läufen vor dem Fenster mitzählen würden. Solange die Erstbefüllung ein Fenster noch nicht deckt, liefert das Dashboard dort weiterhin die live gerechneten Zahlen. Dasselbe gilt, wenn die Buckets nicht mehr fortgeschrieben werden — Rollup abgeschaltet oder länger als zehn Minuten fehlerhaft —, damit das Dashboard nie Buckets zeigt, denen die letzten Stunden fehlen. Buckets, die älter als 32 Tage sind (längstes Dashboard-Fenster von 30 Tagen plus Puffer), löscht der Rollup-Dienst selbst; eine eigene Aufbewahrungs-Einstellung dafür gibt es nicht. Fehlerursachen-Buckets enthalten Fehlertexte und folgen deshalb zusätzlich ihren Läufen: `ExecutionRetentionService` löscht einen Bucket, sobald alle seine Läufe älter als `Retention:Executions:MaxAgeDays` sind. Die Fehlerursachen der 7-d- und 30-d-Fenster zählen dadurch nur Fehlschläge, deren Läufe noch existieren; Status-Zähler und Diagramme behalten die vollen 30 Tage. Jeder Lesevorgang wendet die aktuelle Output-Redaction erneut auf die gespeicherten Meldungen an, sodass ein später ergänztes Redaction-Pattern auch ältere Buckets maskiert.

`GET /api/stats/dashboard` liefert den letzten Refresh-Stand, keine Live-Zahlen. Settings-Mutationen schreiben `SETTINGS_STATS_UPDATED` ins Audit-Log.
