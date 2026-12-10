using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Die Server der Startseite. Ein Menü gilt dem Server oder der Gruppe, für die es aufging: Bis jemand wählt, kann eine Änderung an
/// <c>~/.ssh/config</c> oder ein anderer Weg ihn entfernt oder geändert haben – dann geschieht nichts, und es wird mit dem gearbeitet,
/// was jetzt gespeichert ist.
/// </summary>
public sealed partial class ServerListView : UserControl
{
    /// <summary>So viele Spalten haben die Kacheln: bis zu vier, die die Breite füllen (<see cref="HomeTiles"/>).</summary>
    public static readonly StyledProperty<int> TileColumnsProperty = AvaloniaProperty.Register<ServerListView, int>(nameof(TileColumns), HomeTiles.MaxColumns);

    // Erst nach so viel Weg wird aus einem Druck auf eine Kachel ein Ziehen.
    private const double DragStarts = 6;

    // Ein Zeiger des Systems je Programm: Jeder neue belegte einen, den niemand freigab.
    private static readonly Lazy<Cursor> DragCursor = new(() => new Cursor(StandardCursorType.DragMove));

    private readonly ShellViewModel _shell;
    private readonly DialogService _dialogs;
    private bool _selecting;
    private ServerProfile? _pressed;
    private Point _pressedAt;
    private bool _dragging;

    internal ServerListView(ShellViewModel shell, DialogService dialogs)
    {
        InitializeComponent();
        (_shell, _dialogs) = (shell, dialogs);
        DataContext = shell;
        shell.PropertyChanged += OnShellChanged;

        NewServerButton.Click += (_, _) => _ = EditAsync(null);
        IntroAddButton.Click += (_, _) => _ = EditAsync(null);
        IntroImportButton.Click += (_, _) => shell.RunCommand("server.import");
        HomeMoreButton.Click += (_, _) => ShowHomeMenu();
        QuickButton.Click += (_, _) => Quick();
        FilterBox.AddHandler(KeyDownEvent, OnFilterKey, RoutingStrategies.Tunnel);

        BulkConnectButton.Click += (_, _) => Bulk(chosen => shell.ConnectAll(chosen));
        BulkGroupButton.Click += (_, _) => _ = BulkGroupAsync();
        BulkTagsButton.Click += (_, _) => _ = BulkTagsAsync();
        BulkDeleteButton.Click += (_, _) => _ = BulkDeleteAsync();
        BulkAllButton.Click += (_, _) => ProfileTable.SelectAll();
        ProfileTable.SelectionChanged += (_, _) => ShowBulk();

        // Eine Zeile verbindet mit einem Klick oder mit Enter – außer, es wird ausgewählt. Die Liste nimmt Enter selbst.
        ProfileTable.AddHandler(TappedEvent, OnRowTapped, handledEventsToo: true);
        ProfileTable.AddHandler(KeyDownEvent, OnRowKey, RoutingStrategies.Tunnel);

        AddHandler(Button.ClickEvent, OnClicked);
        AddHandler(ContextRequestedEvent, OnContextRequested);
        AddHandler(KeyDownEvent, OnMenuKey, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnMenuKeyUp, RoutingStrategies.Tunnel);
        Sections.AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        Sections.AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        Sections.AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        Sections.AddHandler(PointerCaptureLostEvent, (_, _) => EndDrag(), RoutingStrategies.Bubble, handledEventsToo: true);
        Sections.AddHandler(KeyDownEvent, OnTileArrow, RoutingStrategies.Tunnel);
        TileScroller.SizeChanged += (_, e) => TileColumns = HomeTiles.Columns(e.NewSize.Width);
        ShowPresentation();
    }

    public int TileColumns
    {
        get => GetValue(TileColumnsProperty);
        set => SetValue(TileColumnsProperty, value);
    }

    /// <summary>Ob gerade mehrere ausgewählt werden; dann verbindet ein Klick nicht.</summary>
    internal bool IsSelecting
    {
        get => _selecting;
        set
        {
            _selecting = value;
            ProfileTable.SelectedItems?.Clear();
            ProfileTable.SelectionMode = value ? SelectionMode.Multiple | SelectionMode.Toggle : SelectionMode.Single;
            ShowPresentation();
        }
    }

