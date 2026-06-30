# Verlauf-Import beim Start (Startup Chat Backfill)

**Datum:** 2026-06-30
**Status:** Genehmigt, bereit für Implementierungsplan

## Problem

Wenn jemand im CS2-Chat in einer Fremdsprache schreibt, *bevor* der Übersetzer
gestartet wird, geht diese Nachricht verloren: Der `ConsoleLogTailer` wird mit
`startFromBeginning: false` konstruiert und seekt ans Dateiende, übersetzt also
nur Zeilen, die *nach* dem Programmstart geschrieben werden.

`startFromBeginning: false` ist eine bewusste Entscheidung (siehe `CLAUDE.md`):
Den ganzen Log von vorne zu lesen würde pro vergangener Chatzeile einen
Google-Translate-Call auslösen. Die naive Lösung („alles von vorne lesen") führt
genau dieses Problem wieder ein.

## Ziel

Beim Start einmalig die **letzten N** Chatzeilen aus der bestehenden
`console.log` einlesen, sie wie Live-Nachrichten übersetzen, und sie optisch
durch einen Trenner vom Live-Feed abgrenzen. N ist in den Einstellungen
konfigurierbar (Default 30, Bereich 0–200, `0` = aus).

## Nicht-Ziele

- Keine Erkennung von Match-Grenzen. „Letzte N Nachrichten" ist die gewählte
  Heuristik; sie kann ein paar Zeilen eines vorherigen Matches der Session
  enthalten. Bewusst akzeptiert (Robustheit > Präzision).
- Keine endlose Historie. CS2 kürzt `console.log` bei jedem Spielstart; die Datei
  enthält nur die aktuelle Spiel-Session.
- Kein neues Caching/Rate-Limiting-System. Der bestehende `TranslationService`
  (Cache + Skip-bei-gleicher-Sprache) bleibt unverändert.

## Architektur

Pipeline beim Start (geänderte Teile **fett**):

```
console.log
  → ChatLogBackfill.Read(path, N)   ← NEU: liest letzte N Chatzeilen + EndOffset
      → N Nachrichten in Feed + sequenzielle Übersetzung
      → Trenner "──── Neue Nachrichten ────"
  → ConsoleLogTailer(startOffset: EndOffset)   ← NEU: startet ab EndOffset statt Ende
      → ChatLineParser → TranslationService → Feed   (Live, unverändert)
```

### Komponente 1 — `ChatLogBackfill` (Core, neu)

`src/CS2ChatTranslator.Core/Services/ChatLogBackfill.cs`

```
public static (IReadOnlyList<ChatMessage> Messages, long EndOffset) Read(string path, int maxCount)
```

- Öffnet die Datei lesend mit denselben Share-Flags wie der Tailer
  (`FileShare.ReadWrite | FileShare.Delete`) — CS2 darf weiterschreiben.
- Liest den aktuellen Inhalt vollständig, dekodiert UTF-8, splittet in Zeilen.
- Parst jede Zeile über den bestehenden `ChatLineParser.TryParse`; sammelt nur
  echte `ChatMessage`-Treffer (Nicht-Chat-/System-Zeilen werden verworfen).
- Gibt die **letzten `maxCount`** gesammelten Nachrichten zurück (Reihenfolge:
  ältest → neuest), plus `EndOffset` = Byte-Länge, bis zu der gelesen wurde.
- Verhalten in Sonderfällen:
  - `maxCount <= 0` → leere Liste, `EndOffset` = aktuelle Dateilänge.
  - Datei fehlt/nicht lesbar → leere Liste, `EndOffset` = 0.
  - Weniger als `maxCount` Chatzeilen vorhanden → alle vorhandenen.

**Abhängigkeiten:** `ChatLineParser`, `ChatMessage`. Reiner Dateilesevorgang,
kein Netzwerk, keine UI.

### Komponente 2 — `ConsoleLogTailer` (Erweiterung)

Neuer optionaler Konstruktor-Parameter:

```
public ConsoleLogTailer(string path, TimeSpan? pollInterval = null,
                        bool startFromBeginning = false, long startOffset = -1)
```

- `startOffset >= 0`: In `OpenAndSeek` wird auf `startOffset` geseekt und
  `_lastPosition = startOffset` gesetzt — geklemmt auf die aktuelle Dateilänge
  (falls die Datei zwischen Backfill-Lesen und Tailer-Start gekürzt wurde, greift
  die bestehende Truncation-Logik beim nächsten Tick).
- `startOffset < 0` (Default): unverändertes Verhalten — `startFromBeginning`
  entscheidet zwischen Anfang und Ende.
- **Zweck:** Der Tailer setzt exakt dort fort, wo der Backfill aufgehört hat →
  keine Lücke und keine Doppelung zwischen Verlauf- und Live-Nachrichten.

Bestehende Tests bleiben gültig (Default `startOffset = -1` ändert nichts).

### Komponente 3 — `AppConfig` (Erweiterung)

```
public int BackfillMessageCount { get; set; } = 30;
```

- Round-trip über `ConfigStore` automatisch (camelCase: `backfillMessageCount`).
- Alte `config.json` ohne das Feld → `System.Text.Json` lässt den
  Initializer-Default 30 stehen.

### Komponente 4 — Settings-Dialoge

**WinForms** (`SettingsForm.cs`): Ein `NumericUpDown` (Minimum 0, Maximum 200,
Wert aus `current.BackfillMessageCount`), Label „Verlauf beim Start (Nachrichten):".
Fenster-Höhe leicht vergrößern. In `OnOk` den Wert ins neu erzeugte `AppConfig`
schreiben. Die `Result`-Kopie im Konstruktor ebenfalls um das Feld ergänzen.

**Avalonia** (`SettingsWindow.axaml` + `.axaml.cs`): Ein `NumericUpDown`
(`Minimum=0`, `Maximum=200`, `Increment=1`) plus Label im Grid; im Code-Behind
lesen/schreiben analog. Wert beim `Close(result)` ins `AppConfig` übernehmen.

### Komponente 5 — Start-Flow in beiden UIs (`StartTailer`)

Ablauf, wenn ein gültiger Pfad existiert:

1. **Datei-Lesen auf Hintergrund-Thread** (`Task.Run`), damit die UI nicht
   blockiert: `ChatLogBackfill.Read(path, _config.BackfillMessageCount)`.
2. Zurück auf dem UI-Thread (`BeginInvoke` / `Dispatcher.UIThread.Post`):
   - Falls Liste leer → kein Trenner, kein Backfill-Rendering; Tailer mit
     **End-Seek** (`startOffset = -1`) starten (altes Verhalten). `EndOffset`
     wird in diesem Fall **nicht** verwendet — so kann ein `EndOffset = 0` aus
     einer unlesbaren Datei nie zum Lesen-von-vorne führen.
   - Sonst: jede der N Nachrichten via bestehendem Append-Pfad in den Feed
     einfügen (zunächst „[Übersetze…]"), in `_messages`/`_ranges`/`_inlines`
     wie Live-Nachrichten registrieren. Trimming-Check wie gehabt.
3. **Übersetzungen sequenziell**: die N Nachrichten in einer eigenen
   `async`-Schleife eine nach der anderen `await`en (nicht der fire-and-forget
   `HandleNewMessage`-Pfad), um keinen Burst auf den kostenlosen
   Google-Endpoint zu feuern. Pro Fertigstellung `UpdateMessageTranslation`.
4. **Trenner** rendern (siehe Komponente 6).
5. Tailer starten: bei erfolgtem Backfill
   `ConsoleLogTailer(path, startOffset: endOffset)`, sonst der bestehende
   `ConsoleLogTailer(path, startFromBeginning: false)` (End-Seek). Events
   abonnieren, `Start()`.

Backfill läuft **einmal pro `StartTailer`-Aufruf**: beim Initial-Start
(`OnLoad`/`Opened`) und beim Pfadwechsel in den Einstellungen
(`pathChanged → StartTailer`). Für denselben Pfad wird `StartTailer` nicht
wiederholt aufgerufen, also kein Doppel-Backfill.

Live-Pfad (`OnLineRead` → `HandleNewMessage`) bleibt unverändert.

### Komponente 6 — Trenner & Trimming

Der Trenner (`──── Neue Nachrichten ────`, dezent/dimmed, italic) ist **keine**
`ChatMessage`:
- WinForms: einmalig als gefärbter Text in die `RichTextBox` angehängt. Folgende
  Live-Nachrichten berechnen ihre Ranges ohnehin aus `_chatBox.TextLength`, also
  natürlich nach dem Trenner.
- Avalonia: als zusätzliche(r) `Run`(s) in `Inlines`, nicht in `_inlines` als
  Nachricht getrackt.

**Trimming-Interaktion:** Der Trenner ist an die Verlauf/Live-Grenze verankert.
Wenn `TrimOldest` (`MaxMessages = 500`) die letzte Verlauf-Nachricht *über* dem
Trenner entfernt, wird der Trenner mitentfernt, und die Char-/Index-Buchhaltung
(`ShiftRangesAfter` / `ShiftCharsAfter`, `TrimOldest`) wird entsprechend
korrigiert. So bleibt kein verwaister „Neue Nachrichten"-Marker am oberen Rand
stehen.

## Threading

- Backfill-**Dateilesen**: Hintergrund-Thread (`Task.Run`).
- Backfill-**Übersetzungen**: sequenziell (`await` nacheinander) auf dem
  UI-async-Pfad — bewusst seriell gegen Rate-Limiting.
- Alle Feed-Mutationen weiterhin nur auf dem UI-Thread.
- Live-Übersetzungen bleiben fire-and-forget (`async void HandleNewMessage`).

## Edge Cases

| Fall | Verhalten |
|------|-----------|
| `BackfillMessageCount = 0` | Kein Backfill, kein Trenner — Verhalten wie heute. |
| Datei fehlt | StartTailer bricht ohnehin ab (Pfad ungültig). |
| Datei existiert, aber unlesbar / 0 Treffer | Kein Backfill, kein Trenner; Tailer startet mit End-Seek (`startOffset = -1`), nicht von vorne. |
| Weniger als N Chatzeilen | Alle vorhandenen werden geladen. |
| Datei wird zwischen Backfill-Lesen und Tailer-Start gekürzt | `startOffset` auf neue Länge geklemmt; bestehende Truncation-Logik fängt den Rest. |
| Pfadwechsel zur Laufzeit | Backfill läuft erneut für die neue Datei (Feed wird wie bisher nicht geleert — vorbestehendes Verhalten). |
| Alte `config.json` ohne Feld | Default 30. |

## Tests (Core, xUnit)

`ChatLogBackfill`:
- Liefert die letzten N bei mehr als N Chatzeilen.
- Liefert alle bei weniger als N.
- `maxCount <= 0` → leer, `EndOffset` = Dateilänge.
- Datei fehlt → leer, `EndOffset` = 0.
- Filtert Nicht-Chat-/System-Zeilen heraus (Wiederverwendung der realen
  Log-Slice aus den Parser-Tests).
- `EndOffset` entspricht der gelesenen Byte-Länge.

`ConsoleLogTailer`:
- `startOffset` seekt korrekt und liefert nur Zeilen ab diesem Offset.
- Klemmung bei kleinerer Dateilänge (Truncation) führt nicht zu Exception.

UI-Logik wird nicht durch Tests abgedeckt (bestehende Konvention: Tests
referenzieren nur Core).

## Betroffene Dateien

- **Neu:** `src/CS2ChatTranslator.Core/Services/ChatLogBackfill.cs`
- `src/CS2ChatTranslator.Core/Services/ConsoleLogTailer.cs` (Parameter)
- `src/CS2ChatTranslator.Core/Models/AppConfig.cs` (Feld)
- `src/CS2ChatTranslator/UI/SettingsForm.cs` (NumericUpDown)
- `src/CS2ChatTranslator/UI/MainForm.cs` (StartTailer, Trenner, Trimming)
- `src/CS2ChatTranslator.Avalonia/Views/SettingsWindow.axaml(.cs)` (NumericUpDown)
- `src/CS2ChatTranslator.Avalonia/Views/MainWindow.axaml.cs` (StartTailer, Trenner, Trimming)
- **Neu:** `tests/CS2ChatTranslator.Tests/ChatLogBackfillTests.cs`
- `tests/CS2ChatTranslator.Tests/ConsoleLogTailerTests.cs` (startOffset-Tests)
- `CLAUDE.md` (Doku der neuen Komponente + des Start-Flows)
