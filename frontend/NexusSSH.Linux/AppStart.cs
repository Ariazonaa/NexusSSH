using System.Diagnostics;
using System.Runtime.InteropServices;
using NexusSSH.Core;
using NexusSSH.Core.Backend;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mcp;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux;

/// <summary>Die Ordner und Dateien, mit denen die App läuft (<see cref="AppDataLocation"/>; die Tests nennen eigene).</summary>
/// <param name="Root">Der Datenordner.</param>
/// <param name="WorkRoot">Der Ordner für das, was zum Bearbeiten geholt wird.</param>
/// <param name="RuntimeFolder">Wo die Sperre des Datenordners liegt (<c>$XDG_RUNTIME_DIR</c>), wenn er nur dem Benutzer gehört.</param>
/// <param name="TempFolder">Sonst darunter in einem eigenen Ordner.</param>
internal sealed record AppPlaces(string Root, string WorkRoot, string? RuntimeFolder = null, string? TempFolder = null)
{
    public static AppPlaces Default => new(AppDataLocation.Root, AppDataLocation.EditRoot, Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), Path.GetTempPath());

    public string SettingsFile => Path.Combine(Root, "settings.json");

    public string TransfersFile => Path.Combine(Root, "transfers.json");

    public string LogFile => Path.Combine(Root, "logs", "app.log");

    public string TransferLogFile => Path.Combine(Root, "logs", "transfers.csv");
}

/// <summary>
/// Der Start in seiner Reihenfolge, und das Ende. Die Reihenfolge zählt: Erst gibt es den Datenordner (nur für den
/// Benutzer), dann alles, was hineinschreibt – auch das Protokoll. Und der Arbeitsordner ist geschlossen, bevor darin
/// aufgeräumt wird.
/// </summary>
internal sealed class AppStart
{
    private readonly AppPlaces _places;
    private readonly StartOptions _options;
    private readonly SettingsStore _store;
    private readonly Func<INexusBackend> _createBackend;
    private INexusBackend? _backend;
    private ShellViewModel? _shell;

    // Wo nach einer neueren Version gefragt wird, wie unter Windows: nur GitHub, ohne Anmeldung, mit kurzer Frist.
    private static readonly HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    // Was beim Start mit der Sperre nicht ging; gesagt wird es, sobald es die Shell gibt. Ohne Sperre lässt sich nicht feststellen, ob
    // schon eine App läuft; ohne Socket kann ein zweiter Start sein Ziel nicht abgeben.
    private bool _unguarded;
    private bool _deaf;

    public AppStart(AppPlaces places, StartOptions options, AppLog log, Func<INexusBackend>? createBackend = null)
    {
        (_places, _options, Log) = (places, options, log);
        _store = new SettingsStore(places.SettingsFile, keepUnreadable: true);
        Saver = new SettingsSaver(_store, Settings, Log.Write);
        _createBackend = createBackend ?? CreateBackend;
    }

    public AppLog Log { get; }

    public StartOptions Options => _options;

    /// <summary>
    /// Wo nach einer neueren Version gefragt wird; die Tests nennen eine eigene Quelle. Nur im echten Betrieb: nicht mit Beispieldaten und
    /// nicht im Selbsttest (kein Netz), wie unter Windows. Ein Update installiert die Linux-Fassung nicht selbst – der Hinweis führt zur
    /// Seite des Releases, und nur dann, wenn dort auch ein Linux-Paket liegt.
    /// </summary>
    internal Func<IUpdateService> CreateUpdates { get; init; } = () => ForLinux(new GitHubUpdateService(UpdateHttp, UpdateCheck.Repository));

    internal static IUpdateService ForLinux(IUpdateService inner, Architecture? architecture = null)
        => new PackagedUpdateService(inner, update => LinuxPackages.In(update, UpdateCheck.Repository, architecture ?? RuntimeInformation.ProcessArchitecture).Count > 0);

    public AppSettings Settings { get; private set; } = new();

    public Notices Notices { get; } = new();

    /// <summary>Das Ziel dieses Starts (Kommandozeile, <c>ssh://</c>-Link); geöffnet wird es, sobald das Fenster steht.</summary>
    public LaunchRequest? Launch { get; private set; }

    /// <summary>Über ihn reichen weitere Starts mit diesem Datenordner ihre Argumente herein.</summary>
    internal Interop.LaunchSocket? Socket { get; private set; }

    /// <summary>Eine andere App hat den Datenordner, antwortet aber nicht: Diese sagt es nur und endet.</summary>
    public bool AlreadyRunning { get; private set; }

