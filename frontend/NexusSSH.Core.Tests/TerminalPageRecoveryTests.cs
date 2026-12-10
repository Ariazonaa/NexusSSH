using System.Text;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Terminals;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Wenn der Prozess der Terminal-Seite unter Windows abstürzt oder hängt (<see cref="TerminalPageRecovery"/>): Die
/// Sitzung bleibt nicht nach 1 MiB Ausgabe stehen, die Karte „Neu laden“ erscheint mit dem richtigen Fokus, und danach
/// läuft die Ausgabe weiter.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class TerminalPageRecoveryTests
{
    private static readonly byte[] TooMuch = new byte[TerminalOutputPump.HighWater + 1];

    private static string Shown(RecordedTerminalHost page, string name = "a")
        => string.Concat(page.Log.Where(line => line.StartsWith($"write {name} ", StringComparison.Ordinal)).Select(line => line[$"write {name} ".Length..]));

    [Fact]
    public void A_crashed_page_releases_a_session_paused_at_high_water_and_resumes_after_reload()
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        var recovery = new TerminalPageRecovery(core.PageLost);

        // Über 1 MiB unbestätigte Ausgabe: die Sitzung ist angehalten.
        stage.Connection(0).EmitBytes(TooMuch);
        stage.Ui.Run();
        Assert.Equal([true], stage.Connection(0).Paused);

        // Prozess abgestürzt: Karte zeigen, PageLost rufen – die Sitzung läuft sofort weiter.
        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.Crashed));
        Assert.True(recovery.IsProblemShown);
        Assert.False(recovery.IsHanging);
        Assert.True(recovery.FocusReloadButton);
        Assert.Equal(L.Get("TerminalPageCrashed"), recovery.ProblemTitle);
        Assert.Equal(L.Get("TerminalPageCrashedText"), recovery.ProblemText);
        Assert.Equal([true, false], stage.Connection(0).Paused);
        Assert.Equal(0, core.Backlog(stage.Tabs[0].Id));

        // Auch weitere Ausgabe während des Absturzes hält die Sitzung nicht an.
        stage.Connection(0).Emit("after ");
        stage.Ui.Run();
        Assert.Equal([true, false], stage.Connection(0).Paused);

        // „Neu laden“: bestehendes WebView laden, Karte ausblenden.
        Assert.Equal(PageRecoveryAction.Reload, recovery.Reload());
        Assert.False(recovery.IsProblemShown);

        page.Log.Clear();
        core.Receive(TerminalStage.Ready);
        stage.Connection(0).Emit("ready");
        stage.Ui.Run();

        var shown = Shown(page);
        Assert.Equal(TooMuch.Length + "after ready".Length, Encoding.UTF8.GetByteCount(shown));
        Assert.EndsWith("after ready", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_browser_process_exit_requires_recreating_the_webview_and_calls_page_lost_once()
    {
        var lost = 0;
        var recovery = new TerminalPageRecovery(() => lost++);

        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.BrowserExited));
        Assert.Equal(1, lost);
        Assert.True(recovery.IsProblemShown);
        Assert.True(recovery.FocusReloadButton);

        // Ein nachlaufender Renderer-Absturz löst PageLost nicht erneut aus und nimmt den Neuaufbau nicht zurück.
        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.Crashed));
        Assert.Equal(1, lost);

        Assert.Equal(PageRecoveryAction.Recreate, recovery.Reload());
        Assert.Equal(2, lost);
        Assert.False(recovery.IsProblemShown);
    }

    [Fact]
    public void An_unresponsive_page_keeps_focus_off_the_button_and_recovers_on_a_message()
    {
        L.Init(AppLanguage.English);
        var lost = 0;
        var recovery = new TerminalPageRecovery(() => lost++);

        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.Hangs));
        Assert.Equal(0, lost);
        Assert.True(recovery.IsProblemShown);
        Assert.True(recovery.IsHanging);
        Assert.False(recovery.FocusReloadButton);
        Assert.True(recovery.BlocksTab(problemCardHasFocus: true));
        Assert.False(recovery.BlocksTab(problemCardHasFocus: false));
        Assert.Equal(L.Get("TerminalPageHangs"), recovery.ProblemTitle);
        Assert.Equal(L.Get("TerminalPageHangsText"), recovery.ProblemText);

        // Meldet sie sich wieder, verschwindet die Karte ohne PageLost.
        Assert.Equal(PageRecoveryAction.HideProblem, recovery.OnMessage());
        Assert.Equal(0, lost);
        Assert.False(recovery.IsProblemShown);
        Assert.False(recovery.IsHanging);
        Assert.False(recovery.BlocksTab(problemCardHasFocus: true));
        Assert.Equal(PageRecoveryAction.None, recovery.OnMessage());
    }

    [Fact]
    public void Reloading_an_unresponsive_page_calls_page_lost_and_recreates()
    {
        var lost = 0;
        var recovery = new TerminalPageRecovery(() => lost++);

        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.Hangs));
        Assert.Equal(0, lost);

        // Hängt der Prozess noch, wird das WebView neu aufgebaut statt nur die alte Seite neu zu laden.
        Assert.Equal(PageRecoveryAction.Recreate, recovery.Reload());
        Assert.Equal(1, lost);
        Assert.False(recovery.IsProblemShown);
        Assert.False(recovery.IsHanging);
    }

    [Fact]
    public void An_unresponsive_page_that_then_crashes_switches_to_crashed_and_reload()
    {
        var lost = 0;
        var recovery = new TerminalPageRecovery(() => lost++);

        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.Hangs));
        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.Crashed));
        Assert.Equal(1, lost);
        Assert.False(recovery.IsHanging);
        Assert.True(recovery.FocusReloadButton);
        Assert.False(recovery.BlocksTab(problemCardHasFocus: true));

        // Ein spätes „hängt“ nach dem Absturz dreht den Zustand nicht zurück.
        Assert.Equal(PageRecoveryAction.None, recovery.OnProcessFailed(TerminalPageFailure.Hangs));
        Assert.False(recovery.IsHanging);

        Assert.Equal(PageRecoveryAction.Reload, recovery.Reload());
    }

    [Fact]
    public void An_auxiliary_process_failure_is_ignored()
    {
        var lost = 0;
        var recovery = new TerminalPageRecovery(() => lost++);

        Assert.Equal(PageRecoveryAction.None, recovery.OnProcessFailed(null));
        Assert.Equal(0, lost);
        Assert.False(recovery.IsProblemShown);
    }

    [Fact]
    public void A_page_that_crashes_again_before_ready_can_be_reloaded_again()
    {
        var lost = 0;
        var recovery = new TerminalPageRecovery(() => lost++);

        for (var round = 0; round < 3; round++)
        {
            Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.Crashed));
            Assert.True(recovery.IsProblemShown);
            Assert.Equal(PageRecoveryAction.Reload, recovery.Reload());
            Assert.False(recovery.IsProblemShown);
        }

        Assert.Equal(6, lost);
    }

    [Fact]
    public void After_release_failures_messages_and_reloads_do_nothing()
    {
        var lost = 0;
        var recovery = new TerminalPageRecovery(() => lost++);
        recovery.Release();

        Assert.Equal(PageRecoveryAction.None, recovery.OnProcessFailed(TerminalPageFailure.Crashed));
        Assert.Equal(PageRecoveryAction.None, recovery.OnProcessFailed(TerminalPageFailure.BrowserExited));
        Assert.Equal(PageRecoveryAction.None, recovery.OnMessage());
        Assert.Equal(PageRecoveryAction.None, recovery.Reload());
        Assert.Equal(0, lost);
    }

    [Fact]
    public void Problem_focus_goes_to_the_reload_button_only_when_the_terminal_had_focus_and_returns_afterwards()
    {
        var recovery = new TerminalPageRecovery(() => { });

        // Fokus woanders (z. B. Dateibrowser): Knopf stiehlt keinen Fokus.
        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.Crashed));
        Assert.Equal(ProblemFocusTarget.None, recovery.FocusForProblem(terminalHasFocus: false, problemHasFocus: false));
        Assert.False(recovery.ShouldReturnFocus(problemHasFocus: false, focusIsNobody: true));

        // Fokus im Terminal: Knopf bekommt ihn; beim Neuladen geht er zurück.
        Assert.Equal(ProblemFocusTarget.ReloadButton, recovery.FocusForProblem(terminalHasFocus: true, problemHasFocus: false));
        Assert.True(recovery.ShouldReturnFocus(problemHasFocus: true, focusIsNobody: false));

        // Wer unterdessen woanders hin gewechselt ist, bleibt dort.
        Assert.Equal(ProblemFocusTarget.ReloadButton, recovery.FocusForProblem(terminalHasFocus: true, problemHasFocus: false));
        Assert.False(recovery.ShouldReturnFocus(problemHasFocus: false, focusIsNobody: false));

        // Klick auf „Neu laden“, obwohl das Terminal vorher keinen Fokus hatte: Fokus fällt nicht ins Leere.
        Assert.Equal(ProblemFocusTarget.None, recovery.FocusForProblem(terminalHasFocus: false, problemHasFocus: false));
        Assert.True(recovery.ShouldReturnFocus(problemHasFocus: true, focusIsNobody: false));
    }

    [Fact]
    public void Hanging_focus_stays_on_the_card_and_moves_to_the_button_if_it_then_crashes()
    {
        var recovery = new TerminalPageRecovery(() => { });

        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.Hangs));
        Assert.Equal(ProblemFocusTarget.Card, recovery.FocusForProblem(terminalHasFocus: true, problemHasFocus: false));

        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.Crashed));
        Assert.Equal(ProblemFocusTarget.ReloadButton, recovery.FocusForProblem(terminalHasFocus: false, problemHasFocus: true));

        // Hatte das Terminal vorher den Fokus und liegt er beim Ausblenden nirgends, geht er einmal zurück.
        Assert.True(recovery.ShouldReturnFocus(problemHasFocus: false, focusIsNobody: true));
        Assert.False(recovery.ShouldReturnFocus(problemHasFocus: false, focusIsNobody: true));
    }

    [Fact]
    public void When_reloading_fails_the_card_drops_the_button_and_keeps_the_session_running()
    {
        var lost = 0;
        var recovery = new TerminalPageRecovery(() => lost++);

        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnProcessFailed(TerminalPageFailure.BrowserExited));
        Assert.True(recovery.CanReload);
        Assert.Equal(PageRecoveryAction.Recreate, recovery.Reload());
        Assert.Equal(2, lost);

        Assert.Equal(PageRecoveryAction.ShowProblem, recovery.OnReloadFailed());
        Assert.Equal(3, lost);
        Assert.True(recovery.IsProblemShown);
        Assert.False(recovery.CanReload);
        Assert.False(recovery.FocusReloadButton);
        Assert.Equal(L.Get("TerminalPageGone"), recovery.ProblemTitle);
        Assert.Equal(L.Get("TerminalPageGoneText"), recovery.ProblemText);
        Assert.Equal(ProblemFocusTarget.Card, recovery.FocusForProblem(terminalHasFocus: false, problemHasFocus: true));

        // Danach tun weitere Abstürze, Meldungen oder Neuladen nichts mehr.
        Assert.Equal(PageRecoveryAction.None, recovery.OnProcessFailed(TerminalPageFailure.Crashed));
        Assert.Equal(PageRecoveryAction.None, recovery.OnMessage());
        Assert.Equal(PageRecoveryAction.None, recovery.Reload());
        Assert.Equal(3, lost);

        var released = new TerminalPageRecovery(() => lost++);
        released.Release();
        Assert.Equal(PageRecoveryAction.None, released.OnReloadFailed());
        Assert.Equal(3, lost);
    }
}
