using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Tests;

/// <summary>Das Hauptfenster: Titel, Titelleiste, Rahmen, Platz, Schließen, Hinweise.</summary>
public sealed class MainWindowTests
{
    private static T Find<T>(Visual root, string name) where T : Control
        => root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static string NameOf(Control control) => ControlAutomationPeer.CreatePeerForElement(control).GetName();

    // Titel und Sprache

    [AvaloniaTheory]
    [InlineData(AppLanguage.German, "Startseite – NexusSSH", "Neuer Server")]
    [InlineData(AppLanguage.English, "Home – NexusSSH", "New server")]
    [InlineData(AppLanguage.French, "Accueil – NexusSSH", "Nouveau serveur")]
    [InlineData(AppLanguage.Spanish, "Inicio – NexusSSH", "Nuevo servidor")]
    public void The_window_speaks_the_language_chosen(AppLanguage language, string title, string newServer)
    {
        using var test = new TestWindow(language: language);
        test.Show();

        Assert.True(test.Window.IsVisible);
        Assert.Equal(title, test.Window.Title);
        Assert.Equal(newServer, NameOf(Find<Button>(test.Window, "NewServerButton")));
    }

    [AvaloniaFact]
    public void The_title_follows_the_active_session()
    {
        using var test = new TestWindow();
        test.Show();

        var session = test.Connect();
        Assert.Equal($"{session.Title} – NexusSSH", test.Window.Title);

        session.Rename("renamed", fromServer: true);
        Assert.Equal($"{session.Profile.Name} – NexusSSH", test.Window.Title);

        // Derselbe Text, aber vom Benutzer.
        session.Rename("renamed");
        Assert.Equal("renamed – NexusSSH", test.Window.Title);

        test.Shell.ShowHome();
        Assert.Equal("Home – NexusSSH", test.Window.Title);
    }

    // Titelleiste

    [AvaloniaTheory]
    [InlineData(AppLanguage.German, "Minimieren", "Maximieren", "Verkleinern", "Schließen")]
    [InlineData(AppLanguage.English, "Minimize", "Maximize", "Restore", "Close")]
    [InlineData(AppLanguage.French, "Réduire", "Agrandir", "Restaurer", "Fermer")]
    [InlineData(AppLanguage.Spanish, "Minimizar", "Maximizar", "Restaurar", "Cerrar")]
    public void The_buttons_of_the_title_bar_have_names_that_are_read_aloud(AppLanguage language, string minimize, string maximize, string restore, string close)
    {
        using var test = new TestWindow(language: language);
        test.Show();
        var button = Find<Button>(test.Window, "MaximizeButton");

        Assert.Equal(minimize, NameOf(Find<Button>(test.Window, "MinimizeButton")));
        Assert.Equal(maximize, NameOf(button));
        Assert.Equal(close, NameOf(Find<Button>(test.Window, "CloseButton")));

        test.Window.WindowState = WindowState.Maximized;
        Obey(test);
        Assert.Equal(restore, NameOf(button));
        Assert.Equal(restore, ToolTip.GetTip(button));

        test.Window.WindowState = WindowState.Normal;
        Assert.Equal(maximize, NameOf(button));
    }

    [AvaloniaFact]
    public void The_buttons_of_the_title_bar_do_what_they_say_and_leave_the_focus_alone()
    {
        using var test = new TestWindow();
        test.Show();
        var maximize = Find<Button>(test.Window, "MaximizeButton");
        Assert.All(["MinimizeButton", "MaximizeButton", "CloseButton"], name => Assert.False(Find<Button>(test.Window, name).Focusable));

        Click(maximize);
        Assert.Equal(WindowState.Maximized, test.Window.WindowState);
        Click(maximize);
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
        Click(Find<Button>(test.Window, "MinimizeButton"));
        Assert.Equal(WindowState.Minimized, test.Window.WindowState);

        Click(Find<Button>(test.Window, "CloseButton"));
        Assert.False(test.Window.IsVisible);
    }

    [AvaloniaFact]
    public void A_double_click_on_the_empty_bar_maximizes_and_restores()
    {
        using var test = new TestWindow();
        test.Show();
        var bar = new Point(300, 24);

        DoubleClick(bar);
        Assert.Equal(WindowState.Maximized, test.Window.WindowState);
        DoubleClick(bar);
        Assert.Equal(WindowState.Normal, test.Window.WindowState);

        void DoubleClick(Point at)
        {
            for (var click = 0; click < 2; click++)
            {
                test.Window.MouseDown(at, MouseButton.Left);
                test.Window.MouseUp(at, MouseButton.Left);
            }

            // Der nächste Doppelklick ist keiner aus drei und vier: dazwischen woanders.
            test.Window.MouseDown(new Point(500, 400), MouseButton.Left);
            test.Window.MouseUp(new Point(500, 400), MouseButton.Left);
        }
    }

    [AvaloniaFact]
    public void The_bar_has_room_for_tabs_and_for_the_buttons_of_the_panes()
    {
        using var test = new TestWindow();
        var bar = test.Window.FindControl<TitleBar>("TitleBar")!;
        bar.Tabs = new TextBlock { Name = "SomeTabs" };
        bar.Actions = new TextBlock { Name = "SomeActions" };
        test.Show();

        Assert.True(Find<TextBlock>(test.Window, "SomeTabs").Bounds.Width > 400);
        Assert.True(Find<TextBlock>(test.Window, "SomeActions").IsVisible);
    }

