using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Der Thread der Oberfläche in einem Test: Was jemand einreiht – Fortsetzungen nach <c>await</c>, die Pumpe –, läuft
/// erst mit <see cref="Run"/>, in seiner Reihenfolge, auf dem Thread des Tests. So ist nichts vom Zufall abhängig.
/// </summary>
internal sealed class TestUiThread : SynchronizationContext, IDisposable
{
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly SynchronizationContext? _before = Current;

    public TestUiThread() => SetSynchronizationContext(this);

    public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue(() => d(state));

    public override SynchronizationContext CreateCopy() => this;

    public void Enqueue(Action action) => _queue.Enqueue(action);

    public bool HasWork => !_queue.IsEmpty;

    public void Run()
    {
        while (_queue.TryDequeue(out var action))
        {
            action();
        }
    }

    public void Dispose() => SetSynchronizationContext(_before);
}

/// <summary>
/// Eine Seite und eine Oberfläche, die nur aufschreiben, was <see cref="TerminalHostCore"/> von ihnen will – beides in
/// dieselbe Liste, so steht auch die Reihenfolge fest. Antworten gibt der Test vor.
/// </summary>
internal sealed class RecordedTerminalHost(TestUiThread ui, Func<string, string> nameOf) : ITerminalPage, ITerminalHostUi
{
    /// <summary>Was geschah, in der Reihenfolge; eine Kennung erscheint als Name der Sitzung.</summary>
    public List<string> Log { get; } = [];

    /// <summary>Die Nachrichten an die Seite, wie sie hinausgingen.</summary>
    public List<string> Posted { get; } = [];

    public bool IsOpen { get; private set; } = true;

    /// <summary>Beim nächsten <see cref="Post"/> ist die Seite fort.</summary>
    public bool Dies { get; set; }

    /// <summary>Wie oft der Wirt der Seite etwas schicken wollte – auch, wenn sie schon fort war.</summary>
    public int Attempts { get; private set; }

    public List<(TimeSpan Delay, Action Action)> Timers { get; } = [];

    public string? Clipboard { get; set; }

    public Exception? ClipboardFails { get; set; }

    public bool ClipboardBusy { get; set; }

    public List<(string Text, byte[]? Html, string? Rtf)> Written { get; } = [];

    /// <summary>Die offenen Rückfragen; beantwortet werden sie vom Test.</summary>
    public Queue<TaskCompletionSource<bool>> Questions { get; } = new();

    /// <summary>Der offene Speichern-Dialog.</summary>
    public TaskCompletionSource<string?> SaveTo { get; private set; } = new();

    public string? SuggestedName { get; private set; }

    public string? Result { get; set; }

    public List<Exception> Errors { get; } = [];

    /// <summary>Die Seite meldet sich wieder (neu geladen).</summary>
    public void Revive() => (IsOpen, Dies) = (true, false);

    public void Post(string json)
    {
        Attempts++;
        if (Dies)
        {
            IsOpen = false;
            return;
        }

        Posted.Add(json);
        Log.Add(Show(json));
    }

    public Task<string?> RunAsync(string script)
    {
        Log.Add($"run {script}");
        return Task.FromResult(Result);
    }

    public void Enqueue(Action action) => ui.Enqueue(action);

    public void After(TimeSpan delay, Action action)
    {
        Log.Add(string.Create(CultureInfo.InvariantCulture, $"timer {delay.TotalMilliseconds}"));
        Timers.Add((delay, action));
    }

    /// <summary>Wie oft der Fokus verlangt und wie oft er nur angeboten wurde.</summary>
    public int Asked { get; set; }

    public int Offered { get; set; }

    public bool HoldsFocus { get; set; } = true;

    public void FocusPage()
    {
        Asked++;
        Log.Add("focus");
    }

    public void OfferFocus()
    {
        Offered++;
        Log.Add("focus");
    }

    public void ShowBackground(string color, bool around) => Log.Add(around ? $"background {color} around" : $"background {color}");

    public Task<string?> ReadClipboardAsync()
    {
        Log.Add("clipboard read");
        return ClipboardFails is { } failure ? Task.FromException<string?>(failure) : Task.FromResult(Clipboard);
    }

    public string? Selection { get; set; }

    public Task<string?> ReadSelectionAsync()
    {
        Log.Add("selection read");
        return ClipboardFails is { } failure ? Task.FromException<string?>(failure) : Task.FromResult(Selection);
    }

    /// <summary>Gesetzt, antwortet die Zwischenablage erst, wenn der Test es will.</summary>
    public TaskCompletionSource<bool>? Writing { get; set; }

