# Startup Chat Backfill Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Beim Start einmalig die letzten N Chatzeilen aus der bestehenden `console.log` einlesen, wie Live-Nachrichten übersetzen und durch einen Trenner vom Live-Feed abgrenzen — so werden Fremdsprachen-Nachrichten, die vor dem Programmstart geschrieben wurden, noch übersetzt.

**Architecture:** Ein neuer Core-Service `ChatLogBackfill` liest die letzten N geparsten Chat-Nachrichten plus den Byte-Offset, bis zu dem gelesen wurde. Der `ConsoleLogTailer` bekommt einen optionalen `startOffset`, damit der Live-Tailer nahtlos genau dort fortsetzt (keine Lücke, keine Doppelung). Beide UIs rufen beim `StartTailer` zuerst den Backfill auf (Datei lesen im Hintergrund, Nachrichten anhängen, **seriell** übersetzen, Trenner rendern) und starten danach den Tailer ab dem Offset.

**Tech Stack:** .NET 10, C#, xUnit, WinForms (`net10.0-windows`), Avalonia 11.2.x (`net10.0`), GTranslate.

## Global Constraints

- Core-Code (`net10.0`) darf keine Windows-/UI-Abhängigkeit einführen — `ChatLogBackfill` lebt in `CS2ChatTranslator.Core`.
- Tests targeten `net10.0` und referenzieren **nur** `CS2ChatTranslator.Core` (kein Verweis auf das WinForms-Projekt).
- Service-Logik gehört in Core, nicht dupliziert in die zwei UI-Projekte.
- `ConsoleLogTailer` öffnet die Datei immer mit `FileShare.ReadWrite | FileShare.Delete` (CS2 muss weiterschreiben können).
- Backfill-Übersetzungen laufen **seriell** (eine nach der anderen `await`en), Live-Übersetzungen bleiben fire-and-forget.
- N: Default 30, Bereich 0–200, `0` = Feature aus.
- Config: `ConfigStore` nutzt camelCase; neue Felder werden automatisch round-trippt.
- UI-Logik wird per Konvention nicht durch automatisierte Tests abgedeckt; UI-Tasks verifizieren über `dotnet build` + beschriebenen manuellen Check.
- Commit-Messages enden mit der Co-Authored-By-Zeile (siehe Steps).

---

### Task 1: `AppConfig.BackfillMessageCount`

**Files:**
- Modify: `src/CS2ChatTranslator.Core/Models/AppConfig.cs`
- Test: `tests/CS2ChatTranslator.Tests/AppConfigTests.cs` (neu)

**Interfaces:**
- Produces: `AppConfig.BackfillMessageCount` (`int`, Default `30`), JSON camelCase `backfillMessageCount`.

- [ ] **Step 1: Failing test schreiben**

Neue Datei `tests/CS2ChatTranslator.Tests/AppConfigTests.cs`:

```csharp
using System.Text.Json;
using CS2ChatTranslator.Models;

namespace CS2ChatTranslator.Tests;

public class AppConfigTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public void BackfillMessageCount_DefaultsTo30()
    {
        Assert.Equal(30, new AppConfig().BackfillMessageCount);
    }

    [Fact]
    public void BackfillMessageCount_MissingInJson_UsesDefault()
    {
        var cfg = JsonSerializer.Deserialize<AppConfig>(
            "{\"targetLanguage\":\"de\",\"consoleLogPath\":\"x\"}", Options);
        Assert.NotNull(cfg);
        Assert.Equal(30, cfg!.BackfillMessageCount);
    }

    [Fact]
    public void BackfillMessageCount_RoundTrips()
    {
        var json = JsonSerializer.Serialize(
            new AppConfig { BackfillMessageCount = 75 }, Options);
        var cfg = JsonSerializer.Deserialize<AppConfig>(json, Options);
        Assert.Equal(75, cfg!.BackfillMessageCount);
    }
}
```

- [ ] **Step 2: Test laufen lassen, Fehlschlag prüfen**

Run: `dotnet test --filter "FullyQualifiedName~AppConfigTests"`
Expected: FAIL — Kompilierfehler „'AppConfig' does not contain a definition for 'BackfillMessageCount'".

- [ ] **Step 3: Feld hinzufügen**

`src/CS2ChatTranslator.Core/Models/AppConfig.cs` komplett:

```csharp
namespace CS2ChatTranslator.Models;

public sealed class AppConfig
{
    public string TargetLanguage { get; set; } = "en";
    public string ConsoleLogPath { get; set; } = "";
    public int BackfillMessageCount { get; set; } = 30;
}
```

- [ ] **Step 4: Test laufen lassen, Erfolg prüfen**

Run: `dotnet test --filter "FullyQualifiedName~AppConfigTests"`
Expected: PASS (3 Tests).

- [ ] **Step 5: Commit**

```bash
git add src/CS2ChatTranslator.Core/Models/AppConfig.cs tests/CS2ChatTranslator.Tests/AppConfigTests.cs
git commit -m "$(cat <<'EOF'
Add BackfillMessageCount to AppConfig

Co-Authored-By: Claude Opus 4.8 (1M context) <noreply@anthropic.com>
EOF
)"
```

---

### Task 2: `ConsoleLogTailer` startOffset

