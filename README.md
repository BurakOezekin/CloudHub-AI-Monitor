# CloudHub AI Monitor

Windows-Monitoring mit C#, ASP.NET Core und einem lokalen Web-Dashboard. Ein Agent erfasst die Auslastung des Rechners. Das Backend nimmt die Messwerte über eine REST-API entgegen, prüft Warnschwellen und zeigt den Verlauf im Browser.

Der optionale PC-Assistent fasst eine Minute Messdaten zusammen. Vor einer Analyse mit OpenRouter lässt sich die vollständige Anfrage prüfen.

![CloudHub-Dashboard mit fiktiven Messwerten und Demo-Prozessen](docs/assets/dashboard-demo.png)

*Die Abbildung verwendet ausschließlich fiktive Messwerte, Prozessnamen und Prozess-IDs.*

## Funktionen

- CPU-Auslastung, RAM-Belegung und belegter Speicherplatz des Windows-Systemlaufwerks.
- Netzwerkverkehr (Download und Upload pro Sekunde) mit eigenem Verlauf und Anomalieerkennung.
- Alle festen Laufwerke (z. B. C:, D:, E:) mit Belegung, freiem Speicher und Warnung bei vollen Datenlaufwerken.
- Prozessübersicht mit den jeweils fünf größten Verbrauchern nach CPU und RAM.
- Dashboard mit automatischer Aktualisierung, Live-Verlauf und Warnungen.
- Gespeicherte Messhistorie in SQLite mit Ansichten für 1 Stunde, 24 Stunden und 7 Tage.
- 60-Sekunden-PC-Check mit Fragefeld, Datenvorschau und optionaler KI-Analyse.
- Vergleich der Durchschnittswerte zweier Checks innerhalb einer Browsersitzung.
- Speicherplatz-Prognose pro Laufwerk: wann ein Laufwerk voraussichtlich voll ist.
- Einstellbare Warnschwellen und optionale Webhook-Benachrichtigungen (Discord, Slack, Teams, eigene Empfänger).

## Adaptive Anomalieerkennung

Das Dashboard zeigt automatisch ungewöhnlich hohe oder niedrige CPU-, RAM-,
Speicherplatz- und Netzwerkwerte. Die lokale, unüberwachte statistische Methode lernt bei jeder
Auswertung einen Median und die Median Absolute Deviation (MAD) aus den letzten
60 Minuten der SQLite-Rohmessungen vor dem aktuellen Wert (höchstens 720).
Der aktuelle Messpunkt und spätere Punkte werden ausgeschlossen. Je Messwert
sind mindestens 30 gültige, zeitlich unterschiedliche Messungen über mindestens
2 Minuten erforderlich. Fehlende Werte werden nicht als Null interpretiert.

Die Abweichungsgrenze beträgt das Maximum aus 3,5 × 1,4826 × MAD und einer
Mindestabweichung von 10 Prozentpunkten (CPU), 5 (RAM) bzw. 3 (Speicherplatz).
Der dimensionslose Score entspricht 3,5 × absolute Abweichung / Grenze;
ab Score 3,5 gilt der Messwert als anomal (vor Rundung). Eine flache Historie
führt so nicht bei kleinsten Schwankungen zu Warnungen.

- `GET /api/anomalies` liefert Status, Messzeit und je Metrik aktuellen Wert,
  Baseline-Größe, Median, Abweichungsgrenze, Score und ggf. Richtung.
- Ohne aktuelle Messung bzw. nach 15 Sekunden ohne neue Messung wird keine
  Anomalie gemeldet. Bei unzureichender Historie erscheint die Lernphase,
  bei nicht verfügbarer SQLite-Historie HTTP 503.
- Die festen Warnschwellen bleiben unabhängig aktiv. Es erfolgt keine
  automatische Reparatur, keine externe Modellanfrage, keine zusätzliche
  Datenspeicherung und keine Änderung der Datenbankstruktur.
- Die Methode ist ein statistischer AIOps-Einstieg, kein trainiertes neuronales
  Netz. Regelmäßige Lastwechsel können Hinweise erzeugen; dauerhafte Änderungen
  werden mit der rollenden Baseline nach und nach normal. Eine Anomalie ist
  keine Fehlerdiagnose. Docker-/Kubernetes-Historie ist noch nicht vorhanden,
  deshalb werden diese Metriken hier nicht bewertet.

