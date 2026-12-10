using System.Text;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>Teilen, suchen, Farbschema, beendete Verbindung – und wem der Fokus bei alledem gehört.</summary>
public sealed class TerminalWorkspaceTests
{
    // --- Teilung: vom Baum zur Seite ---

    private static string Tree(WindowStage stage, JsonElement node)
        => node.ValueKind != JsonValueKind.Object ? "-"
            : node.TryGetProperty("id", out var id) ? stage.Shell.Sessions.Single(session => session.Id == id.GetString()).Title
            : (node.GetProperty("dir").GetString() == "row" ? "[{0}]" : "<{0}>").Replace("{0}", string.Join(' ', node.GetProperty("items").EnumerateArray().Select(item => Tree(stage, item))), StringComparison.Ordinal);

    private static string LastLayout(WindowStage stage)
    {
        var last = stage.Posted("layout")[^1];
        var zoom = last.TryGetProperty("zoom", out var zoomed) && zoomed.ValueKind == JsonValueKind.String ? $" zoom {Name(zoomed)}" : string.Empty;
        return $"{Tree(stage, last.GetProperty("tree"))} active {Name(last.GetProperty("id"))}{zoom}";

        string Name(JsonElement id) => stage.Shell.Sessions.Single(session => session.Id == id.GetString()).Title;
    }

    private static void Rename(WindowStage stage, string name)
    {
        stage.Shell.ActiveSession!.Rename(name);
        stage.Run();
    }

    [AvaloniaFact]
    public void The_page_gets_the_tree_of_the_split()
    {
        using var stage = new WindowStage();
        stage.Shortcut("terminal.splitRight");
        Rename(stage, "t1");
        Assert.Equal("[t0 t1] active t1", LastLayout(stage));

        stage.Shortcut("terminal.splitDown");
        Rename(stage, "t2");
        Assert.Equal("[t0 <t1 t2>] active t2", LastLayout(stage));

        stage.Shortcut("terminal.zoomPane");
        Assert.Equal("[t0 <t1 t2>] active t2 zoom t2", LastLayout(stage));
        stage.Shortcut("terminal.zoomPane");
        Assert.Equal("[t0 <t1 t2>] active t2", LastLayout(stage));

        stage.Shortcut("terminal.focusLeft");
        Assert.Equal("[t0 <t1 t2>] active t0", LastLayout(stage));

        // Die Seite meldet, was der Benutzer in ihr zieht und anklickt; die Shell antwortet mit der neuen Anordnung.
        var (t0, t1, t2) = (Id("t0"), Id("t1"), Id("t2"));
        stage.View.Say($$"""{"type":"move","id":"{{t2}}","target":"{{t0}}","side":"left"}""");
        Assert.Equal("[t2 t0 t1] active t0", LastLayout(stage));
        stage.View.Say($$"""{"type":"shares","id":"{{t0}}","path":[],"shares":[0.5,0.3,0.2]}""");
        Assert.Equal([0.5, 0.3, 0.2], stage.Posted("layout")[^1].GetProperty("tree").GetProperty("shares").EnumerateArray().Select(share => Math.Round(share.GetDouble(), 6)));
        stage.View.Say($$"""{"type":"focus","id":"{{t1}}"}""");
        Assert.Equal("[t2 t0 t1] active t1", LastLayout(stage));
        stage.View.Say($$"""{"type":"unsplit","id":"{{t1}}"}""");
        Assert.Equal("[t2 t0] active t0", LastLayout(stage));
        Assert.Equal(3, stage.Shell.Sessions.Count);
        Assert.Equal(1, stage.Created);

        string Id(string title) => stage.Shell.Sessions.Single(session => session.Title == title).Id;
    }

    [AvaloniaFact]
    public void Sixteen_panes_and_not_one_more()
    {
        using var stage = new WindowStage();
        for (var index = 0; index < 15; index++)
        {
            stage.Shell.RunCommand("terminal.equalize");
            stage.Shortcut(index % 2 == 0 ? "terminal.splitRight" : "terminal.splitDown");
        }

        Assert.Equal(16, stage.Shell.Layout.Panes.Count);
        stage.Shortcut("terminal.splitRight");
        Assert.Equal(16, stage.Shell.Sessions.Count);
        Assert.Equal(1, stage.Created);
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void Panes_of_different_sessions_stand_beside_each_other()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shell.SplitWith(stage.Shell.Sessions[0], sideBySide: false);
        stage.Run();

        Assert.Equal("<t1 t0> active t1", LastLayout(stage));
    }


    // Wechseln kostet die Seite nichts: kein neues Terminal, keine Ausgabe noch einmal.
    [AvaloniaFact]
    public void A_switch_of_the_tab_sends_the_arrangement_and_nothing_else()
    {
        using var stage = new WindowStage(tabs: 20);
        foreach (var session in stage.Shell.Sessions)
        {
            stage.Connect(session);
        }

        stage.Run();
        stage.View.Take();
        stage.View.Calls.Clear();

        for (var round = 0; round < 100; round++)
        {
            stage.Shell.ActiveSession = stage.Shell.Sessions[round % 20];
            Assert.Equal(["layout"], stage.View.Take());
        }

        Assert.Equal(1, stage.Created);
        Assert.DoesNotContain("reload", stage.View.Calls);
        Assert.DoesNotContain("release", stage.View.Calls);
    }

