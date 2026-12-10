using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Ein Ordner dieses Rechners, links in „Zwei Spalten“ (Core: <see cref="LocalBrowserViewModel"/>). Was sich nicht lesen lässt (Rechte,
/// ein Netzlaufwerk, das nicht mehr antwortet), steht als Satz über der Liste; die Liste bleibt, wo sie war. Entf legt in den Papierkorb
/// (<see cref="Interop.Trash"/>), Umschalt+Entf löscht endgültig – beides nach einer Frage; wo es keinen Papierkorb gibt, wird erst nach
/// einer zweiten Frage endgültig gelöscht. Aus dem Dateimanager Abgelegtes wird in den angezeigten Ordner kopiert.
/// </summary>
public sealed partial class LocalBrowserView : UserControl, IFileColumnsHost
{
    private readonly FilesUi _ui;
    private readonly TypeAhead _typeAhead = new(TimeProvider.System);
    private readonly Dictionary<LocalCopy, (Control Row, PropertyChangedEventHandler Handler)> _copyRows = [];
    private MenuTarget? _menuFor;

    internal LocalBrowserView(FilesUi ui)
    {
        _ui = ui;
        InitializeComponent();
        DataContext = Local;
        UpButton.Click += (_, _) => Local.GoUp();
        RefreshButton.Click += (_, _) => Local.Refresh();
        UploadButton.Click += (_, _) => _ui.Run(UploadSelectedAsync);
        DownloadButton.Click += (_, _) => _ui.Run(DownloadHereAsync);
        NewFolderButton.Click += (_, _) => _ui.Run(CreateFolderAsync);
        MoreButton.Click += (_, _) => ShowMenu(MoreButton, atPointer: false);

        // „Abbrechen“ verschwindet oder wird gesperrt, wenn eine Kopie endet; wer darauf stand, steht danach in der Liste.
        FocusRescue.Watch(this, RescueFocus);
        LocalCrumbs.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button { Tag: string path })
            {
                Local.NavigateTo(path);
            }
        });
        PathBox.KeyDown += OnPathKey;
        PathBox.LostFocus += (_, _) => PathBox.Text = Local.CurrentPath;
        EntryList.AddHandler(KeyDownEvent, OnEntryKey, RoutingStrategies.Tunnel);
        EntryList.AddHandler(TextInputEvent, OnEntryText, RoutingStrategies.Tunnel);
        EntryList.DoubleTapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
            {
                OpenSelected();
            }
        };
        EntryList.SelectionChanged += (_, _) => UploadButton.IsEnabled = Selected.Exists(entry => !entry.IsDrive);
        EntryList.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            ShowMenu(EntryList, e.TryGetPosition(EntryList, out Point _));
        };
        EntryList.ContainerPrepared += (_, e) =>
        {
            if (e.Container.DataContext is LocalEntry entry)
            {
                AutomationProperties.SetName(e.Container, entry.ToString());
            }
        };

        // Wie in der Liste des Servers: Wer in einer Zeile stand, bleibt in der Liste, wenn sie neu gelesen wird.
        EntryList.ContainerClearing += (_, e) =>
        {
            if (e.Container.IsKeyboardFocusWithin)
            {
                EntryList.Focus();
            }
        };
        // Aus dem Dateimanager: in den angezeigten Ordner kopieren, nach der Frage, was mit Vorhandenem geschieht.
        DragDrop.SetAllowDrop(EntryList, true);
        EntryList.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = Local.IsFolder && e.DataTransfer.Contains(DataFormat.File) ? e.DragEffects & DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        EntryList.AddHandler(DragDrop.DropEvent, OnDrop);

        Local.Recycle = paths => Trash.Send(paths).All(result => result.Result == TrashResult.Trashed);
        Local.PropertyChanged += OnLocalChanged;
        Local.Copies.CollectionChanged += OnCopiesChanged;
        foreach (var copy in Local.Copies)
        {
            AddCopyRow(copy);
        }

        Columns.Changed += OnColumnsChanged;
        BuildHeaders();
        PathBox.Text = Local.CurrentPath;
        UploadButton.IsEnabled = false;
    }

    public FileColumns Columns => _ui.Shell.LocalColumns;

    private ShellViewModel Shell => _ui.Shell;

    private LocalBrowserViewModel Local => _ui.Shell.Local;

    /// <summary>Der Papierkorb des Benutzers; die Tests geben einen eigenen.</summary>
    internal Trash Trash { get; set; } = Trash.OfUser();

    /// <summary>Was rechts in der Liste des Servers gewählt ist – „hierher laden“ meint diese Einträge.</summary>
    internal Func<IReadOnlyList<RemoteEntry>> RemoteSelection { get; set; } = () => [];

    private List<LocalEntry> Selected => [.. EntryList.Selection.SelectedItems.OfType<LocalEntry>()];

    internal bool FocusList()
        => IsEffectivelyVisible && (EntryList.ContainerFromIndex(Math.Max(EntryList.SelectedIndex, 0)) is { } row ? row : (Control)EntryList).Focus(NavigationMethod.Directional);

    private void RescueFocus()
    {
        if (!FocusList())
        {
            EntryList.Focus();
        }
    }

    internal void Release()
    {
        Local.PropertyChanged -= OnLocalChanged;
        Local.Copies.CollectionChanged -= OnCopiesChanged;
        Columns.Changed -= OnColumnsChanged;
        foreach (var (copy, entry) in _copyRows)
        {
            copy.PropertyChanged -= entry.Handler;
        }

        _copyRows.Clear();
    }

    /// <summary>Für die Tests: das Menü, wie es gerade aussähe.</summary>
    internal MenuFlyout MenuForTests()
    {
        _menuFor = new MenuTarget(Shell);
        return Menu();
    }

    private void OnLocalChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LocalBrowserViewModel.CurrentPath) && !PathBox.IsKeyboardFocusWithin)
        {
            PathBox.Text = Local.CurrentPath;
        }
    }

    private void OnCopiesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            var hadFocus = CopyList.IsKeyboardFocusWithin;
            foreach (var (copy, entry) in _copyRows)
            {
                copy.PropertyChanged -= entry.Handler;
            }

            _copyRows.Clear();
            CopyList.Children.Clear();
            foreach (var copy in Local.Copies)
            {
                AddCopyRow(copy);
            }

            if (hadFocus)
            {
                RescueFocus();
            }

            return;
        }

        if (e.OldItems is not null)
        {
            foreach (LocalCopy copy in e.OldItems)
            {
                RemoveCopyRow(copy);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (LocalCopy copy in e.NewItems)
            {
                AddCopyRow(copy);
            }
        }
    }

    private void AddCopyRow(LocalCopy copy)
    {
        if (_copyRows.ContainsKey(copy))
        {
            return;
        }

        var name = new TextBlock
        {
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Text = copy.Name,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        name.Classes.Add("copy-name");

        var progress = new ProgressBar
        {
            Name = "CopyProgress",
            Width = 120,
            MinWidth = 0,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Maximum = 100,
            Value = copy.Percent,
        };
        AutomationProperties.SetName(progress, copy.ProgressName);
        Grid.SetColumn(progress, 1);

        var cancel = new Button
        {
            Name = "CancelCopyButton",
            Padding = new Thickness(8, 2),
            Content = L.Get("Cancel"),
            IsEnabled = copy.CanCancel,
            Tag = copy,
        };
        AutomationProperties.SetName(cancel, copy.CancelName);
        cancel.Click += (_, _) =>
        {
            var hadFocus = cancel.IsKeyboardFocusWithin;
            copy.Cancel();
            if (hadFocus && !cancel.IsEffectivelyEnabled)
            {
                RescueFocus();
            }
        };
        Grid.SetColumn(cancel, 2);

        var row = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(1, GridUnitType.Star),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        row.Children.Add(name);
        row.Children.Add(progress);
        row.Children.Add(cancel);

        void Sync()
        {
            progress.Value = copy.Percent;
            AutomationProperties.SetName(progress, copy.ProgressName);
            AutomationProperties.SetName(cancel, copy.CancelName);
            if (!copy.CanCancel && cancel.IsEnabled)
            {
                var hadFocus = cancel.IsKeyboardFocusWithin;
                cancel.IsEnabled = false;
                if (hadFocus)
                {
                    RescueFocus();
                }
            }
            else
            {
                cancel.IsEnabled = copy.CanCancel;
            }
        }

        PropertyChangedEventHandler handler = (_, _) =>
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                Sync();
            }
            else
            {
                Dispatcher.UIThread.Post(Sync);
            }
        };

        copy.PropertyChanged += handler;
        _copyRows[copy] = (row, handler);
        CopyList.Children.Add(row);
    }

    private void RemoveCopyRow(LocalCopy copy)
    {
        if (!_copyRows.Remove(copy, out var entry))
        {
            return;
        }

        copy.PropertyChanged -= entry.Handler;
        var hadFocus = entry.Row.IsKeyboardFocusWithin;
        CopyList.Children.Remove(entry.Row);
        if (hadFocus)
        {
            RescueFocus();
        }
    }

    private void OnColumnsChanged(object? sender, EventArgs e)
    {
        BuildHeaders();
        FileRow.ApplyAll(EntryList, Columns);
    }

    private void BuildHeaders()
    {
        Headers.Children.Clear();
        var sorted = FileColumns.ColumnOf(Columns.Sort);
        foreach (var column in Columns.Available)
        {
            var title = FileLooks.TitleOf(column);
            var button = new Button
            {
                Content = title + (column != sorted ? string.Empty : Columns.Descending ? "  ↓" : "  ↑"),
                Padding = new(4, 1),
                Background = Avalonia.Media.Brushes.Transparent,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetName(button, title + (column != sorted ? string.Empty : ", " + L.Get(Columns.Descending ? "SortedDescending" : "SortedAscending")));
            button.Click += (_, _) => Columns.SortBy(column);
            Grid.SetColumn(button, (int)column + 1);
            Headers.Children.Add(button);
        }

        FileRow.Apply(Headers, Columns);
    }

    // --- Tasten ---

    private void OnEntryKey(object? sender, KeyEventArgs e)
    {
        var action = FileListKeys.ActionFor(SftpBrowserView.KeyName(e.Key), e.KeyModifiers.HasFlag(KeyModifiers.Control), e.KeyModifiers.HasFlag(KeyModifiers.Shift), e.KeyModifiers.HasFlag(KeyModifiers.Alt), remote: false);
        switch (action)
        {
            case FileListAction.Open:
                OpenSelected();
                break;
            case FileListAction.Up:
                Local.GoUp();
                break;
            case FileListAction.Back:
                Local.GoBack();
                break;
            case FileListAction.Forward:
                Local.GoForward();
                break;
            case FileListAction.Refresh:
                Local.Refresh();
                break;
            case FileListAction.Rename:
                _ui.Run(RenameSelectedAsync);
                break;

            case FileListAction.Delete:
                _ui.Run(() => DeleteSelectedAsync(forever: false));
                break;
            case FileListAction.DeleteForever:
                _ui.Run(() => DeleteSelectedAsync(forever: true));
                break;
            case FileListAction.SelectAll:
                EntryList.SelectAll();
                break;
            case FileListAction.FocusPath:
                PathBox.Focus();
                PathBox.SelectAll();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnEntryText(object? sender, TextInputEventArgs e)
    {
        if (e.Text is not [var typed] || char.IsControl(typed) || (typed == ' ' && !_typeAhead.IsTyping))
        {
            return;
        }

        var entries = Local.Entries;
        if (_typeAhead.Next(typed, [.. entries.Select(entry => entry.DisplayName)], EntryList.SelectedIndex) is { } index)
        {
            EntryList.SelectedIndex = index;
            EntryList.ScrollIntoView(index);
            EntryList.ContainerFromIndex(index)?.Focus(NavigationMethod.Directional);
        }

        e.Handled = true;
    }

    // Anführungszeichen drumherum (aus „Pfad kopieren“) gehören nicht zum Pfad.
    private void OnPathKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                if ((PathBox.Text ?? string.Empty).Trim().Trim('"') is { Length: > 0 } typed)
                {
                    Local.NavigateTo(typed);
                }

                PathBox.Text = Local.CurrentPath;
                FocusList();
                break;
            case Key.Escape:
                PathBox.Text = Local.CurrentPath;
                FocusList();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OpenSelected()
    {
        if (Selected is [{ IsDirectory: true } folder])
        {
            Local.Open(folder);
        }
    }

    // --- Menü ---

    private void ShowMenu(Control at, bool atPointer)
    {
        _menuFor = new MenuTarget(Shell);
        var target = _menuFor;
        CommandMenus.Show(Menu(), at, _ui.FocusTabs, atPointer, () => target.IsShown == false);
    }

    private Action InMenu(Action action) => () =>
    {
        if (_menuFor?.IsTooLate() != true)
        {
            action();
        }
    };

    private MenuFlyout Menu()
    {
        var entries = Selected.FindAll(entry => !entry.IsDrive);
        MenuItem Item(string text, Action run, bool enabled, string keys = "")
        {
            var item = CommandMenus.Item(text, keys, InMenu(run));
            item.IsEnabled = enabled;
            return item;
        }

        var menu = new MenuFlyout();
        menu.Items.Add(Item(L.Get("LocalUpload"), () => _ui.Run(UploadSelectedAsync), entries.Count > 0));
        menu.Items.Add(Item(L.Get("LocalDownload"), () => _ui.Run(DownloadHereAsync), Local.IsFolder));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(L.Get("NewFolder"), () => _ui.Run(CreateFolderAsync), Local.IsFolder));
        menu.Items.Add(Item(L.Get("Rename"), () => _ui.Run(RenameSelectedAsync), entries.Count == 1 && Selected.Count == 1, "F2"));
        menu.Items.Add(Item(L.Get("Delete"), () => _ui.Run(() => DeleteSelectedAsync(forever: false)), entries.Count > 0, "Del"));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(L.Get("CopyPath"), () => _ui.Run(CopyPathsAsync), entries.Count > 0));
        return menu;
    }

    // --- Aktionen ---

    // Erst fragen, ob am Server etwas überschrieben würde – der Kern überschreibt. Der Ordner rechts wird vorher gemerkt.
    private async Task UploadSelectedAsync()
    {
        var wanted = Selected.FindAll(entry => !entry.IsDrive);
        if (Shell.ActiveSession is not { Files.IsAvailable: true } session || wanted.Count == 0)
        {
            return;
        }

        await _ui.UploadAsync(session.Files.Place, [.. wanted.Select(entry => entry.FullPath)]);
    }

    // Was rechts gewählt ist, kommt in den angezeigten Ordner – den, nach dem gefragt wurde, gleich was die Spalte danach zeigt.
    private async Task DownloadHereAsync()
    {
        var wanted = RemoteSelection().Where(entry => entry.IsTransferable).ToList();
        if (Shell.ActiveSession is not { Files.IsAvailable: true } session || wanted.Count == 0)
        {
            return;
        }

        if (!Local.IsFolder)
        {
            await _ui.Dialogs.TellInAsync(_ui.Window, L.Get("LocalComputer"), L.Get("LocalNoFolder"));
            return;
        }

        var (place, folder) = (session.Files.Place, Local.CurrentPath);
        await _ui.DownloadAsync(place, wanted, folder, (rule, exclude) => Shell.DownloadToLocal(place, folder, wanted, rule, exclude));
    }

    private async Task CreateFolderAsync()
    {
        if (Local.IsFolder
            && await _ui.Dialogs.AskTextAsync(_ui.Window, L.Get("NewFolder"), L.Get("NewFolderLabel"), string.Empty, L.Get("Create"), LocalBrowserViewModel.IsValidName) is { } name)
        {
            Local.CreateFolder(name);
        }
    }

    private async Task RenameSelectedAsync()
    {
        if (Selected is [{ IsDrive: false } entry]
            && await _ui.Dialogs.AskTextAsync(_ui.Window, L.Get("Rename"), L.Get("RenameLabel"), entry.Name, L.Get("Rename"), LocalBrowserViewModel.IsValidName) is { } name
            && name.Trim() != entry.Name)
        {
            Local.Rename(entry, name);
        }
    }

    // In den Papierkorb, oder endgültig als Löschvorgang neben der Oberfläche (Zähler unten, „Abbrechen“ bei den Transfers). Was keinen
    // Papierkorb hat (ein Dateisystem, auf dem sich keiner anlegen lässt), wird nur nach einer zweiten Frage endgültig gelöscht.
    private async Task DeleteSelectedAsync(bool forever)
    {
        if (Selected.FindAll(entry => !entry.IsDrive) is not { Count: > 0 } entries)
        {
            return;
        }

        static string Title(List<LocalEntry> entries) => entries is [var single] ? L.Get("DeleteEntryTitle", single.DisplayName) : L.Get("DeleteEntriesTitle", entries.Count);
        if (!await _ui.Dialogs.ConfirmInAsync(_ui.Window, Title(entries), forever ? L.Get("LocalDeleteForeverText") : L.Get("LocalDeleteText"), L.Get("Delete")))
        {
            return;
        }

        if (forever)
        {
            await Local.DeleteForeverAsync(entries);
            return;
        }

        var trash = Trash;
        var results = await Task.Run(() => trash.Send([.. entries.Select(entry => entry.FullPath)]));
        Local.Refresh();
        var failed = results.Where(result => result.Result == TrashResult.Failed).ToList();
        if (failed.Count > 0)
        {
            var lines = failed.Select(result => Format.Visible(Path.GetFileName(result.Path)) + (result.Problem is { } problem ? ": " + problem : string.Empty));
            await _ui.Dialogs.TellInAsync(_ui.Window, L.Get("Delete"), L.Get("LocalDeleteFailed") + "\n" + string.Join('\n', lines));
        }

        var homeless = entries.FindAll(entry => results.Any(result => result.Path == entry.FullPath && result.Result == TrashResult.NoTrash));
        var names = string.Join(", ", homeless.Take(5).Select(entry => entry.DisplayName)) + (homeless.Count > 5 ? " …" : string.Empty);
        if (homeless.Count > 0 && await _ui.Dialogs.ConfirmInAsync(_ui.Window, Title(homeless), L.Get("LocalNoTrashText", names), L.Get("DeleteForever")))
        {
            await Local.DeleteForeverAsync(homeless);
        }
    }

    // Gemerkt wird der Ordner beim Loslassen; gefragt wird erst danach.
    private void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!Local.IsFolder || _ui.Dropped(e) is not { } paths)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        var folder = Local.CurrentPath;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _ui.Run(async () =>
        {
            if (await _ui.UsableAsync(paths) is { } usable)
            {
                await CopyHereAsync(usable, folder);
            }
        }));
    }

    // Gibt es dort schon etwas mit dem Namen, entscheidet der Benutzer: überschreiben, auslassen oder gar nicht.
    private async Task CopyHereAsync(IReadOnlyList<string> paths, string folder)
    {
        var replace = false;
        if (LocalBrowserViewModel.ExistingIn(paths, folder) is { Count: > 0 } existing)
        {
            var names = string.Join(", ", existing.Take(5).Select(Format.Visible)) + (existing.Count > 5 ? " …" : string.Empty);
            if (await _ui.Dialogs.ChooseAsync(_ui.Window, L.Get("OverwriteTitle"), L.Get("OverwriteLocalText", names), L.Get("Overwrite"), L.Get("ArrangeSkip")) is not { } answer)
            {
                return;
            }

            replace = answer;
        }

        await Local.CopyInAsync(paths, folder, replace);
    }

    private Task CopyPathsAsync()
        => Selected.FindAll(entry => !entry.IsDrive) is { Count: > 0 } entries
            ? _ui.SetClipboard(string.Join('\n', entries.Select(entry => PathLink.Plain(entry.FullPath))))
            : Task.CompletedTask;
}
