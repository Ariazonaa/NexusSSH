using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Views;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Die Verwaltung auf der Startseite (Seitenleiste, Tunnel, Schlüssel, Identitäten, bekannte Server, Abgleiche, Übersicht, Snippets) und die
/// Snippets neben dem Terminal: Jede Seite geht auf und zeigt ihre Liste aus den Beispieldaten; was die Linux-Oberfläche selbst tut
/// (Fokus, Schalter, Fragen vor dem Löschen), wird bedient wie von einem Benutzer.
/// </summary>
public sealed class ManageTests
{
    private static T Page<T>(WindowStage stage) where T : Control => stage.Window.GetVisualDescendants().OfType<T>().Single();

    private static List<T> Named<T>(Control inside, string name) where T : Control
        => [.. inside.GetVisualDescendants().OfType<T>().Where(control => control.Name == name && control.IsEffectivelyVisible)];

    private static T In<T>(Control inside, string name) where T : Control
        => inside.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static string NameOf(Control control) => WindowStage.Peer(control).GetName();

    private static void Press(WindowStage stage, Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
    }

    private static T Dialog<T>(WindowStage stage) where T : AppDialog
    {
        stage.Run();
        return Assert.IsType<T>(stage.Test.Dialogs.Current);
    }

    private static void Choose(WindowStage stage, string entry)
    {
        var item = stage.Menu!.Items.OfType<MenuItem>().Single(candidate => AutomationProperties.GetName(candidate) == entry);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        stage.Menu.Hide();
        stage.Run();
    }

    private static bool FocusIn(WindowStage stage, Control area) => stage.Focused is Visual focused && (ReferenceEquals(focused, area) || area.IsVisualAncestorOf(focused));

    private static void Show(WindowStage stage, HomePage page)
    {
        stage.Shell.ShowHome(page);
        stage.Run();
    }

    // --- Seitenleiste ---

    [AvaloniaFact]
    public void The_sidebar_shows_each_page_and_more_folds_out_the_last_three()
    {
        using var stage = new WindowStage(tabs: 0);
        var nav = stage.Find<ListBox>("HomeNav");
        var sub = new[] { "SyncsEntry", "KnownHostsEntry", "OverviewEntry" };

        Assert.True(stage.Shows("ServersPage"));
        Assert.All(sub, name => Assert.False(stage.Find<ListBoxItem>(name).IsVisible));

        nav.SelectedIndex = (int)HomeEntry.Tunnels;
        stage.Run();
        Assert.Equal(HomePage.Tunnels, stage.Shell.HomePage);
        Assert.True(stage.Shows("TunnelsPage"));
        Assert.False(stage.Shows("ServersPage"));

        // „Mehr“ ist kein Ziel: Es klappt auf, die Seite bleibt.
        nav.SelectedIndex = (int)HomeEntry.More;
        stage.Run();
        Assert.Equal(HomePage.Tunnels, stage.Shell.HomePage);
        Assert.All(sub, name => Assert.True(stage.Find<ListBoxItem>(name).IsVisible));
        Assert.Equal((int)HomeEntry.Tunnels, nav.SelectedIndex);

        nav.SelectedIndex = (int)HomeEntry.Overview;
        stage.Run();
        Assert.True(stage.Shows("OverviewPage"));
        Assert.True(stage.Shell.IsOverviewShown);

        // Eine Seite unter „Mehr“ über die Palette: Es klappt von selbst auf, und ihr Eintrag ist gewählt.
        stage.Shell.IsHomeMoreOpen = false;
        stage.Shell.RunCommand("home.knownHosts");
        stage.Run();
        Assert.True(stage.Find<ListBoxItem>("KnownHostsEntry").IsVisible);
        Assert.Equal((int)HomeEntry.KnownHosts, nav.SelectedIndex);
        Assert.True(stage.Shows("KnownHostsPage"));
    }