    // Rahmen

    [AvaloniaFact]
    public void Its_own_title_bar_is_the_default_with_grips_on_every_edge()
    {
        using var test = new TestWindow();
        test.Show();
        var grips = Find<ResizeGrips>(test.Window, "Grips");

        Assert.Equal(WindowDecorations.None, test.Window.WindowDecorations);
        Assert.True(Find<StackPanel>(test.Window, "Buttons").IsVisible);
        Assert.True(grips.IsVisible);
        Assert.Equal(
            Enum.GetValues<WindowEdge>().Order(),
            grips.Children.Select(grip => (WindowEdge)grip.Tag!).Order());
        Assert.Equal(new Thickness(1), Find<Border>(test.Window, "Edge").BorderThickness);

        // Maximiert lägen Rand und Griffe am Rand des Bildschirms unter der Maus.
        test.Window.WindowState = WindowState.Maximized;
        Obey(test);
        Assert.False(grips.IsVisible);
        Assert.Equal(new Thickness(0), Find<Border>(test.Window, "Edge").BorderThickness);
    }

    [AvaloniaTheory]
    [InlineData(0, 300, WindowEdge.West)]
    [InlineData(1199, 300, WindowEdge.East)]
    [InlineData(600, 0, WindowEdge.North)]
    [InlineData(600, 799, WindowEdge.South)]
    [InlineData(1, 1, WindowEdge.NorthWest)]
    [InlineData(1198, 1, WindowEdge.NorthEast)]
    [InlineData(1, 798, WindowEdge.SouthWest)]
    [InlineData(1198, 798, WindowEdge.SouthEast)]
    public void At_each_edge_lies_its_grip(double x, double y, WindowEdge edge)
    {
        using var test = new TestWindow(new AppSettings { WindowWidth = 1200, WindowHeight = 800 });
        test.Show();

        Assert.Equal(edge, (test.Window.InputHitTest(new Point(x, y)) as Control)?.Tag);
    }

    [AvaloniaFact]
    public void Only_the_edges_belong_to_the_grips()
    {
        using var test = new TestWindow(new AppSettings { WindowWidth = 1200, WindowHeight = 800 });
        test.Show();

        foreach (var point in (Point[])[new(ResizeGrips.Thickness + 1, 300), new(600, ResizeGrips.Thickness + 1), new(600, 400), new(1180, 24)])
        {
            Assert.False((test.Window.InputHitTest(point) as Control)?.Parent is ResizeGrips, point.ToString());
        }
    }

    [AvaloniaFact]
    public void With_the_bar_of_the_system_the_window_draws_neither_buttons_nor_frame()
    {
        using var test = new TestWindow(new AppSettings { SystemTitleBar = true });
        test.Show();

        Assert.Equal(WindowDecorations.Full, test.Window.WindowDecorations);
        Assert.False(Find<StackPanel>(test.Window, "Buttons").IsVisible);
        Assert.False(Find<ResizeGrips>(test.Window, "Grips").IsVisible);
        Assert.Equal(new Thickness(0), Find<Border>(test.Window, "Edge").BorderThickness);

        // Die Zeile mit den Reitern bleibt, gezogen wird an der Leiste des Systems.
        Assert.True(test.Window.FindControl<TitleBar>("TitleBar")!.IsVisible);
    }

    // sway kachelt und zeichnet über jedes gekachelte Fenster seine Leiste, gleich was das Fenster wünscht (_MOTIF_WM_HINTS gilt dort nur
    // schwebenden): Die eigenen Knöpfe stünden ein zweites Mal darunter. Dort gilt die Leiste des Systems, ohne dass es gespeichert wird.
    [AvaloniaFact]
    public void Where_the_desktop_draws_its_bar_anyway_the_window_draws_no_second_one()
    {
        using var test = new TestWindow();
        test.Show();
        var item = MenuOf(test).Single(entry => entry.ToggleType == MenuItemToggleType.CheckBox);

        test.Window.DesktopDrawsBar = true;

        Assert.Equal(WindowDecorations.Full, test.Window.WindowDecorations);
        Assert.False(Find<StackPanel>(test.Window, "Buttons").IsVisible);
        Assert.False(Find<ResizeGrips>(test.Window, "Grips").IsVisible);
        Assert.Equal(new Thickness(0), Find<Border>(test.Window, "Edge").BorderThickness);
        Assert.True(item.IsChecked);
        Assert.False(item.IsEnabled);
        Assert.False(test.Settings.SystemTitleBar);

        // Das Kästchen in den Einstellungen sagt dasselbe wie der Eintrag im Menü.
        var box = test.Window.Settings.GetLogicalDescendants().OfType<CheckBox>().Single(control => control.Name == "SystemTitleBarBox");
        Assert.True(box.IsChecked);
        Assert.False(box.IsEnabled);
        Assert.False(test.Settings.SystemTitleBar);

        test.Window.DesktopDrawsBar = false;
        Assert.Equal(WindowDecorations.None, test.Window.WindowDecorations);
        Assert.True(item.IsEnabled);
        Assert.False(box.IsChecked);
        Assert.True(box.IsEnabled);
        box.IsChecked = true;
        Assert.True(test.Settings.SystemTitleBar);
        Assert.Equal(WindowDecorations.Full, test.Window.WindowDecorations);
    }