    /// <summary>
    /// Das Zeichen, mit dem der Desktop diesen Start verfolgt (<see cref="Interop.StartupNotice"/>): Läuft schon eine App, geht es
    /// mit den Argumenten zu ihr; sonst endet die Startanzeige, sobald das Fenster steht.
    /// </summary>
    public string? StartupToken { get; init; }

    /// <summary>
    /// Je Datenordner eine App. <c>true</c>: Eine andere läuft schon und hat die Argumente dieses Starts angenommen – er endet
    /// hier, vor dem Kern und vor dem Aufräumen.
    /// </summary>
    public bool HandOver(IReadOnlyList<string> arguments)
    {
        // Mit Beispieldaten und im Selbsttest bleibt es außen vor, wie unter Windows: Sie zeigen etwas vor und öffnen kein Ziel.
        if (_options.Demo || _options.Unattended || !OperatingSystem.IsLinux())
        {
            return false;
        }

        Launch = LaunchRequest.FromArguments(arguments);
        var user = PosixFolders.User();
        var folder = user is { } own ? Interop.LaunchSocket.Folder(_places.RuntimeFolder, _places.TempFolder ?? Path.GetTempPath(), own) : null;
        var begun = Interop.LaunchSocket.Begin(folder, _places.Root, arguments, user ?? 0, Interop.LaunchSocket.Patience, startupToken: _options.NoActivate ? null : StartupToken);
        Socket = begun.Socket;
        AlreadyRunning = begun.Claim == Interop.LaunchClaim.Blocked;
        _unguarded = begun.Claim == Interop.LaunchClaim.Unguarded;
        _deaf = begun.Socket is { IsListening: false };
        return begun.Claim == Interop.LaunchClaim.HandedOver;
    }

    /// <summary>Die Transfers des Kerns, sobald es ihn gibt; der Selbsttest mit Verbindung wartet auf sie.</summary>
    internal ITransferQueue? Transfers => _backend?.Transfers;

    /// <summary>Wo die Einstellungen liegen.</summary>
    internal SettingsStore Store => _store;

    /// <summary>Speichert die Einstellungen, sobald sich etwas ändert (<see cref="KeepSaving"/>), und beim Ende.</summary>
    internal SettingsSaver Saver { get; private set; }

    /// <summary>
    /// Von jetzt an wird gespeichert, sobald sich etwas ändert und eine Sekunde ruht – samt offenen Tabs und dem Platz des Fensters
    /// (den merkt das Fenster selbst, wenn es zur Ruhe kommt). Erst nach <see cref="OpenTabs"/>: Vorher hieße „offen“ keiner. Wie
    /// beim Ende nicht mit Beispieldaten und nicht im Selbsttest.
    /// </summary>
    public void KeepSaving(IUiDispatcher dispatcher)
    {
        if (_options.Demo || _options.Unattended || _shell is not { } shell)
        {
            return;
        }

        Try(() => Saver.Start(dispatcher, shell.RememberOpenSessions));
    }

