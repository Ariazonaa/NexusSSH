using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Views;

namespace NexusSSH.Linux.Tests;

/// <summary>Die Reiter in der Titelleiste: öffnen, wählen, schließen, verschieben – mit Maus, Tastatur und Sprachausgabe.</summary>
public sealed class SessionTabsTests
{
    // --- Was da steht ---

    [AvaloniaFact]
    public void Each_session_has_its_tab_and_the_active_one_is_selected()
    {
        using var stage = new WindowStage(tabs: 3);

        Assert.Equal(stage.Shell.Sessions, stage.Tabs.Select(tab => tab.Session));
        Assert.Equal([false, false, true], stage.Tabs.Select(tab => tab.IsSelected));

        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        Assert.Equal([true, false, false], stage.Tabs.Select(tab => tab.IsSelected));

        stage.Shell.ShowHome();
        Assert.Equal([false, false, false], stage.Tabs.Select(tab => tab.IsSelected));
        Assert.Contains("on", stage.Find<Button>("HomeButton").Classes);

        stage.Shell.ActiveSession = stage.Shell.Sessions[1];
        Assert.DoesNotContain("on", stage.Find<Button>("HomeButton").Classes);
    }

    // Der Titel kann vom Server stammen: Er steht als Text da, auch was sonst eine Zugriffstaste wäre.
    [AvaloniaFact]
    public void The_title_is_text_and_follows_the_session()
    {
        using var stage = new WindowStage();
        var session = stage.Shell.Sessions[0];
        session.Rename(null);
        session.ShowServerTitle = true;
        session.SetServerTitle("_a __b {Binding}");
        stage.Run();

        var text = stage.Tab(0).GetVisualDescendants().OfType<TextBlock>().First(block => block.IsVisible);
        Assert.Equal("_a __b {Binding}", text.Text);
        Assert.IsNotType<AccessText>(text, exactMatch: false);

        // Im Titel des Fensters steht er nicht.
        Assert.Equal($"{session.Profile.Name} – NexusSSH", stage.Window.Title);
    }

    [AvaloniaFact]
    public void The_dot_has_a_shape_of_its_own_for_each_state()
    {
        using var stage = new WindowStage();
        Assert.Equal("Ring", Shapes());

        stage.Connect(stage.Shell.Sessions[0]);
        Assert.Equal("Full", Shapes());

        stage.Shell.Sessions[0].Disconnect();
        stage.Run();
        Assert.Equal("Ring", Shapes());

        string Shapes() => string.Join(' ', stage.Tab(0).GetVisualDescendants().OfType<Control>().Where(shape => shape.Name is "Ring" or "Full" or "Half" && shape.IsVisible).Select(shape => shape.Name));
    }

    [AvaloniaFact]
    public void Only_the_active_tab_shows_its_cross_and_a_pinned_one_never()
    {
        using var stage = new WindowStage(tabs: 2);
        Assert.Equal([false, true], stage.Tabs.Select(tab => Cross(tab).IsVisible));

        stage.Shell.TogglePin(stage.Shell.Sessions[1]);
        stage.Run();
        Assert.Equal([false, false], stage.Tabs.Select(tab => Cross(tab).IsVisible));
    }

    private static Button Cross(SessionTab tab) => tab.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PART_Close");

    // --- Maus ---

    [AvaloniaFact]
    public void A_click_selects_and_the_terminal_gets_the_focus()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Click(stage.Tab(0));

        Assert.Same(stage.Shell.Sessions[0], stage.Shell.ActiveSession);
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void A_click_from_the_start_page_leads_into_the_terminal()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Click(stage.Find<Button>("HomeButton"));
        Assert.Null(stage.Shell.ActiveSession);
        Assert.True(stage.Shows("Home"));

        stage.Click(stage.Tab(0));
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void A_click_out_of_the_search_leads_into_the_terminal()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shell.Search.Open();
        Assert.True(stage.Field.IsFocused);

        stage.Click(stage.Tab(0));
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void A_click_on_a_tab_never_moves_or_maximizes_the_window()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Click(stage.Tab(0));
        stage.Click(stage.Tab(0));

