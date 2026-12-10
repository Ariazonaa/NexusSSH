using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Ein Terminal in einem eigenen Fenster: ablösen (Befehl, Ziehen), zurückholen (Knopf, Schließen), was dabei mitzieht – der Inhalt, die
/// Rückfragen –, und wem der Fokus gehört.
/// </summary>
public sealed class TerminalWindowTests
{
    private static TerminalWindow Own(WindowStage stage, SessionViewModel session)
        => Assert.IsType<TerminalWindow>(stage.Window.Windows.Of(session));

    // Die Seite des eigenen Fensters steht.
    private static FakeView Ready(WindowStage stage, SessionViewModel session)
    {
        var view = stage.OwnViews[session.Id];
        view.Ready();
        stage.Run();
        return view;
    }

    // Die Seite nennt den Inhalt, um den sie zuletzt gebeten wurde.
    private static void Answer(WindowStage stage, FakeView view, SessionViewModel session, string content)
    {
        var asked = view.Posted.Select(json => JsonDocument.Parse(json).RootElement).Last(message => message.GetProperty("type").GetString() == "snapshot");
        var number = asked.GetProperty("number").GetInt32();
        view.Say($$"""{"type":"snapshot","id":"{{session.Id}}","number":{{number}},"data":{{JsonSerializer.Serialize(content)}}}""");
        stage.Run();
    }

    // Was eine Seite geschrieben bekam.
    private static string Shown(FakeView view) => string.Concat(view.Take().Where(line => line.StartsWith("write ", StringComparison.Ordinal)).Select(line => line[6..]));

    // Die Beispieldaten geben zurück, was getippt wird.
    private static void Output(WindowStage stage, SessionViewModel session, string text)
    {
        session.Terminal.Write(Encoding.UTF8.GetBytes(text));
        stage.Run();
    }

    // Gelöst, die Seite des Fensters steht, und die alte hat den Inhalt genannt.
    private static (TerminalWindow Window, FakeView View) Detached(WindowStage stage, SessionViewModel session, string content = "")
    {
        stage.Shell.ActiveSession = session;
        stage.Run();
        stage.View.Take();
        Assert.True(stage.Shell.Detach(session));
        stage.Run();
        var view = Ready(stage, session);
        Answer(stage, stage.View, session, content);
        return (Own(stage, session), view);
    }

    [AvaloniaFact]
    public void A_detached_terminal_stands_in_a_window_of_its_own_and_brings_its_history_along()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Connect(stage.Shell.Sessions[0]);
        stage.Shell.ActiveSession = session;
        Output(stage, session, "history ");
        stage.View.Take();

        Assert.True(stage.Shell.RunCommand("session.detach"));
        stage.Run();

        // Das Fenster steht und heißt nach der Sitzung; die alte Seite soll den Inhalt nennen, die neue bekommt bis dahin nichts davon.
        var own = Own(stage, session);
        Assert.True(own.IsVisible);
        Assert.Equal(WindowTitle.Of(session), own.Title);
        Assert.Contains("snapshot", stage.View.Posted.Select(json => JsonDocument.Parse(json).RootElement.GetProperty("type").GetString()));
        var view = Ready(stage, session);
        Output(stage, session, "meanwhile ");
        Assert.DoesNotContain("meanwhile", Shown(view), StringComparison.Ordinal);

        // Bis die alte Seite den Inhalt genannt hat, bleibt sie zu sehen: Verdeckt drosselte WebKit sie vielleicht.
        Assert.True(stage.Shows("TerminalCard"));
        Assert.False(stage.Shows("DetachedNote"));

        Answer(stage, stage.View, session, "[history ]");
        Output(stage, session, "after");

        Assert.Equal("[history ]meanwhile after", Shown(view));
        Assert.Contains("close", stage.View.Take());