Die Unit- und SQLite-Tests laufen im vorhandenen Smoke-Test-Projekt und damit
im bestehenden GitHub-Actions-Workflow.

## Root Cause Analysis

Die lokale Ursachenanalyse verwendet dieselbe adaptive Anomalieerkennung und
SQLite-Rohmesshistorie wie `/api/anomalies`. `GET /api/root-causes` und das
Dashboard zeigen pro anomalem Messwert eine **Hypothese**, den aktuellen Wert,
Median, Abweichung in Prozentpunkten, Grenzwert, Anomalie-Score und Anzahl
der Baseline-Messungen. CPU-, RAM-, Speicherplatz- und Netzwerkanstiege sowie ungewöhnliche
Rückgänge werden getrennt eingeordnet.

Ein anhaltendes Muster erfordert mindestens drei aufeinanderfolgende auffällige
Messungen (inklusive der aktuellen) über mindestens 10 Sekunden innerhalb
der letzten 30 Sekunden, mit höchstens 15 Sekunden Abstand. Die historischen
Werte werden gegen die aktuelle Baseline-Grenze verglichen, nicht rückwirkend
als eigenständige Anomalien klassifiziert. Fehlende, normale oder zu weit
auseinanderliegende Werte unterbrechen das Muster. Mehrere gleichzeitig
auffällige Ressourcen sind Hinweise auf mögliche gemeinsame Last, kein Nachweis
eines kausalen Zusammenhangs.

Ohne frischen Messwert oder ausreichende Baseline werden keine Diagnosen
erfunden; bei nicht verfügbarer Historie liefert der Endpunkt HTTP 503.
Keine Prozesshistorie, Logs oder Docker-/Kubernetes-Zeitreihen stehen für diese
Analyse zur Verfügung. Die Hinweise sind daher auf lokale Systemmetriken
beschränkt und keine bestätigte Ursachenbestimmung. Es werden weder Daten an
ein Modell gesendet noch Reparaturen ausgeführt oder zusätzliche Daten gespeichert.

## Speicherplatz-Prognose

`GET /api/forecast/disk` und das Dashboard schätzen, wann das Systemlaufwerk die
Warnschwelle von 90 % bzw. 100 % erreicht. Grundlage sind die SQLite-Rohmessungen
der letzten 7 Tage, zusammengefasst zu 10-Minuten-Durchschnitten. Fehlende Werte
werden ignoriert, nicht als Null gezählt. Über diese Punkte wird eine lineare
Regression (kleinste Quadrate) gelegt; der Trend wird in Prozentpunkten pro Tag
angegeben, die Güte als Bestimmtheitsmaß R².

- `waiting`: noch keine Speicherplatzwerte, `learning`: weniger als 6 Zeitfenster
  oder weniger als 1 Stunde Historie.
- `stable`: Änderung unter 0,05 PP/Tag, `decreasing`: Speicherplatz nimmt ab.
- `rising`: `warningAt` und `fullAt` werden ab der Regressionsgeraden zum
  aktuellen Zeitpunkt berechnet. Zeitpunkte jenseits eines Jahres werden
  weggelassen; eine bereits überschrittene Schwelle liefert den aktuellen Zeitpunkt.
- Ohne verfügbare SQLite-Historie antwortet der Endpunkt mit HTTP 503.

Die Prognose ist eine Fortschreibung, keine Garantie: Einmalige Downloads oder
Aufräumaktionen verändern den Trend. Es werden keine externen Dienste aufgerufen.

## Netzwerk und alle Laufwerke

Der Agent misst im selben 1-Sekunden-Fenster wie die CPU die empfangenen und
gesendeten Bytes aller aktiven Netzwerkadapter (ohne Loopback und Tunnel) und
meldet `networkInBytesPerSecond` und `networkOutBytesPerSecond`. Adapter, die
während des Fensters erscheinen oder deren Zähler zurückgesetzt werden, zählen
nicht mit. Zusätzlich meldet er unter `drives` alle festen, bereiten Laufwerke
mit Name, Gesamt- und freiem Speicher; `system: true` markiert das Systemlaufwerk.
Wechseldatenträger und Netzlaufwerke werden nicht erfasst.

