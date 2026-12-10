using NexusSSH.Core.Terminals;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Die Terminal-Seite ist abgestürzt (unter Linux ein eigener Prozess) und lädt später neu: Die Sitzungen laufen weiter,
/// und was sie unterdessen ausgaben, steht danach im neuen Terminal.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class TerminalPageLostTests
{
    private static List<string> Written(RecordedTerminalHost page)
        => [.. page.Take().Where(line => line.StartsWith("write ", StringComparison.Ordinal))];

    private static void Acknowledge(TerminalStage stage, TerminalHostCore core, int session, int count)
        => core.Receive(stage.Message("ack", session, $",\"count\":{count}"));

    private static void Reload(TerminalStage stage, TerminalHostCore core, RecordedTerminalHost page)
    {
        page.Revive();
        core.Receive(TerminalStage.Ready);
        stage.Ui.Run();
    }

    [Fact]
    public void What_comes_while_the_page_is_gone_is_in_the_next_one_in_order()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.ReadyHost();
        stage.Connection(0).Emit("shown ");
        stage.Ui.Run();
        Acknowledge(stage, core, 0, 6);

        // Wartet noch, als die Seite abstürzt.
        stage.Connection(0).Emit("one ");
        page.Take();
        core.PageLost();
        stage.Ui.Run();
        stage.Connection(0).Emit("two ");
        stage.Connection(1).Emit("other");
        stage.Ui.Run();
        Assert.Empty(page.Take());

        Reload(stage, core, page);
        Assert.Equal(["write a one two ", "write b other"], Written(page));

        stage.Connection(0).Emit("three");
        stage.Ui.Run();
        Assert.Equal(["write a three"], page.Take());
    }

    [Fact]
    public void The_next_page_gets_everything_anew_before_the_output()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        core.PageLost();
        stage.Connection(0).Emit("x");
        page.Take();

        Reload(stage, core, page);

        Assert.Equal(
            ["options", $"background {stage.Shell.TerminalTheme.Background} around", "backdrop  70", "open a", "label a server0 closed", "layout a active a", "focus", "write a x"],
            page.Take());
    }

    [Fact]
    public void A_session_that_waited_for_the_page_runs_on_without_it()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        stage.Connection(0).EmitBytes(new byte[TerminalOutputPump.HighWater + 1]);
        stage.Ui.Run();
        Assert.Equal([true], stage.Connection(0).Paused);

        core.PageLost();

        Assert.Equal([true, false], stage.Connection(0).Paused);
        Assert.Equal(0, core.Backlog(stage.Tabs[0].Id));
        page.Take();
        Reload(stage, core, page);
        Assert.NotEmpty(Written(page));
        Assert.Equal([true, false, true], stage.Connection(0).Paused);
    }

    // Eine Seite, die hängt, nimmt noch an, was sie nie zeigt.
    [Fact]
    public void What_was_sent_and_never_acknowledged_comes_again_before_what_waits()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.ReadyHost();
        foreach (var text in (string[])["one ", "two ", "three "])
        {
            stage.Connection(0).Emit(text);
            stage.Ui.Run();
        }

        stage.Connection(1).Emit("other");
        stage.Ui.Run();
        Assert.Equal(["write a one ", "write a two ", "write a three ", "write b other"], Written(page));

        // Die erste Nachricht ganz, die zweite zur Hälfte.
        Acknowledge(stage, core, 0, 6);
        Acknowledge(stage, core, 1, 5);
        stage.Connection(0).Emit("four ");
        core.PageLost();
        stage.Connection(0).Emit("five");
        stage.Ui.Run();
        page.Take();

        Reload(stage, core, page);
        Assert.Equal(["write a o three four five"], Written(page));
    }

    // Vielleicht war es gerade das, woran sie starb: Noch einmal bekommt es keine.
    [Fact]
    public void What_a_second_page_never_acknowledged_either_is_not_sent_a_third_time()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.ReadyHost();
        stage.Connection(0).Emit("bad");
        stage.Connection(1).Emit("one");
        stage.Ui.Run();
        core.PageLost();
        page.Take();
        Reload(stage, core, page);
        Assert.Equal(["write a bad", "write b one"], Written(page));

        // Die zweite Sitzung kam an.
        Acknowledge(stage, core, 1, 3);
        stage.Connection(1).Emit("two");
        stage.Ui.Run();
        stage.Connection(0).Emit("waits");
        core.PageLost();
        page.Take();
        Reload(stage, core, page);
        Assert.Equal(["write a waits", "write b two"], Written(page));

        // Was danach ankommt, zählt wieder.
        Acknowledge(stage, core, 0, 5);
        stage.Connection(0).Emit("fine");
        stage.Ui.Run();
        core.PageLost();
        page.Take();
        Reload(stage, core, page);
        Assert.Contains("write a fine", Written(page));
    }

    // Nach einem Aufruf, der scheiterte, lebt die alte noch: Was sie jetzt bestätigt, hebt „nur einmal“ nicht auf.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_the_lost_page_still_acknowledges_does_not_count(bool twice)
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        stage.Connection(0).Emit("bad");
        stage.Ui.Run();
        core.PageLost();
        Acknowledge(stage, core, 0, 3);
        if (twice)
        {
            core.PageLost();
            Acknowledge(stage, core, 0, 1);
        }

        page.Take();
        Reload(stage, core, page);
        Assert.Equal(["write a bad"], Written(page));

        core.PageLost();
        Acknowledge(stage, core, 0, 3);
        page.Take();
        Reload(stage, core, page);
        Assert.Empty(Written(page));
        Assert.Equal(0, core.Backlog(stage.Tabs[0].Id));
    }

    // Nur was schon zweimal bei einer Seite war, gilt als verdächtig.
    [Fact]
    public void What_only_one_page_was_sent_comes_again_whatever_was_lost_before()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();

        // Nichts war unterwegs; das zählt nicht.
        core.PageLost();
        page.Take();
        Reload(stage, core, page);
        foreach (var text in (string[])["one", "two"])
        {
            stage.Connection(0).Emit(text);
            stage.Ui.Run();
            core.PageLost();
            page.Take();
            Reload(stage, core, page);
            Assert.Equal([$"write a {text}"], Written(page));

            core.PageLost();
            page.Take();
            Reload(stage, core, page);
            Assert.Empty(Written(page));
        }
    }

    // Was sie nicht mehr bestätigt, hält auch die neue Seite nicht an.
    [Fact]
    public void However_much_comes_meanwhile_the_session_is_not_paused()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        core.PageLost();
        for (var block = 0; block < 40; block++)
        {
            stage.Connection(0).EmitBytes(new byte[128 * 1024]);
            stage.Ui.Run();
        }

        Assert.Empty(stage.Connection(0).Paused);
        page.Take();
        Reload(stage, core, page);
        Assert.Equal([true], stage.Connection(0).Paused);
    }

    [Fact]
    public void Crashing_again_and_again_loses_nothing()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        for (var round = 0; round < 5; round++)
        {
            core.PageLost();
            stage.Connection(0).Emit("a");
            core.PageLost();
            stage.Ui.Run();
            stage.Connection(0).Emit("b");
            page.Take();
            Reload(stage, core, page);
            Assert.Equal(["write a ab"], Written(page));
            Acknowledge(stage, core, 0, 2);
        }
    }

    // Abgestürzt zwischen „bereit“ und dem Anschließen der Ausgabe.
    [Fact]
    public void A_page_that_crashes_right_after_it_is_ready_loses_nothing()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.Host();
        stage.Connection(0).Emit("early ");
        core.Receive(TerminalStage.Ready);
        core.PageLost();
        stage.Ui.Run();
        stage.Connection(0).Emit("late");
        stage.Ui.Run();
        Assert.Empty(Written(page));

        Reload(stage, core, page);
        Assert.Equal(["write a early late"], Written(page));
    }

    [Fact]
    public void A_page_that_crashes_before_it_is_ready_changes_nothing()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.Host();
        stage.Connection(0).Emit("early");
        core.PageLost();
        stage.Ui.Run();
        Assert.Equal(0, page.Attempts);

        Reload(stage, core, page);
        Assert.Equal(["write a early"], Written(page));
    }

    [Fact]
    public void A_session_opened_while_the_page_is_gone_is_on_the_next_one()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        core.PageLost();
        page.Take();
        stage.Open();
        stage.Connection(1).Emit("new");
        stage.Ui.Run();
        Assert.DoesNotContain(page.Take(), line => line != "focus" && !line.StartsWith("background", StringComparison.Ordinal));

        Reload(stage, core, page);
        var done = page.Take();
        Assert.Contains("open b", done);
        Assert.Contains("write b new", done);
    }

    [Fact]
    public void A_session_closed_while_the_page_is_gone_is_heard_no_longer()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.ReadyHost();
        core.PageLost();
        stage.Shell.CloseSession(stage.Tabs[0]);
        stage.Connection(0).Emit("gone");
        stage.Ui.Run();
        page.Take();

        Reload(stage, core, page);
        Assert.DoesNotContain(page.Take(), line => line.Contains(" a", StringComparison.Ordinal) && !line.Contains("active", StringComparison.Ordinal) && !line.StartsWith("background", StringComparison.Ordinal));
        Assert.False(stage.Shell.TerminalFeeds.Remove(stage.Tabs[0].Id));
    }

    // Die Seite sollte gerade den Inhalt eines Terminals nennen, das umzieht.
    [Fact]
    public void A_session_that_is_moving_moves_on_without_its_content()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.ReadyHost();
        List<string> left = [];
        core.Left += session => left.Add(stage.NameOf(session.Id));
        stage.Shell.Detach(stage.Tabs[0]);
        page.Take();

        core.PageLost();

        Assert.Equal(["a"], left);
        Assert.Empty(page.Take());
        stage.Connection(0).Emit("kept");
        var (_, own) = stage.ReadyHostWithOutput(stage.Tabs[0]);
        Assert.Equal(["write a kept"], Written(own));
    }

    // Die Seite, zu der es zieht, stürzt ab, während die andere den Inhalt noch nennt.
    [Fact]
    public void A_session_that_is_moving_here_waits_for_the_next_page_with_its_content()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage) = stage.ReadyHost();
        var (own, page) = stage.ReadyHost(stage.Tabs[0]);
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Ui.Run();

        own.PageLost();
        stage.Connection(0).Emit("kept ");
        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, "content "));
        stage.Ui.Run();
        stage.Connection(0).Emit("later");
        stage.Ui.Run();
        page.Take();

        Reload(stage, own, page);
        Assert.Equal(["write a content kept later"], Written(page));
    }

    // Stürzt die Zielseite während eines Umzugs ab (ob sie schon stand oder noch lud), darf die Sitzung nicht angehalten
    // bleiben und wird bis zum Neuladen auch bei weiterer Flut nicht mehr angehalten.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_session_that_is_moving_here_is_not_paused_after_this_page_is_lost(bool wasReady)
    {
        using var stage = new TerminalStage(tabs: 2);
        var (main, mainPage) = stage.ReadyHost();
        var (own, page) = wasReady ? stage.ReadyHost(stage.Tabs[0]) : stage.Host(stage.Tabs[0]);
        stage.Shell.Detach(stage.Tabs[0]);
        stage.Connection(0).EmitBytes(new byte[TerminalFeed.PauseHeld]);
        Assert.Equal([true], stage.Connection(0).Paused);

        own.PageLost();
        Assert.Equal([true, false], stage.Connection(0).Paused);

        for (var block = 0; block < 20; block++)
        {
            stage.Connection(0).EmitBytes(new byte[128 * 1024]);
        }

        main.Receive(mainPage.AnswerTo(stage.Tabs[0].Id, "content "));
        stage.Ui.Run();
        for (var block = 0; block < 20; block++)
        {
            stage.Connection(0).EmitBytes(new byte[128 * 1024]);
        }

        Assert.Equal([true, false], stage.Connection(0).Paused);
        page.Take();
        Reload(stage, own, page);
        Assert.Equal([true, false, true], stage.Connection(0).Paused);
        Assert.StartsWith("write a content ", Written(page)[0], StringComparison.Ordinal);
    }

    // Um die Antwort hatte die App die alte Seite gebeten.
    [Theory]
    [InlineData("terminal.copyOneLine", "copied", ""","key":"line","data":"x" """)]
    [InlineData("terminal.copyLastOutput", "output", ""","data":"x","found":true""")]
    [InlineData("terminal.save", "text", ""","data":"x" """)]
    public void What_the_old_page_was_asked_for_the_next_one_cannot_answer(string command, string message, string answer)
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        Assert.Contains(stage.Shell.Commands, known => known.Id == command);
        stage.Shell.RunCommand(command);
        core.PageLost();
        Reload(stage, core, page);
        page.Take();

        core.Receive(stage.Message(message, 0, answer));
        stage.Ui.Run();

        Assert.Empty(page.Written);
        Assert.Empty(page.Take());
    }

    [Fact]
    public void A_released_host_does_not_care()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        core.Release();
        stage.Connection(0).Emit("kept");
        core.PageLost();
        stage.Ui.Run();
        page.Take();

        var (_, next) = stage.ReadyHostWithOutput();
        Assert.Equal(["write a kept"], Written(next));
    }
}
