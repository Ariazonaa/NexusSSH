using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Themes;

namespace NexusSSH.Linux;

/// <summary>
/// Der Selbsttest der ausgelieferten Fassung, wie unter Windows (<c>MainWindow.ExerciseForSelfTest</c>, <c>tools/self-test.ps1</c>):
/// Unter Native AOT zeigt sich manches erst zur Laufzeit – eine Bindung, die nichts findet, eine Liste, die nicht angezeigt werden
/// kann, ein Dialog, der beim Aufbau wirft. Deshalb geht er jede Seite, jeden Bereich und jeden Dialog einmal durch, wechselt mit F6
/// von Bereich zu Bereich und sieht nach, ob die Terminal-Seite steht. Mit Verbindung (<c>--self-test-live</c>) verbindet er sich mit
/// <c>nexus-testserver</c>, schickt eine Datei hin und zurück und misst das Tempo des Terminals. Das Ergebnis ist der Exit-Code (0 oder
/// <see cref="Failed"/>); woran es lag, steht in <c>logs/app.log</c>, die Messwerte stehen in <c>self-test/*.json</c>
/// (<c>tools/self-test-linux.sh</c> vergleicht sie mit <c>tools/budgets.json</c>).
/// </summary>
/// <param name="scratch">Ein eigener Ordner für das, was der Lauf schreibt (Diagnosepaket, Export, Messwerte).</param>
/// <param name="settle">Lässt die Oberfläche einen Schritt weiterlaufen; die Tests zeichnen dabei selbst.</param>
internal sealed partial class SelfTest(MainWindow window, ShellViewModel shell, DialogService dialogs, string scratch, Func<Task>? settle = null)
{
    /// <summary>Der Exit-Code eines Selbsttests, der etwas fand – wie unter Windows.</summary>
    internal const int Failed = 3;

    // So lange hat jeder Schritt, im Takt von settle (in der App rund 50 ms).
    private const int Tries = 250;

    // Nach so langer Zeit endet ein Selbsttest, der hängt, von selbst: Wer ihn von Hand startet, wartet sonst ewig.
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(4);

    // Eine Schlüsseldatei, die es nicht gibt: Ihre Dialoge gehen auf und ohne Antwort wieder zu, angefasst wird nichts.
    private static readonly KeyFile SelfTestKey = new("/self-test/id_ed25519", "id_ed25519", KeyFormat.OpenSsh, "ssh-ed25519", null, "SHA256:self-test", "self-test", IsEncrypted: true, string.Empty);

    private readonly Func<Task> _settle = settle ?? Settle;

    /// <summary>0, wenn nichts gefunden wurde und nichts im Protokoll steht, sonst <see cref="Failed"/>.</summary>
    internal static int ExitCode(string? problem, int logged) => problem is null && logged == 0 ? 0 : Failed;

    /// <summary>
    /// Womit die App endet: ohne Selbsttest immer mit 0. Im Selbsttest nur mit 0, wenn er sein Ergebnis hat (<paramref name="result"/>) und
    /// auch beim Beenden nichts ins Protokoll kam – wer ihn vorher beendet (das Fenster von außen geschlossen, SIGTERM), hat nichts geprüft.
    /// </summary>
    internal static int EndCode(bool unattended, int? result, int logged) => !unattended ? 0 : result == 0 && logged == 0 ? 0 : Failed;

    // Die Spur des Fokus zwischen App, Terminal-Seite und X-Server (WebKitPage.Trace, DesktopFront.Trace): Ein Fund am Fokus zeigt sich
    // oft nur in einem Lauf unter vielen und hängt am Fenstermanager. Was getippt wurde, steht nicht darin.
    private static readonly TraceTail Trail = new(60);

    /// <summary>Endet der Selbsttest mit einem Fund, kommt das Ende der Spur des Fokus ins Protokoll.</summary>
    internal static void TellTrail(AppLog log, int code)
    {
        if (code != 0 && Trail.Text is { Length: > 0 } text)
        {
            log.Write(new InvalidOperationException("self-test: the last steps of the focus\n" + text));
        }
    }

    /// <summary>
    /// Startet den Lauf, sobald das Fenster steht, und beendet danach die App: ohne Frage, mit dem Exit-Code, den
    /// <paramref name="end"/> bekommt. Was er findet, schreibt er in das Protokoll.
    /// </summary>
    internal static void Begin(MainWindow window, ShellViewModel shell, DialogService dialogs, AppStart start, BindingErrors bindings, Action<int> end)
    {
        dialogs.Quiet = true;
        WebKitPage.Trace = DesktopFront.Trace = Trail.Add;
        var scratch = Path.Combine(AppDataLocation.Root, "self-test");
        Directory.CreateDirectory(scratch);
        StartWatchdog(start.Log);
        window.Opened += async (_, _) =>
        {
            var opened = Measured.Since(Process.GetCurrentProcess().StartTime);
            string? problem;
            try
            {
                var test = new SelfTest(window, shell, dialogs, scratch) { Mcp = McpRoute(AppDataLocation.Root) };
                problem = start.Options.LivePort is { } port
                    ? await test.LiveAsync(start.Transfers, port, start.Options.FloodLines)
                    : await test.ExerciseAsync() ?? await test.ThemesAsync() ?? await test.TerminalPageAsync() ?? await test.DetachAsync() ?? test.Diagnostics();
                problem ??= bindings.First is { } binding ? $"binding: {binding}" : null;
                Measured.Write(Path.Combine(scratch, "measure.json"), opened, bindings.Excused);
            }
            catch (Exception exception)
            {
                problem = exception.ToString();
            }

            if (problem is not null)
            {
                start.Log.Write(new InvalidOperationException($"self-test: {problem}"));
            }

            end(ExitCode(problem, start.Log.Count));
            window.EndNow();
        };
    }