        // Im Hauptfenster steht statt des Terminals, wo es ist.
        Assert.True(stage.Shows("DetachedNote"));
        Assert.False(stage.Shows("TerminalCard"));
        Assert.Contains("t0", stage.Find<TextBlock>("DetachedText").Text, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void Closing_the_window_brings_the_terminal_back_with_what_it_showed()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Connect(stage.Shell.Sessions[0]);
        var (own, view) = Detached(stage, session);
        stage.View.Take();

        // Das Fenster bleibt, bis die Seite den Inhalt genannt hat – sonst nähme es den Verlauf mit.
        own.Close();
        stage.Run();
        Assert.True(own.IsVisible);
        Assert.False(session.IsDetached);
        Assert.Same(session, stage.Shell.ActiveSession);

        Answer(stage, view, session, "[mine]");
        Output(stage, session, "back");

        Assert.False(own.IsVisible);
        Assert.Null(stage.Window.Windows.Of(session));
        Assert.Equal("[mine]back", Shown(stage.View));
        Assert.True(stage.Shows("TerminalCard"));
        Assert.False(stage.Shows("DetachedNote"));
        Assert.Contains("release", view.Calls);
    }

    [AvaloniaFact]
    public void The_buttons_bring_it_back_from_either_window()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Shell.Sessions[0];
        var (own, view) = Detached(stage, session);

        own.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ReattachButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
        Assert.False(session.IsDetached);
        Answer(stage, view, session, "x");
        Assert.Null(stage.Window.Windows.Of(session));

        (own, view) = Detached(stage, session);
        stage.Find<Button>("DetachedReattachButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
        Assert.False(session.IsDetached);
        Answer(stage, view, session, "y");
        Assert.False(own.IsVisible);
    }

    // Unter Windows gefunden (hostkey2): Ging das Fenster unter einer Rückfrage zu, verschwand sie ohne Antwort.
    [AvaloniaFact]
    public void A_question_of_the_session_opens_in_its_window_and_moves_when_that_closes()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Shell.Sessions[0];
        var (own, view) = Detached(stage, session);

        // Zuletzt war das Hauptfenster vorn, der Benutzer ist aber im Fenster der Sitzung: Die Frage gehört dorthin.
        stage.Window.Activate();
        stage.Test.Front.Focused = own;
        stage.Run();
        var asked = stage.Test.Dialogs.ConfirmHostKeyAsync(DialogStage.Key() with { SessionId = session.Id }, CancellationToken.None);
        DialogStage.Until(() => stage.Test.Dialogs.Current is not null);
        Assert.Same(own, stage.Test.Dialogs.Current!.Owner);

        own.Close();
        stage.Run();
        Assert.Same(own, stage.Test.Dialogs.Current!.Owner);

        Answer(stage, view, session, "x");
        DialogStage.Until(() => stage.Test.Dialogs.Current?.Owner == stage.Window);
        Assert.False(own.IsVisible);
        Assert.False(asked.IsCompleted);

