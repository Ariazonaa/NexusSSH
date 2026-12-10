using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core.Exchange;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Views;

namespace NexusSSH.Linux.Tests;

/// <summary>Einstellungen, Befehlspalette, Zeile unten und Import/Export im Hauptfenster.</summary>
public sealed class SettingsPaletteTests
{
    private static T Dialog<T>(WindowStage stage) where T : AppDialog
    {
        stage.Run();
        return Assert.IsType<T>(stage.Test.Dialogs.Current);
    }

    private static T In<T>(Control inside, string name) where T : Control
        => inside.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static void Press(WindowStage stage, Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
    }

    // Im Popup der Palette: nicht im Baum des Fensters, nur unter seinem Popup.
    private static T Logical<T>(Control inside, string name) where T : Control
        => inside.GetLogicalDescendantsOf<T>().First(control => control.Name == name);

    private static string? FocusedName(WindowStage stage) => (stage.Focused as Control)?.Name;

    // Das Kästchen mit diesem Text auf der Seite der Einstellungen.
    private static CheckBox Box(WindowStage stage, string key)
        => stage.Window.Settings.GetLogicalDescendantsOf<CheckBox>().First(box => box.Content as string == L.Get(key));

    // --- Einstellungen ---

    // Wie unter Windows steht unter dem Schalter des Transfer-Protokolls der Knopf, der es zeigt (seinen Ordner im Dateimanager).
    [AvaloniaFact]
    public void The_transfer_log_setting_has_a_button_that_shows_it()
    {
        using var stage = new WindowStage(tabs: 0);
        var file = Path.Combine(stage.Test.Folder.Path, "logs", "transfers.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "time,server\n");
        stage.Shell.UseTransferLog(file);
        List<string> shown = [];
        stage.Window.OpenFolder = shown.Add;
        stage.Shell.IsSettingsOpen = true;
        stage.Run();

        var button = Logical<Button>(stage.Window.Settings, "ShowTransferLogButton");
        Assert.Equal(L.Get("CmdTransferLog"), button.Content);
        Assert.Equal("set:TransferLog", (button.Parent as Control)?.Tag);
        Press(stage, button);

        Assert.Equal([Path.GetDirectoryName(file)!], shown);
    }

    [AvaloniaFact]
    public void The_settings_cover_the_terminal_take_the_keys_and_give_them_back_on_escape()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Shell.FocusTerminal();
        stage.Run();
        Assert.True(stage.TerminalFocused);

        Assert.True(stage.Shell.RunCommand("view.settings"));
        stage.Run();

        Assert.True(stage.Shows("Settings"));
        Assert.False(stage.Window.Terminal!.IsEffectivelyVisible);
        Assert.False(stage.TerminalFocused);
        Assert.Equal("SearchBox", FocusedName(stage));

        stage.Type("bell");
        Assert.Equal("bell", In<TextBox>(stage.Window.Settings, "SearchBox").Text);

        // Esc leert erst die Suche, dann geht die Seite zu – und wer darin war, tippt im Terminal weiter.
        stage.Key(Key.Escape);
        Assert.True(stage.Shell.IsSettingsOpen);
        Assert.Equal(string.Empty, In<TextBox>(stage.Window.Settings, "SearchBox").Text);
        stage.Key(Key.Escape);
        Assert.False(stage.Shell.IsSettingsOpen);
        Assert.False(stage.Shows("Settings"));
        Assert.True(stage.TerminalFocused);
    }

    // Über der Startseite: Wer die Seite mit Esc schließt, steht wieder auf der Startseite, nicht nirgends.
    [AvaloniaFact]
    public void Closed_over_the_start_page_the_settings_leave_the_keys_on_it()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        Assert.Equal("SearchBox", FocusedName(stage));