- Das Dashboard zeigt eine Netzwerk-Karte und unter dem Auslastungsverlauf einen
  eigenen Netzwerkverlauf mit automatisch skalierter Achse (auch für 1 h, 24 h, 7 d).
- Die Anomalieerkennung bewertet Download und Upload mit derselben Median/MAD-Methode,
  aber mit einer Mindestabweichung von 2 MiB/s, damit normales Surfen keine Hinweise
  erzeugt. Die Ursachenanalyse ordnet Netzwerkspitzen und -einbrüche getrennt ein.
- `GET /api/forecast/drives` liefert für jedes in den letzten 7 Tagen gemeldete
  Laufwerk den letzten Stand und eine Prognose nach derselben Methode wie oben.
  Ein Laufwerk, das nicht mehr gemeldet wird, bleibt mit seinem letzten Wert
  sichtbar, bis seine Messungen nach der Aufbewahrungsfrist gelöscht sind.
  `GET /api/forecast/disk` bleibt unverändert für das Systemlaufwerk erhalten.
- Datenlaufwerke, die die Speicherplatz-Schwelle (`Alerts:DiskUsedPercent`) erreichen,
  erscheinen als Warnung und lösen ggf. eine Webhook-Nachricht aus („Laufwerk D:\ bei 92 %“).
  Das Systemlaufwerk wird weiterhin über `diskUsedPercent` gemeldet, nicht doppelt.
- Prometheus erhält `cloudhub_network_receive_bytes_per_second`,
  `cloudhub_network_transmit_bytes_per_second` und `cloudhub_drive_used_percent{drive="…"}`.
- Der CSV-Export enthält zusätzlich `net_in_bytes_per_second` und `net_out_bytes_per_second`.
- Eine bestehende Datenbank wird beim Start automatisch um die neuen Spalten und die
  Tabelle `drive_samples` erweitert; vorhandene Messungen bleiben erhalten. Ein älterer
  Agent ohne diese Werte funktioniert weiter, das Dashboard zeigt dann „Kein Wert“
  bzw. nur das Systemlaufwerk.

## Warnschwellen und Webhook-Benachrichtigungen

Die Warnschwellen sind standardmäßig CPU 90 %, RAM 85 % und belegter Speicherplatz 90 %.
Sie lassen sich über `Alerts:CpuPercent`, `Alerts:RamPercent` und `Alerts:DiskUsedPercent`
(1 bis 100, Dezimalpunkt) in `appsettings.Local.json` oder als Umgebungsvariable ändern,
z. B. `Alerts__RamPercent=80`. Ungültige Werte verhindern den Start der API mit einer
verständlichen Fehlermeldung. Das Dashboard zeigt die aktiven Schwellen an,
`GET /api/alerts` liefert sie zusammen mit dem Benachrichtigungsstatus.

Optional sendet die API eine Nachricht an einen Webhook, sobald ein Messwert seine
Warnschwelle erreicht:

```powershell
$env:Alerts__WebhookUrl = 'https://discord.com/api/webhooks/…'
dotnet run --project .\src\CloudHub.Api -- --urls http://127.0.0.1:5081
```

- Die JSON-Nachricht enthält `text` (Slack, Teams-Workflows, Mattermost), `content` (Discord)
  und ein strukturiertes Feld `alerts` mit Messwert, Schwelle und UTC-Zeitpunkt.
- Gemeldet wird beim Eintritt in den Warnzustand. Solange der Wert erhöht bleibt, folgt keine
  weitere Nachricht. Derselbe Messwert wird frühestens nach `Alerts:CooldownMinutes`
  (Standard 15, 1 bis 1440) erneut gemeldet, nachdem er zwischendurch normal war.
- Gesendet werden nur Messwert-Name, Wert, Schwelle und Zeitpunkt, keine Prozessnamen,
  PIDs, Rechnernamen oder KI-Daten. Der Versand blockiert die Messannahme nicht,
  hat ein Zeitlimit von 10 Sekunden und folgt keinen Weiterleitungen.
- Webhook-URLs enthalten meist ein Geheimnis. Sie gehören in `appsettings.Local.json` oder eine
  Umgebungsvariable, nicht in versionierte Dateien. Die API schreibt die URL nicht ins Log und
  gibt sie über die API nicht aus.