**Files:**
- Modify: `src/CS2ChatTranslator.Core/Services/ConsoleLogTailer.cs`
- Test: `tests/CS2ChatTranslator.Tests/ConsoleLogTailerTests.cs`

**Interfaces:**
- Produces: `new ConsoleLogTailer(string path, TimeSpan? pollInterval = null, bool startFromBeginning = false, long startOffset = -1)`. Bei `startOffset >= 0` seekt der Tailer dorthin (auf Dateilänge geklemmt) statt ans Ende.

- [ ] **Step 1: Failing tests schreiben**

In `tests/CS2ChatTranslator.Tests/ConsoleLogTailerTests.cs` vor der `WaitUntil`-Hilfsmethode (vor Zeile 95) diese zwei Tests einfügen:

```csharp
    [Fact]
    public async Task StartOffset_SkipsContentBeforeOffset()
    {
        File.WriteAllText(_path, "[ALL] hist: one\n", Encoding.UTF8);
        var offset = new FileInfo(_path).Length;
        File.AppendAllText(_path, "[ALL] hist: two\n", Encoding.UTF8);

        var received = new List<string>();
        using var tailer = new ConsoleLogTailer(_path, TimeSpan.FromMilliseconds(50), startOffset: offset);
        tailer.LineRead += (_, line) => { lock (received) received.Add(line); };
        tailer.Start();

        await WaitUntil(() => received.Contains("[ALL] hist: two"), TimeSpan.FromSeconds(3));

        Assert.Contains("[ALL] hist: two", received);
        Assert.DoesNotContain("[ALL] hist: one", received);
    }

    [Fact]
    public async Task StartOffset_BeyondFileLength_DoesNotThrow()
    {
        File.WriteAllText(_path, "[ALL] hist: one\n", Encoding.UTF8);
        var bogusOffset = new FileInfo(_path).Length + 10_000;

        var received = new List<string>();
        using var tailer = new ConsoleLogTailer(_path, TimeSpan.FromMilliseconds(50), startOffset: bogusOffset);
        tailer.LineRead += (_, line) => { lock (received) received.Add(line); };
        tailer.Start();

        await Task.Delay(150);
        File.AppendAllText(_path, "[ALL] fresh: line\n", Encoding.UTF8);
        await WaitUntil(() => received.Contains("[ALL] fresh: line"), TimeSpan.FromSeconds(3));

        Assert.Contains("[ALL] fresh: line", received);
        Assert.DoesNotContain("[ALL] hist: one", received);
    }
```

- [ ] **Step 2: Tests laufen lassen, Fehlschlag prüfen**

Run: `dotnet test --filter "FullyQualifiedName~ConsoleLogTailerTests.StartOffset_SkipsContentBeforeOffset"`
Expected: FAIL — Kompilierfehler (Konstruktor kennt `startOffset` nicht).

- [ ] **Step 3: `startOffset` implementieren**

In `src/CS2ChatTranslator.Core/Services/ConsoleLogTailer.cs`:

a) Feld nach `_startFromBeginning` (Zeile 10) ergänzen:

```csharp
    private readonly bool _startFromBeginning;
    private readonly long _startOffset;
```

b) Konstruktor (Zeilen 23–29) ersetzen durch:

```csharp
    public ConsoleLogTailer(string path, TimeSpan? pollInterval = null,
                            bool startFromBeginning = false, long startOffset = -1)
    {
        _path = path;
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500);
        _startFromBeginning = startFromBeginning;
        _startOffset = startOffset;
        _timer = new System.Threading.Timer(OnTick, null, Timeout.Infinite, Timeout.Infinite);
    }
```

c) `OpenAndSeek` (Zeilen 37–54) ersetzen durch:

```csharp
    private void OpenAndSeek()
    {
        _stream?.Dispose();
        _stream = new FileStream(
            _path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (_startOffset >= 0)
        {
            var pos = Math.Min(_startOffset, _stream.Length);
            _stream.Seek(pos, SeekOrigin.Begin);
            _lastPosition = pos;
        }
        else if (_startFromBeginning)
        {
            _stream.Seek(0, SeekOrigin.Begin);
            _lastPosition = 0;
        }
        else
        {
            _stream.Seek(0, SeekOrigin.End);
            _lastPosition = _stream.Position;
        }
        _partialLine = "";
    }
```

Hinweis: `OpenAndSeek` wird auch von `TryReopen` (Fehler-Recovery) aufgerufen; dort re-seekt es erneut auf `startOffset`. Das ist akzeptabel — Reopen ist ein seltener Fehlerpfad.

- [ ] **Step 4: Komplette Tailer-Tests laufen lassen**

Run: `dotnet test --filter "FullyQualifiedName~ConsoleLogTailerTests"`
Expected: PASS (6 Tests — 4 bestehende + 2 neue). Die bestehenden bleiben grün, weil `startOffset = -1` das alte Verhalten erhält.

- [ ] **Step 5: Commit**

```bash
git add src/CS2ChatTranslator.Core/Services/ConsoleLogTailer.cs tests/CS2ChatTranslator.Tests/ConsoleLogTailerTests.cs
git commit -m "$(cat <<'EOF'
Add startOffset to ConsoleLogTailer for seamless backfill resume

Co-Authored-By: Claude Opus 4.8 (1M context) <noreply@anthropic.com>
EOF
)"
```