    [Theory]
    [InlineData("/run/user/1000/sway-ipc.1000.42.sock", null, true)]
    [InlineData(null, "sway", true)]
    [InlineData("", "GNOME", false)]
    [InlineData(null, "XFCE", false)]
    [InlineData(null, null, false)]
    public void Sway_is_known_by_its_socket_or_the_name_of_the_desktop(string? socket, string? desktop, bool sway)
        => Assert.Equal(sway, Interop.Sway.IsDesktop(name => name switch
        {
            "SWAYSOCK" => socket,
            "XDG_CURRENT_DESKTOP" => desktop,
            _ => null,
        }));

    [AvaloniaFact]
    public void The_menu_of_the_bar_switches_and_the_choice_is_remembered()
    {
        using var test = new TestWindow();
        test.Show();
        var item = MenuOf(test).Single(entry => entry.ToggleType == MenuItemToggleType.CheckBox);
        Assert.Equal("System title bar", item.Header);
        Assert.False(item.IsChecked);

        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(WindowDecorations.Full, test.Window.WindowDecorations);
        Assert.True(test.Settings.SystemTitleBar);
        Assert.True(item.IsChecked);

        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(WindowDecorations.None, test.Window.WindowDecorations);
        Assert.False(test.Settings.SystemTitleBar);
        Assert.False(item.IsChecked);
    }

    [AvaloniaFact]
    public void Every_entry_of_the_menu_of_the_bar_has_a_text()
    {
        using var test = new TestWindow();
        test.Show();

        Assert.Equal(["Minimize", "Maximize", "Close", "System title bar"], MenuOf(test).Select(item => item.Header));
        test.Window.WindowState = WindowState.Maximized;
        Obey(test);
        Assert.Equal("Restore", MenuOf(test).ElementAt(1).Header);
    }

    private static IEnumerable<MenuItem> MenuOf(TestWindow test)
        => Assert.IsType<MenuFlyout>(Find<Grid>(test.Window, "Bar").ContextFlyout).Items.OfType<MenuItem>();

    // Platz

    [AvaloniaFact]
    public void The_window_opens_where_and_as_it_was()
    {
        using var test = new TestWindow(new AppSettings { WindowX = 40, WindowY = 30, WindowWidth = 1000, WindowHeight = 700, WindowMaximized = true });
        test.Show();

        Assert.Equal(new PixelPoint(40, 30), test.Window.Position);
        Assert.Equal(new Size(1000, 700), test.Window.ClientSize);

        // Erst nach dem Zeigen maximiert, auf Zuruf.
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
        test.Window.RestoreMaximized();
        test.Window.Rest();
        Assert.Equal(WindowState.Maximized, test.Window.WindowState);
    }

    [AvaloniaFact]
    public void A_place_on_a_screen_that_is_gone_comes_back_into_view()
    {
        using var test = new TestWindow(new AppSettings { WindowX = 9000, WindowY = 9000, WindowWidth = 1000, WindowHeight = 700 });
        test.Show();

        var screen = test.Window.Screens.Primary!.WorkingArea;
        Assert.InRange(test.Window.Position.X, screen.X, screen.Right - 120);
        Assert.InRange(test.Window.Position.Y, screen.Y, screen.Bottom - 48);
    }

    // Ohne gemerkten Platz darf die Vorgabe auch dann nicht über die Arbeitsfläche ragen, wenn sie oben bei Y == 0 beginnt.
    [AvaloniaFact]
    public void Without_a_saved_place_the_window_fits_a_working_area_starting_at_zero()
    {
        var atZero = MainWindow.InitialPlace(new AppSettings { WindowWidth = 1440, WindowHeight = 880 }, new WindowBounds(0, 0, 1280, 720));
        Assert.Equal((1280, 720), (atZero.Width, atZero.Height));

        var withBar = MainWindow.InitialPlace(new AppSettings { WindowWidth = 1440, WindowHeight = 880 }, new WindowBounds(0, 28, 1280, 692));
        Assert.Equal((1280, 692), (withBar.Width, withBar.Height));

        var saved = MainWindow.InitialPlace(new AppSettings { WindowX = 40, WindowY = 30, WindowWidth = 1000, WindowHeight = 700 }, new WindowBounds(0, 0, 1280, 720));
        Assert.Equal(new WindowBounds(40, 30, 1000, 700), saved);

        PixelRect work;
        double scaling;
        using (var probe = new TestWindow())
        {
            var primary = probe.Window.Screens.Primary!;
            work = primary.WorkingArea;
            scaling = primary.Scaling > 0 ? primary.Scaling : probe.Window.RenderScaling;
        }

        using var test = new TestWindow(new AppSettings { WindowWidth = work.Width + 400, WindowHeight = work.Height + 300 });
        test.Show();

        Assert.Equal(work.Width / scaling, test.Window.Width);
        Assert.Equal(work.Height / scaling, test.Window.Height);
    }

    [AvaloniaFact]
    public void Closing_remembers_the_normal_window()
    {
        using var test = new TestWindow(new AppSettings { WindowX = 40, WindowY = 30, WindowWidth = 1000, WindowHeight = 700 });
        test.Show();
        test.Window.Position = new PixelPoint(60, 50);
        test.Window.Close();

        Assert.Equal((60, 50, 1000, 700, false), (test.Settings.WindowX, test.Settings.WindowY, test.Settings.WindowWidth, test.Settings.WindowHeight, test.Settings.WindowMaximized));
    }

