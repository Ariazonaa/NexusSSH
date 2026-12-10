using NexusSSH.Core.Localization;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>Wann das Terminal den Fokus in seinem Fenster nehmen darf – und was es nur angeboten bekommt.</summary>
[Collection(LanguageCollection.Name)]
public sealed class FocusRulesTests
{
    // Die ganze Tafel: Was ein Server auslösen kann (Offered), nimmt den Fokus keinem Feld und keinem Bedienelement.
    [Theory]
    [InlineData(FocusHolder.Nobody, FocusRequest.Offered, true)]
    [InlineData(FocusHolder.Terminal, FocusRequest.Offered, true)]
    [InlineData(FocusHolder.Field, FocusRequest.Offered, false)]
    [InlineData(FocusHolder.Control, FocusRequest.Offered, false)]
    [InlineData(FocusHolder.Nobody, FocusRequest.Asked, true)]
    [InlineData(FocusHolder.Terminal, FocusRequest.Asked, true)]
    [InlineData(FocusHolder.Field, FocusRequest.Asked, true)]
    [InlineData(FocusHolder.Control, FocusRequest.Asked, true)]
    public void What_the_terminal_may_take(FocusHolder holder, FocusRequest request, bool may)
        => Assert.Equal(may, FocusRules.MayTake(holder, request));

    [Fact]
    public void The_table_names_every_case()
    {
        var cases = typeof(FocusRulesTests).GetMethod(nameof(What_the_terminal_may_take))!
            .GetCustomAttributes(typeof(InlineDataAttribute), false).Length;

        Assert.Equal(Enum.GetValues<FocusHolder>().Length * Enum.GetValues<FocusRequest>().Length, cases);
    }

    // Ein Menü steht in einem Fenster für sich. Wird das darunter aktiv (sway), gibt Avalonia den Fokus dem, der ihn dort zuletzt
    // hatte – mitten im offenen Menü dem Terminal.
    [Theory]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, false, false, false, false)]
    [InlineData(true, true, false, false, true)]
    [InlineData(true, false, true, false, true)]
    [InlineData(true, false, false, true, true)]
    public void Out_of_an_open_popup_only_the_user_leads(bool fromPopup, bool asked, bool clicked, bool navigated, bool may)
        => Assert.Equal(may, FocusRules.MayReceive(fromPopup, asked, clicked, navigated));

    // Was niemand kennt, darf nichts.
    [Fact]
    public void An_unknown_holder_or_request_is_not_enough()
    {
        Assert.False(FocusRules.MayTake((FocusHolder)9, FocusRequest.Offered));
        Assert.False(FocusRules.MayTake(FocusHolder.Field, (FocusRequest)9));
    }

    [Fact]
    public void A_command_that_opens_splits_or_switches_leads_into_the_terminal_and_closing_does_not()
    {
        var shell = TestShell.Create(out _);
        var leads = shell.Commands.Select(command => command.Id).Where(FocusRules.LeadsIntoTerminal).Order(StringComparer.Ordinal);

        Assert.Equal(
            [
                "session.duplicate", "session.newLocal", "session.next", "session.previous", "session.reconnect", "session.reconnectVerbose",
                "terminal.equalize", "terminal.focusDown", "terminal.focusLeft", "terminal.focusRight", "terminal.focusUp",
                "terminal.splitDown", "terminal.splitRight", "terminal.unsplit", "terminal.zoomPane", "tmux.newWindow",
            ],
            leads);
        Assert.False(FocusRules.LeadsIntoTerminal("session.close"));
        Assert.False(FocusRules.LeadsIntoTerminal("unknown"));
    }

    // --- Was davon beim Wirt ankommt ---

    [Fact]
    public void A_new_arrangement_is_offered_and_never_asked_for()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (_, page) = stage.ReadyHost();
        (page.Offered, page.Asked) = (0, 0);

        stage.Shell.ActiveSession = stage.Tabs[0];
        stage.Shell.Split(sideBySide: true);
        stage.Shell.ToggleZoom();
        stage.Shell.CloseSession(stage.Tabs[^1]);
        stage.Ui.Run();

        Assert.True(page.Offered >= 4, $"{page.Offered}");
        Assert.Equal(0, page.Asked);
    }

    [Fact]
    public void A_page_that_gets_ready_offers_too()
    {
        using var stage = new TerminalStage();
        var (_, page) = stage.ReadyHost();

        Assert.Equal((1, 0), (page.Offered, page.Asked));
    }

    [Fact]
    public void What_the_user_wants_is_asked_for()
    {
        using var stage = new TerminalStage(tabs: 2);
        var (core, page) = stage.ReadyHost();
        (page.Offered, page.Asked) = (0, 0);

        core.FocusTerminal();
        Assert.Equal((0, 1), (page.Offered, page.Asked));

        stage.Shell.FocusTerminal();
        Assert.Equal((0, 2), (page.Offered, page.Asked));
    }

    // Ein Kürzel war schon unterwegs, als der Benutzer das Terminal verließ.
    [Theory]
    [InlineData("view.nextPane", false)]
    [InlineData("view.previousPane", false)]
    [InlineData("view.terminalOnly", false)]
    [InlineData("terminal.zoomIn", true)]
    [InlineData("terminal.find", true)]
    public void A_page_without_the_focus_cannot_fetch_it(string key, bool runs)
    {
        using var stage = new TerminalStage();
        var (core, page) = stage.ReadyHost();
        page.HoldsFocus = false;
        List<UiRequest> asked = [];
        stage.Shell.UiRequested += asked.Add;
        var size = stage.Shell.TerminalFontSize;

        core.Receive($$"""{"type":"shortcut","key":"{{key}}"}""");

        Assert.Empty(asked);
        Assert.False(stage.Shell.IsTerminalOnly);
        Assert.Equal(runs, stage.Shell.TerminalFontSize != size || stage.Shell.Search.IsOpen);

        page.HoldsFocus = true;
        core.Receive("""{"type":"shortcut","key":"view.nextPane"}""");
        Assert.Equal([UiRequest.FocusNextPane], asked);

        core.Receive("""{"type":"shortcut","key":"view.terminalOnly"}""");
        Assert.True(stage.Shell.IsTerminalOnly);
    }
}