    // Hängt etwas (ein Dialog, der nie zugeht, ein Kern, der nicht endet), endet der Prozess trotzdem – mit dem Code für „gefunden“.
    private static void StartWatchdog(AppLog log)
        => _ = Task.Run(async () =>
        {
            await Task.Delay(Deadline);
            log.Write(new TimeoutException($"self-test: not finished after {Deadline.TotalMinutes} minutes"));
            Environment.Exit(Failed);
        });

    private static async Task Settle()
    {
        await Task.Delay(50);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private async Task<bool> Until(Func<bool> reached, int tries = Tries)
    {
        for (var attempt = 0; attempt < tries && !reached(); attempt++)
        {
            await _settle();
        }

        return reached();
    }

    // --- Ohne Verbindung ---

    /// <summary>Jede Seite, jeder Bereich, jeder Dialog und der Wechsel mit F6. Danach steht alles wie vorher. <c>null</c> oder woran es lag.</summary>
    internal async Task<string?> ExerciseAsync()
    {
        if (shell.ActiveSession is not { } session)
        {
            return "no session is open";
        }

        var (files, bottom) = (shell.IsSftpVisible, shell.IsBottomPanelVisible);
        try
        {
            return await HomeAsync()
                ?? await LocalTerminalAsync(session)
                ?? await ManageAsync(session)
                ?? await SettingsAsync()
                ?? await PaletteAsync(session)
                ?? await FilesAsync(session)
                ?? await PagesAsync(session)
                ?? await BottomAsync()
                ?? Menus(session)
                ?? await TerminalOnlyAsync()
                ?? await DialogsAsync(session)
                ?? await McpAsync()
                ?? await FocusAsync(session);
        }
        finally
        {
            (shell.IsSettingsOpen, shell.IsHelpOpen, shell.IsDualFiles, shell.HomePage, shell.ActiveSession) = (false, false, false, HomePage.Servers, session);
            shell.CloseLogs();
            shell.CloseDetails();
            await shell.CloseViewerAsync();
            (shell.IsSftpVisible, shell.IsBottomPanelVisible) = (files, bottom);
            await _settle();
        }
    }

    // Die Startseite als Kacheln und als Tabelle, nach jeder Spalte sortiert, und eine Gruppe darin.
    private async Task<string?> HomeAsync()
    {
        shell.ActiveSession = null;
        await _settle();
        if (Named<Control>("Home") is not { IsEffectivelyVisible: true })
        {
            return "home: not shown without a session";
        }

        if (Of<Views.ServerListView>()?.HomeMenu().Items.Count is not > 0)
        {
            return "home: the menu ⋯ is empty";
        }

        var table = shell.HomeAsTable;
        shell.HomeAsTable = true;
        foreach (var column in Enum.GetValues<HomeTableSort>())
        {
            shell.SortHomeTable(column);
            await _settle();
        }

        shell.SortHomeTable(HomeTableSort.Name);
        shell.HomeAsTable = table;
        if (shell.GroupPaths is [var group, ..])
        {
            shell.OpenHomeFolder(group);
            await _settle();
            shell.OpenHomeFolder(string.Empty);
        }

        await _settle();
        return null;
    }

    // Ein lokales Terminal hat keine Dateien und keine Auslastung, und es geht wieder zu.
    private async Task<string?> LocalTerminalAsync(SessionViewModel session)
    {
        if (shell.OpenLocalTerminal() is { } local)
        {
            await _settle();
            if (shell.ShowsFiles || shell.ShowsMonitorBar)
            {
                return "local terminal: shows files or the load of a server";
            }

            shell.CloseSession(local);
        }

        shell.ActiveSession = session;
        await _settle();
        return null;
    }

    // Jede Seite der Startseite einmal, die Menüs, die darauf aufgehen, und die Snippets neben dem Terminal. Danach steht wieder die
    // Seite der Server da.
    private async Task<string?> ManageAsync(SessionViewModel session)
    {
        shell.ActiveSession = null;
        foreach (var page in Enum.GetValues<HomePage>())
        {
            shell.ShowHome(page);
            await _settle();
            if (window.Home.Page is not { IsEffectivelyVisible: true })
            {
                return $"home page {page}: not shown";
            }
        }

        if (shell.Tunnels.FirstOrDefault() is { } tunnel && Of<Views.TunnelsView>()?.Menu(tunnel).Items.Count is not > 0)
        {
            return "tunnels: the menu ⋯ is empty";
        }

        shell.ShowHome(HomePage.Servers);
        shell.ActiveSession = session;
        var snippets = shell.IsSnippetsVisible;
        shell.IsSnippetsVisible = true;
        await _settle();
        var shown = window.SnippetsPane.IsEffectivelyVisible;
        if (shell.SnippetItems.FirstOrDefault(item => item.IsCommand) is { } item && window.SnippetsPane.Menu(item).Items.Count == 0)
        {
            return "snippets: the menu of a row is empty";
        }

        shell.IsSnippetsVisible = snippets;
        await _settle();
        return shown ? null : "snippets: not shown beside the terminal";
    }

    // Die Einstellungen: jeder Bereich, und die Suche über alle.
    private async Task<string?> SettingsAsync()
    {
        shell.IsSettingsOpen = true;
        await _settle();
        if (Named<ListBox>("NavList") is not { } pages || Named<TextBox>("SearchBox") is not { } search || !window.Settings.IsEffectivelyVisible)
        {
            return "settings: not shown";
        }

        for (var index = 0; index < pages.ItemCount; index++)
        {
            pages.SelectedIndex = index;
            await _settle();
        }

        pages.SelectedIndex = 0;
        search.Text = "a";
        await _settle();
        search.Text = string.Empty;
        shell.IsSettingsOpen = false;
        await _settle();
        return window.Settings.IsVisible ? "settings: still shown after closing" : null;
    }

    // Die Palette zeigt Befehle und geht mit Esc wieder zu.
    private async Task<string?> PaletteAsync(SessionViewModel session)
    {
        window.Palette.Open();
        await _settle();
        if (window.Palette.Shown.Count == 0)
        {
            return "palette: no rows";
        }

        Named<TextBox>("PaletteBox")?.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        await _settle();
        return ReferenceEquals(shell.ActiveSession, session) ? null : "palette: the session changed";
    }

    // Der Dateibrowser mit seinen Menüs, dann „Zwei Spalten“ samt der Spalte dieses Rechners.
    private async Task<string?> FilesAsync(SessionViewModel session)
    {
        shell.IsSftpVisible = true;
        await _settle();
        if (!window.Sftp.IsEffectivelyVisible || !await Until(() => session.Files.Entries.Count > 0))
        {
            return "files: no list";
        }

        if (window.Sftp.ContextMenuForTests().Items.Count == 0 || window.Sftp.ViewMenuForTests().Items.Count == 0)
        {
            return "files: a menu is empty";
        }

        shell.IsDualFiles = true;
        await _settle();
        if (window.Dual is not { IsEffectivelyVisible: true } dual)
        {
            return "two columns: not shown";
        }

        // Der eigene Ordner, nicht der des Benutzers: Dessen Namen gehen niemanden etwas an, und er kann groß sein.
        shell.Local.NavigateTo(scratch);
        await _settle();
        if (dual.Local.MenuForTests().Items.Count == 0)
        {
            return "two columns: the menu of this computer is empty";
        }

        shell.IsDualFiles = false;
        await _settle();
        return null;
    }

    // Ein Bild aus einem Punkt (PNG).
    private const string OnePixelPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    // Die Seiten über den Bereichen – Betrachter, Protokolle, Server-Details – je einmal auf und wieder zu, dazu der Baum der Ordner.
    private async Task<string?> PagesAsync(SessionViewModel session)
    {
        var pages = window.Pages;

        // Ein Bild, einmal dekodiert – unter Native AOT der Weg über Skia, den sonst nur ein Bild vom Server nähme. Ein Punkt: auf der Stelle.
        var png = Path.Combine(scratch, "self-test.png");
        File.WriteAllBytes(png, Convert.FromBase64String(OnePixelPng));
        var (image, problem) = Views.ViewerImages.Load(png);
        using (image)
        {
            if (image is null)
            {
                return $"viewer: an image could not be read ({problem})";
            }
        }

        if (session.Files.Entries.FirstOrDefault(entry => entry is { IsDirectory: false, IsSpecial: false }) is { } file)
        {
            shell.OpenViewer(session, file);
            if (!await Until(() => pages.Viewer.IsEffectivelyVisible && shell.Viewer is { Mode: not ViewerMode.Loading }))
            {
                return "viewer: not shown";
            }

            // Einmal als Hex: Diese Zeilen entstehen anders als die des Texts.
            if (shell.Viewer is { CanToggleHex: true } viewer)
            {
                await viewer.ToggleHexAsync();
                if (!await Until(() => viewer is { IsHex: true, IsBusy: false } && pages.Viewer.IsEffectivelyVisible))
                {
                    return "viewer: hex not shown";
                }
            }

            await shell.CloseViewerAsync();
            await _settle();
            if (pages.Viewer.IsVisible)
            {
                return "viewer: still shown after closing";
            }
        }

        if (shell.CanShowLogs)
        {
            var logs = shell.ShowLogs();
            if (!await Until(() => pages.Logs.IsEffectivelyVisible && logs is { IsLoading: false }))
            {
                return "logs: not shown";
            }

            shell.CloseLogs();
            await _settle();
        }

        if (shell.CanShowDetails)
        {
            shell.ShowDetails();
            if (!await Until(() => pages.Details.IsEffectivelyVisible))
            {
                return "details: not shown";
            }

            shell.CloseDetails();
            await _settle();
        }

        // Die Hilfe, einmal bei den Handgriffen und einmal bei den Tastenkürzeln.
        shell.IsHelpOpen = true;
        if (!await Until(() => pages.Help.IsEffectivelyVisible))
        {
            return "help: not shown";
        }

        shell.ShowShortcuts();
        await _settle();
        shell.IsHelpOpen = false;
        await _settle();

        if (pages.Shown is not null || !window.Sftp.IsEffectivelyVisible)
        {
            return "pages: the panes did not come back";
        }

        var tree = shell.ShowDirectoryTree;
        shell.ShowDirectoryTree = true;
        var grown = await Until(() => window.Sftp.TreeRows.Count > 1);
        shell.ShowDirectoryTree = tree;
        await _settle();
        return grown ? null : "files: the tree has no rows";
    }

    // Der untere Bereich mit jedem Reiter, darin ein Eintrag in der Ausgabe und ein Löschvorgang, der nichts löscht.
    private async Task<string?> BottomAsync()
    {
        shell.IsBottomPanelVisible = true;
        shell.Log("self-test", LogSeverity.Warning);
        shell.Transfers.StartDeletion("self-test", "self-test", changed => Deletions.OneByOne(_ => Task.CompletedTask, ["self-test"], changed));
        await _settle();
        if (!window.Bottom.IsEffectivelyVisible)
        {
            return "bottom: not shown";
        }

        foreach (var tab in Enum.GetValues<BottomTab>())
        {
            window.Bottom.Choose(tab);
            await _settle();
        }

        window.Bottom.Choose(BottomTab.Output);
        await _settle();
        return null;
    }

    // Die Menüs, die aus den Befehlen entstehen: das eines Reiters, „Teilen“ in der Titelleiste, das einer Zeile der Transfers.
    private string? Menus(SessionViewModel session)
        => Of<Views.SessionTabsView>()?.TabMenu(session).Items.Count is not > 0 ? "menu: the tab menu is empty"
            : Of<Views.TitleButtonsView>()?.SplitMenu().Items.Count is not > 0 ? "menu: the split menu is empty"
            : shell.Transfers.Items.FirstOrDefault() is { } transfer && window.Bottom.TransferMenu(transfer).Items.Count == 0 ? "menu: the transfer menu is empty"
            : null;

    // „Nur das Terminal“, hin und zurück: Dateien, unterer Bereich, Titelleiste und Zeile unten weichen und kommen wieder. Bildschirmfüllend
    // wird das Fenster im Selbsttest nicht (MainWindow.GoesFullScreen).
    private async Task<string?> TerminalOnlyAsync()
    {
        (shell.IsSftpVisible, shell.IsBottomPanelVisible) = (true, true);
        await _settle();
        if (!shell.CanBeTerminalOnly)
        {
            return "terminal only: not possible with a session in front";
        }

        shell.IsTerminalOnly = true;
        await _settle();
        if (window.Sftp.IsVisible || window.Bottom.IsVisible || window.TitleBar.IsVisible || window.StatusSlot.IsVisible)
        {
            return "terminal only: the files, the bottom pane, the title bar or the status row stayed";
        }

        shell.IsTerminalOnly = false;
        await _settle();
        return window.Sftp.IsVisible && window.Bottom.IsVisible && window.TitleBar.IsVisible && window.StatusSlot.IsVisible
            ? null
            : "terminal only: the files, the bottom pane, the title bar or the status row did not come back";
    }

    /// <summary>
    /// Dunkel, hell und beide mit hohem Kontrast: Jede Fassung der Farben muss sich laden lassen. Danach gilt wieder das Aussehen des
    /// Starts. Nicht in <see cref="ExerciseAsync"/>: Die Tests teilen sich eine App, und deren Farben stellt niemand ein.
    /// </summary>
    internal async Task<string?> ThemesAsync()
    {
        if (Avalonia.Application.Current is not { } app)
        {
            return null;
        }

        var chosen = shell.Settings.Theme;
        try
        {
            foreach (var contrast in new[] { false, true })
            {
                foreach (var choice in new[] { AppearanceChoice.Dark, AppearanceChoice.Light })
                {
                    shell.Settings.Theme = choice;
                    AppThemes.Apply(app, shell.Settings, DesktopLook.Unknown with { HighContrast = contrast });
                    await _settle();
                }
            }
        }
        finally
        {
            shell.Settings.Theme = chosen;
            AppThemes.Apply(app, shell.Settings, DesktopLook.Unknown);
        }

        await _settle();
        return null;
    }

    // Jeder Dialog geht über DialogService auf und ohne Antwort wieder zu – das ist immer die sichere.
    private async Task<string?> DialogsAsync(SessionViewModel session)
    {
        var exported = Path.Combine(scratch, "export" + Core.Exchange.ExportFile.Extension);
        if (!shell.ExportData(exported))
        {
            return "dialog import: nothing was exported";
        }

        if (shell.PrepareImport(exported, out var error) is not { } plan)
        {
            return $"dialog import: the export could not be read back ({error})";
        }

        var entry = session.Files.Entries.FirstOrDefault() ?? new RemoteEntry("self-test", false, 1, DateTimeOffset.Now);
        List<(string Name, Func<Task> Open)> all =
        [
            ("rename", () => Run("session.rename")),
            ("profile", () => Run("server.add")),
            ("ssh config", () => Run("server.import")),
            ("text", () => dialogs.AskTextAsync(window, "self-test", "self-test", "self-test", "OK")),
            ("message", () => dialogs.ConfirmInAsync(window, "self-test", "self-test", "OK")),
            ("import", () => dialogs.ChooseImportAsync(window, plan)),
            ("shortcut", () => dialogs.AskShortcutAsync(window, shell.ShortcutRows[0], _ => null)),
            ("tags", () => dialogs.AskTagsAsync(window, 2)),
            ("host key", () => dialogs.ShowInAsync(window, new HostKeyDialog(new ConnectionPrompt.HostKey(
                LiveSelfTest.Host, 22, "ssh-ed25519", "SHA256:self-test", Changed: false, null, null, _ => { })))),
            ("password", () => dialogs.ShowInAsync(window, new SecretDialog(new ConnectionPrompt.Secret(
                SecretKind.Password, LiveSelfTest.User, LiveSelfTest.Host, null, null, null, [new SecretField("Password", Echo: false)], CanSave: true, Attempt: 1, _ => { }), null))),
            ("existing", () => dialogs.AskExistingAsync(window, "self-test", new AppSettings())),
            ("choice", () => dialogs.ChooseAsync(window, "self-test", "self-test", "A", "B")),
            ("sudo", () => dialogs.AskSudoPasswordAsync(window, "self-test")),
            ("excludes", () => dialogs.AskExcludesAsync(window, new TransferExcludes(["*.tmp"]), _ => Task.FromResult<IReadOnlyList<ExcludedItem>>([new("*.tmp", "/srv/a.tmp", false)]))),
            ("properties", () => dialogs.ShowPropertiesAsync(window, entry, "/srv/" + entry.Name)),
            ("sync", () => dialogs.AskSyncDirectionAsync(window, scratch, "/srv", ["*.tmp"])),
            ("sync plan", () => dialogs.ConfirmSyncAsync(window, new SyncPlan(SyncDirection.Upload, scratch, "/srv", [], 0, []))),
            ("key", () => dialogs.AskKeyAsync(window, session.Profile, new Identity("self-test", "self-test", "self-test"), 2)),
            ("passphrase", () => dialogs.ChangeKeyPassphraseAsync(window, SelfTestKey, (_, _) => Task.FromResult<string?>(null))),
            ("convert", () => dialogs.ConvertKeyAsync(window, SelfTestKey, (_, _) => Task.FromResult<string?>(null))),
            ("authority", () => dialogs.AddAuthorityAsync(window, (_, _) => null)),
            ("identity", () => dialogs.EditIdentityAsync(window, null, _ => Task.FromResult<string?>(null))),
            ("load history", () => dialogs.ShowLoadHistoryAsync(window, shell, session, (_, _, _) => Task.FromResult<string?>(null))),
            ("rename many", () => dialogs.BatchRenameAsync(window, new BatchRenameViewModel(["a.txt", "b.txt"], ["a.txt", "b.txt", "c.txt"]))),
            ("theme", () => dialogs.EditThemeAsync(window, shell.NewTheme())),
            ("mux", () => dialogs.ChooseMuxAsync(window, session, [new MuxSession("tmux", "self-test", 1, false, "tmux attach-session -t =self-test")], MuxStep.None, false)),
            .. PackageDialogs(),
        ];
        if (session.Files.FileSystem is { } system)
        {
            all.Add(("usage", () => dialogs.ShowUsageAsync(window, new FolderUsageViewModel(system, session.Files.CurrentPath))));
        }

        if (shell.TunnelServers.Count > 0)
        {
            all.Add(("tunnel", () => dialogs.EditTunnelAsync(window, shell.TunnelServers, null, null)));
        }

        if (shell.AuthorizedKeysFor(session) is { } authorized)
        {
            all.Add(("authorized keys", () => dialogs.ShowAuthorizedKeysAsync(window, authorized)));
        }

        foreach (var (name, open) in all)
        {
            if (await DialogAsync(name, open) is { } problem)
            {
                return problem;
            }
        }

        return null;

        Task Run(string id)
        {
            shell.RunCommand(id);
            return Task.CompletedTask;
        }
    }

    // Wartet, bis er steht, und schließt ihn dann; wer nicht aufgeht oder nicht zugeht, ist der Fund.
    private async Task<string?> DialogAsync(string name, Func<Task> open)
    {
        var before = dialogs.Current;
        var shown = open();
        AppDialog? dialog = null;
        if (!await Until(() => (dialog = dialogs.Current) is { IsVisible: true } && !ReferenceEquals(dialog, before)))
        {
            return $"dialog {name}: did not open";
        }

        await _settle();
        dialog!.Close();
        if (!await Until(() => shown.IsCompleted && dialogs.Current is null))
        {
            return $"dialog {name}: did not close";
        }

        await shown;
        return null;
    }

    // F6 und Umschalt+F6 erreichen jeden Bereich der Reihe nach: mit „Zwei Spalten“ (auch mit den Snippets daneben), auf der Startseite,
    // über den Einstellungen und unter jeder Seite über den Bereichen (Details, Protokolle, Hilfe, Betrachter). Das Terminal fehlt darin: In
    // seine Seite kommt der Fokus nur, wenn das Fenster vorn ist, und das nimmt sich der Selbsttest nicht.
    private async Task<string?> FocusAsync(SessionViewModel session)
    {
        var snippets = shell.IsSnippetsVisible;
        try
        {
            return await PanesAsync(session, snippets);
        }
        finally
        {
            shell.IsSnippetsVisible = snippets;
        }
    }

    private async Task<string?> PanesAsync(SessionViewModel session, bool snippets)
    {
        shell.IsBottomPanelVisible = true;
        shell.ActiveSession = session;
        List<(string, Action)> states =
        [
            ("two columns", () => (shell.ActiveSession, shell.IsDualFiles, shell.IsSftpVisible) = (session, true, true)),
            ("two columns and snippets", () => shell.IsSnippetsVisible = true),
            ("home", () => (shell.IsSnippetsVisible, shell.IsDualFiles, shell.ActiveSession) = (snippets, false, null)),
            ("settings", () => shell.IsSettingsOpen = true),
            ("details", () =>
            {
                (shell.IsSettingsOpen, shell.ActiveSession) = (false, session);
                shell.ShowDetails();
            }),
        ];

        if (shell.CanShowLogs)
        {
            states.Add(("logs", ShowLogs));
        }

        states.Add(("help", ShowHelp));
        if (session.Files.Entries.FirstOrDefault(entry => entry is { IsDirectory: false, IsSpecial: false }) is { } file)
        {
            states.Add(("viewer", () => ShowViewer(file)));
        }

        foreach (var (state, enter) in states)
        {
            enter();
            await _settle();
            var panes = window.PaneNames;
            if (panes.Contains("Terminal"))
            {
                return $"focus {state}: the terminal is among {string.Join(", ", panes)}";
            }

            foreach (var (command, delta) in new[] { ("view.nextPane", 1), ("view.previousPane", -1) })
            {
                for (var step = 0; step <= panes.Count; step++)
                {
                    var from = window.FocusedPane is { } current ? panes.ToList().IndexOf(current) : -1;
                    var expected = from < 0 ? panes[0] : panes[(((from + delta) % panes.Count) + panes.Count) % panes.Count];
                    shell.RunCommand(command);
                    await _settle();
                    if (window.FocusedPane != expected)
                    {
                        return $"focus {state}: {command} went to {window.FocusedPane ?? "nowhere"}, not {expected}";
                    }
                }
            }
        }

        (shell.IsSettingsOpen, shell.IsHelpOpen) = (false, false);
        shell.CloseDetails();
        shell.CloseLogs();
        await shell.CloseViewerAsync();
        return null;

        void ShowLogs()
        {
            shell.CloseDetails();
            shell.ShowLogs();
        }

        void ShowHelp()
        {
            (shell.ActiveSession, shell.IsHelpOpen) = (session, true);
            shell.CloseDetails();
            shell.CloseLogs();
        }

        void ShowViewer(RemoteEntry file)
        {
            shell.IsHelpOpen = false;
            shell.OpenViewer(session, file);
        }
    }

    // --- Die Terminal-Seite ---

    // Wie viele Rahmen und Trennlinien die Terminal-Seite zeigt.
    private const string CountPanes = """
        (() => {
            const shown = element => element.getClientRects().length > 0;
            return [[...document.querySelectorAll('.terminal-frame')].filter(shown).length,
                [...document.querySelectorAll('.divider')].filter(shown).length].join('/');
        })()
        """;

    /// <summary>
    /// Die Terminal-Seite steht (WebKitGTK), und zwei Sitzungen nebeneinander sind zwei Rahmen mit einer Trennlinie – wieder allein einer.
    /// </summary>
    internal async Task<string?> TerminalPageAsync()
    {
        if (shell.ActiveSession is not { } first || await PageAsync() is not { } page)
        {
            return "terminal: the page did not load (is WebKitGTK 4.1 there?)";
        }

        var second = shell.OpenSession(first.Profile);
        shell.ActiveSession = first;
        shell.SplitWith(second, sideBySide: true);
        var split = await Until(async () => Unquoted(await page.EvaluateAsync(CountPanes)) == "2/1");
        shell.Unsplit(second);
        shell.CloseSession(second);
        shell.ActiveSession = first;
        if (!split)
        {
            return $"terminal: two sessions side by side show {Unquoted(await page.EvaluateAsync(CountPanes))} frames/dividers, not 2/1";
        }

        return await Until(async () => Unquoted(await page.EvaluateAsync(CountPanes)) == "1/0") ? null : "terminal: the split did not go away";
    }

    // Die letzte Zeile mit Text im Terminal, das die Seite zeigt.
    private const string LastLine = """
        (() => {
            const frame = [...document.querySelectorAll('.terminal-frame')].find(element => element.getClientRects().length > 0);
            const rows = frame ? [...frame.querySelectorAll('.xterm-rows > div')].map(row => row.textContent.trim()).filter(Boolean) : [];
            return rows.length ? rows[rows.length - 1] : '';
        })()
        """;

    /// <summary>
    /// Das Terminal in ein eigenes Fenster und zurück: Dort steht es mit seinem Inhalt, und danach steht es wieder im Hauptfenster, und
    /// kein eigenes Fenster ist mehr offen.
    /// </summary>
    internal async Task<string?> DetachAsync()
    {
        if (shell.ActiveSession is not { } session || await PageAsync() is not { } main)
        {
            return "detach: the terminal page did not load";
        }

        var before = Unquoted(await main.EvaluateAsync(LastLine));
        if (!shell.Detach(session))
        {
            return "detach: the terminal could not be detached";
        }

        var shown = await Until(async () => window.Windows.Of(session) is { } own
            && Unquoted(await own.Host.EvaluateAsync(CountPanes)) == "1/0"
            && Unquoted(await own.Host.EvaluateAsync(LastLine)) == before, tries: 600);
        shell.Reattach(session);
        if (!shown)
        {
            return $"detach: the window of its own did not show the terminal with its content (last line {(before.Length == 0 ? "empty" : "not empty")})";
        }

        return await Until(
            async () => window.Windows.All.Count == 0
                && Unquoted(await main.EvaluateAsync(CountPanes)) == "1/0"
                && Unquoted(await main.EvaluateAsync(LastLine)) == before,
            tries: 600)
            ? null
            : "detach: the terminal did not come back to the main window";
    }

    // Die Seite des Terminals, sobald sie antwortet; null, wenn sie das nicht tut.
    private async Task<TerminalHost?> PageAsync()
        => await Until(async () => window.Terminal is { } host && await host.EvaluateAsync("1") == "1", tries: 600) ? window.Terminal : null;

    private async Task<bool> Until(Func<Task<bool>> reached, int tries = Tries)
    {
        for (var attempt = 0; attempt < tries; attempt++)
        {
            if (await reached())
            {
                return true;
            }

            await _settle();
        }

        return false;
    }

    // WebKit nennt ein Ergebnis als JSON, also einen Text in Anführungszeichen.
    private static string Unquoted(string result) => result.Trim('"');

    // --- Diagnosepaket ---

    /// <summary>
    /// Das Diagnosepaket: ZIP und JSON gehen unter Native AOT eigene Wege. Wohin es kommt, fragt die App sonst (<c>app.diagnostics</c>,
    /// <c>MainWindow.SaveDiagnosticsAsync</c>); was hineinkommt, bestimmt Core wie unter Windows.
    /// </summary>
    internal string? Diagnostics()
    {
        var path = Path.Combine(scratch, "diagnose.zip");
        return shell.SaveDiagnostics(path, "self-test", isDemo: true) && new FileInfo(path).Length > 0 ? null : "diagnostics: no package was written";
    }

    // --- Mit Verbindung ---

    /// <summary>
    /// Verbindet mit dem Testserver, liest die Dateiliste, schickt eine Datei hin und zurück (<see cref="LiveSelfTest"/>) und misst auf
    /// Wunsch das Tempo des Terminals: als Zahl in <c>flood.json</c>, die <c>tools/self-test-linux.sh</c> mit seiner Marke vergleicht.
    /// </summary>
    internal async Task<string?> LiveAsync(ITransferQueue? transfers, int port, int? flood)
    {
        if (transfers is null)
        {
            return "live: no core";
        }

        if (await LiveSelfTest.RunAsync(shell, transfers, port, scratch, TimeSpan.FromSeconds(20)) is { } problem)
        {
            return $"live: {problem}";
        }

        if (flood is not { } lines)
        {
            return null;
        }

        if (shell.ActiveSession is not { } session || await PageAsync() is not { } page)
        {
            return "live: the terminal page did not load (is WebKitGTK 4.1 there?)";
        }

        if (await LiveSelfTest.FloodAsync(shell, session, lines, () => page.Backlog(session.Id), TimeSpan.FromSeconds(60)) is not var (milliseconds, bytes))
        {
            return "live: the terminal did not finish the flood in time";
        }

        var seconds = Math.Max(milliseconds, 1) / 1000.0;
        await File.WriteAllTextAsync(
            Path.Combine(scratch, "flood.json"),
            string.Create(CultureInfo.InvariantCulture, $"{{ \"lines\": {lines}, \"bytes\": {bytes}, \"ms\": {milliseconds}, \"linesPerSecond\": {lines / seconds:0}, \"mbPerSecond\": {bytes / 1048576.0 / seconds:0.0} }}"));
        return null;
    }

    private T? Named<T>(string name) where T : Control
        => window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);

