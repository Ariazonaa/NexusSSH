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

namespace NexusSSH.Linux.Views;

/// <summary>
/// Der Dateibrowser des Servers der aktiven Sitzung. Was hier geschieht, entscheidet Core: welche Aktion wo steht und wann sie geht
/// (<see cref="FileMenus"/>), welche Taste was tut (<see cref="FileListKeys"/>). Wer vor einer Aktion fragt, merkt sich vorher den Ort
/// (<see cref="SftpBrowserViewModel.Place"/>) und handelt danach auf ihm; ein Menü handelt für die Sitzung, für die es aufging
/// (<see cref="MenuTarget"/>).
/// </summary>
public sealed partial class SftpBrowserView : UserControl, IFileColumnsHost
{
    // Jede Suche geht durch den Baum des Servers – erst nach einer kurzen Pause im Tippen.
    internal static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(400);

    private readonly FilesUi _ui;
    private readonly TypeAhead _typeAhead = new(TimeProvider.System);
    private readonly DispatcherTimer _searchDelay;
    private SessionViewModel? _session;
    private SftpBrowserViewModel? _files;
    private MenuTarget? _menuFor;
    private string _shownPath = string.Empty;
    private bool _filling;

    internal SftpBrowserView(FilesUi ui)
    {
        _ui = ui;
        InitializeComponent();
        _searchDelay = new DispatcherTimer { Interval = SearchDelay };
        _searchDelay.Tick += (_, _) =>
        {
            _searchDelay.Stop();
            _ = _files?.SearchAsync();
        };

        UpButton.Click += (_, _) => _files?.GoUpCommand.Execute(null);
        RefreshButton.Click += (_, _) => _files?.RefreshCommand.Execute(null);
        DownloadButton.Click += (_, _) => _ui.Run(DownloadSelectedAsync);
        UploadButton.Click += (_, _) => _ui.Run(UploadPickedAsync);
        NewFolderButton.Click += (_, _) => _ui.Run(CreateFolderAsync);
        DeleteButton.Click += (_, _) => _ui.Run(DeleteSelectedAsync);
        ViewMenuButton.Click += (_, _) => ShowViewMenu();
        SftpCrumbs.AddHandler(Button.ClickEvent, OnCrumbClicked);
        RelinkButton.Click += (_, _) => _session?.RelinkCommand.Execute(null);

        PathBox.KeyDown += OnPathKey;
        PathBox.LostFocus += (_, _) => PathBox.Text = _shownPath;
        FollowBox.IsCheckedChanged += (_, _) =>
        {
            if (!_filling && _session is { } session)
            {
                session.FollowsShell = FollowBox.IsChecked == true;
                ShowFollow();
            }
        };

        // Vor der Liste: Sie nähme Eingabe, Leertaste und Pfeile sonst selbst.
        EntryList.AddHandler(KeyDownEvent, OnEntryKey, RoutingStrategies.Tunnel);
        EntryList.AddHandler(TextInputEvent, OnEntryText, RoutingStrategies.Tunnel);
        EntryList.DoubleTapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
            {
                OpenSelected();
            }
        };
        EntryList.SelectionChanged += (_, _) => ShowSelection();
        EntryList.ContextRequested += OnContextRequested;
        EntryList.ContainerPrepared += (_, e) =>
        {
            if (e.Container.DataContext is RemoteEntry entry)
            {
                AutomationProperties.SetName(e.Container, entry.ToString());
            }
        };

        // Neue Einträge ersetzen alle (der Server meldet sich, die Shell wechselt den Ordner): Wer in einer Zeile stand, bleibt in der
        // Liste. Läge der Fokus auch nur kurz nirgends, nähme ihn das Terminal.
        EntryList.ContainerClearing += (_, e) =>
        {
            if (e.Container.IsKeyboardFocusWithin)
            {
                EntryList.Focus();
            }
        };
        HitList.ContainerClearing += (_, e) =>
        {
            if (e.Container.IsKeyboardFocusWithin)
            {
                SearchFilesBox.Focus();
            }
        };

        FilesFilterBox.KeyDown += OnFilterKey;
        SearchFilesBox.KeyDown += OnSearchKey;
        SearchFilesBox.TextChanged += (_, _) =>
        {
            // Zwei Ansichten zeigen denselben Dateibrowser (die Leiste und „Zwei Spalten“): Suchen lässt nur die, die zu sehen ist.
            _searchDelay.Stop();
            if (_files is { IsSearchOpen: true } && IsEffectivelyVisible)
            {
                _searchDelay.Start();
            }
        };
        CloseSearchButton.Click += (_, _) => CloseSearch();
        HitList.AddHandler(KeyDownEvent, OnHitKey, RoutingStrategies.Tunnel);
        HitList.Tapped += (_, e) => Reveal((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as FileHit);

        AddHandler(KeyDownEvent, OnPaneKey, RoutingStrategies.Tunnel);

        // Aus dem Dateimanager: Dateien dieses Rechners kommen in den angezeigten Ordner – nach den üblichen Fragen.
        DragDrop.SetAllowDrop(EntryList, true);
        EntryList.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = _files is { IsAvailable: true } && e.DataTransfer.Contains(DataFormat.File) ? e.DragEffects & DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        EntryList.AddHandler(DragDrop.DropEvent, OnDrop);

        // Ein Knopf, der sich mit seinem Klick ausblendet („Schließen“ der Meldung), ein Feld, dessen Bereich beim Wechsel der Sitzung
        // verschwindet: Der Fokus geht in die Liste, sonst zum aktiven Reiter.
        FocusRescue.Watch(this, () =>
        {
            if (!FocusList())
            {
                _ui.FocusTabs();
            }
        });
        Columns.Changed += OnColumnsChanged;
        _ui.Shell.PropertyChanged += OnShellChanged;
        BuildHeaders();
        WireTree();
        Watch();
    }

    /// <summary>Eingebettet in „Zwei Spalten“: Dann gibt es kein „Bereich ausblenden“ – das schaltet dort die ganze Ansicht ab.</summary>
    internal bool Embedded { get; init; }

    /// <summary>Ob eine Suche am Server darauf wartet, dass der Benutzer innehält.</summary>
    internal bool IsSearchWaiting => _searchDelay.IsEnabled;

    public FileColumns Columns => _ui.Shell.RemoteColumns;

    private ShellViewModel Shell => _ui.Shell;