- Ohne `Alerts:WebhookUrl` werden keine externen Anfragen gestellt.

## CSV-Export der Messhistorie

Im Dashboard können die aggregierten Messwerte für 1 Stunde, 24 Stunden oder 7 Tage als CSV heruntergeladen werden. Alternativ: `GET /api/history/export?range=1h` (auch `24h`, `7d`). Der Export nutzt dieselbe SQLite-Aggregation wie `/api/history`, enthält UTC-Zeitstempel, CPU-, RAM- und Speicherplatzmittelwerte, CPU-/RAM-Maxima und Stichprobenanzahl. Dezimalzahlen verwenden einen Punkt und die Spalten ein Komma; in Excel ggf. beim CSV-Import entsprechend auswählen. Fehlende Messwerte bleiben leer. Ohne Messwerte enthält die Datei nur die Kopfzeile. Ungültige Zeiträume liefern HTTP 400, nicht verfügbare Historie HTTP 503. Prozessnamen, PIDs und KI-Daten werden nicht exportiert. Es erfolgen keine externen Anfragen und keine zusätzlichen Datenbank-Schreibvorgänge.

## Architektur

```mermaid
flowchart LR
    W[Windows-System] --> A[C# Agent]
    A -->|HTTP POST /api/metrics| API[ASP.NET Core API]
    API --> M[(Arbeitsspeicher)]
    API --> D[(SQLite-Historie)]
    B[Web-Dashboard] -->|HTTP GET /api/dashboard| API
    API -->|Messwerte und Warnungen| B
    B -->|Geprüfte Analyse anfordern| API
    API -->|Optional| O[OpenRouter]
```

Agent und Backend laufen als getrennte Prozesse. Das Dashboard wird von derselben API ausgeliefert und benötigt keinen eigenen JavaScript-Build. Das Backend kann für Docker gebaut werden, während der Agent weiterhin auf Windows misst.

## Lokal starten

