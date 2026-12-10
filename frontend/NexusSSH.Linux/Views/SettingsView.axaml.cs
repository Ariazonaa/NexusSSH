using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using NexusSSH.Core;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Die Einstellungen, eine Seite über den Bereichen (<see cref="ShellViewModel.IsSettingsOpen"/>). Was die Seite selbst in ihre
/// Felder schreibt (Auswahllisten, Zahlen, Pfade), füllt sie beim Aufbau und nach „Zurück zur Vorgabe“ neu; Kästchen binden direkt.
/// </summary>
public sealed partial class SettingsView : UserControl
{
    private readonly ShellViewModel _shell;
    private readonly DialogService _dialogs;

    // Was eine Zahl zeigt, je Eigenschaft der Shell: Sie ändert sich auch anderswo (Palette, Mausrad, Import).
    private readonly List<(string Property, Action Show)> _numbers = [];
    private bool _filling;
    private bool _desktopDrawsBar;

    internal SettingsView(ShellViewModel shell, DialogService dialogs)
    {
        (_shell, _dialogs) = (shell, dialogs);
        DataContext = shell;
        InitializeComponent();
        PickFiles = (title, patterns) => FilePicks.OpenAsync(TopLevel.GetTopLevel(this), title, many: false, patterns);

        NavList.SelectionChanged += (_, _) => OnPageChanged();
        NavList.SelectedIndex = 0;
        SearchBox.TextChanged += (_, _) => OnSearchChanged();
        CloseButton.Click += (_, _) => _shell.IsSettingsOpen = false;
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Bubble);

        Choose(LanguageBox, [L.Get("LanguageAuto"), "Deutsch", "English", "Français", "Español"], index => Settings.Language = (AppLanguage)index);
        Choose(AppearanceBox, [L.Get("ThemeChoiceDark"), L.Get("ThemeChoiceSystem"), L.Get("ThemeChoiceLight")], index => Settings.Theme = (AppearanceChoice)index);
        Choose(AccentBox, [.. AccentColors.All.Select(accent => accent.Name)], index => Settings.Accent = AccentColors.All[index].Id);
        Choose(MoshPredictBox, [L.Get("SettingMoshPredictAdaptive"), L.Get("SettingMoshPredictAlways"), L.Get("SettingMoshPredictNever")], index => _shell.MoshPredict = AppSettings.MoshPredictions[index]);
        Choose(CursorBox, [L.Get("SettingCursorBlock"), L.Get("SettingCursorBar"), L.Get("SettingCursorUnderline")], index => _shell.TerminalCursor = TerminalLook.CursorStyles[index]);
        Choose(
            TransferRuleBox,
            [L.Get("TransferRuleAsk"), L.Get("ExistingOverwrite"), L.Get("ExistingSkipSame"), L.Get("ExistingNewer"), L.Get("ExistingRename")],
            index => Settings.TransferRule = (ExistingRule)index);
        Choose(LocalShellBox, [], index => _shell.DefaultLocalShellIndex = index);
        Choose(ThemeBox, [], index => _shell.TerminalTheme = _shell.Themes[index]);