    /// <summary>Was in der Liste gewählt ist – für die lokale Spalte, die es zu sich laden kann.</summary>
    internal IReadOnlyList<RemoteEntry> SelectedEntries => Selected;

    private List<RemoteEntry> Selected => [.. EntryList.Selection.SelectedItems.OfType<RemoteEntry>()];

    /// <summary>Setzt den Fokus in die Liste; <c>false</c>, wenn es gerade keine gibt.</summary>
    internal bool FocusList()
    {
        if (_files is not { IsAvailable: true } || !IsEffectivelyVisible)
        {
            return false;
        }

        return (EntryList.ContainerFromIndex(Math.Max(EntryList.SelectedIndex, 0)) is { } row ? row : (Control)EntryList).Focus(NavigationMethod.Directional);
    }

    /// <summary>Für die Tests: das Menü einer Aktion, wie es gerade aussähe.</summary>
    internal MenuFlyout ContextMenuForTests()
    {
        _menuFor = new MenuTarget(Shell);
        return BuildContextMenu();
    }

    /// <summary>Für die Tests: das Menü „⋯“, wie es gerade aussähe.</summary>
    internal MenuFlyout ViewMenuForTests()
    {
        _menuFor = new MenuTarget(Shell);
        return BuildViewMenu();
    }

    internal void Release()
    {
        _searchDelay.Stop();
        Columns.Changed -= OnColumnsChanged;
        Shell.PropertyChanged -= OnShellChanged;
        Unwatch();
        ReleaseTree();
    }