    /// <summary>Wohin der Fokus geht, wenn das, was ihn hatte, verschwand: die erste Kachel, sonst das Suchfeld.</summary>
    internal void FocusFirst()
    {
        if (this.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button is { Name: "Tile", IsEffectivelyVisible: true }) is { } tile)
        {
            tile.Focus(NavigationMethod.Tab);
        }
        else if (FilterBox.IsEffectivelyVisible)
        {
            FilterBox.Focus(NavigationMethod.Tab);
        }
        else
        {
            NewServerButton.Focus(NavigationMethod.Tab);
        }
    }

    internal void Release() => _shell.PropertyChanged -= OnShellChanged;

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.HasProfiles) or nameof(ShellViewModel.HasNoHomeMatches) or nameof(ShellViewModel.IsInHomeFolder)
                or nameof(ShellViewModel.HomeAsTable) or nameof(ShellViewModel.HasNoTableMatches) or nameof(ShellViewModel.HomeTableSort)
                or nameof(ShellViewModel.HomeTableDescending) or nameof(ShellViewModel.HomeQuickTarget):
                ShowPresentation();
                break;
        }
    }

    // Kacheln oder Liste – und keins von beiden, solange es kein Profil gibt (dann steht dort die Einführung).
    private void ShowPresentation()
    {
        var any = _shell.HasProfiles;
        var table = any && (_shell.HomeAsTable || _selecting);
        TablePanel.IsVisible = table;
        TileScroller.IsVisible = any && !table;
        Crumbs.IsVisible = !table && _shell.IsInHomeFolder;
        NoMatches.IsVisible = table ? _shell.HomeAsTable && _shell.HasNoTableMatches : _shell.HasNoHomeMatches;
        if (_shell.HomeQuickTarget is { } target)
        {
            QuickButton.Content = L.Get("QuickConnectTo", Format.Visible(target.Display));
            QuickButton.IsVisible = true;
        }
        else
        {
            QuickButton.IsVisible = false;
        }

        ShowTableSort();
        ShowBulk();
    }

    // Die Köpfe der Tabelle nennen ihre Spalte; an der sortierten steht ein Pfeil für die Richtung.
    private void ShowTableSort()
    {
        void Show(Button header, HomeTableSort column, string title)
        {
            var arrow = _shell.HomeTableSort != column ? string.Empty : _shell.HomeTableDescending ? "  ↓" : "  ↑";
            header.Content = title + arrow;
            AutomationProperties.SetName(header, title);
        }

        Show(TableNameHeader, HomeTableSort.Name, L.Get("ProfileName"));
        Show(TableAddressHeader, HomeTableSort.Address, L.Get("TableAddress"));
        Show(TableGroupHeader, HomeTableSort.Group, L.Get("Group"));
        Show(TableRecentHeader, HomeTableSort.Recent, L.Get("TableRecent"));
    }

    // --- Verbinden ---

    private void Connect(ServerProfile profile)
    {
        if (Current(profile.Id) is { } stored)
        {
            _shell.OpenSession(stored);
        }
    }

    private void Quick() => _shell.ConnectHomeQuick();

    private void OnFilterKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && _shell.HomeQuickTarget is not null)
        {
            e.Handled = true;
            Quick();
        }
    }

    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (!_selecting && e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is null
            && source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is ServerProfile profile)
        {
            Connect(profile);
        }
    }

    private void OnRowKey(object? sender, KeyEventArgs e)
    {
        if (!_selecting && e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && ProfileTable.SelectedItem is ServerProfile profile)
        {
            e.Handled = true;
            Connect(profile);
        }
    }

    // Die Knöpfe in Kacheln, Überschriften und Köpfen nennen ihr Ziel im Tag.
    private void OnClicked(object? sender, RoutedEventArgs e)
    {
        switch (e.Source)
        {
            case Button { Name: "Tile", Tag: ServerProfile profile } when !_dragging:
                Connect(profile);
                break;

            case Button { Name: "TileMore", Tag: ServerProfile profile } more:
                ShowProfileMenu(profile, more, atPointer: false);
                break;

            case Button { Name: "GroupToggle", Tag: ProfileGroup group }:
                _shell.ToggleGroup(group);
                Refocus(group.Key, isGroup: true);
                break;

            case Button { Name: "GroupOpen", Tag: ProfileGroup group }:
                _shell.OpenHomeFolder(group.Path);
                break;

            case Button { Name: "Crumb", Tag: string path }:
                _shell.OpenHomeFolder(path);
                break;

            case Button { Tag: string column } header when header.Parent?.Parent == TablePanel && Enum.TryParse<HomeTableSort>(column, out var sort):
                _shell.SortHomeTable(sort);
                break;

            default:
                return;
        }

        e.Handled = true;
    }

    // Rechtsklick, Menütaste oder Umschalt+F10: an einer Kachel oder Zeile das Menü des Servers, an einer Überschrift das der Gruppe.
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Source is not Visual source)
        {
            return;
        }

        if (source.FindAncestorOfType<Button>(includeSelf: true) is { Name: "GroupToggle", Tag: ProfileGroup group } header)
        {
            e.Handled = true;
            if (group.CanMove)
            {
                ShowGroupMenu(group, header, e.TryGetPosition(header, out _));
            }

            return;
        }

        var row = (Control?)source.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if ((source.FindAncestorOfType<Button>(includeSelf: true) is { Name: "Tile" or "TileMore", Tag: ServerProfile } tile ? tile : row) is { } at
            && (at.Tag ?? at.DataContext) is ServerProfile profile)
        {
            e.Handled = true;
            ShowProfileMenu(profile, at, e.TryGetPosition(at, out _));
        }
    }

    // --- Menüs ---

    // Die Menütaste und Umschalt+F10 öffnen das Menü dessen, was den Fokus hat – beim Drücken, und nur einmal: Avalonia selbst
    // fragt erst beim Loslassen und nicht auf jedem Desktop.
    private static bool IsMenuKey(KeyEventArgs e)
        => (e.Key == Key.Apps && e.KeyModifiers == KeyModifiers.None) || (e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift);

    private void OnMenuKey(object? sender, KeyEventArgs e)
    {
        if (IsMenuKey(e) && e.Source is Control source)
        {
            e.Handled = true;
            source.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = ContextRequestedEvent, Source = source });
        }
    }

    private void OnMenuKeyUp(object? sender, KeyEventArgs e) => e.Handled |= IsMenuKey(e);

    // Das, was jetzt unter dieser Kennung gespeichert ist; null, wenn es den Server nicht mehr gibt.
    private ServerProfile? Current(string id) => _shell.Profiles.FirstOrDefault(profile => profile.Id == id);

    private void Show(MenuFlyout menu, Control at, bool atPointer) => CommandMenus.Show(menu, at, FocusFirst, atPointer);

    private void ShowHomeMenu() => Show(HomeMenu(), HomeMoreButton, atPointer: false);

    /// <summary>Das Menü „⋯“ der Startseite, wie es gerade aussähe; der Selbsttest baut es auch.</summary>
    internal MenuFlyout HomeMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        var table = CommandMenus.Item(L.Get("HomeAsTable"), string.Empty, () => _shell.HomeAsTable = !_shell.HomeAsTable);
        (table.ToggleType, table.IsChecked) = (MenuItemToggleType.CheckBox, _shell.HomeAsTable);
        var select = CommandMenus.Item(L.Get("HomeSelect"), string.Empty, () => IsSelecting = !_selecting);
        (select.ToggleType, select.IsChecked) = (MenuItemToggleType.CheckBox, _selecting);
        menu.Items.Add(table);
        menu.Items.Add(select);

        var sort = CommandMenus.Item(L.Get("SortProfiles"), string.Empty, null);
        sort.IsEnabled = true;
        foreach (var (order, title) in new[] { (ProfileSort.Saved, L.Get("SortSaved")), (ProfileSort.Name, L.Get("SortName")), (ProfileSort.Recent, L.Get("SortRecent")) })
        {
            var item = CommandMenus.Item(title, string.Empty, () => _shell.ProfileSort = order);
            (item.ToggleType, item.IsChecked) = (MenuItemToggleType.Radio, _shell.ProfileSort == order);
            sort.Items.Add(item);
        }

        menu.Items.Add(sort);
        menu.Items.Add(new Separator());

        // Sitzungen anderer Programme aus der Registry gibt es unter Linux nicht; aus ihren Dateien schon.
        var import = CommandMenus.Item(L.Get("ImportShort"), string.Empty, null);
        import.IsEnabled = true;
        CommandMenus.Fill(import.Items, _shell, ["server.import", "server.importSessionFile", "data.import"], id => _shell.RunCommand(id));
        menu.Items.Add(import);
        AddLocalTerminal(menu.Items);
        return menu;
    }

    // Das lokale Terminal: die eingestellte Shell mit ihrem Kürzel und, wenn der Kern mehrere fand, jede für sich.
    private void AddLocalTerminal(ItemCollection items)
    {
        var shortcut = _shell.Commands.FirstOrDefault(command => command.Id == "session.newLocal")?.Shortcut?.Display ?? string.Empty;
        if (_shell.LocalShells.Count < 2)
        {
            items.Add(CommandMenus.Item(L.Get("LocalTerminalButton"), shortcut, () => _shell.RunCommand("session.newLocal")));
            return;
        }

        var local = CommandMenus.Item(L.Get("LocalTerminalButton"), string.Empty, null);
        local.IsEnabled = true;
        local.Items.Add(CommandMenus.Item(L.Get("LocalShellAutomatic"), shortcut, () => _shell.RunCommand("session.newLocal")));
        local.Items.Add(new Separator());
        foreach (var shell in _shell.LocalShells)
        {
            local.Items.Add(CommandMenus.Item(shell.DisplayName, string.Empty, () => _shell.OpenLocalTerminal(shell.Id)));
        }

        items.Add(local);
    }

    private void ShowProfileMenu(ServerProfile shown, Control at, bool atPointer)
    {
        var id = shown.Id;
        var profile = Current(id) ?? shown;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };

        // Gewählt wird später: Was dann gilt, steht in den Profilen, nicht in dem, was beim Öffnen dastand.
        Action For(Action<ServerProfile> action) => () =>
        {
            if (Current(id) is { } stored)
            {
                action(stored);
            }
        };

        menu.Items.Add(CommandMenus.Item(L.Get("Connect"), string.Empty, For(stored => _shell.OpenSession(stored))));
        menu.Items.Add(new Separator());
        menu.Items.Add(CommandMenus.Item(L.Get("Edit"), string.Empty, For(stored => _ = EditAsync(stored))));
        menu.Items.Add(CommandMenus.Item(L.Get("DuplicateProfile"), string.Empty, For(stored => _ = EditAsync(ShellViewModel.CopyOf(stored)))));
        var forget = CommandMenus.Item(L.Get("ForgetPassword"), string.Empty, For(stored => _ = ForgetAsync(stored)));
        forget.IsEnabled = profile.HasSavedSecret;
        menu.Items.Add(forget);

        // In eine andere Gruppe: Die Gruppen gibt es nur als Namen an den Profilen, sie stehen erst jetzt fest.
        var move = CommandMenus.Item(L.Get("MoveToGroup"), string.Empty, null);
        move.IsEnabled = true;
        var current = GroupPath.Normalize(profile.Group);
        foreach (var path in _shell.GroupPaths.Prepend(string.Empty))
        {
            var target = CommandMenus.Item(path.Length == 0 ? L.Get("Ungrouped") : Format.Visible(path), string.Empty, For(stored =>
            {
                _shell.MoveProfileToGroup(stored, path);
                Refocus(id);
            }));
            target.IsEnabled = path != current;
            move.Items.Add(target);
        }

        menu.Items.Add(move);
        menu.Items.Add(Marks(L.Get("TileMark"), _shell.OwnMark(profile), mark => For(stored =>
        {
            _shell.SetMark(stored, mark);
            Refocus(id);
        })()));
        menu.Items.Add(new Separator());
        menu.Items.Add(CommandMenus.Item(L.Get("Delete"), string.Empty, For(stored => _ = DeleteAsync(stored))));
        Show(menu, at, atPointer);
    }

    private void ShowGroupMenu(ProfileGroup shown, Control at, bool atPointer)
    {
        var key = shown.Key;
        ProfileGroup? Now() => _shell.HomeGroups.FirstOrDefault(group => group.Key == key && group.CanMove);
        Action For(Action<ProfileGroup> action) => () =>
        {
            if (Now() is { } group)
            {
                action(group);
                Refocus(key, isGroup: true);
            }
        };

        var group = Now() ?? shown;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        var up = CommandMenus.Item(L.Get("GroupMoveUp"), string.Empty, For(now => _shell.MoveGroup(now, -1)));
        up.IsEnabled = _shell.CanMoveGroup(group, -1);
        var down = CommandMenus.Item(L.Get("GroupMoveDown"), string.Empty, For(now => _shell.MoveGroup(now, 1)));
        down.IsEnabled = _shell.CanMoveGroup(group, 1);
        menu.Items.Add(up);
        menu.Items.Add(down);
        menu.Items.Add(new Separator());

        var colors = CommandMenus.Item(L.Get("GroupColor"), string.Empty, null);
        colors.IsEnabled = true;
        var own = _shell.OwnGroupColor(group) ?? string.Empty;
        foreach (var (id, name) in GroupColors())
        {
            var item = CommandMenus.Item(name, string.Empty, For(now => _shell.SetGroupColor(now, id)));
            (item.ToggleType, item.IsChecked) = (MenuItemToggleType.Radio, id == own);
            colors.Items.Add(item);
        }

        menu.Items.Add(colors);
        menu.Items.Add(Marks(L.Get("GroupMark"), _shell.OwnGroupMark(group), mark => For(now => _shell.SetGroupMark(now, mark))()));
        Show(menu, at, atPointer);
    }

    // Die Kennfarben einer Gruppe wie unter Windows; leer = keine.
    private static (string Id, string Name)[] GroupColors() =>
    [
        (string.Empty, L.Get("ColorNone")), ("red", L.Get("AccentRed")), ("orange", L.Get("AccentOrange")), ("yellow", L.Get("ColorYellow")),
        ("green", L.Get("AccentGreen")), ("blue", L.Get("AccentBlue")), ("violet", L.Get("AccentViolet")),
    ];

    // „Symbol“: von selbst (System oder das der Gruppe) oder ein, zwei Buchstaben. Die Symbole von Windows gibt es hier nicht.
    private MenuItem Marks(string title, string? own, Action<string?> set)
    {
        var marks = CommandMenus.Item(title, string.Empty, null);
        marks.IsEnabled = true;
        var none = CommandMenus.Item(L.Get("TileMarkNone"), string.Empty, () => set(null));
        (none.ToggleType, none.IsChecked) = (MenuItemToggleType.Radio, TileMarks.Letters(own).Length == 0);
        marks.Items.Add(none);
        var letters = TileMarks.Letters(own);
        var text = CommandMenus.Item(letters.Length > 0 ? L.Get("TileMarkLettersNow", letters) : L.Get("TileMarkLetters"), string.Empty, () => _ = LettersAsync(letters, set));
        (text.ToggleType, text.IsChecked) = (MenuItemToggleType.Radio, letters.Length > 0);
        marks.Items.Add(text);
        return marks;
    }

    private async Task LettersAsync(string letters, Action<string?> set)
    {
        if (Owner() is { } window
            && await _dialogs.AskTextAsync(window, L.Get("TileMarkLettersTitle"), L.Get("TileMarkLettersLabel"), letters, L.Get("Save"), TileMarks.IsLetters) is { } chosen)
        {
            // Speichern geht nur mit ein, zwei Buchstaben (der Dialog prüft es); was trotzdem keine sind, ist kein Zeichen.
            set(TileMarks.IsLetters(chosen) ? chosen : null);
        }
    }

    // --- Dialoge ---

    private Window? Owner() => TopLevel.GetTopLevel(this) as Window;

    /// <summary>Legt einen Server an (<c>null</c>) oder ändert einen; eine Kopie ohne Kennung wird ein neuer.</summary>
    internal async Task EditAsync(ServerProfile? profile)
    {
        if (Owner() is not { } window)
        {
            return;
        }

        var editor = new ProfileEditorViewModel(profile, _shell.Profiles, _shell.Identities, ConfigHosts(), _shell.Themes, _shell.LocalShells);
        var saved = await _dialogs.EditProfileAsync(window, editor, _shell.GroupNames(), _shell.ProbeAsync) ? _shell.SaveProfile(editor.ToProfile()) : null;
        Refocus(saved?.Id ?? profile?.Id ?? string.Empty);
    }

    // Die Einträge der ~/.ssh/config, denen ein Profil folgen kann. Ohne lesbare Datei keine.
    private IReadOnlyList<SshConfigHost> ConfigHosts()
    {
        try
        {
            return _shell.ReadSshConfig().Hosts;
        }
        catch (BackendException)
        {
            return [];
        }
    }

    private async Task ForgetAsync(ServerProfile profile)
    {
        if (Owner() is { } window
            && await _dialogs.ConfirmInAsync(window, L.Get("ForgetPasswordTitle", Format.Visible(profile.Name)), L.Get("ForgetPasswordText"), L.Get("Forget")))
        {
            // Ein gesperrter oder ablehnender Schlüsselbund: Das steht im Protokoll, und eine Problemliste gibt es hier noch nicht.
            // Gesagt wird es also gleich – auch wenn der Kern nichts meldet und das Passwort trotzdem noch gilt.
            var forgotten = _shell.ForgetSecrets(profile);
            if ((!forgotten || Current(profile.Id) is { HasSavedSecret: true }) && Owner() is { } owner)
            {
                await _dialogs.TellInAsync(owner, L.Get("ForgetPasswordTitle", Format.Visible(profile.Name)), L.Get("WarnSecretNotRemoved"));
            }
        }

        Refocus(profile.Id);
    }

    private async Task DeleteAsync(ServerProfile profile)
    {
        if (Owner() is { } window
            && await _dialogs.ConfirmInAsync(window, L.Get("DeleteProfileTitle", Format.Visible(profile.Name)), L.Get("DeleteProfileText"), L.Get("Delete")))
        {
            _shell.DeleteProfile(profile);
        }

        Refocus(profile.Id);
    }

    // Was den Fokus hatte, entsteht neu, sobald sich die Liste ändert (oder ein Dialog nahm ihn). Er geht an die Kachel oder
    // Überschrift mit derselben Kennung, sonst an die erste – außer, der Benutzer tippt unterdessen in einem anderen Feld.
    private void Refocus(string key, bool isGroup = false) => Dispatcher.UIThread.Post(
        () =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (!IsEffectivelyVisible || (top is Window window && WindowLock.IsLocked(window))
                || (top?.FocusManager?.GetFocusedElement() is Visual focused && focused.FindAncestorOfType<TextBox>(includeSelf: true) is { } field && !this.IsVisualAncestorOf(field)))
            {
                return;
            }

            var target = this.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.IsEffectivelyVisible && (isGroup
                ? button is { Name: "GroupToggle", Tag: ProfileGroup group } && group.Key == key
                : button is { Name: "Tile", Tag: ServerProfile profile } && profile.Id == key));
            if (target is not null)
            {
                target.Focus(NavigationMethod.Tab);
            }
            else
            {
                FocusFirst();
            }
        },
        DispatcherPriority.Background);

    // --- Mehrere auswählen ---

    // Jeder Server einmal.
    private List<ServerProfile> Chosen() => [.. (ProfileTable.SelectedItems?.OfType<ServerProfile>() ?? []).DistinctBy(profile => profile.Id)];

    private void ShowBulk()
    {
        var active = _selecting && _shell.HasProfiles;
        BulkBar.IsVisible = active;
        if (!active)
        {
            return;
        }

        var count = Chosen().Count;
        BulkCount.Text = L.Get("BulkCount", count);
        foreach (var button in (Button[])[BulkConnectButton, BulkGroupButton, BulkTagsButton, BulkDeleteButton])
        {
            button.IsEnabled = count > 0;
        }
    }

    private void Bulk(Action<List<ServerProfile>> action)
    {
        if (Chosen() is { Count: > 0 } chosen)
        {
            action(chosen);
        }
    }

    private async Task BulkGroupAsync()
    {
        if (Chosen() is { Count: > 0 } chosen && Owner() is { } window
            && await _dialogs.AskTextAsync(window, L.Get("BulkGroupTitle", chosen.Count), L.Get("BulkGroupLabel"), string.Empty, L.Get("BulkMove")) is { } group)
        {
            _shell.MoveToGroup(chosen, group);
        }
    }

    private async Task BulkTagsAsync()
    {
        if (Chosen() is { Count: > 0 } chosen && Owner() is { } window && await _dialogs.AskTagsAsync(window, chosen.Count) is var (add, remove))
        {
            _shell.ChangeTags(chosen, add, remove);
        }
    }

    // Nennt die ersten beim Namen; „Abbrechen“ ist die Vorgabe.
    private async Task BulkDeleteAsync()
    {
        const int Named = 8;
        if (Chosen() is not { Count: > 0 } chosen || Owner() is not { } window)
        {
            return;
        }

        var names = string.Join(", ", chosen.Take(Named).Select(profile => Format.Visible(profile.Name)));
        if (chosen.Count > Named)
        {
            names += " " + L.Get("BulkMore", chosen.Count - Named);
        }

        if (await _dialogs.ConfirmInAsync(window, L.Get("BulkDeleteTitle", chosen.Count), $"{names}\n\n{L.Get("BulkDeleteText")}", L.Get("Delete")))
        {
            _shell.DeleteProfiles(chosen);
        }
    }

    // --- Ziehen: eine Kachel auf die Überschrift einer Gruppe legt den Server dorthin. Die Favoriten sind keine Gruppe ---

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        EndDrag();
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is Visual source
            && source.FindAncestorOfType<Button>(includeSelf: true) is { Name: "Tile", Tag: ServerProfile profile })
        {
            (_pressed, _pressedAt) = (profile, e.GetPosition(this));
        }
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed is not null && !_dragging && Distance(e.GetPosition(this) - _pressedAt) >= DragStarts)
        {
            _dragging = true;
            Cursor = DragCursor.Value;
        }
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging || _pressed is not { } profile)
        {
            EndDrag();
            return;
        }

        // Losgelassen ist gezogen, nicht geklickt.
        e.Handled = true;
        if (GroupAt(e.GetPosition(this)) is { Kind: not GroupKind.Favorites } group)
        {
            _shell.MoveProfileToGroup(profile, group.Kind == GroupKind.Ungrouped ? string.Empty : group.Path);
        }

        EndDrag();
    }

    private ProfileGroup? GroupAt(Point point)
        => (this.InputHitTest(point) as Visual)?.FindAncestorOfType<StackPanel>(includeSelf: true) is { } found
            && found.GetSelfAndVisualAncestors().OfType<StackPanel>().FirstOrDefault(panel => panel.Name == "GroupHeader") is { Tag: ProfileGroup group }
            ? group
            : null;

    private void EndDrag()
    {
        (_pressed, _dragging) = (null, false);
        Cursor = null;
    }

    private static double Distance(Point vector) => Math.Sqrt((vector.X * vector.X) + (vector.Y * vector.Y));

    // --- Pfeiltasten: von Kachel zu Kachel, wie in einem Raster; links und rechts in der Reihenfolge, auch über Gruppen hinweg ---

    private void OnTileArrow(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)
            || (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not { Name: "Tile" } current)
        {
            return;
        }

        List<(Button Tile, Point At)> tiles = [.. Sections.GetVisualDescendants().OfType<Button>()
            .Where(tile => tile is { Name: "Tile", IsEffectivelyVisible: true })
            .Select(tile => (tile, tile.TranslatePoint(new Point(tile.Bounds.Width / 2, tile.Bounds.Height / 2), Sections) ?? default))];
        var index = tiles.FindIndex(tile => ReferenceEquals(tile.Tile, current));
        if (index < 0)
        {
            return;
        }

        var at = tiles[index].At;
        Button? next = e.Key switch
        {
            Key.Left => index > 0 ? tiles[index - 1].Tile : null,
            Key.Right => index < tiles.Count - 1 ? tiles[index + 1].Tile : null,
            _ => Nearest(tiles, at, e.Key == Key.Down ? 1 : -1),
        };
        next?.Focus(NavigationMethod.Directional);
        next?.BringIntoView();
        e.Handled = true;
    }

    // Die nächste Zeile darüber oder darunter, darin die Kachel, die am wenigsten zur Seite liegt.
    private static Button? Nearest(List<(Button Tile, Point At)> tiles, Point at, int direction)
    {
        var row = tiles.Where(tile => (tile.At.Y - at.Y) * direction > 1).Select(tile => tile.At.Y).OrderBy(y => Math.Abs(y - at.Y)).Cast<double?>().FirstOrDefault();
        return row is { } y
            ? tiles.Where(tile => Math.Abs(tile.At.Y - y) < 1).OrderBy(tile => Math.Abs(tile.At.X - at.X)).First().Tile
            : null;
    }
}