        stage.Key(Key.Escape);
        Assert.False(stage.Shell.IsSettingsOpen);
        Assert.True(stage.Shows("Home"));
        var focused = Assert.IsAssignableFrom<Control>(stage.Focused);
        Assert.True(stage.Find<Control>("Home").IsVisualAncestorOf(focused));
    }

    // Ein Server bringt einen anderen Tab nach vorn oder beendet einen: Die Seite bleibt, das Suchfeld behält den Fokus.
    [AvaloniaFact]
    public void What_a_server_does_to_the_tabs_leaves_the_settings_and_their_search_field_alone()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        stage.Type("ab");

        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        stage.Run();
        stage.Shell.CloseSession(stage.Shell.Sessions[1]);
        stage.Run();
        stage.Type("cd");

        Assert.True(stage.Shows("Settings"));
        Assert.False(stage.Window.Terminal!.IsEffectivelyVisible);
        Assert.Equal("SearchBox", FocusedName(stage));
        Assert.Equal("abcd", In<TextBox>(stage.Window.Settings, "SearchBox").Text);
        Assert.False(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void The_search_shows_only_the_matching_rows_of_every_section_and_says_when_nothing_matches()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        var settings = stage.Window.Settings;

        stage.Type(L.Get("SettingAutoReconnect"));

        Assert.True(Box(stage, "SettingAutoReconnect").IsEffectivelyVisible);
        Assert.False(Box(stage, "SettingRememberKeys").IsEffectivelyVisible);
        Assert.False(Box(stage, "RestoreTabs").IsEffectivelyVisible);
        Assert.False(In<TextBlock>(settings, "SearchEmpty").IsVisible);

        // Der Name eines Bereichs passt: alles darin.
        In<TextBox>(settings, "SearchBox").Text = L.Get("SettingsConnections");
        stage.Run();
        Assert.True(Box(stage, "SettingRememberKeys").IsEffectivelyVisible);

        In<TextBox>(settings, "SearchBox").Text = "zzzz qqqq";
        stage.Run();
        Assert.True(In<TextBlock>(settings, "SearchEmpty").IsVisible);

        // Leer: wieder der gewählte Bereich, ganz.
        In<TextBox>(settings, "SearchBox").Text = string.Empty;
        stage.Run();
        Assert.True(Box(stage, "RestoreTabs").IsEffectivelyVisible);
        Assert.False(Box(stage, "SettingAutoReconnect").IsEffectivelyVisible);
        Assert.False(In<TextBlock>(settings, "SearchEmpty").IsVisible);
    }

    [AvaloniaFact]
    public void Every_row_with_a_key_can_go_back_and_shows_its_button_only_when_changed()
    {
        using var stage = new WindowStage(tabs: 0, settings: new AppSettings(), language: AppLanguage.English);
        var marks = stage.Window.Settings.Marks;

        Assert.True(marks.Count > 40);
        Assert.All(marks, mark => Assert.Contains(mark.Key, stage.Shell.ResettableSettings));
        // Wie unter Windows, bis auf die eigene Skalierung: Unter Linux skaliert der Desktop.
        Assert.DoesNotContain(marks, mark => mark.Key is "UiZoom");
        Assert.All(["Compact", "Animations", "McpEnabled", "McpPromptSeconds"], key => Assert.Contains(marks, mark => mark.Key == key));
        Assert.All(marks, mark => Assert.False(mark.Reset.IsVisible, mark.Key));

        // Hell/dunkel: gewählt in der Liste, die Marke erscheint, zurück geht es mit ihr – und die Liste zeigt es.
        var appearance = Logical<ComboBox>(stage.Window.Settings, "AppearanceBox");
        appearance.SelectedIndex = 2;
        stage.Run();
        Assert.Equal(AppearanceChoice.Light, stage.Shell.Settings.Theme);
        var theme = marks.Single(mark => mark.Key == "Theme").Reset;
        Assert.True(theme.IsVisible);
        Assert.StartsWith(L.Get("SettingReset"), AutomationProperties.GetName(theme));
        Press(stage, theme);
        Assert.Equal(AppearanceChoice.Dark, stage.Shell.Settings.Theme);
        Assert.Equal(0, appearance.SelectedIndex);
        Assert.False(theme.IsVisible);

        // Eine Zahl: Was gilt, steht danach im Feld; ein geleertes Feld zeigt wieder den Wert.
        var seconds = Logical<NumericUpDown>(stage.Window.Settings, "KeepAliveSecondsBox");
        seconds.Value = 45;
        stage.Run();
        Assert.Equal(45, stage.Shell.KeepAliveSeconds);
        Assert.True(marks.Single(mark => mark.Key == "KeepAlive").Reset.IsVisible);
        seconds.Value = null;
        stage.Run();
        Assert.Equal(45m, seconds.Value);

        stage.Shell.ActivityTab = !stage.Shell.ActivityTab;
        stage.Run();
        Assert.True(marks.Single(mark => mark.Key == "ActivityTab").Reset.IsVisible);
        Assert.Equal(stage.Shell.ActivityTab, Box(stage, "SettingActivityTab").IsChecked);
    }

    // Worauf in dieser Fassung niemand hört (NotBuilt.Settings), steht nicht da und findet auch die Suche nicht. Zurzeit ist das nichts mehr:
    // Editor und Vergleichsprogramm hört der Dateibrowser, Töne und Hinweise des Desktops das Fenster – sie stehen da, die Töne mit dem
    // Knopf zum Probehören, und die Suche findet sie.
    [AvaloniaFact]
    public void Settings_show_what_linux_listens_to_and_hide_the_rest()
    {
        using var stage = new WindowStage(tabs: 0);
        var settings = stage.Window.Settings;
        var tags = settings.GetLogicalDescendantsOf<Control>().Select(control => control.Tag as string).OfType<string>().ToList();

        Assert.All(NotBuilt.Settings, key => Assert.Contains(key, stage.Shell.ResettableSettings));
        Assert.All(NotBuilt.Settings, key => Assert.DoesNotContain($"set:{key}", tags));
        Assert.DoesNotContain(settings.Marks, mark => NotBuilt.LacksSetting(mark.Key));
        Assert.Contains("set:BellTab", tags);
        var texts = settings.GetLogicalDescendantsOf<TextBlock>().Select(text => text.Text).ToList();
        Assert.Contains(L.Get("SettingSoundsTitle"), texts);
        Assert.Contains("set:Notifications", tags);
        Assert.Contains("set:BellTaskbar", tags);
        Assert.Equal(6, settings.GetLogicalDescendantsOf<Button>().Count(button => button.Classes.Contains("preview")));
        Assert.Contains(L.Get("SettingsEditors"), texts);

        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        stage.Type(L.Get("EditorLabel"));
        Assert.False(Logical<TextBlock>(settings, "SearchEmpty").IsVisible);
    }

    [AvaloniaFact]
    public void A_shortcut_is_changed_by_pressing_it_and_commands_linux_has_not_built_are_not_listed()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        Logical<ListBox>(stage.Window.Settings, "NavList").SelectedIndex = 6;
        stage.Run();
        var list = In<ItemsControl>(stage.Window.Settings, "ShortcutList");
        var rows = list.ItemsSource!.Cast<ShortcutRow>().ToList();

        Assert.Contains(rows, row => row.Id == "session.close");
        Assert.DoesNotContain(rows, row => NotBuilt.Lacks(row.Id) || row.Id.StartsWith("view.zoom", StringComparison.Ordinal));

        var change = list.GetVisualDescendants().OfType<Button>().Where(button => button.Tag is ShortcutRow { Id: "session.close" }).First();
        Press(stage, change);
        var dialog = Dialog<ShortcutDialog>(stage);
        Assert.Equal(L.Get("SettingsShortcuts"), dialog.Title);
        // Gedrückt ohne Umschalt: Das Kästchen folgt der Taste, nicht der Vorgabe.
        dialog.KeyPress(Key.F5, RawInputModifiers.Control, PhysicalKey.F5, null);
        stage.Run();
        Assert.False(In<CheckBox>(dialog, "ShiftBox").IsChecked);
        Assert.Equal(new KeyChord("F5", Shift: false).Display, In<TextBlock>(dialog, "Preview").Text);
        dialog.KeyPress(Key.J, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.J, null);
        stage.Run();
        Press(stage, In<Button>(dialog, "SaveButton"));
        stage.Run();

        Assert.Null(stage.Test.Dialogs.Current);
        Assert.Equal(new KeyChord("KeyJ"), stage.Shell.Commands.Single(command => command.Id == "session.close").Shortcut);
    }

    // --- Palette ---

    [AvaloniaFact]
    public void The_palette_opens_from_the_terminal_and_runs_a_command_for_the_tab_it_was_opened_for()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shell.FocusTerminal();
        stage.Run();

        Assert.True(stage.Shell.RunCommand("view.palette"));
        stage.Run();
        Assert.Equal("PaletteBox", FocusedName(stage));
        Assert.False(stage.TerminalFocused);
        Assert.True(stage.Window.Palette.Shown.Count > 0);

        stage.Type(L.Get("CmdCloseTab"));
        Assert.Equal(L.Get("CmdCloseTab"), stage.Window.Palette.Shown[0].Title);
        stage.Key(Key.Enter);

        Assert.Equal("t0", stage.Order);
        Assert.Equal(string.Empty, In<TextBox>(stage.Window, "PaletteBox").Text);
        Assert.True(stage.TerminalFocused);
    }

    // Unterdessen beendete ein Server die Sitzung: Das erste Enter tut nichts und sagt warum, ein schnelles zweites auch nichts; erst
    // eines nach einer Pause meint die Sitzung, die jetzt da ist.
    [AvaloniaFact]
    public void When_its_tab_is_gone_the_first_enter_says_why_and_only_a_later_one_counts()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shell.RunCommand("view.palette");
        stage.Run();
        stage.Type(L.Get("CmdCloseTab"));

        stage.Shell.CloseSession(stage.Shell.Sessions[1]);
        stage.Run();
        stage.Key(Key.Enter);

        Assert.Equal("t0", stage.Order);
        Assert.True(Logical<Border>(stage.Window.Palette, "NoticeBar").IsVisible);
        Assert.Contains("t1", Logical<TextBlock>(stage.Window.Palette, "NoticeText").Text);
        Assert.Equal("PaletteBox", FocusedName(stage));

        stage.Key(Key.Enter);
        Assert.Equal("t0", stage.Order);

        stage.Test.Time.Now += TimeSpan.FromSeconds(1);
        stage.Key(Key.Enter);
        Assert.Empty(stage.Shell.Sessions);
    }

    [AvaloniaFact]
    public void The_palette_lists_nothing_linux_lacks_and_escape_goes_back_to_the_terminal()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Shell.RunCommand("view.palette");
        stage.Run();
        stage.Type(">");

        var shown = stage.Window.Palette.Shown;
        Assert.Contains(shown, row => row.Item.Id == "view.settings");
        Assert.Contains(shown, row => row.Item.Id == "data.export");
        Assert.DoesNotContain(shown, row => NotBuilt.Lacks(row.Item.Id) || row.Item.Id is "server.importSessions" or "view.zoomIn");

        stage.Key(Key.Escape);
        Assert.Equal(string.Empty, In<TextBox>(stage.Window, "PaletteBox").Text);
        Assert.True(stage.TerminalFocused);
    }

    // Über den offenen Einstellungen: Esc in der Palette führt in deren Suchfeld zurück, nicht ins verdeckte Terminal.
    [AvaloniaFact]
    public void Escape_in_the_palette_over_the_settings_goes_back_to_their_search_field()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        stage.Shell.RunCommand("view.palette");
        stage.Run();
        Assert.Equal("PaletteBox", FocusedName(stage));

        stage.Key(Key.Escape);

        Assert.Equal("SearchBox", FocusedName(stage));
        Assert.True(stage.Shell.IsSettingsOpen);
        Assert.False(stage.TerminalFocused);
    }

    // Der Fokus bleibt im Feld; welche Zeile gewählt ist, steht im Namen des Felds, den eine Sprachausgabe hört.
    [AvaloniaFact]
    public void The_chosen_row_is_named_on_the_field()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Shell.RunCommand("view.palette");
        stage.Run();
        stage.Type(">");
        var box = In<TextBox>(stage.Window, "PaletteBox");
        Assert.Equal($"{L.Get("CmdPalette")}: {stage.Window.Palette.Shown[0]}", AutomationProperties.GetName(box));

        stage.Key(Key.Down);
        Assert.Equal($"{L.Get("CmdPalette")}: {stage.Window.Palette.Shown[1]}", AutomationProperties.GetName(box));

        stage.Key(Key.Escape);
        Assert.Equal(L.Get("CmdPalette"), AutomationProperties.GetName(box));
    }

    [AvaloniaFact]
    public void Text_of_a_server_stands_in_the_palette_without_control_characters()
    {
        var row = new PaletteRow(new PaletteItem(PaletteKind.Tab, "evil\u001b]0;x\u0007tab", "host\u0000\u0085name", string.Empty, () => { }));

        Assert.DoesNotContain(row.Title, char.IsControl);
        Assert.DoesNotContain(row.Detail, char.IsControl);
        Assert.DoesNotContain(row.ToString(), char.IsControl);
    }

    [AvaloniaFact]
    public void The_settings_open_from_the_palette_and_their_search_field_gets_the_keys()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Shell.RunCommand("view.palette");
        stage.Run();
        stage.Type(L.Get("Settings"));

        // Auch „Exportieren“ nennt die Einstellungen: mit den Pfeilen zur Zeile „Einstellungen“.
        var index = stage.Window.Palette.Shown.ToList().FindIndex(row => row.Item.Id == "view.settings");
        Assert.True(index >= 0);
        for (var step = 0; step < index; step++)
        {
            stage.Key(Key.Down);
        }

        stage.Key(Key.Enter);

        Assert.True(stage.Shell.IsSettingsOpen);
        Assert.Equal("SearchBox", FocusedName(stage));
        Assert.False(stage.TerminalFocused);
    }

    // Ein Import ändert die Sprache: Die Seite der Einstellungen zeigt danach, was gilt.
    [AvaloniaFact]
    public void After_an_import_the_settings_show_the_language_it_brought()
    {
        using var stage = new WindowStage(tabs: 0);
        var path = Path.Combine(stage.Test.Folder.Path, "export.json");
        stage.Shell.Settings.Language = AppLanguage.German;
        Assert.True(stage.Shell.ExportData(path));
        stage.Shell.Settings.Language = AppLanguage.English;
        var language = Logical<ComboBox>(stage.Window.Settings, "LanguageBox");
        stage.Shell.ResetSetting("Accent");
        stage.Run();
        Assert.Equal((int)AppLanguage.English, language.SelectedIndex);

        stage.Window.PickFiles = (_, _, _) => Task.FromResult<IReadOnlyList<string>>([path]);
        Assert.True(stage.Shell.RunCommand("data.import"));
        var dialog = Dialog<ImportDataDialog>(stage);
        In<CheckBox>(dialog, "ProfilesBox").IsChecked = false;
        In<CheckBox>(dialog, "SnippetsBox").IsChecked = false;
        In<CheckBox>(dialog, "SettingsBox").IsChecked = true;
        Press(stage, In<Button>(dialog, "ImportButton"));

        Assert.Equal(AppLanguage.German, stage.Shell.Settings.Language);
        Assert.Equal((int)AppLanguage.German, language.SelectedIndex);
    }

    // --- Daten ---

    [AvaloniaFact]
    public void Export_asks_where_and_import_shows_what_would_change_before_it_changes_anything()
    {
        using var stage = new WindowStage(tabs: 0);
        var path = Path.Combine(stage.Test.Folder.Path, "export.json");
        stage.Window.PickSave = (_, name, extension) => Task.FromResult<string?>(extension == ExportFile.Extension && name.StartsWith("nexusssh-export-", StringComparison.Ordinal) ? path : null);
        stage.Window.PickFiles = (_, _, _) => Task.FromResult<IReadOnlyList<string>>([path]);

        Assert.True(stage.Shell.RunCommand("data.export"));
        stage.Run();
        Assert.True(File.Exists(path));

        var before = stage.Shell.Profiles.Count;
        Assert.True(stage.Shell.RunCommand("data.import"));
        var dialog = Dialog<ImportDataDialog>(stage);
        Assert.Equal(L.Get("DataImportTitle"), dialog.Title);
        Press(stage, In<Button>(dialog, "CancelButton"));
        Assert.Equal(before, stage.Shell.Profiles.Count);

        // Keine Export-Datei: Das sagt eine Meldung, sonst geschieht nichts.
        File.WriteAllText(path, "Host x\n");
        Assert.True(stage.Shell.RunCommand("data.import"));
        var failed = Dialog<MessageDialog>(stage);
        Assert.Equal(L.Get("DataImportFailedTitle"), In<TextBlock>(failed, "Heading").Text);
        Assert.False(string.IsNullOrEmpty(In<TextBlock>(failed, "Message").Text));
    }

    [AvaloniaFact]
    public void Sessions_from_a_file_of_another_program_are_shown_and_taken_over_when_chosen()
    {
        using var stage = new WindowStage(tabs: 0);
        var config = Path.Combine(stage.Test.Folder.Path, "sessions");
        File.WriteAllText(config, "Host imported\n  HostName imported.example.org\n  User ann\n");
        stage.Window.PickFiles = (_, many, _) => Task.FromResult<IReadOnlyList<string>>(many ? [config] : []);

        Assert.True(stage.Shell.RunCommand("server.importSessionFile"));
        Press(stage, In<Button>(Dialog<SshConfigImportDialog>(stage), "ImportButton"));

        Assert.Contains(stage.Shell.Profiles, profile => profile is { Name: "imported", Host: "imported.example.org" });

        File.WriteAllText(config, string.Empty);
        Assert.True(stage.Shell.RunCommand("server.importSessionFile"));
        Assert.Contains(L.Get("SessionFileEmpty"), In<TextBlock>(Dialog<MessageDialog>(stage), "Message").Text);
    }
}

internal static class LogicalSearch
{
    public static IEnumerable<T> GetLogicalDescendantsOf<T>(this Control control) where T : Control
        => Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(control).OfType<T>();
}
