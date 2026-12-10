using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Views;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Die Seiten eines Servers über den Bereichen (Protokolle, Server-Details, Betrachter), die Dialoge dazu (Verlauf der Auslastung,
/// Belegung, mehrere umbenennen) und der Baum der Ordner – über den Beispieldaten, ohne Bildschirm.
/// </summary>
public sealed class ServerPagesTests
{
    private static WindowStage Connected(out SessionViewModel session)
    {
        var stage = new WindowStage(tabs: 1);
        session = stage.Connect(stage.Shell.Sessions[0]);
        stage.Run();
        _ = session.Files.NavigateToAsync(Home(session));
        stage.Run();
        return stage;
    }

    private static string Home(SessionViewModel session) => session.Profile.User == "root" ? "/root" : $"/home/{session.Profile.User}";

    private static bool Until(WindowStage stage, Func<bool> done)
    {
        for (var tries = 0; tries < 500 && !done(); tries++)
        {
            stage.Run();
            Thread.Sleep(10);
        }

        return done();
    }

    private static ListBox Files(WindowStage stage) => stage.Find<ListBox>("EntryList", "SftpPane");

    private static void Pick(WindowStage stage, params string[] names)
    {
        var list = Files(stage);
        list.Selection.Clear();
        foreach (var name in names)
        {
            list.Selection.Select(list.Items.OfType<RemoteEntry>().ToList().FindIndex(entry => entry.Name == name));
        }

        stage.Run();
        list.ContainerFromIndex(list.Selection.SelectedIndex)!.Focus();
        stage.Run();
    }

    private static MenuItem Entry(IEnumerable<object?> items, string tag)
        => items.OfType<MenuItem>().SelectMany(item => (IEnumerable<MenuItem>)[item, .. item.Items.OfType<MenuItem>()]).First(item => item.Tag as string == tag);

    private static void Choose(WindowStage stage, MenuItem item)
    {
        Assert.True(item.IsEnabled, AutomationProperties.GetName(item));
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        stage.Run();
    }

    private static void Press(WindowStage stage, Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
    }

    private static T In<T>(Control inside, string name) where T : Control
        => inside.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static string? FocusedName(WindowStage stage) => (stage.Focused as Control)?.Name;

    // --- Protokolle ---

    [AvaloniaFact]
    public void The_logs_cover_the_panes_show_the_lines_filter_them_and_esc_returns_to_the_terminal()
    {
        using var stage = Connected(out _);
        Assert.True(stage.Shell.RunCommand("server.logs"));
        var list = stage.Find<ListBox>("LogsList", "LogsPage");
        Assert.True(Until(stage, () => list.ItemCount > 0));

        // Was darunter liegt, ist ausgeblendet; der Fokus steht auf der Wahl der Quelle, F6 kennt nur die Reiter und die Seite.
        Assert.True(stage.Shows("LogsPage"));
        Assert.False(stage.Shows("SftpPane"));
        Assert.Equal("LogsSourceBox", FocusedName(stage));
        Assert.Equal(["Tabs", "Page"], stage.Window.PaneNames);

        // Die Zeile nennt einer Sprachausgabe ihre Schwere; der Filter wirkt hier, auf das Gelesene.
        list.ScrollIntoView(list.ItemCount - 1);
        stage.Run();
        var last = (ServerLogLine)list.Items[list.ItemCount - 1]!;
        Assert.Equal(Core.Format.Visible(last.ToString()), AutomationProperties.GetName(list.ContainerFromIndex(list.ItemCount - 1)!));
        var all = list.ItemCount;
        stage.Find<TextBox>("LogsFilterBox", "LogsPage").Text = "sshd";
        stage.Run();
        Assert.InRange(list.ItemCount, 1, all - 1);

        stage.Key(Key.Escape);
        Assert.Null(stage.Shell.Logs);
        Assert.False(stage.Shows("LogsPage"));
        Assert.True(stage.Shows("SftpPane"));
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public async Task Copying_the_logs_takes_the_chosen_lines_as_plain_text()
    {
        using var stage = Connected(out _);
        stage.Shell.RunCommand("server.logs");
        var list = stage.Find<ListBox>("LogsList", "LogsPage");
        Assert.True(Until(stage, () => list.ItemCount > 1));
        var copied = new List<string>();
        stage.Window.Pages.Logs.SetClipboard = text =>
        {
            copied.Add(text);
            return Task.FromResult(copied.Count == 1);
        };

        list.Selection.Select(1);
        await stage.Window.Pages.Logs.CopyAsync();
        list.Selection.Clear();
        await stage.Window.Pages.Logs.CopyAsync();

        Assert.Equal(Core.Format.Visible(((ServerLogLine)list.Items[1]!).Text), copied[0]);
        Assert.Equal(list.ItemCount, copied[1].Split(Environment.NewLine).Length);

        // „Kopiert“ steht nur da, wo die Zwischenablage den Text nahm.
        Assert.Contains(stage.Shell.Output, entry => entry.Text == L.Get("LogsCopied", 1));
        Assert.DoesNotContain(stage.Shell.Output, entry => entry.Text == L.Get("LogsCopied", list.ItemCount));
    }

    // --- Server-Details ---

    [AvaloniaFact]
    public void Details_open_from_the_row_below_lead_to_the_logs_and_close_with_esc()
    {
        using var stage = Connected(out var session);
        Press(stage, stage.Find<Button>("DetailsPill"));

        Assert.Same(session, stage.Shell.Details);
        Assert.True(stage.Shows("DetailsPage"));
        Assert.Equal("DetailsCloseButton", FocusedName(stage));
        Assert.Equal(L.Get("ServerDetailsTitle", session.Profile.Name), stage.Find<TextBlock>("DetailsTitleText").Text);
        Assert.Equal(session.Profile.Address, stage.Find<SelectableTextBlock>("HostValue").Text);

        // „Protokolle“ ersetzt die Seite.
        Press(stage, stage.Find<Button>("DetailsLogsButton"));
        Assert.Null(stage.Shell.Details);
        Assert.NotNull(stage.Shell.Logs);
        Assert.True(stage.Shows("LogsPage"));
        Assert.False(stage.Shows("DetailsPage"));
        Assert.Equal("LogsSourceBox", FocusedName(stage));
        stage.Key(Key.Escape);

        // Noch einmal „Details“, dann Esc: zurück im Terminal.
        Press(stage, stage.Find<Button>("DetailsPill"));
        Assert.Equal("DetailsCloseButton", FocusedName(stage));
        stage.Key(Key.Escape);
        Assert.Null(stage.Shell.Details);
        Assert.False(stage.Shows("DetailsPage"));
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void Details_show_the_measured_values_once_there_are_some()
    {
        using var stage = Connected(out var session);
        stage.Shell.ShowDetails();
        Assert.True(Until(stage, () => session.Inspector.HasMetrics && stage.Shows("MetricsGrid")));
        Assert.Equal(Core.Format.Visible(session.Inspector.CpuText), stage.Find<SelectableTextBlock>("CpuValue").Text);
        Assert.False(stage.Shows("MeasuringPanel"));
    }

    // --- Betrachter ---

    [AvaloniaFact]
    public void Preview_shows_text_line_by_line_and_hex_on_request()
    {
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        system.Content($"{Home(session)}/app.conf", "listen = 8080\n# a comment\n");
        _ = session.Files.LoadAsync();
        stage.Run();
        Pick(stage, "app.conf");

        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.Preview)));
        var lines = stage.Find<ListBox>("ViewerLines", "ViewerPage");
        Assert.True(Until(stage, () => lines.ItemCount == 2));
        Assert.True(stage.Shows("ViewerPage"));
        Assert.False(stage.Shows("SftpPane"));
        Assert.Equal("ViewerCloseButton", FocusedName(stage));
        Assert.Equal("listen = 8080", AutomationProperties.GetName(lines.ContainerFromIndex(0)!));

        // Der Schlüssel hat die Farbe eines Schlüssels; Hex zeigt dieselbe Stelle als Bytes.
        var block = lines.ContainerFromIndex(0)!.GetVisualDescendants().OfType<ViewerLineBlock>().Single();
        Assert.True(block.Inlines!.Count > 1);
        Press(stage, stage.Find<Button>("ViewerHexButton"));
        Assert.True(Until(stage, () => lines.Items.OfType<ViewerLine>().FirstOrDefault()?.Text.StartsWith("00000000", StringComparison.Ordinal) == true));

        // Die Einstellungen liegen darüber, der Betrachter ist darunter nicht zu sehen; gehen sie zu, steht der Benutzer wieder auf ihm.
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        Assert.True(stage.Shows("Settings"));
        Assert.False(stage.Shows("ViewerPage"));
        Assert.Equal(["Tabs", "Settings"], stage.Window.PaneNames);
        stage.Key(Key.Escape);
        Assert.False(stage.Shell.IsSettingsOpen);
        Assert.True(stage.Shows("ViewerPage"));
        Assert.Equal("ViewerCloseButton", FocusedName(stage));

        stage.Key(Key.Escape);
        Assert.True(Until(stage, () => stage.Shell.Viewer is null));
        Assert.False(stage.Shows("ViewerPage"));
        Assert.True(stage.Shows("SftpPane"));
    }

    // Der Betrachter bleibt offen, wenn die Startseite darunter kommt; geht er zu, steht der Benutzer auf ihr, nicht nirgends.
    [AvaloniaFact]
    public void A_viewer_closed_over_the_start_page_leaves_the_keys_on_it()
    {
        using var stage = Connected(out var session);
        Pick(stage, "notes.txt");
        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.Preview)));
        Assert.True(Until(stage, () => stage.Shows("ViewerPage")));
        stage.Shell.ActiveSession = null;
        stage.Run();
        Assert.True(stage.Shows("ViewerPage"));
        Assert.False(stage.Shows("Home"));

        stage.Key(Key.Escape);
        Assert.True(Until(stage, () => stage.Shell.Viewer is null));
        Assert.True(stage.Shows("Home"));
        var focused = Assert.IsAssignableFrom<Control>(stage.Focused);
        Assert.True(stage.Find<Control>("Home").IsVisualAncestorOf(focused));
    }

    // Der Betrachter geht zu, während ein Dialog den Fokus hat (die Rückfrage vor dem Verwerfen): Danach liegt der Fokus nicht im versteckten
    // Editor, sondern dort, wo der Benutzer tippen kann.
    [AvaloniaFact]
    public void A_viewer_closed_under_a_dialog_does_not_leave_the_keys_in_the_hidden_editor()
    {
        using var stage = Connected(out var session);
        ((MockRemoteFileSystem)session.Files.FileSystem!).Content($"{Home(session)}/app.conf", "listen = 8080\n");
        _ = session.Files.LoadAsync();
        stage.Run();
        Pick(stage, "app.conf");
        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.Preview)));
        Assert.True(Until(stage, () => stage.Shell.Viewer is { IsText: true }));
        Press(stage, stage.Find<Button>("ViewerEditButton"));
        var editor = stage.Find<TextBox>("ViewerEditor");
        Assert.True(Until(stage, () => editor.IsVisible && editor.IsFocused));

        var told = stage.Test.Dialogs.TellInAsync(stage.Window, "self-test", "self-test");
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is { IsVisible: true }));
        _ = stage.Shell.CloseViewerAsync();
        stage.Run();
        Assert.Null(stage.Shell.Viewer);
        stage.Test.Dialogs.Current!.Close();
        Assert.True(Until(stage, () => told.IsCompleted));
        stage.Run();

        var focused = Assert.IsAssignableFrom<Control>(stage.Focused);
        Assert.True(focused.IsEffectivelyVisible, focused.Name ?? focused.GetType().Name);
        Assert.NotSame(editor, focused);
    }

    // Zum Bearbeiten wird die Datei erst gelesen; steht unterdessen ein Dialog davor (die Passwortfrage einer Sitzung, auch die Zeit zwischen
    // Host-Schlüssel und Passwort), nimmt sich der Editor den Fokus nicht – was für den Dialog getippt wird, stünde sonst in der Datei des Servers.
    [AvaloniaFact]
    public void Under_a_dialog_the_editor_takes_no_focus()
    {
        using var stage = Connected(out var session);
        ((MockRemoteFileSystem)session.Files.FileSystem!).Content($"{Home(session)}/app.conf", "listen = 8080\n");
        _ = session.Files.LoadAsync();
        stage.Run();
        Pick(stage, "app.conf");
        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.Preview)));
        Assert.True(Until(stage, () => stage.Shell.Viewer is { IsText: true, CanEdit: true }));

        var editor = stage.Find<TextBox>("ViewerEditor");
        using (WindowLock.Hold(stage.Window))
        {
            _ = stage.Shell.Viewer!.EditAsync();
            Assert.True(Until(stage, () => editor.IsVisible));
            stage.Run();
            Assert.NotSame(editor, stage.Focused);
        }
    }

    // Text vom Server – Escape-Folgen, Zeichen, die die Schreibrichtung umkehren, Zeilenumbrüche – steht nur gesäubert da: in einer Zeile des
    // Protokolls, in der Belegung und im Titel des Betrachters.
    [AvaloniaFact]
    public void Hostile_text_from_the_server_is_shown_only_cleaned()
    {
        static bool Clean(string? text) => text is null || !text.Any(character => character < ' ' || character is '\u007F' or '‮');
        const string Hostile = "evil\u001b[31m‮txt.exe\nsecond";
        using var stage = Connected(out var session);

        stage.Shell.RunCommand("server.logs");
        var list = stage.Find<ListBox>("LogsList", "LogsPage");
        Assert.True(Until(stage, () => list.ItemCount > 0 && stage.Shell.Logs is { IsLoading: false }));
        list.ItemsSource = new List<ServerLogLine> { new(DateTimeOffset.Now, 3, Hostile, Hostile) };
        stage.Run();
        var row = list.ContainerFromIndex(0)!;
        Assert.All(row.GetVisualDescendants().OfType<TextBlock>(), block => Assert.True(Clean(block.Text), block.Text));
        Assert.True(Clean(AutomationProperties.GetName(row)));
        stage.Key(Key.Escape);

        var name = "a\u001b[2J‮b\nc.txt";
        ((MockRemoteFileSystem)session.Files.FileSystem!).Content($"{Home(session)}/{name}", "x\n");
        _ = session.Files.LoadAsync();
        stage.Run();
        Pick(stage, name);
        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.Usage)));
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is FormDialog { IsVisible: true }));
        var usage = In<ListBox>(stage.Test.Dialogs.Current!, "UsageList");
        Assert.True(Until(stage, () => usage.Items.OfType<UsageRow>().Any(entry => entry.Path.EndsWith(name, StringComparison.Ordinal))));
        stage.Run();
        Assert.All(usage.GetVisualDescendants().OfType<TextBlock>(), block => Assert.True(Clean(block.Text), block.Text));
        stage.Test.Dialogs.Current!.Close();
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is null));

        Pick(stage, name);
        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.Preview)));
        Assert.True(Until(stage, () => stage.Shows("ViewerPage")));
        Assert.True(Clean(stage.Find<TextBlock>("ViewerTitleText").Text));
    }

    // Ein Bild kündigt im Kopf seine Größe an: Was über die Grenzen geht, wird nicht dekodiert – ein paar Bytes stünden sonst für Gigabytes.
    [AvaloniaFact]
    public void An_image_is_read_only_within_its_limits()
    {
        L.Init(AppLanguage.English, Core.SystemKind.Linux);
        using var folder = new TempFolder();
        var small = Path.Combine(folder.Path, "small.png");
        File.WriteAllBytes(small, TestImages.Png(1, 1));
        var huge = Path.Combine(folder.Path, "huge.png");
        File.WriteAllBytes(huge, TestImages.Png(40000, 40000));
        var broken = Path.Combine(folder.Path, "broken.png");
        File.WriteAllBytes(broken, [1, 2, 3, 4]);

        var (image, problem) = ViewerImages.Load(small);
        Assert.Null(problem);
        using (image)
        {
            Assert.Equal(1, image!.PixelSize.Width);
        }

        Assert.Equal((null, L.Get("ViewerImageTooLarge", 40000, 40000)), ViewerImages.Load(huge));
        Assert.Equal((null, L.Get("PreviewNotText")), ViewerImages.Load(broken));
        Assert.False(ViewerImageLimits.Fits(ViewerImageLimits.MaxSide + 1, 1));
        Assert.False(ViewerImageLimits.Fits(9000, 9000));
        Assert.True(ViewerImageLimits.Fits(ViewerImageLimits.MaxSide, 4096));
    }

    // Ein PDF zeichnet die Linux-Fassung nicht: Es wird nicht geholt, und ein Hinweis sagt, wie es sich öffnen lässt.
    [AvaloniaFact]
    public void Preview_of_a_pdf_fetches_nothing_and_says_how_to_open_it()
    {
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        system.File($"{Home(session)}/manual.pdf", 2000, hoursAgo: 1);
        _ = session.Files.LoadAsync();
        stage.Run();
        Pick(stage, "manual.pdf");

        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.Preview)));

        Assert.True(Until(stage, () => stage.Shows("ViewerProblemText")));
        Assert.Equal(L.Get("ViewerPdfNotHere"), stage.Find<SelectableTextBlock>("ViewerProblemText").Text);
        Assert.Equal(string.Empty, stage.Find<TextBlock>("ViewerStatusText").Text);
        Assert.Empty(system.Downloads);
        Assert.False(stage.Shows("ViewerLines"));
    }

    // --- Verlauf der Auslastung ---

    [AvaloniaFact]
    public void The_load_history_draws_both_curves_for_the_chosen_range_and_names_its_span()
    {
        L.Init(AppLanguage.English, Core.SystemKind.Linux);
        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        var history = new LoadHistory();
        var form = new DialogService.LoadHistoryForm(history, () => now);
        Assert.Equal(L.Get("LoadHistoryEmpty"), form.SpanText);
        Assert.False(form.Save.IsEnabled);

        foreach (var minutes in new[] { 10, 2, 1 })
        {
            history.Add(new LoadSample(now.AddMinutes(-minutes), 20 + minutes, 40, 1, 0, null, 0, 0));
        }

        // Fünf Minuten: die zwei jüngsten; alles: drei. Jede Messung zeichnet neu.
        form.Draw();
        Assert.Equal(L.Get("LoadHistorySpan", 2, now.AddMinutes(-2).ToLocalTime().ToString("T", L.Culture), now.AddMinutes(-1).ToLocalTime().ToString("T", L.Culture)), form.SpanText);
        Assert.True(form.Lines >= 2);
        Assert.True(form.Save.IsEnabled);
        form.Range.SelectedIndex = 2;
        Assert.Equal(L.Get("LoadHistorySpan", 3, now.AddMinutes(-10).ToLocalTime().ToString("T", L.Culture), now.AddMinutes(-1).ToLocalTime().ToString("T", L.Culture)), form.SpanText);

        // Liegt die erste Messung über fünf Minuten zurück, beginnt der Dialog mit allem.
        Assert.Equal(2, new DialogService.LoadHistoryForm(history, () => now).Range.SelectedIndex);
    }

    [AvaloniaFact]
    public void The_command_opens_the_load_history_as_a_dialog()
    {
        using var stage = Connected(out _);
        Assert.True(stage.Shell.RunCommand("server.loadHistory"));
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is FormDialog { IsVisible: true }));
        stage.Test.Dialogs.Current!.Close();
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is null));
    }

    // --- Belegung, mehrere umbenennen ---

    [AvaloniaFact]
    public void Usage_lists_what_is_in_the_folder_and_enter_goes_into_a_subfolder()
    {
        using var stage = Connected(out var session);
        Pick(stage, "notes.txt");
        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.Usage)));
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is FormDialog { IsVisible: true }));
        var dialog = stage.Test.Dialogs.Current!;
        var list = In<ListBox>(dialog, "UsageList");
        Assert.True(Until(stage, () => list.ItemCount > 0));
        var folder = list.Items.OfType<UsageRow>().ToList().FindIndex(row => row.Name == "scripts");
        Assert.True(folder >= 0);
        Assert.Equal(((UsageRow)list.Items[folder]!).ToString(), AutomationProperties.GetName(list.ContainerFromIndex(folder)!));

        list.SelectedIndex = folder;
        list.ContainerFromIndex(folder)!.Focus();
        stage.Run();
        dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
        dialog.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
        Assert.True(Until(stage, () => list.Items.OfType<UsageRow>().Any(row => row.Name == "deploy.sh")));
        Assert.True(dialog.IsVisible);
        dialog.Close();
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is null));
    }

    [AvaloniaFact]
    public void Rename_many_shows_a_preview_and_renames_what_changes()
    {
        using var stage = Connected(out var session);
        Pick(stage, "notes.txt", ".bashrc");
        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.RenameMany)));
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is FormDialog { IsVisible: true }));
        var dialog = (FormDialog)stage.Test.Dialogs.Current!;
        var preview = In<SelectableTextBlock>(dialog, "RenamePreview");
        var find = dialog.GetVisualDescendants().OfType<TextBox>().First();
        Assert.True(find.IsFocused);

        find.Text = "notes";
        stage.Run();
        var replace = dialog.GetVisualDescendants().OfType<TextBox>().ElementAt(1);
        replace.Text = "memo";
        stage.Run();
        Assert.Contains("notes.txt → memo.txt", preview.Text, StringComparison.Ordinal);

        Press(stage, In<Button>(dialog, "FirstButton"));
        Assert.True(Until(stage, () => session.Files.Entries.Any(entry => entry.Name == "memo.txt")));
        Assert.Contains(session.Files.Entries, entry => entry.Name == ".bashrc");
    }

    // --- Baum der Ordner ---

    [AvaloniaFact]
    public void The_tree_follows_the_list_opens_with_the_arrow_keys_and_enter_goes_there()
    {
        using var stage = Connected(out var session);
        Choose(stage, Entry(stage.Window.Sftp.ViewMenuForTests().Items, nameof(FileAction.ShowTree)));
        Assert.True(stage.Shell.ShowDirectoryTree);
        var tree = stage.Find<ListBox>("TreeList", "SftpPane");
        Assert.True(tree.IsEffectivelyVisible);
        Assert.True(Until(stage, () => stage.Window.Sftp.TreeRows.Any(row => row.Node.Path == Home(session))));

        // Gewählt ist das angezeigte Verzeichnis; eine Sprachausgabe hört den Namen.
        var rows = stage.Window.Sftp.TreeRows;
        Assert.Equal(Home(session), ((DirectoryTreeRow)tree.SelectedItem!).Node.Path);
        Assert.Equal("/", rows[0].ToString());
        Assert.Equal(L.Get("TreeRowExpanded", "/", 1), AutomationProperties.GetName(tree.ContainerFromIndex(0)!));

        // Rechts klappt den Ordner auf, ein zweites Mal geht es hinein; Enter wechselt in das gewählte Verzeichnis.
        var home = ((DirectoryTreeRow)tree.SelectedItem!).Node;
        tree.ContainerFromIndex(tree.SelectedIndex)!.Focus();
        stage.Run();
        stage.Key(Key.Right);
        Assert.True(Until(stage, () => home.IsExpanded && stage.Window.Sftp.TreeRows.Any(row => row.Node.Name == "scripts")));
        stage.Key(Key.Right);
        Assert.True(Until(stage, () => ((DirectoryTreeRow?)tree.SelectedItem)?.Depth > rows.Single(row => row.Node == home).Depth));
        var scripts = stage.Window.Sftp.TreeRows.ToList().FindIndex(row => row.Node.Name == "scripts");
        tree.SelectedIndex = scripts;
        tree.ScrollIntoView(scripts);
        stage.Run();
        tree.ContainerFromIndex(scripts)!.Focus();
        stage.Run();
        stage.Key(Key.Enter);
        Assert.True(Until(stage, () => session.Files.CurrentPath.EndsWith("/scripts", StringComparison.Ordinal)));

        // Links geht zum Elternknoten, dann klappt es ihn zu.
        stage.Key(Key.Left);
        Assert.True(Until(stage, () => ((DirectoryTreeRow?)tree.SelectedItem)?.Node == home));
        stage.Key(Key.Left);
        Assert.True(Until(stage, () => !home.IsExpanded));
        var depth = stage.Window.Sftp.TreeRows.Single(row => row.Node == home).Depth;
        Assert.True(Until(stage, () => tree.ContainerFromIndex(tree.SelectedIndex) is { } container && AutomationProperties.GetName(container) == L.Get("TreeRowCollapsed", home.DisplayName, depth + 1)));
        stage.Key(Key.Right);
        Assert.True(Until(stage, () => home.IsExpanded));

        // Ausgeblendet: Wer im Baum stand, steht in der Liste.
        stage.Shell.ShowDirectoryTree = false;
        stage.Run();
        Assert.False(tree.IsVisible);
        Assert.True(Files(stage).IsKeyboardFocusWithin);
    }
}

/// <summary>Kleine PNG-Dateien für Tests: ein Punkt, im Kopf auf Wunsch eine andere Größe (mit passender Prüfsumme).</summary>
internal static class TestImages
{
    private const string OnePixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    public static byte[] Png(int width, int height)
    {
        var bytes = Convert.FromBase64String(OnePixel);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29), Crc(bytes.AsSpan(12, 17)));
        return bytes;
    }

    // CRC-32 wie in PNG (Polynom 0xEDB88320).
    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return crc ^ 0xFFFFFFFFu;
    }
}
