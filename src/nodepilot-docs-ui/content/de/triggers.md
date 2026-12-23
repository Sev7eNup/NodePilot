# Trigger

Ein Trigger legt fest, wodurch ein Workflow startet. Ein Workflow kann mehrere Trigger enthalten. Jeder Trigger startet den Workflow unabhängig von den anderen Triggern.

## Trigger hinzufügen

1. Einen Trigger aus der Node-Bibliothek auf den Canvas ziehen.
2. Den Trigger auswählen und im Eigenschaften-Panel konfigurieren.
3. Den Trigger mit der ersten Activity verbinden.
4. Den Workflow speichern, veröffentlichen und aktivieren.

Automatische Trigger werden nur für veröffentlichte und aktivierte Workflows überwacht.

## Trigger-Typen

| Trigger | Verwendung |
|---|---|
| **Manuell** | Start über Web-UI, Desktop-App oder API |
| **Zeitplan** | Start zu festgelegten Zeiten |
| **Webhook** | Start durch eine HTTP-Anfrage |
| **Dateiüberwachung** | Start bei einer Änderung in einem Verzeichnis |
| **Datenbank** | Start, wenn sich das Ergebnis einer SQL-Abfrage ändert |
| **Windows-Ereignisprotokoll** | Start bei einem passenden Windows-Ereignis |

## Manueller Trigger

Der manuelle Trigger eignet sich für Workflows, die gezielt gestartet werden.

Konfigurierbar sind:

- Titel und Beschreibung des Startdialogs
- Eingabeparameter vom Typ Text, Zahl oder Ja/Nein
- Pflichtangabe und Standardwert je Parameter

Beim Start zeigt NodePilot die definierten Eingabefelder an. Ein Parameter namens `customerId` steht im Workflow als `{{manual.customerId}}` zur Verfügung.

## Zeitplan

Der Zeitplan-Trigger startet einen Workflow anhand eines Cron-Ausdrucks. Vorlagen stehen für häufige Zeitpläne zur Verfügung:

| Zeitplan | Cron-Ausdruck |
|---|---|
| alle 5 Minuten | `0 */5 * * * ?` |
| jede Stunde | `0 0 * * * ?` |
| täglich um 06:00 Uhr | `0 0 6 * * ?` |
| Montag bis Freitag um 08:00 Uhr | `0 0 8 ? * MON-FRI` |

Die Vorschau im Eigenschaften-Panel zeigt die nächsten Ausführungszeiten und weist auf einen ungültigen Ausdruck hin. Eine Schrittweite von 0 (etwa `0/0`) und ein Jahr, das mehr als 100 Jahre in der Zukunft liegt, lehnt NodePilot beim Veröffentlichen ab. Beide Tagesfelder dürfen `*` sein, `0 0 2 * * *` ist also gültig.

Zeitumstellung:

- Bei der Umstellung auf Sommerzeit läuft ein Zeitpunkt in der ausgefallenen Stunde am Ende dieser Lücke. Ein Zeitplan für `02:30` löst um `03:00` aus, nicht um `03:30`.
- Bei der Umstellung auf Winterzeit löst ein Zeitplan, der stündlich oder öfter läuft, auch in der wiederholten Stunde erneut aus, statt sie zu überspringen. Darf ein Workflow in dieser Stunde nicht doppelt laufen, sichert man das im Workflow selbst ab.

Ausgabedaten:

- `firedAt`: Zeitpunkt der aktuellen Auslösung
- `nextFireAt`: nächste geplante Auslösung

## Webhook

Ein Webhook startet einen Workflow durch eine Anfrage an:

```text
<NodePilot-Adresse>/api/webhooks/<Workflow>/<Pfad>
```

HTTP-Methode und Pfad müssen mit der Trigger-Konfiguration übereinstimmen. In der Web-UI stehen `POST`, `PUT` und `GET` zur Auswahl.