    [AvaloniaFact]
    public void The_start_page_and_back_costs_the_page_nothing_either()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shell.ShowHome();
        stage.Shell.ActiveSession = stage.Shell.Sessions[0];

        Assert.Equal(["layout", "layout"], stage.View.Take());
        Assert.True(stage.TerminalFocused);
    }

    // --- Suche ---

    [AvaloniaFact]
    public void The_search_opens_with_the_focus_in_its_field_and_esc_gives_it_back()
    {
        using var stage = new WindowStage();
        Assert.False(stage.Shows("FindBar"));

        stage.Shortcut("terminal.find");
        Assert.True(stage.Shows("FindBar"));
        Assert.True(stage.Field.IsFocused);
        Assert.False(stage.TerminalFocused);

        stage.Key(Key.Escape);
        Assert.False(stage.Shows("FindBar"));
        Assert.True(stage.TerminalFocused);
        Assert.Single(stage.Posted("findClear"));
    }

    [AvaloniaFact]
    public void Asked_for_again_it_leads_back_into_the_field()
    {
        using var stage = new WindowStage();
        stage.Shortcut("terminal.find");
        stage.Type("abc");
        stage.Shell.FocusTerminal();
        Assert.True(stage.TerminalFocused);

        stage.Shortcut("terminal.find");
        Assert.True(stage.Field.IsFocused);
        Assert.Equal("abc", stage.Field.SelectedText);
    }

    [AvaloniaFact]
    public void Typing_searches_and_the_keys_go_on()
    {
        using var stage = new WindowStage();
        stage.Shortcut("terminal.find");
        stage.View.Take();

        stage.Type("ab");
        var find = stage.Posted("find")[^1];
        Assert.Equal("ab", find.GetProperty("data").GetString());

        stage.Key(Key.Enter);
        stage.Key(Key.Enter, RawInputModifiers.Shift);
        Assert.Equal([false, true], stage.Posted("find").Select(message => message.TryGetProperty("backwards", out var back) && back.GetBoolean()));

        stage.Find<ToggleButton>("CaseButton").IsChecked = true;
        stage.Run();
        Assert.True(stage.Posted("find")[^1].GetProperty("matchCase").GetBoolean());
        Assert.True(stage.Shell.Search.MatchCase);

        stage.Click(stage.Find<Button>("PreviousButton"));
        stage.Click(stage.Find<Button>("NextButton"));
        Assert.Equal(2, stage.Posted("find").Count);

        stage.View.Say($$"""{"type":"found","id":"{{stage.Shell.ActiveSession!.Id}}","index":2,"count":12}""");
        Assert.Equal("3 of 12", stage.Find<TextBlock>("FindSummary").Text);

        stage.Click(stage.Find<Button>("CloseButton", inside: "FindBar"));
        Assert.False(stage.Shows("FindBar"));
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void The_button_in_the_title_bar_opens_it_too()
    {
        using var stage = new WindowStage();
        stage.Click(stage.Find<Button>("FindButton"));

        Assert.True(stage.Field.IsFocused);
    }

    [AvaloniaFact]
    public void Closing_it_from_elsewhere_moves_no_focus()
    {
        using var stage = new WindowStage();
        stage.Shortcut("terminal.find");
        var add = stage.Find<Button>("AddButton");
        add.Focus();

        stage.Shell.Search.Close();
        Assert.Same(add, stage.Focused);

        stage.Shortcut("terminal.find");
        stage.Shell.FocusTerminal();
        stage.Shell.Search.Close();
        Assert.True(stage.TerminalFocused);
    }

    private static void Report(WindowStage stage, params string[] lines)
    {
        var items = string.Join(',', lines.Select((line, row) => $$"""{"id":"{{stage.Shell.Sessions[0].Id}}","row":{{row}},"text":{{JsonSerializer.Serialize(line)}}}"""));
        stage.View.Say($$"""{"type":"hits","data":{{JsonSerializer.Serialize(stage.Shell.Search.ListQuery)}},"items":[{{items}}],"more":false}""");
        stage.Run();
    }

    [AvaloniaFact]
    public void The_list_of_hits_names_session_and_line_and_leads_there()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shortcut("terminal.find");
        stage.Type("x");
        Assert.False(stage.Shows("HitsPane"));
        stage.View.Take();

        stage.Find<ToggleButton>("ListButton").IsChecked = true;
        stage.Run();
        Assert.True(stage.Shows("HitsPane"));
        Assert.Equal("x", Assert.Single(stage.Posted("grep")).GetProperty("data").GetString());

        Report(stage, "one x", "two ‮ x");
        var list = stage.Find<ListBox>("HitsList");
        Assert.Equal(2, list.ItemCount);
        Assert.Equal("2 lines in 1 session(s)", stage.Find<TextBlock>("HitsSummary").Text);
        var texts = list.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text).ToList();
        Assert.Contains("one x", texts);
        Assert.DoesNotContain(texts, text => text!.Contains('‮'));
        Assert.DoesNotContain(texts, text => text!.Contains('<'));

        // Mit der Tastatur: hinunter, weiter, Eingabe.
        stage.Field.Focus();
        stage.Key(Key.Down);
        stage.Key(Key.Down);
        Assert.Equal(1, list.SelectedIndex);
        stage.View.Take();
        stage.Key(Key.Enter);

        Assert.Equal("t0", stage.Shell.ActiveSession!.Title);
        var reveal = stage.Posted("reveal")[^1];
        Assert.Equal(1, reveal.GetProperty("row").GetInt32());
        Assert.True(stage.TerminalFocused);
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData(null, "")]
    public void What_is_shown_of_a_line_is_text(string? line, string shown)
        => Assert.Equal(shown, Views.TabLooks.Visible.Convert(line, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void Nothing_in_a_line_turns_the_text_around()
    {
        var shown = (string)Views.TabLooks.Visible.Convert("a" + (char)0x202E + "b" + (char)0x1B, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture)!;

        Assert.DoesNotContain((char)0x202E, shown);
        Assert.DoesNotContain((char)0x1B, shown);
    }

    [AvaloniaFact]
    public void A_click_on_a_hit_leads_there()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shortcut("terminal.find");
        stage.Type("x");
        stage.Find<ToggleButton>("ListButton").IsChecked = true;
        Report(stage, "one x", "two x");

        stage.Click(stage.Find<ListBox>("HitsList").ContainerFromIndex(1)!);

        Assert.Equal("t0", stage.Shell.ActiveSession!.Title);
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void Esc_in_the_list_closes_the_search_and_hiding_the_list_leads_into_the_field()
    {
        using var stage = new WindowStage();
        stage.Shortcut("terminal.find");
        stage.Type("x");
        stage.Find<ToggleButton>("ListButton").IsChecked = true;
        Report(stage, "one x");
        stage.Field.Focus();
        stage.Key(Key.Down);
        Assert.False(stage.Field.IsFocused);

        stage.Find<ToggleButton>("ListButton").IsChecked = false;
        Assert.True(stage.Field.IsFocused);

        stage.Find<ToggleButton>("ListButton").IsChecked = true;
        Report(stage, "one x");
        stage.Key(Key.Down);
        stage.Key(Key.Escape);
        Assert.False(stage.Shows("FindBar"));
        Assert.False(stage.Shows("HitsPane"));
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void The_list_follows_what_is_typed_after_a_pause()
    {
        using var stage = new WindowStage();
        stage.Shortcut("terminal.find");
        stage.Find<ToggleButton>("ListButton").IsChecked = true;
        stage.View.Take();

        stage.Type("ab");
        Assert.Empty(stage.Posted("grep"));
        Assert.Equal(string.Empty, stage.Shell.Search.ListQuery);
        var view = stage.Window.GetVisualDescendants().OfType<Views.TerminalWorkspaceView>().Single();
        Assert.True(view.IsListWaiting);

        view.SearchAll();
        Assert.False(view.IsListWaiting);
        Assert.Equal("ab", Assert.Single(stage.Posted("grep")).GetProperty("data").GetString());
    }

    [AvaloniaFact]
    public void A_screen_reader_can_name_everything_in_the_search()
    {
        using var stage = new WindowStage();
        stage.Shortcut("terminal.find");
        stage.Find<ToggleButton>("ListButton").IsChecked = true;
        stage.Run();

        foreach (var (name, key) in ((string, string)[])[("FindBox", "CmdFind"), ("CaseButton", "FindMatchCase"), ("PreviousButton", "FindPrevious"), ("NextButton", "FindNext"), ("ListButton", "SearchPlaceholder"), ("HitsList", "Search")])
        {
            Assert.Equal(L.Get(key), WindowStage.Peer(stage.Find<Control>(name)).GetName());
        }

        // Eine Fundstelle heißt, wie sie dasteht: Was ein Server ausgab, liest auch eine Sprachausgabe nur gesäubert.
        stage.Type("x");
        stage.Find<ToggleButton>("ListButton").IsChecked = false;
        stage.Find<ToggleButton>("ListButton").IsChecked = true;
        var bad = new string([(char)0x202E, (char)0x1B]);
        stage.Shell.Search.ReportHits("x", [new SearchHit("a", "t0", 0, "one x"), new SearchHit("a", "t0" + bad, 1, "two " + bad + "x")], more: false);
        stage.Run();
        var hits = stage.Find<ListBox>("HitsList");
        var read = Enumerable.Range(0, 2).Select(index => WindowStage.Peer(hits.ContainerFromIndex(index)!).GetName()).ToList();
        Assert.Equal("t0: one x", read[0]);
        Assert.Equal($"t0{Format.Visible(bad)}: two {Format.Visible(bad)}x", read[1]);
        Assert.DoesNotContain(read[1]!, bad.Contains);
        Report(stage, "three x");
        Assert.Equal("t0: three x", WindowStage.Peer(hits.ContainerFromIndex(0)!).GetName());
        stage.Shell.Search.Query = string.Empty;
        stage.Shell.Search.ListQuery = string.Empty;
        stage.Shell.Search.SearchAll();
        stage.Run();

        // Ohne Text hieße sie für eine Sprachausgabe wie ihre Klasse.
        Assert.False(stage.Shows("FindSummary"));
        Assert.False(stage.Shows("HitsSummary"));
        Assert.Equal(AutomationControlType.Edit, WindowStage.Peer(stage.Field).GetAutomationControlType());
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(stage.Find<TextBlock>("FindSummary")));
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(stage.Find<TextBlock>("HitsSummary")));
    }

    // --- Niemand nimmt den Fokus aus einem Feld ---

    // Was ein Server auslösen kann, ohne dass der Benutzer etwas tut.
    public static TheoryData<string> Triggers => new(
        "layout", "title", "bell", "notice", "focus", "exit", "tab closes", "new tab", "shortcut", "moved", "shares", "unsplit", "ready", "reload", "theme", "resize", "disconnect", "reconnect");

    internal static void Trigger(WindowStage stage, string what)
    {
        var shell = stage.Shell;
        var (first, second) = (shell.Sessions[0], shell.Sessions[1]);
        switch (what)
        {
            case "layout":
                shell.EqualizePanes();
                break;
            case "title":
                second.ShowServerTitle = true;
                stage.View.Say($$"""{"type":"title","id":"{{second.Id}}","data":"vim"}""");
                break;
            case "bell":
                stage.View.Say($$"""{"type":"bell","id":"{{first.Id}}"}""");
                break;
            case "notice":
                stage.View.Say($$"""{"type":"notice","id":"{{first.Id}}","title":"a","data":"b"}""");
                break;
            case "focus":
                stage.View.Say($$"""{"type":"focus","id":"{{first.Id}}"}""");
                break;
            case "exit":
                second.Disconnect();
                break;
            case "tab closes":
                shell.CloseSession(second);
                break;
            case "new tab":
                // Wie ein Fenster, das tmux aufmacht und dem die App folgt.
                shell.OpenSession(first.Profile);
                break;
            case "shortcut":
                stage.Shortcut("view.nextPane");
                stage.Shortcut("view.previousPane");
                break;
            case "moved":
                stage.View.Say($$"""{"type":"move","id":"{{first.Id}}","target":"{{second.Id}}","side":"right"}""");
                break;
            case "shares":
                stage.View.Say($$"""{"type":"shares","id":"{{first.Id}}","path":[],"shares":[0.3,0.7]}""");
                break;
            case "unsplit":
                stage.View.Say($$"""{"type":"unsplit","id":"{{first.Id}}"}""");
                break;
            case "ready":
                stage.View.Ready();
                break;
            case "reload":
                stage.View.Fail(PageFailure.Crashed);
                stage.View.Ready();
                break;
            case "theme":
                shell.TerminalTheme = shell.Themes[^1];
                break;
            case "disconnect":
                // Die Verbindung reißt ab, und der Tab, der zu sehen ist, ist danach ein anderer.
                second.Disconnect();
                stage.Run();
                shell.ActiveSession = first;
                break;
            case "reconnect":
                // Ein selbsttätiger Versuch.
                second.Disconnect();
                stage.Run();
                second.Reconnect();
                break;
            case "resize":
                stage.View.Say($$"""{"type":"resize","id":"{{first.Id}}","cols":100,"rows":30}""");
                break;
        }

        stage.Run();
    }

    // Eine neue Anordnung, bei der das Terminal den Fokus angeboten bekommt.
    private static void Arrange(WindowStage stage)
    {
        stage.Run();
        stage.View.Ready();
        stage.Run();
    }

    private static WindowStage Split()
    {
        var stage = new WindowStage(tabs: 2);
        stage.Shell.SplitWith(stage.Shell.Sessions[0], sideBySide: true);
        stage.Connect(stage.Shell.Sessions[0]);
        stage.Connect(stage.Shell.Sessions[1]);
        stage.Run();
        return stage;
    }

    [AvaloniaTheory]
    [MemberData(nameof(Triggers))]
    public void Nothing_a_server_does_takes_the_focus_out_of_the_search(string what)
    {
        using var stage = Split();
        stage.Shortcut("terminal.find");
        stage.Type("ab");
        Assert.True(stage.Field.IsFocused);

        Trigger(stage, what);
        stage.Type("cd");

        Assert.True(stage.Field.IsFocused, what);
        Assert.False(stage.TerminalFocused);
        Assert.Equal("abcd", stage.Field.Text);
    }

    [AvaloniaTheory]
    [MemberData(nameof(Triggers))]
    public void Nothing_a_server_does_takes_the_focus_out_of_a_dialog(string what)
    {
        using var stage = Split();
        var dialog = new TextDialog("title", "label", "ab", "ok");
        _ = dialog.ShowDialog<string?>(stage.Window);
        stage.Run();
        var field = dialog.GetVisualDescendants().OfType<TextBox>().Single();
        field.Focus();
        Assert.True(field.IsFocused);

        Trigger(stage, what);

        Assert.True(field.IsFocused, what);
        Assert.False(stage.TerminalFocused);
        dialog.Close(null);
    }

    [AvaloniaTheory]
    [MemberData(nameof(Triggers))]
    public void Nothing_a_server_does_takes_the_focus_from_a_button(string what)
    {
        using var stage = Split();
        var add = stage.Find<Button>("AddButton");
        add.Focus();

        Trigger(stage, what);

        Assert.Same(add, stage.Focused);
    }

    [AvaloniaTheory]
    [MemberData(nameof(Triggers))]
    public void Nothing_a_server_does_takes_the_focus_from_an_open_menu(string what)
    {
        using var stage = Split();
        stage.Click(stage.Find<Button>("SplitButton"));
        var item = stage.Menu!.Items.OfType<MenuItem>().First();
        item.Focus();
        Assert.True(item.IsFocused);
        Assert.False(stage.TerminalFocused);

        Trigger(stage, what);

        Assert.True(stage.Menu.IsOpen, what);
        Assert.True(item.IsFocused, what);
    }

    // Ein Knopf, der von selbst verschwindet, während der Fokus auf ihm liegt: Läge er danach nirgends, nähme ihn die nächste
    // Anordnung. Verlangt wird er dafür auch nicht – „Erneut verbinden“ verschwindet auch, wenn es von selbst geschieht.
    [AvaloniaTheory]
    [MemberData(nameof(Triggers))]
    public void Nothing_a_server_does_takes_the_focus_from_reconnect(string what)
    {
        using var stage = Split();
        stage.Shell.Sessions[1].Disconnect();
        stage.Run();
        var button = stage.Find<Button>("ReconnectButton");
        Assert.True(button.Focus());

        Trigger(stage, what);
        Arrange(stage);

        Assert.False(stage.TerminalFocused, what);
        Assert.NotNull(stage.Focused);
    }

    [AvaloniaTheory]
    [InlineData("reconnect")]
    [InlineData("active")]
    [InlineData("closes")]
    public void When_reconnect_disappears_the_active_tab_has_the_focus(string why)
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Connect(stage.Shell.Sessions[0]);
        stage.Connect(stage.Shell.Sessions[2]).Disconnect();
        stage.Run();
        var session = stage.Shell.Sessions[2];
        Assert.True(stage.Find<Button>("ReconnectButton").Focus());

        switch (why)
        {
            case "reconnect":
                session.Reconnect();
                break;
            case "active":
                stage.Shell.ActiveSession = stage.Shell.Sessions[0];
                break;
            default:
                stage.Shell.CloseSession(session);
                break;
        }

        // Sofort, nicht erst danach.
        Assert.Same(stage.Strip.TabOf(stage.Shell.ActiveSession), stage.Focused);
        Arrange(stage);
        Assert.Same(stage.Strip.TabOf(stage.Shell.ActiveSession), stage.Focused);
        Assert.False(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void When_the_list_of_all_tabs_is_not_needed_any_more_the_active_tab_has_the_focus()
    {
        using var stage = new WindowStage(tabs: 20);
        var all = stage.Find<Button>("AllButton");
        Assert.True(all.Focus());

        foreach (var session in stage.Shell.Sessions.Skip(2).ToList())
        {
            stage.Shell.CloseSession(session);
            Assert.False(stage.TerminalFocused);
        }

        stage.Run();
        Assert.False(stage.Shows("Overflow"));
        Assert.Same(stage.Strip.TabOf(stage.Shell.ActiveSession), stage.Focused);

        Arrange(stage);
        Assert.False(stage.TerminalFocused);
        Assert.Same(stage.Strip.TabOf(stage.Shell.ActiveSession), stage.Focused);
    }

    // Die Antwort der Seite auf das, was vorhin getippt wurde, ersetzt die Liste, in der der Fokus schon steht.
    [AvaloniaFact]
    public void When_the_hits_are_replaced_the_focus_stays_in_the_search()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shortcut("terminal.find");
        stage.Type("x");
        stage.Find<ToggleButton>("ListButton").IsChecked = true;
        Report(stage, "one x", "two x");
        stage.Field.Focus();
        stage.Key(Key.Down);
        Assert.False(stage.Field.IsFocused);

        Report(stage);
        Assert.True(stage.Field.IsFocused);
        Arrange(stage);

        Assert.True(stage.Field.IsFocused);
    }

    // Ein Menü gibt den Fokus zurück, woher es ihn hatte – und das kann unterdessen fort sein.
    [AvaloniaTheory]
    [InlineData("tab")]
    [InlineData("all")]
    public void A_menu_whose_place_is_gone_gives_the_focus_to_the_active_tab(string place)
    {
        using var stage = new WindowStage(tabs: 20);
        Control at = place == "tab" ? stage.Tab(19) : stage.Find<Button>("AllButton");
        at.Focus();
        if (place == "tab")
        {
            at.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = at });
        }
        else
        {
            stage.Click(at);
        }

        stage.Run();
        stage.Menu!.Items.OfType<MenuItem>().First().Focus();
        foreach (var session in stage.Shell.Sessions.Skip(2).ToList())
        {
            stage.Shell.CloseSession(session);
        }

        stage.Run();
        Assert.False(stage.TerminalFocused);
        stage.Menu.Hide();
        stage.Run();
        Arrange(stage);

        Assert.False(stage.TerminalFocused);
        Assert.Same(stage.Strip.TabOf(stage.Shell.ActiveSession), stage.Focused);
    }

    // Strg+F6 aus dem Terminal führt hinaus, und das soll es; eine abgestürzte Seite zeigt ihren Knopf (TerminalHostTests).
    public static TheoryData<string> TriggersInside => new(Triggers.Select(row => row.Data).Except(["shortcut", "reload"]));

    // Und wer im Terminal ist, bleibt dort.
    [AvaloniaTheory]
    [MemberData(nameof(TriggersInside))]
    public void Whoever_is_in_the_terminal_stays_there(string what)
    {
        using var stage = Split();
        Assert.True(stage.TerminalFocused);

        Trigger(stage, what);

        Assert.True(stage.TerminalFocused, what);
    }

    // Beliebige Folgen von allem, was ein Server kann, während der Benutzer in das Feld tippt: Kein Zeichen geht verloren.
    [AvaloniaFact]
    public void Whatever_a_server_does_every_key_stays_in_the_field()
    {
        string[] triggers = [.. Triggers.Select(row => row.Data).Except(["tab closes", "exit", "reload"])];
        var random = new Random(88);
        for (var run = 0; run < 5; run++)
        {
            using var stage = Split();
            stage.Shortcut("terminal.find");
            var typed = new StringBuilder();
            for (var step = 0; step < 60; step++)
            {
                Trigger(stage, triggers[random.Next(triggers.Length)]);
                var key = (char)('a' + random.Next(26));
                stage.Type(key.ToString());
                typed.Append(key);
                Assert.True(stage.Field.IsFocused);
            }

            Assert.Equal(typed.ToString(), stage.Field.Text);
        }
    }

    // Auf der Startseite holt ein Server seinen Tab nach vorn (ein Fenster von tmux): Das Terminal erscheint, der Fokus bleibt.
    [AvaloniaFact]
    public void A_terminal_that_appears_takes_the_focus_from_nobody()
    {
        using var stage = new WindowStage();
        stage.Shell.ShowHome();
        var add = stage.Find<Button>("AddButton");
        add.Focus();

        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        stage.Run();

        Assert.True(stage.Shows("TerminalCard"));
        Assert.Same(add, stage.Focused);
    }

    // Endet die letzte Sitzung, verschwindet die Suche mit dem Terminal. Danach kommt von selbst nichts, was den Fokus nähme.
    [AvaloniaFact]
    public void When_the_last_session_ends_under_the_search_the_keys_go_nowhere()
    {
        using var stage = new WindowStage();
        stage.Shortcut("terminal.find");
        stage.Shell.CloseSession(stage.Shell.Sessions[0]);
        stage.Run();

        Assert.True(stage.Shows("Home"));
        Assert.False(stage.TerminalFocused);
    }

    // --- Wohin der Fokus nach dem Schließen geht ---

    [AvaloniaFact]
    public void Closing_a_pane_leaves_the_focus_in_the_split()
    {
        using var stage = Split();
        stage.Shell.SplitWith(stage.Open(), sideBySide: true);
        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        stage.Shortcut("terminal.splitDown");
        stage.Run();
        var panes = stage.Shell.Layout.Panes.Count;
        Assert.True(panes >= 3);

        stage.Shortcut("session.close");
        stage.Run();
        Assert.Equal(panes - 1, stage.Shell.Layout.Panes.Count);
        Assert.True(stage.TerminalFocused);

        // Und wenn ein Server ihn schließt.
        stage.Shell.CloseSession(stage.Shell.ActiveSession!);
        stage.Run();
        Assert.Equal(panes - 2, stage.Shell.Layout.Panes.Count);
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void After_a_menu_the_focus_is_where_it_was()
    {
        using var stage = Split();
        stage.Click(stage.Find<Button>("SplitButton"));
        stage.Menu!.Items.OfType<MenuItem>().First().Focus();
        Assert.False(stage.TerminalFocused);

        stage.Menu.Hide();
        stage.Run();
        Assert.True(stage.TerminalFocused);

        stage.Shortcut("terminal.find");
        stage.Click(stage.Find<Button>("LookButton"));
        stage.Menu.Items.OfType<MenuItem>().First().Focus();
        stage.Menu.Hide();
        stage.Run();
        Assert.True(stage.Field.IsFocused);
    }

    // Das Menü ging auf, als eine Sitzung vorn war. Beendet sie der Server, gehört, was noch getippt wird, keiner anderen.
    [AvaloniaTheory]
    [InlineData("AddButton")]
    [InlineData("AllButton")]
    [InlineData("SplitButton")]
    public void A_menu_of_the_title_bar_gives_no_other_terminal_the_focus(string name)
    {
        using var stage = new WindowStage(tabs: 30);
        stage.Shell.FocusTerminal();
        Assert.True(stage.TerminalFocused);
        stage.Click(stage.Find<Button>(name));
        stage.Menu!.Items.OfType<MenuItem>().First(item => item.IsEnabled).Focus();
        stage.Shell.CloseSession(stage.Shell.ActiveSession!);
        stage.Run();
        stage.Menu.Hide();
        stage.Run();
        Assert.False(stage.TerminalFocused);
    }

    // Das, wofür das Menü aufging, ist fort. Wer unterdessen in einem Feld steht oder einen Dialog vor sich hat, bleibt dort.
    [AvaloniaTheory]
    [InlineData("", 1)]
    [InlineData("field", 0)]
    [InlineData("held", 0)]
    public void A_menu_whose_subject_is_gone_gives_the_focus_to_the_tabs_unless_the_user_is_elsewhere(string where, int expected)
    {
        using var stage = Split();
        stage.Shortcut("terminal.find");
        var tabs = 0;
        var menu = new MenuFlyout { Items = { new MenuItem { Header = "entry" } } };
        NexusSSH.Linux.Views.CommandMenus.Show(menu, stage.Find<Button>("AddButton"), () => tabs++, isOver: () => true);
        stage.Run();
        using var held = where == "held" ? WindowLock.Hold(stage.Window) : null;
        if (where == "field")
        {
            stage.Field.Focus();
        }
        else
        {
            stage.Find<Button>("AddButton").Focus();
        }

        menu.Hide();
        Assert.Equal(expected, tabs);
    }

    [AvaloniaFact]
    public void A_dialog_gives_the_focus_back_to_whoever_had_it()
    {
        using var stage = Split();
        Ask();
        Assert.True(stage.TerminalFocused);

        stage.Shortcut("terminal.find");
        Ask();
        Assert.True(stage.Field.IsFocused);

        void Ask()
        {
            var dialog = new MessageDialog("title", "text", "yes");
            _ = dialog.ShowDialog<bool>(stage.Window);
            stage.Run();
            Assert.False(stage.TerminalFocused);
            dialog.Close(false);
            stage.Run();
            stage.Window.Activate();
            stage.Run();
        }
    }

    [AvaloniaFact]
    public void A_click_on_the_empty_bar_takes_the_focus_from_nobody()
    {
        using var stage = Split();
        var bar = new Avalonia.Point(600, 24);
        stage.Press(bar);
        stage.Release(bar);
        Assert.True(stage.TerminalFocused);

        stage.Shortcut("terminal.find");
        stage.Press(bar);
        stage.Release(bar);
        Assert.True(stage.Field.IsFocused);
    }

    [AvaloniaFact]
    public void A_field_in_the_title_bar_takes_the_focus_when_it_is_clicked()
    {
        using var stage = Split();
        var field = new TextBox { Width = 200 };
        stage.Window.FindControl<TitleBar>("TitleBar")!.Actions = field;
        stage.Run();

        stage.Click(field);
        Assert.True(field.IsFocused);

        // Und auch daraus holt ihn niemand.
        Trigger(stage, "layout");
        Trigger(stage, "focus");
        Assert.True(field.IsFocused);
    }

    // --- Strg+F6 ---

    [AvaloniaFact]
    public void The_zones_follow_each_other()
    {
        using var stage = new WindowStage();
        stage.Shortcut("view.nextPane");
        Assert.Same(stage.Tab(0), stage.Focused);
        stage.Key(Key.F6, RawInputModifiers.Control);
        Assert.True(stage.TerminalFocused);

        stage.Shell.Search.Open();
        stage.Key(Key.F6);
        Assert.True(stage.TerminalFocused);
        stage.Shortcut("view.nextPane");
        Assert.Same(stage.Tab(0), stage.Focused);
        stage.Key(Key.F6, RawInputModifiers.Control);
        Assert.True(stage.Field.IsFocused);
        stage.Key(Key.F6, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.Same(stage.Tab(0), stage.Focused);
        stage.Key(Key.F6, RawInputModifiers.Shift);
        Assert.True(stage.TerminalFocused);
        stage.Shortcut("view.previousPane");
        Assert.True(stage.Field.IsFocused);
    }

    [AvaloniaFact]
    public void On_the_start_page_f6_goes_between_the_title_bar_and_the_servers()
    {
        using var stage = new WindowStage();
        stage.Shell.ShowHome();
        stage.Key(Key.F6);
        Assert.Same(stage.Tab(0), stage.Focused);
        stage.Key(Key.F6, RawInputModifiers.Control);
        Assert.Equal("Tile", (stage.Focused as Control)?.Name);
        stage.Key(Key.F6);
        Assert.Same(stage.Tab(0), stage.Focused);
        Assert.False(stage.TerminalFocused);
    }

    // --- Verbindung zu Ende ---

    [AvaloniaFact]
    public void A_closed_connection_is_said_and_can_be_opened_again()
    {
        using var stage = new WindowStage(tabs: 2);
        var session = stage.Connect(stage.Shell.Sessions[1]);
        Assert.False(stage.Shows("ClosedBar"));

        session.Disconnect();
        stage.Run();
        Assert.True(stage.Shows("ClosedBar"));
        Assert.Equal(session.StatusText, stage.Find<TextBlock>("ClosedText").Text);
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(stage.Find<TextBlock>("ClosedText")));
        var button = stage.Find<Button>("ReconnectButton");
        Assert.Equal($"Reconnect: {session.StatusText}", WindowStage.Peer(button).GetName());
        Assert.True(stage.TerminalFocused);

        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        Assert.False(stage.Shows("ClosedBar"));
        stage.Shell.ActiveSession = session;
        Assert.True(stage.Shows("ClosedBar"));

        button.Focus();
        stage.Key(Key.Enter);
        Assert.False(session.IsClosed);
        Assert.False(stage.Shows("ClosedBar"));
        Assert.True(stage.TerminalFocused);
    }

    // --- Farbschema und Schriftgröße ---

    [AvaloniaFact]
    public void The_menu_of_schemes_shows_and_switches_them()
    {
        using var stage = new WindowStage();
        stage.View.Take();
        stage.Click(stage.Find<Button>("LookButton"));
        var menu = stage.Menu!;
        var names = WindowStage.Names(menu);
        var themes = stage.Shell.Themes.Select(theme => theme.Name).ToList();
        Assert.Equal(themes, names.Take(themes.Count));
        Assert.Equal("-", names[themes.Count]);
        Assert.Equal(themes.IndexOf(stage.Shell.TerminalTheme.Name), menu.Items.OfType<MenuItem>().ToList().FindIndex(item => item.IsChecked));

        var other = stage.Shell.Themes.First(theme => theme.Background != stage.Shell.TerminalTheme.Background);
        menu.Items.OfType<MenuItem>().Single(item => AutomationProperties.GetName(item) == other.Name).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide();
        stage.Run();

        Assert.Equal(other, stage.Shell.TerminalTheme);
        Assert.Equal(other.Id, stage.Test.Settings.TerminalTheme);
        var options = stage.Posted("options")[^1].ToString();
        Assert.Contains(other.Background, options, StringComparison.Ordinal);
        Assert.Contains(other.Cursor, options, StringComparison.Ordinal);
        Assert.Contains(other.Selection, options, StringComparison.Ordinal);
        Assert.Equal(Color.Parse(other.Background), ((ISolidColorBrush)stage.Find<Border>("TerminalCard").Background!).Color);
        Assert.Empty(stage.Posted("open"));
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void Bigger_smaller_and_back()
    {
        using var stage = new WindowStage();
        var size = stage.Shell.TerminalFontSize;
        stage.Shortcut("terminal.zoomIn");
        Assert.Equal(size + 1, stage.Shell.TerminalFontSize);
        Assert.Contains($"\"fontSize\":{size + 1}", stage.Posted("options")[^1].GetRawText(), StringComparison.Ordinal);

        stage.Find<Button>("AddButton").Focus();
        stage.Key(Key.OemMinus, RawInputModifiers.Control);
        stage.Key(Key.Subtract, RawInputModifiers.Control);
        Assert.Equal(size - 1, stage.Shell.TerminalFontSize);
        stage.Key(Key.D0, RawInputModifiers.Control);
        Assert.Equal(TerminalThemes.DefaultFontSize, stage.Shell.TerminalFontSize);
        Assert.Empty(stage.Posted("open"));
    }

    // Ein Profil mit eigenem Schema behält es; die Karte hat die Farbe des Tabs, der zu sehen ist.
    [AvaloniaFact]
    public void A_profile_with_its_own_scheme_keeps_it()
    {
        var settings = new AppSettings();
        using var stage = new WindowStage(tabs: 1, settings);
        var own = stage.Shell.Themes.First(theme => theme.Background != stage.Shell.TerminalTheme.Background);
        var profile = stage.Shell.SaveProfile(stage.Shell.Sessions[0].Profile with { Id = string.Empty, Name = "own", ThemeId = own.Id })!;
        stage.View.Take();

        stage.Shell.OpenSession(profile);
        stage.Run();

        Assert.Contains(own.Background, stage.Posted("open")[^1].GetRawText(), StringComparison.Ordinal);
        Assert.Equal(Color.Parse(own.Background), Card());
        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        Assert.Equal(Color.Parse(stage.Shell.TerminalTheme.Background), Card());

        // Ein neues allgemeines ändert am eigenen nichts.
        stage.Shell.TerminalTheme = stage.Shell.Themes.First(theme => theme.Background != own.Background && theme.Id != stage.Shell.TerminalTheme.Id);
        stage.Shell.ActiveSession = stage.Shell.Sessions[1];
        Assert.Equal(Color.Parse(own.Background), Card());

        Color Card() => ((ISolidColorBrush)stage.Find<Border>("TerminalCard").Background!).Color;
    }

    // --- Teilen-Menü ---

    [AvaloniaFact]
    public void The_split_menu_greys_out_what_does_not_go_and_shows_its_switch()
    {
        using var stage = new WindowStage();
        var menu = Open();
        Assert.Equal(["Split terminal: side by side, Ctrl+Shift+E", "Split terminal: stacked, Ctrl+Shift+O", L.Get("ToggleDualFiles")], Enabled(menu));
        menu.Items.OfType<MenuItem>().First().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide();
        stage.Run();
        Assert.Equal(2, stage.Shell.Layout.Panes.Count);
        Assert.True(stage.TerminalFocused);

        stage.Shell.RunCommand("terminal.broadcast");
        menu = Open();
        var broadcast = menu.Items.OfType<MenuItem>().Single(item => item.ToggleType == MenuItemToggleType.CheckBox && AutomationProperties.GetName(item)!.StartsWith(L.Get("CmdBroadcast"), StringComparison.Ordinal));
        Assert.True(broadcast.IsChecked);

        MenuFlyout Open()
        {
            stage.Click(stage.Find<Button>("SplitButton"));
            return stage.Menu!;
        }

        static IEnumerable<string?> Enabled(MenuFlyout menu) => menu.Items.OfType<MenuItem>().Where(item => item.IsEnabled).Select(AutomationProperties.GetName);
    }
}