---

### Task 3: `ChatLogBackfill` Service

**Files:**
- Create: `src/CS2ChatTranslator.Core/Services/ChatLogBackfill.cs`
- Test: `tests/CS2ChatTranslator.Tests/ChatLogBackfillTests.cs` (neu)

**Interfaces:**
- Consumes: `ChatLineParser.TryParse(string?, out ChatMessage?)`, `ChatMessage`.
- Produces: `ChatLogBackfill.Read(string path, int maxCount) → (IReadOnlyList<ChatMessage> Messages, long EndOffset)`. Liefert die letzten `maxCount` geparsten Chat-Nachrichten (ältest→neuest) + die gelesene Byte-Länge. `maxCount <= 0` → leer + Dateilänge. Datei fehlt/unlesbar → leer + `0`.

- [ ] **Step 1: Failing tests schreiben**

Neue Datei `tests/CS2ChatTranslator.Tests/ChatLogBackfillTests.cs`:

```csharp
using System.Text;
using CS2ChatTranslator.Services;

namespace CS2ChatTranslator.Tests;

public class ChatLogBackfillTests : IDisposable
{
    private readonly string _path = Path.Combine(
        Path.GetTempPath(),
        $"cs2-backfill-test-{Guid.NewGuid():N}.log");

    public void Dispose()
    {
        try { File.Delete(_path); } catch { }
    }

    [Fact]
    public void Read_ReturnsLastN_WhenMoreThanN()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 10; i++) sb.Append($"[ALL] P{i}: msg{i}\n");
        File.WriteAllText(_path, sb.ToString(), Encoding.UTF8);

        var (messages, _) = ChatLogBackfill.Read(_path, 3);

        Assert.Equal(3, messages.Count);
        Assert.Equal("msg7", messages[0].Original);
        Assert.Equal("msg8", messages[1].Original);
        Assert.Equal("msg9", messages[2].Original);
    }

    [Fact]
    public void Read_ReturnsAll_WhenFewerThanN()
    {
        File.WriteAllText(_path, "[ALL] A: one\n[CT] B: two\n", Encoding.UTF8);

        var (messages, _) = ChatLogBackfill.Read(_path, 30);

        Assert.Equal(2, messages.Count);
        Assert.Equal("one", messages[0].Original);
        Assert.Equal("two", messages[1].Original);
    }

    [Fact]
    public void Read_IgnoresNonChatLines()
    {
        File.WriteAllText(_path,
            "[RenderSystem] init\n[ALL] A: hi\nrandom noise\n[Client] tick\n",
            Encoding.UTF8);

        var (messages, _) = ChatLogBackfill.Read(_path, 30);

        Assert.Single(messages);
        Assert.Equal("hi", messages[0].Original);
    }

    [Fact]
    public void Read_MaxCountZero_ReturnsEmptyAndFileLength()
    {
        File.WriteAllText(_path, "[ALL] A: hi\n", Encoding.UTF8);
        var len = new FileInfo(_path).Length;

        var (messages, endOffset) = ChatLogBackfill.Read(_path, 0);

        Assert.Empty(messages);
        Assert.Equal(len, endOffset);
    }

    [Fact]
    public void Read_MissingFile_ReturnsEmptyAndZero()
    {
        var (messages, endOffset) = ChatLogBackfill.Read(_path, 30);

        Assert.Empty(messages);
        Assert.Equal(0L, endOffset);
    }

    [Fact]
    public void Read_EndOffset_EqualsFileByteLength()
    {
        // Umlaute → Mehrbyte-UTF-8, Test prüft Byte- nicht Zeichenlänge.
        File.WriteAllText(_path, "[ALL] Ä: grüß dich\n", Encoding.UTF8);
        var len = new FileInfo(_path).Length;

        var (_, endOffset) = ChatLogBackfill.Read(_path, 30);

        Assert.Equal(len, endOffset);
    }
}
```

- [ ] **Step 2: Tests laufen lassen, Fehlschlag prüfen**

Run: `dotnet test --filter "FullyQualifiedName~ChatLogBackfillTests"`
Expected: FAIL — Kompilierfehler (`ChatLogBackfill` existiert nicht).

- [ ] **Step 3: Service implementieren**

Neue Datei `src/CS2ChatTranslator.Core/Services/ChatLogBackfill.cs`:

```csharp
using System.Text;
using CS2ChatTranslator.Models;

namespace CS2ChatTranslator.Services;

public static class ChatLogBackfill
{
    public static (IReadOnlyList<ChatMessage> Messages, long EndOffset) Read(string path, int maxCount)
    {
        if (maxCount <= 0)
        {
            return (Array.Empty<ChatMessage>(), SafeLength(path));
        }

        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var recent = new Queue<ChatMessage>(maxCount);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (ChatLineParser.TryParse(line, out var msg) && msg is not null)
                {
                    recent.Enqueue(msg);
                    if (recent.Count > maxCount) recent.Dequeue();
                }
            }

            var endOffset = stream.Length;
            return (recent.ToArray(), endOffset);
        }
        catch
        {
            return (Array.Empty<ChatMessage>(), 0L);
        }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0L; }
    }
}
```