        Number(KeepAliveSecondsBox, nameof(ShellViewModel.KeepAliveSeconds), () => _shell.KeepAliveSeconds, value => _shell.KeepAliveSeconds = (int)value);
        Number(KeepAliveMissedBox, nameof(ShellViewModel.KeepAliveMissed), () => _shell.KeepAliveMissed, value => _shell.KeepAliveMissed = (int)value);
        Number(X11DisplayBox, nameof(ShellViewModel.X11Display), () => _shell.X11Display, value => _shell.X11Display = (int)value);
        Number(AlertDiskBox, nameof(ShellViewModel.AlertDiskPercent), () => _shell.AlertDiskPercent, value => _shell.AlertDiskPercent = value);
        Number(AlertMemoryBox, nameof(ShellViewModel.AlertMemoryPercent), () => _shell.AlertMemoryPercent, value => _shell.AlertMemoryPercent = value);
        Number(AlertLoadBox, nameof(ShellViewModel.AlertLoadPerCore), () => _shell.AlertLoadPerCore, value => _shell.AlertLoadPerCore = value);
        Number(SilenceBox, nameof(ShellViewModel.SilenceSeconds), () => _shell.SilenceSeconds, value => _shell.SilenceSeconds = (int)value);
        (FontSizeBox.Minimum, FontSizeBox.Maximum) = (TerminalThemes.MinFontSize, TerminalThemes.MaxFontSize);
        Number(FontSizeBox, nameof(ShellViewModel.TerminalFontSize), () => _shell.TerminalFontSize, value => _shell.TerminalFontSize = (int)value);
        Number(LineHeightBox, nameof(ShellViewModel.TerminalLineHeight), () => _shell.TerminalLineHeight, value => _shell.TerminalLineHeight = value);
        Number(LetterSpacingBox, nameof(ShellViewModel.TerminalLetterSpacing), () => _shell.TerminalLetterSpacing, value => _shell.TerminalLetterSpacing = (int)value);
        (ScrollbackBox.Minimum, ScrollbackBox.Maximum) = (Scrollback.Min, Scrollback.Max);
        Number(ScrollbackBox, nameof(ShellViewModel.TerminalScrollback), () => _shell.TerminalScrollback, value => _shell.TerminalScrollback = (int)value);
        TransferLimitBox.Maximum = AppSettings.MaxTransferLimitKib;
        Number(TransferLimitBox, nameof(ShellViewModel.TransferLimitKib), () => _shell.TransferLimitKib, value => _shell.TransferLimitKib = (int)value);

        BackdropDimSlider.Value = _shell.TerminalBackgroundDim;
        BackdropDimSlider.ValueChanged += (_, e) =>
        {
            if (!_filling)
            {
                _shell.TerminalBackgroundDim = (int)Math.Round(e.NewValue);
            }
        };
        BackdropPickButton.Click += (_, _) => _ = Logged(PickBackdropAsync());
        BackdropClearButton.Click += (_, _) => _shell.TerminalBackgroundImage = string.Empty;
        NewThemeButton.Click += (_, _) => _ = Logged(EditThemeAsync(_shell.NewTheme()));
        EditThemeButton.Click += (_, _) =>
        {
            if (_shell.EditTheme() is { } editor)
            {
                _ = Logged(EditThemeAsync(editor));
            }
        };
        ImportThemeButton.Click += (_, _) => _ = Logged(ImportThemeAsync());
        RemoveThemeButton.Click += (_, _) => RemoveTheme();
        HelpButton.Click += (_, _) => _shell.RunCommand("view.help");
        DiagnosticsButton.Click += (_, _) => _shell.RunCommand("app.diagnostics");

        FontBox.ItemsSource = TerminalThemes.Fonts;
        FontBox.LostFocus += (_, _) => TakeFont();
        FontBox.AddHandler(KeyDownEvent, OnFontKey, RoutingStrategies.Tunnel);
        FontBox.SelectionChanged += (_, _) =>
        {
            if (!_filling && FontBox.SelectedItem is string font)
            {
                _shell.TerminalFont = font;
            }
        };

        EditorBox.TextChanged += (_, _) => TakePath(EditorBox, path => Settings.EditorPath = path);
        CompareBox.TextChanged += (_, _) => TakePath(CompareBox, path => Settings.ComparePath = path);
        BrowseEditorButton.Click += (_, _) => _ = Logged(BrowseAsync(EditorBox, L.Get("EditorLabel")));
        BrowseCompareButton.Click += (_, _) => _ = Logged(BrowseAsync(CompareBox, L.Get("CompareLabel")));
        ExcludePatternsBox.TextChanged += (_, _) => ShowExcludeProblem();
        ExcludePatternsBox.LostFocus += (_, _) =>
        {
            _shell.ExcludePatternsText = ExcludePatternsBox.Text ?? string.Empty;
            ShowExcludePatterns();
        };