Ein Workflow kann mehrere Webhook-Trigger enthalten, zum Beispiel einen Pfad je Absender. NodePilot verwendet den Trigger, dessen Pfad, Methode und Secret zur Anfrage passen, und wendet dessen Feld-Mappings an. Passen mehrere, gilt der erste in der Definition. Die Anfrage startet einen Lauf, und wie bei jedem Start laufen darin alle aktiven Trigger des Workflows. Soll nur der aufgerufene Pfad weiterlaufen, setze auf die Kante hinter jedem Webhook-Trigger eine Bedingung, die dessen Ausgabe `webhookPath` mit dem Pfad vergleicht.

### Zugriff absichern

Zwei Verfahren stehen zur Verfügung:

| Verfahren | Verwendung |
|---|---|
| **Shared Secret** | Das konfigurierte Secret wird im Header `X-Webhook-Secret` gesendet. |
| **NodePilot HMAC v2** | Signierte Anfragen mit Zeitstempel und eindeutiger Delivery-ID; geeignet für Integrationen mit Replay-Schutz. |

HMAC v2 benötigt ein sicher erzeugtes Secret mit mindestens 32 UTF-8-Bytes. Der Sender muss außerdem `X-NodePilot-Timestamp`, `X-NodePilot-Delivery-Id` und die konfigurierte Signatur mitsenden. Die Signatur steht im Header `X-NodePilot-Signature` als `sha256=<hex>`; `signatureHeader` und `signaturePrefix` ändern Headername und Präfix (ein leeres Präfix sendet nur den Hex-Wert).

Innerhalb von 15 Minuten startet jede Delivery-ID höchstens einen Lauf. Antwortet NodePilot mit `503`, kann die Anfrage mit derselben Delivery-ID erneut gesendet werden. Ist ihr Zeitstempel dann älter als fünf Minuten, braucht sie einen neuen Zeitstempel und eine neue Signatur.

Native HMAC-Signaturen von GitHub, GitLab oder Alertmanager sind nicht direkt mit NodePilot HMAC v2 kompatibel. Dafür ist ein Adapter erforderlich, der die Anbieter-Signatur prüft und anschließend eine NodePilot-Anfrage erzeugt.

Weitere Sicherheitseinstellungen enthält [Härtung](./security/hardening).

### Werte aus dem Body übernehmen

Feld-Mappings übernehmen einzelne Werte aus einem JSON-Body. Jedes Mapping besteht aus einem Namen und einem JSONPath.

Beispiel:

| Name | JSONPath | Verwendung im Workflow |
|---|---|---|
| `ticketId` | `$.ticket.id` | `{{manual.ticketId}}` |

Wird der Pfad nicht gefunden, bleibt der gemappte Wert leer. Ist der Body leer oder kein gültiges JSON, werden keine gemappten Werte gesetzt; eine Referenz wie `{{manual.ticketId}}` wird dann nicht aufgelöst.

Weitere verfügbare Webhook-Daten:

- `webhookBody`
- `webhookMethod`
- `webhookPath`
- Query-Parameter als `webhookQuery_<Name>`
- Im Shared-Secret-Modus werden nur `Content-Type`, `User-Agent`,
  `X-Correlation-Id`, `X-Request-Id`, `X-GitHub-Event`, `X-Gitlab-Event`,
  `X-Event-Key` und `X-Event-Type` als `webhookHeader_<Name>` weitergegeben.
  Authentifizierungs-, Signatur- und andere beliebige Header werden nicht weitergegeben.

Query-Parameter mit Namen wie `sig`, `auth` oder `vendor_key` bleiben im laufenden
Workflow verfügbar, ihre Werte werden im Ausführungsverlauf jedoch maskiert.
Ausführungen mit maskierten Eingaben können nicht aus dem Verlauf wiederholt werden;
sende stattdessen einen neuen Webhook mit aktuellen Zugangsdaten.

## Dateiüberwachung

Die Dateiüberwachung reagiert auf Dateien in einem Verzeichnis.

Konfigurierbar sind:

- absoluter Verzeichnispfad
- Ein einzelnes Dateifilter-Muster, zum Beispiel `*.csv` (keine kommagetrennte Liste)
- Ereignis: erstellt, geändert, gelöscht, umbenannt oder alle Änderungen
- Einbeziehung von Unterverzeichnissen