- [ ] **Step 4: Tests laufen lassen, Erfolg prüfen**

Run: `dotnet test --filter "FullyQualifiedName~ChatLogBackfillTests"`
Expected: PASS (6 Tests).

- [ ] **Step 5: Gesamte Suite laufen lassen**

Run: `dotnet test`
Expected: PASS (alle bestehenden + neuen Tests).

- [ ] **Step 6: Commit**

```bash
git add src/CS2ChatTranslator.Core/Services/ChatLogBackfill.cs tests/CS2ChatTranslator.Tests/ChatLogBackfillTests.cs
git commit -m "$(cat <<'EOF'
Add ChatLogBackfill service to read last N chat messages at startup

Co-Authored-By: Claude Opus 4.8 (1M context) <noreply@anthropic.com>
EOF
)"
```

---

### Task 4: WinForms — Backfill-Flow in `MainForm`

**Files:**
- Modify: `src/CS2ChatTranslator/UI/MainForm.cs`

**Interfaces:**
- Consumes: `ChatLogBackfill.Read(path, count)`, `new ConsoleLogTailer(path, startOffset:)`, `_config.BackfillMessageCount`.

Diese Aufgabe hat keinen automatisierten Test (UI-Konvention). Verifikation = `dotnet build` + manueller Check.

- [ ] **Step 1: Separator-Felder + Konstante hinzufügen**

In `src/CS2ChatTranslator/UI/MainForm.cs` nach `private bool _replyOnboardingShown;` (Zeile 29) einfügen:

```csharp
    private const string SeparatorText = "──────────  Neue Nachrichten  ──────────\n";
    private int _separatorStart = -1;
    private int _separatorEnd = -1;
```

- [ ] **Step 2: `StartTailer` durch Backfill-fähige Version ersetzen**

`StartTailer` (Zeilen 77–97) komplett ersetzen durch:

```csharp
    private async void StartTailer()
    {
        if (string.IsNullOrWhiteSpace(_config.ConsoleLogPath) ||
            !File.Exists(_config.ConsoleLogPath))
        {
            return;
        }

        var path = _config.ConsoleLogPath;
        var count = _config.BackfillMessageCount;
        long startOffset = -1;

        if (count > 0)
        {
            try
            {
                var (messages, endOffset) = await Task.Run(() => ChatLogBackfill.Read(path, count));
                if (messages.Count > 0 && IsHandleCreated)
                {
                    await BackfillMessagesAsync(messages);
                    AppendSeparator();
                    startOffset = endOffset;
                }
            }
            catch
            {
                // Backfill ist best-effort: bei Fehler ohne Verlauf live starten.
                startOffset = -1;
            }
        }

        try
        {
            _tailer = startOffset >= 0
                ? new ConsoleLogTailer(path, startOffset: startOffset)
                : new ConsoleLogTailer(path, startFromBeginning: false);
            _tailer.LineRead += OnLineRead;
            _tailer.ErrorOccurred += OnTailerError;
            _tailer.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Kann console.log nicht öffnen:\n{ex.Message}",
                "Fehler", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task BackfillMessagesAsync(IReadOnlyList<ChatMessage> messages)
    {
        foreach (var m in messages)
        {
            _chatFound++;
            _messages.Add(m);
            AppendMessage(m);
        }

        foreach (var m in messages)
        {
            try
            {
                var result = await _translator.TranslateAsync(m.Original, _config.TargetLanguage);
                m.Translation = result.Text;
                m.TranslationFailed = result.Failed;
                m.SourceLanguage = result.SourceLanguage;
                if (!result.Failed) _translated++;
            }
            catch
            {
                m.Translation = m.Original;
                m.TranslationFailed = true;
            }
            if (IsHandleCreated) UpdateMessageTranslation(m);
        }
    }

    private void AppendSeparator()
    {
        _separatorStart = _chatBox.TextLength;
        AppendColored(SeparatorText, Color.DimGray, _fontItalic!);
        _separatorEnd = _chatBox.TextLength;
        ScrollToBottom();
    }
```

- [ ] **Step 3: `TrimOldest` separator-aware machen**

`TrimOldest` (Zeilen 243–278) komplett ersetzen durch:

```csharp
    private void TrimOldest(int count)
    {
        if (count <= 0) return;
        var toRemove = _messages.Take(count).ToList();
        var cutEnd = 0;
        foreach (var m in toRemove)
        {
            if (_ranges.TryGetValue(m.Id, out var r))
            {
                cutEnd = Math.Max(cutEnd, r.End);
                _ranges.Remove(m.Id);
            }
        }
        _messages.RemoveRange(0, count);

        // Trenner mitentfernen, sobald keine Verlauf-Nachricht mehr davor steht.
        if (_separatorStart >= 0 && cutEnd >= _separatorStart)
        {
            cutEnd = Math.Max(cutEnd, _separatorEnd);
            _separatorStart = -1;
            _separatorEnd = -1;
        }

        if (cutEnd > 0)
        {
            SendMessage(_chatBox.Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
            try
            {
                _chatBox.Select(0, cutEnd);
                _chatBox.SelectedText = "";
                foreach (var r in _ranges.Values)
                {
                    r.Start -= cutEnd;
                    r.TranslationStart -= cutEnd;
                    r.End -= cutEnd;
                }
                if (_separatorStart >= 0)
                {
                    _separatorStart -= cutEnd;
                    _separatorEnd -= cutEnd;
                }
            }
            finally
            {
                SendMessage(_chatBox.Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero);
                _chatBox.Invalidate();
            }
        }
    }
```