    [AvaloniaFact]
    public void Keys_and_identities_share_an_entry_and_the_switch_on_top_chooses_the_half()
    {
        using var stage = new WindowStage(tabs: 0);
        Show(stage, HomePage.Keys);
        var keys = stage.Find<ToggleButton>("KeysToggle");
        var identities = stage.Find<ToggleButton>("IdentitiesToggle");
        Assert.True(keys.IsChecked);
        Assert.True(stage.Shows("KeysPage"));

        identities.IsChecked = true;
        stage.Run();
        Assert.Equal(HomePage.Identities, stage.Shell.HomePage);
        Assert.True(stage.Shows("IdentitiesPage"));
        Assert.False(keys.IsChecked);

        // Der gewählte lässt sich nicht ausschalten: Es bleibt die Hälfte, die offen ist.
        identities.IsChecked = false;
        stage.Run();
        Assert.True(identities.IsChecked);
        Assert.Equal(HomePage.Identities, stage.Shell.HomePage);
    }

    // Aus der Palette heraus: Die Seite ist zu sehen, und wer sie verlangt hat, steht auf ihr – nicht bei den Reitern, wohin der Fokus
    // ginge, weil das Terminal weicht.
    [AvaloniaFact]
    public void A_page_chosen_in_the_palette_takes_the_focus()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Shell.RunCommand("view.palette");
        stage.Run();
        stage.Type(">" + L.Get("CmdTunnels"));
        stage.Key(Key.Enter);

