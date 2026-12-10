using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Tests;

[assembly: AvaloniaTestApplication(typeof(TestApp))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace NexusSSH.Linux.Tests;

/// <summary>Startet die App der Oberfläche ohne Bildschirm (Avalonia.Headless).</summary>
public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

internal sealed class ImmediateDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

// Für das Fenster: sofort, wenn es schon der Thread der Oberfläche ist; von einem anderen (ein Löschvorgang auf diesem Rechner meldet
// sich von dort) in die Warteschlange der Oberfläche – die Tests arbeiten sie mit Run ab.
internal sealed class WindowDispatcher : IUiDispatcher
{
    public void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            // Ein Zeitgeber eines Tests (die Transferanzeige schließt einen Vorgang ein paar Sekunden später ab) kann nach dessen Ende
            // feuern, wenn die Sitzung von Avalonia headless schon vorbei ist: Unter Windows wirft Post dann aus dem Threadpool und
            // risse den ganzen Testprozess mit. Was dann noch käme, gilt keinem Test mehr. In der App lebt der Dispatcher mit ihr.
            try
            {
                Dispatcher.UIThread.Post(action);
            }
            catch (NullReferenceException)
            {
            }
        }
    }
}

/// <summary>Ein Editor, der nichts startet: merkt sich, was geöffnet und verglichen werden sollte.</summary>
internal sealed class FakeEditor : IEditorHost
{
    public List<string> Launched { get; } = [];

    public List<(string Left, string Right)> Compared { get; } = [];

    public bool Launch(string localPath)
    {
        Launched.Add(localPath);
        return true;
    }

    public IDisposable Watch(string localPath, Action saved) => new Nothing();

    public CompareOutcome Compare(string left, string right)
    {
        Compared.Add((left, right));
        return CompareOutcome.Started;
    }

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

/// <summary>Rückfragen beantwortet in diesen Tests niemand.</summary>
internal sealed class NoPrompts : IUserPrompts
{
    public Task<bool> ConfirmHostKeyAsync(ConnectionPrompt.HostKey prompt, CancellationToken cancellation) => Task.FromResult(false);

    public Task<SecretAnswer?> AskSecretAsync(ConnectionPrompt.Secret prompt, CancellationToken cancellation) => Task.FromResult<SecretAnswer?>(null);

    /// <summary>Was die Shell fragte, obwohl sie hier nichts zu fragen hat.</summary>
    public List<string> Asked { get; } = [];

    public Task<bool> ConfirmAsync(string title, string text, string confirm)
    {
        Asked.Add(text);
        return Task.FromResult(false);
    }
}

internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("nexusssh-linux-test-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Ein Hauptfenster über Beispieldaten.</summary>
internal sealed class TestWindow : IDisposable
{
    /// <param name="updates">Wo nach einer neueren Version gefragt wird; ohne Angabe nirgends.</param>
    public TestWindow(AppSettings? settings = null, AppLanguage language = AppLanguage.English, IUpdateService? updates = null)
    {
        L.Init(language, SystemKind.Linux);
        // Die Snippets neben dem Terminal nur, wo ein Test sie will: Sonst stünden sie in jeder Reihe von F6 und nähmen dem Terminal Platz.
        Settings = settings ?? new AppSettings { ShowSnippets = false };
        Log = new AppLog(Path.Combine(Folder.Path, "logs", "app.log"));
        // Wie AppStart sie einstellt.
        // Die Shell der Linux-Fassung meint immer Linux, gleich auf welchem Rechner die Tests laufen.
        // Mit einem Editor, der nichts startet, und den Arbeitsordnern im Ordner des Tests – wie AppStart, nur ohne Programme.
        Shell = new ShellViewModel(Backend, new WindowDispatcher(), Settings, Prompts, Editor, Path.Combine(Folder.Path, "edit"), Path.Combine(Folder.Path, "drops"), updates: updates, system: SystemKind.Linux) { DataRoot = Folder.Path };
        // In den Beispieldaten laufen Transfers; nach denen fragte jedes Schließen.
        foreach (var transfer in Shell.Transfers.Items.Where(item => item.CanCancel).ToList())
        {
            Shell.Transfers.Cancel(transfer);
        }

        Dialogs = new DialogService(Front, Time);
        Window = new MainWindow(Shell, Notices, Log, Dialogs)
        {
            Confirm = (title, text, confirm) => Answer(title, text, confirm),

            // Kein Browser, gleich was auf diesem Rechner installiert ist.
            CreateTerminal = () => new TerminalHost(Shell, Log, null, _ => null),
        };

        // Ebenso in den eigenen Fenstern der Terminals.
        Window.Windows.CreateHost = session => new TerminalHost(Shell, Log, session, _ => null);
    }

    /// <summary>Die Beispieldaten unter der Shell; die Tests lassen dort etwas scheitern.</summary>
    public MockBackend Backend { get; } = new();

    public NoPrompts Prompts { get; } = new();

    /// <summary>Der Editor und das Vergleichsprogramm: merken sich nur, was sie öffnen sollten.</summary>
    public FakeEditor Editor { get; } = new();

    public FakeFront Front { get; } = new();

    public Clock Time { get; } = new();

    /// <summary>Die Dialoge des Fensters; die Shell fragt hier niemanden (<see cref="Prompts"/>).</summary>
    public DialogService Dialogs { get; }

    public TempFolder Folder { get; } = new();

    public AppLog Log { get; }

    public AppSettings Settings { get; }

    public ShellViewModel Shell { get; }

    public Notices Notices { get; } = new();

    public MainWindow Window { get; }

    /// <summary>Was die Frage beim Schließen zur Antwort bekommt; von Haus aus eine, die den Test scheitern lässt.</summary>
    public Func<string, string, string, Task<bool>> Answer { get; set; } = (_, text, _) => throw new InvalidOperationException("asked: " + text);

    /// <summary>Zeigt das Fenster und zeichnet es einmal – davor trifft die Maus nichts.</summary>
    public void Show()
    {
        Window.Show();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    public SessionViewModel Connect()
    {
        var session = Shell.OpenSession(Shell.Profiles.First(profile => !profile.IsLocal));
        Shell.ActiveSession = session;
        session.Resize(80, 24);
        session.Start();
        return session;
    }

    public void Dispose()
    {
        // Was der Test offen ließ, geht ohne Frage zu.
        Shell.ConfirmClose = false;
        Window.Close();
        Shell.Dispose();
        Folder.Dispose();
        L.Init(AppLanguage.English, SystemKind.Linux);
    }
}