        Assert.Equal(WindowState.Normal, stage.Window.WindowState);
    }

    [AvaloniaFact]
    public void The_cross_closes_without_selecting()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Window.MouseMove(stage.At(stage.Tab(0)));
        stage.Run();
        Assert.True(Cross(stage.Tab(0)).IsVisible);

        stage.Click(Cross(stage.Tab(0)));

        Assert.Equal("t1", stage.Order);
        Assert.Equal("t1", stage.Shell.ActiveSession!.Title);
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void The_middle_button_closes()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Click(stage.Tab(0), MouseButton.Middle);

        Assert.Equal("t1", stage.Order);
    }

    [AvaloniaFact]
    public void The_middle_button_closes_only_where_it_was_pressed()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Press(stage.At(stage.Tab(0)), MouseButton.Middle);
        stage.Release(stage.At(stage.Tab(1)), MouseButton.Middle);
        stage.Press(stage.At(stage.Tab(0)), MouseButton.Middle);
        stage.Release(new Point(500, 400), MouseButton.Middle);

        Assert.Equal("t0 t1", stage.Order);
    }

    // Wie unter Windows, auf jedem Weg.
    [AvaloniaTheory]
    [InlineData("middle", "t1 t2")]
    [InlineData("cross", "t1 t2")]
    [InlineData("shortcut", "t0 t1")]
    [InlineData("menu", "t1 t2")]
    [InlineData("others", "t0")]
    public void Closing_a_connected_one_never_asks(string how, string left)
    {
        using var stage = new WindowStage(tabs: 3);
        foreach (var session in stage.Shell.Sessions)
        {
            stage.Connect(session);
        }

        switch (how)
        {
            case "middle":
                stage.Click(stage.Tab(0), MouseButton.Middle);
                break;
            case "cross":
                stage.Window.MouseMove(stage.At(stage.Tab(0)));
                stage.Run();
                stage.Click(Cross(stage.Tab(0)));
                break;
            case "shortcut":
                stage.Shortcut("session.close");
                break;
            case "menu":
                Choose(stage, OpenMenu(stage, stage.Tab(0)), $"{L.Get("CmdCloseTab")}, Ctrl+Shift+W");
                break;
            default:
                Choose(stage, OpenMenu(stage, stage.Tab(0)), L.Get("CmdCloseOtherTabs"));
                break;
        }

        Assert.Equal(left, stage.Order);
        Assert.Empty(stage.Test.Prompts.Asked);
    }

    // Wie unter Windows: Ein angehefteter hat kein ×, und die mittlere Taste schließt ihn auch nicht.
    [AvaloniaFact]
    public void A_pinned_one_closes_neither_by_the_middle_button_nor_by_anything_else_on_the_tab()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shell.TogglePin(stage.Shell.Sessions[1]);
        stage.Run();
        Assert.Equal("t1 t0", stage.Order);

        stage.Click(stage.Tab(0), MouseButton.Middle);
        stage.Strip.Close(stage.Tab(0));
        Assert.Equal("t1 t0", stage.Order);

        // Über sein Menü geht es, wie unter Windows.
        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        Assert.True(stage.Shell.RunCommand("session.close"));
        Assert.Equal("t0", stage.Order);
    }

    // --- Ziehen ---

    [AvaloniaTheory]
    [InlineData(0, 2, "t1 t2 t0")]
    [InlineData(2, 0, "t2 t0 t1")]
    [InlineData(0, 1, "t1 t0 t2")]
    [InlineData(1, 1, "t0 t1 t2")]
    public void A_tab_can_be_dragged_to_another_place(int from, int to, string order)
    {
        using var stage = new WindowStage(tabs: 3);
        var target = stage.At(stage.Tab(to), to > from ? 0.8 : to < from ? 0.2 : 0.9);

        stage.Drag(stage.Tab(from), target);

        Assert.Equal(order, stage.Order);
        Assert.Equal(order, string.Join(' ', stage.Tabs.Select(tab => tab.Session!.Title)));
        Assert.Equal($"t{from}", stage.Shell.ActiveSession!.Title);
        Assert.True(stage.Tabs.Single(tab => tab.Session!.Title == $"t{from}").IsSelected);
        Assert.False(stage.Find<Control>("Mark").IsVisible);
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void While_it_is_dragged_a_mark_shows_where_it_falls()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Press(stage.At(stage.Tab(0)));
        stage.Pull(stage.At(stage.Tab(2), 0.8));

        var mark = stage.Find<Control>("Mark");
        Assert.True(mark.IsVisible);
        Assert.InRange(mark.TranslatePoint(default, stage.Tab(2))!.Value.X, stage.Tab(2).Bounds.Width - 6, stage.Tab(2).Bounds.Width + 6);
        Assert.Equal("t0 t1 t2", stage.Order);

        stage.Release(stage.At(stage.Tab(2), 0.8));
        Assert.False(stage.Find<Control>("Mark").IsVisible);
    }

    [AvaloniaFact]
    public void A_small_movement_is_still_a_click()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Press(stage.At(stage.Tab(0), 0.4));
        stage.Pull(stage.At(stage.Tab(0), 0.4) + new Point(5, 0));
        Assert.Equal(1, stage.Tab(0).Opacity);
        stage.Pull(stage.At(stage.Tab(0), 0.4) + new Point(7, 0));
        Assert.NotEqual(1, stage.Tab(0).Opacity);
        stage.Release(stage.At(stage.Tab(0), 0.4) + new Point(7, 0));

        Assert.Equal("t0 t1", stage.Order);
        Assert.Equal(1, stage.Tab(0).Opacity);
    }

    [AvaloniaFact]
    public void A_pinned_tab_stays_among_the_pinned()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Shell.TogglePin(stage.Shell.Sessions[0]);
        stage.Run();

        stage.Drag(stage.Tab(0), stage.At(stage.Tab(2), 0.9));

        Assert.Equal("t0 t1 t2", stage.Order);
    }

    // Der Server beendet die Sitzung, während der Benutzer ihren Reiter zieht.
    [AvaloniaFact]
    public void A_tab_that_goes_while_it_is_dragged_moves_nothing()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Press(stage.At(stage.Tab(0)));
        var to = stage.At(stage.Tab(2), 0.8);
        stage.Pull(to);

        Assert.True(stage.Find<Control>("Mark").IsVisible);

        stage.Shell.CloseSession(stage.Shell.Sessions[0]);
        stage.Run();
        Assert.False(stage.Find<Control>("Mark").IsVisible);
        stage.Pull(to + new Point(-10, 0));
        Assert.False(stage.Find<Control>("Mark").IsVisible);
        stage.Release(to);

        Assert.Equal("t1 t2", stage.Order);
        Assert.False(stage.Find<Control>("Mark").IsVisible);
        Assert.All(stage.Tabs, tab => Assert.Equal(1, tab.Opacity));
    }

    [AvaloniaFact]
    public void Another_tab_that_goes_while_one_is_dragged_spoils_nothing()
    {
        using var stage = new WindowStage(tabs: 4);
        stage.Press(stage.At(stage.Tab(0)));
        var to = stage.At(stage.Tab(1), 0.9);
        stage.Pull(to);

        stage.Shell.CloseSession(stage.Shell.Sessions[3]);
        stage.Run();
        stage.Release(to);

        Assert.Equal("t1 t0 t2", stage.Order);
    }

    // --- Tastatur ---

    [AvaloniaFact]
    public void The_arrows_walk_along_the_tabs_without_selecting_and_enter_selects()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Shortcut("view.nextPane");
        Assert.Same(stage.Tab(2), stage.Focused);

        stage.Key(Key.Left);
        stage.Key(Key.Left);
        stage.Key(Key.Left);
        Assert.Same(stage.Tab(0), stage.Focused);
        Assert.Equal("t2", stage.Shell.ActiveSession!.Title);

        stage.Key(Key.Right);
        Assert.Same(stage.Tab(1), stage.Focused);
        stage.Key(Key.End);
        Assert.Same(stage.Tab(2), stage.Focused);
        stage.Key(Key.Right);
        Assert.Same(stage.Tab(2), stage.Focused);
        stage.Key(Key.Home);
        Assert.Same(stage.Tab(0), stage.Focused);

        stage.Key(Key.Enter);
        Assert.Equal("t0", stage.Shell.ActiveSession!.Title);
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void Space_selects_too()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shortcut("view.nextPane");
        stage.Key(Key.Left);
        stage.Key(Key.Space);

        Assert.Equal("t0", stage.Shell.ActiveSession!.Title);
        Assert.True(stage.TerminalFocused);
    }

    // Entf gibt es nicht, wie unter Windows: Gehalten schlösse es die ganze Reihe, und beendete ein Server den Reiter, auf dem
    // der Fokus liegt, träfe eine Taste, die schon unterwegs ist, den nächsten.
    [AvaloniaTheory]
    [InlineData(Key.Delete)]
    [InlineData(Key.Back)]
    public void No_key_on_a_tab_closes_it(Key key)
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Shortcut("view.nextPane");
        stage.Key(Key.Home);

        stage.Key(key);
        stage.Key(key);

        Assert.Equal("t0 t1 t2", stage.Order);
        Assert.Same(stage.Tab(0), stage.Focused);
    }

    // Was ein Server schließt, lässt den Fokus bei den Reitern: Läge er nirgends, nähme ihn das Terminal.
    [AvaloniaFact]
    public void A_tab_that_closes_under_the_focus_leaves_it_on_its_neighbour()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Shortcut("view.nextPane");
        stage.Key(Key.Home);

        Close(0);
        Assert.Equal("t1 t2", stage.Order);
        Assert.Same(stage.Tab(0), stage.Focused);

        stage.Key(Key.End);
        Close(1);
        Assert.Equal("t1", stage.Order);
        Assert.Same(stage.Tab(0), stage.Focused);
        Assert.False(stage.TerminalFocused);

        Close(0);
        Assert.Equal(string.Empty, stage.Order);
        Assert.True(stage.Shows("Home"));
        Assert.False(stage.TerminalFocused);

        void Close(int index)
        {
            stage.Shell.CloseSession(stage.Shell.Sessions[index]);
            stage.Run();
        }
    }

    [AvaloniaFact]
    public void A_tab_that_is_moved_keeps_the_focus()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Shortcut("view.nextPane");

        stage.Key(Key.PageUp, RawInputModifiers.Control | RawInputModifiers.Shift);

        Assert.Equal("t0 t2 t1", stage.Order);
        Assert.Same(stage.Tab(1), stage.Focused);
    }

    [AvaloniaFact]
    public void F2_renames()
    {
        using var stage = new WindowStage(tabs: 2);
        List<(string, string, string)> asked = [];
        stage.Window.AskText = (title, label, text) =>
        {
            asked.Add((title, label, text));
            return Task.FromResult<string?>("new name");
        };
        stage.Shortcut("view.nextPane");
        stage.Key(Key.Left);

        stage.Key(Key.F2);

        Assert.Equal([(L.Get("RenameTabTitle"), L.Get("RenameTabLabel"), "t0")], asked);
        Assert.Equal("new name t1", stage.Order);
    }

    [AvaloniaFact]
    public void A_rename_that_is_cancelled_changes_nothing_and_one_that_fails_is_logged()
    {
        using var stage = new WindowStage();
        stage.Window.AskText = (_, _, _) => Task.FromResult<string?>(null);
        stage.Shell.RunCommand("session.rename");
        Assert.Equal("t0", stage.Order);
        Assert.Equal(0, stage.Test.Log.Count);

        stage.Window.AskText = (_, _, _) => throw new InvalidOperationException("no window");
        stage.Shell.RunCommand("session.rename");
        Assert.Equal("t0", stage.Order);
        Assert.Equal(1, stage.Test.Log.Count);
    }

    // Mit Tab geht es in einem Schritt auf den aktiven Reiter und wieder hinaus.
    [AvaloniaFact]
    public void Tab_stops_once_at_the_tabs()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Shell.ActiveSession = stage.Shell.Sessions[1];
        stage.Find<Button>("HomeButton").Focus();

        stage.Key(Key.Tab);
        Assert.Same(stage.Tab(1), stage.Focused);
        stage.Key(Key.Tab);
        Assert.Same(stage.Find<Button>("AddButton"), stage.Focused);
        stage.Key(Key.Tab);
        Assert.Same(stage.Find<TextBox>("PaletteBox"), stage.Focused);
        stage.Key(Key.Tab);
        Assert.Same(stage.Find<Button>("FilesButton"), stage.Focused);
        stage.Key(Key.Tab, RawInputModifiers.Shift);
        stage.Key(Key.Tab, RawInputModifiers.Shift);
        stage.Key(Key.Tab, RawInputModifiers.Shift);
        Assert.Same(stage.Tab(1), stage.Focused);
    }

    [AvaloniaTheory]
    [InlineData(Key.Tab, RawInputModifiers.Control, "t0")]
    [InlineData(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, "t1")]
    public void The_shortcuts_of_the_app_work_in_the_window(Key key, RawInputModifiers modifiers, string active)
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Find<Button>("AddButton").Focus();

        stage.Key(key, modifiers);

        Assert.Equal(active, stage.Shell.ActiveSession!.Title);
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void The_shortcut_to_close_leaves_the_focus_where_it_is()
    {
        using var stage = new WindowStage(tabs: 3);
        var add = stage.Find<Button>("AddButton");
        add.Focus();

        stage.Key(Key.W, RawInputModifiers.Control | RawInputModifiers.Shift);

        Assert.Equal("t0 t1", stage.Order);
        Assert.Same(add, stage.Focused);
    }

    [AvaloniaFact]
    public void Closing_from_the_terminal_leads_into_the_next_terminal()
    {
        using var stage = new WindowStage(tabs: 2);
        Assert.True(stage.TerminalFocused);

        stage.Shortcut("session.close");
        Assert.Equal("t0", stage.Order);
        Assert.True(stage.TerminalFocused);
    }

    // --- Menü ---

    private static MenuFlyout OpenMenu(WindowStage stage, Control at)
    {
        at.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = at });
        stage.Run();
        Assert.NotNull(stage.Menu);
        return stage.Menu;
    }

    [AvaloniaFact]
    public void The_menu_of_a_tab_has_what_windows_has_and_belongs_to_that_tab()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Connect(stage.Shell.Sessions[0]);

        var menu = OpenMenu(stage, stage.Tab(0));

        Assert.Equal("t0", stage.Shell.ActiveSession!.Title);
        var names = WindowStage.Names(menu);
        Assert.Equal("Split terminal: side by side, Ctrl+Shift+E", names[0]);
        Assert.Contains(L.Get("CmdRenameTab"), names);
        Assert.Contains("Close tab, Ctrl+Shift+W", names);
        Assert.Contains(L.Get("CmdPinTab"), names);
        Assert.DoesNotContain(L.Get("CmdUnpinTab"), names);
        Assert.Contains(L.Get("CmdDetachTab"), names);
        Assert.Equal("Split terminal with …", names[^1]);
        Assert.All(Enumerable.Range(1, names.Count - 1), index => Assert.False(names[index] == "-" && names[index - 1] == "-"));
        menu.Hide();
    }

    [AvaloniaFact]
    public void An_entry_does_what_it_says()
    {
        using var stage = new WindowStage(tabs: 2);
        var menu = OpenMenu(stage, stage.Tab(0));

        Choose(stage, menu, L.Get("CmdPinTab"));

        Assert.True(stage.Shell.Sessions[0].IsPinned);
    }

    // Während das Menü offen ist, kann sein Reiter von selbst enden. Was dann gewählt wird, träfe den, der nachrückt.
    [AvaloniaTheory]
    [InlineData("session.close")]
    [InlineData("session.closeOthers")]
    [InlineData("session.pin")]
    [InlineData("split")]
    public void An_entry_of_a_tab_that_is_gone_does_nothing(string id)
    {
        using var stage = new WindowStage(tabs: 4);
        var menu = OpenMenu(stage, stage.Tab(0));

        stage.Shell.CloseSession(stage.Shell.Sessions[0]);
        stage.Run();
        Pick(stage, menu, id);

        Assert.Equal("t1 t2 t3", stage.Order);
        Assert.DoesNotContain(stage.Shell.Sessions, session => session.IsPinned);
        Assert.Single(stage.Shell.Layout.Panes);
    }

    // Wechselt unterdessen nur der aktive Reiter (tmux, ein Hinweis), gilt der Eintrag weiter dem, zu dem das Menü gehört.
    [AvaloniaTheory]
    [InlineData("session.close")]
    [InlineData("session.pin")]
    [InlineData("split")]
    public void An_entry_belongs_to_the_tab_of_its_menu_even_if_another_is_active_by_then(string id)
    {
        using var stage = new WindowStage(tabs: 4);
        var menu = OpenMenu(stage, stage.Tab(1));
        var session = stage.Shell.Sessions[1];

        stage.Shell.ActiveSession = stage.Shell.Sessions[2];
        Pick(stage, menu, id);

        switch (id)
        {
            case "session.close":
                Assert.Equal("t0 t2 t3", stage.Order);
                break;
            case "session.pin":
                Assert.Same(session, stage.Shell.Sessions.Single(one => one.IsPinned));
                break;
            default:
                Assert.Equal(["t1", "t3"], stage.Shell.Layout.Panes.Select(pane => pane.Title));
                break;
        }
    }

    private static void Pick(WindowStage stage, MenuFlyout menu, string id)
    {
        if (id == "split")
        {
            menu.Items.OfType<MenuItem>().Last().Items.OfType<MenuItem>().Last().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
            stage.Run();
            return;
        }

        var command = stage.Shell.Commands.Single(entry => entry.Id == id);
        Choose(stage, menu, command.Shortcut is { } shortcut ? $"{command.Title}, {shortcut.Display}" : command.Title);
    }

    [AvaloniaFact]
    public void Another_session_comes_beside_it_from_the_menu()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Shortcut("view.nextPane");
        stage.Key(Key.Home);
        var menu = OpenMenu(stage, stage.Tab(0));
        var with = menu.Items.OfType<MenuItem>().Last();
        Assert.Equal(["t1", "t2"], with.Items.OfType<MenuItem>().Select(item => AutomationProperties.GetName(item)));

        with.Items.OfType<MenuItem>().Last().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide();
        stage.Run();

        Assert.Equal(["t0", "t2"], stage.Shell.Layout.Panes.Select(pane => pane.Title));
        Assert.True(Assert.IsType<SplitBranch<SessionViewModel>>(stage.Shell.Layout.Tree).SideBySide);
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void A_line_stands_only_between_two_entries()
    {
        using var stage = new WindowStage(tabs: 2);
        var menu = new MenuFlyout();
        CommandMenus.Fill(menu.Items, stage.Shell, [null, "session.reattach", null, "session.pin", null, "session.reattach", null, "session.close", null], _ => { });

        Assert.Equal([L.Get("CmdPinTab"), "-", $"{L.Get("CmdCloseTab")}, Ctrl+Shift+W"], WindowStage.Names(menu));
    }

    private static void Choose(WindowStage stage, MenuFlyout menu, string name)
    {
        var item = menu.Items.OfType<MenuItem>().Single(entry => AutomationProperties.GetName(entry) == name);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide();
        stage.Run();
    }

    [AvaloniaFact]
    public void Plus_offers_the_servers_and_a_local_terminal()
    {
        using var stage = new WindowStage();
        stage.Click(stage.Find<Button>("AddButton"));
        var menu = stage.Menu!;
        var group = stage.Shell.ProfileGroups[0];
        var names = WindowStage.Names(menu);

        Assert.Equal(group.Name, names[0]);
        Assert.False(menu.Items.OfType<MenuItem>().First().IsEnabled);
        Assert.Equal($"{group.Profiles[0].Name}, {group.Profiles[0].Address}", names[1]);
        Assert.StartsWith(L.Get("CmdNewLocal"), names[^1], StringComparison.Ordinal);

        Choose(stage, menu, names[1]);

        Assert.Equal(2, stage.Shell.Sessions.Count);
        Assert.Same(group.Profiles[0], stage.Shell.ActiveSession!.Profile);
        Assert.True(stage.TerminalFocused);
    }

    // Auf der Startseite ist „+“ der Weg hinein, auch mit der Tastatur.
    [AvaloniaFact]
    public void From_the_empty_window_the_keyboard_leads_to_a_terminal()
    {
        using var stage = new WindowStage(tabs: 0);
        Assert.True(stage.Shows("Home"));
        Assert.False(stage.Shows("SplitButton"));
        Assert.Equal(0, stage.Created);

        stage.Key(Key.F6);
        Assert.Same(stage.Find<Button>("HomeButton"), stage.Focused);
        stage.Key(Key.Tab);
        Assert.Same(stage.Find<Button>("AddButton"), stage.Focused);
        stage.Key(Key.Enter);
        Choose(stage, stage.Menu!, WindowStage.Names(stage.Menu!)[1]);
        Assert.Single(stage.Shell.Sessions);
        Assert.False(stage.Shows("Home"));
        Assert.Equal(1, stage.Created);

        stage.View.Ready();
        Assert.True(stage.TerminalFocused);
    }

    // --- Viele ---

    [AvaloniaFact]
    public void Twenty_tabs_scroll_and_the_active_one_is_in_view()
    {
        using var stage = new WindowStage(tabs: 2);
        Assert.False(stage.Shows("Overflow"));
        for (var index = 0; index < 18; index++)
        {
            stage.Open();
        }

        stage.Run();
        Assert.Equal(20, stage.Tabs.Count);
        Assert.True(stage.Shows("Overflow"));
        Assert.True(InView(19));
        Assert.False(InView(0));

        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        stage.Run();
        Assert.True(InView(0));
        Assert.False(InView(19));

        stage.Click(stage.Find<Button>("RightButton"));
        Assert.False(InView(0));
        stage.Click(stage.Find<Button>("LeftButton"));
        Assert.True(InView(0));

        // Was hineinpasst, braucht keine Pfeile.
        stage.Shell.CloseOthers(stage.Shell.Sessions[0]);
        stage.Run();
        Assert.False(stage.Shows("Overflow"));

        bool InView(int index)
        {
            var scroller = stage.Find<ScrollViewer>("Scroller");
            var left = stage.Tab(index).TranslatePoint(default, scroller)!.Value.X;
            return left >= -1 && left + stage.Tab(index).Bounds.Width <= scroller.Bounds.Width + 1;
        }
    }

    [AvaloniaFact]
    public void Many_tabs_leave_room_to_drag_the_window_and_for_the_buttons()
    {
        using var stage = new WindowStage(tabs: 20);
        stage.Window.Width = 900;
        stage.Run();
        stage.Run();

        var add = stage.Find<Button>("AddButton");
        var split = stage.Find<Button>("SplitButton");
        var right = add.TranslatePoint(new Point(add.Bounds.Width, 0), stage.Window)!.Value.X;
        var buttons = split.TranslatePoint(default, stage.Window)!.Value.X;
        Assert.True(buttons - right >= TabRow.DragRoom - 1, $"{right} {buttons}");
        Assert.True(stage.Find<Button>("CloseButton").TranslatePoint(new Point(46, 0), stage.Window)!.Value.X <= 901);
        Assert.True(stage.Find<ScrollViewer>("Scroller").Bounds.Width > 100);
    }

    [AvaloniaFact]
    public void The_list_of_all_tabs_names_each_and_selects()
    {
        using var stage = new WindowStage(tabs: 20);
        stage.Click(stage.Find<Button>("AllButton"));
        var menu = stage.Menu!;

        Assert.Equal(stage.Shell.Sessions.Select(TabText.Name), WindowStage.Names(menu));
        Assert.Equal(19, menu.Items.OfType<MenuItem>().ToList().FindIndex(item => item.IsChecked));

        Choose(stage, menu, TabText.Name(stage.Shell.Sessions[3]));
        Assert.Equal("t3", stage.Shell.ActiveSession!.Title);
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void A_long_title_does_not_push_the_others_away()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shell.Sessions[0].Rename(new string('w', 60));
        stage.Run();

        Assert.InRange(stage.Tab(0).Bounds.Width, 100, 260);
        Assert.True(stage.Tab(1).Bounds.Width > 40);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_tabs_are_there_with_either_title_bar(bool system)
    {
        using var stage = new WindowStage(tabs: 2, new AppSettings { SystemTitleBar = system });

        Assert.True(stage.Tab(0).IsEffectivelyVisible);
        stage.Click(stage.Tab(0));
        Assert.Equal("t0", stage.Shell.ActiveSession!.Title);
        Assert.Equal(!system, stage.Find<StackPanel>("Buttons").IsVisible);
    }

    // --- Sprachausgabe ---

    [AvaloniaFact]
    public void A_screen_reader_finds_a_list_of_tabs_with_the_selected_one()
    {
        using var stage = new WindowStage(tabs: 3);
        var list = WindowStage.Peer(stage.Strip);
        Assert.Equal(AutomationControlType.Tab, list.GetAutomationControlType());
        Assert.Equal("Open sessions", list.GetName());

        var tabs = list.GetChildren();
        Assert.Equal(3, tabs.Count);
        Assert.All(tabs, tab => Assert.Equal(AutomationControlType.TabItem, tab.GetAutomationControlType()));
        Assert.Equal(["t0, Disconnected", "t1, Disconnected", "t2, Disconnected"], tabs.Select(tab => tab.GetName()));
        Assert.Equal([false, false, true], tabs.Select(tab => tab.GetProvider<ISelectionItemProvider>()!.IsSelected));

        var selection = list.GetProvider<ISelectionProvider>()!;
        Assert.False(selection.CanSelectMultiple);
        Assert.Same(tabs[2], Assert.Single(selection.GetSelection()));
        Assert.Same(selection, tabs[0].GetProvider<ISelectionItemProvider>()!.SelectionContainer);
        Assert.Equal(["1/3", "2/3", "3/3"], stage.Tabs.Select(tab => $"{AutomationProperties.GetPositionInSet(tab)}/{AutomationProperties.GetSizeOfSet(tab)}"));

        stage.Shell.ShowHome();
        Assert.Empty(selection.GetSelection());
    }

    [AvaloniaFact]
    public void It_selects_and_closes_and_hears_of_the_change()
    {
        using var stage = new WindowStage(tabs: 2);
        var list = WindowStage.Peer(stage.Strip);
        var changes = 0;
        list.PropertyChanged += (_, e) => changes += e.Property == SelectionPatternIdentifiers.SelectionProperty ? 1 : 0;

        list.GetChildren()[0].GetProvider<ISelectionItemProvider>()!.Select();
        stage.Run();
        Assert.Equal("t0", stage.Shell.ActiveSession!.Title);
        Assert.Equal(1, changes);

        var close = Assert.Single(list.GetChildren()[0].GetChildren());
        Assert.Equal("Close tab: t0", close.GetName());
        close.GetProvider<IInvokeProvider>()!.Invoke();
        stage.Run();
        Assert.Equal("t1", stage.Order);
    }

    [AvaloniaFact]
    public void What_changes_at_a_session_changes_the_name_that_is_read()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Connect(stage.Shell.Sessions[0]);
        stage.Connect(stage.Shell.Sessions[1]);
        var peer = WindowStage.Peer(stage.Tab(0));
        List<string?> names = [];
        peer.PropertyChanged += (_, e) =>
        {
            if (e.Property == AutomationElementIdentifiers.NameProperty)
            {
                names.Add(peer.GetName());
            }
        };

        stage.Shell.OnTerminalBell(stage.Shell.Sessions[0]);
        Assert.EndsWith(", Bell", peer.GetName(), StringComparison.Ordinal);
        Assert.Contains(", Bell", ToolTip.GetTip(stage.Tab(0)) is string tip ? tip.Replace(" · ", ", ") : string.Empty, StringComparison.Ordinal);

        stage.Shell.Sessions[0].Disconnect();
        Assert.Contains("Disconnected", peer.GetName(), StringComparison.Ordinal);
        Assert.Contains(names, name => name!.Contains("Bell", StringComparison.Ordinal));
        Assert.Contains(names, name => name!.Contains("Disconnected", StringComparison.Ordinal));
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.German)]
    [InlineData(AppLanguage.English)]
    [InlineData(AppLanguage.French)]
    [InlineData(AppLanguage.Spanish)]
    public void Every_button_of_the_title_bar_has_a_name_in_each_language(AppLanguage language)
    {
        using var stage = new WindowStage(tabs: 20, language: language);
        foreach (var (button, key) in ((string, string)[])[("HomeButton", "CmdHome"), ("AddButton", "TabsOpen"), ("AllButton", "TabsAll"), ("LeftButton", "TabsScrollLeft"), ("RightButton", "TabsScrollRight"), ("SplitButton", "SplitMenu"), ("LookButton", "TerminalThemeLabel"), ("FindButton", "CmdFind")])
        {
            Assert.Equal(L.Get(key), WindowStage.Peer(stage.Find<Button>(button)).GetName());
        }
    }

    // Eine Sprachausgabe, die schon lief, bevor es Reiter gab, findet sie – und keinen, der fort ist.
    [AvaloniaFact]
    public void A_screen_reader_hears_of_tabs_that_come_and_go()
    {
        using var stage = new WindowStage(tabs: 2);
        var peer = WindowStage.Peer(stage.Find<SessionTabs>("Tabs"));
        Assert.Equal(2, peer.GetChildren().Count);
        var told = 0;
        peer.ChildrenChanged += (_, _) => told++;

        stage.Shell.CloseSession(stage.Shell.Sessions[0]);
        stage.Run();
        Assert.Single(peer.GetChildren());
        Assert.NotEqual(0, told);

        told = 0;
        stage.Shell.QuickConnect("deploy@build.example");
        stage.Run();
        Assert.Equal(2, peer.GetChildren().Count);
        Assert.NotEqual(0, told);
    }

    // Ein Reiter, der zu ist, hört nicht weiter zu.
    [AvaloniaFact]
    public void A_closed_tab_lets_go_of_its_session()
    {
        using var stage = new WindowStage(tabs: 2);
        var tab = stage.Tab(0);
        var session = tab.Session!;

        stage.Shell.CloseSession(session);
        stage.Run();

        Assert.Null(tab.Session);
        var name = AutomationProperties.GetName(tab);
        session.Rename("later");
        Assert.Equal(name, AutomationProperties.GetName(tab));
    }
}