Der Pfad bezieht sich auf das Dateisystem des Rechners, auf dem NodePilot ausgeführt wird. Das Verzeichnis muss vorhanden sein, erreichbar sein und innerhalb der serverseitig erlaubten Pfade liegen.

Symlinks, Junctions und andere Reparse Points im überwachten Pfad werden immer abgelehnt. Bei
aktivierten Unterverzeichnissen gilt dies auch für den beim Start vorhandenen Unterbaum; der
manuelle Testlauf folgt solchen Einträgen ebenfalls nicht. Ereignispfade werden unmittelbar
vor dem Workflow-Start erneut geprüft. Reguläre UNC-Freigaben bleiben unterstützt; Windows-
Device- und Extended-Path-Namensräume (`\\?\\`, `\\.\\`, `\\??\\`) werden dagegen abgelehnt,
weil sie die Systempfad-Sperre durch eine alternative Schreibweise umgehen könnten. Administrative
Shares des lokalen Rechners (zum Beispiel `\\localhost\\C$`) werden für die Policy-Prüfung auf
den entsprechenden lokalen Pfad abgebildet; `\\localhost\\C$\\Windows` kann die Systemsperre
daher nicht umgehen. Ein Watch-Root darf standardmäßig auch keinen gesperrten Systempfad als
Unterbaum enthalten (zum Beispiel `C:\\` mit aktivierten Unterverzeichnissen). Benannte lokale
Shares ohne sicher ableitbaren Zielpfad werden bei `AllowSystemPaths=false` abgelehnt; mit der
expliziten Systempfad-Freigabe bleiben sie nutzbar. Shares anderer Rechner bleiben unverändert
unterstützt.

### Ein Start pro Datei

Beim Ereignis *erstellt* startet jede neue Datei den Workflow einmal, auch wenn sie danach im selben Verzeichnis umbenannt wird. Alle anderen Ereignisse starten den Workflow bei jeder Änderung. Eine Datei kann dann mehrere Läufe auslösen, zum Beispiel wenn ein Programm sie in mehreren Schritten schreibt.

Sind Unterverzeichnisse einbezogen, gilt eine Datei, die in ein anderes Unterverzeichnis verschoben wird, dort als neue Datei. Verarbeitete Dateien gehören deshalb in ein Verzeichnis außerhalb des überwachten.

### Große oder langsame Verzeichnisse

NodePilot liest das Verzeichnis beim Start einmal ein und vergleicht es danach in regelmäßigen Abständen. Dauert der erste Durchlauf länger als einige Sekunden, läuft er im Hintergrund weiter; Dateien, die währenddessen eintreffen, starten den Workflow, sobald er fertig ist. Bis dahin gilt der Trigger im Alerting als nicht registriert. Treffen in diesem ersten Durchlauf so viele Dateien ein, dass Windows Benachrichtigungen verwirft, gelten die betroffenen Dateien als bereits vorhanden und starten nichts. Ein langsamer späterer Vergleich unterbricht die Überwachung nicht.

### Verhalten bei unerreichbarem Verzeichnis

Wird das überwachte Verzeichnis unerreichbar — etwa weil eine Netzwerkfreigabe durch einen Neustart oder eine gelöschte Freigabe wegfällt — erkennt NodePilot das und versucht die Überwachung regelmäßig neu aufzubauen. Die Abstände wachsen dabei bis auf fünf Minuten. Sobald das Verzeichnis wieder erreichbar ist, läuft die Überwachung selbsttätig weiter; ein Neustart oder ein manueller Eingriff ist nicht nötig.

Dateien, die während der Unterbrechung im Verzeichnis landen, lösen den Workflow **nicht** nachträglich aus. Sie bleiben liegen und werden erst durch eine spätere Änderung erfasst. Wer eine lückenlose Verarbeitung braucht, sollte den Workflow so bauen, dass er beim Start das gesamte Verzeichnis abarbeitet statt nur die gemeldete Datei.