    private T? Of<T>() where T : Control => window.GetVisualDescendants().OfType<T>().FirstOrDefault();

    // Zeit bis zum Fenster und der höchste Speicher dieses Prozesses (ohne die Prozesse von WebKit), für tools/budgets.json. Nicht dasselbe
    // wie unter Windows (measure-start.ps1): Die Zeit reicht vom Start des Prozesses bis „Opened“, nicht bis zum ersten Bild, und der
    // Speicher ist der höchste über den ganzen Lauf (VmHWM) samt aller Dialoge, nicht die Private Bytes der ruhenden App.
    private static class Measured
    {
        public static long Since(DateTime start) => (long)(DateTime.Now - start).TotalMilliseconds;

        public static void Write(string file, long startMs, int excused)
        {
            using var process = Process.GetCurrentProcess();
            File.WriteAllText(file, string.Create(CultureInfo.InvariantCulture, $"{{ \"startMs\": {startMs}, \"peakMb\": {process.PeakWorkingSet64 / 1048576}, \"emptySessionPaths\": {excused} }}"));
        }
    }
}

/// <summary>
/// Was Avalonia über Bindungen und Eigenschaften klagt (eine Bindung, die ihr Ziel nicht findet – unter Native AOT der häufigste Fehler,
/// den kein Build meldet). Im Selbsttest ist schon eine Klage ein Fund.
/// </summary>
internal sealed class BindingErrors : ILogSink
{
    private readonly Lock _gate = new();