    /// <summary>Vor der Oberfläche: Datenordner, Einstellungen, Sprache.</summary>
    public void Prepare()
    {
        try
        {
            DataFolder.Create(_places.Root);
            DataFolder.TightenOldPermissions(_places.Root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Wird gleich noch einmal gemeldet: Auch der Kern kommt ohne ihn nicht aus, und er sagt es dem Benutzer.
            Log.Write(e);
        }

        Settings = _store.Load();
        Saver = new SettingsSaver(_store, Settings, Log.Write);

        // Bevor irgendein XAML mit {loc:Loc …} geladen wird.
        L.Init(Settings.Language);
    }

    /// <summary>Der Kern und der Zustand des Fensters.</summary>
    /// <exception cref="InvalidOperationException">Der Kern startet nicht.</exception>
    /// <exception cref="DllNotFoundException">Der Kern fehlt.</exception>
    public ShellViewModel Open(IUiDispatcher dispatcher, IUserPrompts prompts)
    {
        // Ob ein zweiter Start sein Ziel an eine laufende App gibt, ist schon entschieden (HandOver, vor dem Aufbau der Oberfläche).
        var backend = _backend = _createBackend();

        // Was zum Bearbeiten geholt wird, liegt in einem Ordner je Prozess. Was ein abgestürzter hinterließ, räumt der
        // nächste Start weg.
        var open = WorkRoot.Prepare(_places.WorkRoot, IsRunning);

        var shell = _shell = new ShellViewModel(
            backend,
            dispatcher,
            Settings,
            prompts,
            new ProcessEditorHost(() => Settings.EditorPath, () => Settings.ComparePath),
            RemoteEditor.WorkDirectory(_places.WorkRoot),
            DropFetcher.WorkDirectory(_places.WorkRoot),
            updates: _options.Demo || _options.Unattended ? null : CreateUpdates(),
            // „Später“ für das selbsttätige Neuverbinden: ein Timer, der einmal feuert.
            (delay, action) => TimeProvider.System.CreateTimer(_ => action(), null, delay, Timeout.InfiniteTimeSpan));

        // Ein PDF zeichnet der Betrachter über Poppler, wenn es auf diesem Rechner da ist; sonst steht ein Hinweis (Interop.PdfFile).
        shell.CanShowPdf = Interop.PdfFile.Available;

        // Wie unter Windows: Das Protokoll der Transfers, Erweiterungen, Plugins und die Erreichbarkeit gibt es im Selbsttest nicht.
        if (!_options.Unattended)
        {
            shell.UseTransferLog(_places.TransferLogFile);
        }

        if (!_options.Demo && !_options.Unattended)
        {
            shell.UseExtensions(new Core.Extensions.ExtensionStore(Path.Combine(_places.Root, "extensions")));
            shell.UsePlugins(new Core.Plugins.PluginStore(Path.Combine(_places.Root, "plugins")));
            shell.UseReachability(new TcpReachability());
        }

        var version = typeof(AppStart).Assembly.GetName().Version?.ToString(3) ?? "?";
        shell.Log(_options.Demo ? L.Get("LogStartedDemo", version) : L.Get("LogStarted", version));
        if (_store.Unreadable)
        {
            Warn(L.Get("LogSettingsUnreadable", Core.Format.Visible(_places.SettingsFile)));
        }

        if (open is not null)
        {
            Warn(L.Get("LogWorkFolderOpen", Core.Format.Visible(open.Folder)));
        }

        if (_unguarded)
        {
            Warn(L.Get("LogSingleInstanceOff"));
        }

        if (_deaf)
        {
            Warn(L.Get("LogLaunchNoSocket"));
        }

        // Was unterwegs schiefgeht (ein Passwort ließ sich nicht speichern, ein Host-Schlüssel ist widerrufen), zählt „Probleme n“ in
        // der Zeile unten; über den Karten stehen nur die Hinweise vom Start.
        return shell;
    }

    /// <summary>
    /// Nach den Tabs, wie unter Windows: nach einem Update einmal die Hilfe mit dem, was neu ist (nicht beim ersten Start), und leise
    /// nachsehen, ob es eine neuere Version gibt (höchstens einmal am Tag, abschaltbar). Nicht mit Beispieldaten und nicht im Selbsttest.
    /// </summary>
    public async Task GreetAsync()
    {
        if (_options.Demo || _options.Unattended || _shell is not { } shell)
        {
            return;
        }

        try
        {
            shell.NoteVersion(typeof(AppStart).Assembly.GetName().Version?.ToString(3) ?? string.Empty);
            await shell.CheckForUpdatesAsync(manual: false);
        }
        catch (Exception e)
        {
            // Bewusst jede Ausnahme: Eine Update-Prüfung darf die App nicht stören.
            Log.Write(e);
        }
    }

    /// <summary>
    /// Die Tabs, mit denen die App beginnt: die zuletzt offenen, mit Beispieldaten die aus dem Bild (<c>--demo</c>) oder der
    /// erste Server (<c>--demo-full</c>).
    /// </summary>
    /// <returns>Welche davon ohne eigenes Zutun verbinden sollen, sobald das Fenster steht: Im Bild stehen sie so da.</returns>
    public IReadOnlyList<SessionViewModel> OpenTabs()
    {
        if (_shell is not { } shell)
        {
            return [];
        }

        if (!_options.Demo)
        {
            shell.RestoreOpenSessions();
            return [];
        }

        if (_options.FullDemo)
        {
            if (shell.SearchProfiles(null) is [var first, ..])
            {
                shell.OpenSession(first);
            }

            return [];
        }

        List<SessionViewModel> tabs =
        [
            .. MockBackend.ShowcaseTabs
                .Select(id => shell.Profiles.FirstOrDefault(profile => profile.Id == id))
                .OfType<ServerProfile>()
                .Select(shell.OpenSession),
        ];
        shell.ActiveSession = tabs.FirstOrDefault();
        return [.. tabs.Skip(1)];
    }

    /// <summary>
    /// Der Datenordner bestimmt, was die App startet und wem sie traut – dürfen dort andere schreiben, soll der Benutzer
    /// das wissen. Nachgesehen wird nebenher: Ein Ordner im Netz kann auf sich warten lassen.
    /// </summary>
    public async Task CheckDataFolderAsync(IUiDispatcher dispatcher, Func<string, string?>? check = null)
    {
        check ??= folder => DataFolder.Warning(folder);
        try
        {
            if (await Task.Run(() => check(_places.Root)) is { } warning)
            {
                dispatcher.Post(() => Warn(warning));
            }
        }
        catch (Exception e)
        {
            Log.Write(e);
        }
    }

    /// <summary>
    /// KI-Zugriff über MCP: Ab jetzt lauscht die App an ihrem Socket (<see cref="McpSocket"/>), solange die Einstellung an ist – im
    /// Ordner, den auch der Socket für weitere Starts nimmt. Wie unter Windows nicht mit Beispieldaten und nicht im Selbsttest (der prüft
    /// den Weg selbst). Gibt es keinen Ordner für den Socket, erreicht kein KI-Programm die App, und das Programm dafür sagt es.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void WatchMcp()
    {
        if (_options.Demo || _options.Unattended || _shell is not { } shell)
        {
            return;
        }

        if (PosixFolders.User() is { } user && UnixSockets.Folder(_places.RuntimeFolder, _places.TempFolder ?? Path.GetTempPath(), user) is { } folder)
        {
            var socket = McpSocket.PathIn(folder, _places.Root);
            shell.WatchMcp((call, stop) => McpSocket.ListenAsync(socket, call, stop));
        }
    }

    /// <summary>
    /// Das Ende, in der Reihenfolge der Windows-App: keine weiteren Starts annehmen, Einstellungen, Transfers anhalten (schlösse
    /// zuerst ihre Sitzung, wären sie abgebrochen), Sitzungen, Kern.
    /// </summary>
    public void Close()
    {
        // Ein Start, der jetzt kommt, ginge an ein Fenster, das es nicht mehr gibt: Er wartet, bis dieser Prozess weg ist, und
        // übernimmt dann.
        if (OperatingSystem.IsLinux())
        {
            Socket?.Stop();
        }

        if (_shell is not { } shell || _backend is not { } backend)
        {
            return;
        }

        (_shell, _backend) = (null, null);

        // Ein KI-Programm erreicht die App nicht mehr; was es gerade tut, gilt als abgebrochen.
        Try(shell.StopMcp);

        // Mit Beispieldaten bleibt in den Einstellungen nichts zurück, was auf Profile verweist; vom Selbsttest gar nichts.
        if (!_options.Demo && !_options.Unattended)
        {
            Try(shell.RememberOpenSessions);
        }

        if (!_options.Unattended)
        {
            // Nach einem Schreiben, das noch läuft, und danach keines mehr.
            Try(Saver.Finish);
            if (_store.NotPrivate is { } problem)
            {
                Log.Write(problem);
            }
        }

        Try(backend.Transfers.Suspend);
        foreach (var failure in shell.EndSessions())
        {
            Log.Write(failure);
        }

        Try(() => (backend as IDisposable)?.Dispose());
        Try(shell.Dispose);
    }

    // Einmal je Start: im Ausgabe-Bereich wie unter Windows, und sichtbar über den Karten.
    private void Warn(string text)
    {
        // Vor dem Eintrag im Protokoll: Der Hinweis steht dann schon da und kommt nicht ein zweites Mal.
        if (Notices.Add(text))
        {
            _shell?.Log(text, LogSeverity.Warning);
        }
    }

    private void Try(Action step)
    {
        try
        {
            step();
        }
        catch (Exception e)
        {
            // Bewusst jede Ausnahme: Hier hört nur noch das Protokoll zu, und die übrigen Schritte müssen laufen.
            Log.Write(e);
        }
    }

    private INexusBackend CreateBackend()
        => _options.Demo
            ? new MockBackend(TimeProvider.System, showcase: !_options.FullDemo)
            : new CoreBackend(new NativeCoreTransport(_places.Root, AppDataLocation.SshDirectory, Log.Write), _places.TransfersFile);

    private static bool IsRunning(int process)
    {
        try
        {
            using var found = Process.GetProcessById(process);
            return !found.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }
}