Damit eine solche Unterbrechung nicht unbemerkt bleibt, kann unter [Alarme](./alerting) eine System-Policy auf die Quelle **Trigger nicht registriert** angelegt werden.

Ausgabedaten:

- `fileAction`: Art der Änderung
- `filePath`: vollständiger Dateipfad
- `fileName`: Dateiname inklusive Endung
- `fileNameWithoutExtension`: Dateiname ohne Endung
- `fileDirectory`: Ordner, in dem die Datei liegt
- `fileOldPath`: vorheriger vollständiger Pfad; nur gesetzt, wenn die Datei umbenannt wurde

## Datenbank

Der Datenbank-Trigger prüft regelmäßig eine SQL-Abfrage. Der Wert der ersten Spalte der ersten Zeile dient als Vergleichswert. Der erste Abruf legt den Ausgangswert fest; jede spätere Änderung startet den Workflow. Kann der Workflow in diesem Moment nicht gestartet werden, merkt sich NodePilot die erkannte Änderung und startet ihn später, auch wenn sich der Wert inzwischen erneut geändert hat. Eine gemerkte Änderung verfällt, wenn NodePilot neu startet, ein anderer Cluster-Knoten übernimmt, der Workflow deaktiviert oder sein Trigger geändert wird.

Schlägt die Prüfung zweimal hintereinander fehl, zum Beispiel wegen eines geänderten Passworts, meldet NodePilot den Trigger über die [Alarmquelle](./alerting) „Trigger nicht registriert". Es prüft im eingestellten Intervall weiter und nimmt die Meldung nach der nächsten erfolgreichen Prüfung zurück.

Konfigurierbar sind:

- Name einer hinterlegten Datenbankverbindung
- Prüfintervall
- SQL-Abfrage

Die Abfrage läuft vor dem Workflow und kann deshalb keine Workflow-Variablen wie `{{...}}` verwenden. Zugangsdaten gehören in die Serverkonfiguration, nicht in die Workflow-Definition.

Ausgabedaten:

- `dbSentinel`: neuer Vergleichswert
- `dbPrevious`: vorheriger Vergleichswert

Ein binärer Vergleichswert, zum Beispiel eine `rowversion`, erscheint als Hex-Text wie `0x00000000000007D1`.

## Windows-Ereignisprotokoll

Dieser Trigger startet den Workflow bei einem passenden Eintrag im Windows-Ereignisprotokoll.

Konfigurierbar sind:

- Protokoll, zum Beispiel `Application` oder `System`
- Ereignistyp
- optionale Quelle
- optionale Ereignis-ID, wie sie die Ereignisanzeige zeigt
- optionales Meldungsmuster (regulärer Ausdruck gegen den Meldungstext)
- Suchzeitraum

Der Suchzeitraum gilt nur für den manuellen Testlauf des Trigger-Nodes: er bestimmt, wie weit die Beispielsuche zurückblickt. Der laufende Trigger spielt keine zurückliegenden Ereignisse nach.

`Application` und `System` sind standardmäßig erlaubt. Weitere Protokolle, insbesondere `Security`, müssen administrativ freigegeben werden. Der Trigger ist nur auf Windows verfügbar.

Ausgabedaten:

- `eventSource`
- `eventEntryType`
- `eventId`
- `eventMessage`
- `eventTimeWritten`

## Trigger-Daten verwenden

Trigger-Daten stehen nach dem Trigger-Node für verbundene Activities zur Verfügung:

```text
{{manual.<Name>}}
```

Alternativ ist der Zugriff über die Ausgabevariable des Trigger-Nodes möglich:

```text
{{<Ausgabevariable>.param.<Name>}}
```

Beispiel für eine Dateiüberwachung mit der Ausgabevariable `watch`:

```text
{{manual.filePath}}
{{watch.param.filePath}}
```

Einen Namespace `{{trigger.*}}` gibt es nicht.

## Workflow extern über die API starten

Ein veröffentlichter und aktivierter Workflow kann unabhängig von einem Webhook-Node über die External-Trigger-API gestartet werden. Er muss dafür einen **aktiven manuellen Trigger** enthalten und seine GUID muss im Scope des verwendeten Integrationsschlüssels stehen:

