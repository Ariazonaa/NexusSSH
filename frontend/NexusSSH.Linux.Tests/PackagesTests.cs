using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core.Extensions;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Plugins;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Was von außen kommt oder hinausgeht, wie unter Windows: Erweiterungspakete und Plugins erst nach der Vorschau, eigene Sachen als Paket,
/// und die Fragen nach einem Befehl – eines KI-Programms, eines Plugins, eines Pakets. Vorgabe ist immer die sichere Antwort.
/// </summary>
public sealed class PackagesTests
{
    private static void Press(WindowStage stage, Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
    }

    private static bool Until(WindowStage stage, Func<bool> done)
    {
        for (var tries = 0; tries < 500 && !done(); tries++)
        {
            stage.Run();
            Thread.Sleep(5);
        }

        return done();
    }

    private static FormDialog Dialog(WindowStage stage)
    {
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is FormDialog { IsVisible: true }));
        return (FormDialog)stage.Test.Dialogs.Current!;
    }

    private static T In<T>(Control inside, string name) where T : Control
        => inside.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static string Texts(Control inside) => string.Join('\n', inside.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text));

    private static ExtensionPackage Package(string id = "acme.tools", string version = "1.0.0")
        => new(id, "Acme tools", version, "Acme", "Handy commands", [], [new Snippet("Disk usage", "df -h\t# disks", true)], [new HighlightRule("error", false, true, "red")], []);

    private static WindowStage Extensions(out SettingsViewHandle settings)
    {
        var stage = new WindowStage(tabs: 0);
        stage.Shell.UseExtensions(new ExtensionStore(Path.Combine(stage.Test.Folder.Path, "extensions")));
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        settings = new SettingsViewHandle(stage);
        return stage;
    }

    // Die Seite der Einstellungen mit dem, was die Tests anfassen.
    private sealed class SettingsViewHandle(WindowStage stage)
    {
        public Button Add => stage.Find<Button>("ExtensionAddButton");

        public Button Save => stage.Find<Button>("ExtensionSaveButton");

        public TextBlock Status => stage.Find<TextBlock>("ExtensionStatus");

        public void Choose(string path) => stage.Window.Settings.PickFiles = (_, _) => Task.FromResult<IReadOnlyList<string>>([path]);
    }

    // --- Erweiterungspakete ---

    [AvaloniaFact]
    public void A_package_is_installed_only_after_its_preview_shows_every_command_in_full()
    {
        using var stage = Extensions(out var page);
        var file = Path.Combine(stage.Test.Folder.Path, "acme.nxext");
        File.WriteAllText(file, ExtensionFormat.Write(Package()));
        page.Choose(file);

        // Die Vorschau: wer, was, jeder Befehl mit seinem ganzen Text (das Steuerzeichen sichtbar); der Fokus auf „Abbrechen“.
        Press(stage, page.Add);
        var dialog = Dialog(stage);
        Assert.Contains("Acme tools 1.0.0", Texts(dialog), StringComparison.Ordinal);
        Assert.Contains("df -h␉# disks", Texts(dialog), StringComparison.Ordinal);
        Assert.Contains(L.Get("ExtensionFromOutside"), Texts(dialog), StringComparison.Ordinal);
        Assert.True(In<Button>(dialog, "CancelButton") is { IsFocused: true, IsDefault: true });
        Assert.Equal(L.Get("ExtensionInstall"), In<Button>(dialog, "FirstButton").Content);

        // Abgebrochen: nichts installiert.
        Press(stage, In<Button>(dialog, "CancelButton"));
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is null));
        Assert.Empty(stage.Shell.Extensions);

        // Installiert: dann steht es in der Liste, und der Satz darunter sagt es.
        Press(stage, page.Add);
        Press(stage, In<Button>(Dialog(stage), "FirstButton"));
        Assert.True(Until(stage, () => stage.Shell.Extensions.Count == 1));
        Assert.Equal(L.Get("ExtensionInstalled", "Acme tools"), page.Status.Text);
        Assert.True(page.Status.IsVisible);

        // Ein zweites Mal: Es ersetzt die installierte Version, und die Vorschau sagt welche.
        File.WriteAllText(file, ExtensionFormat.Write(Package(version: "2.0.0")));
        Press(stage, page.Add);
        dialog = Dialog(stage);
        Assert.Contains(L.Get("ExtensionReplaces", "1.0.0"), Texts(dialog), StringComparison.Ordinal);
        Assert.Equal(L.Get("ExtensionReplace"), In<Button>(dialog, "FirstButton").Content);
        Press(stage, In<Button>(dialog, "CancelButton"));
    }

    [AvaloniaFact]
    public void A_file_that_is_no_package_says_so_and_asks_nothing()
    {
        using var stage = Extensions(out var page);
        var file = Path.Combine(stage.Test.Folder.Path, "broken.nxext");
        File.WriteAllText(file, "{ not a package");
        page.Choose(file);

        Press(stage, page.Add);
        Assert.True(Until(stage, () => page.Status.IsVisible));
        Assert.StartsWith(L.Get("ExtensionUnreadable", "broken.nxext", string.Empty).TrimEnd('(', ')', '.', ' '), page.Status.Text, StringComparison.Ordinal);
        Assert.Null(stage.Test.Dialogs.Current);
        Assert.Empty(stage.Shell.Extensions);
    }

    [AvaloniaFact]
    public void Own_commands_go_out_as_a_package_after_the_dialog_and_without_anything_own_it_cannot_be_saved()
    {
        using var stage = Extensions(out var page);

        // Ohne Eigenes lässt sich nichts speichern.
        stage.Shell.Settings.Snippets.Clear();
        stage.Shell.Settings.CustomThemes.Clear();
        Press(stage, page.Save);
        var dialog = Dialog(stage);
        Assert.False(In<Button>(dialog, "FirstButton").IsEnabled);
        Assert.True(In<TextBox>(dialog, "PackageNameBox").IsFocused);
        dialog.Close();
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is null));

        // Mit einem eigenen Befehl: Name, Autor, gewählt ist, was es gibt.
        stage.Shell.Settings.Snippets.Add(new Snippet("Uptime", "uptime", false));
        var target = Path.Combine(stage.Test.Folder.Path, "mine.nxext");
        string? suggested = null;
        stage.Window.Settings.PickSave = (_, name, extension) =>
        {
            suggested = name + extension;
            return Task.FromResult<string?>(target);
        };
        Press(stage, page.Save);
        dialog = Dialog(stage);
        In<TextBox>(dialog, "PackageNameBox").Text = "My set";
        In<TextBox>(dialog, "PackageAuthorBox").Text = "Me";
        stage.Run();
        Assert.True(In<Button>(dialog, "FirstButton").IsEnabled);
        Press(stage, In<Button>(dialog, "FirstButton"));

        Assert.True(Until(stage, () => File.Exists(target) && page.Status.IsVisible));
        var saved = ExtensionFormat.Parse(File.ReadAllText(target), out _)!;
        Assert.Equal(("My set", "Me"), (saved.Name, saved.Author));
        Assert.Equal(["uptime"], saved.Snippets.Select(snippet => snippet.Text));
        Assert.Equal(ExtensionFormat.IdOf("My set") + ExtensionFormat.FileExtension, suggested);
        Assert.StartsWith(L.Get("ExtensionSaved", "mine.nxext", saved.Summary), page.Status.Text, StringComparison.Ordinal);
    }

    // --- Plugins ---

    [AvaloniaFact]
    public void A_plugin_grants_only_what_is_ticked_and_nothing_without_the_core()
    {
        using var stage = Extensions(out _);

        // Ohne Kern (Beispieldaten) gibt es keine Plugins.
        Assert.False(stage.Find<Button>("PluginAddButton").IsEnabled);

        var manifest = PluginManifest.Parse(
            """{"format":1,"id":"acme.disks","name":"Disks","version":"1.0","author":"Acme","permissions":["notify","files"],"commands":[{"id":"check","title":"Check disks"}]}""",
            out _)!;
        var inspection = new PluginInspection("{}", new string('a', 64));
        var asked = stage.Test.Dialogs.ConfirmPluginAsync(stage.Window, manifest, inspection, null);
        var dialog = Dialog(stage);
        Assert.Contains("Commands: Check disks", Texts(dialog), StringComparison.Ordinal);
        Assert.Contains(new string('a', 64), Texts(dialog), StringComparison.Ordinal);
        var boxes = dialog.GetVisualDescendants().OfType<CheckBox>().ToList();
        Assert.Equal(2, boxes.Count);
        Assert.All(boxes, box => Assert.False(box.IsChecked));
        Assert.True(In<Button>(dialog, "CancelButton").IsFocused);

        boxes[1].IsChecked = true;
        Press(stage, In<Button>(dialog, "FirstButton"));
        Assert.True(Until(stage, () => asked.IsCompleted));
        Assert.Equal([PluginPermission.Files], asked.Result);

        // Abgebrochen: null, nicht „nichts gewährt“.
        asked = stage.Test.Dialogs.ConfirmPluginAsync(stage.Window, manifest, inspection, null);
        Dialog(stage).Close();
        Assert.True(Until(stage, () => asked.IsCompleted));
        Assert.Null(asked.Result);
    }

    [AvaloniaFact]
    public void A_plugin_view_waits_for_the_foreground_then_shows_clean_text_and_table()
    {
        using var stage = Extensions(out _);
        var runtime = new FakePluginRuntime(
            """{"format":1,"id":"acme.disks","name":"Disks","version":"1.0","commands":[{"id":"check","title":"Check disks"}]}""",
            """{"view":{"title":"Summary","text":"line 1\nline 2","table":{"columns":["Mount","Use"],"rows":[["/","42%"]]}}}""");
        stage.Test.Backend.Plugins = runtime;
        stage.Shell.UsePlugins(new PluginStore(Path.Combine(stage.Test.Folder.Path, "plugins")));
        var source = Path.Combine(stage.Test.Folder.Path, "disks.nxplugin");
        File.WriteAllBytes(source, [0, 97, 115, 109]);
        var found = stage.Shell.InspectPlugin(source, out _)!.Value;
        Assert.True(stage.Shell.InstallPlugin(source, found.Manifest, found.Inspection, []));
        var plugin = Assert.Single(stage.Shell.Plugins);

        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforeAnswer = answer.Task;
        var run = stage.Shell.RunPluginCommandAsync(plugin, plugin.Manifest.Commands[0]);
        stage.Test.Front.InFront = false;
        answer.SetResult();
        Assert.True(Until(stage, () => run.IsCompleted));
        Assert.Null(stage.Test.Dialogs.Current);
        Assert.Empty(stage.Window.OwnedWindows);

        stage.Test.Front.InFront = true;
        stage.Test.Dialogs.Look();
        var dialog = Dialog(stage);
        Assert.Contains(L.Get("PluginViewTitle", "Disks", "Summary"), Texts(dialog), StringComparison.Ordinal);
        Assert.Contains("line 1\nline 2", Texts(dialog), StringComparison.Ordinal);
        Assert.Contains("Mount", Texts(dialog), StringComparison.Ordinal);
        Assert.Contains("42%", Texts(dialog), StringComparison.Ordinal);
        Assert.False(In<Button>(dialog, "FirstButton").IsVisible);
        Assert.Equal(L.Get("Close"), In<Button>(dialog, "CancelButton").Content);
        Press(stage, In<Button>(dialog, "CancelButton"));
        Assert.True(Until(stage, () => run.IsCompleted && stage.Test.Dialogs.Current is null));

        // Nach dem Schließen des Fensters meldet sich das Ereignis ab.
        stage.Window.Close();
        stage.Run();
        var afterClose = stage.Shell.RunPluginCommandAsync(plugin, plugin.Manifest.Commands[0]);
        Assert.True(Until(stage, () => afterClose.IsCompleted));
        Assert.Null(stage.Test.Dialogs.Current);

        // Auch fremder Text direkt im Dialog wird mit Format.VisibleText gesäubert.
        var raw = DialogService.PluginViewDialog("Plug\u202ein", new PluginView("Head\u001b[31m", "ok\u001b[31m\u202e\nnext", ["Col\u202e"], [["val\u0007"]]));
        raw.Show();
        stage.Run();
        var shown = Texts(raw);
        Assert.DoesNotContain('\u001b', shown);
        Assert.DoesNotContain('\u202e', shown);
        Assert.Contains("ok\uFFFD\nnext", shown, StringComparison.Ordinal);
        Assert.Contains("val␇", shown, StringComparison.Ordinal);
        raw.Close();
    }

    [AvaloniaFact]
    public async Task Adding_a_plugin_through_the_button_shows_its_preview_and_refuses_a_fifo()
    {
        using var stage = Extensions(out var page);
        var runtime = new FakePluginRuntime(
            """{"format":1,"id":"acme.disks","name":"Disks","version":"1.0","permissions":["notify"],"commands":[{"id":"check","title":"Check disks"}]}""");
        stage.Test.Backend.Plugins = runtime;
        stage.Shell.UsePlugins(new PluginStore(Path.Combine(stage.Test.Folder.Path, "plugins")));
        stage.Run();

        var add = stage.Find<Button>("PluginAddButton");
        var status = stage.Find<TextBlock>("PluginStatus");
        Assert.True(add.IsEnabled);

        var file = Path.Combine(stage.Test.Folder.Path, "disks.nxplugin");
        File.WriteAllBytes(file, [0, 97, 115, 109]);
        page.Choose(file);

        // Abgebrochen: nichts installiert.
        Press(stage, add);
        var dialog = Dialog(stage);
        Assert.Contains("Disks 1.0", Texts(dialog), StringComparison.Ordinal);
        Press(stage, In<Button>(dialog, "CancelButton"));
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is null));
        Assert.Empty(stage.Shell.Plugins);

        // Bestätigt: installiert und gemeldet.
        Press(stage, add);
        Press(stage, In<Button>(Dialog(stage), "FirstButton"));
        Assert.True(Until(stage, () => stage.Shell.Plugins.Count == 1));
        Assert.Equal(L.Get("PluginInstalled", "Disks"), status.Text);
        Assert.True(status.IsVisible);

        // Eine FIFO wird unter Linux abgewiesen, bevor der Kern sie überhaupt liest.
        if (OperatingSystem.IsLinux())
        {
            var fifo = Path.Combine(stage.Test.Folder.Path, "trap.nxplugin");
            using var make = System.Diagnostics.Process.Start("mkfifo", [fifo]);
            await make.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, make.ExitCode);
            var inspectedBefore = runtime.Inspected;
            page.Choose(fifo);

            Press(stage, add);
            Assert.True(Until(stage, () => status.Text == L.Get("PluginUnreadable", "trap.nxplugin", ChosenFile.NotPlain)));
            Assert.Equal(inspectedBefore, runtime.Inspected);
            Assert.Null(stage.Test.Dialogs.Current);
        }
    }

    [AvaloniaFact]
    public void Previews_do_not_cut_long_plugin_lines_or_package_lists_at_600_characters()
    {
        using var stage = Extensions(out _);
        var patterns = string.Join(',', Enumerable.Range(1, 10).Select(i => $$"""{"id":"p{{i}}","pattern":"pattern-{{i}}-{{new string('x', 70)}}-tail-{{i}}"}"""));
        var manifest = PluginManifest.Parse(
            $$"""{"format":1,"id":"acme.watch","name":"Watcher","version":"1.0","permissions":["watch"],"watch":[{{patterns}}]}""",
            out _)!;
        var inspection = new PluginInspection("{}", new string('a', 64));
        var pluginAsked = stage.Test.Dialogs.ConfirmPluginAsync(stage.Window, manifest, inspection, null);
        var dialog = Dialog(stage);
        Assert.Contains("tail-10", Texts(dialog), StringComparison.Ordinal);
        dialog.Close();
        Assert.True(Until(stage, () => pluginAsked.IsCompleted && stage.Test.Dialogs.Current is null));

        var rules = Enumerable.Range(1, 20).Select(i => new HighlightRule($"rule-{i}-{new string('y', 35)}-end-{i}", false, true, "red")).ToList();
        var package = new ExtensionPackage("acme.long", "Long", "1.0.0", "Acme", string.Empty, [], [], rules, []);
        var packAsked = stage.Test.Dialogs.ConfirmExtensionAsync(stage.Window, package, null);
        dialog = Dialog(stage);
        Assert.Contains("end-20", Texts(dialog), StringComparison.Ordinal);
        dialog.Close();
        Assert.True(Until(stage, () => packAsked.IsCompleted && stage.Test.Dialogs.Current is null));
    }

    [AvaloniaFact]
    public void Clearing_the_settings_search_keeps_empty_package_status_lines_hidden()
    {
        using var stage = Extensions(out _);
        var search = stage.Find<TextBox>("SearchBox");
        search.Text = "MCP";
        stage.Run();
        search.Text = string.Empty;
        stage.Run();

        Assert.False(stage.Find<TextBlock>("ExtensionStatus").IsVisible);
        Assert.False(stage.Find<TextBlock>("PluginStatus").IsVisible);
    }

    private sealed class FakePluginRuntime(string manifest, string answer = "{}") : IPluginRuntime
    {
        public int Inspected { get; private set; }
        public Task BeforeAnswer { get; set; } = Task.CompletedTask;

        public PluginInspection Inspect(string path)
        {
            Inspected++;
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
            return new PluginInspection(manifest, sha);
        }

        public async Task<string> CallAsync(string path, string sha256, string input, CancellationToken cancellation = default)
        {
            await BeforeAnswer;
            return answer;
        }
    }

    // --- Fragen nach einem Befehl ---

    [AvaloniaFact]
    public void A_command_of_an_ai_program_starts_on_decline_shows_the_time_left_and_runs_only_on_a_click()
    {
        using var stage = new DialogStage();
        var question = new CommandQuestion("web01", "rm -rf /tmp/x\u001b[2J", InTerminal: true, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(2));
        var asked = stage.Service.ConfirmCommandAsync(question, CancellationToken.None);
        DialogStage.Run();

        stage.Shown<FormDialog>();
        var decline = stage.Find<Button>("CancelButton");
        Assert.True(decline is { IsFocused: true, IsDefault: true });
        Assert.Matches(@"^Decline \((2:00|1:5\d)\)$", decline.Content as string);
        Assert.Contains("rm -rf /tmp/x␛[2J", Texts(stage.Dialog!), StringComparison.Ordinal);
        Assert.Contains(L.Get("McpCommandHintTerminal"), Texts(stage.Dialog!), StringComparison.Ordinal);
        Assert.True(stage.Find<ProgressBar>("CommandTimeLeft").Value > 100);

        // Sie ging von selbst auf: Die ersten Tasten gelten ihr nicht. Danach lehnt Enter ab.
        stage.Key(Key.Enter);
        Assert.False(asked.IsCompleted);
        stage.Ready();
        stage.Key(Key.Enter);
        Assert.Equal(CommandAnswer.Decline, DialogStage.Result(asked));

        asked = stage.Service.ConfirmCommandAsync(question, CancellationToken.None);
        DialogStage.Run();
        stage.Ready();
        stage.Click("SecondButton");
        Assert.Equal(CommandAnswer.Always, DialogStage.Result(asked));

        asked = stage.Service.ConfirmCommandAsync(question, CancellationToken.None);
        DialogStage.Run();
        stage.Ready();
        stage.Click("FirstButton");
        Assert.Equal(CommandAnswer.Run, DialogStage.Result(asked));
    }

    [AvaloniaFact]
    public void A_plugin_gets_no_always_and_a_question_whose_time_is_up_closes_as_declined()
    {
        using var stage = new DialogStage();
        using var limit = new CancellationTokenSource();
        var asked = stage.Service.ConfirmCommandAsync(new CommandQuestion("web01", "df -h", InTerminal: false, DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1), "Disks"), limit.Token);
        DialogStage.Run();

        Assert.False(stage.Find<Button>("SecondButton").IsVisible);
        Assert.Equal("Decline (0:00)", stage.Find<Button>("CancelButton").Content);
        Assert.Contains(L.Get("PluginCommandHint", "Disks"), Texts(stage.Dialog!), StringComparison.Ordinal);

        limit.Cancel();
        Assert.Equal(CommandAnswer.Decline, DialogStage.Result(asked));
        DialogStage.Until(() => stage.Dialog is null);
    }

    [AvaloniaFact]
    public void A_command_from_a_package_shows_its_whole_text_and_starts_on_cancel()
    {
        using var stage = new DialogStage();
        var asked = stage.Service.ConfirmPackCommandAsync("Acme tools", "Disk usage", "df -h\nrm x");
        DialogStage.Run();

        Assert.True(stage.Find<Button>("CancelButton").IsFocused);
        Assert.Contains("df -h\nrm x", Texts(stage.Dialog!), StringComparison.Ordinal);
        stage.Click("SecondButton");
        Assert.Equal(CommandAnswer.Always, DialogStage.Result(asked));
    }
}