        stage.Test.Time.Now += InputPause.Quiet;
        var dialog = stage.Test.Dialogs.Current!;
        dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AcceptButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(DialogStage.Result(asked));
    }

    // Im eigenen Fenster gilt, was dort geschieht; was eine Fläche des Hauptfensters bräuchte, geht weder an den Server noch geschieht es.
    [AvaloniaFact]
    public void In_its_window_a_shortcut_counts_only_for_what_happens_there()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Shell.Sessions[0];
        var (_, view) = Detached(stage, session);
        stage.Shell.ActiveSession = stage.Shell.Sessions[1];
        List<UiRequest> asked = [];
        stage.Shell.UiRequested += asked.Add;
        var size = stage.Shell.TerminalFontSize;

        view.Say("""{"type":"shortcut","key":"terminal.zoomIn"}""");
        view.Say("""{"type":"shortcut","key":"view.palette"}""");
        view.Say("""{"type":"shortcut","key":"terminal.find"}""");
        view.Say("""{"type":"shortcut","key":"terminal.clear"}""");
        stage.Run();

        Assert.Equal(size + 1, stage.Shell.TerminalFontSize);
        Assert.Equal([UiRequest.ClearTerminal], asked);
        Assert.False(stage.Shell.Search.IsOpen);

        // Der Befehl galt der Sitzung des Fensters.
        Assert.Same(session, stage.Shell.ActiveSession);
        Assert.Contains("clear", view.Take());
    }

    [AvaloniaFact]
    public void Ctrl_F6_goes_between_the_terminal_and_the_row_above_it()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Shell.Sessions[0];
        var (own, view) = Detached(stage, session);
        own.FocusTerminal();
        stage.Run();
        Assert.Equal("Terminal", own.FocusedPane);

        // Aus dem Terminal meldet die Seite das Kürzel; das Hauptfenster rührt sich dabei nicht.
        var mainPane = stage.Window.FocusedPane;
        view.Say("""{"type":"shortcut","key":"view.nextPane"}""");
        stage.Run();
        Assert.Equal("Title", own.FocusedPane);
        Assert.Equal(mainPane, stage.Window.FocusedPane);

        own.KeyPress(Key.F6, RawInputModifiers.Control, PhysicalKey.F6, null);
        own.KeyRelease(Key.F6, RawInputModifiers.Control, PhysicalKey.F6, null);
        stage.Run();
        Assert.Equal("Terminal", own.FocusedPane);
    }

    [AvaloniaFact]
    public void In_the_main_window_ctrl_f6_reaches_the_note_instead_of_the_terminal()
    {
        using var stage = new WindowStage(tabs: 2);
        Detached(stage, stage.Shell.Sessions[0]);
        stage.Window.Activate();
        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        stage.Run();

        stage.Find<SessionTabs>("Tabs").FocusTabs();
        stage.Shell.RunCommand("view.nextPane");
        stage.Run();

        Assert.Equal("DetachedShowButton", (stage.Focused as Control)?.Name);
        Assert.Equal("Terminal", stage.Window.FocusedPane);
    }

    // Steht das Terminal des aktiven Tabs in einem eigenen Fenster, nimmt es den Fokus von hier aus nicht: Wer eine Seite oder die Palette
    // verlässt, steht auf dem Hinweis, wo es ist – nicht auf etwas Ausgeblendetem, wo keine Taste etwas tut.
    [AvaloniaTheory]
    [InlineData("view.settings")]
    [InlineData("view.help")]
    [InlineData("view.palette")]
    public void Leaving_a_page_over_a_detached_terminal_leaves_the_keys_on_its_note(string command)
    {
        using var stage = new WindowStage(tabs: 2);
        Detached(stage, stage.Shell.Sessions[0]);
        stage.Window.Activate();
        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        stage.Run();

        Assert.True(stage.Shell.RunCommand(command));
        stage.Run();
        Assert.NotEqual("DetachedShowButton", (stage.Focused as Control)?.Name);
        stage.Key(Key.Escape);

        Assert.False(stage.Shell.IsSettingsOpen || stage.Shell.IsHelpOpen);
        Assert.Equal("DetachedShowButton", (stage.Focused as Control)?.Name);
    }

    [AvaloniaFact]
    public void A_tab_pulled_far_out_of_the_strip_gets_a_window_and_one_just_below_does_not()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Shell.Sessions[0];
        var from = stage.At(stage.Tab(0));

        stage.Drag(stage.Tab(0), from + new Point(0, 60));
        Assert.False(session.IsDetached);
        Assert.Equal("t0 t1", stage.Order);

        stage.Drag(stage.Tab(0), from + new Point(0, 400));
        Assert.True(session.IsDetached);
        Assert.Equal("t0 t1", stage.Order);
        Assert.Equal((980, 620), (session.DetachedBounds!.Width, session.DetachedBounds.Height));
        Assert.NotNull(stage.Window.Windows.Of(session));
    }

    // Was beim letzten Mal in einem eigenen Fenster stand, geht erst nach dem Hauptfenster auf und nimmt sich nicht den Vordergrund; was
    // der Benutzer selbst löst, kommt nach vorn – außer mit --no-activate.
    [AvaloniaFact]
    public void Only_a_window_the_user_just_detached_comes_to_the_front()
    {
        using var test = new TestWindow();
        test.Window.Windows.CreateHost = session => new TerminalHost(test.Shell, test.Log, session, _ => new FakeView());
        (test.Shell.RestoreTabs, test.Settings.OpenTabs, test.Settings.ActiveTab) = (true, [test.Shell.Profiles.First(profile => !profile.IsLocal).Id], 0);
        test.Settings.DetachedTabs = [new SavedWindow(0, null)];
        test.Shell.RestoreOpenSessions();
        var restored = Assert.Single(test.Shell.Sessions);
        Assert.True(restored.IsDetached);
        Assert.Empty(test.Window.Windows.All);

        test.Show();
        Assert.False(Assert.Single(test.Window.Windows.All).ShowActivated);

        var mine = test.Shell.OpenSession(test.Shell.Profiles.First(profile => !profile.IsLocal));
        test.Shell.Detach(mine);
        Assert.True(test.Window.Windows.Of(mine)!.ShowActivated);

        test.Window.Windows.Quiet = true;
        var quiet = test.Shell.OpenSession(test.Shell.Profiles.First(profile => !profile.IsLocal));
        test.Shell.Detach(quiet);
        Assert.False(test.Window.Windows.Of(quiet)!.ShowActivated);
    }

    [AvaloniaFact]
    public void A_session_that_closes_takes_its_window_along_and_the_end_of_the_app_closes_them_all()
    {
        using var stage = new WindowStage(tabs: 3);
        var (first, _) = Detached(stage, stage.Shell.Sessions[0]);
        var (second, _) = Detached(stage, stage.Shell.Sessions[1]);

        stage.Shell.CloseSession(stage.Shell.Sessions[0]);
        stage.Run();
        Assert.False(first.IsVisible);
        Assert.Single(stage.Window.Windows.All);

        stage.Test.Shell.ConfirmClose = false;
        stage.Window.Close();
        stage.Run();
        Assert.False(second.IsVisible);
        Assert.Empty(stage.Window.Windows.All);

        // Sie kehren dabei nicht zurück: Beim nächsten Start stehen sie wieder in ihrem Fenster.
        Assert.True(second.Session.IsDetached);

        // Und an der Shell hängt nichts mehr von ihnen.
        Assert.DoesNotContain(Handlers(stage.Shell, nameof(ShellViewModel.DetachedChanged)), target => target is TerminalWindows);
        Assert.DoesNotContain(Handlers(stage.Shell.Sessions, nameof(stage.Shell.Sessions.CollectionChanged)), target => target is TerminalWindows);
    }

    // Wer an einem Ereignis hängt (das Feld hinter einem gewöhnlichen event).
    private static List<object?> Handlers(object owner, string name)
    {
        var field = owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return [.. (field.GetValue(owner) as Delegate)?.GetInvocationList().Select(handler => handler.Target) ?? []];
    }

    [AvaloniaFact]
    public void The_window_remembers_where_it_stood_and_is_named_without_text_of_the_server()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Shell.Sessions[0];
        var (own, _) = Detached(stage, session);

        own.Position = new PixelPoint(50, 60);
        own.Rest();
        Assert.Equal((50, 60), (session.DetachedBounds!.X, session.DetachedBounds.Y));

        session.Rename("from the server", fromServer: true);
        stage.Run();
        Assert.Equal(WindowTitle.Of(session), own.Title);
        Assert.DoesNotContain("from the server", own.Title, StringComparison.Ordinal);
    }

    // Auf den Host-Schlüssel kann das Passwort folgen: Bis dahin bleibt gesperrt, wo das Terminal der Sitzung steht – auch wenn es umzieht.
    // Sonst ginge ein Passwort, das der Benutzer schon tippt, in die Shell.
    [AvaloniaFact]
    public void Between_two_questions_the_lock_moves_with_the_terminal()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Shell.Sessions[0];
        var (own, view) = Detached(stage, session);
        var settled = new TaskCompletionSource();
        var asked = stage.Test.Dialogs.ConfirmHostKeyAsync(DialogStage.Key(settled: settled.Task) with { SessionId = session.Id }, CancellationToken.None);
        DialogStage.Until(() => stage.Test.Dialogs.Current is not null);
        stage.Test.Dialogs.Current!.Close();
        Assert.False(DialogStage.Result(asked));
        Assert.True(WindowLock.IsHeld(own));

        // Das Fenster zu: Das Terminal steht wieder im Hauptfenster, und dort gilt die Sperre.
        own.Close();
        stage.Run();
        Answer(stage, view, session, "x");
        Assert.False(own.IsVisible);
        Assert.True(WindowLock.IsHeld(stage.Window));

        // Wieder gelöst: Gesperrt ist das neue Fenster, das Hauptfenster ist frei.
        stage.Shell.Detach(session);
        stage.Run();
        var again = Own(stage, session);
        Assert.True(WindowLock.IsHeld(again));
        Assert.False(WindowLock.IsHeld(stage.Window));
        Assert.NotEqual("Terminal", again.FocusedPane);

        // Ist die Anmeldung durch, tippt der Benutzer im Terminal des Fensters, das er gelöst hat.
        settled.SetResult();
        DialogStage.Until(() => !WindowLock.IsHeld(again));
        DialogStage.Until(() => again.FocusedPane == "Terminal");
    }

    [AvaloniaFact]
    public void Around_the_terminal_the_window_has_the_colour_of_its_scheme()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Shell.Sessions[0];
        var (own, _) = Detached(stage, session);

        var area = own.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "TerminalArea");
        Assert.Equal(Color.Parse(stage.Shell.ThemeFor(session.Profile).Background), Assert.IsAssignableFrom<ISolidColorBrush>(area.Background).Color);
    }

    // Was ein eigenes Fenster festhält, endet mit ihm – auch nach mehreren Runden.
    [AvaloniaFact]
    public void A_window_whose_terminal_came_back_is_gone_from_memory()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Shell.Sessions[0];
        List<WeakReference> gone = [];
        for (var round = 0; round < 3; round++)
        {
            gone.Add(DetachAndBack(stage, session));
        }

        for (var round = 0; round < 3; round++)
        {
            stage.Run();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.All(gone, window => Assert.False(window.IsAlive));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference DetachAndBack(WindowStage stage, SessionViewModel session)
    {
        var (own, view) = Detached(stage, session);
        own.Close();
        stage.Run();
        Answer(stage, view, session, "x");
        Assert.False(own.IsVisible);
        stage.OwnViews.Remove(session.Id);
        return new WeakReference(own);
    }

    // Mancher Fenstermanager aktiviert ein Fenster vom letzten Mal gleich beim Zeigen. Das war nicht der Benutzer.
    [AvaloniaFact]
    public void A_window_of_the_last_time_activated_by_the_window_manager_leaves_the_active_tab()
    {
        using var test = new TestWindow();
        test.Window.Windows.CreateHost = session => new TerminalHost(test.Shell, test.Log, session, _ => new FakeView());
        var profiles = test.Shell.Profiles.Where(profile => !profile.IsLocal).Take(2).Select(profile => profile.Id).ToList();
        (test.Shell.RestoreTabs, test.Settings.OpenTabs, test.Settings.ActiveTab) = (true, profiles, 1);
        test.Settings.DetachedTabs = [new SavedWindow(0, null)];
        test.Shell.RestoreOpenSessions();
        test.Show();
        var own = Assert.Single(test.Window.Windows.All);

        own.Activate();
        Dispatcher.UIThread.RunJobs();

        Assert.Same(test.Shell.Sessions[1], test.Shell.ActiveSession);
    }
}