- [ ] **Step 4: Build prüfen**

Run: `dotnet build src/CS2ChatTranslator/CS2ChatTranslator.csproj`
Expected: Build erfolgreich, 0 Errors.

- [ ] **Step 5: Manueller Check (kurz)**

Falls eine `console.log` mit vorhandenem Chat verfügbar ist: `dotnet run --project src/CS2ChatTranslator` starten. Erwartung: Beim Start erscheinen die letzten ~30 Chatzeilen (zunächst „[Übersetze…]", dann nacheinander übersetzt), darunter die Trenner-Zeile „────── Neue Nachrichten ──────", danach laufen neue Zeilen live ein. Ist keine Log-Datei verfügbar, diesen Step als „nicht ausführbar" notieren — Build-Erfolg genügt.

- [ ] **Step 6: Commit**

```bash
git add src/CS2ChatTranslator/UI/MainForm.cs
git commit -m "$(cat <<'EOF'
Wire startup chat backfill into WinForms MainForm

Co-Authored-By: Claude Opus 4.8 (1M context) <noreply@anthropic.com>
EOF
)"
```

---

### Task 5: WinForms — `SettingsForm` NumericUpDown für N

**Files:**
- Modify: `src/CS2ChatTranslator/UI/SettingsForm.cs`

**Interfaces:**
- Consumes/Produces: `AppConfig.BackfillMessageCount` (lesen aus `current`, schreiben in `Result`).

Kein automatisierter Test (UI). Verifikation = `dotnet build`.

- [ ] **Step 1: Feld + Result-Kopie ergänzen**

a) Nach `private readonly Button _cancelBtn = new();` (Zeile 31) einfügen:

```csharp
    private readonly NumericUpDown _backfillBox = new();
```

b) Im Konstruktor die `Result`-Initialisierung (Zeilen 37–41) ersetzen durch:

```csharp
        Result = new AppConfig
        {
            TargetLanguage = current.TargetLanguage,
            ConsoleLogPath = current.ConsoleLogPath,
            BackfillMessageCount = current.BackfillMessageCount
        };
```

c) `ClientSize` (Zeile 48) ersetzen:

```csharp
        ClientSize = new Size(520, 210);
```

- [ ] **Step 2: `BuildUi` um die Backfill-Zeile erweitern**

In `BuildUi` den Block ab dem `hint`-Label bis zum Ende der Methode (Zeilen 92–113) ersetzen durch:

```csharp
        var backfillLabel = new Label
        {
            Text = "Verlauf beim Start:",
            Location = new Point(16, 96),
            AutoSize = true
        };
        Controls.Add(backfillLabel);

        _backfillBox.Minimum = 0;
        _backfillBox.Maximum = 200;
        _backfillBox.Location = new Point(140, 92);
        _backfillBox.Size = new Size(80, 24);
        _backfillBox.Value = Math.Clamp(current.BackfillMessageCount, 0, 200);
        Controls.Add(_backfillBox);

        var backfillHint = new Label
        {
            Text = "Nachrichten (0 = aus)",
            Location = new Point(230, 96),
            AutoSize = true,
            ForeColor = SystemColors.GrayText
        };
        Controls.Add(backfillHint);

        var hint = new Label
        {
            Text = "CS2 mit Startparameter -condebug starten, damit die Datei erzeugt wird.",
            Location = new Point(16, 128),
            AutoSize = true,
            ForeColor = SystemColors.GrayText
        };
        Controls.Add(hint);

        _okBtn.Text = "OK";
        _okBtn.Location = new Point(330, 165);
        _okBtn.Size = new Size(80, 28);
        _okBtn.Click += OnOk;
        Controls.Add(_okBtn);
        AcceptButton = _okBtn;

        _cancelBtn.Text = "Abbrechen";
        _cancelBtn.Location = new Point(420, 165);
        _cancelBtn.Size = new Size(80, 28);
        _cancelBtn.DialogResult = DialogResult.Cancel;
        Controls.Add(_cancelBtn);
        CancelButton = _cancelBtn;
    }
```

- [ ] **Step 3: `OnOk` das Feld übernehmen lassen**

In `OnOk` die `Result`-Zuweisung (Zeilen 166–170) ersetzen durch:

```csharp
        Result = new AppConfig
        {
            TargetLanguage = Languages[_langBox.SelectedIndex].Code,
            ConsoleLogPath = path,
            BackfillMessageCount = (int)_backfillBox.Value
        };
```

- [ ] **Step 4: Build prüfen**

Run: `dotnet build src/CS2ChatTranslator/CS2ChatTranslator.csproj`
Expected: Build erfolgreich, 0 Errors.

- [ ] **Step 5: Commit**

```bash
git add src/CS2ChatTranslator/UI/SettingsForm.cs
git commit -m "$(cat <<'EOF'
Add backfill count field to WinForms settings dialog

Co-Authored-By: Claude Opus 4.8 (1M context) <noreply@anthropic.com>
EOF
)"
```