    // --- Was zu sehen ist ---

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.ActiveSession):
                Watch();
                break;

            case nameof(ShellViewModel.FileSort) or nameof(ShellViewModel.FileSortDescending):
                BuildHeaders();
                break;

            case nameof(ShellViewModel.ShowDirectoryTree):
                ApplyTree();
                break;
        }
    }

    private void Unwatch()
    {
        _session?.PropertyChanged -= OnSessionChanged;
        _files?.PropertyChanged -= OnFilesChanged;
    }

    private void Watch()
    {
        Unwatch();
        _session = Shell.ActiveSession;
        _files = _session?.Files;
        _session?.PropertyChanged += OnSessionChanged;
        _files?.PropertyChanged += OnFilesChanged;
        DataContext = _files;
        ShowAvailable();
        ShowPath();
        ShowFollow();
        ShowSelection();
        WatchTree();
        FileRow.MarkAll(EntryList);
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionViewModel.FollowsShell) or nameof(SessionViewModel.CanFollowShell))
        {
            ShowFollow();
        }
        else if (e.PropertyName is nameof(SessionViewModel.ShellDirectory))
        {
            FileRow.MarkAll(EntryList);
        }
        else if (e.PropertyName is nameof(SessionViewModel.IsLinkLost))
        {
            ShowAvailable();
        }
    }

    private void OnFilesChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SftpBrowserViewModel.IsAvailable):
                ShowAvailable();
                break;

            case nameof(SftpBrowserViewModel.CurrentPath):
                ShowPath();
                FileRow.MarkAll(EntryList);
                break;

            case nameof(SftpBrowserViewModel.SelectedEntry) when _files?.SelectedEntry is { } entry && !EntryList.Selection.SelectedItems.Contains(entry):
                EntryList.SelectedItem = entry;
                EntryList.ScrollIntoView(entry);
                break;
        }
    }

    bool IFileColumnsHost.IsTerminalFolder(object? entry) => entry is RemoteEntry remote && _session?.IsTerminalFolder(remote) == true;

    private void ShowAvailable()
    {
        var available = _files is { IsAvailable: true };

        // Was verschwindet, gibt den Fokus vorher dem aktiven Reiter.
        if (!available && Browser.IsKeyboardFocusWithin)
        {
            _ui.FocusTabs();
        }

        Browser.IsVisible = available;
        UnavailablePane.IsVisible = _files is not null && !available;
        UnavailableText.Text = _files is null ? string.Empty : Format.Visible(_files.UnavailableText);
        RelinkButton.IsVisible = _session is { IsLinkLost: true };
    }

    // Das Feld zeigt den Pfad des Servers ohne Steuerzeichen. Bleibt er beim Abschicken unverändert, wird nicht gewechselt – so geht
    // nie ein gesäuberter statt des echten Pfads hinaus.
    private void ShowPath()
    {
        _shownPath = _files is { } files ? Format.Visible(files.CurrentPath) : string.Empty;
        if (!PathBox.IsKeyboardFocusWithin)
        {
            PathBox.Text = _shownPath;
        }
    }

    // Gefolgt wird nur dem Ordner, den die Shell selbst meldet; hat sie keinen gemeldet, ist das Kästchen grau, und die Hilfe sagt warum.
    private void ShowFollow()
    {
        _filling = true;
        try
        {
            FollowBox.IsChecked = _session?.FollowsShell == true;
            FollowBox.IsEnabled = _session?.CanFollowShell == true;
            var tip = _session?.CanFollowShell == true ? L.Get("SftpFollowShellTip") : L.Get("SftpFollowShellOff");
            ToolTip.SetTip(FollowBox, tip);
            AutomationProperties.SetHelpText(FollowBox, tip);
        }
        finally
        {
            _filling = false;
        }
    }

    // Was mit der Auswahl geht, entscheidet FileMenus – für die Symbolzeile und die Menüs gleich.
    private FileSelection Selection()
        => FileSelection.Of(
            Selected,
            _files?.CanPaste == true,
            _files?.CanUndo == true,
            Shell.CompareMarked is not null,
            Shell.ActiveSession is { State: ConnectionState.Connected, IsFilesOnly: false });

    private void ShowSelection()
    {
        var selection = Selection();
        DeleteButton.IsEnabled = FileMenus.IsEnabled(FileAction.Delete, selection);
        DownloadButton.IsEnabled = FileMenus.IsEnabled(FileAction.Download, selection);
        if (_files is { } files && !ReferenceEquals(files.SelectedEntry, Selected.FirstOrDefault()))
        {
            files.SelectedEntry = Selected.FirstOrDefault();
        }
    }

    // --- Spalten ---

    private void OnColumnsChanged(object? sender, EventArgs e)
    {
        BuildHeaders();
        FileRow.ApplyAll(EntryList, Columns);
    }

    // Ein Knopf je sichtbarer Spalte; ein Klick sortiert danach, ein zweiter dreht die Richtung (FileColumns).
    private void BuildHeaders()
    {
        Headers.Children.Clear();
        var sorted = FileColumns.ColumnOf(Columns.Sort);
        foreach (var column in Columns.Available)
        {
            var title = FileLooks.TitleOf(column);
            var state = column != sorted ? string.Empty : ", " + L.Get(Columns.Descending ? "SortedDescending" : "SortedAscending");
            var button = new Button
            {
                Content = title + (column != sorted ? string.Empty : Columns.Descending ? "  ↓" : "  ↑"),
                Padding = new(4, 1),
                Background = Avalonia.Media.Brushes.Transparent,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = column == FileColumn.Size ? Avalonia.Layout.HorizontalAlignment.Right : Avalonia.Layout.HorizontalAlignment.Left,
            };
            AutomationProperties.SetName(button, title + state);
            button.Click += (_, _) => Columns.SortBy(column);
            Grid.SetColumn(button, (int)column + 1);
            Headers.Children.Add(button);
        }

        FileRow.Apply(Headers, Columns);
    }

    // --- Tasten ---

    // Was Core als Taste kennt: die Namen wie unter Windows.
    internal static string KeyName(Key key) => key switch
    {
        Key.Enter => "Enter",
        Key.Back => "Back",
        _ => key.ToString(),
    };

    private void OnEntryKey(object? sender, KeyEventArgs e)
    {
        var (control, shift, alt) = (e.KeyModifiers.HasFlag(KeyModifiers.Control), e.KeyModifiers.HasFlag(KeyModifiers.Shift), e.KeyModifiers.HasFlag(KeyModifiers.Alt));
        if (RunKeyAction(FileListKeys.ActionFor(KeyName(e.Key), control, shift, alt, remote: true)))
        {
            e.Handled = true;
            return;
        }

        if (!control || shift || alt || _files is not { } files)
        {
            return;
        }

        // Ordnen auf dem Server: kopieren und ausschneiden zum Einfügen, einfügen, duplizieren, zurücknehmen.
        switch (e.Key)
        {
            case Key.C:
                files.Hold(Selected, cut: false);
                break;
            case Key.X:
                files.Hold(Selected, cut: true);
                break;
            case Key.V:
                _ui.Run(PasteHeldAsync);
                break;
            case Key.D:
                _ui.Run(() => files.DuplicateAsync(Selected));
                break;
            case Key.Z:
                _ui.Run(files.UndoAsync);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private bool RunKeyAction(FileListAction action)
    {
        switch (action)
        {
            case FileListAction.Open:
                OpenSelected();
                break;
            case FileListAction.Delete:
                _ui.Run(DeleteSelectedAsync);
                break;
            case FileListAction.Rename:
                _ui.Run(RenameSelectedAsync);
                break;
            case FileListAction.Refresh:
                _files?.RefreshCommand.Execute(null);
                break;
            case FileListAction.Up:
                _files?.GoUpCommand.Execute(null);
                break;
            case FileListAction.Back:
                _files?.GoBackCommand.Execute(null);
                break;
            case FileListAction.Forward:
                _files?.GoForwardCommand.Execute(null);
                break;
            case FileListAction.SelectAll:
                EntryList.SelectAll();
                break;
            case FileListAction.FocusPath:
                FocusPath();
                break;
            case FileListAction.FocusFilter:
                FilesFilterBox.Focus();
                FilesFilterBox.SelectAll();
                break;
            case FileListAction.Properties:
                _ui.Run(ShowPropertiesAsync);
                break;
            default:
                return false;
        }

        return true;
    }

    // Strg+L, Alt+D und F4 gelten im ganzen Bereich, nur nicht in einem Feld.
    private void OnPaneKey(object? sender, KeyEventArgs e)
    {
        if (e.Source is not TextBox
            && FileListKeys.ActionFor(KeyName(e.Key), e.KeyModifiers.HasFlag(KeyModifiers.Control), e.KeyModifiers.HasFlag(KeyModifiers.Shift), e.KeyModifiers.HasFlag(KeyModifiers.Alt), remote: true) == FileListAction.FocusPath)
        {
            FocusPath();
            e.Handled = true;
        }
    }

    // Tippen springt zum Namen (wie im Explorer); gefiltert wird mit Strg+F. Ein Leerzeichen am Anfang gehört der Liste (Auswahl).
    private void OnEntryText(object? sender, TextInputEventArgs e)
    {
        if (_files is not { IsAvailable: true } files || e.Text is not [var typed] || char.IsControl(typed) || (typed == ' ' && !_typeAhead.IsTyping))
        {
            return;
        }

        var entries = files.Entries;
        if (_typeAhead.Next(typed, [.. entries.Select(entry => entry.DisplayName)], EntryList.SelectedIndex) is { } index)
        {
            EntryList.SelectedIndex = index;
            EntryList.ScrollIntoView(index);
            EntryList.ContainerFromIndex(index)?.Focus(NavigationMethod.Directional);
        }

        e.Handled = true;
    }

    private void FocusPath()
    {
        if (_files is not null)
        {
            PathBox.Focus();
            PathBox.SelectAll();
        }
    }

    private void OnPathKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                var typed = PathBox.Text ?? string.Empty;
                if (typed != _shownPath)
                {
                    _ = _files?.GoToAsync(typed);
                }

                FocusList();
                break;
            case Key.Escape:
                PathBox.Text = _shownPath;
                FocusList();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    // Esc leert den Filter und führt in die Liste, Pfeil ab ebenso; Enter öffnet, was als Einziges übrig ist.
    private void OnFilterKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                FilesFilterBox.Text = string.Empty;
                FocusList();
                break;
            case Key.Enter when _files is { Entries: [var only] } files:
                files.OpenCommand.Execute(only);
                FocusList();
                break;
            case Key.Down or Key.Enter:
                if (EntryList.SelectedItem is null && EntryList.ItemCount > 0)
                {
                    EntryList.SelectedIndex = 0;
                }

                FocusList();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnCrumbClicked(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { Tag: string path } && _files is { } files)
        {
            _ = files.NavigateToAsync(path);
        }
    }

    // Ein Ordner wird geöffnet, eine Datei im Editor bearbeitet: Core holt sie in den Arbeitsordner, startet den Editor und schickt sie
    // nach jedem Speichern zurück (OpenCommand → FileOpened → ShellViewModel.EditRemoteFile).
    private void OpenSelected()
    {
        if (_files is { } files && Selected is [var entry])
        {
            files.OpenCommand.Execute(entry);
        }
    }

    // --- Suche auf dem Server ---

    private void ToggleSearch()
    {
        if (_files is not { } files)
        {
            return;
        }

        if (files.IsSearchOpen)
        {
            CloseSearch();
            return;
        }

        files.OpenSearch();
        Dispatcher.UIThread.Post(() => SearchFilesBox.Focus(), DispatcherPriority.Background);
    }

    // Der Fokus geht vorher in die Liste: Das Feld verschwindet gleich.
    private void CloseSearch()
    {
        _searchDelay.Stop();
        var had = SearchPane.IsKeyboardFocusWithin;
        if (had && !FocusList())
        {
            _ui.FocusTabs();
        }

        _files?.CloseSearch();
    }

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                _searchDelay.Stop();
                _ = _files?.SearchAsync();
                break;
            case Key.Escape:
                CloseSearch();
                break;
            case Key.Down when HitList.ItemCount > 0:
                HitList.SelectedIndex = Math.Max(HitList.SelectedIndex, 0);
                HitList.ContainerFromIndex(HitList.SelectedIndex)?.Focus(NavigationMethod.Directional);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnHitKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter or Key.Space:
                Reveal(HitList.SelectedItem as FileHit);
                break;
            case Key.Escape:
                SearchFilesBox.Focus();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    // Ein Treffer: in seinen Ordner wechseln und ihn dort wählen – in der Liste, in der alle Aktionen stehen.
    private async void Reveal(FileHit? hit)
    {
        if (hit is not null && _files is { } files && await files.RevealAsync(hit) && files.SelectedEntry is { } entry)
        {
            EntryList.SelectedItem = entry;
            EntryList.ScrollIntoView(entry);
        }
    }

    // --- Menüs ---

    // Für die Sitzung, für die das Menü aufging: Endet sie, solange es offen ist, stehen hier die Dateien der nächsten.
    private Action InMenu(Action action) => () =>
    {
        if (_menuFor?.IsTooLate() != true)
        {
            action();
        }
    };

    private MenuItem Item(FileAction action, string text, Action run, string keys = "")
    {
        var item = CommandMenus.Item(text, keys, InMenu(run));
        item.Tag = action.ToString();
        return item;
    }

    private void ShowMenu(MenuFlyout menu, Control at, bool atPointer)
    {
        var target = _menuFor;
        CommandMenus.Show(menu, at, _ui.FocusTabs, atPointer, () => target?.IsShown == false);
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_files is not { IsAvailable: true })
        {
            return;
        }

        e.Handled = true;
        _menuFor = new MenuTarget(Shell);
        ShowMenu(BuildContextMenu(), EntryList, e.TryGetPosition(EntryList, out Point _));
    }

    private void ShowViewMenu()
    {
        _menuFor = new MenuTarget(Shell);
        ShowMenu(BuildViewMenu(), ViewMenuButton, atPointer: false);
    }

    // Kurz: sechs Einträge, dahinter „Mehr“ (FileMenus.Context, FileMenus.More). Was es unter Linux noch nicht gibt, fehlt.
    private MenuFlyout BuildContextMenu()
    {
        var selection = Selection();
        var (commands, windows) = (_files?.HasCommands != false, _files?.IsWindowsServer == true);
        var menu = new MenuFlyout();
        foreach (var action in FileMenus.Context)
        {
            if (action == FileAction.CopyPath)
            {
                menu.Items.Add(new Separator());
            }

            Add(menu.Items, action);
        }

        var more = CommandMenus.Item(L.Get("SftpMore"), string.Empty, null);
        more.IsEnabled = true;
        foreach (var action in FileMenus.More)
        {
            if (FileMenus.StartsGroup(action) && more.Items.Count > 0)
            {
                more.Items.Add(new Separator());
            }

            Add(more.Items, action);
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(more);
        return menu;

        void Add(Avalonia.Controls.ItemCollection items, FileAction action)
        {
            if (NotBuilt.LacksFile(action) || !FileMenus.IsShown(action, commands, windows) || ContextItem(action) is not { } item)
            {
                return;
            }

            item.IsEnabled = FileMenus.IsEnabled(action, selection);
            items.Add(item);
        }
    }

    private MenuItem? ContextItem(FileAction action) => action switch
    {
        FileAction.Open => Item(action, Selected is [{ IsDirectory: true }] ? L.Get("SftpOpen") : L.Get("EditFile"), OpenSelected, "Enter"),
        FileAction.Download => Item(action, L.Get("Download"), () => _ui.Run(DownloadSelectedAsync)),
        FileAction.Rename => Item(action, L.Get("Rename"), () => _ui.Run(RenameSelectedAsync), "F2"),
        FileAction.Delete => Item(action, L.Get("Delete"), () => _ui.Run(DeleteSelectedAsync), "Del"),
        FileAction.CopyPath => Item(action, L.Get("SftpCopyPath"), () => _ui.Run(() => CopyPathsAsync(PathLinkKind.Plain))),
        FileAction.Properties => Item(action, L.Get("Properties"), () => _ui.Run(ShowPropertiesAsync), "Alt+Enter"),
        FileAction.Duplicate => Item(action, L.Get("ArrangeDuplicate"), () => _ui.Run(() => _files?.DuplicateAsync(Selected) ?? Task.CompletedTask), "Ctrl+D"),
        FileAction.Cut => Item(action, L.Get("ArrangeCut"), () => _files?.Hold(Selected, cut: true), "Ctrl+X"),
        FileAction.Hold => Item(action, L.Get("ArrangeCopy"), () => _files?.Hold(Selected, cut: false), "Ctrl+C"),
        FileAction.Paste => Item(action, L.Get("ArrangePaste"), () => _ui.Run(PasteHeldAsync), "Ctrl+V"),
        FileAction.Undo => Item(action, L.Get("ArrangeUndo"), () => _ui.Run(() => _files?.UndoAsync() ?? Task.CompletedTask), "Ctrl+Z"),
        FileAction.Pack => Item(action, L.Get("Pack"), () => _ui.Run(PackSelectedAsync)),
        FileAction.Unpack => Item(action, L.Get("Unpack"), Unpack),
        FileAction.NewLink => Item(action, L.Get("NewLink"), () => _ui.Run(CreateLinkAsync)),
        FileAction.Follow => Item(action, L.Get("FollowFile"), FollowSelected),
        FileAction.OpenInTerminal => Item(action, L.Get("OpenInTerminal"), OpenInTerminal),
        FileAction.SendToServer => SendToServerMenu(),
        FileAction.CopyPathAs => CopyPathMenu(),
        FileAction.Compare => CompareMenu(),
        FileAction.Sync => Item(action, L.Get("SyncFolder"), () => _ui.Run(SyncFolderAsync)),
        FileAction.Preview => Item(action, L.Get("Preview"), PreviewSelected),
        FileAction.RenameMany => Item(action, L.Get("ArrangeRenameMany"), () => _ui.Run(RenameManyAsync)),
        FileAction.Usage => Item(action, L.Get("ArrangeUsage"), ShowUsage),
        _ => null,
    };

    // Vorschau: die Datei im Betrachter, einer Seite über den Bereichen – ohne einen Editor zu starten.
    private void PreviewSelected()
    {
        if (_session is { } session && Selected is [{ IsDirectory: false, IsSpecial: false } entry])
        {
            Shell.OpenViewer(session, entry);
        }
    }

    // Mehrere umbenennen: Die Regel und die Vorschau rechnet Core; umbenannt wird nach der Frage auf dem gemerkten Ordner.
    private async Task RenameManyAsync()
    {
        if (_files is not { Place: var place } files || Selected is not { Count: > 1 } entries)
        {
            return;
        }

        var rename = new BatchRenameViewModel([.. entries.Select(entry => entry.Name)], [.. files.Entries.Select(entry => entry.Name)]);
        if (await _ui.Dialogs.BatchRenameAsync(_ui.Window, rename) is { Count: > 0 } changes && await _ui.IsStillAsync(place))
        {
            await files.RenameManyAsync(changes, place);
        }
    }

    // Belegung: für den gewählten Ordner, sonst für das angezeigte Verzeichnis.
    private void ShowUsage()
    {
        if (_files is { FileSystem: { } system } files)
        {
            var path = Selected is [{ IsDirectory: true } folder] ? files.PathOf(folder) : files.CurrentPath;
            _ui.Run(() => _ui.Dialogs.ShowUsageAsync(_ui.Window, new FolderUsageViewModel(system, path)));
        }
    }

    // Zwei Dateien im eingestellten Vergleichsprogramm: die beiden gewählten, eine gegen eine lokale, oder eine gegen die vorgemerkte
    // (auch von einem anderen Server).
    private MenuItem CompareMenu()
    {
        var menu = CommandMenus.Item(L.Get("CompareMenu"), string.Empty, null);
        (menu.IsEnabled, menu.Tag) = (true, nameof(FileAction.Compare));
        var selection = Selection();
        void Add(string text, Func<Task> run, bool enabled, string tag)
        {
            var item = CommandMenus.Item(text, string.Empty, InMenu(() => _ui.Run(run)));
            (item.IsEnabled, item.Tag) = (enabled, tag);
            menu.Items.Add(item);
        }

        Add(L.Get("CompareBoth"), CompareBothAsync, selection.TwoFiles, "CompareBoth");
        Add(L.Get("CompareLocal"), CompareWithLocalAsync, selection.SingleFile, "CompareLocal");
        Add(L.Get("CompareMark"), MarkForCompareAsync, selection.SingleFile, "CompareMark");
        Add(Shell.CompareMarked is { } marked ? L.Get("CompareWithNamed", marked.Label) : L.Get("CompareWithMarked"), CompareWithMarkedAsync, selection.SingleFile && selection.HasMarked, "CompareMarked");
        return menu;
    }

    // Ansicht und mehr: zurück, vor, suchen, Lesezeichen, Ordner hochladen, neue Datei, Schalter, Sortierung, als root, ausblenden.
    private MenuFlyout BuildViewMenu()
    {
        var files = _files;
        var menu = new MenuFlyout();
        foreach (var action in FileMenus.ViewMenu)
        {
            if (NotBuilt.LacksFile(action) || (action == FileAction.HidePane && Embedded)
                || (action == FileAction.Root && files is not null && !FileMenus.IsShown(FileAction.Root, files.HasCommands, files.IsWindowsServer)))
            {
                continue;
            }

            if (action is FileAction.UploadFolder or FileAction.ShowHidden or FileAction.Root && menu.Items.Count > 0)
            {
                menu.Items.Add(new Separator());
            }

            var item = action switch
            {
                FileAction.Back => Item(action, L.Get("Back"), () => files?.GoBackCommand.Execute(null), "Alt+←"),
                FileAction.Forward => Item(action, L.Get("Forward"), () => files?.GoForwardCommand.Execute(null), "Alt+→"),
                FileAction.Search => Item(action, L.Get("SearchFiles"), ToggleSearch),
                FileAction.Bookmarks => BookmarksMenu(),
                FileAction.UploadFolder => Item(action, L.Get("UploadFolder"), () => _ui.Run(UploadFolderPickedAsync)),
                FileAction.NewFile => Item(action, L.Get("NewFile"), () => _ui.Run(CreateFileAsync)),
                FileAction.ShowHidden => Toggle(action, L.Get("ShowHiddenFiles"), Shell.ShowHiddenFiles, () => Shell.ShowHiddenFiles = !Shell.ShowHiddenFiles),
                FileAction.ShowPermissions => Toggle(action, L.Get("ShowFilePermissions"), Shell.ShowFilePermissions, () => Shell.ShowFilePermissions = !Shell.ShowFilePermissions),
                FileAction.ShowDates => Toggle(action, L.Get("ShowFileDates"), Shell.ShowFileDates, () => Shell.ShowFileDates = !Shell.ShowFileDates),
                FileAction.ShowTree => Toggle(action, L.Get("ShowDirectoryTree"), Shell.ShowDirectoryTree, () => Shell.ShowDirectoryTree = !Shell.ShowDirectoryTree),
                FileAction.Sort => SortMenu(),
                FileAction.Root => Item(action, files?.IsRoot == true ? L.Get("RootLeave") : L.Get("RootEnter"), () => _ui.Run(ToggleRootAsync)),
                FileAction.HidePane => Item(action, L.Get("HidePane"), () => Shell.IsSftpVisible = false),
                _ => null,
            };
            if (item is not null)
            {
                item.IsEnabled = action switch
                {
                    FileAction.Back => files?.CanGoBack == true,
                    FileAction.Forward => files?.CanGoForward == true,
                    FileAction.Search or FileAction.UploadFolder or FileAction.NewFile or FileAction.Root or FileAction.Bookmarks => files is { IsAvailable: true },
                    _ => true,
                };
                menu.Items.Add(item);
            }
        }

        return menu;
    }

    private MenuItem Toggle(FileAction action, string text, bool on, Action run)
    {
        var item = Item(action, text, run);
        item.ToggleType = MenuItemToggleType.CheckBox;
        item.IsChecked = on;
        return item;
    }

    // Genau eine der Sortierungen ist gewählt; darunter die Richtung.
    private MenuItem SortMenu()
    {
        var menu = CommandMenus.Item(L.Get("SftpSort"), string.Empty, null);
        (menu.IsEnabled, menu.Tag) = (true, nameof(FileAction.Sort));
        foreach (var (sort, text) in new[] { (FileSort.Name, L.Get("SortFilesByName")), (FileSort.Size, L.Get("SortFilesBySize")), (FileSort.Modified, L.Get("SortFilesByDate")) })
        {
            var item = CommandMenus.Item(text, string.Empty, InMenu(() => Shell.FileSort = sort));
            (item.ToggleType, item.IsChecked) = (MenuItemToggleType.Radio, Shell.FileSort == sort);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var descending = CommandMenus.Item(L.Get("SortFilesDescending"), string.Empty, InMenu(() => Shell.FileSortDescending = !Shell.FileSortDescending));
        (descending.ToggleType, descending.IsChecked) = (MenuItemToggleType.CheckBox, Shell.FileSortDescending);
        menu.Items.Add(descending);
        return menu;
    }

    // Oben „merken“ oder „entfernen“ für den angezeigten Ordner, darunter die gemerkten dieses Servers, am Ende zum Entfernen –
    // auch für Ordner, die es nicht mehr gibt. Die Pfade kamen einmal vom Server: als reiner Text.
    private MenuItem BookmarksMenu()
    {
        var menu = CommandMenus.Item(L.Get("Bookmarks"), string.Empty, null);
        (menu.IsEnabled, menu.Tag) = (true, nameof(FileAction.Bookmarks));
        var bookmarked = Shell.IsCurrentFolderBookmarked;
        var toggle = CommandMenus.Item(bookmarked ? L.Get("BookmarkRemove") : L.Get("BookmarkFolder"), string.Empty, InMenu(Shell.ToggleBookmark));
        toggle.IsEnabled = bookmarked || Shell.CanBookmarkCurrentFolder;
        menu.Items.Add(toggle);
        menu.Items.Add(new Separator());
        var bookmarks = Shell.ActiveBookmarks;
        if (bookmarks.Count == 0)
        {
            menu.Items.Add(CommandMenus.Item(L.Get("BookmarksEmpty"), string.Empty, null));
            return menu;
        }

        var files = _files;
        var remove = CommandMenus.Item(L.Get("BookmarkRemoveOne"), string.Empty, null);
        remove.IsEnabled = true;
        foreach (var path in bookmarks)
        {
            menu.Items.Add(CommandMenus.Item(Format.Visible(path), string.Empty, InMenu(() => _ = files?.NavigateToAsync(path))));
            remove.Items.Add(CommandMenus.Item(Format.Visible(path), string.Empty, InMenu(() => Shell.RemoveBookmark(path))));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(remove);
        return menu;
    }

    // Ein Eintrag je anderer Sitzung, mit dem Ordner, den ihr Dateibrowser gerade zeigt – dorthin geht es.
    private MenuItem SendToServerMenu()
    {
        var menu = CommandMenus.Item(L.Get("SendToServer"), string.Empty, null);
        (menu.IsEnabled, menu.Tag) = (true, nameof(FileAction.SendToServer));
        var targets = Shell.ActiveSession is { } from && Selected.Exists(entry => entry.IsTransferable) ? Shell.RelayTargets(from) : [];
        foreach (var target in targets)
        {
            menu.Items.Add(CommandMenus.Item(L.Get("SendToServerTarget", target.Title, Format.Visible(target.Files.CurrentPath)), string.Empty, InMenu(() => _ui.Run(() => SendToServerAsync(target)))));
        }

        if (targets.Count == 0)
        {
            menu.Items.Add(CommandMenus.Item(L.Get("SendToServerNone"), string.Empty, null));
        }

        return menu;
    }

    // Ein Eintrag je Art, die zum Profil passt (SSH: Pfad, sftp-Link, scp-Ziel; FTP: Pfad, FTP-Link).
    private MenuItem CopyPathMenu()
    {
        var menu = CommandMenus.Item(L.Get("CopyPathAs"), string.Empty, null);
        (menu.IsEnabled, menu.Tag) = (true, nameof(FileAction.CopyPathAs));
        foreach (var kind in _files?.Profile is { } profile ? PathLink.KindsFor(profile) : [PathLinkKind.Plain])
        {
            var text = kind switch
            {
                PathLinkKind.Sftp => L.Get("CopyPathSftp"),
                PathLinkKind.Scp => L.Get("CopyPathScp"),
                PathLinkKind.Ftp => L.Get("CopyPathFtp"),
                _ => L.Get("CopyPathPlain"),
            };
            menu.Items.Add(CommandMenus.Item(text, string.Empty, InMenu(() => _ui.Run(() => CopyPathsAsync(kind)))));
        }

        return menu;
    }

    // --- Aktionen ---

    // Der gewählte Eintrag, sonst das angezeigte Verzeichnis.
    private string? TargetPath(bool folderOnly) => _files is not { } files ? null : Selected switch
    {
        [{ IsDirectory: true } folder] => files.PathOf(folder),
        [var entry] when !folderOnly => files.PathOf(entry),
        _ => files.CurrentPath,
    };

    // Mehrere gewählt: eine Zeile je Eintrag; ohne Auswahl das angezeigte Verzeichnis. Was vom Server kommt, nur ohne Steuerzeichen.
    private async Task CopyPathsAsync(PathLinkKind kind)
    {
        if (_files is not { } files)
        {
            return;
        }

        var paths = Selected.Count > 1 ? Selected.ConvertAll(files.PathOf) : (TargetPath(folderOnly: false) is { } one ? [one] : []);
        if (paths.Count > 0)
        {
            var profile = files.Profile;
            await _ui.SetClipboard(string.Join('\n', paths.Select(path => profile is null ? PathLink.Plain(path) : PathLink.Format(profile, path, kind))));
        }
    }

    private void OpenInTerminal()
    {
        if (Shell.ActiveSession is { } session && TargetPath(folderOnly: true) is { } path)
        {
            Shell.OpenInTerminal(session, path);
        }
    }

    // Mitlesen im unteren Bereich – ohne ein Terminal dafür zu belegen.
    private void FollowSelected()
    {
        if (Shell.ActiveSession is { } session && Selected is [{ IsDirectory: false, IsSpecial: false } entry])
        {
            Shell.FollowFile(session, entry);
        }
    }

    private void Unpack()
    {
        if (_files is { } files && Selected is [var archive] && SftpBrowserViewModel.IsArchive(archive))
        {
            _ui.Run(() => files.UnpackAsync(archive));
        }
    }

    private async Task UploadPickedAsync()
    {
        if (_files is not { IsAvailable: true } files)
        {
            return;
        }

        var place = files.Place;
        await _ui.UploadAsync(place, await _ui.PickFiles(L.Get("Upload"), true));
    }

    private async Task UploadFolderPickedAsync()
    {
        if (_files is not { IsAvailable: true } files)
        {
            return;
        }

        var place = files.Place;
        if (await _ui.PickFolder(L.Get("UploadFolder"), null) is { } folder)
        {
            await _ui.UploadAsync(place, [folder]);
        }
    }

    // In einen gewählten Ordner; der Dialog beginnt dort, wohin zuletzt geladen wurde.
    private async Task DownloadSelectedAsync()
    {
        if (_files is not { } files || Selected.FindAll(entry => entry.IsTransferable) is not { Count: > 0 } entries)
        {
            return;
        }

        var place = files.Place;
        if (await _ui.PickFolder(L.Get("Download"), Shell.Settings.LastDownloadFolder) is not { } folder)
        {
            return;
        }

        Shell.Settings.LastDownloadFolder = folder;
        await _ui.DownloadAsync(place, entries, folder);
    }

    private async Task CreateFolderAsync()
    {
        if (_files is { IsAvailable: true, Place: var place } files
            && await _ui.Dialogs.AskTextAsync(_ui.Window, L.Get("NewFolder"), L.Get("NewFolderLabel"), string.Empty, L.Get("Create"), RemotePath.IsValidName) is { } name
            && await _ui.IsStillAsync(place))
        {
            await files.CreateFolderAsync(name, place);
        }
    }

    private async Task CreateFileAsync()
    {
        if (_files is { IsAvailable: true, Place: var place } files
            && await _ui.Dialogs.AskTextAsync(_ui.Window, L.Get("NewFile"), L.Get("NewFileLabel"), string.Empty, L.Get("Create"), RemotePath.IsValidName) is { } name
            && await _ui.IsStillAsync(place))
        {
            await files.CreateFileAsync(name, place);
        }
    }

    // Ein symbolischer Link auf den gewählten Eintrag, im angezeigten Ordner. Der Name des Ziels steht im Dialog, nicht im Titel.
    private async Task CreateLinkAsync()
    {
        if (_files is { Place: var place } files && Selected is [var target]
            && await _ui.Dialogs.AskTextAsync(_ui.Window, L.Get("NewLink"), L.Get("NewLinkTitle", target.DisplayName) + "\n" + L.Get("NewLinkLabel"), string.Empty, L.Get("Create"), RemotePath.IsValidName) is { } name
            && await _ui.IsStillAsync(place))
        {
            await files.CreateLinkAsync(target, name, place);
        }
    }

    private async Task RenameSelectedAsync()
    {
        if (_files is { Place: var place } files && Selected is [var entry]
            && await _ui.Dialogs.AskTextAsync(_ui.Window, L.Get("Rename"), L.Get("RenameLabel"), entry.Name, L.Get("Rename"), RemotePath.IsValidName) is { } name
            && name != entry.Name
            && await _ui.IsStillAsync(place))
        {
            await files.RenameAsync(entry, name, place);
        }
    }

    // Erst fragen. Der Name kommt vom Server und steht im Dialog, nie im Titel des Fensters.
    private async Task DeleteSelectedAsync()
    {
        if (_files is not { Place: var place } files || Selected is not { Count: > 0 } entries)
        {
            return;
        }

        var title = entries is [var single] ? L.Get("DeleteEntryTitle", single.DisplayName) : L.Get("DeleteEntriesTitle", entries.Count);
        if (await _ui.Dialogs.ConfirmInAsync(_ui.Window, title, L.Get("DeleteEntriesText"), L.Get("Delete")) && await _ui.IsStillAsync(place))
        {
            await files.DeleteAsync(entries, place);
        }
    }

    private async Task PackSelectedAsync()
    {
        var entries = Selected;
        if (_files is { Place: var place } files && entries.Count > 0
            && await _ui.Dialogs.AskTextAsync(_ui.Window, L.Get("PackTitle"), L.Get("PackLabel"), entries[0].Name, L.Get("Create"), RemotePath.IsValidName) is { } name
            && await _ui.IsStillAsync(place))
        {
            await files.PackAsync(entries, name, place);
        }
    }

    // Liegt am Ziel schon etwas mit dem Namen, entscheidet der Benutzer: ersetzen, auslassen oder gar nicht.
    private async Task PasteHeldAsync()
    {
        if (_files is not { CanPaste: true, Place: var place } files)
        {
            return;
        }

        var replace = false;
        if (files.PasteConflicts(place) is { Count: > 0 } existing)
        {
            var names = string.Join(", ", existing.Take(5).Select(Format.Visible)) + (existing.Count > 5 ? " …" : string.Empty);
            if (await _ui.Dialogs.ChooseAsync(_ui.Window, L.Get("OverwriteTitle"), L.Get("OverwriteRemoteText", names), L.Get("Overwrite"), L.Get("ArrangeSkip")) is not { } answer)
            {
                return;
            }

            replace = answer;
        }

        if (await _ui.IsStillAsync(place))
        {
            await files.PasteAsync(replace, place);
        }
    }

    private async Task ShowPropertiesAsync()
    {
        if (_files is { Place: var place } files && Selected is [var entry]
            && await _ui.Dialogs.ShowPropertiesAsync(_ui.Window, entry, place.PathOf(entry), () => files.FolderSizeTextAsync(entry, place), () => files.WithTargetAsync(entry), link => files.GoToTargetAsync(link)) is { } change
            && await _ui.IsStillAsync(place))
        {
            await files.ApplyAsync(entry, change, place);
        }
    }

    // Hinein nur nach einer ausdrücklichen Bestätigung, die sagt, was das heißt; das Passwort nur, wenn sudo es verlangt.
    private async Task ToggleRootAsync()
    {
        if (_files is not { Place: var place } files || Shell.ActiveSession is not { } session)
        {
            return;
        }

        if (files.IsRoot)
        {
            await files.LeaveRootAsync();
            return;
        }

        if (!await _ui.Dialogs.ConfirmInAsync(_ui.Window, L.Get("RootTitle"), L.Get("RootText"), L.Get("RootConfirm")) || !await _ui.IsStillAsync(place))
        {
            return;
        }

        if (await files.ElevateAsync() is null
            && await _ui.Dialogs.AskSudoPasswordAsync(_ui.Window, session.Profile.Name) is { } password
            && await _ui.IsStillAsync(place))
        {
            await files.ElevateAsync(password);
        }
    }

    // Gemerkt wird der Ordner beim Loslassen; gefragt wird erst danach – die Frage darf das Ziehen nicht aufhalten.
    private void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_files is not { IsAvailable: true, Place: var place } || _ui.Dropped(e) is not { } paths)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        Dispatcher.UIThread.Post(() => _ui.Run(async () =>
        {
            if (await _ui.UsableAsync(paths) is { } usable)
            {
                await _ui.UploadAsync(place, usable);
            }
        }));
    }

    // --- Vergleichen und Abgleichen ---

    // Ohne Programm wird nichts geholt: Der Dialog sagt, was fehlt und wo es einzustellen ist.
    private async Task<bool> HasCompareProgramAsync()
    {
        if (!string.IsNullOrWhiteSpace(Shell.Settings.ComparePath))
        {
            return true;
        }

        await _ui.Dialogs.TellInAsync(_ui.Window, L.Get("CompareMenu"), L.Get("LogCompareNoProgram"));
        return false;
    }

    private async Task CompareBothAsync()
    {
        if (Shell.ActiveSession is { } session && _files is { } files && Selected is [{ IsDirectory: false } left, { IsDirectory: false } right] && await HasCompareProgramAsync())
        {
            await Shell.CompareAsync(session, left, files.PathOf(left), session, right, files.PathOf(right));
        }
    }

    // Die lokale Datei kommt aus dem Dateidialog; verglichen wird mit der Datei an dem Ort, an dem gefragt wurde.
    private async Task CompareWithLocalAsync()
    {
        if (Shell.ActiveSession is not { } session || Selected is not [{ IsDirectory: false } entry] || !await HasCompareProgramAsync())
        {
            return;
        }

        var place = session.Files.Place;
        if (await _ui.PickFiles(L.Get("CompareLocal"), false) is [var local, ..] && await _ui.IsStillAsync(place))
        {
            await Shell.CompareWithLocalAsync(place, entry, local);
        }
    }

    private Task MarkForCompareAsync()
    {
        if (Shell.ActiveSession is { } session && Selected is [{ IsDirectory: false } entry])
        {
            Shell.MarkForCompare(session, entry);
        }

        return Task.CompletedTask;
    }

    private async Task CompareWithMarkedAsync()
    {
        if (Shell.ActiveSession is { } session && Selected is [{ IsDirectory: false } entry] && await HasCompareProgramAsync())
        {
            await Shell.CompareWithMarkedAsync(session, entry);
        }
    }

    // Lokalen Ordner wählen, Richtung wählen, ansehen, was übertragen würde – erst dann geht etwas los. Gelöscht wird am Ziel nur, wenn
    // der Benutzer es in der Vorschau ausdrücklich ankreuzt.
    private async Task SyncFolderAsync()
    {
        if (_files is not { IsAvailable: true, Place: var place })
        {
            return;
        }

        if (await _ui.PickFolder(L.Get("SyncFolder"), null) is { } folder && await _ui.IsStillAsync(place))
        {
            await SyncWithAsync(folder, place);
        }
    }

    // Gleicht einen lokalen Ordner mit dem gemerkten des Servers ab: Richtung, Vorschau, Bestätigung.
    private async Task SyncWithAsync(string localFolder, FilesPlace place)
    {
        var files = place.Files;
        if (await _ui.Dialogs.AskSyncDirectionAsync(_ui.Window, localFolder, place.Path, Shell.Settings.ExcludePatterns) is not { } chosen
            || !await _ui.IsStillAsync(place))
        {
            return;
        }

        // Mit einem Namen gemerkt – für den Server der Sitzung, zu der dieser Dateibrowser gehört.
        if (chosen.Name is { } name && Shell.Sessions.FirstOrDefault(session => ReferenceEquals(session.Files, files)) is { } owner)
        {
            Shell.SaveSync(name, owner.Profile, localFolder, place.Path, chosen.Direction, chosen.ByContent, chosen.Exclude);
        }

        if (await files.PlanSyncAsync(localFolder, chosen.Direction, chosen.ByContent, chosen.Exclude, place.Path, Shell.TransferPreserve) is not { } plan
            || !await _ui.IsStillAsync(place))
        {
            return;
        }

        if (await _ui.Dialogs.ConfirmSyncAsync(_ui.Window, plan) is { } deleteExtra && await _ui.IsStillAsync(place))
        {
            await files.StartSyncAsync(plan, deleteExtra);
        }
    }

    private async Task SendToServerAsync(SessionViewModel target)
    {
        var entries = Selected;
        if (Shell.ActiveSession is not { } from)
        {
            return;
        }

        var (source, destination) = (from.Files.Place, target.Files.Place);
        if (!await _ui.IsStillAsync(source) || !await _ui.IsStillAsync(destination))
        {
            return;
        }

        var rule = ExistingRule.Overwrite;
        var existing = ShellViewModel.ExistingAt(destination, entries);
        if (existing.Count > 0)
        {
            if (await _ui.Dialogs.AskExistingAsync(_ui.Window, L.Get("OverwriteRemoteText", string.Join(", ", existing.Select(Format.Visible))), Shell.Settings) is not { } chosen)
            {
                return;
            }

            rule = chosen;
        }

        if (!await _ui.IsStillAsync(source) || !await _ui.IsStillAsync(destination)
            || await _ui.Dialogs.AskExcludesAsync(_ui.Window, Shell.ExcludeRules, rules => source.Files.FindExcludedAsync(rules, entries, source)) is not { } exclude
            || !await _ui.IsStillAsync(source) || !await _ui.IsStillAsync(destination))
        {
            return;
        }

        Shell.SendToServer(source, entries, destination, rule, exclude);
    }
}
