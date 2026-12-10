using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Views;

namespace NexusSSH.Linux.Tests;

/// <summary>Die Startseite: Server als Kacheln und Liste, ihre Menüs, Gruppen, Auswahl, Filter und Schnellverbinden.</summary>
public sealed class HomeTests
{
    private static List<Button> Tiles(WindowStage stage)
        => [.. stage.Window.GetVisualDescendants().OfType<Button>().Where(button => button is { Name: "Tile", IsEffectivelyVisible: true })];

    private static Button Tile(WindowStage stage, string name) => Tiles(stage).Single(tile => ((ServerProfile)tile.Tag!).Name == name);

    private static string NameOf(Control control) => WindowStage.Peer(control).GetName();

    private static List<string> Sections(WindowStage stage)
        => [.. stage.Window.GetVisualDescendants().OfType<Button>().Where(button => button is { Name: "GroupToggle", IsEffectivelyVisible: true }).Select(button => ((ProfileGroup)button.Tag!).Name)];

    private static Button Header(WindowStage stage, string group)
        => stage.Window.GetVisualDescendants().OfType<Button>().Single(button => button is { Name: "GroupToggle", Tag: ProfileGroup { Name: var name } } && name == group);

    private static ServerProfile Profile(WindowStage stage, string name) => stage.Shell.Profiles.Single(profile => profile.Name == name);

