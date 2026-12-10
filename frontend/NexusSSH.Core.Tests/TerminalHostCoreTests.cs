using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Der Wirt der Terminals: was er der Seite schickt und in welcher Reihenfolge, was er auf ihre Meldungen hin tut – und
/// was nicht. Seite und Oberfläche sind aufgezeichnet (<see cref="RecordedTerminalHost"/>); Umzüge zwischen zwei Wirten
/// stehen in <see cref="TerminalHostMoveTests"/>.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class TerminalHostCoreTests
{
    // Die Nachricht ist verloren; dass es so war, ist es nicht. Was darin stand, kommt nicht ins Protokoll.
    [Theory]
    [InlineData(""" "name":"TypeError" """, "TypeError")]
    [InlineData(""" "name":"root@server: secret" """, "unknown")]
    [InlineData(""" "name":"TypeError","data":"secret","id":"secret" """, "TypeError")]
    [InlineData(""" "other":"secret" """, "unknown")]
    public void A_message_the_page_cannot_process_is_logged_by_its_kind_only(string fields, string kind)
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        core.Receive("{\"type\":\"failed\"," + fields + "}");

        var error = Assert.Single(page.Errors);
        Assert.Equal("The terminal page could not process a message: " + kind, error.Message);
        Assert.Empty(page.Take());
    }

    // Eine Seite, die bei jeder Ausgabe scheitert, füllt nicht die Platte – auch nicht, wenn sie sich neu meldet.
    [Fact]
    public void A_page_that_fails_again_and_again_is_not_logged_for_ever()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        for (var round = 0; round < 300; round++)
        {
            core.Receive("""{"type":"failed","name":"Error"}""");
            core.Receive(TerminalStage.Ready);
        }

        Assert.Equal(TerminalHostCore.MaxLoggedFailures, page.Errors.Count);
    }

    private const string Copied = ""","key":"rich","data":"ab","fore":"#111111","back":"#222222","runs":[{"t":"a","f":"#ff0000","b":null,"s":1},{"t":"b","f":null,"b":null,"s":0}]""";

    private static string Background(TerminalStage stage) => stage.Shell.TerminalTheme.Background;

    private static void Raise(ObservableObject source, string property)
        => typeof(ObservableObject).GetMethod("OnPropertyChanged", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string)])!.Invoke(source, [property]);

    // --- Aufbau der Seite ---

    [Fact]
    public void Ready_sends_options_terminals_and_layout_in_this_order()
    {
        using var stage = new TerminalStage(tabs: 2, profile: (index, profile) => index == 0 ? profile with { Color = "red", ThemeId = TerminalThemes.All[1].Id } : profile);
        stage.Tabs[1].PathNames = [new PathName("src", true)];
        stage.Tabs[1].CommandNames = ["ls", "cat"];
        var (core, page) = stage.Host();

        // Vorher bekommt die Seite nichts, gleich was geschieht.
        stage.Shell.TerminalFontSize++;
        stage.Shell.ActiveSession = stage.Tabs[0];
        stage.Shell.ActiveSession = stage.Tabs[1];
        stage.Ui.Run();
        Assert.Equal(0, page.Attempts);
        Assert.DoesNotContain("focus", page.Log);
        page.Take();

        core.Receive(TerminalStage.Ready);

        Assert.Equal(
        [
            "options",
            $"background {Background(stage)} around",
            "backdrop  70",
            "open a #e5484d themed",
            "label a server0 closed",
            "open b",
            "label b server1 closed",
            "names b 1",
            "commands b 2",
            "layout b active b",
            "focus",
        ], page.Take());
    }

    [Fact]
    public void The_options_are_those_of_the_shell()
    {
        var settings = new AppSettings
        {
            TerminalFont = "Consolas",
            MouseCopyPaste = true,
            PasteClean = false,
            PasteTabs = true,
            PasteAlwaysAsk = true,
            TerminalImages = true,
            TabCompletes = true,
            OptionSuggestions = true,
            PathSuggestions = true,
            SnippetSuggestions = true,
            TerminalScrollback = 1234,
            TerminalCursor = "bar",
            Highlights = "error=red",
            Snippets = [new Snippet("Disk", "df -h", true)],
        };
        using var stage = new TerminalStage(settings: settings);
        var (_, page) = stage.ReadyHost();
        var shell = stage.Shell;

        Assert.Equal(
            TerminalMessages.Options(shell.TerminalTheme, shell.TerminalFontSize, shell.TerminalShortcuts, shell.TerminalFont, shell.MouseCopyPaste, shell.HighlightRules, shell.TerminalSuggestions, "Ctrl+click opens", shell.TerminalLook, shell.PasteClean, shell.PasteTabs, shell.TerminalImages, shell.OptionSuggestions, shell.PathSuggestions, shell.TerminalHosts, shell.TabCompletes, shell.PasteAlwaysAsk, shell.PackCompletions, shell.TerminalScrollback),
            page.Posted[0]);
    }

    [Fact]
    public void A_page_that_loads_again_gets_everything_anew_and_a_paused_session_runs_on()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.ReadyHost();
        stage.Connection(0).EmitBytes(new byte[TerminalOutputPump.HighWater + 1]);
        stage.Ui.Run();
        Assert.Equal([true], stage.Connection(0).Paused);
        page.Take();

        core.Receive(TerminalStage.Ready);

        Assert.Equal([true, false], stage.Connection(0).Paused);
        Assert.Equal(0, core.Backlog(stage.Tabs[0].Id));
        Assert.Equal(
            ["options", $"background {Background(stage)} around", "backdrop  70", "open a", "label a server0 closed", "open b", "label b server1 closed", "layout b active b", "focus"],
            page.Take());

        // Angeschlossen bleibt jede Sitzung einmal – nichts kommt doppelt.
        stage.Connection(0).Emit("x");
        stage.Ui.Run();
        Assert.Equal(["write a x"], page.Take());
    }

    [Fact]
    public void A_page_without_sessions_shows_nothing_and_takes_no_focus()
    {
        using var stage = new TerminalStage(tabs: 0);
        var (core, page) = stage.Host();

        core.Receive(TerminalStage.Ready);

        Assert.Equal(["options", $"background {Background(stage)} around", "backdrop  70", "layout - active -"], page.Take());
    }

    [Fact]
    public void Its_own_window_shows_its_one_session_and_takes_no_focus_by_itself()
    {
        using var stage = new TerminalStage(tabs: 2, profile: (index, profile) => index == 1 ? profile with { ThemeId = TerminalThemes.All[1].Id } : profile);
        stage.Shell.Detach(stage.Tabs[1]);
        var (core, page) = stage.Host(stage.Tabs[1]);

        core.Receive(TerminalStage.Ready);

        // Die Karte des Hauptfensters behält ihre Farbe: Die Farbe gilt nur dieser Seite.
        Assert.Equal(["options", $"background {TerminalThemes.All[1].Background}", "backdrop  70", "open b themed", "label b server1 closed", "layout b active b"], page.Take());
    }

    [Fact]
    public void A_window_shows_no_other_session_and_nothing_while_its_own_is_elsewhere()
    {
        using var stage = new TerminalStage(tabs: 3);
        stage.Shell.Detach(stage.Tabs[1]);
        stage.Shell.Detach(stage.Tabs[2]);
        var (_, page) = stage.ReadyHost(stage.Tabs[1]);
        Assert.DoesNotContain(page.Posted, json => json.Contains(stage.Tabs[2].Id, StringComparison.Ordinal));
        Assert.Contains(page.Posted, json => json.Contains(stage.Tabs[1].Id, StringComparison.Ordinal));

        var (core, waiting) = stage.Host(stage.Tabs[0]);
        core.Receive(TerminalStage.Ready);
        Assert.Equal(["options", $"background {Background(stage)}", "backdrop  70"], waiting.Take());
    }

    [Fact]
    public void The_main_window_leaves_detached_sessions_to_their_windows()
    {
        using var stage = new TerminalStage(tabs: 2);
        stage.Shell.Detach(stage.Tabs[1]);
        var (core, page) = stage.Host();
        page.Take();

        core.Receive(TerminalStage.Ready);

        Assert.Equal(["open a", "label a server0 closed"], page.Take().Where(line => line.StartsWith("open", StringComparison.Ordinal) || line.StartsWith("label", StringComparison.Ordinal)));
    }

    // --- Sitzungen ---

    [Fact]
    public void Resize_starts_the_session()
    {
        using var stage = new TerminalStage();
        var (core, _) = stage.ReadyHost();
        Assert.False(stage.Connection(0).Started);

        core.Receive(stage.Message("resize", 0, ""","cols":132,"rows":43"""));

        Assert.Equal((132, 43), stage.Connection(0).Size);
        Assert.Equal(1, stage.Connection(0).Starts);

        // Jede weitere Größe geht an den Server, ohne dass die Sitzung noch einmal beginnt.
        core.Receive(stage.Message("resize", 0, ""","cols":80,"rows":24"""));
        Assert.Equal((80, 24), stage.Connection(0).Size);
        Assert.Equal(1, stage.Connection(0).Starts);
    }

    [Fact]
    public void The_size_is_known_before_the_session_starts()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        var sizes = new List<(int, int)>();
        stage.Tabs[0].PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(SessionViewModel.TerminalSize))
            {
                sizes.Add(stage.Connection(0).Started ? (0, 0) : stage.Tabs[0].TerminalSize);
            }
        };

        core.Receive(stage.Message("resize", 0, ""","cols":132,"rows":43"""));

        Assert.Equal([(132, 43)], sizes);
        Assert.Empty(page.Timers);
    }

    [Fact]
    public void A_new_session_is_opened_then_shown()
    {
        using var stage = new TerminalStage();
        var (_, page) = stage.ReadyHost();

        stage.Open();

        // Beim Anschließen gilt noch die alte Anordnung; dann wird der neue Tab der aktive, und die Karte folgt ihm.
        Assert.Equal(["open b", "label b server1 closed", "layout a active a", "focus", "layout b active b", "focus", $"background {Background(stage)} around"], page.Take());
    }

    [Fact]
    public void A_session_that_joins_what_is_already_shown_brings_the_layout_with_it()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (_, page) = stage.ReadyHost();
        stage.Shell.ActiveSession = stage.Tabs[0];
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Ui.Run();
        page.Timers[0].Action();
        page.Take();

        stage.Shell.Reattach(stage.Tabs[0]);

        // Erst gilt die Anordnung – ihr Terminal kennt die Seite noch nicht –, dann zieht es um.
        Assert.Equal(["layout - active a", "open a", "label a server0 closed", "layout a active a", "focus"], page.Take().Where(line => !line.StartsWith("background", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_session_that_joins_while_nothing_is_shown_brings_no_layout_with_it()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (_, page) = stage.ReadyHost();
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Shell.Detach(stage.Tabs[1]);
        page.Timers[0].Action();
        page.Timers[1].Action();
        page.Take();

        // Zurück ins Hauptfenster, ohne der aktive Tab zu werden: Vorn ist einer, dessen Terminal woanders steht. Was
        // die Sitzung an Namen kennt, kommt mit.
        stage.Tabs[0].PathNames = [new PathName("src", true)];
        stage.Tabs[0].CommandNames = ["ls", "cat"];
        stage.Tabs[0].IsDetached = false;
        stage.Shell.Sessions.Move(0, 1);

        Assert.Equal(["open a", "label a server0 closed", "names a 1", "commands a 2"], page.Take());
    }

    [Fact]
    public void A_closed_session_leaves_the_page_and_nobody_listens_to_it_any_more()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.ReadyHost();
        var (session, feed) = (stage.Tabs[0], stage.Shell.TerminalFeeds.Of(stage.Tabs[0]));
        stage.Connection(0).Emit("late");
        page.Take();

        stage.Shell.CloseSession(session);
        stage.Ui.Run();

        Assert.Equal(["close a"], page.Take());
        Assert.Equal(0, core.Backlog(session.Id));
        Assert.NotSame(feed, stage.Shell.TerminalFeeds.Of(session));

        // Was sich an ihr ändert, geht die Seite nichts an.
        Raise(session, nameof(SessionViewModel.Title));
        Assert.Empty(page.Take());
    }

    [Fact]
    public void A_session_taken_out_of_the_list_is_heard_by_nobody_even_if_it_goes_on()
    {
        using var stage = new TerminalStage(tabs: 2);
        stage.ReadyHost();
        var feed = stage.Shell.TerminalFeeds.Of(stage.Tabs[0]);

        // Nicht geschlossen, nur fort: Sie gibt weiter aus, und der Hörer darf es nicht mehr hören.
        stage.Shell.Sessions.Remove(stage.Tabs[0]);

        var heard = new List<string>();
        feed.Attach(data => heard.Add(Encoding.UTF8.GetString(data.Span)));
        stage.Connection(0).Emit("x");
        Assert.Empty(heard);
    }

    [Fact]
    public void Output_waits_until_the_page_stands()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.Host();
        stage.Connection(0).Emit("one ");
        stage.Connection(0).Emit("two");
        stage.Ui.Run();
        Assert.Equal(0, page.Attempts);

        core.Receive(TerminalStage.Ready);
        page.Take();

        // Die Ausgabe folgt erst mit dem nächsten Durchlauf, in einem Stück.
        stage.Ui.Run();
        Assert.Equal(["write a one two"], page.Take());
    }

    [Fact]
    public void A_session_removed_before_the_page_stands_is_not_connected()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.Host();
        var feed = stage.Shell.TerminalFeeds.Of(stage.Tabs[0]);
        stage.Connection(0).Emit("gone");
        stage.Shell.CloseSession(stage.Tabs[0]);

        core.Receive(TerminalStage.Ready);
        stage.Ui.Run();

        Assert.False(feed.IsAttached);
        Assert.Equal(0, core.Backlog(stage.Tabs[0].Id));
        Assert.DoesNotContain(page.Take(), line => line.StartsWith("write", StringComparison.Ordinal) || line.EndsWith(" a", StringComparison.Ordinal));
    }

    [Fact]
    public void Changes_of_a_session_reach_the_page_and_others_do_not()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (_, page) = stage.ReadyHost();
        var session = stage.Tabs[0];

        session.SetServerTitle("vim");
        stage.Shell.RenameTab(session, "mine");
        Assert.Contains("label a mine closed", page.Take());

        stage.Connect(0);
        Assert.Contains("label a mine connected", page.Take());

        session.PathNames = [new PathName("a", false), new PathName("b", true)];
        Assert.Equal(["names a 2"], page.Take());
        session.PathNames = [];
        Assert.Equal(["names a 0"], page.Take());

        session.CommandNames = ["ls"];
        Assert.Equal(["commands a 1"], page.Take());

        Raise(session, nameof(SessionViewModel.StatusText));
        Raise(session, nameof(SessionViewModel.TerminalSize));
        Assert.Empty(page.Take());
    }

    [Fact]
    public void A_pane_of_tmux_gets_no_close_button()
    {
        using var stage = new TerminalStage();
        var (_, page) = stage.ReadyHost();
        var pane = new SessionViewModel(stage.Backend.GetProfiles()[1], stage.Backend, new ImmediateDispatcher(), new FakePrompts(), connect: () => new ScriptedConnection(stage.Backend.GetProfiles()[1], null));

        stage.Shell.Sessions.Add(pane);

        Assert.Contains("label b server1 closed no-close", page.Take());
    }

    // --- Was keine gültige Meldung ist ---

    /// <summary>Meldungen, die keine sind oder nichts ändern dürfen; <c>ID</c> steht für die Kennung der Sitzung.</summary>
    public static TheoryData<string> Useless =>
    [
        "",
        "null",
        "{",
        "[]",
        "42",
        "\"ready\"",
        "{}",
        """{"type":null}""",
        """{"type":"Ready"}""",
        """{"type":"nonsense","id":"ID","data":"x"}""",
        """{"type":"input","id":"ID"}""",
        """{"type":"input","id":"","data":"x"}""",
        """{"type":"input","id":7,"data":"x"}""",
        """{"type":"input","id":"ID","data":"\ud800"}""",
        """{"type":"resize","id":"ID","cols":0,"rows":24}""",
        """{"type":"resize","id":"ID","cols":80,"rows":501}""",
        """{"type":"resize","id":"ID","cols":1001,"rows":24}""",
        """{"type":"resize","id":"ID","cols":80.5,"rows":24}""",
        """{"type":"resize","id":"ID","cols":99999999999,"rows":24}""",
        """{"type":"resize","id":"ID"}""",
        """{"type":"shortcut","key":""}""",
        """{"type":"shortcut","key":"no.such.command"}""",
        """{"type":"shares","id":"ID","path":[16],"shares":[0.5,0.5]}""",
        """{"type":"shares","id":"ID","path":[],"shares":[1]}""",
        """{"type":"move","id":"ID","target":"ID","side":"left"}""",
        """{"type":"move","id":"ID","target":"nobody","side":"left"}""",
        """{"type":"move","id":"ID","target":"ID","side":"middle"}""",
        """{"type":"unsplit","id":"ID"}""",
        """{"type":"paste","id":"ID"}""",
        """{"type":"confirmPaste","id":"ID","data":""}""",
        """{"type":"notify","id":"ID","title":"\u0007","body":""}""",
        """{"type":"cwd","id":"ID","data":"relative"}""",
        """{"type":"link","id":"ID","data":"file:///etc/passwd"}""",
        """{"type":"path","id":"ID","data":"C:\\Windows"}""",
        """{"type":"ack","id":"ID","count":-1}""",
        """{"type":"text","id":"ID","data":"not asked for"}""",
        """{"type":"snapshot","id":"ID","number":1,"data":"not asked for"}""",
        """{"type":"copied","id":"ID","key":"line","data":"not asked for"}""",
        """{"type":"copied","id":"ID","key":"other","data":"x"}""",
        """{"type":"output","id":"ID","data":"not asked for","found":true}""",
        """{"type":"found","id":"ID","index":-2,"count":0}""",
        """{"type":"hits","data":"not searched","items":[{"id":"ID","row":1,"text":"x"}]}""",
    ];

    [Theory]
    [MemberData(nameof(Useless))]
    public void An_unknown_or_broken_message_changes_nothing(string message)
    {
        using var stage = new TerminalStage(tabs: 2, settings: new AppSettings { MouseCopyPaste = false });
        var (core, page) = stage.ReadyHost();
        stage.Shell.ActiveSession = stage.Tabs[1];
        stage.Ui.Run();
        Nothing(stage, page, () => core.Receive(message.Replace("ID", stage.Tabs[0].Id, StringComparison.Ordinal)));
    }

    /// <summary>Jede Meldung, die zu einer Sitzung gehört – hier von einer, die diese Seite nicht zeigt.</summary>
    public static TheoryData<string> OfASession =>
    [
        """{"type":"input","id":"ID","data":"x"}""",
        """{"type":"resize","id":"ID","cols":80,"rows":24}""",
        """{"type":"focus","id":"ID"}""",
        """{"type":"unsplit","id":"ID"}""",
        """{"type":"shares","id":"ID","path":[],"shares":[0.3,0.7]}""",
        """{"type":"move","id":"ID","target":"OWN","side":"left"}""",
        """{"type":"move","id":"OWN","target":"ID","side":"left"}""",
        """{"type":"paste","id":"ID"}""",
        """{"type":"pasteSelection","id":"ID"}""",
        """{"type":"confirmPaste","id":"ID","data":"a\nb"}""",
        """{"type":"bell","id":"ID"}""",
        """{"type":"notify","id":"ID","title":"t","body":"b"}""",
        """{"type":"title","id":"ID","data":"title"}""",
        """{"type":"cwd","id":"ID","data":"/srv"}""",
        """{"type":"link","id":"ID","data":"https://example.org/"}""",
        """{"type":"path","id":"ID","data":"/srv"}""",
        """{"type":"ack","id":"ID","count":10}""",
        """{"type":"text","id":"ID","data":"x"}""",
        """{"type":"snapshot","id":"ID","number":1,"data":"x"}""",
        """{"type":"copied","id":"ID","key":"line","data":"x"}""",
        """{"type":"output","id":"ID","data":"x","found":true}""",
        """{"type":"noMarks","id":"ID"}""",
        """{"type":"found","id":"ID","index":0,"count":1}""",
        """{"type":"hits","data":"x","items":[{"id":"ID","row":1,"text":"x"}]}""",
    ];

    // Auf der Startseite ist kein Terminal zu sehen. Meldet die Seite trotzdem, sie habe den Fokus, holt das keines nach vorn: Sonst
    // verschwände das Feld, in das der Benutzer gerade tippt, und das Getippte ginge in eine Shell.
    [Fact]
    public void On_the_start_page_a_page_that_says_it_has_the_focus_brings_no_terminal_forward()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, _) = stage.ReadyHost();
        var shown = stage.Shell.ActiveSession!;
        stage.Shell.ShowHome();
        stage.Ui.Run();

        core.Receive($$"""{"type":"focus","id":"{{shown.Id}}"}""");
        stage.Ui.Run();
        Assert.Null(stage.Shell.ActiveSession);

        // Mit einem Tab vorn ist es ein Klick in einen Bereich.
        stage.Shell.SplitWith(stage.Tabs.First(tab => tab != shown), sideBySide: true);
        stage.Shell.ActiveSession = stage.Tabs.First(tab => tab != shown);
        stage.Ui.Run();
        core.Receive($$"""{"type":"focus","id":"{{shown.Id}}"}""");
        stage.Ui.Run();
        Assert.Same(shown, stage.Shell.ActiveSession);
    }

    // Ein eigenes Fenster zeigt sein Terminal immer: Ein Klick hinein gilt, auch wenn das Hauptfenster die Startseite zeigt.
    [Fact]
    public void A_click_into_a_terminal_of_its_own_window_counts_also_while_the_start_page_is_shown()
    {
        using var stage = new TerminalStage(tabs: 2);
        var away = stage.Tabs[1];
        stage.Shell.Detach(away);
        var (core, _) = stage.ReadyHost(only: away);
        stage.Shell.ShowHome();
        stage.Ui.Run();

        core.Receive($$"""{"type":"focus","id":"{{away.Id}}"}""");
        stage.Ui.Run();
        Assert.Same(away, stage.Shell.ActiveSession);
    }

    [Theory]
    [MemberData(nameof(OfASession))]
    public void A_message_about_a_session_nobody_knows_changes_nothing(string message)
        => FromElsewhere(message, stage => "nobody", stage => null);

    [Theory]
    [MemberData(nameof(OfASession))]
    public void A_message_about_a_session_this_page_does_not_show_changes_nothing(string message)
        => FromElsewhere(message, stage => stage.Tabs[1].Id, stage => stage.Tabs[1]);

    private static void FromElsewhere(string message, Func<TerminalStage, string> id, Func<TerminalStage, SessionViewModel?> detached)
    {
        // Alles, worum die App gebeten haben muss, ist erbeten: Es liegt allein an der Kennung.
        using var stage = new TerminalStage(tabs: 3, settings: new AppSettings { MouseCopyPaste = true });
        if (detached(stage) is { } elsewhere)
        {
            stage.Shell.Detach(elsewhere);
        }

        stage.Shell.ActiveSession = stage.Tabs[0];
        stage.Shell.SplitWith(stage.Tabs[2], sideBySide: true);
        var (core, page) = stage.ReadyHost();
        page.Clipboard = "text";
        stage.Connect(0);
        stage.Connect(2);
        stage.Shell.RunCommand("terminal.copyOneLine");
        stage.Shell.RunCommand("terminal.copyLastOutput");
        stage.Shell.RunCommand("terminal.save");
        stage.Shell.Search.Query = "x";
        stage.Shell.Search.ListQuery = "x";
        stage.Shell.Search.SearchAll();
        stage.Ui.Run();
        Nothing(stage, page, () => core.Receive(message.Replace("ID", id(stage), StringComparison.Ordinal).Replace("OWN", stage.Tabs[0].Id, StringComparison.Ordinal)));
    }

    private static void Nothing(TerminalStage stage, RecordedTerminalHost page, Action act)
    {
        string State() => string.Join('\n', stage.Messages)
            + $"|{stage.Tabs.IndexOf(stage.Shell.ActiveSession!)}|{stage.Shell.Search.Summary}|{stage.Shell.Search.Hits.Count}|{stage.Shell.IsTerminalOnly}"
            + string.Concat(stage.Tabs.Select(tab => $"|{tab.Title}{tab.ServerTitle}{tab.HasBell}{tab.ShellDirectory}{tab.IsSplit}{tab.TerminalSize}{tab.IsLogging}"))
            + string.Concat(stage.Backend.Connections.Select(connection => $"|{connection.Starts}{connection.Size}{connection.Input.Count}{connection.Paused.Count}"))
            + (stage.Shell.Layout.Tree is SplitBranch<SessionViewModel> branch ? string.Join(' ', branch.Shares) + string.Concat(stage.Shell.Layout.Panes.Select(pane => pane.Id)) : string.Empty);

        page.Take();
        var before = State();

        act();
        stage.Ui.Run();

        Assert.Equal(before, State());
        Assert.Empty(page.Take());
        Assert.Empty(page.Written);
        Assert.Empty(page.Errors);
    }

    /// <summary>Felder, die länger sind als erlaubt: Art, Feld und die Länge, die gerade noch gilt.</summary>
    public static TheoryData<string, int> Oversized => new()
    {
        { "title", TerminalMessages.MaxTitleLength },
        { "link", TerminalMessages.MaxLinkLength },
        { "cwd", 4096 },
        { "path", 4096 },
        { "confirmPaste", TerminalMessages.MaxPasteLength },
        { "text", TerminalMessages.MaxDumpLength },
        { "copied", RichCopy.MaxLength },
        { "output", RichCopy.MaxLength },
    };

    [Theory]
    [MemberData(nameof(Oversized))]
    public void An_oversized_message_changes_nothing(string type, int max)
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.ReadyHost();
        stage.Shell.ActiveSession = stage.Tabs[1];
        stage.Shell.RunCommand("terminal.copyOneLine");
        stage.Shell.RunCommand("terminal.copyLastOutput");
        stage.Shell.RunCommand("terminal.save");
        stage.Ui.Run();
        var start = type is "link" ? "https://example.org/" : type is "cwd" or "path" ? "/" : string.Empty;
        var data = JsonSerializer.Serialize(start + new string('x', max + 1 - start.Length));

        Nothing(stage, page, () => core.Receive(stage.Message(type, 1, $""","key":"line","found":true,"data":{data}""")));
    }

    // --- Ausgabe ---

    [Fact]
    public void Output_pauses_on_backlog()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, _) = stage.ReadyHost();
        var id = stage.Tabs[0].Id;

        stage.Connection(0).EmitBytes(new byte[TerminalOutputPump.HighWater]);
        stage.Ui.Run();
        Assert.Empty(stage.Connection(0).Paused);

        stage.Connection(0).EmitBytes([1]);
        stage.Ui.Run();
        Assert.Equal([true], stage.Connection(0).Paused);
        Assert.Equal(TerminalOutputPump.HighWater + 1, core.Backlog(id));

        // Bestätigt wird, was die Seite gezeichnet hat; unter der unteren Marke läuft die Sitzung weiter.
        core.Receive(stage.Message("ack", 0, $""","count":{TerminalOutputPump.HighWater - TerminalOutputPump.LowWater + 1}"""));
        Assert.Equal([true], stage.Connection(0).Paused);
        core.Receive(stage.Message("ack", 0, ""","count":1"""));
        Assert.Equal([true, false], stage.Connection(0).Paused);

        // Die andere Sitzung merkt davon nichts.
        Assert.Empty(stage.Connection(1).Paused);
    }

    [Fact]
    public void Output_from_any_thread_reaches_the_page_on_the_ui_thread()
    {
        using var stage = new TerminalStage();
        var (_, page) = stage.ReadyHost();

        var other = new Thread(() =>
        {
            stage.Connection(0).Emit("a");
            stage.Connection(0).Emit("b");
        });
        other.Start();
        other.Join();

        Assert.Empty(page.Take());
        stage.Ui.Run();
        Assert.Equal(["write a ab"], page.Take());
    }

    [Fact]
    public void Output_on_the_ui_thread_is_posted_later_too()
    {
        using var stage = new TerminalStage();
        var (_, page) = stage.ReadyHost();

        stage.Connection(0).Emit("a");

        Assert.Empty(page.Take());
        stage.Ui.Run();
        Assert.Equal(["write a a"], page.Take());
    }

    // --- Meldungen der Seite ---

    [Fact]
    public void Input_goes_through_the_shell_to_the_split()
    {
        using var stage = new TerminalStage(tabs: 2);
        stage.Shell.ActiveSession = stage.Tabs[0];
        stage.Shell.SplitWith(stage.Tabs[1], sideBySide: true);
        var (core, _) = stage.ReadyHost();
        stage.Connect(0);
        stage.Connect(1);

        core.Receive(stage.Message("input", 0, ""","data":"ä\r" """));
        Assert.Equal(["ä\r"], stage.Connection(0).Input);
        Assert.Empty(stage.Connection(1).Input);

        stage.Shell.BroadcastInput = true;
        core.Receive(stage.Message("input", 0, ""","data":"x" """));
        Assert.Equal(["ä\r", "x"], stage.Connection(0).Input);
        Assert.Equal(["x"], stage.Connection(1).Input);
    }

    [Fact]
    public void Bell_and_notice_reach_the_shell()
    {
        using var stage = new TerminalStage(tabs: 3, settings: new AppSettings { BellTab = true, Notifications = true, TerminalNotices = true });
        var (core, _) = stage.ReadyHost();
        stage.Shell.ActiveSession = stage.Tabs[2];
        var heard = new List<(string, string)>();
        stage.Shell.AttentionRequested += (title, text) => heard.Add((title, text));

        core.Receive(stage.Message("notify", 0, ""","title":"Build","body":"done" """));

        // Der Name des Servers steht davor – ein Hinweis sieht nie wie einer der App aus.
        Assert.Equal([("server0: Build", "done")], heard);
        Assert.True(stage.Tabs[0].HasBell);

        core.Receive(stage.Message("bell", 1));
        Assert.True(stage.Tabs[1].HasBell);
        Assert.False(stage.Tabs[2].HasBell);
    }

    [Fact]
    public void The_title_and_the_directory_go_to_the_session()
    {
        using var stage = new TerminalStage();
        var (core, _) = stage.ReadyHost();

        core.Receive(stage.Message("title", 0, ""","data":"vim ‮x" """));
        core.Receive(stage.Message("cwd", 0, ""","data":"/srv/www/" """));

        Assert.StartsWith("vim ", stage.Tabs[0].ServerTitle, StringComparison.Ordinal);
        Assert.DoesNotContain('‮', stage.Tabs[0].ServerTitle!);
        Assert.Equal("/srv/www", stage.Tabs[0].ShellDirectory);
    }

    [Fact]
    public void A_clicked_link_is_logged_and_opened()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        core.Receive(stage.Message("link", 0, ""","data":"https://example.org/docs" """));

        Assert.Equal(["link https://example.org/docs"], page.Take());
        Assert.Contains("https://example.org/docs opened (from the terminal of server0).", stage.Messages);
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("ms-settings:privacy")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://example.org/file")]
    [InlineData("ssh://example.org")]
    [InlineData("https://bank.example@evil.example/login")]
    [InlineData("https://example.org/a b")]
    [InlineData("/usr/bin/xdg-open")]
    public void A_link_of_another_scheme_is_neither_opened_nor_logged(string address)
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        core.Receive(stage.Message("link", 0, $""","data":{JsonSerializer.Serialize(address)}"""));

        Assert.Empty(page.Take());
        Assert.Empty(stage.Messages);
    }

    [Fact]
    public async Task A_clicked_path_goes_to_the_file_browser_of_its_session()
    {
        var shell = TestShell.Create(out _);
        var session = shell.OpenSession(shell.Profiles[0]);
        session.Start();
        await session.Files.LoadAsync();
        using var ui = new TestUiThread();
        var page = new RecordedTerminalHost(ui, id => id);
        var core = new TerminalHostCore(shell, page, page);
        core.Receive(TerminalStage.Ready);
        page.Take();

        core.Receive($$"""{"type":"path","id":"{{session.Id}}","data":"/var/www/html"}""");
        for (var attempt = 0; attempt < 200 && session.Files.CurrentPath != "/var/www/html"; attempt++)
        {
            ui.Run();
            Thread.Sleep(10);
        }

        Assert.Equal("/var/www/html", session.Files.CurrentPath);
        Assert.DoesNotContain(page.Take(), line => line.StartsWith("link", StringComparison.Ordinal));
    }

    [Fact]
    public void A_shortcut_runs_the_command_it_names()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, _) = stage.ReadyHost();
        var size = stage.Shell.TerminalFontSize;

        core.Receive("""{"type":"shortcut","key":"terminal.zoomIn"}""");

        Assert.Equal(size + 1, stage.Shell.TerminalFontSize);
    }

    [Fact]
    public void Terminal_only_belongs_to_the_main_window()
    {
        using var stage = new TerminalStage(tabs: 2);
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Shell.ActiveSession = stage.Tabs[1];
        var (own, _) = stage.ReadyHost(stage.Tabs[0]);
        var (main, _) = stage.ReadyHost();

        own.Receive("""{"type":"shortcut","key":"view.terminalOnly"}""");
        Assert.False(stage.Shell.IsTerminalOnly);

        // Jedes andere Kürzel gilt auch dort.
        var size = stage.Shell.TerminalFontSize;
        own.Receive("""{"type":"shortcut","key":"terminal.zoomIn"}""");
        Assert.Equal(size + 1, stage.Shell.TerminalFontSize);

        main.Receive("""{"type":"shortcut","key":"view.terminalOnly"}""");
        Assert.True(stage.Shell.IsTerminalOnly);
    }

    // Ein Fenster, das seine Kürzel selbst führt, bekommt sie alle; was es nicht erledigt, geht an die Shell.
    [Fact]
    public void A_window_that_leads_its_shortcuts_itself_gets_them_first()
    {
        using var stage = new TerminalStage(tabs: 2);
        stage.Shell.Detach(stage.Tabs[0]);
        var (own, _) = stage.ReadyHost(stage.Tabs[0]);
        List<string> led = [];
        own.Shortcuts = key =>
        {
            led.Add(key);
            return key != "terminal.zoomOut";
        };
        var size = stage.Shell.TerminalFontSize;

        own.Receive("""{"type":"shortcut","key":"terminal.zoomIn"}""");
        Assert.Equal(size, stage.Shell.TerminalFontSize);

        own.Receive("""{"type":"shortcut","key":"terminal.zoomOut"}""");
        Assert.Equal(size - 1, stage.Shell.TerminalFontSize);
        Assert.Equal(["terminal.zoomIn", "terminal.zoomOut"], led);
    }

    [Fact]
    public void Clicking_another_terminal_makes_its_session_the_active_one()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, _) = stage.ReadyHost();

        core.Receive(stage.Message("focus", 0));

        Assert.Same(stage.Tabs[0], stage.Shell.ActiveSession);
    }

    [Fact]
    public void Panes_are_moved_resized_and_taken_out_through_the_shell()
    {
        using var stage = new TerminalStage(tabs: 3);
        var (core, page) = stage.ReadyHost();
        stage.Shell.ActiveSession = stage.Tabs[0];
        stage.Shell.SplitWith(stage.Tabs[1], sideBySide: true);
        page.Take();

        core.Receive(stage.Message("shares", 0, ""","path":[],"shares":[0.25,0.75]"""));
        Assert.Equal([0.25, 0.75], Assert.IsType<SplitBranch<SessionViewModel>>(stage.Shell.Layout.Tree).Shares);
        Assert.Equal(["layout [a-b] active a", "focus"], page.Take());

        core.Receive(stage.Message("move", 0, $""","target":"{stage.Tabs[1].Id}","side":"bottom" """));
        Assert.Equal(["layout [b/a] active a", "focus"], page.Take());

        core.Receive(stage.Message("unsplit", 0));
        Assert.False(stage.Tabs[0].IsSplit);
        Assert.Equal(3, stage.Shell.Sessions.Count);
        Assert.Contains("layout b active b", page.Take());
    }

    // --- Einfügen ---

    [Fact]
    public void A_right_click_pastes_the_text_of_the_clipboard_if_it_is_set_so()
    {
        using var stage = new TerminalStage(settings: new AppSettings { MouseCopyPaste = true });
        var (core, page) = stage.ReadyHost();
        page.Clipboard = "ls -l\npwd";

        core.Receive(stage.Message("paste", 0));
        stage.Ui.Run();

        // Ohne den Vermerk: Ob mehrere Zeilen eine Rückfrage brauchen, weiß die Seite.
        Assert.Equal(["clipboard read", "paste a ls -l\npwd"], page.Take());
    }

    // Unter X11 gilt die mittlere Taste immer, nicht nur mit der Einstellung; ob es den Klick gab, weiß die Oberfläche.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_middle_click_pastes_what_was_marked_last(bool mouse)
    {
        using var stage = new TerminalStage(settings: new AppSettings { MouseCopyPaste = mouse });
        var (core, page) = stage.ReadyHost();
        (page.Clipboard, page.Selection) = ("clipboard", "ls -l\npwd");

        core.Receive(stage.Message("pasteSelection", 0));
        stage.Ui.Run();

        Assert.Equal(["selection read", "paste a ls -l\npwd"], page.Take());
    }

    [Fact]
    public void Nothing_marked_or_no_middle_click_pastes_nothing()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        foreach (var failure in new Exception?[] { null, new COMException("busy"), new UnauthorizedAccessException() })
        {
            (page.Selection, page.ClipboardFails) = (null, failure);
            core.Receive(stage.Message("pasteSelection", 0));
            stage.Ui.Run();
            Assert.Equal(["selection read"], page.Take());
        }

        Assert.Empty(page.Errors);
    }

    [Fact]
    public void What_was_marked_is_cut_at_the_limit()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        page.Selection = new string('x', TerminalMessages.MaxPasteLength + 1);
        core.Receive(stage.Message("pasteSelection", 0));
        stage.Ui.Run();

        Assert.Equal(TerminalMessages.MaxPasteLength, page.Take()[^1].Length - "paste a ".Length);
    }

    [Fact]
    public void A_page_that_asks_for_the_clipboard_gets_nothing_unless_it_is_set_so()
    {
        using var stage = new TerminalStage(settings: new AppSettings { MouseCopyPaste = false });
        var (core, page) = stage.ReadyHost();
        page.Clipboard = "secret";

        core.Receive(stage.Message("paste", 0));
        stage.Ui.Run();
        Assert.Empty(page.Take());

        stage.Shell.MouseCopyPaste = true;
        page.Take();
        core.Receive("""{"type":"paste","id":"nobody"}""");
        stage.Ui.Run();
        Assert.Empty(page.Take());
    }

    [Fact]
    public void Nothing_is_pasted_when_the_clipboard_holds_no_text_or_belongs_to_another_program()
    {
        using var stage = new TerminalStage(settings: new AppSettings { MouseCopyPaste = true });
        var (core, page) = stage.ReadyHost();

        foreach (var failure in new Exception?[] { null, new COMException("busy"), new UnauthorizedAccessException() })
        {
            (page.Clipboard, page.ClipboardFails) = (null, failure);
            core.Receive(stage.Message("paste", 0));
            stage.Ui.Run();
            Assert.Equal(["clipboard read"], page.Take());
        }

        Assert.Empty(stage.Messages);
        Assert.Empty(page.Errors);
    }

    [Fact]
    public void A_busy_clipboard_is_no_error_nobody_caught()
    {
        var unobserved = new List<string>();
        void Note(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            lock (unobserved)
            {
                unobserved.AddRange(e.Exception.InnerExceptions.Select(inner => inner.Message));
            }
        }

        TaskScheduler.UnobservedTaskException += Note;
        try
        {
            Paste(new COMException("clipboard 4711"));
            Paste(new UnauthorizedAccessException("clipboard 4712"));
            for (var round = 0; round < 3; round++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Note;
        }

        lock (unobserved)
        {
            Assert.DoesNotContain(unobserved, message => message.StartsWith("clipboard 47", StringComparison.Ordinal));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Paste(Exception failure)
        {
            using var stage = new TerminalStage(settings: new AppSettings { MouseCopyPaste = true });
            var (core, page) = stage.ReadyHost();
            page.ClipboardFails = failure;
            core.Receive(stage.Message("paste", 0));
            stage.Ui.Run();
        }
    }

    [Fact]
    public void Pasted_text_is_cut_at_the_limit()
    {
        using var stage = new TerminalStage(settings: new AppSettings { MouseCopyPaste = true });
        var (core, page) = stage.ReadyHost();
        page.Clipboard = new string('x', TerminalMessages.MaxPasteLength + 1);

        core.Receive(stage.Message("paste", 0));

        Assert.Equal("paste a ".Length + TerminalMessages.MaxPasteLength, page.Take()[^1].Length);
    }

    [Theory]
    [InlineData(false, "This shell runs every pasted line at once – it has not switched on bracketed paste.")]
    [InlineData(true, "The shell takes the lines as a whole; nothing runs until you press Enter. (You chose to be asked anyway.)")]
    public void Several_lines_are_pasted_only_after_the_user_agreed(bool bracketed, string why)
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        core.Receive(stage.Message("confirmPaste", 0, $""","data":"one\ntwo\u001b\nthree","bracketed":{(bracketed ? "true" : "false")}"""));
        stage.Ui.Run();

        // Gezeigt wird der Text gesäubert; bis zur Antwort geht nichts an die Seite.
        var asked = Assert.Single(page.Take());
        Assert.StartsWith($"ask Paste 3 lines? | {why}\n\none\ntwo", asked, StringComparison.Ordinal);
        Assert.EndsWith("\nthree | Paste", asked, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', asked);

        page.Questions.Dequeue().SetResult(true);
        stage.Ui.Run();
        Assert.Equal(["paste a one\ntwo\u001b\nthree confirmed"], page.Take());
    }

    [Fact]
    public void Declined_is_declined()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        core.Receive(stage.Message("confirmPaste", 0, ""","data":"one\ntwo" """));
        page.Take();

        page.Questions.Dequeue().SetResult(false);
        stage.Ui.Run();

        Assert.Empty(page.Take());
    }

    [Fact]
    public void A_question_that_fails_or_never_ends_is_no_consent()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        core.Receive(stage.Message("confirmPaste", 0, ""","data":"one\ntwo" """));
        core.Receive(stage.Message("confirmPaste", 0, ""","data":"three\nfour" """));
        core.Receive(stage.Message("confirmPaste", 0, ""","data":"five\nsix" """));
        page.Take();

        page.Questions.Dequeue().SetException(new InvalidOperationException("the dialog could not be shown"));
        page.Questions.Dequeue().SetCanceled(TestContext.Current.CancellationToken);
        stage.Ui.Run();

        Assert.Empty(page.Take());
    }

    [Fact]
    public void Consent_comes_too_late_for_a_session_that_is_gone()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.ReadyHost();
        core.Receive(stage.Message("confirmPaste", 0, ""","data":"one\ntwo" """));
        stage.Shell.CloseSession(stage.Tabs[0]);
        page.Take();

        page.Questions.Dequeue().SetResult(true);
        stage.Ui.Run();

        Assert.Empty(page.Take());
    }

    // --- Kopieren ---

    [Fact]
    public void The_selection_is_copied_with_colours_as_html_and_rtf()
    {
        using var stage = new TerminalStage(settings: new AppSettings { TerminalFont = "Consolas" });
        var (core, page) = stage.ReadyHost();

        stage.Shell.RunCommand("terminal.copyFormatted");
        Assert.Equal(["copy a rich"], page.Take());
        core.Receive(stage.Message("copied", 0, Copied));

        var (text, html, rtf) = Assert.Single(page.Written);
        List<CopyRun> runs = [.. RichCopy.Clean([("a", "#ff0000", null, 1), ("b", null, null, 0)])!];
        Assert.Equal("ab", text);
        Assert.Equal(RichCopy.ClipboardHtml(RichCopy.Html(runs, "Consolas", stage.Shell.TerminalFontSize, "#111111", "#222222"), SystemKind.Windows), html);
        Assert.Equal(RichCopy.Rtf(runs, "Consolas", stage.Shell.TerminalFontSize, "#111111", "#222222"), rtf);
        Assert.Equal(["Copied with colours and font (2 characters) – as text, HTML and RTF."], stage.Messages);

        // Einmal gebeten, einmal geantwortet.
        core.Receive(stage.Message("copied", 0, Copied));
        Assert.Single(page.Written);
    }

    [Fact]
    public void Without_colours_of_the_page_those_of_the_theme_count()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        var theme = stage.Shell.TerminalTheme;

        stage.Shell.RunCommand("terminal.copyFormatted");
        core.Receive(stage.Message("copied", 0, ""","key":"rich","data":"a","fore":"red;x","back":null,"runs":[{"t":"a","f":null,"b":null,"s":0}]"""));

        var rtf = RichCopy.Rtf([.. RichCopy.Clean([("a", null, null, 0)])!], stage.Shell.TerminalFont, stage.Shell.TerminalFontSize, theme.Foreground, theme.Background);
        Assert.Equal(rtf, Assert.Single(page.Written).Rtf);
    }

    [Fact]
    public void On_linux_html_is_a_whole_document_and_lines_end_as_they_do_there()
    {
        using var stage = new TerminalStage(system: SystemKind.Linux);
        var (core, page) = stage.ReadyHost();

        stage.Shell.RunCommand("terminal.copyFormatted");
        core.Receive(stage.Message("copied", 0, Copied));
        Assert.StartsWith("<html><head><meta charset=\"utf-8\">", Encoding.UTF8.GetString(page.Written[0].Html!), StringComparison.Ordinal);

        stage.Shell.RunCommand("terminal.copyLastOutput");
        core.Receive(stage.Message("output", 0, ""","data":"a\nb","found":true"""));
        Assert.Equal(("a\nb", null, null), page.Written[1]);
    }

    [Fact]
    public void One_line_is_copied_as_plain_text()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        stage.Shell.RunCommand("terminal.copyOneLine");
        Assert.Equal(["copy a line"], page.Take());
        core.Receive(stage.Message("copied", 0, ""","key":"line","data":"one\ntwo\u001b" """));

        Assert.Equal(("onetwo", null, null), Assert.Single(page.Written));
        Assert.Equal(["Copied as one line (6 characters)."], stage.Messages);
    }

    [Fact]
    public void A_selection_without_runs_is_copied_as_plain_text()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        stage.Shell.RunCommand("terminal.copyFormatted");
        core.Receive(stage.Message("copied", 0, ""","key":"rich","data":"one" """));

        Assert.Equal(("one", null, null), Assert.Single(page.Written));
    }

    [Fact]
    public void Nothing_selected_or_a_busy_clipboard_is_said()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        stage.Shell.RunCommand("terminal.copyOneLine");
        core.Receive(stage.Message("copied", 0, ""","key":"line","data":"" """));
        Assert.Equal(["Warning: Nothing is selected in the terminal – there is nothing to copy."], stage.Messages);

        page.ClipboardBusy = true;
        stage.Shell.RunCommand("terminal.copyOneLine");
        core.Receive(stage.Message("copied", 0, ""","key":"line","data":"x" """));
        stage.Shell.RunCommand("terminal.copyLastOutput");
        core.Receive(stage.Message("output", 0, ""","data":"x","found":true"""));

        Assert.Equal(["Warning: The clipboard could not be filled: clipboard in use", "Warning: The clipboard could not be filled: clipboard in use"], stage.Messages.Skip(1));
        Assert.Empty(page.Written);
    }

    [Theory]
    [InlineData("terminal.copyOneLine", "copied", ""","key":"line","data":"x" """, "Copied as one line (1 characters).")]
    [InlineData("terminal.copyLastOutput", "output", ""","data":"x","found":true""", "Output of the last command copied (1 characters).")]
    public void That_something_is_copied_is_said_when_the_clipboard_has_it(string command, string message, string answer, string said)
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        foreach (var taken in (bool[])[true, false])
        {
            page.Writing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            stage.Shell.RunCommand(command);
            core.Receive(stage.Message(message, 0, answer));
            Assert.Equal("x", Assert.Single(page.Written).Text);
            stage.Ui.Run();
            Assert.Empty(stage.Messages);

            // Die Antwort kommt von irgendeinem Thread; gesagt wird es auf dem der Oberfläche.
            var elsewhere = new Thread(() => page.Writing.SetResult(taken));
            elsewhere.Start();
            elsewhere.Join();
            SpinWait.SpinUntil(() => stage.Ui.HasWork, TimeSpan.FromSeconds(10));
            Assert.Empty(stage.Messages);
            stage.Ui.Run();

            Assert.Equal([taken ? said : "Warning: The clipboard could not be filled: clipboard in use"], stage.Messages);
            stage.Shell.Output.Clear();
            page.Written.Clear();
        }
    }

    [Theory]
    [InlineData("terminal.copyOneLine", "copied", ""","key":"line","data":"x" """)]
    [InlineData("terminal.copyLastOutput", "output", ""","data":"x","found":true""")]
    public void A_clipboard_that_fails_is_in_the_log_and_said(string command, string message, string answer)
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        page.WriteFails = new InvalidOperationException("no window");

        stage.Shell.RunCommand(command);
        core.Receive(stage.Message(message, 0, answer));
        stage.Ui.Run();

        Assert.Same(page.WriteFails, Assert.Single(page.Errors));
        Assert.Equal(["Warning: The clipboard could not be filled: clipboard in use"], stage.Messages);
    }

    [Fact]
    public void The_page_never_fills_the_clipboard_by_itself()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        core.Receive(stage.Message("copied", 0, Copied));
        core.Receive(stage.Message("output", 0, ""","data":"x","found":true"""));

        // Um das eine gebeten heißt nicht um das andere gebeten.
        stage.Shell.RunCommand("terminal.copyLastOutput");
        core.Receive(stage.Message("copied", 0, Copied));
        Assert.Empty(page.Written);
        core.Receive(stage.Message("output", 0, ""","data":"x","found":true"""));
        Assert.Single(page.Written);
        stage.Shell.RunCommand("terminal.copyOneLine");
        core.Receive(stage.Message("output", 0, ""","data":"x","found":true"""));
        Assert.Single(page.Written);
    }

    [Fact]
    public void The_output_of_the_last_command_is_copied_with_the_line_ends_of_windows()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        stage.Shell.RunCommand("terminal.copyLastOutput");
        Assert.Equal(["copyOutput a"], page.Take());
        core.Receive(stage.Message("output", 0, ""","data":"one\ntwo\u001b","found":true"""));

        Assert.Equal(("one\r\ntwo", null, null), Assert.Single(page.Written));
        Assert.Equal(["Output of the last command copied (7 characters)."], stage.Messages);

        core.Receive(stage.Message("output", 0, ""","data":"again","found":true"""));
        Assert.Single(page.Written);
    }

    [Theory]
    [InlineData("true", "Warning: The last command printed nothing – there is nothing to copy.")]
    [InlineData("false", "Warning: No command has finished in this terminal yet – there is nothing to copy.")]
    public void Without_output_there_is_nothing_to_copy(string finished, string message)
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        stage.Shell.RunCommand("terminal.copyLastOutput");
        core.Receive(stage.Message("output", 0, $""","data":"","found":{finished}"""));

        Assert.Equal([message], stage.Messages);
        Assert.Empty(page.Written);
    }

    [Fact]
    public void A_terminal_without_marks_says_so_and_the_request_is_over()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        stage.Shell.RunCommand("terminal.copyLastOutput");
        core.Receive(stage.Message("noMarks", 0));
        core.Receive(stage.Message("output", 0, ""","data":"x","found":true"""));

        Assert.StartsWith("Warning: This terminal knows no commands", Assert.Single(stage.Messages), StringComparison.Ordinal);
        Assert.Empty(page.Written);
    }

    // --- Speichern und Mitschreiben ---

    [Fact]
    public void The_scrollback_is_saved_where_the_user_says()
    {
        using var folder = new TempFolder();
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        var path = Path.Combine(folder.Path, "out.txt");

        stage.Shell.RunCommand("terminal.save");
        Assert.Equal(["dump a"], page.Take());
        core.Receive(stage.Message("text", 0, ""","data":"one\ntwo\u0007" """));
        Assert.Equal(["save Text files .txt .log"], page.Take());
        Assert.Matches(@"^server0-\d{8}-\d{6}\.txt$", page.SuggestedName!);
        page.SaveTo.SetResult(path);
        stage.Ui.Run();

        Assert.Equal($"one{Environment.NewLine}two{Environment.NewLine}", File.ReadAllText(path));
        Assert.Equal([$"Scrollback of server0 saved: {path}"], stage.Messages);

        // Von sich aus öffnet die Seite keinen Dialog.
        core.Receive(stage.Message("text", 0, ""","data":"again" """));
        Assert.Empty(page.Take());
    }

    [Fact]
    public void Cancelled_nothing_is_saved()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        stage.Shell.RunCommand("terminal.save");
        core.Receive(stage.Message("text", 0, ""","data":"one" """));
        page.SaveTo.SetResult(null);
        stage.Ui.Run();

        Assert.Empty(stage.Messages);
        Assert.Empty(page.Errors);
    }

    [Fact]
    public void Logging_asks_where_to_every_time_and_stops_without_a_question()
    {
        using var folder = new TempFolder();
        using var stage = new TerminalStage(tabs: 3);
        stage.Shell.Detach(stage.Tabs[2]);
        stage.Shell.ActiveSession = stage.Tabs[0];
        var (_, page) = stage.ReadyHost();
        var (_, own) = stage.ReadyHost(stage.Tabs[2]);
        var path = Path.Combine(folder.Path, "out.log");

        stage.Shell.RunCommand("terminal.log");
        Assert.Equal(["save Text files .log .txt"], page.Take());
        Assert.Matches(@"^server0-\d{8}-\d{6}\.txt$", page.SuggestedName!);
        Assert.False(stage.Tabs[0].IsLogging);
        page.SaveTo.SetResult(path);
        stage.Ui.Run();
        Assert.True(stage.Tabs[0].IsLogging);
        Assert.False(stage.Tabs[1].IsLogging);

        page.Take();
        stage.Shell.RunCommand("terminal.log");
        Assert.False(stage.Tabs[0].IsLogging);
        Assert.Empty(page.Take());

        stage.Shell.RunCommand("terminal.log");
        page.SaveTo.SetResult(null);
        stage.Ui.Run();
        Assert.False(stage.Tabs[0].IsLogging);

        // Gefragt hat nur das Fenster, in dem das Terminal steht.
        Assert.Empty(own.Take());
    }

    // --- Befehle, die die Seite betreffen ---

    [Theory]
    [InlineData("terminal.clear", "clear a")]
    [InlineData("terminal.save", "dump a")]
    [InlineData("terminal.copyFormatted", "copy a rich")]
    [InlineData("terminal.copyOneLine", "copy a line")]
    [InlineData("terminal.copyLastOutput", "copyOutput a")]
    [InlineData("terminal.previousCommand", "jump a previous")]
    [InlineData("terminal.nextCommand", "jump a next")]
    public void A_command_for_the_page_goes_to_the_active_terminal_and_only_to_the_page_that_shows_it(string command, string expected)
    {
        using var stage = new TerminalStage(tabs: 2);
        stage.Shell.Detach(stage.Tabs[1]);
        stage.Shell.ActiveSession = stage.Tabs[0];
        var (_, main) = stage.ReadyHost();
        var (_, own) = stage.ReadyHost(stage.Tabs[1]);
        main.Take();

        Assert.True(stage.Shell.RunCommand(command));
        Assert.Equal([expected], main.Take());
        Assert.Empty(own.Take());

        stage.Shell.ActiveSession = stage.Tabs[1];
        main.Take();
        own.Take();
        stage.Shell.RunCommand(command);
        Assert.Equal([expected.Replace(" a", " b", StringComparison.Ordinal)], own.Take());
        Assert.Empty(main.Take());
    }

    [Fact]
    public void The_divider_gets_the_focus_after_the_page()
    {
        using var stage = new TerminalStage(tabs: 3);
        stage.Shell.ActiveSession = stage.Tabs[0];
        stage.Shell.SplitWith(stage.Tabs[1], sideBySide: true);
        stage.Shell.Detach(stage.Tabs[2]);
        stage.Shell.ActiveSession = stage.Tabs[0];
        var (_, page) = stage.ReadyHost();
        var (_, own) = stage.ReadyHost(stage.Tabs[2]);

        Assert.True(stage.Shell.RunCommand("terminal.focusDivider"));

        Assert.Equal(["focus", "divider a"], page.Take());
        Assert.Empty(own.Take());
    }

    [Fact]
    public void Only_the_page_that_shows_the_active_terminal_takes_the_focus()
    {
        using var stage = new TerminalStage(tabs: 2);
        stage.Shell.Detach(stage.Tabs[1]);
        var (_, main) = stage.ReadyHost();
        var (core, own) = stage.ReadyHost(stage.Tabs[1]);
        stage.Shell.ActiveSession = stage.Tabs[1];
        main.Take();
        own.Take();

        stage.Shell.FocusTerminal();
        Assert.Equal((0, 1), (main.Take().Count, own.Take().Count));

        stage.Shell.ActiveSession = stage.Tabs[0];
        main.Take();
        own.Take();
        stage.Shell.FocusTerminal();
        Assert.Equal((1, 0), (main.Take().Count, own.Take().Count));

        // Ohne Sitzung nimmt ihn das Hauptfenster.
        stage.Shell.ActiveSession = null;
        main.Take();
        own.Take();
        stage.Shell.FocusTerminal();
        Assert.Equal(["focus"], main.Take());
        Assert.Empty(own.Take());

        core.FocusTerminal();
        Assert.Equal(["focus"], own.Take());
    }

    [Fact]
    public void Requests_that_do_not_concern_the_page_are_left_alone()
    {
        using var stage = new TerminalStage();
        var (_, page) = stage.ReadyHost();

        stage.Shell.RunCommand("view.commandBar");
        stage.Shell.RunCommand("session.rename");

        Assert.Empty(page.Take());
    }

    // --- Suche ---

    [Fact]
    public void Searching_asks_the_page_about_the_active_terminal_and_takes_its_answer()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.ReadyHost();
        var search = stage.Shell.Search;

        search.Query = "error";
        search.FindNext();
        search.FindPrevious();
        search.MatchCase = true;
        Assert.Equal(["find b error False False True", "find b error False False False", "find b error False True False", "find b error True False True"], page.Take());

        core.Receive(stage.Message("found", 1, ""","index":2,"count":12"""));
        Assert.Equal("3 of 12", search.Summary);

        // Eine Antwort über ein anderes Terminal ist überholt.
        core.Receive(stage.Message("found", 0, ""","index":0,"count":1"""));
        Assert.Equal("3 of 12", search.Summary);

        search.Close();
        Assert.Equal(["findClear b"], page.Take());
    }

    [Fact]
    public void A_search_belongs_to_the_window_that_shows_the_active_terminal()
    {
        using var stage = new TerminalStage(tabs: 2);
        stage.Shell.Detach(stage.Tabs[1]);
        stage.Shell.ActiveSession = stage.Tabs[1];
        var (_, main) = stage.ReadyHost();
        var (_, own) = stage.ReadyHost(stage.Tabs[1]);
        main.Take();

        stage.Shell.Search.Query = "x";

        Assert.Equal(["find b x False False True"], own.Take());
        Assert.Empty(main.Take());
    }

    [Fact]
    public void The_list_of_hits_covers_the_terminals_of_the_main_window()
    {
        using var stage = new TerminalStage(tabs: 3);
        stage.Shell.Detach(stage.Tabs[2]);
        var (core, main) = stage.ReadyHost();
        var (_, own) = stage.ReadyHost(stage.Tabs[2]);
        main.Take();
        var search = stage.Shell.Search;

        search.ListQuery = "x";
        search.SearchAll();
        Assert.Equal(["grep x False"], main.Take());
        Assert.Empty(own.Take());

        core.Receive($$"""
            {"type":"hits","data":"x","more":true,"items":[
              {"id":"{{stage.Tabs[0].Id}}","row":3,"text":"x1\u001b"},{"id":"nobody","row":1,"text":"x2"},
              {"id":"{{stage.Tabs[2].Id}}","row":1,"text":"x3"},{"id":"{{stage.Tabs[1].Id}}","row":7,"text":"x4"}]}
            """);

        Assert.Equal([new SearchHit(stage.Tabs[0].Id, "server0", 3, "x1"), new SearchHit(stage.Tabs[1].Id, "server1", 7, "x4")], search.Hits);
        Assert.Equal(L.Get("SearchHitsMore", 2), search.ListSummary);

        // Die Antwort auf eine andere Frage gilt nicht.
        core.Receive($$"""{"type":"hits","data":"y","items":[]}""");
        Assert.Equal(2, search.Hits.Count);
    }

    [Fact]
    public void A_hit_brings_its_session_to_the_front_and_scrolls_there()
    {
        using var stage = new TerminalStage(tabs: 3);
        stage.Shell.Detach(stage.Tabs[2]);
        stage.Shell.ActiveSession = stage.Tabs[1];
        var (_, main) = stage.ReadyHost();
        var (_, own) = stage.ReadyHost(stage.Tabs[2]);
        main.Take();
        stage.Shell.Search.ListQuery = "x";

        stage.Shell.Search.Reveal(new SearchHit(stage.Tabs[0].Id, "server0", 7, "x"));
        Assert.Same(stage.Tabs[0], stage.Shell.ActiveSession);
        Assert.Equal(["reveal a 7 x False", "focus"], main.Take()[^2..]);
        Assert.DoesNotContain(own.Take(), line => line.StartsWith("reveal", StringComparison.Ordinal));

        // Eine Sitzung, die es nicht gibt oder die woanders steht, ändert nichts.
        stage.Shell.Search.Reveal(new SearchHit("nobody", "server0", 7, "x"));
        stage.Shell.Search.Reveal(new SearchHit(stage.Tabs[2].Id, "server2", 7, "x"));
        Assert.Same(stage.Tabs[0], stage.Shell.ActiveSession);
        Assert.Empty(main.Take());
    }

    // --- Anordnung und Aussehen ---

    [Fact]
    public void The_layout_names_tree_active_terminal_and_the_zoomed_one()
    {
        using var stage = new TerminalStage(tabs: 3);
        var (_, page) = stage.ReadyHost();
        stage.Shell.ActiveSession = stage.Tabs[0];
        stage.Shell.SplitWith(stage.Tabs[1], sideBySide: true);
        page.Take();

        stage.Shell.ActiveSession = stage.Tabs[1];
        stage.Shell.SplitWith(stage.Tabs[2], sideBySide: false);
        Assert.Equal("layout [a-[b/c]] active b", page.Take().Last(line => line.StartsWith("layout", StringComparison.Ordinal)));

        stage.Shell.ToggleZoom();
        Assert.Equal(["layout [a-[b/c]] active b zoom b", "focus"], page.Take());

        stage.Shell.ToggleZoom();
        Assert.Equal(["layout [a-[b/c]] active b", "focus"], page.Take());
    }

    [Fact]
    public void The_layout_says_when_it_belongs_to_tmux()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (_, page) = stage.ReadyHost();

        typeof(ShellViewModel).GetProperty(nameof(ShellViewModel.Layout))!.SetValue(stage.Shell, stage.Shell.Layout with { Fixed = true });

        Assert.Equal(["layout b active b fixed", "focus"], page.Take());
    }

    [Fact]
    public void A_pane_the_page_does_not_know_falls_out_of_the_layout()
    {
        using var stage = new TerminalStage(tabs: 3);
        var (_, page) = stage.ReadyHost();
        stage.Shell.ActiveSession = stage.Tabs[0];
        stage.Shell.SplitWith(stage.Tabs[1], sideBySide: true);
        stage.Shell.SplitWith(stage.Tabs[2], sideBySide: false);
        stage.Shell.ActiveSession = stage.Tabs[2];
        stage.Shell.ToggleZoom();

        // Der Wirt hört davon, bevor die Shell die Anordnung ändert.
        stage.Tabs[2].IsDetached = true;
        stage.Shell.Sessions.Move(0, 0);
        page.Take();
        Raise(stage.Shell, nameof(ShellViewModel.Layout));

        // Groß geschaltet war, was nicht zu sehen ist: Dann steht das Übrige normal da.
        Assert.Equal(["layout [a-b] active c", "focus"], page.Take());
    }

    [Fact]
    public void A_changed_theme_reaches_the_terminals_that_have_their_own_and_the_card()
    {
        using var stage = new TerminalStage(tabs: 2, profile: (index, profile) => index == 0 ? profile with { ThemeId = TerminalThemes.All[1].Id } : profile);
        var (_, page) = stage.ReadyHost();

        Raise(stage.Shell, nameof(ShellViewModel.Themes));
        Assert.Equal(["theme a themed", "theme b", $"background {Background(stage)} around"], page.Take());

        // Die Karte hat die Farbe des Schemas, das gerade zu sehen ist.
        stage.Shell.ActiveSession = stage.Tabs[0];
        Assert.Contains($"background {TerminalThemes.All[1].Background} around", page.Take());
    }

    /// <summary>Wovon die Seite neue Optionen bekommt.</summary>
    public static TheoryData<string> OptionProperties =>
    [
        nameof(ShellViewModel.TerminalTheme),
        nameof(ShellViewModel.TerminalFontSize),
        nameof(ShellViewModel.TerminalFont),
        nameof(ShellViewModel.MouseCopyPaste),
        nameof(ShellViewModel.Highlights),
        nameof(ShellViewModel.Snippets),
        nameof(ShellViewModel.SnippetSuggestions),
        nameof(ShellViewModel.OptionSuggestions),
        nameof(ShellViewModel.PathSuggestions),
        nameof(ShellViewModel.TerminalHosts),
        nameof(ShellViewModel.TabCompletes),
        nameof(ShellViewModel.TerminalShortcuts),
        nameof(ShellViewModel.TerminalLook),
    ];

    [Theory]
    [MemberData(nameof(OptionProperties))]
    public void A_changed_setting_sends_the_options_and_colours_the_card(string property)
    {
        using var stage = new TerminalStage();
        var (_, page) = stage.ReadyHost();

        Raise(stage.Shell, property);

        Assert.Equal(["options", $"background {Background(stage)} around"], page.Take());
    }

    [Theory]
    [InlineData(nameof(ShellViewModel.BroadcastInput))]
    [InlineData(nameof(ShellViewModel.UiZoom))]
    [InlineData(nameof(ShellViewModel.HasTerminalBackground))]
    [InlineData("")]
    public void Other_settings_do_not_concern_the_page(string property)
    {
        using var stage = new TerminalStage();
        var (_, page) = stage.ReadyHost();

        Raise(stage.Shell, property);

        Assert.Empty(page.Take());
    }

    [Fact]
    public void The_picture_behind_the_terminals_goes_to_the_page_as_data()
    {
        using var folder = new TempFolder();
        using var stage = new TerminalStage();
        var (core, page) = stage.Host();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        var picture = Path.Combine(folder.Path, "back.png");
        File.WriteAllBytes(picture, png);

        // Ohne Seite wird gar nicht erst gelesen.
        stage.Shell.TerminalBackgroundImage = "bad\0name";
        stage.Shell.TerminalBackgroundImage = picture;
        Assert.Empty(page.Take());
        Assert.Empty(page.Errors);

        core.Receive(TerminalStage.Ready);
        Assert.Contains($"backdrop {TerminalBackdrop.DataUrl(png)} 70", page.Take());
        stage.Shell.TerminalBackgroundDim = 40;
        Assert.Equal([$"backdrop {TerminalBackdrop.DataUrl(png)} 40"], page.Take());

        // Kein Bild, zu groß, nicht da: keines – und kein Fehler.
        stage.Shell.TerminalBackgroundImage = folder.File("text.png", "not a picture");
        var large = Path.Combine(folder.Path, "large.png");
        File.WriteAllBytes(large, [.. png, .. new byte[TerminalBackdrop.MaxBytes]]);
        stage.Shell.TerminalBackgroundImage = large;
        stage.Shell.TerminalBackgroundImage = Path.Combine(folder.Path, "missing.png");
        stage.Shell.TerminalBackgroundImage = folder.Path;
        Assert.Equal(["backdrop  40", "backdrop  40", "backdrop  40", "backdrop  40"], page.Take());
        Assert.Empty(page.Errors);

        // Was sich nicht lesen lässt, steht im Protokoll der App.
        stage.Shell.TerminalBackgroundImage = "bad\0name";
        Assert.Equal(["backdrop  40"], page.Take());
        Assert.IsType<ArgumentException>(Assert.Single(page.Errors));
    }

    // Ein Bild, das da ist und sich nicht lesen lässt (ein anderes Programm hält es, keine Rechte), steht im Protokoll.
    [Fact]
    public void A_picture_that_is_there_but_cannot_be_read_is_logged()
    {
        using var folder = new TempFolder();
        using var stage = new TerminalStage();
        var (core, page) = stage.Host();
        var picture = folder.File("held.png", "png");
        core.Receive(TerminalStage.Ready);
        page.Take();

        using (new FileStream(picture, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            stage.Shell.TerminalBackgroundImage = picture;
        }

        Assert.Equal(["backdrop  70"], page.Take());
        Assert.Contains("terminal background image", Assert.IsType<IOException>(Assert.Single(page.Errors)).Message, StringComparison.Ordinal);
    }

    // --- Eine Seite, die fort ist ---

    [Fact]
    public void A_page_that_died_gets_nothing_more_and_nobody_is_interrupted()
    {
        using var stage = new TerminalStage(tabs: 3);
        var (core, page) = stage.ReadyHost();
        page.Dies = true;
        var attempts = page.Attempts;

        stage.Shell.CloseSession(stage.Tabs[0]);
        stage.Shell.TerminalFontSize++;
        stage.Connection(1).Emit("x");
        stage.Ui.Run();
        Assert.Equal(attempts + 1, page.Attempts);
        Assert.Equal(2, stage.Shell.Sessions.Count);

        // Auch die Anordnung nimmt einer Seite, die fort ist, den Fokus nicht.
        page.Take();
        stage.Shell.ActiveSession = stage.Tabs[1];
        Assert.DoesNotContain("focus", page.Take());

        // Meldet sich die Seite, ohne neu geladen zu sein, ist sie deshalb noch nicht wieder da.
        page.Revive();
        core.Receive(stage.Message("ack", 1, ""","count":1"""));
        stage.Shell.TerminalFontSize++;
        Assert.DoesNotContain("options", page.Take());

        // Lädt sie neu, geht es weiter.
        core.Receive(TerminalStage.Ready);
        Assert.Contains("open b", page.Take());
    }

    [Fact]
    public void A_page_that_dies_while_it_is_set_up_is_left_alone()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.Host();
        page.Dies = true;

        core.Receive(TerminalStage.Ready);

        Assert.Equal(1, page.Attempts);
        Assert.DoesNotContain("focus", page.Log);
    }

    [Fact]
    public async Task The_self_test_asks_only_a_page_that_stands()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.Host();
        page.Result = "6";

        Assert.Equal(string.Empty, await core.EvaluateAsync("1+5"));
        Assert.DoesNotContain("run 1+5", page.Log);

        core.Receive(TerminalStage.Ready);
        Assert.Equal("6", await core.EvaluateAsync("1+5"));
        page.Result = null;
        Assert.Equal(string.Empty, await core.EvaluateAsync("1+5"));
        Assert.Equal(2, page.Log.Count(line => line == "run 1+5"));
    }

    // --- Ende ---

    [Fact]
    public void Released_the_host_listens_to_nothing_and_sends_nothing()
    {
        using var stage = new TerminalStage(tabs: 2, settings: new AppSettings { MouseCopyPaste = true });
        var (core, page) = stage.ReadyHost();
        page.Clipboard = "x";
        stage.Connect(0);
        stage.Connect(1);
        stage.Connection(0).Emit("waiting");
        core.Receive(stage.Message("confirmPaste", 0, ""","data":"one\ntwo" """));
        stage.Shell.RunCommand("terminal.copyOneLine");
        var attempts = page.Attempts;
        page.Take();

        core.Release();
        core.Release();

        stage.Shell.TerminalFontSize++;
        stage.Shell.ActiveSession = stage.Tabs[0];
        stage.Shell.RunCommand("terminal.clear");
        stage.Shell.FocusTerminal();
        stage.Shell.Search.Query = "x";
        stage.Shell.Search.Close();
        stage.Shell.Search.ListQuery = "x";
        stage.Shell.Search.SearchAll();
        stage.Shell.Search.Reveal(new SearchHit(stage.Tabs[1].Id, "server1", 1, "x"));
        stage.Shell.RenameTab(stage.Tabs[0], "new");
        stage.Open();
        stage.Connection(0).Emit("more");
        page.Questions.Dequeue().SetResult(true);
        foreach (var type in new[] { "input", "paste", "bell", "focus", "copied" })
        {
            core.Receive(stage.Message(type, 1, ""","key":"line","data":"x" """));
        }

        stage.Ui.Run();

        Assert.Equal(attempts, page.Attempts);
        Assert.Empty(page.Take());
        Assert.Empty(page.Written);
        Assert.Empty(stage.Connection(1).Input);
        Assert.Equal(0, core.Backlog(stage.Tabs[0].Id));
        Assert.Same(stage.Tabs[2], stage.Shell.ActiveSession);

        // Auch den Fokus, den das Hauptfenster ohne Sitzung nähme, nimmt es nicht mehr.
        stage.Shell.ActiveSession = null;
        stage.Shell.FocusTerminal();
        Assert.Empty(page.Take());
    }

    [Fact]
    public void Released_before_the_page_stood_no_session_is_connected()
    {
        using var stage = new TerminalStage();
        var (core, _) = stage.Host();
        var feed = stage.Shell.TerminalFeeds.Of(stage.Tabs[0]);

        core.Release();
        core.Receive(TerminalStage.Ready);
        stage.Ui.Run();

        Assert.False(feed.IsAttached);
    }

    [Fact]
    public void A_window_that_closed_is_held_by_nobody()
    {
        // Der Wirt eines Fensters, das zuging, hängt an nichts mehr – sonst bliebe mit ihm die ganze Seite im Speicher.
        using var stage = new TerminalStage(tabs: 2);
        stage.Shell.Detach(stage.Tabs[0]);
        var host = OpenAndClose(stage);
        for (var round = 0; round < 3 && host.IsAlive; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(host.IsAlive);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference OpenAndClose(TerminalStage stage)
        {
            var (core, _) = stage.ReadyHost(stage.Tabs[0]);
            core.Release();
            return new WeakReference(core);
        }
    }

    [Fact]
    public void What_a_released_host_showed_is_kept_for_the_next_one()
    {
        using var stage = new TerminalStage();
        var (core, _) = stage.ReadyHost();

        core.Release();
        stage.Connection(0).Emit("kept");
        stage.Ui.Run();

        var (next, page) = stage.Host();
        next.Receive(TerminalStage.Ready);
        stage.Ui.Run();
        Assert.Equal(["write a kept"], page.Take().Where(line => line.StartsWith("write", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_session_that_closed_before_the_released_host_heard_of_it_is_listened_to_by_nobody()
    {
        using var stage = new TerminalStage(tabs: 2);
        TerminalHostCore? host = null;
        stage.Shell.Sessions.CollectionChanged += (_, _) => host?.Release();
        (host, var page) = stage.ReadyHost();
        var (session, feed) = (stage.Tabs[0], stage.Shell.TerminalFeeds.Of(stage.Tabs[0]));
        page.Take();

        stage.Connect(1);
        page.Take();
        stage.Shell.Sessions.Remove(session);

        var heard = new List<string>();
        feed.Attach(data => heard.Add(Encoding.UTF8.GetString(data.Span)));
        stage.Connection(0).Emit("x");
        Assert.Empty(heard);
        Assert.NotSame(feed, stage.Shell.TerminalFeeds.Of(session));
        Assert.Empty(page.Take());

        // Er hört noch von derselben Änderung – und nimmt sich darauf keine Sitzung mehr.
        host.Receive(stage.Message("input", 1, ""","data":"x" """));
        Assert.Empty(stage.Connection(1).Input);
    }

    [Fact]
    public void Each_shell_has_its_own_feeds()
    {
        using var first = new TerminalStage();
        using var second = new TerminalStage();

        Assert.NotSame(first.Shell.TerminalFeeds, second.Shell.TerminalFeeds);
        Assert.Same(first.Shell.TerminalFeeds.Of(first.Tabs[0]), first.Shell.TerminalFeeds.Of(first.Tabs[0]));
    }
}

/// <summary>Das Terminal einer Sitzung zieht von einer Seite auf eine andere: Nichts geht verloren, nichts steht doppelt da.</summary>
[Collection(LanguageCollection.Name)]
public sealed class TerminalHostMoveTests
{
    // Was im Terminal der Sitzung auf dieser Seite angekommen ist.
    private static string Shown(RecordedTerminalHost page, string name = "a")
        => string.Concat(page.Log.Where(line => line.StartsWith($"write {name} ", StringComparison.Ordinal)).Select(line => line[$"write {name} ".Length..]));

    private static List<string> LeftFrom(TerminalStage stage, TerminalHostCore core)
    {
        List<string> left = [];
        core.Left += session => left.Add(stage.NameOf(session.Id));
        return left;
    }

    /// <summary>Beide Fenster stehen; das eigene entstand vor oder nach dem Hauptfenster.</summary>
    private static (TerminalHostCore Main, RecordedTerminalHost MainPage, TerminalHostCore Own, RecordedTerminalHost OwnPage) Both(TerminalStage stage, bool ownFirst)
    {
        // Das eigene Fenster steht schon, bevor die Sitzung umzieht – es hört dann mal vor, mal nach dem Hauptfenster davon.
        if (ownFirst)
        {
            var (early, earlyPage) = stage.ReadyHost(stage.Tabs[0]);
            var (late, latePage) = stage.ReadyHost();
            return (late, latePage, early, earlyPage);
        }

        var (main, mainPage) = stage.ReadyHost();
        var (own, ownPage) = stage.ReadyHost(stage.Tabs[0]);
        return (main, mainPage, own, ownPage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_move_loses_nothing_and_shows_nothing_twice(bool ownFirst)
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, _, ownPage) = Both(stage, ownFirst);
        var left = LeftFrom(stage, main);
        stage.Connection(0).Emit("one ");
        stage.Ui.Run();
        stage.Connection(0).Emit("two ");
        mainPage.Take();

        stage.Shell.Detach(stage.Tabs[0]);

        // Die alte Seite schreibt zu Ende, was noch wartet, und nennt dann den Inhalt – mit Frist.
        Assert.Equal(["write a two ", "snapshot a", "timer 3000"], mainPage.Take());
        Assert.Empty(left);

        // Unterwegs hebt der Hörer auf.
        stage.Connection(0).Emit("three ");
        stage.Ui.Run();
        Assert.Empty(mainPage.Take());
        Assert.Equal(string.Empty, Shown(ownPage));

        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, "[one two \u001b[0m]"));
        Assert.Equal(["close a"], mainPage.Take());
        Assert.Equal(["a"], left);
        stage.Connection(0).Emit("four ");
        stage.Ui.Run();
        stage.Connection(0).Emit("five");
        stage.Ui.Run();

        Assert.Equal("[one two \u001b[0m]three four five", Shown(ownPage));
        Assert.Empty(mainPage.Take());

        // Die Frist läuft noch ab, und eine zweite Antwort kommt: Beides ändert nichts mehr.
        mainPage.Timers[0].Action();
        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, "again"));
        stage.Ui.Run();
        Assert.Empty(mainPage.Take());
        Assert.Equal(["a"], left);
        Assert.Equal("[one two \u001b[0m]three four five", Shown(ownPage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_page_that_never_answers_holds_nothing_up(bool ownFirst)
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, _, ownPage) = Both(stage, ownFirst);
        var left = LeftFrom(stage, main);
        stage.Connection(0).Emit("one ");
        stage.Ui.Run();

        stage.Shell.Detach(stage.Tabs[0]);
        stage.Connection(0).Emit("two ");
        stage.Ui.Run();
        Assert.Equal(string.Empty, Shown(ownPage));
        mainPage.Take();

        var (delay, expired) = Assert.Single(mainPage.Timers);
        Assert.Equal(TimeSpan.FromSeconds(3), delay);
        expired();
        stage.Ui.Run();

        // Ohne Verlauf, aber mit allem, was seither kam und was die Seite nie bestätigte.
        Assert.Equal(["close a"], mainPage.Take());
        Assert.Equal(["a"], left);
        Assert.Equal("one two ", Shown(ownPage));

        // Antwortet die Seite doch noch, ist es zu spät: Der Verlauf stünde sonst hinter dem, was schon dasteht.
        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, "[one ]"));
        stage.Connection(0).Emit("three");
        stage.Ui.Run();
        Assert.Equal("one two three", Shown(ownPage));
    }

    [Fact]
    public void A_window_that_opens_for_the_session_gets_its_content_once_its_page_stands()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage) = stage.ReadyHost();
        TerminalHostCore? own = null;
        RecordedTerminalHost? ownPage = null;
        stage.Shell.DetachedChanged += session => (own, ownPage) = stage.Host(session);
        stage.Connection(0).Emit("one ");
        stage.Ui.Run();

        stage.Shell.Detach(stage.Tabs[0]);
        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, "[one ]"));
        stage.Connection(0).Emit("two ");
        stage.Ui.Run();
        Assert.Equal(0, ownPage!.Attempts);

        own!.Receive(TerminalStage.Ready);
        Assert.Contains("layout a active a", ownPage.Log);
        stage.Ui.Run();
        Assert.Equal("[one ]two ", Shown(ownPage));
        Assert.Equal("one ", Shown(mainPage));
    }

    [Fact]
    public void There_and_back_again()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage, ownFirst: false);
        var left = LeftFrom(stage, own);
        stage.Connection(0).Emit("1");
        stage.Ui.Run();
        stage.Shell.Detach(stage.Tabs[0]);
        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, "[1]"));
        stage.Ui.Run();
        stage.Connection(0).Emit("2");
        stage.Ui.Run();
        Assert.Equal("[1]2", Shown(ownPage));
        mainPage.Take();

        stage.Shell.Reattach(stage.Tabs[0]);
        stage.Connection(0).Emit("3");
        Assert.Empty(left);
        own.Receive(ownPage.AnswerTo(stage.Tabs[0].Id, "[12]"));
        stage.Ui.Run();

        Assert.Equal(["a"], left);
        Assert.Equal("[12]3", Shown(mainPage));
        Assert.Equal("[1]2", Shown(ownPage));

        // Zweimal angeschlossen heißt nicht zweimal benachrichtigt.
        mainPage.Take();
        stage.Shell.RenameTab(stage.Tabs[0], "new");
        Assert.Equal(["label a new closed"], mainPage.Take());
    }

    [Fact]
    public void A_session_that_moves_on_before_the_old_page_answered_is_connected_once()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage, ownFirst: false);
        own.Release();
        (own, ownPage) = stage.Host(stage.Tabs[0]);
        stage.Shell.Detach(stage.Tabs[0]);
        own.Receive(TerminalStage.Ready);
        stage.Ui.Run();
        stage.Connection(0).Emit("x");

        // Zurück und wieder weg, solange alle noch auf den Inhalt warten: Was unterdessen kam, hat die alte Seite nun auch.
        stage.Shell.Reattach(stage.Tabs[0]);
        stage.Shell.Detach(stage.Tabs[0]);
        Assert.Equal("x", Shown(mainPage));
        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, "[old x]"));
        stage.Ui.Run();

        Assert.Equal("[old x]", Shown(ownPage));
    }

    [Fact]
    public void A_page_that_does_not_stand_hands_the_session_over_at_once()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage) = stage.Host();
        var left = LeftFrom(stage, main);
        var (_, ownPage) = stage.ReadyHost(stage.Tabs[0]);
        stage.Connection(0).Emit("early ");

        stage.Shell.Detach(stage.Tabs[0]);
        stage.Connection(0).Emit("late");
        stage.Ui.Run();

        Assert.Equal(["a"], left);
        Assert.Empty(mainPage.Timers);
        Assert.Equal(0, mainPage.Attempts);
        Assert.Equal("early late", Shown(ownPage));
    }

    [Fact]
    public void What_the_old_page_had_not_drawn_yet_is_no_backlog_any_more()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, _) = Both(stage, ownFirst: false);
        stage.Connection(0).EmitBytes(new byte[1000]);
        stage.Ui.Run();
        stage.Connection(0).EmitBytes(new byte[10]);
        Assert.Equal(1010, main.Backlog(stage.Tabs[0].Id));
        mainPage.Take();

        stage.Shell.Detach(stage.Tabs[0]);

        Assert.Equal(0, main.Backlog(stage.Tabs[0].Id));
        Assert.Equal($"write a {new string('\0', 10)}", mainPage.Take()[0]);
        Assert.Equal(0, own.Backlog(stage.Tabs[0].Id));
    }

    [Fact]
    public void A_session_closed_on_the_way_is_gone_everywhere()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage, ownFirst: false);
        var (session, feed) = (stage.Tabs[0], stage.Shell.TerminalFeeds.Of(stage.Tabs[0]));
        var left = LeftFrom(stage, main);
        left.AddRange(LeftFrom(stage, own));
        stage.Shell.Detach(session);
        stage.Connection(0).Emit("x");
        mainPage.Take();
        ownPage.Take();

        // Während sie angeschlossen wird: Das neue Fenster wartet noch auf den Inhalt des alten.
        stage.Shell.CloseSession(session);
        stage.Ui.Run();
        Assert.Contains("close a", ownPage.Take());
        Assert.False(feed.IsAttached);

        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, "[old]"));
        stage.Ui.Run();
        Assert.Contains("close a", mainPage.Take());
        Assert.Equal(string.Empty, Shown(ownPage));
        Assert.Empty(left);
        Assert.Equal(0, own.Backlog(session.Id));
    }

    [Fact]
    public void A_snapshot_nobody_asked_for_or_that_is_too_long_is_ignored()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage, ownFirst: false);
        stage.Shell.Detach(stage.Tabs[0]);
        mainPage.Take();

        var id = stage.Tabs[0].Id;
        main.Receive(mainPage.AnswerTo(id, "not leaving").Replace(id, stage.Tabs[1].Id, StringComparison.Ordinal));
        main.Receive(mainPage.AnswerTo(id, "another move").Replace("\"number\":1", "\"number\":2", StringComparison.Ordinal));
        main.Receive(stage.Message("snapshot", 0, ""","data":"no number" """));
        own.Receive(mainPage.AnswerTo(id, "wrong page"));
        main.Receive(mainPage.AnswerTo(id, new string('x', TerminalMessages.MaxSnapshotLength + 1)));
        stage.Ui.Run();
        Assert.Empty(mainPage.Take());
        Assert.Equal(string.Empty, Shown(ownPage));

        main.Receive(mainPage.AnswerTo(id, "right"));
        stage.Ui.Run();
        Assert.Equal("right", Shown(ownPage));
    }

    [Fact]
    public void A_host_released_while_a_session_leaves_it_gives_it_up_without_its_content()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, _, ownPage) = Both(stage, ownFirst: false);
        var left = LeftFrom(stage, main);
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Connection(0).Emit("x");
        mainPage.Take();

        main.Release();
        stage.Ui.Run();
        Assert.Equal("x", Shown(ownPage));

        // Was die Seite noch meldet und die Frist, die noch abläuft, ändern nichts mehr.
        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, "[old]"));
        mainPage.Timers[0].Action();
        stage.Ui.Run();
        Assert.Equal("x", Shown(ownPage));
        Assert.Empty(mainPage.Take());
        Assert.Empty(left);
    }

    [Fact]
    public void A_window_that_closes_without_giving_its_session_back_loses_no_output()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage, ownFirst: false);
        stage.Shell.Detach(stage.Tabs[0]);
        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, ""));
        stage.Ui.Run();
        stage.Connection(0).Emit("1");
        stage.Ui.Run();
        Assert.Equal("1", Shown(ownPage));
        own.Receive(stage.Message("ack", 0, ""","count":1"""));

        own.Release();
        stage.Connection(0).Emit("2");
        stage.Ui.Run();
        mainPage.Take();
        stage.Shell.Reattach(stage.Tabs[0]);
        stage.Ui.Run();

        Assert.Equal("2", Shown(mainPage));
    }

    [Fact]
    public void A_session_that_left_is_no_longer_this_pages_business()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, _, _) = Both(stage, ownFirst: false);
        stage.Shell.Detach(stage.Tabs[0]);
        mainPage.Take();

        stage.Shell.RenameTab(stage.Tabs[0], "new");
        main.Receive(stage.Message("input", 0, ""","data":"x" """));
        main.Receive(stage.Message("title", 0, ""","data":"x" """));

        Assert.Empty(mainPage.Take());
        Assert.Empty(stage.Connection(0).Input);
        Assert.Null(stage.Tabs[0].ServerTitle);
    }
}
