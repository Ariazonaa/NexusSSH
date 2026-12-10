using System.Text;
using System.Text.Json;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Mehrere Umzüge eines Terminals hintereinander, auch bevor der vorige fertig ist, und was dabei angehalten war: Kein Byte
/// der Ausgabe geht verloren, kommt doppelt oder an falscher Stelle, und jede Sitzung läuft danach weiter. Ein einzelner
/// Umzug steht in <see cref="TerminalHostMoveTests"/>.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class TerminalMoveTests
{
    private const int FloodBlock = 256 * 1024;

    private static readonly byte[] TooMuch = new byte[TerminalOutputPump.HighWater + 1];

    private static string Shown(RecordedTerminalHost page, string name = "a")
        => string.Concat(page.Log.Where(line => line.StartsWith($"write {name} ", StringComparison.Ordinal)).Select(line => line[$"write {name} ".Length..]));

    private static int ShownLength(RecordedTerminalHost page, string name = "a")
    {
        var prefix = $"write {name} ";
        return page.Log.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Sum(line => line.Length - prefix.Length);
    }

    /// <summary>Die Antworten auf alles, worum die Seite bisher gebeten wurde, in der Reihenfolge der Bitten.</summary>
    private static List<string> Asked(RecordedTerminalHost page)
        => [.. page.Posted.Where(json => json.Contains("\"type\":\"snapshot\"", StringComparison.Ordinal))];

    private static (TerminalHostCore Main, RecordedTerminalHost MainPage, TerminalHostCore Own, RecordedTerminalHost OwnPage) Both(TerminalStage stage, bool ownFirst = false)
    {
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

    // --- Wegen Rückstau angehalten ---

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_session_paused_for_backlog_goes_on_once_it_has_moved(bool ownFirst, bool answers)
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, _) = Both(stage, ownFirst);
        stage.Connection(0).EmitBytes(TooMuch);
        stage.Ui.Run();
        Assert.Equal([true], stage.Connection(0).Paused);

        // Unterwegs bleibt sie stehen: Was sie jetzt ausgäbe, müsste jemand aufheben, und dort ist der Platz begrenzt.
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Ui.Run();
        Assert.Equal([true], stage.Connection(0).Paused);

        if (answers)
        {
            main.Receive(RecordedTerminalHost.Answer(Asked(mainPage)[^1], "x"));
        }
        else
        {
            mainPage.Timers[^1].Action();
        }

        Assert.True(stage.Ui.HasWork);
        stage.Ui.Run();
        Assert.Equal([true, false], stage.Connection(0).Paused.Take(2));
        if (!answers)
        {
            // Was die alte Seite nie bestätigte, zeigt erst diese.
            own.Receive(stage.Message("ack", 0, $",\"count\":{TooMuch.Length}"));
            Assert.Equal([true, false, true, false], stage.Connection(0).Paused);
        }

        stage.Connection(0).Paused.Clear();

        // Und hält dort wieder an, wenn auch diese Seite nicht nachkommt.
        stage.Connection(0).EmitBytes(TooMuch);
        stage.Ui.Run();
        Assert.Equal([true], stage.Connection(0).Paused);
        Assert.Empty(stage.Connection(1).Paused);
        own.Receive(stage.Message("ack", 0, $",\"count\":{TooMuch.Length}"));
        Assert.Equal([true, false], stage.Connection(0).Paused);
    }

    [Fact]
    public void A_session_paused_for_backlog_goes_on_when_it_returns_before_the_old_page_answered()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, _, _, _) = Both(stage);
        stage.Connection(0).EmitBytes(TooMuch);
        stage.Ui.Run();

        stage.Shell.Detach(stage.Tabs[0]);
        stage.Shell.Reattach(stage.Tabs[0]);
        stage.Ui.Run();

        Assert.Equal([true, false], stage.Connection(0).Paused);
        Assert.Equal(0, main.Backlog(stage.Tabs[0].Id));
    }

    [Fact]
    public void A_session_paused_for_backlog_goes_on_after_its_window_closed()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, _) = Both(stage);
        stage.Shell.Detach(stage.Tabs[0]);
        main.Receive(RecordedTerminalHost.Answer(Asked(mainPage)[^1], "x"));
        stage.Ui.Run();
        stage.Connection(0).EmitBytes(TooMuch);
        stage.Ui.Run();
        Assert.Equal([true], stage.Connection(0).Paused);

        own.Release();
        Assert.Equal([true], stage.Connection(0).Paused);
        stage.Shell.Reattach(stage.Tabs[0]);
        Assert.Equal([true, false], stage.Connection(0).Paused);

        // Was das Fenster nie zeigte, zeigt nun dieses – und bestätigt es.
        stage.Ui.Run();
        Assert.Equal([true, false, true], stage.Connection(0).Paused);
        main.Receive(stage.Message("ack", 0, $",\"count\":{TooMuch.Length}"));
        Assert.Equal([true, false, true, false], stage.Connection(0).Paused);
    }

    // Ein Server, der schneller schreibt, als irgendetwas aufnimmt, und anhält, sobald man es ihm sagt: Beim Umzug hebt der Hörer
    // auf, was kommt – über 16 MiB ginge das Älteste verloren. Also hält er die Sitzung vorher an, sowohl während das alte
    // Terminal noch seinen Inhalt nennt als auch, während das neue Fenster noch lädt, und es kommt alles an.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_move_under_a_flood_pauses_the_session_and_loses_nothing_above_the_held_limit(bool waitForNewPage)
    {
        using var stage = new TerminalStage(tabs: 2);
        var (session, connection) = (stage.Tabs[0], stage.Connection(0));
        var (main, mainPage) = stage.ReadyHost();
        var (own, ownPage) = waitForNewPage ? stage.Host(session) : stage.ReadyHost(session);
        var sent = new StringBuilder();

        void Flood(int index)
        {
            var text = new string((char)('a' + (index % 26)), FloodBlock);
            sent.Append(text);
            connection.Emit(text);
        }

        // Das neue Terminal wartet noch auf den Inhalt des alten (oder auf seine eigene Seite): Aufgehoben wird, bis die Sitzung angehalten ist.
        stage.Shell.Detach(session);
        if (waitForNewPage)
        {
            main.Receive(mainPage.AnswerTo(session.Id, "[old]"));
            stage.Ui.Run();
        }

        for (var index = 0; index < 100 && connection.Paused.Count == 0; index++)
        {
            Flood(index);
        }

        Assert.Equal([true], connection.Paused);
        Assert.InRange(sent.Length, TerminalFeed.PauseHeld, TerminalFeed.MaxHeld - 1);

        // Die Seite nennt den Inhalt (bzw. das neue Fenster ist bereit), das neue Terminal zeichnet nur langsam: Die Pumpe hält die Sitzung an, bis es bestätigt.
        var (completed, acknowledged) = (false, 0);
        for (var index = 100; index < 1000 && sent.Length <= TerminalFeed.MaxHeld + (4 * FloodBlock); index++)
        {
            stage.Ui.Run();
            if (connection.Paused.LastOrDefault())
            {
                if (!completed)
                {
                    if (waitForNewPage)
                    {
                        own.Receive(TerminalStage.Ready);
                    }
                    else
                    {
                        main.Receive(mainPage.AnswerTo(session.Id, "[old]"));
                    }

                    completed = true;
                    stage.Ui.Run();
                }

                var shown = ShownLength(ownPage);
                if (shown > acknowledged)
                {
                    own.Receive(stage.Message("ack", 0, $",\"count\":{shown - acknowledged}"));
                    acknowledged = shown;
                }
            }
            else
            {
                Flood(index);
            }
        }

        Assert.True(completed);
        Assert.True(sent.Length > TerminalFeed.MaxHeld);
        for (var settle = 0; settle < 100 && own.Backlog(session.Id) + (sent.Length + 5 - ShownLength(ownPage)) > 0; settle++)
        {
            stage.Ui.Run();
            var shown = ShownLength(ownPage);
            if (shown > acknowledged)
            {
                own.Receive(stage.Message("ack", 0, $",\"count\":{shown - acknowledged}"));
                acknowledged = shown;
            }
        }

        Assert.True(("[old]" + sent) == Shown(ownPage), "The content of the old terminal and everything sent after it, once and in order.");
        Assert.False(connection.Paused.LastOrDefault());
        Assert.Equal(0, own.Backlog(session.Id));
    }

    [Fact]
    public void What_a_closing_window_had_not_sent_to_its_page_yet_comes_first_in_the_next_one()
    {
        using var stage = new TerminalStage();
        var (core, _) = stage.ReadyHost();
        stage.Connection(0).Emit("waited ");

        core.Release();
        stage.Ui.Run();
        stage.Connection(0).Emit("later");
        var (next, page) = stage.Host();
        next.Receive(TerminalStage.Ready);
        stage.Ui.Run();

        Assert.Equal("waited later", Shown(page));
    }

    [Fact]
    public void What_a_page_that_is_gone_never_got_comes_first_in_the_next_one()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (_, mainPage, _, ownPage) = Both(stage);
        stage.Connection(0).Emit("waited ");
        mainPage.Dies = true;

        // Dass sie fort ist, merkt der Wirt erst, wenn er ihr etwas schicken will.
        stage.Shell.RunCommand("terminal.clear");
        stage.Shell.TerminalFontSize++;
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Connection(0).Emit("later");
        stage.Ui.Run();

        Assert.Equal("waited later", Shown(ownPage));
    }

    // --- Zurück, bevor die alte Seite geantwortet hat ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Taken_back_before_the_old_page_answered_the_terminal_is_still_there(bool ownFirst)
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage, ownFirst);
        List<string> left = [];
        main.Left += _ => left.Add("main");
        own.Left += _ => left.Add("own");
        stage.Connection(0).Emit("one ");
        stage.Ui.Run();

        stage.Shell.Detach(stage.Tabs[0]);
        stage.Connection(0).Emit("two ");
        stage.Shell.Reattach(stage.Tabs[0]);
        stage.Connection(0).Emit("three ");
        stage.Ui.Run();

        // Jetzt erst antworten die Seiten, und die Frist läuft ab.
        foreach (var asked in Asked(mainPage))
        {
            main.Receive(RecordedTerminalHost.Answer(asked, "[one ]"));
        }

        foreach (var asked in Asked(ownPage))
        {
            own.Receive(RecordedTerminalHost.Answer(asked, string.Empty));
        }

        foreach (var (_, expired) in mainPage.Timers.Concat(ownPage.Timers).ToList())
        {
            expired();
        }

        stage.Connection(0).Emit("four");
        stage.Ui.Run();

        Assert.DoesNotContain("close a", mainPage.Log);
        Assert.Equal("one two three four", Shown(mainPage));
        Assert.Equal(string.Empty, Shown(ownPage));
        Assert.Contains("close a", ownPage.Log);
        Assert.Equal(["own"], left);

        // Die Seite zeigt es wieder, und was sie davon zeichnet, zählt.
        Assert.Contains("layout", mainPage.Log[mainPage.Log.LastIndexOf("open a")..].Select(line => line.Split(' ')[0]));
        stage.Connect(0);
        main.Receive(stage.Message("input", 0, ""","data":"x" """));
        Assert.Equal(["x"], stage.Connection(0).Input);
    }

    [Fact]
    public void Taken_back_before_the_new_page_stands_nothing_is_lost()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage) = stage.ReadyHost();
        stage.Connection(0).Emit("one ");
        stage.Ui.Run();
        var (own, ownPage) = stage.Host(stage.Tabs[0]);
        var left = 0;
        own.Left += _ => left++;

        stage.Shell.Detach(stage.Tabs[0]);
        stage.Connection(0).Emit("two ");
        stage.Shell.Reattach(stage.Tabs[0]);
        main.Receive(RecordedTerminalHost.Answer(Asked(mainPage)[^1], "[one ]"));
        stage.Connection(0).Emit("three");
        stage.Ui.Run();

        Assert.DoesNotContain("close a", mainPage.Log);
        Assert.Equal("one two three", Shown(mainPage));
        Assert.Equal(0, ownPage.Attempts);
        Assert.Equal(1, left);
    }

    [Fact]
    public void Detached_again_before_the_own_page_answered_its_window_stays()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage);
        var left = 0;
        own.Left += _ => left++;
        stage.Shell.Detach(stage.Tabs[0]);
        main.Receive(RecordedTerminalHost.Answer(Asked(mainPage)[^1], "[one ]"));
        stage.Ui.Run();

        stage.Shell.Reattach(stage.Tabs[0]);
        stage.Connection(0).Emit("two ");
        stage.Shell.Detach(stage.Tabs[0]);
        own.Receive(RecordedTerminalHost.Answer(Asked(ownPage)[^1], "[one ]"));
        stage.Connection(0).Emit("three");
        stage.Ui.Run();

        Assert.Equal("[one ]two three", Shown(ownPage));
        Assert.Equal(0, left);
    }

    [Fact]
    public void A_window_that_never_got_the_content_leaves_only_if_its_session_did_not_come_back()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage);
        var left = 0;
        own.Left += _ => left++;

        stage.Shell.Detach(stage.Tabs[0]);
        stage.Shell.Reattach(stage.Tabs[0]);
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Ui.Run();
        Assert.Equal(0, left);

        main.Receive(RecordedTerminalHost.Answer(Asked(mainPage)[^1], "[old]"));
        stage.Ui.Run();
        Assert.Equal("[old]", Shown(ownPage));
        Assert.Equal(0, left);
    }

    [Fact]
    public void An_answer_to_an_earlier_move_is_not_the_one_to_this()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, _, ownPage) = Both(stage);
        stage.Connection(0).Emit("one ");
        stage.Ui.Run();

        stage.Shell.Detach(stage.Tabs[0]);
        stage.Connection(0).Emit("two ");
        stage.Shell.Reattach(stage.Tabs[0]);
        stage.Ui.Run();
        stage.Shell.Detach(stage.Tabs[0]);

        // Zweimal gebeten, zweimal geantwortet: Der erste Inhalt ist noch ohne das, was danach kam.
        Assert.Equal(2, Asked(mainPage).Count);
        main.Receive(RecordedTerminalHost.Answer(Asked(mainPage)[0], "[one ]"));
        stage.Ui.Run();
        Assert.Equal(string.Empty, Shown(ownPage));
        main.Receive(RecordedTerminalHost.Answer(Asked(mainPage)[1], "[one two ]"));
        stage.Ui.Run();
        Assert.Equal("[one two ]", Shown(ownPage));
    }

    [Fact]
    public void A_window_that_closes_while_it_waits_does_not_cost_the_content_of_the_other()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, _) = Both(stage);
        stage.Shell.Detach(stage.Tabs[0]);

        own.Release();
        var (_, nextPage) = stage.ReadyHostWithOutput(stage.Tabs[0]);
        main.Receive(RecordedTerminalHost.Answer(Asked(mainPage)[^1], "[old]"));
        stage.Ui.Run();

        Assert.Equal("[old]", Shown(nextPage));
    }

    [Fact]
    public void Several_windows_that_come_back_after_a_restart_all_show_their_terminal()
    {
        using var stage = new TerminalStage(tabs: 0, settings: new AppSettings
        {
            RestoreTabs = true,
            OpenTabs = ["p0", "p1", "p2"],
            DetachedTabs = [new SavedWindow(1, null), new SavedWindow(2, null)],
        });
        var (main, _) = stage.Host();
        List<RecordedTerminalHost> windows = [];
        stage.Shell.DetachedChanged += session => windows.Add(stage.ReadyHostWithOutput(session).Page);
        stage.Shell.RestoreOpenSessions();
        main.Receive(TerminalStage.Ready);

        foreach (var connection in stage.Backend.Connections)
        {
            connection.Emit("x");
        }

        stage.Ui.Run();
        Assert.Equal(["x", "x"], [Shown(windows[0], "b"), Shown(windows[1], "c")]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_session_that_ends_after_it_was_taken_back_is_gone_everywhere(bool ownFirst)
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage, ownFirst);
        var (session, feed) = (stage.Tabs[0], stage.Shell.TerminalFeeds.Of(stage.Tabs[0]));
        List<string> left = [];
        main.Left += _ => left.Add("main");
        own.Left += _ => left.Add("own");
        stage.Shell.Detach(session);
        stage.Shell.Reattach(session);

        stage.Shell.CloseSession(session);
        mainPage.Take();
        main.Receive(RecordedTerminalHost.Answer(Asked(mainPage)[^1], "[old]"));
        mainPage.Timers[^1].Action();
        stage.Connection(0).Emit("x");
        stage.Ui.Run();

        Assert.Empty(mainPage.Take());
        Assert.Equal(string.Empty, Shown(ownPage));
        Assert.Empty(left);
        Assert.Equal(0, main.Backlog(session.Id));
        Assert.Equal(0, own.Backlog(session.Id));
        Assert.False(stage.Shell.TerminalFeeds.Remove(session.Id));
        Assert.True(feed.Moved.IsCompleted);
    }

    [Fact]
    public void A_page_that_came_back_has_nothing_to_name_before_it_got_anything()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, _, ownPage) = Both(stage);
        stage.Connection(0).Emit("one ");
        stage.Ui.Run();
        main.PageLost();
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Shell.Reattach(stage.Tabs[0]);
        main.Receive(TerminalStage.Ready);
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Connection(0).Emit("two");
        stage.Ui.Run();

        Assert.Empty(Asked(mainPage));
        Assert.Equal("one two", Shown(ownPage));
    }

    [Fact]
    public void A_page_that_is_back_but_got_nothing_yet_has_nothing_to_name()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, _, ownPage) = Both(stage);
        stage.Connection(0).Emit("one ");
        stage.Ui.Run();
        main.PageLost();

        // Wie in der App, wo das Anschließen nach „bereit“ erst mit dem nächsten Durchlauf kommt.
        SynchronizationContext.SetSynchronizationContext(null);
        main.Receive(TerminalStage.Ready);
        SynchronizationContext.SetSynchronizationContext(stage.Ui);
        Assert.True(stage.Ui.HasWork);
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Connection(0).Emit("two");
        stage.Ui.Run();

        Assert.Empty(Asked(mainPage));
        Assert.Equal("one two", Shown(ownPage));
    }

    // --- Die Frist ---

    [Fact]
    public void The_deadline_of_a_finished_move_ends_no_later_one()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage);
        stage.Shell.Detach(stage.Tabs[0]);
        main.Receive(RecordedTerminalHost.Answer(Asked(mainPage)[^1], "[1]"));
        stage.Ui.Run();
        stage.Shell.Reattach(stage.Tabs[0]);
        own.Receive(RecordedTerminalHost.Answer(Asked(ownPage)[^1], "[1]"));
        stage.Ui.Run();
        stage.Shell.Detach(stage.Tabs[0]);
        var before = Shown(ownPage);

        // Die Frist des ersten Umzugs läuft ab, während der zweite noch auf die Seite wartet.
        mainPage.Timers[0].Action();
        stage.Connection(0).Emit("2");
        stage.Ui.Run();
        Assert.Equal(before, Shown(ownPage));

        main.Receive(RecordedTerminalHost.Answer(Asked(mainPage)[^1], "[12]"));
        stage.Ui.Run();
        Assert.Equal(before + "[12]2", Shown(ownPage));
    }

    [Fact]
    public void The_deadline_of_a_move_that_was_taken_back_ends_no_later_one_but_its_own_does()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (_, mainPage, _, ownPage) = Both(stage);
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Shell.Reattach(stage.Tabs[0]);
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Connection(0).Emit("x");

        mainPage.Timers[0].Action();
        stage.Ui.Run();
        Assert.Equal(string.Empty, Shown(ownPage));

        mainPage.Timers[1].Action();
        stage.Ui.Run();
        Assert.Equal("x", Shown(ownPage));
        Assert.Contains("close a", mainPage.Log);
    }

    // --- Was die Seite noch bestätigt ---

    [Fact]
    public void What_the_page_still_draws_from_before_is_not_taken_for_what_came_after()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, _, _, _) = Both(stage);
        stage.Connection(0).EmitBytes(new byte[1000]);
        stage.Ui.Run();
        stage.Connection(0).EmitBytes(new byte[10]);
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Shell.Reattach(stage.Tabs[0]);
        stage.Connection(0).EmitBytes(new byte[50]);
        stage.Ui.Run();

        main.Receive(stage.Message("ack", 0, ""","count":1010"""));
        Assert.Equal(50, main.Backlog(stage.Tabs[0].Id));
        main.Receive(stage.Message("ack", 0, ""","count":50"""));
        Assert.Equal(0, main.Backlog(stage.Tabs[0].Id));
    }

    [Fact]
    public void A_terminal_that_was_closed_owes_nothing_when_the_session_comes_back()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage);
        stage.Connection(0).EmitBytes(new byte[1000]);
        stage.Ui.Run();

        // Die Seite hing, und mit ihrem Terminal ging, was sie nie bestätigte.
        stage.Shell.Detach(stage.Tabs[0]);
        mainPage.Timers[^1].Action();
        stage.Ui.Run();
        stage.Shell.Reattach(stage.Tabs[0]);
        own.Receive(RecordedTerminalHost.Answer(Asked(ownPage)[^1], string.Empty));
        stage.Ui.Run();

        stage.Connection(0).EmitBytes(new byte[50]);
        stage.Ui.Run();
        main.Receive(stage.Message("ack", 0, ""","count":50"""));
        Assert.Equal(0, main.Backlog(stage.Tabs[0].Id));
    }

    // Ohne die Nummer gälte keine ihrer Antworten, und jeder Umzug wartete seine Frist ab und verlöre den Verlauf.
    [Fact]
    public void The_page_gives_the_number_of_the_move_back()
    {
        var page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sources", "App", "Assets", "terminal", "terminal.js"));

        Assert.Contains("snapshot(message.id, message.number);", page, StringComparison.Ordinal);
        Assert.Contains("function snapshot(id, number)", page, StringComparison.Ordinal);
        Assert.Equal(2, page.Split("post({ type: 'snapshot', id, number, data: ").Length - 1);
        Assert.Equal(2, page.Split("type: 'snapshot'").Length - 1);
    }

    // --- Die Größe ---

    [Fact]
    public void The_server_hears_the_size_of_a_page_only_once_it_has_the_session()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, _) = Both(stage);
        main.Receive(stage.Message("resize", 0, ""","cols":100,"rows":30"""));
        Assert.Equal((100, 30), stage.Connection(0).Size);

        // Sie steht schon da und wartet noch auf den Inhalt der anderen: Kommt die Sitzung zurück, gälte ihre Größe dort.
        stage.Shell.Detach(stage.Tabs[0]);
        own.Receive(stage.Message("resize", 0, ""","cols":40,"rows":10"""));
        own.Receive(stage.Message("resize", 0, ""","cols":50,"rows":20"""));
        Assert.Equal((100, 30), stage.Connection(0).Size);

        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, "x"));
        stage.Ui.Run();
        Assert.Equal((50, 20), stage.Connection(0).Size);

        own.Receive(stage.Message("resize", 0, ""","cols":60,"rows":20"""));
        Assert.Equal((60, 20), stage.Connection(0).Size);
        main.Receive(stage.Message("resize", 0, ""","cols":100,"rows":30"""));
        Assert.Equal((60, 20), stage.Connection(0).Size);
    }

    [Fact]
    public void A_session_that_never_ran_starts_once_a_page_has_it_and_knows_its_size()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, _) = stage.Host();
        stage.Shell.Detach(stage.Tabs[0]);
        var (own, _) = stage.Host(stage.Tabs[0]);
        own.Receive(TerminalStage.Ready);
        own.Receive(stage.Message("resize", 0, ""","cols":50,"rows":20"""));
        stage.Ui.Run();

        Assert.Equal((50, 20), stage.Connection(0).Size);
        Assert.True(stage.Connection(0).Started);
        Assert.False(stage.Connection(1).Started);
        main.Release();
    }

    // Auf der Seite, auf die es zurückkehrt, ist es so groß wie vorher, und einen Unterschied meldete sie nie; unterdessen hat
    // die andere ihre Größe gemeldet.
    [Fact]
    public void The_page_reports_the_size_of_a_terminal_it_is_given_again()
    {
        var page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sources", "App", "Assets", "terminal", "terminal.js")).ReplaceLineEndings("\n");
        var open = page.IndexOf("    function open(id, color, own) {\n", StringComparison.Ordinal);
        var known = page[open..page.IndexOf("return;", open, StringComparison.Ordinal)];

        Assert.Contains("if (terminals.has(id)) {", known, StringComparison.Ordinal);
        Assert.Contains("entry.cols = entry.rows = 0;", known, StringComparison.Ordinal);
    }

    // --- Ein eigenes Fenster schließt ---

    [Fact]
    public void A_window_waits_for_its_terminal_to_be_back_however_often_it_is_closed()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, own, ownPage) = Both(stage);
        var (session, shell) = (stage.Tabs[0], stage.Shell);
        shell.Detach(session);
        main.Receive(mainPage.AnswerTo(session.Id, "[old]"));
        stage.Ui.Run();

        Assert.Equal(WindowClosing.TakeBack, shell.ClosingWindow(session));
        shell.Reattach(session);

        // Der zweite Klick auf das × kommt, bevor die Seite ihren Inhalt genannt hat.
        Assert.Equal(WindowClosing.Wait, shell.ClosingWindow(session));
        own.Receive(ownPage.AnswerTo(session.Id, "[old]"));
        stage.Ui.Run();
        Assert.EndsWith("[old]", Shown(mainPage), StringComparison.Ordinal);

        shell.Detach(session);
        shell.CloseSession(session);
        Assert.Equal(WindowClosing.Close, shell.ClosingWindow(session));
    }

    // --- Was die Seite nie bestätigte ---

    [Theory]
    [InlineData("window closed")]
    [InlineData("window closed on the way")]
    [InlineData("page gone")]
    [InlineData("page lost on the way")]
    [InlineData("deadline")]
    [InlineData("page lost after taking back")]
    public void What_a_page_never_acknowledged_comes_first_in_the_next_one(string how)
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage, _, ownPage) = Both(stage);
        var session = stage.Tabs[0];
        stage.Connection(0).Emit("done ");
        stage.Ui.Run();
        main.Receive(stage.Message("ack", 0, ""","count":5"""));
        stage.Connection(0).Emit("sent ");
        stage.Ui.Run();
        stage.Connection(0).Emit("waited ");
        var page = ownPage;
        switch (how)
        {
            case "window closed":
                main.Release();
                stage.Shell.Detach(session);
                break;
            case "window closed on the way":
                stage.Shell.Detach(session);
                main.Release();
                break;
            case "page gone":
                mainPage.Dies = true;
                stage.Shell.TerminalFontSize++;
                stage.Shell.Detach(session);
                break;
            case "page lost on the way":
                stage.Shell.Detach(session);
                main.PageLost();
                break;
            case "deadline":
                stage.Shell.Detach(session);
                mainPage.Timers[^1].Action();
                break;
            default:
                stage.Shell.Detach(session);
                stage.Shell.Reattach(session);
                main.PageLost();
                mainPage.Log.Clear();
                main.Receive(TerminalStage.Ready);
                page = mainPage;
                break;
        }

        stage.Connection(0).Emit("later");
        stage.Ui.Run();

        Assert.Equal("sent waited later", Shown(page));
    }

    // --- Alles durcheinander ---

    /// <summary>Was in einem zufälligen Ablauf alles geschieht.</summary>
    public enum Trouble
    {
        /// <summary>Umzüge, Ausgabe (auch so viel, dass die Sitzung angehalten wird) und Seiten, die sich Zeit lassen.</summary>
        None,

        /// <summary>Dazu laufen Fristen ab.</summary>
        Deadlines,

        /// <summary>Dazu stürzen Seiten ab und laden neu, und das eigene Fenster schließt und geht neu auf.</summary>
        Everything,
    }

    [Theory]
    [InlineData(1, Trouble.None)]
    [InlineData(2, Trouble.None)]
    [InlineData(3, Trouble.Deadlines)]
    [InlineData(4, Trouble.Deadlines)]
    [InlineData(5, Trouble.Everything)]
    [InlineData(6, Trouble.Everything)]
    [InlineData(7, Trouble.Everything)]
    public void Whatever_happens_in_whatever_order_the_terminal_shows_every_byte_once(int seed, Trouble trouble)
    {
        for (var round = 0; round < 150; round++)
        {
            StringBuilder steps = new();
            try
            {
                Play(new Random((seed * 1000) + round), trouble, steps);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"seed {seed}, round {round}, steps {steps}: {exception.Message}", exception);
            }
        }
    }

    // Die Seiten arbeiten ab, was sie bekommen, und antworten, wann es der Zufall will; dazwischen kommt Ausgabe, und der
    // Benutzer löst das Terminal und holt es zurück. Am Ende steht alles in dem Terminal, das es zeigen soll, in keinem
    // anderen, und der Server kennt dessen Größe. Geht eine Seite unter oder nennt sie nichts, darf nur fehlen, was da schon
    // gekommen war.
    private static void Play(Random random, Trouble trouble, StringBuilder steps)
    {
        using var stage = new TerminalStage(tabs: 2);
        var (session, connection) = (stage.Tabs[0], stage.Connection(0));
        stage.Connect(0);
        var (main, mainPage, own, ownPage) = Both(stage, random.Next(2) == 0);
        var shownMain = new PlayedPage(main, mainPage, session.Id, (100, 30), open: true);
        var shownOwn = new PlayedPage(own, ownPage, session.Id, (50, 20), open: false);
        List<RecordedTerminalHost> pages = [mainPage, ownPage];
        var sent = new StringBuilder();
        var (keep, large, ownLost) = (0, random.Next(4) == 0 ? 2 : 0, false);
        var kinds = trouble switch { Trouble.None => 9, Trouble.Deadlines => 10, _ => 12 };
        for (var step = 0; step < 40; step++)
        {
            var next = random.Next(kinds);
            steps.Append(next).Append(' ');
            switch (next)
            {
                case 0 or 1:
                    Emit($"<{sent.Length}>");
                    break;
                case 2:
                    stage.Ui.Run();
                    break;
                case 3 or 4:
                    shownMain.Step();
                    break;
                case 5 or 6:
                    shownOwn.Step();
                    break;
                case 7:
                    _ = session.IsDetached ? stage.Shell.Reattach(session) : stage.Shell.Detach(session);
                    break;
                case 8 when large > 0:
                    // So viel, dass die Sitzung angehalten wird.
                    large--;
                    Emit(new string((char)('a' + large), TooMuch.Length));
                    break;
                case 9:
                    // Eine Frist läuft ab. Schloss sie wirklich etwas, darf fehlen, was bis hierher kam – sonst nichts.
                    var timers = pages.SelectMany(page => page.Timers).ToList();
                    if (timers.Count > 0)
                    {
                        var closed = Closed();
                        timers[random.Next(timers.Count)].Action();
                        keep = Closed() > closed ? sent.Length : keep;
                    }

                    break;
                case 10:
                    var page = random.Next(2) == 0 ? shownMain : shownOwn;
                    if (page.IsLost)
                    {
                        page.Load();
                    }
                    else
                    {
                        ownLost |= ReferenceEquals(page, shownOwn);
                        keep = page.Content is null ? keep : sent.Length;
                        page.Lose();
                    }

                    break;
                case 11:
                    // Was es noch nie zeigte, geht auch mit ihm nicht verloren – einmal.
                    keep = shownOwn.Content is { Length: > 0 } || ownLost ? sent.Length : keep;
                    ownLost = false;
                    own.Release();
                    (own, ownPage) = stage.ReadyHostWithOutput(session);
                    pages.Add(ownPage);
                    shownOwn = new PlayedPage(own, ownPage, session.Id, (50, 20), open: false, seen: 0);
                    break;
            }
        }

        var ends = random.Next(5) == 0;
        if (ends)
        {
            stage.Shell.CloseSession(session);
        }

        shownMain.Load();
        shownOwn.Load();
        for (var busy = true; busy;)
        {
            stage.Ui.Run();
            busy = shownMain.Step() | shownOwn.Step() || stage.Ui.HasWork;
        }

        var what = $"sent {Short(sent.ToString())}, main {Short(shownMain.Content)}, own {Short(shownOwn.Content)}, ended {ends}, size {connection.Size}";
        if (ends)
        {
            Assert.True(shownMain.Content is null && shownOwn.Content is null, what);
            Assert.True(main.Backlog(session.Id) == 0 && own.Backlog(session.Id) == 0, what);
            Assert.False(stage.Shell.TerminalFeeds.Remove(session.Id), what);
            return;
        }

        var (shows, other) = session.IsDetached ? (shownOwn, shownMain) : (shownMain, shownOwn);
        Assert.True(other.Content is null, what);
        Assert.True(shows.Content is { } content && sent.ToString().EndsWith(content, StringComparison.Ordinal) && content.Length >= sent.Length - keep, what);
        Assert.True((session.IsDetached ? own : main).Backlog(session.Id) == 0, what);
        Assert.True(connection.Paused.LastOrDefault() == false, what);
        Assert.True(connection.Size == shows.Size, what);

        void Emit(string text)
        {
            sent.Append(text);
            connection.Emit(text);
        }

        int Closed() => pages.Sum(page => page.Posted.Count(json => json.Contains("\"type\":\"close\"", StringComparison.Ordinal)));

        static string Short(string? text) => text is null ? "-" : text.Length > 400 ? $"{text[..200]} … {text[^200..]} ({text.Length})" : text;
    }

    /// <summary>Was <c>terminal.js</c> mit den Nachrichten über ein Terminal macht – eine je Schritt.</summary>
    private sealed class PlayedPage(TerminalHostCore core, RecordedTerminalHost page, string id, (int Columns, int Rows) size, bool open, int? seen = null)
    {
        private int _done = seen ?? page.Posted.Count;
        private bool _reported = open && Report(core, id, size);

        /// <summary>Was im Terminal steht; <c>null</c>, wenn die Seite keines hat.</summary>
        public string? Content { get; private set; } = open ? string.Empty : null;

        public (int Columns, int Rows) Size => size;

        public bool IsLost { get; private set; }

        public void Lose()
        {
            core.PageLost();
            (IsLost, Content, _reported, _done) = (true, null, false, page.Posted.Count);
        }

        public void Load()
        {
            if (IsLost)
            {
                IsLost = false;
                core.Receive(TerminalStage.Ready);
            }
        }

        private static bool Report(TerminalHostCore core, string id, (int Columns, int Rows) size)
        {
            core.Receive($$"""{"type":"resize","id":"{{id}}","cols":{{size.Columns}},"rows":{{size.Rows}}}""");
            return true;
        }

        public bool Step()
        {
            while (!IsLost && _done < page.Posted.Count)
            {
                var json = page.Posted[_done++];
                if (!json.Contains($"\"{id}\"", StringComparison.Ordinal))
                {
                    continue;
                }

                var message = JsonDocument.Parse(json).RootElement;
                var type = message.GetProperty("type").GetString();
                if (type == "layout")
                {
                    // Steht es in der Anordnung, misst die Seite es und meldet, was sie noch nicht gemeldet hat.
                    if (Content is not null && !_reported && message.TryGetProperty("tree", out var tree) && tree.GetRawText().Contains($"\"{id}\"", StringComparison.Ordinal))
                    {
                        _reported = Report(core, id, size);
                    }

                    return true;
                }

                if (message.GetProperty("id").GetString() != id)
                {
                    continue;
                }

                switch (type)
                {
                    case "open":
                        Content ??= string.Empty;
                        _reported = false;
                        return true;
                    case "close":
                        Content = null;
                        return true;
                    case "write":
                        // Ein Terminal, das sie nicht kennt, schreibt sie nicht und bestätigt nichts.
                        if (Content is not null)
                        {
                            var bytes = message.GetProperty("data").GetBytesFromBase64();
                            Content += Encoding.UTF8.GetString(bytes);
                            core.Receive($$"""{"type":"ack","id":"{{id}}","count":{{bytes.Length}}}""");
                        }

                        return true;
                    case "snapshot":
                        core.Receive(RecordedTerminalHost.Answer(json, Content ?? string.Empty));
                        return true;
                }
            }

            return false;
        }
    }
}
