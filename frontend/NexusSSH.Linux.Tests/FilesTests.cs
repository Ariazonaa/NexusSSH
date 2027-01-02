using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Views;

namespace NexusSSH.Linux.Tests;

/// <summary>Der Dateibrowser, „Zwei Spalten“ und der untere Bereich im Hauptfenster, über den Beispieldaten.</summary>
public sealed class FilesTests
{
    private static WindowStage Connected(out SessionViewModel session, AppSettings? settings = null)
    {
        var stage = new WindowStage(tabs: 1, settings);
        session = stage.Connect(stage.Shell.Sessions[0]);
        stage.Run();

        // Im Heimatordner der Beispieldaten liegen notes.txt, scripts und .bashrc – gleich, wo der Server beginnt.
        _ = session.Files.NavigateToAsync(session.Profile.User == "root" ? "/root" : $"/home/{session.Profile.User}");
        stage.Run();
        return stage;
    }

    private static ListBox List(WindowStage stage, string pane = "SftpPane") => stage.Find<ListBox>("EntryList", pane);

    private static T In<T>(Control inside, string name) where T : Control
        => inside.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static void Press(WindowStage stage, Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
    }

    private static AppDialog? Dialog(WindowStage stage)
    {
        stage.Run();
        return stage.Test.Dialogs.Current;
    }

    // Wählt einen Eintrag der Liste und gibt seiner Zeile den Fokus.
    private static void Pick(WindowStage stage, ListBox list, Func<object, bool> which)
    {
        var item = list.Items.OfType<object>().First(which);
        list.SelectedItem = item;
        list.ScrollIntoView(item);
        stage.Run();
        list.ContainerFromItem(item)!.Focus();
        stage.Run();
    }

    private static Control? FocusedControl(WindowStage stage) => stage.Focused as Control;

    // Die Suche nach Ausgeschlossenem läuft neben der Oberfläche: so lange warten, höchstens fünf Sekunden.
    private static bool Until(WindowStage stage, Func<bool> done)
    {
        for (var tries = 0; tries < 500 && !done(); tries++)
        {
            stage.Run();
            Thread.Sleep(10);
        }

        return done();
    }

    [AvaloniaFact]
    public void The_files_stand_beside_the_terminal_two_columns_instead_of_it_and_nothing_under_the_settings()
    {
        using var stage = Connected(out _);
        Assert.True(stage.Shows("SftpPane"));
        Assert.True(stage.Window.Terminal!.IsEffectivelyVisible);

        Assert.True(stage.Shell.RunCommand("view.dualFiles"));
        stage.Run();
        Assert.True(stage.Shows("DualPane"));
        Assert.False(stage.Shows("SftpPane"));
        Assert.False(stage.Window.Terminal!.IsEffectivelyVisible);

        stage.Shell.IsBottomPanelVisible = true;
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        Assert.False(stage.Shows("DualPane"));
        Assert.False(stage.Shows("BottomPane"));
        Assert.True(stage.Shows("Settings"));
    }

    [AvaloniaFact]
    public void Enter_opens_a_folder_and_backspace_goes_up_again()
    {
        using var stage = Connected(out var session);
        var list = List(stage);
        var start = session.Files.CurrentPath;
        Pick(stage, list, item => item is RemoteEntry { Name: "scripts" });

        stage.Key(Key.Enter);
        Assert.EndsWith("/scripts", session.Files.CurrentPath, StringComparison.Ordinal);
        Assert.Contains(list.Items.OfType<RemoteEntry>(), entry => entry.Name == "deploy.sh");

        list.Focus();
        stage.Key(Key.Back);
        Assert.Equal(start, session.Files.CurrentPath);
    }

    [AvaloniaFact]
    public void The_folder_the_terminal_is_in_stands_out_until_the_shell_leaves_it()
    {
        using var stage = Connected(out var session);
        var list = List(stage);
        var home = session.Files.CurrentPath;
        string[] Marked() => [.. list.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Classes.Contains("here")).Select(text => ((RemoteEntry)text.DataContext!).Name)];
        Assert.Empty(Marked());

        stage.Shell.OnTerminalDirectory(session, home + "/scripts");
        stage.Run();
        Assert.Equal(["scripts"], Marked());
        var row = list.ContainerFromItem(list.Items.OfType<RemoteEntry>().First(entry => entry.Name == "scripts"))!;
        Assert.Equal(L.Get("SftpTerminalHere"), AutomationProperties.GetHelpText(row));

        // Die Liste geht hinein und wieder heraus: Ihre Zeilen entstehen neu oder werden wiederverwendet.
        _ = session.Files.NavigateToAsync(home + "/scripts");
        stage.Run();
        Assert.Empty(Marked());
        _ = session.Files.NavigateToAsync(home);
        stage.Run();
        Assert.Equal(["scripts"], Marked());