---

### Task 6: Avalonia — Backfill-Flow in `MainWindow`

**Files:**
- Modify: `src/CS2ChatTranslator.Avalonia/Views/MainWindow.axaml.cs`

**Interfaces:**
- Consumes: `ChatLogBackfill.Read(path, count)`, `new ConsoleLogTailer(path, startOffset:)`, `_config.BackfillMessageCount`, `Styled(...)`, `RunLength(...)`, `BrushHint`.

Kein automatisierter Test (UI). Verifikation = `dotnet build`.

- [ ] **Step 1: Separator-Felder hinzufügen**

In `src/CS2ChatTranslator.Avalonia/Views/MainWindow.axaml.cs` nach `private bool _replyOnboardingShown;` (Zeile 54) einfügen:

```csharp
    private List<Inline>? _separatorInlines;
    private int _separatorCharStart = -1;
    private int _separatorCharEnd = -1;
```

- [ ] **Step 2: `StartTailer` durch Backfill-fähige Version ersetzen**

`StartTailer` (Zeilen 140–159) komplett ersetzen durch:

```csharp
    private async void StartTailer()
    {
        if (string.IsNullOrWhiteSpace(_config.ConsoleLogPath) ||
            !File.Exists(_config.ConsoleLogPath))
        {
            return;
        }

        var path = _config.ConsoleLogPath;
        var count = _config.BackfillMessageCount;
        long startOffset = -1;

        if (count > 0)
        {
            try
            {
                var (messages, endOffset) = await Task.Run(() => ChatLogBackfill.Read(path, count));
                if (messages.Count > 0)
                {
                    await BackfillMessagesAsync(messages);
                    AppendSeparator();
                    startOffset = endOffset;
                }
            }
            catch
            {
                startOffset = -1;
            }
        }

        try
        {
            _tailer = startOffset >= 0
                ? new ConsoleLogTailer(path, startOffset: startOffset)
                : new ConsoleLogTailer(path, startFromBeginning: false);
            _tailer.LineRead += OnLineRead;
            _tailer.ErrorOccurred += OnTailerError;
            _tailer.Start();
        }
        catch (Exception ex)
        {
            ShowDialog("Fehler", $"Kann console.log nicht öffnen:\n{ex.Message}");
        }
    }

    private async Task BackfillMessagesAsync(IReadOnlyList<ChatMessage> messages)
    {
        foreach (var m in messages)
        {
            _chatFound++;
            _messages.Add(m);
            AppendMessage(m);
        }

        foreach (var m in messages)
        {
            try
            {
                var result = await _translator.TranslateAsync(m.Original, _config.TargetLanguage);
                m.SourceLanguage = result.SourceLanguage;
                m.Translation = result.Text;
                m.TranslationFailed = result.Failed;
                if (!result.Failed) _translated++;
            }
            catch
            {
                m.Translation = m.Original;
                m.TranslationFailed = true;
            }
            UpdateMessageTranslation(m);
        }
    }

    private void AppendSeparator()
    {
        var inlines = _chatBox.Inlines;
        if (inlines is null) return;

        var run = Styled("──────────  Neue Nachrichten  ──────────\n", BrushHint, italic: true);
        inlines.Add(run);

        _separatorInlines = new List<Inline> { run };
        _separatorCharStart = _totalChars;
        _separatorCharEnd = _totalChars + RunLength(run);
        _totalChars = _separatorCharEnd;

        Dispatcher.UIThread.Post(() => _chatScroller.ScrollToEnd(), DispatcherPriority.Background);
    }
```

- [ ] **Step 3: `TrimOldest` separator-aware machen**

`TrimOldest` (Zeilen 306 bis zur schließenden Klammer der Methode) komplett ersetzen durch:

```csharp
    private void TrimOldest(int count)
    {
        if (count <= 0) return;
        var inlines = _chatBox.Inlines;
        if (inlines is null) return;

        var toRemove = _messages.Take(count).ToList();
        _messages.RemoveRange(0, count);
        var cutoff = 0;
        foreach (var m in toRemove)
        {
            if (!_inlines.TryGetValue(m.Id, out var entry)) continue;
            cutoff = Math.Max(cutoff, entry.CharEnd);
            foreach (var inline in entry.All) inlines.Remove(inline);
            _inlines.Remove(m.Id);
        }

        // Trenner mitentfernen, sobald keine Verlauf-Nachricht mehr davor steht.
        if (_separatorInlines is not null && cutoff >= _separatorCharStart)
        {
            cutoff = Math.Max(cutoff, _separatorCharEnd);
            foreach (var inline in _separatorInlines) inlines.Remove(inline);
            _separatorInlines = null;
            _separatorCharStart = -1;
            _separatorCharEnd = -1;
        }

        if (cutoff > 0)
        {
            foreach (var e in _inlines.Values)
            {
                e.CharStart -= cutoff;
                e.CharEnd -= cutoff;
            }
            if (_separatorInlines is not null)
            {
                _separatorCharStart -= cutoff;
                _separatorCharEnd -= cutoff;
            }
            _totalChars -= cutoff;
        }
    }
```