    private static MenuFlyout MenuOf(WindowStage stage, Control at)
    {
        at.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = at });
        stage.Run();
        Assert.NotNull(stage.Menu);
        return stage.Menu;
    }

    private static MenuItem Item(IEnumerable<object?> items, string name)
        => items.OfType<MenuItem>().Single(entry => AutomationProperties.GetName(entry) == name);

    private static void Choose(WindowStage stage, MenuItem item)
    {
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        stage.Menu?.Hide();
        stage.Run();
    }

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

    private static T In<T>(Window dialog, string name) where T : Control
        => dialog.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    // --- Kacheln ---

    [AvaloniaFact]
    public void The_start_page_shows_the_servers_in_their_groups_and_a_click_connects()
    {
        using var stage = new WindowStage(tabs: 0);

        Assert.True(stage.Shows("Home"));
        Assert.Equal(["Favorites", "Production", "Development"], Sections(stage));
        Assert.Equal(["web01", "database01", "staging", "test01"], Tiles(stage).Select(tile => ((ServerProfile)tile.Tag!).Name));
        Assert.Equal("staging, deploy@10.0.2.10:2222", NameOf(Tile(stage, "staging")));
        Assert.Equal($"{L.Get("MoreActions")}: staging", NameOf(Tile(stage, "staging").GetVisualDescendants().OfType<Button>().Single(button => button.Name == "TileMore")));

        // Das Logo des Systems, wo eines bekannt ist; sonst der Anfangsbuchstabe.
        Assert.Contains(Tile(stage, "test01").GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>(), path => path is { Tag: "system", IsEffectivelyVisible: true, Data: not null });
        Assert.Contains(Tile(stage, "web01").GetVisualDescendants().OfType<TextBlock>(), text => text is { Text: "W", IsEffectivelyVisible: true });

        stage.Click(Tile(stage, "staging"));

        var session = Assert.Single(stage.Shell.Sessions);
        Assert.Equal("staging", session.Profile.Name);
        Assert.Same(session, stage.Shell.ActiveSession);
        Assert.False(stage.Shows("Home"));
        Assert.Equal(1, stage.Created);
    }

    // Ein Name kann aus ~/.ssh/config oder einer Export-Datei stammen: Steuer- und Richtungszeichen stehen nicht da.
    [AvaloniaFact]
    public void A_name_from_a_foreign_file_is_shown_plainly()
    {
        using var stage = new WindowStage(tabs: 0);
        var name = "evil\u001b]0;x\u0007‮name";
        stage.Shell.SaveProfile(new ServerProfile(string.Empty, name, "evil.example", 22, "u", "Group‮", []));
        stage.Run();

        var tile = Tile(stage, name);
        Assert.Contains(tile.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == Format.Visible(name));
        Assert.DoesNotContain(tile.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.Contains('‮') == true || text.Text?.Contains('\u001b') == true);
        Assert.DoesNotContain('‮', NameOf(tile));
        Assert.DoesNotContain(stage.Window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.Contains('‮') == true);
    }

    // --- Filter und Schnellverbinden ---

    [AvaloniaFact]
    public void The_filter_narrows_the_tiles_and_offers_to_connect_where_no_server_fits()
    {
        using var stage = new WindowStage(tabs: 0);
        var filter = stage.Find<TextBox>("FilterBox");
        filter.Focus();

        stage.Type("stag");
        Assert.Equal(["staging"], Tiles(stage).Select(tile => ((ServerProfile)tile.Tag!).Name));
        Assert.False(stage.Shows("QuickButton"));

        // Enter tut nichts, solange ein Server passt oder der Text kein Ziel ist.
        stage.Key(Key.Enter);
        filter.Text = "nothing fits";
        stage.Run();
        Assert.True(stage.Shows("NoMatches"));
        Assert.False(stage.Shows("QuickButton"));
        stage.Key(Key.Enter);
        Assert.Empty(stage.Shell.Sessions);

        filter.Text = string.Empty;
        stage.Run();
        Assert.True(filter.IsFocused);
        stage.Type("me@host.example:2200");
        Assert.Equal("me@host.example:2200", stage.Shell.HomeFilter);
        Assert.NotNull(stage.Shell.HomeQuickTarget);
        Assert.True(stage.Shows("NoMatches"));
        var quick = stage.Find<Button>("QuickButton");
        Assert.True(quick.IsEffectivelyVisible);
        Assert.Equal(L.Get("QuickConnectTo", "me@host.example:2200"), quick.Content);
        Assert.True(filter.IsFocused);

        stage.Key(Key.Enter);
        var session = Assert.Single(stage.Shell.Sessions);
        Assert.Equal(("host.example", 2200, "me", true), (session.Profile.Host, session.Profile.Port, session.Profile.User, session.IsQuick));
    }

    // Was ein Server tut, solange die Startseite vorn ist, nimmt dem Suchfeld nichts: Getipptes kommt nie in eine Shell.
    [AvaloniaTheory]
    [InlineData("layout")]
    [InlineData("title")]
    [InlineData("bell")]
    [InlineData("notice")]
    [InlineData("focus")]
    [InlineData("ready")]
    [InlineData("reload")]
    [InlineData("theme")]
    [InlineData("resize")]
    [InlineData("exit")]
    [InlineData("tab closes")]
    [InlineData("reconnect")]
    public void Nothing_a_server_does_takes_the_focus_out_of_the_filter_of_the_start_page(string what)
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shell.SplitWith(stage.Shell.Sessions[0], sideBySide: true);
        stage.Connect(stage.Shell.Sessions[0]);
        stage.Connect(stage.Shell.Sessions[1]);
        stage.Shell.ShowHome();
        stage.Run();
        var filter = stage.Find<TextBox>("FilterBox");
        filter.Focus();
        stage.Type("we");

        TerminalWorkspaceTests.Trigger(stage, what);
        stage.Type("b");

        Assert.True(filter.IsFocused, what);
        Assert.False(stage.TerminalFocused);
        Assert.Equal("web", stage.Shell.HomeFilter);
    }

    // --- Menüs ---

    [AvaloniaFact]
    public void The_menu_of_a_tile_opens_with_the_keyboard_and_has_what_windows_has()
    {
        using var stage = new WindowStage(tabs: 0);
        var tile = Tile(stage, "web01");
        tile.Focus(NavigationMethod.Tab);

        stage.Key(Key.F10, RawInputModifiers.Shift);
        Assert.NotNull(stage.Menu);
        Assert.Equal(
            [L.Get("Connect"), "-", L.Get("Edit"), L.Get("DuplicateProfile"), L.Get("ForgetPassword"), L.Get("MoveToGroup"), L.Get("TileMark"), "-", L.Get("Delete")],
            WindowStage.Names(stage.Menu));

        // Vergessen geht nur, wo etwas gespeichert ist.
        Assert.False(Item(stage.Menu.Items, L.Get("ForgetPassword")).IsEnabled);
        stage.Menu.Hide();
        Press(stage, Tile(stage, "database01").GetVisualDescendants().OfType<Button>().Single(button => button.Name == "TileMore"));
        Assert.True(Item(stage.Menu!.Items, L.Get("ForgetPassword")).IsEnabled);

        // In eine andere Gruppe: alle, die es gibt; die eigene ist nicht wählbar.
        var move = Item(stage.Menu.Items, L.Get("MoveToGroup"));
        Assert.Equal([L.Get("Ungrouped"), "Production", "Development"], move.Items.OfType<MenuItem>().Select(entry => AutomationProperties.GetName(entry)));
        Assert.False(Item(move.Items, "Production").IsEnabled);
        Choose(stage, Item(move.Items, "Development"));
        Assert.Equal("Development", Profile(stage, "database01").Group);
    }

    // Die Menütaste und Umschalt+F10 öffnen das Menü beim Drücken. Beim Loslassen fragt Avalonia selbst noch einmal nach einem
    // Menü – das darf kein zweites öffnen.
    [AvaloniaTheory]
    [InlineData(Key.Apps, RawInputModifiers.None)]
    [InlineData(Key.F10, RawInputModifiers.Shift)]
    public void The_menu_key_opens_one_menu_also_when_it_is_released(Key key, RawInputModifiers modifiers)
    {
        using var stage = new WindowStage(tabs: 0);
        List<MenuFlyout> shown = [];
        void Count(MenuFlyout menu) => shown.Add(menu);
        CommandMenus.Shown += Count;
        try
        {
            Tile(stage, "web01").Focus(NavigationMethod.Tab);
            stage.Window.KeyPress(key, modifiers, PhysicalKey.None, null);
            stage.Run();
            var menu = Assert.Single(shown);

            stage.Window.KeyRelease(key, modifiers, PhysicalKey.None, null);
            stage.Run();
            Assert.Single(shown);
            Assert.True(menu.IsOpen);
        }
        finally
        {
            CommandMenus.Shown -= Count;
        }
    }

    // Bis jemand wählt, kann der Server weg oder geändert sein: Dann geschieht nichts, sonst gilt, was jetzt gespeichert ist.
    [AvaloniaFact]
    public void A_menu_acts_on_the_server_it_was_opened_for_as_it_is_stored_when_chosen()
    {
        using var stage = new WindowStage(tabs: 0);
        var gone = MenuOf(stage, Tile(stage, "staging"));
        stage.Shell.DeleteProfile(Profile(stage, "staging"));
        stage.Run();
        Choose(stage, Item(gone.Items, L.Get("Connect")));
        Assert.Empty(stage.Shell.Sessions);

        var changed = MenuOf(stage, Tile(stage, "test01"));
        stage.Shell.SaveProfile(Profile(stage, "test01") with { Name = "renamed" });
        stage.Run();
        Choose(stage, Item(changed.Items, L.Get("Connect")));
        Assert.Equal("renamed", Assert.Single(stage.Shell.Sessions).Profile.Name);
    }

    [AvaloniaFact]
    public void Forgetting_and_deleting_ask_first_and_cancel_keeps_everything()
    {
        using var stage = new WindowStage(tabs: 0);
        Choose(stage, Item(MenuOf(stage, Tile(stage, "database01")).Items, L.Get("ForgetPassword")));
        var ask = Dialog<MessageDialog>(stage);
        Assert.Equal("NexusSSH", ask.Title);
        Assert.Same(In<Button>(ask, "CancelButton"), ask.FocusManager!.GetFocusedElement());
        Press(stage, In<Button>(ask, "CancelButton"));
        Assert.True(Profile(stage, "database01").HasSavedSecret);

        Choose(stage, Item(MenuOf(stage, Tile(stage, "database01")).Items, L.Get("ForgetPassword")));
        Press(stage, In<Button>(Dialog<MessageDialog>(stage), "ConfirmButton"));
        Assert.False(Profile(stage, "database01").HasSavedSecret);

        Choose(stage, Item(MenuOf(stage, Tile(stage, "staging")).Items, L.Get("Delete")));
        Press(stage, In<Button>(Dialog<MessageDialog>(stage), "CancelButton"));
        Assert.Contains(stage.Shell.Profiles, profile => profile.Name == "staging");
        Choose(stage, Item(MenuOf(stage, Tile(stage, "staging")).Items, L.Get("Delete")));
        Press(stage, In<Button>(Dialog<MessageDialog>(stage), "ConfirmButton"));
        Assert.DoesNotContain(stage.Shell.Profiles, profile => profile.Name == "staging");
    }

    // Ein gesperrter oder ablehnender Schlüsselbund: Der Benutzer erfährt es gleich, nicht erst aus dem Protokoll.
    [AvaloniaTheory]
    [InlineData("fails")]
    [InlineData("keeps")]
    [InlineData("works")]
    public void Forgetting_that_did_not_work_is_said(string outcome)
    {
        using var stage = new WindowStage(tabs: 0);
        (stage.Test.Backend.ForgetFails, stage.Test.Backend.ForgetKeeps) = (outcome == "fails", outcome == "keeps");
        stage.Shell.SaveProfile(Profile(stage, "database01") with { Name = "data‮base01" });
        stage.Run();

        Choose(stage, Item(MenuOf(stage, Tile(stage, "data‮base01")).Items, L.Get("ForgetPassword")));
        Press(stage, In<Button>(Dialog<MessageDialog>(stage), "ConfirmButton"));

        if (outcome == "works")
        {
            Assert.Null(stage.Test.Dialogs.Current);
            return;
        }

        var said = Dialog<MessageDialog>(stage);
        Assert.Equal(L.Get("ForgetPasswordTitle", Format.Visible("data\u202Ebase01")), In<TextBlock>(said, "Heading").Text);
        Assert.DoesNotContain('\u202E', In<TextBlock>(said, "Heading").Text!);
        Assert.Equal(L.Get("WarnSecretNotRemoved"), In<TextBlock>(said, "Message").Text);
        Assert.False(In<Button>(said, "ConfirmButton").IsVisible);
        Press(stage, In<Button>(said, "CancelButton"));
        Assert.Null(stage.Test.Dialogs.Current);
    }

    [AvaloniaFact]
    public void Letters_for_a_tile_are_taken_only_when_they_are_letters()
    {
        using var stage = new WindowStage(tabs: 0);
        var marks = Item(MenuOf(stage, Tile(stage, "staging")).Items, L.Get("TileMark"));
        Choose(stage, Item(marks.Items, L.Get("TileMarkLetters")));
        var dialog = Dialog<TextDialog>(stage);
        var save = In<Button>(dialog, "ConfirmButton");
        Assert.False(save.IsEnabled);

        In<TextBox>(dialog, "Field").Text = "abc";
        stage.Run();
        Assert.False(save.IsEnabled);
        In<TextBox>(dialog, "Field").Text = "DB";
        stage.Run();
        Assert.True(save.IsEnabled);
        Press(stage, save);

        Assert.Equal("DB", Profile(stage, "staging").Mark);
        Assert.Equal("DB", stage.Test.Settings.ServerMarks[Profile(stage, "staging").Id]);
    }

    // Was den Fokus hatte, entsteht neu: Er bleibt bei derselben Gruppe, demselben Server – oder geht an den ersten.
    [AvaloniaFact]
    public void The_focus_stays_with_the_group_or_server_after_the_list_changes()
    {
        using var stage = new WindowStage(tabs: 0);
        Header(stage, "Production").Focus(NavigationMethod.Tab);
        stage.Key(Key.Space);
        Assert.Contains("Production", stage.Test.Settings.CollapsedGroups);
        Assert.Same(Header(stage, "Production"), stage.Focused);

        var tile = Tile(stage, "staging");
        tile.Focus(NavigationMethod.Tab);
        stage.Key(Key.F10, RawInputModifiers.Shift);
        Choose(stage, Item(Item(stage.Menu!.Items, L.Get("MoveToGroup")).Items, L.Get("Ungrouped")));
        Assert.Equal(string.Empty, Profile(stage, "staging").Group);
        Assert.Same(Tile(stage, "staging"), stage.Focused);

        Tile(stage, "staging").Focus(NavigationMethod.Tab);
        stage.Key(Key.F10, RawInputModifiers.Shift);
        Choose(stage, Item(stage.Menu!.Items, L.Get("Delete")));
        Press(stage, In<Button>(Dialog<MessageDialog>(stage), "ConfirmButton"));
        stage.Run();
        Assert.Equal("Tile", (stage.Focused as Control)?.Name);
    }

    [AvaloniaFact]
    public void The_more_menu_has_table_selection_order_import_and_each_local_shell_but_no_sessions_of_windows_programs()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Click(stage.Find<Button>("HomeMoreButton"));
        var menu = stage.Menu!;
        Assert.Equal([L.Get("HomeAsTable"), L.Get("HomeSelect"), L.Get("SortProfiles"), "-", L.Get("ImportShort"), L.Get("LocalTerminalButton")], WindowStage.Names(menu));
        Assert.Equal([L.Get("CmdImportSshConfig"), L.Get("CmdImportSessionFile"), L.Get("CmdImportData")], Item(menu.Items, L.Get("ImportShort")).Items.OfType<MenuItem>().Select(entry => AutomationProperties.GetName(entry)));

        var shortcut = stage.Shell.Commands.Single(command => command.Id == "session.newLocal").Shortcut!.Display;
        var local = Item(menu.Items, L.Get("LocalTerminalButton"));
        Assert.Equal(
            [$"{L.Get("LocalShellAutomatic")}, {shortcut}", .. stage.Shell.LocalShells.Select(shell => shell.DisplayName)],
            local.Items.OfType<MenuItem>().Select(entry => AutomationProperties.GetName(entry)));
        Choose(stage, Item(local.Items, "WSL: Ubuntu"));
        Assert.Equal("wsl:Ubuntu", Assert.Single(stage.Shell.Sessions).Profile.Host);
    }

    [AvaloniaFact]
    public void As_a_table_each_server_is_a_row_that_connects_and_a_header_sorts()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Click(stage.Find<Button>("HomeMoreButton"));
        Choose(stage, Item(stage.Menu!.Items, L.Get("HomeAsTable")));

        Assert.True(stage.Shell.HomeAsTable);
        Assert.True(stage.Shows("ProfileTable"));
        Assert.False(stage.Shows("TileScroller"));
        var table = stage.Find<ListBox>("ProfileTable");
        Assert.Equal(stage.Shell.Profiles.Count, table.ItemCount);

        Press(stage, stage.Find<Button>("TableAddressHeader"));
        Assert.Equal((HomeTableSort.Address, false), (stage.Shell.HomeTableSort, stage.Shell.HomeTableDescending));
        Assert.Equal($"{L.Get("TableAddress")}  ↑", stage.Find<Button>("TableAddressHeader").Content);
        Assert.Equal(L.Get("ProfileName"), stage.Find<Button>("TableNameHeader").Content);
        Press(stage, stage.Find<Button>("TableAddressHeader"));
        Assert.Equal($"{L.Get("TableAddress")}  ↓", stage.Find<Button>("TableAddressHeader").Content);
        Assert.Equal(L.Get("TableAddress"), NameOf(stage.Find<Button>("TableAddressHeader")));

        table.SelectedIndex = 0;
        table.ContainerFromIndex(0)!.Focus();
        stage.Key(Key.Enter);
        Assert.Single(stage.Shell.Sessions);
    }

    [AvaloniaFact]
    public void Selecting_several_shows_the_list_and_acts_on_all_chosen_without_connecting_on_a_click()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Click(stage.Find<Button>("HomeMoreButton"));
        Choose(stage, Item(stage.Menu!.Items, L.Get("HomeSelect")));

        Assert.True(stage.Shows("BulkBar"));
        Assert.Equal(L.Get("BulkCount", 0), stage.Find<TextBlock>("BulkCount").Text);
        Assert.False(stage.Find<Button>("BulkConnectButton").IsEnabled);

        var table = stage.Find<ListBox>("ProfileTable");
        var rows = table.GetVisualDescendants().OfType<ListBoxItem>().ToList();
        stage.Click(rows[0]);
        stage.Click(rows[2]);
        Assert.Empty(stage.Shell.Sessions);
        Assert.Equal(L.Get("BulkCount", 2), stage.Find<TextBlock>("BulkCount").Text);

        Press(stage, stage.Find<Button>("BulkConnectButton"));
        Assert.Equal(2, stage.Shell.Sessions.Count);
    }

    // --- Gruppen ---

    [AvaloniaFact]
    public void Groups_fold_move_and_take_a_tile_that_is_dragged_onto_them()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Click(Header(stage, "Production"));
        Assert.Contains("Production", stage.Test.Settings.CollapsedGroups);
        Assert.DoesNotContain(Tiles(stage), tile => ((ServerProfile)tile.Tag!).Name == "database01");
        stage.Click(Header(stage, "Production"));

        var menu = MenuOf(stage, Header(stage, "Development"));
        Assert.Equal([L.Get("GroupMoveUp"), L.Get("GroupMoveDown"), "-", L.Get("GroupColor"), L.Get("GroupMark")], WindowStage.Names(menu));
        Assert.False(Item(menu.Items, L.Get("GroupMoveDown")).IsEnabled);
        Choose(stage, Item(menu.Items, L.Get("GroupMoveUp")));
        Assert.Equal(["Favorites", "Development", "Production"], Sections(stage));

        // Die Favoriten lassen sich nicht ordnen: kein Menü.
        menu.Hide();
        var before = stage.Menu;
        Header(stage, "Favorites").RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = Header(stage, "Favorites") });
        stage.Run();
        Assert.Same(before, stage.Menu);

        stage.Drag(Tile(stage, "staging"), stage.At(Header(stage, "Production")));
        Assert.Equal("Production", Profile(stage, "staging").Group);
        Assert.Empty(stage.Shell.Sessions);
    }

    // Jedes Ziehen zeigt denselben Zeiger: Einer je Ziehen belegte einen Zeiger des Systems, den niemand freigab.
    [AvaloniaFact]
    public void Every_drag_shows_the_same_pointer_and_gives_it_back_afterwards()
    {
        using var stage = new WindowStage(tabs: 0);
        var view = stage.Window.GetVisualDescendants().OfType<ServerListView>().Single();
        var shown = new List<Cursor?>();
        for (var round = 0; round < 2; round++)
        {
            var from = stage.At(Tile(stage, "staging"));
            stage.Press(from);
            stage.Pull(from + new Point(30, 0));
            shown.Add(view.Cursor);
            stage.Release(from + new Point(30, 0));
            Assert.Null(view.Cursor);
        }

        Assert.NotNull(shown[0]);
        Assert.Same(shown[0], shown[1]);
    }

    // Wenige Dialoge sind so klein, dass sie nie rollen müssten – auch die Schlagworte für mehrere Server stehen in einem Rollbereich.
    [AvaloniaFact]
    public void The_tags_dialog_scrolls_its_fields_and_keeps_its_buttons_outside()
    {
        using var stage = new WindowStage(tabs: 0);
        _ = stage.Test.Dialogs.AskTagsAsync(stage.Window, 3);
        var dialog = Dialog<TagsDialog>(stage);
        var scroller = In<ScrollViewer>(dialog, "Scroller");

        Assert.True(scroller.IsVisualAncestorOf(In<TextBox>(dialog, "AddBox")));
        Assert.False(scroller.IsVisualAncestorOf(In<Button>(dialog, "ApplyButton")));
        Press(stage, In<Button>(dialog, "CancelButton"));
    }

    // --- Fokus ---

    // Die Pfeiltasten führen von Kachel zu Kachel: links und rechts der Reihe nach, hinauf und hinunter in die Zeile daneben.
    [AvaloniaFact]
    public void Arrows_lead_from_tile_to_tile()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Key(Key.F6);
        stage.Key(Key.F6);
        var tiles = Tiles(stage);
        Assert.Same(tiles[0], stage.Focused);

        stage.Key(Key.Right);
        Assert.Same(tiles[1], stage.Focused);
        stage.Key(Key.Left);
        Assert.Same(tiles[0], stage.Focused);
        stage.Key(Key.Left);
        Assert.Same(tiles[0], stage.Focused);

        stage.Key(Key.Down);
        var below = Assert.IsType<Button>(stage.Focused);
        Assert.True(below.TranslatePoint(default, stage.Window)!.Value.Y > tiles[0].TranslatePoint(default, stage.Window)!.Value.Y);
        stage.Key(Key.Up);
        Assert.Same(tiles[0], stage.Focused);
    }

    [AvaloniaFact]
    public void F6_leads_from_the_tabs_to_the_start_page_and_back()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Key(Key.F6);
        Assert.Same(stage.Find<Button>("HomeButton"), stage.Focused);

        stage.Key(Key.F6);
        Assert.Equal("Tile", (stage.Focused as Control)?.Name);

        stage.Key(Key.F6, RawInputModifiers.Shift);
        Assert.Same(stage.Find<Button>("HomeButton"), stage.Focused);
    }
}