    public Exception? WriteFails { get; set; }

    public Task<bool> WriteClipboardAsync(string text, byte[]? html, string? rtf)
    {
        if (WriteFails is { } failure)
        {
            return Task.FromException<bool>(failure);
        }

        if (ClipboardBusy)
        {
            return Task.FromResult(false);
        }

        Written.Add((text, html, rtf));
        return Writing?.Task ?? Task.FromResult(true);
    }

    public Task<bool> ConfirmPasteAsync(string title, string text, string confirm)
    {
        Log.Add($"ask {title} | {text} | {confirm}");
        var question = new TaskCompletionSource<bool>();
        Questions.Enqueue(question);
        return question.Task;
    }

    public Task<string?> PickSaveFileAsync(string name, string kind, IReadOnlyList<string> extensions)
    {
        Log.Add($"save {kind} {string.Join(' ', extensions)}");
        SuggestedName = name;
        SaveTo = new TaskCompletionSource<string?>();
        return SaveTo.Task;
    }

    public void OpenLink(Uri link) => Log.Add($"link {link.AbsoluteUri}");

    public void LogError(Exception exception) => Errors.Add(exception);

    /// <summary>Was seit dem letzten Mal geschah.</summary>
    public List<string> Take()
    {
        List<string> taken = [.. Log];
        Log.Clear();
        return taken;
    }

    /// <summary>Was die Seite auf eine Bitte um den Inhalt eines Terminals antwortet; die Nummer gibt sie zurück, wie sie kam.</summary>
    public static string Answer(string asked, string content)
    {
        var message = JsonDocument.Parse(asked).RootElement;
        var number = message.TryGetProperty("number", out var value) ? $",\"number\":{value.GetRawText()}" : string.Empty;
        return $"{{\"type\":\"snapshot\",\"id\":{message.GetProperty("id").GetRawText()},\"data\":\"{JsonEncodedText.Encode(content)}\"{number}}}";
    }

    /// <summary>Die Antwort auf die letzte Bitte um den Inhalt des Terminals dieser Sitzung.</summary>
    public string AnswerTo(string id, string content)
        => Answer(Posted.Last(json => json.Contains("\"type\":\"snapshot\"", StringComparison.Ordinal) && json.Contains($"\"id\":\"{id}\"", StringComparison.Ordinal)), content);

    // Eine Nachricht in einer Zeile: Art, Sitzung und was daran zählt.
    private string Show(string json)
    {
        var message = JsonDocument.Parse(json).RootElement;
        string? Text(string name) => message.TryGetProperty(name, out var value) ? value.ToString() : null;
        string With(string name, string shown) => Text(name) is null ? string.Empty : shown;
        var type = Text("type")!;
        var id = Text("id") is { } known ? nameOf(known) : null;
        switch (type)
        {
            case "options":
                return type;
            case "write":
                return $"write {id} {Encoding.UTF8.GetString(Convert.FromBase64String(Text("data")!))}";
            case "layout":
                var tree = message.TryGetProperty("tree", out var root) ? Tree(root) : "-";
                var zoomed = Text("zoom") is { } zoom ? $" zoom {nameOf(zoom)}" : string.Empty;
                return $"layout {tree} active {id ?? "-"}{zoomed}{With("fixed", " fixed")}";
            case "open":
                return $"open {id}{(Text("mark") is { } mark ? $" {mark}" : string.Empty)}{With("theme", " themed")}";
            case "theme":
                return $"theme {id}{With("theme", " themed")}";
            case "label":
                return $"label {id} {Text("data")} {Text("state")}{(Text("hint") is null ? " no-close" : string.Empty)}";
            case "names":
                return $"names {id} {message.GetProperty("names").GetArrayLength()}";
            case "commands":
                return $"commands {id} {message.GetProperty("words").GetArrayLength()}";
            case "paste":
                return $"paste {id} {Text("data")}{With("confirmed", " confirmed")}";
            case "find":
                return $"find {id} {Text("data")} {Text("matchCase")} {Text("backwards")} {Text("incremental")}";
            case "grep":
                return $"grep {Text("data")} {Text("matchCase")}";
            case "reveal":
                return $"reveal {id} {Text("row")} {Text("data")} {Text("matchCase")}";
            case "backdrop":
                return $"backdrop {Text("data")} {Text("dim")}";
            case "copy":
            case "jump":
                return $"{type} {id} {Text("data")}";
            default:
                return $"{type} {id}";
        }
    }