Hinweis: Falls die bestehende `TrimOldest` nach dem `if (cutoff > 0)`-Block noch einen Scroll-/Abschluss-Code hat, diesen erhalten — der obige Ersatz endet mit der Methoden-Klammer. Vor dem Ersetzen die genaue Methodenspanne in der Datei verifizieren (ab `private void TrimOldest(int count)` bis zur passenden schließenden `}`).

- [ ] **Step 4: Build prüfen**

Run: `dotnet build src/CS2ChatTranslator.Avalonia/CS2ChatTranslator.Avalonia.csproj`
Expected: Build erfolgreich, 0 Errors (NU1903-Warnung zu Tmds.DBus ist erwartet, kein Fehler).

- [ ] **Step 5: Manueller Check (kurz)**

Falls möglich: `dotnet run --project src/CS2ChatTranslator.Avalonia`. Gleiche Erwartung wie WinForms (Verlauf oben, Trenner, dann live). Sonst „nicht ausführbar" notieren, Build-Erfolg genügt.

- [ ] **Step 6: Commit**

```bash
git add src/CS2ChatTranslator.Avalonia/Views/MainWindow.axaml.cs
git commit -m "$(cat <<'EOF'
Wire startup chat backfill into Avalonia MainWindow

Co-Authored-By: Claude Opus 4.8 (1M context) <noreply@anthropic.com>
EOF
)"
```

---

### Task 7: Avalonia — `SettingsWindow` NumericUpDown für N

**Files:**
- Modify: `src/CS2ChatTranslator.Avalonia/Views/SettingsWindow.axaml`
- Modify: `src/CS2ChatTranslator.Avalonia/Views/SettingsWindow.axaml.cs`

**Interfaces:**
- Consumes/Produces: `AppConfig.BackfillMessageCount`.

Kein automatisierter Test (UI). Verifikation = `dotnet build`.

- [ ] **Step 1: Backfill-Zeile ins .axaml einfügen**

`src/CS2ChatTranslator.Avalonia/Views/SettingsWindow.axaml` komplett ersetzen durch:

```xml
<Window xmlns="https://github.com/avaloniaui"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        x:Class="CS2ChatTranslator.Views.SettingsWindow"
        Title="Einstellungen"
        Width="540" Height="260"
        CanResize="False"
        WindowStartupLocation="CenterOwner">
  <Grid Margin="16" RowDefinitions="Auto,Auto,Auto,Auto,*,Auto" ColumnDefinitions="120,*,Auto">
    <TextBlock Grid.Row="0" Grid.Column="0"
               Text="Zielsprache:" VerticalAlignment="Center" Margin="0,0,0,12" />
    <ComboBox Grid.Row="0" Grid.Column="1" Grid.ColumnSpan="2"
              Name="LangBox" HorizontalAlignment="Stretch" Margin="0,0,0,12" />

    <TextBlock Grid.Row="1" Grid.Column="0"
               Text="console.log:" VerticalAlignment="Center" Margin="0,0,0,12" />
    <TextBox Grid.Row="1" Grid.Column="1"
             Name="PathBox" IsReadOnly="True" Margin="0,0,8,12" />
    <Button Grid.Row="1" Grid.Column="2"
            Name="BrowseBtn" Content="Durchsuchen…" Margin="0,0,0,12" />

    <TextBlock Grid.Row="2" Grid.Column="0"
               Text="Verlauf beim Start:" VerticalAlignment="Center" Margin="0,0,0,12" />
    <StackPanel Grid.Row="2" Grid.Column="1" Grid.ColumnSpan="2"
                Orientation="Horizontal" Spacing="8" Margin="0,0,0,12">
      <NumericUpDown Name="BackfillBox" Minimum="0" Maximum="200" Increment="1"
                     FormatString="0" Width="120" />
      <TextBlock Text="Nachrichten (0 = aus)" Foreground="#888" VerticalAlignment="Center" />
    </StackPanel>

    <TextBlock Grid.Row="3" Grid.Column="0" Grid.ColumnSpan="3"
               Text="CS2 mit Startparameter -condebug starten, damit die Datei erzeugt wird."
               Foreground="#888" TextWrapping="Wrap" Margin="0,0,0,12" />

    <StackPanel Grid.Row="5" Grid.Column="0" Grid.ColumnSpan="3"
                Orientation="Horizontal" HorizontalAlignment="Right" Spacing="8">
      <Button Name="OkBtn" Content="OK" IsDefault="True" MinWidth="80" />
      <Button Name="CancelBtn" Content="Abbrechen" IsCancel="True" MinWidth="80" />
    </StackPanel>
  </Grid>
</Window>
```

- [ ] **Step 2: Code-Behind: Feld + FindControl + Vorbelegung**

a) In `SettingsWindow.axaml.cs` nach `private Button _cancelBtn = null!;` (Zeile 35) einfügen:

```csharp
    private NumericUpDown _backfillBox = null!;
```

b) Nach `_cancelBtn = this.FindControl<Button>("CancelBtn")!;` (Zeile 47) einfügen:

```csharp
        _backfillBox = this.FindControl<NumericUpDown>("BackfillBox")!;
```

c) Nach `_pathBox.Text = current.ConsoleLogPath;` (Zeile 58) einfügen:

```csharp
        _backfillBox.Value = Math.Clamp(current.BackfillMessageCount, 0, 200);
```