    /// <summary>Die erste Klage, als Satz; <c>null</c>, solange keine kam.</summary>
    public string? First { get; private set; }

    public int Count { get; private set; }

    /// <summary>So oft war nur ein Pfad über die aktive Sitzung leer – kein Fund, aber gezählt (<c>measure.json</c>).</summary>
    public int Excused { get; private set; }

    public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning && area is LogArea.Binding or LogArea.Property;

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate) => Log(level, area, source, messageTemplate, []);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
    {
        if (!IsEnabled(level, area))
        {
            return;
        }

        lock (_gate)
        {
            // Ohne Sitzung gibt es keine Auslastung: Ein Pfad über die aktive Sitzung ist dann leer, es gilt der Ersatzwert, und Avalonia sagt
            // es trotzdem. Jeder andere leere Pfad ist ein Fund.
            if (IsEmptyActiveSession(propertyValues))
            {
                Excused++;
                return;
            }

            Count++;
            First ??= $"{area}: {Fill(messageTemplate, propertyValues)}";
        }
    }

    private static bool IsEmptyActiveSession(object?[] values)
        => values.Any(value => value is string text && text.StartsWith("ActiveSession.", StringComparison.Ordinal))
            && values.Any(value => value is string text && text.StartsWith("Value is null", StringComparison.Ordinal));

    // Setzt die Werte der Reihe nach für {Name} ein, wie Avalonia selbst.
    private static string Fill(string template, object?[] values)
    {
        var text = new System.Text.StringBuilder();
        var next = 0;
        for (var at = 0; at < template.Length; at++)
        {
            if (template[at] == '{' && template.IndexOf('}', at) is > 0 and var end)
            {
                text.Append(next < values.Length ? Convert.ToString(values[next++], CultureInfo.InvariantCulture) : template[at..(end + 1)]);
                at = end;
            }
            else
            {
                text.Append(template[at]);
            }
        }

        return text.ToString();
    }
}

/// <summary>Die letzten Zeilen einer Spur, von jedem Thread aus, jede mit der Zeit seit dem Start des Laufs.</summary>
internal sealed class TraceTail(int capacity)
{
    private readonly Queue<string> _lines = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Lock _gate = new();

    public string Text
    {
        get
        {
            lock (_gate)
            {
                return string.Join('\n', _lines);
            }
        }
    }

    public void Add(string line)
    {
        lock (_gate)
        {
            _lines.Enqueue($"{_clock.ElapsedMilliseconds,6} {line}");
            while (_lines.Count > capacity)
            {
                _lines.Dequeue();
            }
        }
    }
}