        Assert.Null(stage.Shell.ActiveSession);
        Assert.True(stage.Shows("TunnelsPage"));
        Assert.Same(stage.Find<Button>("AddTunnelButton"), stage.Focused);
        Assert.Equal((int)HomeEntry.Tunnels, stage.Find<ListBox>("HomeNav").SelectedIndex);
    }

    // Das Kürzel kommt aus dem Terminal (die Seite meldet es): Es gilt wie im übrigen Fenster, und wer die Seite verlangt hat, steht auf ihr –
    // nicht auf dem Terminal, das eben verschwand.
    [AvaloniaFact]
    public void A_page_asked_for_from_the_terminal_takes_the_focus()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Shell.FocusTerminal();
        stage.Run();
        Assert.True(stage.TerminalFocused);

        stage.Shortcut("home.tunnels");
        stage.Run();

        Assert.True(stage.Shows("TunnelsPage"));
        Assert.Same(stage.Find<Button>("AddTunnelButton"), stage.Focused);
    }

    // Unter einem Dialog – auch zwischen zweien (Host-Schlüssel, dann Passwort) – nimmt keine Seite den Fokus, auch nicht etwas später: Was für
    // den Dialog getippt wird, landete sonst dort.
    [AvaloniaTheory]
    [InlineData("page")]
    [InlineData("snippet")]
    public void Under_a_dialog_no_page_takes_the_focus_later(string what)
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.SetSnippets([new Snippet("logs", "journalctl -f", true)]);
        Show(stage, HomePage.Tunnels);
        Assert.True(stage.Find<Button>("AddTunnelButton").Focus());
        using (WindowLock.Hold(stage.Window))
        {
            if (what == "page")
            {
                Show(stage, HomePage.Keys);
            }
            else
            {
                stage.Shell.EditSnippet(stage.Shell.Snippets[0]);
            }

            stage.Run();
            Control shown = what == "page" ? Page<KeysView>(stage) : Page<SnippetsView>(stage);
            Assert.True(shown.IsEffectivelyVisible);
            Assert.False(FocusIn(stage, shown));
        }
    }

    // Über dem Betrachter einer Datei: Die Seite der Startseite aus der Palette schließt ihn, sonst bliebe die Startseite verdeckt.
    [AvaloniaFact]
    public void A_home_page_chosen_over_the_viewer_uncovers_the_start_page()
    {
        using var stage = new WindowStage(tabs: 1);
        var session = stage.Connect(stage.Shell.Sessions[0]);
        _ = session.Files.NavigateToAsync($"/home/{session.Profile.User}");
        stage.Run();
        stage.Shell.OpenViewer(session, session.Files.Entries.First(entry => !entry.IsDirectory));
        stage.Run();
        Assert.True(stage.Shows("ViewerPage"));

        stage.Shell.RunCommand("view.palette");
        stage.Run();
        stage.Type(">" + L.Get("CmdTunnels"));
        stage.Key(Key.Enter);

        Assert.Null(stage.Shell.Viewer);
        Assert.False(stage.Shows("ViewerPage"));
        Assert.True(stage.Shows("TunnelsPage"));
        Assert.Same(stage.Find<Button>("AddTunnelButton"), stage.Focused);
    }

    // --- Tunnel ---

    [AvaloniaFact]
    public void The_tunnels_page_lists_every_tunnel_and_its_switch_waits_for_a_connection()
    {
        using var stage = new WindowStage(tabs: 0);
        Show(stage, HomePage.Tunnels);
        var page = Page<TunnelsView>(stage);

        var switches = Named<CheckBox>(page, "TunnelSwitch");
        Assert.Equal(stage.Shell.Tunnels.Count, switches.Count);
        Assert.Equal(2, switches.Count);
        Assert.All(switches, box => Assert.False(box.IsEffectivelyEnabled));
        Assert.Equal(L.Get("TunnelSwitch", "PostgreSQL"), NameOf(switches[0]));
        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "PostgreSQL");
        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == L.Get("TunnelNoConnection"));
        Assert.False(In<TextBlock>(page, "TunnelsEmptyText").IsVisible);

        // Mit einer Verbindung zum Server lässt er sich schalten; der Tunnel, der nicht mitstarten soll, steht danach.
        var database = stage.Shell.Profiles.Single(profile => profile.Name == "database01");
        var session = stage.Shell.OpenSession(database);
        stage.Connect(session);
        Show(stage, HomePage.Tunnels);
        var socks = Named<CheckBox>(page, "TunnelSwitch")[1];
        Assert.True(socks.IsEffectivelyEnabled);
        Assert.False(socks.IsChecked);
        socks.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        stage.Run();
        Assert.True(stage.Shell.Tunnels[1].IsListening);
        Assert.True(Named<CheckBox>(page, "TunnelSwitch")[1].IsChecked);
    }

    [AvaloniaFact]
    public void A_tunnel_is_deleted_from_its_menu_after_asking_and_the_focus_stays_on_the_page()
    {
        using var stage = new WindowStage(tabs: 0);
        Show(stage, HomePage.Tunnels);
        var page = Page<TunnelsView>(stage);
        var more = Named<Button>(page, "TunnelMore")[0];
        more.Focus();
        Press(stage, more);

        Assert.NotNull(stage.Menu);
        Assert.Equal([L.Get("TunnelEdit"), L.Get("TunnelDelete")], WindowStage.Names(stage.Menu));
        Choose(stage, L.Get("TunnelDelete"));
        Press(stage, In<Button>(Dialog<MessageDialog>(stage), "CancelButton"));
        Assert.Equal(2, stage.Shell.Tunnels.Count);

        more.Focus();
        Press(stage, more);
        Choose(stage, L.Get("TunnelDelete"));
        Press(stage, In<Button>(Dialog<MessageDialog>(stage), "ConfirmButton"));
        stage.Run();

        Assert.Single(stage.Shell.Tunnels);
        Assert.Single(Named<CheckBox>(page, "TunnelSwitch"));
        Assert.True(FocusIn(stage, page) || FocusIn(stage, stage.Find<ListBox>("HomeNav")));
    }

    [AvaloniaFact]
    public void A_new_tunnel_needs_a_port_and_is_saved_with_the_server_chosen()
    {
        using var stage = new WindowStage(tabs: 0);
        Show(stage, HomePage.Tunnels);
        Press(stage, stage.Find<Button>("AddTunnelButton"));

        var dialog = Dialog<FormDialog>(stage);
        var save = In<Button>(dialog, "FirstButton");
        Assert.False(save.IsEnabled);
        var ports = dialog.GetVisualDescendants().OfType<NumericUpDown>().ToList();
        ports[0].Value = 8080;
        dialog.GetVisualDescendants().OfType<TextBox>().First(box => box.PlaceholderText == "127.0.0.1").Text = "127.0.0.1";
        ports[1].Value = 80;
        stage.Run();
        Assert.True(save.IsEnabled);
        Press(stage, save);

        var added = Assert.Single(stage.Shell.Tunnels, row => row.Tunnel.ListenPort == 8080);
        Assert.Equal(stage.Shell.TunnelServers[0].Id, added.Profile.Id);
    }

    // Der Kern nimmt die Bitte an, der Tunnel kommt aber nicht zustande (der Port ist belegt): Das Kästchen ist danach wieder leer, und
    // die Zeile sagt, warum.
    [AvaloniaFact]
    public void A_tunnel_that_fails_to_start_unticks_its_box_again()
    {
        using var stage = new WindowStage(tabs: 0);
        var database = stage.Shell.Profiles.Single(profile => profile.Name == "database01");
        Assert.True(stage.Shell.SaveTunnel(database, new ProfileTunnel(string.Empty, TunnelKind.Dynamic, "taken", MockBackend.TakenTunnelPort, Auto: false)));
        stage.Connect(stage.Shell.OpenSession(database));
        Show(stage, HomePage.Tunnels);
        var page = Page<TunnelsView>(stage);
        var row = stage.Shell.Tunnels.Single(tunnel => tunnel.Name == "taken");
        var box = Named<CheckBox>(page, "TunnelSwitch").Single(candidate => ReferenceEquals(candidate.Tag, row));
        Assert.True(box.IsEffectivelyEnabled);

        box.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        stage.Run();

        Assert.True(row.HasFailed);
        Assert.False(box.IsChecked);
        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == row.StateText);
    }

    // --- Dialoge, die arbeiten, bevor sie zugehen ---

    // Die Passphrase: Während der Kern rechnet, startet kein zweiter Versuch, auch wenn jemand tippt; ein Fehler lässt den Dialog mit dem
    // Satz offen, und der Knopf bleibt gesperrt, solange die Eingaben nicht taugen – sonst bekäme der Schlüssel eine Passphrase, die
    // niemand zweimal getippt hat.
    [AvaloniaFact]
    public void A_dialog_that_works_starts_once_keeps_its_error_and_waits_for_valid_input()
    {
        using var stage = new WindowStage(tabs: 0);
        var key = stage.Shell.KeyFiles.Count > 0 ? stage.Shell.KeyFiles.First(file => file.IsEncrypted) : null;
        key ??= new KeyFile("~/.ssh/id_test", "id_test", KeyFormat.OpenSsh, "ssh-ed25519", 256, "SHA256:x", string.Empty, true, string.Empty);
        List<(string? Old, string? New)> applied = [];
        var answer = new TaskCompletionSource<string?>();
        var shown = stage.Test.Dialogs.ChangeKeyPassphraseAsync(stage.Window, key, (old, fresh) =>
        {
            applied.Add((old, fresh));
            return answer.Task;
        });
        var dialog = Dialog<FormDialog>(stage);
        var apply = In<Button>(dialog, "FirstButton");
        var (current, next, repeat) = dialog.GetVisualDescendants().OfType<SecretBox>().ToList() switch
        {
            [var a, var b, var c] => (a, b, c),
            var other => throw new InvalidOperationException($"{other.Count} fields"),
        };

        current.Text = "old";
        next.Text = "new";
        repeat.Text = "new";
        stage.Run();
        Assert.True(apply.IsEnabled);
        Press(stage, apply);
        Assert.Single(applied);
        Assert.False(apply.IsEnabled);
        Press(stage, apply);
        Assert.Single(applied);

        // Getippt, während er rechnet: Der Knopf bleibt gesperrt, Enter und ein zweiter Druck starten nichts.
        repeat.Text = "newer";
        stage.Run();
        Assert.False(apply.IsEnabled);
        repeat.Focus();
        dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        dialog.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        stage.Run();
        Press(stage, apply);
        Assert.Single(applied);

        // Der Kern sagt nein: Der Dialog bleibt offen und sagt es; mit Eingaben, die nicht zueinander passen, bleibt der Knopf gesperrt.
        answer.SetResult("wrong passphrase");
        stage.Run();
        Assert.Same(dialog, stage.Test.Dialogs.Current);
        Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text is { Text: "wrong passphrase", IsEffectivelyVisible: true });
        Assert.False(apply.IsEnabled);
        Assert.False(shown.IsCompleted);

        // Passt es wieder, geht es weiter – mit dem, was jetzt dasteht.
        answer = new TaskCompletionSource<string?>();
        repeat.Text = "new";
        stage.Run();
        Assert.True(apply.IsEnabled);
        Press(stage, apply);
        answer.SetResult(null);
        stage.Run();
        Assert.Equal([("old", "new"), ("old", "new")], applied);
        Assert.True(shown.IsCompleted);
        Assert.True(shown.Result);
    }

    // --- Schlüssel, bekannte Server, Identitäten ---

    [AvaloniaFact]
    public void The_keys_page_lists_the_key_files_with_their_buttons()
    {
        using var stage = new WindowStage(tabs: 0);
        Show(stage, HomePage.Keys);
        var page = Page<KeysView>(stage);

        Assert.Equal(stage.Shell.KeyFiles.Count, Named<Button>(page, "KeyPassphrase").Count);
        Assert.True(stage.Shell.KeyFiles.Count > 0);
        Assert.Equal($"{L.Get("KeyChangePassphrase")}: {stage.Shell.KeyFiles[0].Name}", NameOf(Named<Button>(page, "KeyPassphrase")[0]));
        Assert.Contains(page.GetVisualDescendants().OfType<Button>(), button => button is { Name: "KeyConvert" } && (string?)button.Content == L.Get("KeyConvertToOpenSsh"));
        Assert.False(In<TextBlock>(page, "NoKeysText").IsVisible);

        // Die Passphrase eines verschlüsselten Schlüssels: Der Dialog fragt erst nach der bisherigen und geht ohne Antwort zu.
        var work = stage.Shell.KeyFiles.First(key => key.IsEncrypted);
        Press(stage, Named<Button>(page, "KeyPassphrase").Single(button => ReferenceEquals(button.Tag, work)));
        var dialog = Dialog<FormDialog>(stage);
        Assert.IsType<SecretBox>(dialog.FocusManager!.GetFocusedElement());
        Assert.False(In<Button>(dialog, "FirstButton").IsEnabled);
        dialog.Close();
        stage.Run();
        Assert.Null(stage.Test.Dialogs.Current);
    }

    // Der Fokus beginnt auf „Zertifizierungsstelle hinzufügen“, nicht auf „Vergessen“ – dort täte eine Taste gleich etwas. Nach dem
    // Vergessen steht er wieder dort.
    [AvaloniaFact]
    public void A_known_host_is_forgotten_and_the_focus_stays_on_the_page()
    {
        using var stage = new WindowStage(tabs: 0);
        Show(stage, HomePage.KnownHosts);
        var page = Page<KnownHostsView>(stage);
        var forget = Named<Button>(page, "ForgetHost");
        Assert.Equal(stage.Shell.KnownHosts.Count, forget.Count);
        Assert.Equal($"{L.Get("ForgetHost")}: 10.0.1.10", NameOf(forget[0]));
        stage.Window.Home.FocusFirst();
        Assert.Same(stage.Find<Button>("AddAuthorityButton"), stage.Focused);

        forget[0].Focus();
        Press(stage, forget[0]);
        stage.Run();

        Assert.Single(stage.Shell.KnownHosts);
        Assert.Same(stage.Find<Button>("AddAuthorityButton"), stage.Focused);
    }

    [AvaloniaFact]
    public void An_identity_is_added_through_its_dialog_and_a_foreign_name_shows_plainly()
    {
        using var stage = new WindowStage(tabs: 0);
        Show(stage, HomePage.Identities);
        var page = Page<IdentitiesView>(stage);
        Press(stage, stage.Find<Button>("AddIdentityButton"));

        var dialog = Dialog<FormDialog>(stage);
        var save = In<Button>(dialog, "FirstButton");
        var fields = dialog.GetVisualDescendants().OfType<TextBox>().ToList();
        fields[0].Text = "ops‮x";
        Assert.False(save.IsEnabled);
        fields[1].Text = "deploy";
        stage.Run();
        Assert.True(save.IsEnabled);
        Press(stage, save);

        var identity = Assert.Single(stage.Shell.Identities);
        Assert.Equal("deploy", identity.User);
        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == Format.Visible("ops‮x"));
        Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.Contains('‮') == true);
        Assert.Equal($"{L.Get("Delete")}: {Format.Visible("ops‮x")}", NameOf(Named<Button>(page, "IdentityDelete")[0]));

        // Kein Profil benutzt sie: Gelöscht wird ohne Frage.
        Press(stage, Named<Button>(page, "IdentityDelete")[0]);
        Assert.Empty(stage.Shell.Identities);
        Assert.Null(stage.Test.Dialogs.Current);
    }

    // --- Abgleiche und Übersicht ---

    [AvaloniaFact]
    public void A_saved_sync_is_listed_renamed_and_deleted()
    {
        using var stage = new WindowStage(tabs: 0);
        var profile = stage.Shell.Profiles.First(candidate => !candidate.IsLocal);
        Assert.NotNull(stage.Shell.SaveSync("site", profile, Path.GetTempPath(), "/srv/www", SyncDirection.Upload, false, []));
        Show(stage, HomePage.Syncs);
        var page = Page<SyncsView>(stage);

        Assert.Equal($"{L.Get("SyncRun")}: site", NameOf(Assert.Single(Named<Button>(page, "SyncRun"))));
        Press(stage, Named<Button>(page, "SyncRename")[0]);
        var rename = Dialog<TextDialog>(stage);
        In<TextBox>(rename, "Field").Text = "web";
        Press(stage, In<Button>(rename, "ConfirmButton"));
        Assert.Equal("web", Assert.Single(stage.Shell.SavedSyncs).Name);

        Press(stage, Named<Button>(page, "SyncDelete")[0]);
        Press(stage, In<Button>(Dialog<MessageDialog>(stage), "ConfirmButton"));
        Assert.Empty(stage.Shell.SavedSyncs);
        Assert.Empty(Named<Button>(page, "SyncRun"));
    }

    // „Merken als“ im Dialog des Abgleichs: Mit einem Namen steht er danach auf der Startseite, für den Server dieser Sitzung.
    [AvaloniaFact]
    public void A_sync_with_a_name_is_remembered_for_the_start_page()
    {
        using var stage = new WindowStage(tabs: 1);
        var session = stage.Connect(stage.Shell.Sessions[0]);
        _ = session.Files.NavigateToAsync($"/home/{session.Profile.User}");
        stage.Run();
        var local = Path.Combine(stage.Test.Folder.Path, "sync");
        Directory.CreateDirectory(local);
        stage.Window.Files.PickFolder = (_, _) => Task.FromResult<string?>(local);

        var sync = stage.Window.Sftp.ContextMenuForTests().Items.OfType<MenuItem>()
            .SelectMany(item => (IEnumerable<MenuItem>)[item, .. item.Items.OfType<MenuItem>()])
            .First(item => item.Tag as string == nameof(FileAction.Sync));
        sync.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        stage.Run();
        var direction = Dialog<FormDialog>(stage);
        In<TextBox>(direction, "SyncRememberBox").Text = "  home  ";
        Press(stage, In<Button>(direction, "FirstButton"));

        var saved = Assert.Single(stage.Shell.SavedSyncs);
        Assert.Equal("home", saved.Name);
        Assert.Equal(session.Profile.Id, saved.ProfileId);
        Assert.Equal(local, saved.LocalFolder);
        Assert.Equal(SyncDirection.Upload, saved.Direction);
        stage.Test.Dialogs.Current?.Close();
        stage.Run();
    }

    [AvaloniaFact]
    public void The_overview_shows_a_row_per_session_and_a_click_opens_it()
    {
        using var stage = new WindowStage(tabs: 2);
        var first = stage.Shell.Sessions[0];
        Show(stage, HomePage.Overview);
        var page = Page<OverviewView>(stage);
        var rows = Named<Button>(page, "OverviewSession");

        Assert.Equal(2, rows.Count);
        Assert.False(In<TextBlock>(page, "OverviewEmptyText").IsVisible);
        Assert.Equal($"t0, {Format.Visible(first.Profile.Address)}", NameOf(rows[0]));

        // Ohne Werte steht da, warum (eine MultiBinding aus Zustand und Messung).
        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), text => text is { IsEffectivelyVisible: true } && text.Text == L.Get("OverviewOffline"));

        Press(stage, rows[0]);
        Assert.Same(first, stage.Shell.ActiveSession);
        Assert.False(stage.Shows("OverviewPage"));
    }

    // --- Snippets ---

    [AvaloniaFact]
    public void The_snippets_page_edits_and_saves_at_once()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.SetSnippets([new Snippet("uptime", "uptime", true), new Snippet("logs", "journalctl -f", true, "ops")]);
        Show(stage, HomePage.Snippets);
        var page = Page<SnippetsView>(stage);
        var list = In<ListBox>(page, "SnippetList");
        Assert.Equal(2, list.ItemCount);

        Press(stage, In<Button>(page, "SnippetAddButton"));
        Assert.Equal(3, list.ItemCount);
        var name = In<TextBox>(page, "SnippetNameBox");
        Assert.Equal(L.Get("SnippetNewName"), name.Text);
        Assert.True(name.IsFocused);

        // Ohne Text gilt er noch nicht; mit Text steht er sofort in den Einstellungen.
        name.Text = "disk";
        In<TextBox>(page, "SnippetTextBox").Text = "df -h";
        stage.Run();
        Assert.Contains(stage.Shell.Snippets, snippet => snippet is { Name: "disk", Text: "df -h" });

        In<Button>(page, "SnippetRemoveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
        Assert.DoesNotContain(stage.Shell.Snippets, snippet => snippet.Name == "disk");
    }

    [AvaloniaFact]
    public void The_snippets_beside_the_terminal_run_the_first_match_and_give_the_terminal_its_focus()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Connect(stage.Shell.Sessions[0]);
        stage.Shell.SetSnippets([new Snippet("uptime", "uptime", true), new Snippet("logs", "journalctl -f", true, "ops")]);
        Assert.False(stage.Window.SnippetsPane.IsVisible);

        stage.Shell.RunCommand("view.snippets");
        stage.Run();
        Assert.True(stage.Window.SnippetsPane.IsEffectivelyVisible);
        Assert.Contains("Snippets", stage.Window.PaneNames);

        // Strg+F6 führt vom Terminal (die Seite meldet das Kürzel) in das Suchfeld der Snippets, Strg+Umschalt+F6 wieder zurück.
        stage.Shell.FocusTerminal();
        stage.Run();
        Assert.True(stage.TerminalFocused);
        stage.Shortcut("view.nextPane");
        Assert.Equal("Snippets", stage.Window.FocusedPane);
        Assert.Same(stage.Find<TextBox>("SnippetSearchBox"), stage.Focused);
        stage.Key(Key.F6, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.True(stage.TerminalFocused);
        stage.Shortcut("view.nextPane");
        Assert.Equal("Snippets", stage.Window.FocusedPane);
        stage.Type("upt");
        Assert.Equal("upt", stage.Shell.SnippetFilter);
        stage.View.Take();
        stage.Key(Key.Enter);

        Assert.Contains(stage.View.Take(), line => line.StartsWith("write", StringComparison.Ordinal) && line.Contains("uptime", StringComparison.Ordinal));
        Assert.True(stage.TerminalFocused);

        stage.Shell.RunCommand("view.snippets");
        stage.Run();
        Assert.False(stage.Window.SnippetsPane.IsVisible);
    }

    [AvaloniaFact]
    public void The_pen_of_a_snippet_opens_it_in_the_editor_of_the_start_page()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Shell.SetSnippets([new Snippet("uptime", "uptime", true), new Snippet("logs", "journalctl -f", true, "ops")]);
        stage.Shell.IsSnippetsVisible = true;
        stage.Run();

        // Ohne verbundene Sitzung steht oben, warum die Einträge grau sind (eine MultiBinding).
        Assert.Contains(stage.Window.SnippetsPane.GetVisualDescendants().OfType<TextBlock>(), text => text is { IsEffectivelyVisible: true } && text.Text == L.Get("SnippetsNoShell"));
        var pen = Named<Button>(stage.Window.SnippetsPane, "SnippetPen").Single(button => button.Tag is SnippetItem { Name: "logs" });
        Assert.Equal(L.Get("SnippetEdit", "logs"), NameOf(pen));
        Press(stage, pen);

        Assert.Null(stage.Shell.ActiveSession);
        Assert.Equal(HomePage.Snippets, stage.Shell.HomePage);
        var page = Page<SnippetsView>(stage);
        Assert.Equal("logs", In<TextBox>(page, "SnippetNameBox").Text);
        Assert.Equal("ops", In<AutoCompleteBox>(page, "SnippetFolderBox").Text);
    }

    // Dateien links und Snippets rechts: Die Mitte behält ihren Platz, die Dateien gehen vor, und was sie hergeben, bekommen die Snippets.
    [AvaloniaFact]
    public void Files_and_snippets_side_by_side_leave_the_middle_its_room()
    {
        var settings = new AppSettings { WindowWidth = 1000, WindowHeight = 600, SftpWidth = AppSettings.MaxPaneSize, InspectorWidth = AppSettings.MaxPaneSize };
        using var stage = new WindowStage(tabs: 1, settings: settings);
        stage.Shell.IsSftpVisible = true;
        stage.Shell.IsSnippetsVisible = true;
        stage.Run();
        var layout = Assert.IsType<Grid>(stage.Find<Control>("SftpPane").Parent);
        double Middle() => layout.ColumnDefinitions[2].ActualWidth;
        double Snippets() => stage.Window.SnippetsPane.Bounds.Width;

        Assert.True(Middle() >= PaneSplitter.MinMiddle - 0.5, $"middle {Middle()} of {layout.Bounds.Width}");
        Assert.Equal(AppSettings.MinPaneSize, Snippets(), 0.5);

        // Die Dateien werden schmal: Die Snippets bekommen den Platz, die Mitte bleibt.
        var side = stage.Find<PaneSplitter>("SftpSplitter");
        side.Focus();
        for (var step = 0; step < 40; step++)
        {
            stage.Key(Key.Left);
        }

        Assert.Equal(AppSettings.MinPaneSize, settings.SftpWidth);
        Assert.True(Snippets() > 400, $"snippets {Snippets()}");
        Assert.True(Middle() >= PaneSplitter.MinMiddle - 0.5, $"middle {Middle()} of {layout.Bounds.Width}");

        // Mit den Pfeiltasten am rechten Trenner: Gemerkt wird, was zu sehen ist.
        var right = stage.Find<PaneSplitter>("SnippetsSplitter");
        right.Focus();
        stage.Key(Key.Right);
        Assert.Equal(Math.Round(Snippets()), settings.InspectorWidth);
    }

    // --- Schlüssel am Server ---

    [AvaloniaFact]
    public void Create_key_and_the_keys_on_the_server_open_their_dialogs_only_with_a_connection()
    {
        using var stage = new WindowStage(tabs: 1);
        Assert.False(NotBuilt.Lacks("session.createKey"));
        Assert.False(stage.Shell.RunCommand("session.createKey"));

        stage.Connect(stage.Shell.Sessions[0]);
        Assert.True(stage.Shell.RunCommand("session.createKey"));
        var key = Dialog<FormDialog>(stage);
        Assert.Equal(KeyRequest.SuggestedName(stage.Shell.Sessions[0].Profile), ((TextBox)key.FocusManager!.GetFocusedElement()!).Text);
        var secrets = key.GetVisualDescendants().OfType<SecretBox>().ToList();
        secrets[0].Text = "one";
        stage.Run();
        Assert.False(In<Button>(key, "FirstButton").IsEnabled);
        secrets[1].Text = "one";
        stage.Run();
        Assert.True(In<Button>(key, "FirstButton").IsEnabled);
        key.Close();
        stage.Run();
        Assert.All(secrets, box => Assert.True(string.IsNullOrEmpty(box.Text)));

        Assert.True(stage.Shell.RunCommand("session.authorizedKeys"));
        var authorized = Dialog<FormDialog>(stage);
        stage.Run();
        Assert.Contains(authorized.GetVisualDescendants().OfType<Button>(), button => (string?)button.Content == L.Get("AuthorizedRemove"));
        authorized.Close();
        stage.Run();
    }
}