    private string Tree(JsonElement node)
        => node.TryGetProperty("id", out var id)
            ? nameOf(id.GetString()!)
            : $"[{string.Join(node.GetProperty("dir").GetString() == "row" ? '-' : '/', node.GetProperty("items").EnumerateArray().Select(Tree))}]";
}

/// <summary>
/// Eine Shell, deren Verbindungen der Test führt, und Wirte, die ihre Terminals zeigen. Die Sitzungen heißen
/// <c>a</c>, <c>b</c>, <c>c</c> … in der Reihenfolge, in der sie entstanden.
/// </summary>
internal sealed class TerminalStage : IDisposable
{
    private readonly List<string> _ids = [];

    /// <param name="profile">Ändert ein Profil, bevor es Sitzungen davon gibt.</param>
    public TerminalStage(int tabs = 1, AppSettings? settings = null, Func<int, ServerProfile, ServerProfile>? profile = null, SystemKind system = SystemKind.Windows)
    {
        System = system;
        var profiles = Enumerable.Range(0, 4)
            .Select(index => new ServerProfile($"p{index}", $"server{index}", $"host{index}.example", 22, "anna", string.Empty, []))
            .Select((item, index) => profile?.Invoke(index, item) ?? item)
            .ToArray();
        Backend = new ScriptedBackend(profiles);
        L.Init(AppLanguage.English);
        Shell = new ShellViewModel(Backend, new ImmediateDispatcher(), settings ?? new AppSettings(), new FakePrompts());
        Shell.Sessions.CollectionChanged += (_, change) =>
        {
            foreach (SessionViewModel session in change.NewItems ?? Array.Empty<SessionViewModel>())
            {
                Tabs.Add(session);
                _ids.Add(session.Id);
            }
        };
        for (var index = 0; index < tabs; index++)
        {
            Open();
        }

        // Dass die Sitzungen geöffnet wurden, steht im Protokoll – die Tests wollen sehen, was danach kommt.
        Shell.Output.Clear();
    }

    public TestUiThread Ui { get; } = new();

    public SystemKind System { get; }

    public ScriptedBackend Backend { get; }

    public ShellViewModel Shell { get; }

    public List<SessionViewModel> Tabs { get; } = [];

    /// <summary>Was an Meldungen im Protokoll der App steht.</summary>
    public List<string> Messages => [.. Shell.Output.Select(entry => entry.Severity == LogSeverity.Info ? entry.Text : $"{entry.Severity}: {entry.Text}")];

    public SessionViewModel Open() => Shell.OpenSession(Backend.GetProfiles()[Tabs.Count % Backend.GetProfiles().Count]);

    /// <summary>Die Verbindung der Sitzung, wie sie beim Öffnen entstand.</summary>
    public ScriptedConnection Connection(int tab) => Backend.Connections[tab];

    /// <summary>Startet die Sitzung und lässt sie verbunden sein.</summary>
    public void Connect(int tab)
    {
        Tabs[tab].Start();
        Connection(tab).Set(new ConnectionStatus(ConnectionState.Connected));
    }

    public string NameOf(string id) => _ids.IndexOf(id) is >= 0 and var index ? ((char)('a' + index)).ToString() : "?";

    public (TerminalHostCore Core, RecordedTerminalHost Page) Host(SessionViewModel? only = null)
    {
        var page = new RecordedTerminalHost(Ui, NameOf);
        return (new TerminalHostCore(Shell, page, page, only, System), page);
    }

    /// <summary>Ein Wirt, dessen Seite steht; was beim Aufbau geschah, ist schon abgehakt.</summary>
    public (TerminalHostCore Core, RecordedTerminalHost Page) ReadyHost(SessionViewModel? only = null)
    {
        var (core, page) = Host(only);
        core.Receive(Ready);
        Ui.Run();
        page.Take();
        return (core, page);
    }

    /// <summary>Ein Wirt, dessen Seite steht; was beim Aufbau geschah, ist noch zu sehen.</summary>
    public (TerminalHostCore Core, RecordedTerminalHost Page) ReadyHostWithOutput(SessionViewModel? only = null)
    {
        var (core, page) = Host(only);
        core.Receive(Ready);
        Ui.Run();
        return (core, page);
    }

    public const string Ready = """{"type":"ready"}""";

    /// <summary>Eine Nachricht der Seite über eine Sitzung; weitere Felder als JSON (<c>,"data":"x"</c>).</summary>
    public string Message(string type, int tab, string more = "") => $$"""{"type":"{{type}}","id":"{{Tabs[tab].Id}}"{{more}}}""";

    public void Dispose() => Ui.Dispose();
}
