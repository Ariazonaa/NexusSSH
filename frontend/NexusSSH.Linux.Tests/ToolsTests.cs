using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Hilfe und Werkzeuge über den Beispieldaten, ohne Bildschirm: die Hilfe samt Tastenkürzeln, der Farbschema-Editor, das Diagnosepaket,
/// der Hinweis auf ein Update, das Anhängen an tmux/screen und „nur das Terminal“.
/// </summary>
public sealed class ToolsTests
{
    private static T In<T>(Control inside, string name) where T : Control
        => inside.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static void Press(WindowStage stage, Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
    }

    private static T Dialog<T>(WindowStage stage) where T : AppDialog
    {
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is T));
        return (T)stage.Test.Dialogs.Current!;
    }

    private static bool Until(WindowStage stage, Func<bool> done)
    {
        for (var tries = 0; tries < 500 && !done(); tries++)
        {
            stage.Run();
            Thread.Sleep(10);
        }

        return done();
    }

    private static bool FocusIn(WindowStage stage, Control area) => stage.Focused is Visual focused && (ReferenceEquals(focused, area) || area.IsVisualAncestorOf(focused));

    // --- Hilfe ---

    [AvaloniaFact]
    public void The_help_covers_the_panes_lists_moves_and_shortcuts_and_esc_returns_to_the_terminal()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Connect(stage.Shell.Sessions[0]);
        Assert.True(stage.Shell.RunCommand("view.help"));
        stage.Run();

        // Was darunter liegt, ist ausgeblendet; der Fokus steht in den Handgriffen, F6 kennt nur die Reiter und die Seite.
        Assert.True(stage.Shows("HelpPage"));
        Assert.False(stage.Shows("SftpPane"));
        var topics = stage.Find<ListBox>("TopicList", "HelpPage");
        var shortcuts = stage.Find<ListBox>("ShortcutList", "HelpPage");
        Assert.Equal(HelpContent.Topics(stage.Shell.Commands).Count, topics.ItemCount);
        Assert.Equal(HelpContent.Shortcuts(stage.Shell.Commands).Count, shortcuts.ItemCount);
        Assert.True(FocusIn(stage, topics));
        Assert.Equal(["Tabs", "Page"], stage.Window.PaneNames);

        // Eine Sprachausgabe liest die ganze Zeile; „Was ist neu“ steht mit da.
        Assert.Equal(HelpContent.Topics(stage.Shell.Commands)[0].ToString(), AutomationProperties.GetName(topics.ContainerFromIndex(0)!));
        Assert.True(stage.Shows("NewsList"));
        Assert.Equal(HelpContent.WhatsNew().Count, stage.Find<ListBox>("NewsList", "HelpPage").ItemCount);

        stage.Key(Key.Escape);
        Assert.False(stage.Shell.IsHelpOpen);
        Assert.False(stage.Shows("HelpPage"));
        Assert.True(stage.Shows("SftpPane"));
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void The_shortcuts_key_opens_the_help_at_the_shortcuts_and_a_row_is_copied_as_it_reads()
    {
        using var stage = new WindowStage(tabs: 0);
        var chord = stage.Shell.Commands.Single(command => command.Id == "view.shortcuts").Shortcut!;
        stage.Key(Key.F1, chord.Shift ? RawInputModifiers.Control | RawInputModifiers.Shift : RawInputModifiers.Control);

        Assert.True(stage.Shell.IsHelpOpen);
        var list = stage.Find<ListBox>("ShortcutList", "HelpPage");
        Assert.True(FocusIn(stage, list));

        string? copied = null;
        stage.Window.Pages.Help.SetClipboard = text =>
        {
            copied = text;
            return Task.FromResult(true);
        };
        stage.Key(Key.C, RawInputModifiers.Control);
        Assert.Equal(list.Items[0]!.ToString(), copied);
    }

    [AvaloniaFact]
    public void The_shortcuts_are_saved_as_a_page_for_printing()
    {
        using var stage = new WindowStage(tabs: 0);
        var path = Path.Combine(stage.Test.Folder.Path, "keys.html");
        string? suggested = null;
        stage.Window.Pages.Help.PickSave = name =>
        {
            suggested = name;
            return Task.FromResult<string?>(path);
        };
        stage.Shell.IsHelpOpen = true;
        stage.Run();

        Press(stage, stage.Find<Button>("SaveShortcutsButton", "HelpPage"));
        Assert.True(Until(stage, () => File.Exists(path) && stage.Shell.Output.Any(entry => entry.Text.Contains(path, StringComparison.Ordinal))));
        Assert.Contains("<table>", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Equal("NexusSSH-" + L.Get("HelpShortcutsFile"), suggested);
    }

    [AvaloniaFact]
    public void The_help_copies_the_line_for_bash_and_says_so_only_when_it_worked()
    {
        using var stage = new WindowStage(tabs: 1);
        var works = false;
        string? copied = null;
        stage.Window.Pages.Help.SetClipboard = text =>
        {
            copied = text;
            return Task.FromResult(works);
        };
        stage.Shell.IsHelpOpen = true;
        stage.Run();

        // Genau ein Handgriff hat eine Zeile zum Kopieren.
        var button = Assert.Single(stage.Window.Pages.Help.GetVisualDescendants().OfType<Button>(), button => button is { Name: "CopyLineButton", IsVisible: true });
        Press(stage, button);
        Assert.Equal(HelpContent.FollowLines, copied);
        Assert.Equal(L.Get("HelpCopyLine"), button.Content);

        works = true;
        Press(stage, button);
        Assert.Equal(L.Get("HelpLineCopied"), button.Content);
    }

    // Die Hilfe liegt wie die Einstellungen über einer offenen Datei; geht sie zu, steht man wieder im Betrachter.
    [AvaloniaFact]
    public async Task The_help_lies_over_the_viewer_and_closing_it_returns_there()
    {
        using var stage = new WindowStage(tabs: 1);
        var session = stage.Connect(stage.Shell.Sessions[0]);
        await session.Files.NavigateToAsync(session.Profile.User == "root" ? "/root" : $"/home/{session.Profile.User}");
        stage.Run();
        stage.Shell.OpenViewer(session, session.Files.Entries.First(entry => entry is { IsDirectory: false, IsSpecial: false }));
        Assert.True(Until(stage, () => stage.Shows("ViewerPage")));

        stage.Shell.IsHelpOpen = true;
        stage.Run();
        Assert.True(stage.Shows("HelpPage"));
        Assert.False(stage.Shows("ViewerPage"));

        stage.Key(Key.Escape);
        Assert.True(stage.Shows("ViewerPage"));
        Assert.True(FocusIn(stage, stage.Find<Control>("ViewerPage")));
    }

    // --- Einstellungen ---

    [AvaloniaFact]
    public void The_settings_check_for_updates_and_lead_to_the_help_and_the_diagnostics()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        Assert.Contains(stage.Window.Settings.Marks, mark => mark.Key == "CheckForUpdates");

        Press(stage, stage.Find<Button>("HelpButton", "Settings"));
        Assert.False(stage.Shell.IsSettingsOpen);
        Assert.True(stage.Shows("HelpPage"));
        Assert.True(FocusIn(stage, stage.Find<Control>("HelpPage")));
    }

    // --- Farbschema-Editor ---

    [AvaloniaFact]
    public void A_new_theme_needs_a_name_takes_colours_as_hex_and_is_saved_and_chosen()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        var before = stage.Shell.TerminalTheme;
        Press(stage, stage.Find<Button>("NewThemeButton", "Settings"));

        var dialog = Dialog<FormDialog>(stage);
        var name = In<TextBox>(dialog, "ThemeNameBox");
        var save = In<Button>(dialog, "FirstButton");
        Assert.True(name.IsFocused);
        name.Text = string.Empty;
        stage.Run();
        Assert.False(save.IsEnabled);
        name.Text = "Mine";
        stage.Run();
        Assert.True(save.IsEnabled);

        // Das erste Feld (Hintergrund) ist gewählt; was keine Farbe der Form #rrggbb ist, ändert nichts.
        var hex = In<TextBox>(dialog, "ThemeHexBox");
        var error = In<TextBlock>(dialog, "ThemeHexError");
        Assert.False(error.IsVisible);
        hex.Text = "#10203";
        stage.Run();
        Assert.True(error.IsVisible);
        hex.Text = "#102030";
        stage.Run();
        Assert.False(error.IsVisible);

        // Das Feld heißt nach Farbe und neuem Wert.
        Assert.Contains(dialog.GetVisualDescendants().OfType<Button>(), button => AutomationProperties.GetName(button) == $"{L.Get("ThemeBackground")}, #102030");

        // Ein anderes Feld gewählt: Das Textfeld zeigt seine Farbe und heißt wie es.
        var red = dialog.GetVisualDescendants().OfType<Button>().First(button => AutomationProperties.GetName(button)?.StartsWith(L.Get("ThemeRed") + ",", StringComparison.Ordinal) == true);
        Press(stage, red);
        Assert.Equal(before.Ansi[1], hex.Text);
        Assert.Equal(L.Get("ThemeRed"), AutomationProperties.GetName(hex));

        Press(stage, save);
        Assert.Equal("Mine", stage.Shell.TerminalTheme.Name);
        Assert.Equal("#102030", stage.Shell.TerminalTheme.Background);
        Assert.Contains("Mine", stage.Find<TextBlock>("ThemeHint", "Settings").Text, StringComparison.Ordinal);
        Assert.True(stage.Find<Button>("EditThemeButton", "Settings").IsEnabled);
    }

    // --- Diagnosepaket ---

    [AvaloniaFact]
    public void The_diagnostics_package_goes_where_the_user_chose()
    {
        using var stage = new WindowStage(tabs: 0);
        var path = Path.Combine(stage.Test.Folder.Path, "chosen.zip");
        string? suggested = null;
        stage.Window.PickSave = (_, name, extension) =>
        {
            suggested = name + extension;
            return Task.FromResult<string?>(path);
        };

        Assert.True(stage.Shell.RunCommand("app.diagnostics"));
        Assert.True(Until(stage, () => File.Exists(path)));
        Assert.True(new FileInfo(path).Length > 0);
        Assert.EndsWith(".zip", suggested, StringComparison.Ordinal);
    }

    // --- Update ---

    [AvaloniaFact]
    public void A_newer_version_shows_a_hint_that_leads_to_its_page_and_terminal_only_hides_it()
    {
        using var stage = new WindowStage(tabs: 1, updates: new FoundUpdate());
        stage.Connect(stage.Shell.Sessions[0]);
        Uri? opened = null;
        stage.Window.OpenLink = link => opened = link;
        Assert.False(stage.Shows("UpdateBar"));

        Assert.True(stage.Shell.RunCommand("app.checkUpdates"));
        Assert.True(Until(stage, () => stage.Shows("UpdateBar")));
        Assert.Equal(stage.Shell.UpdateMessage, stage.Find<TextBlock>("UpdateText").Text);
        Assert.Equal($"{L.Get("Close")}: {stage.Shell.UpdateMessage}", AutomationProperties.GetName(stage.Find<Button>("UpdateCloseButton")));

        stage.Shell.IsTerminalOnly = true;
        stage.Run();
        Assert.False(stage.Shows("UpdateBar"));
        stage.Shell.IsTerminalOnly = false;
        stage.Run();

        // Die Tastatur erreicht ihn mit F6: ein eigener Bereich nach den Reitern.
        Assert.Equal(new[] { "Tabs", "Update" }, stage.Window.PaneNames.Take(2));
        stage.Tab(0).Focus();
        stage.Shell.RunCommand("view.nextPane");
        stage.Run();
        Assert.True(stage.Find<Button>("UpdateOpenButton").IsFocused);

        Press(stage, stage.Find<Button>("UpdateOpenButton"));
        Assert.Equal(FoundUpdate.Page, opened?.ToString());
        Assert.False(stage.Shell.HasUpdate);
        Assert.False(stage.Shows("UpdateBar"));

        // Wer darin stand, steht danach bei den Reitern, nicht nirgends.
        Assert.True(FocusIn(stage, stage.Find<Control>("TitleBar")));
    }

    // --- tmux und screen ---

    [AvaloniaFact]
    public void Attaching_to_tmux_types_the_line_and_remembers_the_step_for_the_server()
    {
        using var stage = new WindowStage(tabs: 1);
        var session = stage.Connect(stage.Shell.Sessions[0]);
        Assert.True(stage.Shell.RunCommand("session.attachMux"));

        var dialog = Dialog<FormDialog>(stage);
        var list = In<ListBox>(dialog, "MuxList");
        Assert.Equal(3, list.ItemCount);
        Assert.True(Until(stage, () => list.IsKeyboardFocusWithin));
        In<ComboBox>(dialog, "MuxStepBox").SelectedIndex = (int)MuxStep.Attach;
        stage.Run();
        Press(stage, In<Button>(dialog, "FirstButton"));

        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is null));
        Assert.Equal("attach:tmux:deploy", stage.Shell.Settings.MuxSteps[session.Profile.Id]);
        Assert.Contains(stage.Shell.Output, entry => entry.Text.Contains("“deploy”", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void Not_attaching_but_attaching_by_itself_keeps_offering()
    {
        using var stage = new WindowStage(tabs: 1);
        var session = stage.Connect(stage.Shell.Sessions[0]);
        Assert.True(stage.Shell.RunCommand("session.attachMux"));

        var dialog = Dialog<FormDialog>(stage);
        In<ComboBox>(dialog, "MuxStepBox").SelectedIndex = (int)MuxStep.Attach;
        stage.Run();
        Press(stage, In<Button>(dialog, "SecondButton"));

        Assert.Equal(MuxSteps.Offer, stage.Shell.Settings.MuxSteps[session.Profile.Id]);
        Assert.DoesNotContain(stage.Shell.Output, entry => entry.Text.Contains("“deploy”", StringComparison.Ordinal));
    }

    // --- Nur das Terminal ---

    [AvaloniaFact]
    public void Terminal_only_leaves_nothing_but_the_terminal_fills_the_screen_and_the_palette_ends_it()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Connect(stage.Shell.Sessions[0]);
        stage.Shell.IsBottomPanelVisible = true;
        stage.Run();

        stage.Key(Key.F11);
        Assert.True(stage.Shell.IsTerminalOnly);
        foreach (var name in (string[])["TitleBar", "StatusSlot", "SftpPane", "BottomPane"])
        {
            Assert.False(stage.Shows(name), name);
        }

        Assert.Equal(WindowState.FullScreen, stage.Window.WindowState);
        Assert.Equal(default(Thickness), stage.Find<Border>("CardFrame").Margin);
        Assert.Equal(["Terminal"], stage.Window.PaneNames);

        // Die Palette steht in der Titelleiste: Sie beendet den Modus, bevor sie aufgeht.
        Assert.True(stage.Shell.RunCommand("view.palette"));
        stage.Run();
        Assert.False(stage.Shell.IsTerminalOnly);
        Assert.True(stage.Shows("TitleBar"));
        Assert.True(stage.Shows("StatusSlot"));
        Assert.True(stage.Shows("BottomPane"));
        Assert.Equal(WindowState.Normal, stage.Window.WindowState);
        Assert.True(stage.Window.Palette.IsKeyboardFocusWithin);
    }

    // Eine Seite über den Bereichen beendet den Modus von selbst – sonst stünde man ohne Titelleiste vor ihr.
    [AvaloniaFact]
    public void A_page_over_the_panes_ends_terminal_only()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Connect(stage.Shell.Sessions[0]);
        stage.Key(Key.F11);
        Assert.Equal(WindowState.FullScreen, stage.Window.WindowState);

        stage.Shell.IsHelpOpen = true;
        stage.Run();
        Assert.False(stage.Shell.IsTerminalOnly);
        Assert.True(stage.Shows("TitleBar"));
        Assert.Equal(WindowState.Normal, stage.Window.WindowState);
    }

    // Beendet der Fenstermanager den Vollbildmodus (seine Taste, ein anderer Arbeitsbereich), endet auch der Modus – sonst stünde ein
    // gewöhnliches Fenster ohne Titelleiste da.
    [AvaloniaFact]
    public void When_the_window_manager_ends_full_screen_terminal_only_ends_too()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Connect(stage.Shell.Sessions[0]);
        stage.Key(Key.F11);
        Assert.True(stage.Shell.IsTerminalOnly);

        stage.Window.WindowState = WindowState.Normal;
        stage.Run();
        Assert.False(stage.Shell.IsTerminalOnly);
        Assert.True(stage.Shows("TitleBar"));
        Assert.True(stage.Shows("StatusSlot"));
    }
}

/// <summary>Eine Quelle, die immer eine neuere Version kennt.</summary>
internal sealed class FoundUpdate : IUpdateService
{
    public const string Page = "https://github.com/Ariazonaa/NexusSSH/releases/tag/v99.0.0";

    public Task<UpdateInfo?> CheckAsync(Version current, CancellationToken cancellationToken = default)
        => Task.FromResult<UpdateInfo?>(new UpdateInfo("99.0.0", "NexusSSH v99.0.0", Page));
}