    // Nicht erst beim Schließen: Endet die App anders (die Sitzung des Desktops reißt ab), stünde sonst der Platz vom letzten Mal da.
    [AvaloniaFact]
    public void A_window_that_came_to_rest_is_remembered_without_closing()
    {
        using var test = new TestWindow(new AppSettings { WindowX = 40, WindowY = 30, WindowWidth = 1000, WindowHeight = 700 });
        test.Show();
        test.Window.Position = new PixelPoint(60, 50);
        test.Window.Rest();

        Assert.Equal((60, 50, 1000, 700, false), Kept(test));
    }

    // Was vor dem Maximieren beim Start gemerkt wird, ändert nicht, ob es maximiert wird: Das stand beim Öffnen fest.
    [AvaloniaFact]
    public void Coming_to_rest_before_the_window_is_maximized_again_does_not_keep_it_from_it()
    {
        using var test = Remembered();
        test.Show();
        test.Window.Rest();
        test.Window.RestoreMaximized();
        test.Window.Rest();

        Assert.Equal(WindowState.Maximized, test.Window.WindowState);
    }

    [AvaloniaFact]
    public void Closing_a_maximized_window_remembers_the_one_behind_it()
    {
        using var test = new TestWindow(new AppSettings { WindowX = 40, WindowY = 30, WindowWidth = 1000, WindowHeight = 700 });
        test.Show();
        test.Window.WindowState = WindowState.Maximized;

        // So meldet es X11: Das maximierte Fenster hat einen Platz und eine Größe, aber nicht die, die gemerkt werden.
        Obey(test);
        test.Window.Close();

        Assert.Equal((40, 30, 1000, 700, true), (test.Settings.WindowX, test.Settings.WindowY, test.Settings.WindowWidth, test.Settings.WindowHeight, test.Settings.WindowMaximized));
    }

    // Maximieren verlangt die App, tun muss es der Fenstermanager.