Voraussetzungen sind Windows für den Agenten, das [.NET-10-SDK](https://dotnet.microsoft.com/download/dotnet/10.0) und PowerShell. Die Befehle werden im Projektordner ausgeführt.

Im ersten Terminal die API starten.

```powershell
dotnet build
dotnet run --project .\src\CloudHub.Api -- --urls http://127.0.0.1:5081
```

Im zweiten Terminal den Agenten starten und das Fenster geöffnet lassen.

```powershell
.\scripts\Start-Agent.ps1 -Port 5081
```

Das Dashboard ist unter [http://127.0.0.1:5081](http://127.0.0.1:5081) erreichbar. Nach der ersten Messung erscheinen die Werte. Mit `Strg+C` lässt sich der jeweilige Prozess beenden.

## API ausprobieren

| Methode | Pfad | Aufgabe |
| --- | --- | --- |
| GET | `/health` | Erreichbarkeit prüfen |
| POST | `/api/metrics` | Messung validieren und übernehmen |
| GET | `/api/metrics/latest` | Letzte gültige Messung abrufen |
| GET | `/api/dashboard` | Verlauf und Warnungen abrufen |
| GET | `/api/history?range=1h` | Gespeicherten Verlauf abrufen (`1h`, `24h`, `7d`) |
| GET | `/api/alerts` | Aktive Warnschwellen und Webhook-Status |
| POST | `/api/checks` | PC-Check beginnen |
| POST | `/api/checks/{id}/preview` | Diagnosevorschau erstellen |
| POST | `/api/checks/{id}/analyze` | Geprüfte Vorschau an OpenRouter senden |

Der Datenfluss lässt sich mit fiktiven Werten testen. Pausiere dafür den Agenten, damit er den Testwert nicht sofort ersetzt.

```powershell
Invoke-RestMethod -Method Post -Uri 'http://127.0.0.1:5081/api/metrics' -ContentType 'application/json' -Body '{"cpuPercent":25,"ramPercent":85,"diskUsedPercent":42}'
Invoke-RestMethod 'http://127.0.0.1:5081/api/metrics/latest'
```

Bei RAM ≥ 85 % erscheint eine Warnung. Für CPU und belegten Speicherplatz liegt die Schwelle jeweils bei 90 % (Standardwerte, siehe Warnschwellen). Ungültige Prozentwerte führen zu `400 Bad Request`. Vor der ersten Messung liefert `/api/metrics/latest` den Status `404`.

## Optionaler PC-Assistent

Das Monitoring funktioniert ohne OpenRouter-Key. Für die Analyse lässt sich ein Schlüssel lokal einrichten.

```powershell
.\scripts\Set-OpenRouter.ps1
```

Das Skript fragt den Schlüssel verdeckt ab und speichert ihn in `src/CloudHub.Api/appsettings.Local.json`. Anschließend die API neu starten. Die Datei ist durch Git ausgeschlossen und wird beim Publish ausgelassen. Alternativ unterstützt das Backend `OPENROUTER_API_KEY` oder `OpenRouter__ApiKey` als Umgebungsvariable.

Im Dashboard eine Frage eingeben, ein kostenloses Modell auswählen und den 60-Sekunden-Check starten. Der Agent muss währenddessen laufen. Danach zeigt die Vorschau genau die Anfrage, die durch den Analyse-Button versendet wird.

Prozessnamen und PIDs werden für diese Anfrage durch Aliase ersetzt. Die Zuordnung bleibt lokal sichtbar. **Der selbst eingegebene Fragetext wird vollständig übertragen.** Persönliche Angaben sollten vor der Vorschau entfernt werden.

Vorausgewählt ist `recursive/flint-v1.0:free`. Dieses Modell lieferte im Funktionstest mit fiktiven Daten eine vollständige Antwort bei gemeldeten Kosten von 0. Der Test erforderte deaktiviertes Zero Data Retention. Der ZDR-Haken ist zunächst aktiviert und kann vor der Messung bewusst entfernt werden.

`data_collection: deny` bleibt auch ohne ZDR aktiv. Die Anbieterbedingungen und Kontoeinstellungen gelten weiterhin. Die Anwendung erlaubt ausschließlich die aufgeführten kostenlosen Modelle und fordert Preisobergrenzen von 0 an. Nutzungslimits, regionale Einschränkungen oder Datenschutzvorgaben können einen Aufruf verhindern. [OpenRouter-Anbieterwahl](https://openrouter.ai/docs/guides/routing/provider-selection)

Flint benötigt Budget für interne Verarbeitung und sichtbare Antwort. Die Anfrage erlaubt insgesamt 8192 Tokens und bis zu 120 Sekunden Bearbeitungszeit. Nach einem Anbieterfehler kann dieselbe Vorschau erneut gesendet werden. Nach Erfolg ist sie verbraucht. Änderungen an Frage, Modell oder Datenschutz erfordern einen neuen Check.

## Daten und Sicherheit

- CPU-, RAM-, Speicherplatz- und Netzwerkwerte sowie Laufwerksbuchstaben mit Größe und freiem Speicher werden zusätzlich in einer lokalen SQLite-Datei gespeichert. Prozessnamen, PIDs, Fragen und Analysevorschauen werden nicht gespeichert und bleiben im Arbeitsspeicher.
- Die Datenbank liegt standardmäßig unter `%LOCALAPPDATA%\CloudHub\cloudhub.db` und damit außerhalb des Projektordners. Der Pfad lässt sich mit `Storage__DatabasePath` ändern.
- Gespeicherte Messwerte werden nach sieben Tagen gelöscht. Die Frist lässt sich mit `Storage__RetentionDays` (1 bis 365) ändern. Zum vollständigen Löschen die API beenden und die Datenbankdatei entfernen.
- Für längere Zeiträume liefert die API Durchschnittswerte mit höchstens 240 Punkten. Ist die Datei nicht beschreibbar, läuft die API ohne Speicherung weiter und schreibt eine Warnung ins Log.
- Der Live-Verlauf umfasst bis zu zwei Minuten und maximal 120 Messpunkte. Nach einem Neustart wird er aus der Datenbank gefüllt. Checks verfallen nach zehn Minuten.
- Lokale Schlüsseldateien, Logs und Exportordner werden von Git ausgeschlossen. Der Docker-Build erhält ausschließlich die freigegebenen Quelldateien.
- Persönliche Exporte gehören nach `local/`, `metrics/`, `measurements/` oder `exports/`. Persönliche Bildschirmfotos gehören nach `screenshots/`.
- Die API enthält keine Benutzeranmeldung. Die dokumentierten Startbefehle binden sie an die Loopback-Adresse. Vor einer Bereitstellung über das Internet sind Authentifizierung und weitere Zugriffskontrollen erforderlich.

Vor einem Commit lassen sich die vorgemerkten Inhalte und Ausschlussregeln prüfen.

```powershell
git diff --cached
git check-ignore -v -- src/CloudHub.Api/appsettings.Local.json metrics/latest.json screenshots/dashboard.png
```

Git-Ausschlussregeln prüfen Dateipfade. Bereits versionierte Dateien und sensible Inhalte in Quellcode benötigen eine gesonderte Prüfung.

## Tests

```powershell
dotnet build --configuration Release
dotnet run --project .\tests\CloudHub.Checks.Smoke --configuration Release
```

Der Integrationstest verwendet eine simulierte Uhr und einen simulierten OpenRouter-Handler. Er prüft Messfenster, Datenlücken, Anonymisierung, Datenvorschau, kostenlose Preisgrenzen, Datenschutzwahl, Wiederholung nach Fehlern, Tokenlimit und abgelaufene Checks. Für die Messhistorie prüft er Speichern, erneutes Öffnen, Durchschnittsbildung, Aufbewahrungsfrist und dass keine Prozessdaten in der Datei landen. Ein echter Schlüssel oder eine externe Anfrage wird dafür nicht benötigt.

## Docker

Das Dockerfile baut die API in einem SDK-Image und übernimmt die veröffentlichten Dateien in ein ASP.NET-Laufzeitimage. Der Container läuft mit dem vorgesehenen Nicht-Root-Benutzer.

Zuerst die lokal gestartete API auf Port 5081 beenden. Anschließend mit laufender Docker Engine für Linux-Container ausführen.

```powershell
docker build -t cloudhub-api:local .
docker run --rm --name cloudhub-api -p 127.0.0.1:5081:8080 cloudhub-api:local
```

Ohne Volume liegt die Messhistorie im Container und geht beim Entfernen verloren. Der Container speichert sie unter `/data/cloudhub.db`. Für eine dauerhafte Historie ein Volume einbinden, zum Beispiel mit `-v cloudhub-data:/data` im `docker run`-Befehl.

Der Windows-Agent kann weiterhin über `.\scripts\Start-Agent.ps1 -Port 5081` senden. Für optionale KI-Aufrufe kann der Container den Schlüssel zur Laufzeit als Umgebungsvariable erhalten. Ein bereits im Terminal gesetztes `OPENROUTER_API_KEY` wird mit `--env OPENROUTER_API_KEY` weitergegeben.

**Stand der Prüfung** — .NET-Build, Windows-Messung, lokale API, Dashboard und KI-Ablauf wurden getestet. Der Docker-Start wurde in der bisherigen Entwicklungsumgebung mangels Docker Engine noch nicht ausgeführt.

## Grenzen und nächste Schritte

CPU-Werte beruhen auf einem Messfenster und können von der Task-Manager-Anzeige abweichen. Prozess-RAM bezeichnet das Working Set. Gemeinsam genutzte Speicherseiten können in mehreren Prozessen enthalten sein. Geschützte oder beendete Prozesse können in der Übersicht fehlen.

Die Anwendung ist ein lokaler MVP. Die gespeicherte Historie enthält nur Systemwerte, keine Prozessübersicht. Eine KI-Antwort liefert mögliche Erklärungen; Anpassungen am Rechner werden manuell durchgeführt.

Als nächste Schritte sind ein vollständiger Docker-Funktionstest, GitHub Actions und eine lokale Kubernetes-Bereitstellung vorgesehen.


## Docker- und Kubernetes-Monitoring

Optionaler, separater Collector (Python 3.9+, keine Pakete). Er verwendet ausschließlich
lesende Docker-/kubectl-Kommandos auf dem Host und sendet die letzte Übersicht an die lokale
CloudHub-API. Keine Docker-Socket-Mounts, Kubeconfig oder CLI-Installation im API-Container.
Keine Logs, Umgebungsvariablen, Secrets oder KI-Übertragung. Die bestehenden PC-Messungen bleiben unverändert.

1. Docker Desktop oder eine vertrauenswürdige Docker-CLI-Verbindung einrichten; für Kubernetes
   kubectl und einen bereits funktionierenden Kontext mit Leserechten für Pods und Nodes.
2. Verfügbare Kontexte anzeigen: `docker context ls` und `kubectl config get-contexts`.
3. API wie oben auf 127.0.0.1 starten. In einem zweiten Terminal (Beispiele: die tatsächlichen Kontextnamen einsetzen):

```powershell
python scripts/infrastructure_monitor.py --docker-context desktop-linux --kube-context docker-desktop --namespace default --port 5081
```

Nur Docker: `python scripts/infrastructure_monitor.py --docker-context desktop-linux`.
Nur Kubernetes: `python scripts/infrastructure_monitor.py --kube-context docker-desktop --namespace default`.
`--once` sendet eine einzelne Übersicht. `--interval` (10–30 Sekunden) ist die Pause nach jeder Sammlung.
Der Windows-Agent kann unabhängig weiterlaufen. Das Dashboard zeigt Container (auch gestoppte),
Pods eines gewählten Namespace (Ready/Restarts/Fehlerzustände) und Nodes sowie CPU/RAM, falls
Docker Stats bzw. Kubernetes Metrics API verfügbar sind. Docker zeigt CPU in Prozent und
Speicherverbrauch/Limit; Kubernetes zeigt CPU (z. B. m = Millicores) und Speicher (z. B. Mi).
Kubernetes-Nutzungsmetriken benötigen eine funktionierende Metrics API (z. B. metrics-server)
und passende Leseberechtigungen. Fehlende Werte bleiben leer, fehlende Rechte oder CLI werden
als nicht erreichbar angezeigt. Die Datenquellen werden getrennt ausgewertet; pro Quelle werden
maximal 25 Einträge alphabetisch angezeigt, mit Gesamtzahl. Ein einzelner Collector überschreibt
die letzte Übersicht, keine Historie und kein Multi-Cluster-Aggregat. Nach 90 Sekunden ohne
neue Übersicht erscheint ein Veraltet-Hinweis.

Wenn die API in Docker läuft, Port ausschließlich lokal veröffentlichen (z. B.
`-p 127.0.0.1:5081:8080`) und den Collector weiterhin auf dem Host starten.
Die lokale API ist kein authentifizierter öffentlicher Dienst; nicht für LAN/Internet freigeben.
Docker-Zugriff ist privilegiert: nur vertrauenswürdige Kontexte und Nutzer verwenden, für
Kubernetes einen möglichst eingeschränkten Lesezugang. Der Collector ändert keine Ressourcen.
Live-Tests mit Docker Desktop und einem echten Cluster sind zusätzlich zu den CI-Tests nötig.

Tests: `python -m unittest discover -s tests/infrastructure -v` und
`dotnet run --project tests/CloudHub.Checks.Smoke`.

## Optional: Prometheus und Grafana

Mit Docker Compose lokal starten: `docker compose -f compose.monitoring.yml up --build -d`.
CloudHub: http://localhost:5081, Prometheus: http://localhost:9090, Grafana: http://localhost:3000.
Grafana verwendet initial admin/admin; beim ersten Login Passwort ändern. Dashboard „CloudHub PC Monitoring“ ist vorkonfiguriert.
Windows-Agent wie oben starten. Prometheus erfasst alle 15 Sekunden CPU, RAM und Speicherplatz sowie den Frischeindikator; fehlende oder über 120 Sekunden alte Messwerte werden nicht als Null exportiert. Keine Prozessnamen oder PIDs. Historie sieben Tage in einem Volume. Infrastrukturmetriken bleiben vorerst im bestehenden CloudHub-Dashboard.
Der Export ist standardmäßig deaktiviert und wird durch Compose aktiviert. Die Host-Prüfung erlaubt zusätzlich ausschließlich GET /metrics für den Compose-Host cloudhub. Alle Ports bleiben lokal gebunden; nicht öffentlich bereitstellen.
Prüfen: Prometheus Targets (cloudhub UP), Grafana-Dashboard und `dotnet run --project tests/CloudHub.Checks.Smoke`. Stoppen: `docker compose -f compose.monitoring.yml down` (Volumes bleiben erhalten).