        stage.Shell.OnTerminalDirectory(session, home);
        stage.Run();
        Assert.Empty(Marked());
    }

    // Die Liste wird ersetzt (die Shell wechselt den Ordner, ein Server meldet sich): Wer in einer Zeile stand, steht danach in der
    // Liste – nie nirgends, sonst nähme das Terminal die Tasten.
    [AvaloniaFact]
    public void Replaced_entries_keep_the_focus_in_the_list()
    {
        using var stage = Connected(out var session);
        var list = List(stage);
        Pick(stage, list, item => item is RemoteEntry { Name: "notes.txt" });
        Assert.True(list.IsKeyboardFocusWithin);

        session.Files.RefreshCommand.Execute(null);
        stage.Run();

        Assert.True(list.IsKeyboardFocusWithin, $"focus: {FocusedControl(stage)}");
        Assert.False(stage.TerminalFocused);
    }

    // Umbenannt wird im Ordner, für den gefragt wurde. Ist die Sitzung unterdessen fort, geschieht nichts, und ein Dialog sagt es.
    [AvaloniaFact]
    public async Task Rename_asks_first_and_says_so_when_the_tab_went_away_meanwhile()
    {
        using var stage = Connected(out var session);
        var files = session.Files;
        var system = (MockRemoteFileSystem)files.FileSystem!;
        Pick(stage, List(stage), item => item is RemoteEntry { Name: "notes.txt" });

        stage.Key(Key.F2);
        var dialog = Assert.IsType<TextDialog>(Dialog(stage));
        Assert.Equal(L.Get("Rename"), dialog.Title);
        In<TextBox>(dialog, "Field").Text = "renamed.txt";

        stage.Shell.ConfirmClose = false;
        stage.Shell.CloseSession(session);
        Press(stage, In<Button>(dialog, "ConfirmButton"));

        var told = Assert.IsType<MessageDialog>(Dialog(stage));
        Assert.Equal("NexusSSH", told.Title);
        Assert.Contains(files.CurrentPath, In<TextBlock>(told, "Message").Text, StringComparison.Ordinal);
        told.Close();
        stage.Run();
        var listed = await system.ListAsync(files.CurrentPath);
        Assert.Contains(listed, entry => entry.Name == "notes.txt");
        Assert.DoesNotContain(listed, entry => entry.Name == "renamed.txt");
    }

    [AvaloniaFact]
    public void Rename_with_the_same_session_renames()
    {
        using var stage = Connected(out var session);
        Pick(stage, List(stage), item => item is RemoteEntry { Name: "notes.txt" });

        stage.Key(Key.F2);
        var dialog = Assert.IsType<TextDialog>(Dialog(stage));
        In<TextBox>(dialog, "Field").Text = "renamed.txt";
        Press(stage, In<Button>(dialog, "ConfirmButton"));
        stage.Run();

        Assert.Contains(session.Files.Entries, entry => entry.Name == "renamed.txt");
        Assert.True(List(stage).IsKeyboardFocusWithin || stage.Focused is TextBox, $"focus: {FocusedControl(stage)}");
        Assert.False(stage.TerminalFocused);
    }

    // Der Name kommt vom Server: Er steht im Dialog, der Titel des Fensters ist der der App.
    [AvaloniaFact]
    public void Delete_asks_with_the_name_inside_the_dialog_and_deletes_on_the_place_it_asked_for()
    {
        using var stage = Connected(out var session);
        Pick(stage, List(stage), item => item is RemoteEntry { Name: "notes.txt" });

        stage.Key(Key.Delete);
        var dialog = Assert.IsType<MessageDialog>(Dialog(stage));
        Assert.Equal("NexusSSH", dialog.Title);
        Assert.Contains("notes.txt", In<TextBlock>(dialog, "Heading").Text, StringComparison.Ordinal);
        Press(stage, In<Button>(dialog, "ConfirmButton"));
        stage.Run();

        // Gelöscht wird als Löschvorgang neben der Oberfläche (die Beispieldaten lassen sich dabei Zeit).
        Assert.True(Until(stage, () => !session.Files.Entries.Any(entry => entry.Name == "notes.txt")));
    }

    // Jede Aktion aus FileMenus steht an ihrem Platz – oder in der Liste dessen, was es unter Linux noch nicht gibt.
    [AvaloniaFact]
    public void Every_action_has_its_place_or_is_named_as_not_built()
    {
        using var stage = Connected(out _);
        Pick(stage, List(stage), item => item is RemoteEntry { Name: "notes.txt" });
        var sftp = stage.Window.Sftp;

        var toolbar = In<StackPanel>(sftp, "Toolbar").Children.OfType<Button>().Select(button => button.Tag as string).ToHashSet();
        Assert.All(FileMenus.Toolbar, action => Assert.Contains(action.ToString(), toolbar));

        static IEnumerable<string> Tags(IEnumerable<object?> items)
            => items.OfType<MenuItem>().SelectMany(item => (item.Tag is string tag ? [tag] : (IEnumerable<string>)[]).Concat(Tags(item.Items)));

        var view = Tags(sftp.ViewMenuForTests().Items).ToHashSet();
        Assert.All(FileMenus.ViewMenu.Where(action => !NotBuilt.LacksFile(action)), action => Assert.Contains(action.ToString(), view));
        var context = Tags(sftp.ContextMenuForTests().Items).ToHashSet();
        var shown = FileMenus.Context.Concat(FileMenus.More).Where(action => !NotBuilt.LacksFile(action) && FileMenus.IsShown(action, true, false));
        Assert.All(shown, action => Assert.Contains(action.ToString(), context));
        Assert.DoesNotContain(context.Concat(view), tag => Enum.TryParse<FileAction>(tag, out var action) && NotBuilt.LacksFile(action));
    }

    // Bis jemand wählt, kann ein Server die Sitzung beendet haben: Der Eintrag tut dann nichts und sagt es im Protokoll.
    [AvaloniaFact]
    public void A_menu_entry_for_a_tab_that_ended_meanwhile_does_nothing()
    {
        using var stage = Connected(out var session);
        stage.Open();
        stage.Shell.ActiveSession = session;
        stage.Run();
        Pick(stage, List(stage), item => item is RemoteEntry { Name: "notes.txt" });
        var menu = stage.Window.Sftp.ContextMenuForTests();
        var delete = menu.Items.OfType<MenuItem>().First(item => item.Tag as string == nameof(FileAction.Delete));

        stage.Shell.ConfirmClose = false;
        stage.Shell.CloseSession(session);
        stage.Run();
        delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        stage.Run();

        Assert.Null(stage.Test.Dialogs.Current);
        Assert.Contains(stage.Shell.Output, entry => entry.Text.Contains("t0", StringComparison.Ordinal) && entry.Severity == LogSeverity.Warning);
    }

    // Die Suche auf dem Server: Was getippt wird, bleibt im Feld; Esc schließt sie und führt in die Liste.
    [AvaloniaFact]
    public void The_search_field_keeps_what_is_typed_and_escape_leads_back_to_the_list()
    {
        using var stage = Connected(out var session);
        var sftp = stage.Window.Sftp;
        var item = Assert.IsType<MenuItem>(sftp.ViewMenuForTests().Items.OfType<MenuItem>().First(entry => entry.Tag as string == nameof(FileAction.Search)));
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        stage.Run();
        var box = In<TextBox>(sftp, "SearchFilesBox");
        Assert.True(session.Files.IsSearchOpen);
        Assert.True(box.IsFocused);

        stage.Type("deploy");
        Assert.Equal("deploy", box.Text);
        Assert.False(stage.TerminalFocused);

        stage.Key(Key.Escape);
        Assert.False(session.Files.IsSearchOpen);
        Assert.True(List(stage).IsKeyboardFocusWithin, $"focus: {FocusedControl(stage)}");
    }

    // --- Fragen auf dem Weg: sudo, Rechte, Einfügen, Senden, Löschen ---

    private static string Home(SessionViewModel session) => session.Profile.User == "root" ? "/root" : $"/home/{session.Profile.User}";

    private static RemoteEntry Entry(MockRemoteFileSystem system, string folder, string name) => system.List(folder).Single(entry => entry.Name == name);

    private static MenuItem MenuEntry(MenuFlyout menu, FileAction action)
        => menu.Items.OfType<MenuItem>().SelectMany(item => (IEnumerable<MenuItem>)[item, .. item.Items.OfType<MenuItem>()]).First(item => item.Tag as string == action.ToString());

    // Als root nur nach der Bestätigung; das Passwort fragt die App erst, wenn sudo es verlangt, und es bleibt nicht im Feld.
    [AvaloniaFact]
    public void Root_asks_first_then_for_the_sudo_password_and_works_with_it()
    {
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        system.SudoPassword = "pw";
        void Enter() => MenuEntry(stage.Window.Sftp.ViewMenuForTests(), FileAction.Root).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        Enter();
        Press(stage, In<Button>(Assert.IsType<MessageDialog>(Dialog(stage)), "ConfirmButton"));
        var asked = Assert.IsType<FormDialog>(Dialog(stage));
        var box = asked.GetVisualDescendants().OfType<SecretBox>().Single();
        Assert.False(In<Button>(asked, "FirstButton").IsEnabled);
        Press(stage, In<Button>(asked, "CancelButton"));
        Assert.False(system.IsElevated);
        Assert.True(string.IsNullOrEmpty(box.Text));

        Enter();
        Press(stage, In<Button>(Assert.IsType<MessageDialog>(Dialog(stage)), "ConfirmButton"));
        asked = Assert.IsType<FormDialog>(Dialog(stage));
        box = asked.GetVisualDescendants().OfType<SecretBox>().Single();
        box.Text = "pw";
        Press(stage, In<Button>(asked, "FirstButton"));

        Assert.True(Until(stage, () => session.Files.IsRoot));
        Assert.True(system.IsElevated);
        Assert.True(string.IsNullOrEmpty(box.Text));
    }

    // Die Rechte ändert der Dialog der Eigenschaften (Alt+Eingabe) – an dem Eintrag, für den er aufging, auch wenn die Liste
    // unterdessen woanders steht.
    [AvaloniaFact]
    public void The_properties_change_the_permissions_of_the_entry_they_were_opened_for()
    {
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        var home = Home(session);
        system.File($"{home}/scripts/notes.txt", 10, hoursAgo: 1);
        Pick(stage, List(stage), item => item is RemoteEntry { Name: "notes.txt" });

        stage.Key(Key.Enter, RawInputModifiers.Alt);
        var dialog = Assert.IsType<FormDialog>(Dialog(stage));
        var mode = dialog.GetVisualDescendants().OfType<TextBox>().First(box => AutomationProperties.GetName(box) == L.Get("ChangePermissionsLabel"));
        _ = session.Files.NavigateToAsync($"{home}/scripts");
        stage.Run();
        mode.Text = "600";
        Press(stage, In<Button>(dialog, "FirstButton"));

        Assert.True(Until(stage, () => Entry(system, home, "notes.txt").Permissions == Convert.ToInt32("600", 8)));
        Assert.NotEqual(Convert.ToInt32("600", 8), Entry(system, $"{home}/scripts", "notes.txt").Permissions);
    }

    // Einfügen auf einen Namen, den es schon gibt: abbrechen lässt alles, wie es ist; auslassen fügt nur das Übrige ein; überschreiben ersetzt.
    [AvaloniaFact]
    public void Paste_onto_names_that_are_there_asks_and_does_what_was_answered()
    {
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        var home = Home(session);
        system.File($"{home}/scripts/notes.txt", 10, hoursAgo: 1);
        var list = List(stage);
        list.SelectedItems!.Clear();
        foreach (var name in (string[])["notes.txt", ".profile"])
        {
            list.SelectedItems.Add(list.Items.OfType<RemoteEntry>().First(entry => entry.Name == name));
        }

        stage.Run();
        list.ContainerFromItem(list.SelectedItem!)!.Focus();
        stage.Key(Key.C, RawInputModifiers.Control);
        _ = session.Files.NavigateToAsync($"{home}/scripts");
        stage.Run();

        void Paste(string? button, bool profileThere = false)
        {
            Pick(stage, List(stage), item => item is RemoteEntry { Name: "deploy.sh" });
            stage.Key(Key.V, RawInputModifiers.Control);
            var dialog = Assert.IsType<FormDialog>(Dialog(stage));
            // Genannt wird, was am Ziel schon liegt – .profile erst, nachdem „Auslassen“ es dorthin gebracht hat.
            var expected = L.Get("OverwriteRemoteText", profileThere ? ".profile, notes.txt" : "notes.txt");
            Assert.Contains(expected, dialog.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? string.Empty));
            Press(stage, In<Button>(dialog, button ?? "CancelButton"));
            stage.Run();
        }

        Paste(null);
        Assert.Equal(10, Entry(system, $"{home}/scripts", "notes.txt").Size);
        Assert.DoesNotContain(system.List($"{home}/scripts"), entry => entry.Name == ".profile");

        Paste("SecondButton");
        Assert.True(Until(stage, () => system.List($"{home}/scripts").Any(entry => entry.Name == ".profile")));
        Assert.Equal(10, Entry(system, $"{home}/scripts", "notes.txt").Size);

        Paste("FirstButton", profileThere: true);
        Assert.True(Until(stage, () => Entry(system, $"{home}/scripts", "notes.txt").Size == 1_240));
    }

    // „Senden an“ einen anderen Server: Liegt dort schon etwas mit dem Namen, fragt die App; abgebrochen geht nichts los, sonst holt der
    // Weg über diesen Rechner die Datei vom ersten Server – aus dem Ordner, in dem gewählt wurde.
    [AvaloniaFact]
    public void Send_to_another_server_asks_about_names_there_and_sends_what_was_chosen()
    {
        using var stage = Connected(out var first);
        var second = stage.Connect(stage.Open());
        _ = second.Files.NavigateToAsync(Home(second));
        stage.Shell.ActiveSession = first;
        stage.Run();
        var system = (MockRemoteFileSystem)first.Files.FileSystem!;
        var home = Home(first);
        void Send()
        {
            Pick(stage, List(stage), item => item is RemoteEntry { Name: "notes.txt" });
            var menu = stage.Window.Sftp.ContextMenuForTests();
            var send = MenuEntry(menu, FileAction.SendToServer);
            var target = send.Items.OfType<MenuItem>().Single();
            Assert.Contains("t1", AutomationProperties.GetName(target) ?? target.Header?.ToString() ?? string.Empty, StringComparison.Ordinal);
            target.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }

        Send();
        Press(stage, In<Button>(Assert.IsType<FormDialog>(Dialog(stage)), "CancelButton"));
        Assert.DoesNotContain(system.Downloads, download => download.RemotePath == $"{home}/notes.txt");

        Send();
        var asked = Assert.IsType<FormDialog>(Dialog(stage));
        _ = first.Files.NavigateToAsync($"{home}/scripts");
        stage.Run();
        Press(stage, In<Button>(asked, "FirstButton"));

        Assert.True(Until(stage, () => system.Downloads.Any(download => download.RemotePath == $"{home}/notes.txt")));
        Assert.DoesNotContain(system.Downloads, download => download.RemotePath.StartsWith($"{home}/scripts/", StringComparison.Ordinal));
    }

    // Steht die Liste woanders, während die Frage offen ist, gilt das Löschen dem Eintrag, für den gefragt wurde – nicht einem gleichen
    // Namen im Ordner, der jetzt zu sehen ist.
    [AvaloniaFact]
    public void Delete_after_the_list_moved_on_deletes_where_it_was_asked()
    {
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        var home = Home(session);
        system.File($"{home}/scripts/notes.txt", 10, hoursAgo: 1);
        Pick(stage, List(stage), item => item is RemoteEntry { Name: "notes.txt" });

        stage.Key(Key.Delete);
        var dialog = Assert.IsType<MessageDialog>(Dialog(stage));
        _ = session.Files.NavigateToAsync($"{home}/scripts");
        stage.Run();
        Press(stage, In<Button>(dialog, "ConfirmButton"));

        Assert.True(Until(stage, () => !system.List(home).Any(entry => entry.Name == "notes.txt")));
        Assert.Contains(system.List($"{home}/scripts"), entry => entry.Name == "notes.txt");
        Assert.Equal($"{home}/scripts", session.Files.CurrentPath);
    }

    // --- Zwei Spalten ---

    [AvaloniaFact]
    public void Two_columns_upload_from_here_and_download_to_here_into_the_folders_asked_for()
    {
        using var stage = Connected(out var session);
        var local = Path.Combine(stage.Test.Folder.Path, "local");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "fresh.txt"), "x");
        stage.Shell.Local.NavigateTo(local);
        stage.Shell.IsDualFiles = true;
        stage.Run();
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        var dual = stage.Window.Dual!;

        Pick(stage, List(stage, "LocalPane"), item => item is LocalEntry { Name: "fresh.txt" });
        Press(stage, In<Button>(dual.Local, "UploadButton"));
        Assert.True(Until(stage, () => system.Uploads.Any(upload => upload.LocalPath == Path.Combine(local, "fresh.txt") && upload.RemoteDirectory == session.Files.CurrentPath)));

        Pick(stage, List(stage, "DualRemotePane"), item => item is RemoteEntry { Name: "notes.txt" });
        Press(stage, In<Button>(dual.Local, "DownloadButton"));
        Assert.True(Until(stage, () => system.Downloads.Any(download => download.RemotePath.EndsWith("/notes.txt", StringComparison.Ordinal) && download.LocalDirectory == local)));
    }

    // Liegt am Ziel schon etwas mit dem Namen, fragt die App einmal für alles; abgebrochen geht nichts los.
    [AvaloniaFact]
    public void An_upload_onto_a_name_that_is_there_asks_first()
    {
        using var stage = Connected(out var session);
        var local = Path.Combine(stage.Test.Folder.Path, "notes.txt");
        File.WriteAllText(local, "x");
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        stage.Window.Files.PickFiles = (_, _) => Task.FromResult<IReadOnlyList<string>>([local]);

        Press(stage, In<Button>(stage.Window.Sftp, "UploadButton"));
        var dialog = Assert.IsType<FormDialog>(Dialog(stage));
        Assert.Equal("NexusSSH", dialog.Title);
        Press(stage, In<Button>(dialog, "CancelButton"));

        Assert.DoesNotContain(system.Uploads, upload => upload.LocalPath == local);
    }

    // Was sich nicht lesen lässt, ist ein Satz über der Liste, kein Absturz; die Liste bleibt, wo sie war.
    [AvaloniaFact]
    public void A_folder_that_cannot_be_read_is_a_sentence_and_the_list_stays()
    {
        using var stage = Connected(out _);
        var before = stage.Shell.Local.CurrentPath;
        var file = Path.Combine(stage.Test.Folder.Path, "plain");
        File.WriteAllText(file, "x");
        stage.Shell.IsDualFiles = true;
        stage.Run();

        Assert.False(stage.Shell.Local.NavigateTo(Path.Combine(file, "below")));
        stage.Run();

        Assert.Equal(before, stage.Shell.Local.CurrentPath);
        Assert.True(stage.Find<TextBlock>("ErrorText", "LocalPane").IsEffectivelyVisible);
        Assert.False(string.IsNullOrEmpty(stage.Find<TextBlock>("ErrorText", "LocalPane").Text));
    }

    // --- Unterer Bereich ---

    [AvaloniaFact]
    public void The_pills_below_show_and_hide_the_bottom_panel_with_their_tab()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.IsBottomPanelVisible = false;
        stage.Run();

        stage.Click(stage.Find<Button>("TransfersPill"));
        Assert.True(stage.Shows("BottomPane"));
        Assert.Equal(BottomTab.Transfers, stage.Window.Bottom.Tab);
        Assert.True(stage.Shows("TransfersList"));
        Assert.InRange(stage.Window.Bottom.Bounds.Height, 100, 1000);

        stage.Click(stage.Find<Button>("TransfersPill"));
        Assert.False(stage.Shows("BottomPane"));

        stage.Shell.Log("bad\u001b[2J thing", LogSeverity.Warning);
        stage.Run();
        stage.Click(stage.Find<Button>("ProblemsPill"));
        Assert.True(stage.Shows("BottomPane"));
        Assert.Equal(BottomTab.Problems, stage.Window.Bottom.Tab);
        var text = stage.Find<ListBox>("ProblemsList").GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text ?? string.Empty).First(line => line.Contains("thing", StringComparison.Ordinal));
        Assert.DoesNotContain(text, character => character == '\u001b');

        Press(stage, stage.Find<Button>("ClearButton"));
        Assert.Equal(0, stage.Shell.ProblemCount);
    }

    // „Fertige entfernen“ nimmt Zeilen weg; wer in einer stand, bleibt im Bereich und tippt nicht ins Terminal.
    [AvaloniaFact]
    public void A_transfer_row_that_goes_leaves_the_focus_in_the_panel()
    {
        using var stage = Connected(out _);
        stage.Shell.ShowTransfers();
        stage.Run();
        var list = stage.Find<ListBox>("TransfersList");
        Assert.NotEmpty(stage.Shell.Transfers.Items);
        Pick(stage, list, _ => true);
        Assert.True(list.IsKeyboardFocusWithin);

        Press(stage, stage.Find<Button>("ClearButton"));
        stage.Run();

        Assert.True(stage.Window.Bottom.IsKeyboardFocusWithin, $"focus: {FocusedControl(stage)}");
        Assert.False(stage.TerminalFocused);
    }

    // Was gerade hochgeladen wird, soll man sehen, ohne zu blättern – auch wenn der Reiter erst danach aufgeht.
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void New_uploads_scroll_the_transfers_to_the_first_of_them(bool shownBefore)
    {
        using var stage = Connected(out _);
        var queue = (MockTransferQueue)stage.Test.Backend.Transfers;
        for (var i = 0; i < 60; i++)
        {
            queue.Add($"old{i}.bin", "web01", TransferDirection.Download, 1000);
        }

        if (shownBefore)
        {
            stage.Shell.ShowTransfers();
        }

        stage.Run();
        for (var i = 0; i < 40; i++)
        {
            queue.Add($"new{i}.bin", "web01", TransferDirection.Upload, 1000);
        }

        stage.Run();
        stage.Shell.ShowTransfers();
        stage.Run();

        var list = stage.Find<ListBox>("TransfersList");
        var visible = list.GetRealizedContainers()
            .Select(row => (Row: row, At: row.TranslatePoint(default, list)!.Value.Y))
            .Where(row => row.At >= -1 && row.At + row.Row.Bounds.Height <= list.Bounds.Height + 1)
            .OrderBy(row => row.At)
            .Select(row => ((TransferItemViewModel)row.Row.DataContext!).FileName).ToList();
        Assert.Equal("new0.bin", visible.FirstOrDefault());
    }

    // Eine Sprachausgabe liest an der Zeile, was mit dem Transfer ist, und erfährt jeden neuen Zustand – nicht jedes Prozent: Das liest sie
    // am Balken, der seinen Wert meldet. Warum er scheiterte, steht in der Beschreibung der Zeile.
    [AvaloniaFact]
    public void A_transfer_row_reads_its_state_and_tells_each_new_one_but_not_each_percent()
    {
        using var stage = Connected(out _);
        var queue = (MockTransferQueue)stage.Test.Backend.Transfers;
        stage.Shell.Transfers.ClearFinished();
        var id = queue.Add("report.pdf", "web01", TransferDirection.Upload, 1000);
        stage.Shell.ShowTransfers();
        stage.Run();
        var list = stage.Find<ListBox>("TransfersList");
        var row = list.ContainerFromIndex(list.Items.Count - 1)!;
        var peer = WindowStage.Peer(row);
        List<string?> told = [];
        peer.PropertyChanged += (_, e) =>
        {
            if (e.Property == AutomationElementIdentifiers.NameProperty)
            {
                told.Add(peer.GetName());
            }
        };
        Assert.Equal("report.pdf, web01, Upload queued", peer.GetName());

        queue.Advance();
        stage.Run();
        Assert.Equal("report.pdf, web01, Uploading", peer.GetName());
        Assert.Equal(["report.pdf, web01, Uploading"], told);

        queue.Advance();
        queue.Advance();
        stage.Run();
        var bar = row.GetVisualDescendants().OfType<ProgressBar>().Single();
        var value = WindowStage.Peer(bar).GetProvider<Avalonia.Automation.Provider.IRangeValueProvider>();
        Assert.Equal(4, value!.Value, 0.01);
        Assert.Equal("Progress: report.pdf", WindowStage.Peer(bar).GetName());
        Assert.Single(told);

        queue.Pause(id);
        stage.Run();
        Assert.Equal("report.pdf, web01, Paused", told[^1]);

        queue.Retry(id);
        queue.Advance();
        queue.Fail(id, "permission denied: /srv/report.pdf");
        stage.Run();
        Assert.Equal("report.pdf, web01, Failed", told[^1]);
        Assert.Contains("ermission", AutomationProperties.GetHelpText(row), StringComparison.Ordinal);

        queue.Retry(id);
        queue.Complete(id);
        stage.Run();
        Assert.Equal("report.pdf, web01, Completed", told[^1]);
        Assert.Equal("report.pdf, web01, Completed", peer.GetName());
    }

    // Hinweise, Töne und Glocke hat das Fenster, sobald die App sie ihm gibt (App.Open → Attend): Ihre Einstellungen stehen wieder da.
    [AvaloniaFact]
    public void The_window_listens_to_what_the_notice_and_sound_settings_drive()
    {
        using var stage = Connected(out _);
        stage.Window.Attend(new Controls.DesktopAttention(stage.Test.Front, stage.Window, (_, _) => Task.CompletedTask, _ => { }), notifyAndSound: true);
        string[] events = ["AttentionRequested", "BellRang", "SoundRequested"];
        foreach (var name in events)
        {
            var field = typeof(ShellViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.NotNull(field.GetValue(stage.Shell));
        }

        Assert.DoesNotContain(NotBuilt.Settings, key => key is "Notifications" or "TerminalNotices" or "BellSound" or "BellTaskbar" || key.StartsWith("Sound", StringComparison.Ordinal));
    }

    // --- Was sich ausblendet, nimmt den Fokus nicht mit ---

    // Nie nirgends und nie im Terminal: Was danach getippt wird (F2, Entf), gälte sonst einer Shell.
    private static void FocusStaysIn(WindowStage stage, Control where)
    {
        Assert.True(where.IsKeyboardFocusWithin, $"focus: {FocusedControl(stage)}");
        Assert.False(stage.TerminalFocused);
    }

    private static Button RowButton(WindowStage stage, string kind)
        => stage.Find<ListBox>("TransfersList").GetVisualDescendants().OfType<Button>().First(button => button.Classes.Contains(kind) && button.IsEffectivelyVisible);

    [AvaloniaFact]
    public void Closing_the_error_with_the_keyboard_leaves_the_focus_in_the_list()
    {
        using var stage = Connected(out var session);
        _ = session.Files.GoToAsync("/there/is/nothing");
        stage.Run();
        Assert.NotNull(session.Files.Error);
        stage.Find<Button>("DismissErrorButton", "SftpPane").Focus();

        stage.Key(Key.Space);

        Assert.Null(session.Files.Error);
        FocusStaysIn(stage, List(stage));
    }

    // Ein anderer Tab: Hat dort die Suche nicht offen, verschwindet das Feld, in dem der Benutzer stand.
    [AvaloniaFact]
    public void A_field_that_goes_with_the_switch_to_another_tab_leaves_the_focus_in_the_list()
    {
        using var stage = Connected(out var first);
        var second = stage.Connect(stage.Open());
        stage.Shell.ActiveSession = second;
        stage.Run();
        second.Files.OpenSearch();
        stage.Run();
        stage.Find<TextBox>("SearchFilesBox", "SftpPane").Focus();
        stage.Type("dep");

        stage.Shell.ActiveSession = first;
        stage.Run();

        Assert.False(first.Files.IsSearchOpen);
        FocusStaysIn(stage, List(stage));
    }

    // Abbrechen und Wiederholen blenden sich mit ihrem Klick aus; der Fokus bleibt in der Liste der Transfers.
    [AvaloniaFact]
    public void Cancel_and_retry_in_a_transfer_row_leave_the_focus_in_the_list()
    {
        using var stage = Connected(out var session);
        var local = Path.Combine(stage.Test.Folder.Path, "row.bin");
        File.WriteAllText(local, "x");

        // Die Beispieldaten haben schon Zeilen; die neue stünde unter ihnen außer Sicht.
        stage.Shell.Transfers.ClearFinished();
        session.Files.Upload([local]);
        stage.Shell.ShowTransfers();
        stage.Run();
        var list = stage.Find<ListBox>("TransfersList");

        RowButton(stage, "cancel").Focus();
        stage.Key(Key.Space);
        FocusStaysIn(stage, list);

        RowButton(stage, "retry").Focus();
        stage.Key(Key.Space);
        FocusStaysIn(stage, list);
    }

    [AvaloniaFact]
    public void Cancelling_a_deletion_leaves_the_focus_in_the_panel()
    {
        using var stage = Connected(out var session);
        stage.Shell.ShowTransfers();
        stage.Run();
        Pick(stage, List(stage), item => item is RemoteEntry { Name: "app" });
        stage.Key(Key.Delete);
        Press(stage, In<Button>(Dialog(stage)!, "ConfirmButton"));
        Assert.True(Until(stage, () => stage.Shell.Transfers.Deletions.Any(deletion => deletion.CanCancel)));
        var cancel = stage.Find<ItemsControl>("DeletionsList").GetVisualDescendants().OfType<Button>().First(button => button.IsEffectivelyVisible);
        cancel.Focus();

        stage.Key(Key.Space);

        Assert.True(Until(stage, () => !cancel.IsEffectivelyVisible));
        FocusStaysIn(stage, stage.Window.Bottom);
    }

    // Wie unter Windows: Die Frage nach Vorhandenem geht mit dem Fokus auf „Abbrechen“ auf.
    [AvaloniaFact]
    public void The_question_about_existing_files_opens_on_cancel()
    {
        using var stage = Connected(out _);
        var local = Path.Combine(stage.Test.Folder.Path, "notes.txt");
        File.WriteAllText(local, "x");
        stage.Window.Files.PickFiles = (_, _) => Task.FromResult<IReadOnlyList<string>>([local]);

        Press(stage, In<Button>(stage.Window.Sftp, "UploadButton"));
        var dialog = Assert.IsType<FormDialog>(Dialog(stage));

        Assert.Same(In<Button>(dialog, "CancelButton"), dialog.FocusManager?.GetFocusedElement());
        Assert.True(In<Button>(dialog, "CancelButton").IsDefault);
        Assert.False(In<Button>(dialog, "FirstButton").IsDefault);
    }

    // Die Leiste und „Zwei Spalten“ zeigen denselben Dateibrowser: Gesucht wird nur einmal, von der Ansicht, die zu sehen ist.
    [AvaloniaFact]
    public void Two_views_of_one_browser_search_the_server_once()
    {
        using var stage = Connected(out var session);
        stage.Shell.IsDualFiles = true;
        stage.Run();
        session.Files.OpenSearch();
        stage.Run();
        stage.Find<TextBox>("SearchFilesBox", "DualRemotePane").Focus();

        stage.Type("dep");

        Assert.True(stage.Window.Dual!.Remote.IsSearchWaiting);
        Assert.False(stage.Window.Sftp.IsSearchWaiting);
    }

    // Eine hängende Zwischenablage darf „Pfad kopieren“ nicht unbegrenzt aufhalten.
    [AvaloniaFact]
    public async Task Copying_a_path_gives_up_when_the_clipboard_hangs()
    {
        using var stage = new WindowStage(tabs: 0);
        var stalled = new TaskCompletionSource();
        var copied = await FilesUi.CopyAsync(stage.Window, "/etc/hosts", TimeSpan.FromMilliseconds(50), _ => stalled.Task)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(copied);

        DataTransfer? received = null;
        var ok = await FilesUi.CopyAsync(
                stage.Window,
                "/etc/hosts",
                TimeSpan.FromSeconds(5),
                data =>
                {
                    received = data;
                    return Task.CompletedTask;
                })
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(ok);
        Assert.NotNull(received);
    }
}