    private static readonly Dictionary<string, Action<TestWindow>> WaysToMaximize = new()
    {
        ["button"] = test => Click(Find<Button>(test.Window, "MaximizeButton")),
        ["menu"] = test => MenuOf(test).ElementAt(1).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)),
        ["double click"] = test =>
        {
            for (var click = 0; click < 2; click++)
            {
                test.Window.MouseDown(new Point(300, 24), MouseButton.Left);
                test.Window.MouseUp(new Point(300, 24), MouseButton.Left);
            }
        },
        ["start"] = test =>
        {
            test.Window.RestoreMaximized();
            test.Window.Rest();
        },
    };

    public static TheoryData<string> Ways() => new(WaysToMaximize.Keys);

    private static TestWindow Remembered() => new(new AppSettings { WindowX = 40, WindowY = 30, WindowWidth = 1000, WindowHeight = 700, WindowMaximized = true });

    // Was am Fenster zu sehen und vorzulesen ist.
    private static void AssertLooks(TestWindow test, bool maximized)
    {
        Assert.Equal(maximized ? "Restore" : "Maximize", NameOf(Find<Button>(test.Window, "MaximizeButton")));
        Assert.Equal(maximized ? "Restore" : "Maximize", MenuOf(test).ElementAt(1).Header);
        Assert.Equal(maximized, Find<Avalonia.Controls.Shapes.Path>(test.Window, "RestoreIcon").IsVisible);
        Assert.Equal(!maximized, Find<Avalonia.Controls.Shapes.Path>(test.Window, "MaximizeIcon").IsVisible);
        Assert.Equal(!maximized, Find<ResizeGrips>(test.Window, "Grips").IsVisible);
        Assert.Equal(new Thickness(maximized ? 0 : 1), Find<Border>(test.Window, "Edge").BorderThickness);
    }

    private static (int?, int?, int, int, bool) Kept(TestWindow test)
        => (test.Settings.WindowX, test.Settings.WindowY, test.Settings.WindowWidth, test.Settings.WindowHeight, test.Settings.WindowMaximized);

    [AvaloniaTheory]
    [MemberData(nameof(Ways))]
    public void A_window_manager_that_refuses_leaves_an_ordinary_window(string way)
    {
        using var test = Remembered();
        test.Show();
        WaysToMaximize[way](test);

        // Noch steht es aus: Gezeigt wird, was ist, nicht was verlangt wurde.
        AssertLooks(test, maximized: false);

        test.Window.Maximizing.Check();
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
        AssertLooks(test, maximized: false);

        test.Window.Close();
        Assert.Equal((40, 30, 1000, 700, false), Kept(test));
    }

    [AvaloniaTheory]
    [MemberData(nameof(Ways))]
    public void What_the_window_manager_has_not_done_is_not_remembered_even_before_the_time_is_up(string way)
    {
        using var test = Remembered();
        test.Show();
        WaysToMaximize[way](test);
        test.Window.Close();

        // Auch nicht, wenn danach noch einmal geschlossen wird (das Ende der App schließt alle Fenster).
        test.Window.Close();

        Assert.Equal((40, 30, 1000, 700, false), Kept(test));
    }

    [AvaloniaTheory]
    [MemberData(nameof(Ways))]
    public void A_window_manager_that_obeys_gets_a_maximized_window(string way)
    {
        using var test = Remembered();
        test.Show();
        WaysToMaximize[way](test);
        Obey(test);

        AssertLooks(test, maximized: true);
        test.Window.Maximizing.Check();
        Assert.Equal(WindowState.Maximized, test.Window.WindowState);
        AssertLooks(test, maximized: true);

        test.Window.Close();
        Assert.Equal((40, 30, 1000, 700, true), Kept(test));
    }

    [AvaloniaFact]
    public void What_the_window_manager_does_by_itself_counts_at_once()
    {
        using var test = Remembered();
        test.Show();
        test.Window.WindowState = WindowState.Maximized;
        Obey(test);
        AssertLooks(test, maximized: true);

        test.Window.Maximizing.Check();
        Assert.Equal(WindowState.Maximized, test.Window.WindowState);
        AssertLooks(test, maximized: true);
    }

    /// <summary>Der Benutzer oder der Fenstermanager schiebt und kachelt, während es aussteht: Das war es nicht.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(WaysAndOtherThings))]
    public void Moving_and_tiling_within_the_second_do_not_count(string way, int x, int y, int width, int height)
    {
        using var test = Remembered();
        test.Show();
        WaysToMaximize[way](test);
        Place(test, x, y, width, height);
        AssertLooks(test, maximized: false);

        test.Window.Maximizing.Check();
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
        AssertLooks(test, maximized: false);

        test.Window.Close();
        Assert.Equal((x, y, width, height, false), Kept(test));
    }

    public static TheoryData<string, int, int, int, int> WaysAndOtherThings()
    {
        var data = new TheoryData<string, int, int, int, int>();
        foreach (var way in WaysToMaximize.Keys)
        {
            data.Add(way, 0, 0, 1000, 700);
            data.Add(way, 0, 0, 960, 1040);
            data.Add(way, 10, 10, 1200, 800);
        }

        return data;
    }

    private static void Place(TestWindow test, int x, int y, int width, int height)
    {
        test.Window.Position = new PixelPoint(x, y);
        (test.Window.Width, test.Window.Height) = (width, height);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Kommt es erst spät, war es nicht die Antwort: Ein Fenster, das sway gleich danach über den ganzen Schirm kachelt, ist nicht maximiert.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(Ways))]
    public void What_comes_late_is_not_the_answer(string way)
    {
        using var test = Remembered();
        test.Show();
        var now = TimeSpan.FromMinutes(1);
        test.Window.Maximizing.Clock = () => now;
        WaysToMaximize[way](test);

        now += MaximizeWatch.Answer + TimeSpan.FromMilliseconds(1);
        Obey(test);
        AssertLooks(test, maximized: false);
        test.Window.Maximizing.Check();
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
        AssertLooks(test, maximized: false);
    }

    [AvaloniaTheory]
    [MemberData(nameof(Ways))]
    public void What_comes_in_time_is_the_answer_whatever_comes_after(string way)
    {
        using var test = Remembered();
        test.Show();
        var now = TimeSpan.FromMinutes(1);
        test.Window.Maximizing.Clock = () => now;
        WaysToMaximize[way](test);

        now += MaximizeWatch.Answer;
        Obey(test);
        now += TimeSpan.FromSeconds(5);
        AssertLooks(test, maximized: true);
        test.Window.Maximizing.Check();
        Assert.Equal(WindowState.Maximized, test.Window.WindowState);
        AssertLooks(test, maximized: true);
    }

    [AvaloniaFact]
    public void The_answer_has_less_time_than_the_fallback()
        => Assert.True(MaximizeWatch.Answer < TimeSpan.FromSeconds(1) && MaximizeWatch.Answer >= TimeSpan.FromMilliseconds(500));

    // Beim Start: erst, wenn das Fenster zur Ruhe gekommen ist. Sein Platz davor ist nur ein Wunsch.

    [AvaloniaFact]
    public void At_the_start_nothing_is_asked_for_until_the_window_has_come_to_rest()
    {
        using var test = Remembered();
        test.Show();
        test.Window.RestoreMaximized();
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
        Assert.Null(test.Window.Maximizing.Remaining);
        Assert.True(test.Window.IsSettling);

        test.Window.Rest();
        Assert.Equal(WindowState.Maximized, test.Window.WindowState);
        Assert.NotNull(test.Window.Maximizing.Remaining);

        // Einmal: Wer danach wiederherstellt und schiebt, bekommt es nicht noch einmal.
        test.Window.WindowState = WindowState.Normal;
        test.Window.Rest();
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
    }

    /// <summary>sway und i3 stellen ein neues Fenster erst hin, nachdem es da ist. Das ist nicht die Antwort auf das Maximieren.</summary>
    [AvaloniaTheory]
    [InlineData(0, 25, 1400, 875)]
    [InlineData(0, 0, 1920, 1280)]
    [InlineData(0, 0, 700, 875)]
    public void Where_the_window_manager_puts_a_new_window_is_not_the_answer(int x, int y, int width, int height)
    {
        using var test = Remembered();
        test.Show();
        test.Window.RestoreMaximized();
        Place(test, x, y, Math.Max(width, 900), height);
        test.Window.Rest();
        AssertLooks(test, maximized: false);

        test.Window.Maximizing.Check();
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
        AssertLooks(test, maximized: false);
        test.Window.Close();
        Assert.False(test.Settings.WindowMaximized);
    }

    [AvaloniaFact]
    public void Placing_and_tiling_after_it_was_asked_for_is_not_the_answer_either()
    {
        using var test = Remembered();
        test.Show();
        test.Window.RestoreMaximized();
        test.Window.Rest();
        Place(test, 20, 60, 1100, 720);
        test.Window.Maximizing.Check();

        AssertLooks(test, maximized: false);
        test.Window.Close();
        Assert.Equal((20, 60, 1100, 720, false), Kept(test));
    }

    /// <summary>
    /// Beim Öffnen meldet Avalonia unter X11 manchmal 0/0, obwohl das Fenster woanders steht. Wird es gleich maximiert, zählt
    /// der gemerkte Platz und nicht dieser.
    /// </summary>
    [AvaloniaFact]
    public void Maximized_at_the_start_it_keeps_the_place_it_had_before()
    {
        using var test = Remembered();
        test.Show();
        test.Window.RestoreMaximized();
        test.Window.Position = new PixelPoint(0, 0);
        test.Window.Rest();
        Obey(test);
        AssertLooks(test, maximized: true);

        test.Window.Rest();
        test.Window.Close();
        Assert.Equal((40, 30, 1000, 700, true), Kept(test));
    }

    [AvaloniaFact]
    public void Closed_before_it_came_to_rest_it_stays_remembered()
    {
        using var test = Remembered();
        test.Show();
        test.Window.RestoreMaximized();
        test.Window.Close();

        Assert.Equal((40, 30, 1000, 700, true), Kept(test));
    }

    [AvaloniaTheory]
    [InlineData(WindowState.Minimized)]
    [InlineData(WindowState.FullScreen)]
    [InlineData(WindowState.Maximized)]
    public void Whoever_was_faster_than_the_app_is_not_overruled(WindowState state)
    {
        using var test = Remembered();
        test.Show();
        test.Window.RestoreMaximized();
        test.Window.WindowState = state;
        test.Window.Rest();

        Assert.Equal(state, test.Window.WindowState);
        Assert.Null(test.Window.Maximizing.Remaining);
    }

    [AvaloniaFact]
    public void A_window_that_was_not_maximized_is_not_asked_for_anything()
    {
        using var test = new TestWindow();
        test.Show();
        test.Window.RestoreMaximized();
        test.Window.Rest();
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
    }

    /// <summary>sway meldet jedes gekachelte Fenster unter X11 als maximiert, auch ein halbes und ohne dass es jemand verlangt hätte.</summary>
    [AvaloniaTheory]
    [InlineData(0, 25, 960, 1255)]
    [InlineData(0, 25, 1920, 620)]
    public void A_tile_the_window_manager_calls_maximized_is_not(int x, int y, int width, int height)
    {
        using var test = Remembered();
        test.Show();
        test.Window.WindowState = WindowState.Maximized;
        Place(test, x, y, width, height);
        AssertLooks(test, maximized: false);

        // Füllt es den Schirm, ist es eines; nimmt sich daneben ein anderes seinen Platz, wieder keines.
        Obey(test);
        AssertLooks(test, maximized: true);
        Place(test, x, y, width, height);
        AssertLooks(test, maximized: false);
        test.Window.Close();
        Assert.False(test.Settings.WindowMaximized);
    }

    [AvaloniaFact]
    public void What_was_maximized_once_is_not_when_it_is_tiled_later()
    {
        using var test = Remembered();
        test.Show();
        test.Window.Maximizing.Maximize();
        Obey(test);
        test.Window.Maximizing.Check();
        AssertLooks(test, maximized: true);

        Place(test, 0, 25, 960, 1255);
        AssertLooks(test, maximized: false);
    }

    /// <summary>Bildschirmfüllend füllt es den Schirm, ist aber nicht die Antwort aufs Maximieren.</summary>
    [AvaloniaFact]
    public void Full_screen_in_between_is_not_the_answer()
    {
        using var test = Remembered();
        test.Show();
        var now = TimeSpan.FromMinutes(1);
        test.Window.Maximizing.Clock = () => now;
        test.Window.Maximizing.Maximize();
        test.Window.WindowState = WindowState.FullScreen;
        Obey(test);

        now += MaximizeWatch.Answer + TimeSpan.FromMilliseconds(1);
        test.Window.WindowState = WindowState.Maximized;
        Place(test, 40, 30, 1000, 700);
        test.Window.Maximizing.Check();
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
        AssertLooks(test, maximized: false);
    }

    /// <summary>Auch ein Fenster, das sich nach dem Zeigen nicht mehr rührt, wird wieder maximiert.</summary>
    [AvaloniaFact]
    public void Nothing_needs_to_move_for_it_to_be_asked_for()
    {
        using var test = Remembered();
        test.Show();
        test.Window.Rest();
        Assert.False(test.Window.IsSettling);

        test.Window.RestoreMaximized();
        Assert.True(test.Window.IsSettling);
    }

    /// <summary>So meldet es sway über XWayland: erst noch „normal“ (der Fokus kam dazu), dann „maximiert“ – und ändert nichts.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(Ways))]
    public void A_window_manager_that_says_so_without_doing_it_is_not_believed(string way)
    {
        using var test = Remembered();
        test.Show();
        WaysToMaximize[way](test);
        test.Window.WindowState = WindowState.Normal;
        test.Window.WindowState = WindowState.Maximized;
        AssertLooks(test, maximized: false);

        test.Window.Maximizing.Check();
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
        AssertLooks(test, maximized: false);

        test.Window.Close();
        Assert.Equal((40, 30, 1000, 700, false), Kept(test));
    }

    /// <summary>Bildschirmfüllend oder minimiert ist nicht zu sehen, ob es geschah – also wird danach nachgesehen.</summary>
    [AvaloniaTheory]
    [InlineData(WindowState.FullScreen)]
    [InlineData(WindowState.Minimized)]
    public void What_cannot_be_seen_yet_is_looked_at_later(WindowState between)
    {
        using var test = Remembered();
        test.Show();
        WaysToMaximize["button"](test);
        test.Window.WindowState = between;
        test.Window.Maximizing.Check();
        Assert.NotNull(test.Window.Maximizing.Remaining);

        test.Window.WindowState = WindowState.Maximized;
        AssertLooks(test, maximized: false);
        test.Window.Maximizing.Check();
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
        AssertLooks(test, maximized: false);
    }

    [AvaloniaFact]
    public void After_a_refusal_the_button_asks_again_and_then_restores()
    {
        using var test = Remembered();
        test.Show();
        WaysToMaximize["button"](test);
        test.Window.Maximizing.Check();
        WaysToMaximize["button"](test);
        Obey(test);
        test.Window.Maximizing.Check();
        AssertLooks(test, maximized: true);

        WaysToMaximize["button"](test);
        AssertLooks(test, maximized: false);
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
    }

    [AvaloniaFact]
    public void The_window_looks_after_it_by_itself_when_the_time_is_up()
    {
        using var test = Remembered();
        test.Show();
        WaysToMaximize["button"](test);

        Assert.Equal(TimeSpan.FromSeconds(1), test.Window.Maximizing.Remaining);
        test.Window.Maximizing.Check();
        Assert.Null(test.Window.Maximizing.Remaining);
    }

    [AvaloniaFact]
    public void A_window_that_fills_the_screen_already_stays_an_ordinary_one()
    {
        PixelRect screen;
        using (var probe = Remembered())
        {
            screen = probe.Window.Screens.Primary!.WorkingArea;
        }

        using var test = new TestWindow(new AppSettings { WindowX = screen.X, WindowY = screen.Y, WindowWidth = screen.Width, WindowHeight = screen.Height });
        test.Show();
        WaysToMaximize["button"](test);
        test.Window.Maximizing.Check();

        // Ob etwas geschah, ist nicht zu sehen, und so behält es wenigstens Rand, Griffe und das richtige Symbol.
        Assert.Equal(WindowState.Normal, test.Window.WindowState);
        AssertLooks(test, maximized: false);
    }

    private static void Obey(TestWindow test)
    {
        var screen = test.Window.Screens.Primary!.WorkingArea;
        test.Window.Position = screen.Position;
        (test.Window.Width, test.Window.Height) = (screen.Width, screen.Height);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void The_minimum_fits_the_working_area_when_the_scale_increases()
    {
        using var test = new TestWindow();
        test.Show();
        var window = test.Window;
        var work = window.Screens.Primary!.WorkingArea;

        Assert.Equal(new Size(900, 560), new Size(window.MinWidth, window.MinHeight));

        window.SetRenderScaling(3);

        var expectedAt3 = new Size(Math.Floor(work.Width / 3.0), Math.Floor(work.Height / 3.0));
        Assert.Equal(expectedAt3, new Size(window.MinWidth, window.MinHeight));
        Assert.True(window.MinWidth * window.RenderScaling <= work.Width);
        Assert.True(window.MinHeight * window.RenderScaling <= work.Height);

        window.SetRenderScaling(1);

        Assert.Equal(new Size(900, 560), new Size(window.MinWidth, window.MinHeight));
    }

    [AvaloniaFact]
    public void The_minimum_only_shrinks_the_axis_that_exceeds_a_smaller_screen_and_grows_back()
    {
        using var test = new TestWindow();
        test.Show();
        var window = test.Window;
        Size? available = new Size(1920, 1040);
        window.AvailableArea = () => available;

        Assert.Equal(new Size(900, 560), new Size(window.MinWidth, window.MinHeight));

        // 1080p mit 200 % Skalierung: Nur die Höhe unterschreitet 560 DIPs und fällt nicht auf 0.
        available = new Size(960, 520);
        window.Position = new PixelPoint(window.Position.X + 10, window.Position.Y);
        Assert.Equal(new Size(900, 520), new Size(window.MinWidth, window.MinHeight));

        // Noch kleinere Fläche: Beide Achsen passen sich an die verfügbare Fläche an.
        available = new Size(720, 480);
        window.Position = new PixelPoint(window.Position.X + 10, window.Position.Y);
        Assert.Equal(new Size(720, 480), new Size(window.MinWidth, window.MinHeight));

        // Wieder auf einem großen Bildschirm gilt wieder 900×560.
        available = new Size(1920, 1040);
        window.Position = new PixelPoint(window.Position.X + 10, window.Position.Y);
        Assert.Equal(new Size(900, 560), new Size(window.MinWidth, window.MinHeight));
    }

    /// <summary>Unter sway meldet XWayland auch gekachelte Fenster als maximiert: Bei Skalierungswechsel ändert sich nur die Mindestgröße.</summary>
    [AvaloniaFact]
    public void Scaling_changes_leave_a_tiled_window_alone_except_for_its_minimum()
    {
        using var test = Remembered();
        test.Show();
        var window = test.Window;
        var work = window.Screens.Primary!.WorkingArea;
        window.WindowState = WindowState.Maximized;
        Place(test, 0, 25, 960, 1255);
        AssertLooks(test, maximized: false);

        window.SetRenderScaling(3);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(new PixelPoint(0, 25), window.Position);
        Assert.Equal(new Size(960, 1255), new Size(window.Width, window.Height));
        Assert.Equal(new Size(960, 1255), window.ClientSize);
        Assert.Equal(WindowState.Maximized, window.WindowState);
        Assert.Equal(new Size(Math.Floor(work.Width / 3.0), Math.Floor(work.Height / 3.0)), new Size(window.MinWidth, window.MinHeight));

        window.SetRenderScaling(1);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(new PixelPoint(0, 25), window.Position);
        Assert.Equal(new Size(960, 1255), new Size(window.Width, window.Height));
        Assert.Equal(new Size(960, 1255), window.ClientSize);
        Assert.Equal(new Size(900, 560), new Size(window.MinWidth, window.MinHeight));
        AssertLooks(test, maximized: false);

        window.Close();
        Assert.False(test.Settings.WindowMaximized);
    }

    // Schließen

    [AvaloniaFact]
    public void Without_a_session_closing_asks_nothing()
    {
        using var test = new TestWindow();
        test.Show();
        test.Window.Close();

        Assert.False(test.Window.IsVisible);
        Assert.Equal(0, test.Log.Count);
    }

    [Fact]
    public void Only_the_first_signal_waits_for_the_window_the_second_ends_at_once()
    {
        var signals = new Interop.EndSignals();

        Assert.True(signals.Catch());
        Assert.False(signals.Catch());
        Assert.False(signals.Catch());
    }

    [AvaloniaFact]
    public void A_signal_to_end_closes_without_asking()
    {
        using var test = new TestWindow();
        test.Show();
        test.Connect();
        Assert.NotNull(test.Shell.CloseQuestion());

        test.Window.EndNow();
        Dispatcher.UIThread.RunJobs();

        Assert.False(test.Window.IsVisible);
        Assert.Equal(0, test.Log.Count);
    }

    [AvaloniaFact]
    public void With_a_session_closing_asks_like_windows_and_no_means_no()
    {
        using var test = new TestWindow();
        test.Show();
        var session = test.Connect();
        Assert.True(session.State is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Authenticating, session.State.ToString());

        var asked = new List<(string, string, string)>();
        test.Answer = (title, text, confirm) =>
        {
            asked.Add((title, text, confirm));
            return Task.FromResult(asked.Count > 1);
        };

        test.Window.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([("Quit NexusSSH?", test.Shell.CloseQuestion()!, "Quit")], asked);
        Assert.True(test.Window.IsVisible);

        test.Window.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, asked.Count);
        Assert.False(test.Window.IsVisible);
    }

    [AvaloniaFact]
    public void While_the_question_is_open_closing_again_does_not_ask_twice()
    {
        using var test = new TestWindow();
        test.Show();
        test.Connect();
        var answer = new TaskCompletionSource<bool>();
        var asked = 0;
        test.Answer = (_, _, _) =>
        {
            asked++;
            return answer.Task;
        };

        test.Window.Close();
        test.Window.Close();
        Assert.Equal(1, asked);
        Assert.True(test.Window.IsVisible);

        answer.SetResult(false);
        Dispatcher.UIThread.RunJobs();
        test.Window.Close();
        Assert.Equal(2, asked);
    }

    [AvaloniaFact]
    public void A_question_that_fails_is_logged_and_the_window_stays()
    {
        using var test = new TestWindow();
        test.Show();
        test.Connect();
        test.Answer = (_, _, _) => Task.FromException<bool>(new InvalidOperationException("no dialog"));

        test.Window.Close();
        Dispatcher.UIThread.RunJobs();

        Assert.True(test.Window.IsVisible);
        Assert.Equal(1, test.Log.Count);
    }

    // Die App endet mit `Closed`. Käme es nicht, lebten Sitzungen, Transfers und der Kern ohne Fenster weiter.
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_page_that_throws_when_it_goes_does_not_keep_the_app_alive(bool destroyed)
    {
        using var test = new TestWindow();
        var view = new FakeView { Releasing = () => throw new InvalidOperationException("page") };
        test.Window.CreateTerminal = () => new TerminalHost(test.Shell, test.Log, null, _ => view);
        test.Show();
        test.Shell.OpenSession(test.Shell.Profiles.First(profile => !profile.IsLocal));
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(test.Window.Terminal);
        var closed = 0;
        test.Window.Closed += (_, _) => closed++;

        if (destroyed)
        {
            // Der X-Server nahm es fort, ohne zu fragen.
            test.Window.PlatformImpl!.Dispose();
        }
        else
        {
            test.Window.Close();
        }

        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, closed);
        Assert.Equal(1, test.Log.Count);
    }

    // Hinweise

    [AvaloniaFact]
    public void A_notice_is_shown_once_and_stays_closed()
    {
        using var test = new TestWindow();
        test.Show();

        Assert.True(test.Notices.Add("Others may write here."));
        Assert.False(test.Notices.Add("Others may write here."));
        Dispatcher.UIThread.RunJobs();
        test.Window.UpdateLayout();

        var list = Find<ItemsControl>(test.Window, "NoticeList");
        Assert.Single(list.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Others may write here.");
        var button = Assert.Single(list.GetVisualDescendants().OfType<Button>());
        Assert.Equal("Close: Others may write here.", NameOf(button));

        button.Command!.Execute(null);
        Assert.Empty(test.Notices.Items);
        Assert.False(test.Notices.Add("Others may write here."));
        Assert.Empty(test.Notices.Items);
    }
}