- [ ] **Step 3: `OnOk` das Feld übernehmen lassen**

In `OnOk` die `result`-Zuweisung (Zeilen 123–127) ersetzen durch:

```csharp
        var result = new AppConfig
        {
            TargetLanguage = Languages[_langBox.SelectedIndex].Code,
            ConsoleLogPath = path,
            BackfillMessageCount = (int)(_backfillBox.Value ?? 30m)
        };
```

- [ ] **Step 4: Build prüfen**

Run: `dotnet build src/CS2ChatTranslator.Avalonia/CS2ChatTranslator.Avalonia.csproj`
Expected: Build erfolgreich, 0 Errors.

- [ ] **Step 5: Commit**

```bash
git add src/CS2ChatTranslator.Avalonia/Views/SettingsWindow.axaml src/CS2ChatTranslator.Avalonia/Views/SettingsWindow.axaml.cs
git commit -m "$(cat <<'EOF'
Add backfill count field to Avalonia settings dialog

Co-Authored-By: Claude Opus 4.8 (1M context) <noreply@anthropic.com>
EOF
)"
```

---

### Task 8: Dokumentation in `CLAUDE.md`

**Files:**
- Modify: `CLAUDE.md`

Keine Tests. Verifikation = Sichtprüfung.

- [ ] **Step 1: Pipeline-Diagramm ergänzen**

In `CLAUDE.md` im Abschnitt „Architecture" das Pipeline-Diagramm

```
console.log  →  ConsoleLogTailer  →  ChatLineParser  →  TranslationService  →  MainForm / MainWindow
```

ersetzen durch:

```
console.log  →  ChatLogBackfill (Start, einmalig)  ┐
console.log  →  ConsoleLogTailer (live)  ──────────┴→  ChatLineParser  →  TranslationService  →  MainForm / MainWindow
```

- [ ] **Step 2: Service-Beschreibung für `ChatLogBackfill` einfügen**

Direkt vor dem `**Services/TranslationService.cs**`-Bulletpoint einfügen:

```markdown
- **`Services/ChatLogBackfill.cs`** — `Read(path, maxCount)` liest beim Start einmalig den bestehenden `console.log` zeilenweise, parst über `ChatLineParser`, und gibt die **letzten `maxCount`** echten Chat-Nachrichten plus den gelesenen Byte-Offset (`EndOffset`) zurück. Zweck: Fremdsprachen-Nachrichten, die *vor* dem Programmstart geschrieben wurden, werden nachträglich übersetzt. `maxCount <= 0` → leer (+ Dateilänge); Datei fehlt/unlesbar → leer (+ 0). Der `EndOffset` wird an `ConsoleLogTailer(startOffset:)` weitergereicht, damit der Live-Tailer nahtlos genau dort fortsetzt — **keine Lücke, keine Doppelung**. Die Burst-Sorge aus dem `startFromBeginning`-Hinweis bleibt gewahrt, weil nur die letzten N (Config `BackfillMessageCount`, Default 30, Bereich 0–200, `0` = aus) übersetzt werden und die UI sie **seriell** durch die Übersetzung schickt.
```

- [ ] **Step 3: `ConsoleLogTailer`-Bulletpoint um `startOffset` ergänzen**

Im `**Services/ConsoleLogTailer.cs**`-Bulletpoint am Ende ergänzen:

```markdown
 Der optionale `startOffset`-Parameter (Default `-1`) lässt den Tailer an einem bestimmten Byte-Offset starten (auf Dateilänge geklemmt) statt am Ende — so setzt der Live-Tailer dort fort, wo `ChatLogBackfill` aufgehört hat.
```

- [ ] **Step 4: UI-Abschnitte um Backfill/Trenner ergänzen**

Im WinForms-Abschnitt (`UI/MainForm.cs`) und im Avalonia-Abschnitt (`Views/MainWindow.axaml[.cs]`) je einen Satz ergänzen:

```markdown
 Beim Start lädt `StartTailer` zuerst via `ChatLogBackfill` die letzten N Nachrichten (Hintergrund-Lesen, serielle Übersetzung), rendert einen nicht-übersetzten **Trenner** („────── Neue Nachrichten ──────") und startet den Tailer dann ab dem Backfill-Offset. Der Trenner ist keine `ChatMessage`; `TrimOldest` entfernt ihn, sobald die letzte Verlauf-Nachricht über ihm wegfällt (Separator-Index-Buchhaltung in `TrimOldest`).
```

- [ ] **Step 5: Commit**

```bash
git add CLAUDE.md
git commit -m "$(cat <<'EOF'
Document startup chat backfill in CLAUDE.md

Co-Authored-By: Claude Opus 4.8 (1M context) <noreply@anthropic.com>
EOF
)"
```

---

## Final Verification

- [ ] **Gesamte Test-Suite:** `dotnet test` → alle grün.
- [ ] **Beide UIs bauen:** `dotnet build` (ganze Solution) → 0 Errors.
- [ ] **Manueller Smoke-Test** (falls `console.log` mit Chat verfügbar): Verlauf oben, Trenner, Live-Nachrichten darunter; in den Einstellungen N auf 0 setzen → kein Verlauf, kein Trenner; N auf z. B. 5 → genau 5 Verlauf-Nachrichten.