```bash
curl -X POST "https://nodepilot.example/api/trigger/Deploy" \
  -H "Content-Type: application/json" \
  -H "X-Api-Key: <API-Key>" \
  -H "Idempotency-Key: deploy-2026-07-27-001" \
  -d '{"parameters":{"version":"2.1.0"}}'
```

Voraussetzungen:

- Der Workflow enthält einen nicht deaktivierten `manualTrigger`.
- `X-Api-Key` enthält einen mindestens 32 UTF-8-Bytes langen Integrationsschlüssel.
- Der SHA-256-Hash dieses Schlüssels ist unter `ExternalTrigger:Keys` konfiguriert und `AllowedWorkflowIds` enthält die Workflow-GUID. Namen und Wildcards werden nicht akzeptiert.
- `Idempotency-Key` ist optional. Wiederholte Anfragen mit demselben Header **und demselben authentifizierten Integrationsschlüssel** starten innerhalb von 24 Stunden keine zweite Ausführung. Andere Integrationsschlüssel besitzen eine getrennte Replay-Domain und können sich nicht gegenseitig blockieren oder fremde Ergebnisse abrufen. NodePilot persistiert nur einen domain-separierten SHA-256-Digest, nie den Headerwert.

Schlüssel und Hash können lokal erzeugt werden. Nur der Hash wird in NodePilot gespeichert; der Klartextschlüssel geht ausschließlich an die Integration:

```powershell
$key = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
$hash = [Convert]::ToBase64String(
  [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key)))
$key
$hash
```

```json
{
  "ExternalTrigger": {
    "ApiKey": "",
    "AllowedWorkflowIds": [],
    "Keys": {
      "ci-deploy": {
        "KeyHash": "<SHA-256 als Base64>",
        "AllowedWorkflowIds": ["21f1c0d4-0000-0000-0000-000000000000"]
      }
    }
  }
}
```

Jeder Schlüssel besitzt einen eigenen Scope. Ein Schlüssel für Workflow A kann Workflow B nicht starten. Ein unbekannter Schlüssel liefert `401`; ein fehlender, deaktivierter, nicht freigegebener oder nicht per `manualTrigger` opt-in gesetzter Workflow liefert einheitlich `404`.

Die gesamte `ExternalTrigger:Keys`-Map wird provider-atomar ausgewertet: Der höchstpriore Provider, der die Map deklariert, besitzt den vollständigen Snapshot; `Keys: {}` widerruft alle niedrigeren Integrationsschlüssel. Ein Override muss daher alle weiterhin gewünschten Einträge samt Hash und Scope enthalten. Auch Allowlisten sind atomar: Eine kürzere Liste ersetzt alle niedrigeren Indizes, `[]` ist deny-all. So können weder entfernte Schlüssel noch GUIDs durch das additive `IConfiguration`-Merging wieder sichtbar werden.

Die Idempotency-Principal-ID enthält die case-insensitiv kanonisierte Integrations-ID und den Key-Fingerprint. Eine reine Änderung der Groß-/Kleinschreibung behält die Replay-Domain, eine Schlüsselrotation beginnt bewusst eine neue. Beim Upgrade auf diese Speicherung werden ältere rohe Cache-Einträge nicht mehr für Replays verwendet; sie laufen innerhalb der regulären 24-Stunden-TTL aus. Ein Retry über genau diese Upgrade-Grenze kann daher einmalig eine neue Ausführung erzeugen.

Migration des alten `ExternalTrigger:ApiKey`: Die erlaubten GUIDs zunächst unter `ExternalTrigger:AllowedWorkflowIds` eintragen. Eine leere Liste verweigert alle Starts. Anschließend pro Integration einen neuen Hash-Eintrag anlegen und den Legacy-Key löschen. Derselbe Schlüssel darf während der Migration nicht gleichzeitig als Legacy-Key und Hash-Eintrag konfiguriert sein; doppelte Treffer werden fail-closed abgewiesen.

Weitere Informationen enthält [Workflow-Steuerung](./api/workflow-control).