        ResetShortcutsButton.Click += (_, _) => _shell.ResetShortcuts();
        ExportDataButton.Click += (_, _) => _shell.RunCommand("data.export");
        ImportDataButton.Click += (_, _) => _shell.RunCommand("data.import");
        ShowTransferLogButton.Click += (_, _) => _shell.RunCommand("transfers.log");

        foreach (var preview in Sounds.GetLogicalDescendants().OfType<Button>().Where(button => button.Classes.Contains("preview")))
        {
            PreparePreview(preview);
        }

        AppVersionText.Text = typeof(SettingsView).Assembly.GetName().Version?.ToString(3) ?? "?";
        CoreVersionText.Text = NativeCore.Probe() switch
        {
            null => L.Get("CoreMissing"),
            (var version, NativeCore.ExpectedAbi) => version,
            var (version, abi) => L.Get("CoreAbiMismatch", version, abi, NativeCore.ExpectedAbi),
        };

        ShowThemes();
        ShowLocalShells();
        ShowShortcuts();
        ShowExtensions();
        ShowPlugins();
        PreparePackages();
        PrepareMcp();
        ShowChosen();
        ShowBackdrop();
        ShowFont();
        ShowExcludePatterns();
        RemoveUnbuilt();
        AddResetButtons();
        ShowMarks();
        ShowSystemBar();
        SystemTitleBarBox.IsCheckedChanged += (_, _) =>
        {
            if (!_filling && !_desktopDrawsBar)
            {
                _shell.SystemTitleBar = SystemTitleBarBox.IsChecked == true;
            }
        };
        _shell.PropertyChanged += OnShellChanged;
    }

    /// <summary>
    /// Der Desktop zeichnet seine Leiste ohnehin (sway, <see cref="MainWindow.DesktopDrawsBar"/>): Das Kästchen zeigt sie an und lässt sich
    /// nicht umlegen, wie der Eintrag im Menü der Leiste. Gespeichert wird dabei nichts.
    /// </summary>
    internal bool DesktopDrawsBar
    {
        get => _desktopDrawsBar;
        set
        {
            _desktopDrawsBar = value;
            ShowSystemBar();
        }
    }

    private void ShowSystemBar()
    {
        var was = _filling;
        _filling = true;
        try
        {
            SystemTitleBarBox.IsChecked = _desktopDrawsBar || _shell.SystemTitleBar;
            SystemTitleBarBox.IsEnabled = !_desktopDrawsBar;
        }
        finally
        {
            _filling = was;
        }
    }

    private AppSettings Settings => _shell.Settings;

    /// <summary>Wählt eine Datei; die Tests antworten selbst. Leer: nichts gewählt.</summary>
    internal Func<string, IReadOnlyList<string>?, Task<IReadOnlyList<string>>> PickFiles { get; set; }

    /// <summary>Nach dem Öffnen: ins Suchfeld, damit Tippen, Esc und Tab gleich hier ankommen.</summary>
    internal void FocusFirst() => SearchBox.Focus();

    /// <summary>Füllt, was die Seite selbst schreibt, neu – nach einem Import, der die Einstellungen geändert hat.</summary>
    internal void Refill()
    {
        ShowChosen();
        ShowThemes();
        ShowLocalShells();
        ShowBackdrop();
        ShowFont();
        ShowExcludePatterns();
        ShowMcp();
        ShowMarks();
    }

    internal void Release()
    {
        _shell.PropertyChanged -= OnShellChanged;
        ReleaseMcp();
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.Themes) or nameof(ShellViewModel.TerminalTheme):
                ShowThemes();
                break;

            case nameof(ShellViewModel.SystemTitleBar):
                ShowSystemBar();
                break;

            case nameof(ShellViewModel.TerminalFont):
                ShowFont();
                break;

            case nameof(ShellViewModel.TerminalBackgroundImage) or nameof(ShellViewModel.TerminalBackgroundDim):
                ShowBackdrop();
                break;

            case nameof(ShellViewModel.ExcludePatternsText):
                ShowExcludePatterns();
                break;

            case nameof(ShellViewModel.LocalShellChoices) or nameof(ShellViewModel.DefaultLocalShellIndex):
                ShowLocalShells();
                break;

            case nameof(ShellViewModel.ShortcutRows) or nameof(ShellViewModel.Commands):
                ShowShortcuts();
                break;

            case nameof(ShellViewModel.Extensions):
                ShowExtensions();
                break;

            case nameof(ShellViewModel.Plugins):
                ShowPlugins();
                break;

            // „Zurück zur Vorgabe“ oder ein Import: Was diese Seite selbst in ihre Felder schreibt, steht dort noch wie vorher.
            case nameof(ShellViewModel.ResettableSettings):
                ShowChosen();
                ShowThemes();
                ShowLocalShells();
                ShowBackdrop();
                ShowFont();
                break;
        }

        foreach (var (property, show) in _numbers.Where(number => number.Property == e.PropertyName))
        {
            show();
        }

        ShowMarks();
    }

    // --- Bereiche ---

    // Links gewählt, rechts gezeigt: Der Tag des Eintrags nennt die Seite. Ein neuer Bereich braucht einen Eintrag in NavList, sein
    // StackPanel „Page…“ und eine Zeile in Pages.
    private void OnPageChanged()
    {
        if (NavList.SelectedItem is not ListBoxItem { Tag: string chosen })
        {
            return;
        }

        // Ein Bereich, links angeklickt, beendet die Suche: Sie zeigt alle Bereiche zugleich.
        if (IsSearching)
        {
            SearchBox.Text = string.Empty;
        }

        ShowChosenPage();
        if (chosen == "Mcp")
        {
            ShowMcpServers();
        }

        PageScroll.Offset = default;
    }

    private void ShowChosenPage()
    {
        var chosen = (NavList.SelectedItem as ListBoxItem)?.Tag as string;
        foreach (var (name, page, _) in Pages)
        {
            page.IsVisible = name == chosen;
        }
    }

    // Esc leert zuerst die Suche; erst das zweite schließt die Seite.
    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || e.Handled)
        {
            return;
        }

        if (IsSearching)
        {
            SearchBox.Text = string.Empty;
        }
        else
        {
            _shell.IsSettingsOpen = false;
        }

        e.Handled = true;
    }

    // --- Felder, die die Seite selbst füllt ---

    private void Choose(ComboBox box, List<string> names, Action<int> chosen)
    {
        box.ItemsSource = names;
        box.SelectionChanged += (_, _) =>
        {
            if (!_filling && box.SelectedIndex >= 0)
            {
                chosen(box.SelectedIndex);
                ShowMarks();
            }
        };
    }

    // Eine Zahl: Ein geleertes Feld oder ein Wert außerhalb der Grenzen zeigt danach wieder, was gilt.
    private void Number(NumericUpDown box, string property, Func<double> get, Action<double> set)
    {
        void Show()
        {
            var was = _filling;
            _filling = true;
            box.Value = (decimal)get();
            _filling = was;
        }

        box.ValueChanged += (_, e) =>
        {
            if (_filling)
            {
                return;
            }

            if (e.NewValue is { } value)
            {
                set((double)value);
            }

            Show();
            ShowMarks();
        };
        _numbers.Add((property, Show));
        Show();
    }

    private void Fill(Action fill)
    {
        var was = _filling;
        _filling = true;
        try
        {
            fill();
        }
        finally
        {
            _filling = was;
        }
    }

    private void ShowChosen() => Fill(() =>
    {
        LanguageBox.SelectedIndex = (int)Settings.Language;
        AppearanceBox.SelectedIndex = (int)Settings.Theme;
        AccentBox.SelectedIndex = Math.Max(0, AccentColors.All.ToList().FindIndex(accent => accent.Id == Settings.Accent));
        MoshPredictBox.SelectedIndex = Math.Max(0, AppSettings.MoshPredictions.ToList().IndexOf(_shell.MoshPredict));
        CursorBox.SelectedIndex = Math.Max(0, TerminalLook.CursorStyles.ToList().IndexOf(_shell.TerminalCursor));
        TransferRuleBox.SelectedIndex = (int)Settings.TransferRule;
        EditorBox.Text = Settings.EditorPath;
        CompareBox.Text = Settings.ComparePath;
        foreach (var (_, show) in _numbers)
        {
            show();
        }
    });

    // Namen von Farbschemata aus einer Datei sind fremder Text.
    private void ShowThemes() => Fill(() =>
    {
        ThemeBox.ItemsSource = _shell.Themes.Select(theme => Format.Visible(theme.Name)).ToList();
        ThemeBox.SelectedIndex = _shell.Themes.ToList().IndexOf(_shell.TerminalTheme);
    });

    private void ShowLocalShells() => Fill(() =>
    {
        LocalShellBox.ItemsSource = _shell.LocalShellChoices.Select(shell => Format.Visible(shell.DisplayName)).ToList();
        LocalShellBox.SelectedIndex = _shell.DefaultLocalShellIndex;
    });

    private void ShowBackdrop() => Fill(() =>
    {
        BackdropPath.Text = Format.Visible(_shell.TerminalBackgroundImage);
        BackdropDimSlider.Value = _shell.TerminalBackgroundDim;
    });

    // Eine der vorgeschlagenen Schriften oder ein eingetippter Name; was kein schlichter Name ist, wird zur Standardschrift.
    private void ShowFont() => Fill(() => FontBox.Text = _shell.TerminalFont);

    private void TakeFont()
    {
        if ((FontBox.Text ?? string.Empty).Trim() is { Length: > 0 } font && font != _shell.TerminalFont)
        {
            _shell.TerminalFont = font;
        }

        ShowFont();
    }

    private void OnFontKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !FontBox.IsDropDownOpen)
        {
            TakeFont();
            e.Handled = true;
        }
    }

    // Anführungszeichen vom Kopieren eines Pfads fallen weg.
    private void TakePath(TextBox box, Action<string> set)
    {
        if (!_filling)
        {
            set((box.Text ?? string.Empty).Trim().Trim('"'));
            ShowMarks();
        }
    }

    private async Task BrowseAsync(TextBox box, string title)
    {
        if (await PickFiles(title, null) is [var path, ..])
        {
            box.Text = path;
        }
    }

    // Ausschlüsse: ein Muster je Zeile. Übernommen wird beim Verlassen des Felds – was kein Muster sein kann, fällt dabei weg und
    // stand vorher unter dem Feld.
    private void ShowExcludePatterns() => Fill(() =>
    {
        ExcludePatternsBox.Text = _shell.ExcludePatternsText;
        ShowExcludeProblem();
    });

    private void ShowExcludeProblem()
    {
        ExcludePatternsError.Text = ShellViewModel.ExcludePatternsRejected(ExcludePatternsBox.Text);
        ExcludePatternsProblem.IsVisible = ExcludePatternsError.Text.Length > 0;
    }

    // --- Farbschemata und Hintergrund ---

    // Die Datei ist fremd und wird nur gelesen: Was daraus wird, entscheidet der Leser in Core (ThemeImport).
    private async Task ImportThemeAsync()
    {
        if (await PickFiles(L.Get("ThemeImport"), null) is not [var path, ..])
        {
            return;
        }

        // Nur eine gewöhnliche Datei (keine FIFO, kein Gerät), nie über die Grenze; eine Markierung am Anfang sagt die Kodierung.
        string? text = null;
        if (ChosenFile.Read(path, ThemeImport.MaxLength, out var error) is { } bytes)
        {
            using var reader = new StreamReader(new MemoryStream(bytes));
            text = await reader.ReadToEndAsync();
        }
        else
        {
            // Unter dem Feld steht, dass es kein Farbschema ist; warum die Datei nicht ging, steht im Protokoll.
            _shell.Log($"{Format.Visible(Path.GetFileName(path))}: {error}", LogSeverity.Warning);
        }

        ThemeHint.Text = _shell.ImportTheme(text, path) is { } theme
            ? L.Get("ThemeImported", Format.Visible(theme.Name))
            : L.Get("ThemeImportFailed");
    }

    // Der Editor (Dialog) liefert das Schema; gespeichert und gewählt wird es in Core.
    private async Task EditThemeAsync(ThemeEditorViewModel editor)
    {
        if (TopLevel.GetTopLevel(this) is Window window && await _dialogs.EditThemeAsync(window, editor) is { } theme)
        {
            ThemeHint.Text = _shell.SaveTheme(theme) ? L.Get("ThemeSaved", Format.Visible(theme.Name)) : L.Get("ThemeSaveFailed");
        }
    }

    private void RemoveTheme()
    {
        var theme = _shell.TerminalTheme;
        if (_shell.RemoveTheme(theme))
        {
            ThemeHint.Text = L.Get("ThemeRemoved", Format.Visible(theme.Name));
        }
    }

    // Nur der Pfad wird gemerkt; gelesen und geprüft wird die Datei, wenn das Terminal sie braucht.
    private async Task PickBackdropAsync()
    {
        if (await PickFiles(L.Get("BackdropPick"), ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"]) is [var path, ..])
        {
            _shell.TerminalBackgroundImage = path;
        }
    }

    // --- Töne ---

    // Probehören: Welcher Ton gemeint ist, steht am Knopf (Tag = Name in SoundEvent). Für eine Sprachausgabe heißt er nach seiner Zeile.
    private void PreparePreview(Button preview)
    {
        var what = (preview.Parent as Panel)?.Children.OfType<CheckBox>().FirstOrDefault()?.Content as string ?? string.Empty;
        var name = $"{L.Get("SoundPreview")}: {what}";
        AutomationProperties.SetName(preview, name);
        ToolTip.SetTip(preview, name);
        preview.VerticalAlignment = VerticalAlignment.Center;
        preview.Content = new TextBlock { Text = "▶", FontSize = 11 };
        preview.Click += (_, _) =>
        {
            if (preview.Tag is string sound && Enum.TryParse<SoundEvent>(sound, out var parsed))
            {
                _shell.PreviewSound(parsed);
            }
        };
    }

    // --- Tastenkürzel ---

    // Befehle, die es in dieser Fassung noch nicht gibt, stehen hier so wenig wie in der Palette.
    private void ShowShortcuts() => ShortcutList.ItemsSource = _shell.ShortcutRows.Where(row => !NotBuilt.Lacks(row.Id)).ToList();

    private void OnChangeShortcut(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is ShortcutRow row && TopLevel.GetTopLevel(this) is Window window)
        {
            _ = Logged(ChangeShortcutAsync(window, row));
        }
    }

    private async Task ChangeShortcutAsync(Window window, ShortcutRow row)
    {
        if (await _dialogs.AskShortcutAsync(window, row, chord => _shell.ShortcutProblem(row.Id, chord)) is var (chosen, chord) && chosen)
        {
            _shell.SetShortcut(row.Id, chord);
        }
    }

    // Die Vorgabe kann inzwischen ein anderer Befehl haben – dann sagt eine Meldung, welcher.
    private void OnResetShortcut(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is ShortcutRow row && _shell.ResetShortcut(row.Id) is { } problem && TopLevel.GetTopLevel(this) is Window window)
        {
            _ = Logged(_dialogs.TellInAsync(window, row.Title, problem));
        }
    }

    // --- Erweiterungen und Plugins ---

    // Was aus einer Datei kommt (Name, Autor, Beschreibung), steht nur gesäubert da.
    private void ShowExtensions()
    {
        ExtensionList.Children.Clear();
        foreach (var package in _shell.Extensions)
        {
            var info = Info(package.Name, package.Version, package.Author, package.Description);
            info.Children.Insert(1, Secondary(package.Summary));
            ExtensionList.Children.Add(Row(
                info,
                package.Name,
                !package.IsDisabled,
                enabled => _shell.SetExtensionEnabled(package, enabled),
                L.Get("ExtensionRemoveText"),
                () => _shell.RemoveExtension(package)));
        }
    }

    // Die Plugins: Name, Version, Autor; die erbetenen Rechte zum An- und Abhaken; An/Aus und „Entfernen“.
    private void ShowPlugins()
    {
        PluginList.Children.Clear();
        foreach (var plugin in _shell.Plugins)
        {
            var manifest = plugin.Manifest;
            var info = Info(manifest.Name, manifest.Version, manifest.Author, manifest.Description);
            foreach (var (line, at) in ShellViewModel.PluginLines(manifest).Select((line, index) => (line, index + 1)))
            {
                info.Children.Insert(at, Secondary(line));
            }

            foreach (var permission in manifest.Permissions)
            {
                var box = new CheckBox { Content = ShellViewModel.PermissionName(permission), IsChecked = plugin.Has(permission) };
                AutomationProperties.SetName(box, $"{Format.Visible(manifest.Name)}: {ShellViewModel.PermissionName(permission)}");
                box.IsCheckedChanged += (_, _) => _shell.SetPluginPermission(plugin, permission, box.IsChecked == true);
                info.Children.Add(box);
            }

            PluginList.Children.Add(Row(
                info,
                manifest.Name,
                !plugin.IsDisabled,
                enabled => _shell.SetPluginEnabled(plugin, enabled),
                L.Get("PluginRemoveText"),
                () => _shell.RemovePlugin(plugin)));
        }
    }

    private static StackPanel Info(string name, string version, string author, string description)
    {
        var (shownName, shownAuthor) = (Format.Visible(name), Format.Visible(author));
        var info = new StackPanel { Spacing = 2 };
        info.Children.Add(new TextBlock
        {
            Text = shownAuthor.Length > 0 ? L.Get("ExtensionTitleBy", shownName, Format.Visible(version), shownAuthor) : L.Get("ExtensionTitle", shownName, Format.Visible(version)),
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        if (description.Length > 0)
        {
            info.Children.Add(Secondary(Format.VisibleText(description)));
        }

        return info;
    }

    private static TextBlock Secondary(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.Classes.Add("hint");
        return block;
    }

    private Grid Row(StackPanel info, string name, bool on, Action<bool> switched, string removeText, Action remove)
    {
        var shown = Format.Visible(name);
        var toggle = new ToggleSwitch { IsChecked = on, OnContent = L.Get("ExtensionOn"), OffContent = L.Get("ExtensionOff") };
        AutomationProperties.SetName(toggle, L.Get("ExtensionToggle", shown));
        toggle.IsCheckedChanged += (_, _) => switched(toggle.IsChecked == true);
        var removeButton = new Button { Content = L.Get("ExtensionRemove"), VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetName(removeButton, L.Get("ExtensionRemoveNamed", shown));
        removeButton.Click += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window window)
            {
                _ = Logged(RemoveAsync(window, shown, removeText, remove));
            }
        };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        actions.Children.Add(toggle);
        actions.Children.Add(removeButton);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16 };
        row.Children.Add(info);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);
        return row;
    }

    private async Task RemoveAsync(Window window, string name, string text, Action remove)
    {
        if (await _dialogs.ConfirmNowAsync(window, L.Get("ExtensionRemoveTitle", name), text, L.Get("ExtensionRemove")))
        {
            remove();
        }
    }

    // Was hier schiefgeht, fiele sonst lautlos weg: Niemand wartet auf die Aufgabe.
    private async Task Logged(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception exception)
        {
            _shell.Log(exception.Message, LogSeverity.Error);
        }
    }
}
