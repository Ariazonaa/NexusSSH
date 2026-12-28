using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Views;

/// <summary>Die Namen der Knöpfe in den Zeilen: Mit Tab erreicht, liest eine Sprachausgabe nur den Knopf, nicht die Zeile.</summary>
internal static class BottomLooks
{
    public static FuncValueConverter<string?, string> CancelName { get; } = new(file => $"{L.Get("CancelTransfer")}: {Format.Visible(file ?? string.Empty)}");

    public static FuncValueConverter<string?, string> RetryName { get; } = new(file => $"{L.Get("RetryTransfer")}: {Format.Visible(file ?? string.Empty)}");

    public static FuncValueConverter<string?, string> MoreName { get; } = new(file => $"{L.Get("MoreActions")}: {Format.Visible(file ?? string.Empty)}");

    public static FuncValueConverter<string?, string> CancelDeletionName { get; } = new(name => $"{L.Get("CancelDeletion")}: {Format.Visible(name ?? string.Empty)}");

    public static FuncValueConverter<string?, string> ProgressName { get; } = new(file => L.Get("TransferProgressName", Format.Visible(file ?? string.Empty)));

    /// <summary>
    /// Der Name einer Zeile der Transfers für eine Sprachausgabe: Datei, Server und Zustand. Während er läuft, ohne Prozent – sonst
    /// änderte sich der Name mit jedem, und die Sprachausgabe läse jedes vor; wie weit er ist, sagt der Balken der Zeile.
    /// </summary>
    public static string TransferName(TransferItemViewModel item)
    {
        var state = !item.IsRunning ? item.StatusText : item.IsUpload ? L.Get("TransferRunningUpload") : L.Get("TransferRunningDownload");
        return $"{Format.Visible(item.FileName)}, {Format.Visible(item.Server)}, {state}";
    }
}

/// <summary>
/// Der untere Bereich. Welcher Reiter gewählt ist, meldet er der Shell (<see cref="ShellViewModel.BottomTab"/>), damit „Transfers n“ und
/// „Probleme n“ unten wissen, ob sie ihn zeigen oder ausblenden. Was hier den Fokus hat und verschwindet (eine Zeile, die geht), gibt ihn
/// vorher an eine Stelle, die bleibt – läge er auch nur kurz nirgends, nähme ihn das Terminal.
/// </summary>
public sealed partial class BottomPanelView : UserControl
{
    // Die Suche über alle Terminals beginnt erst, wenn der Benutzer kurz innehält.
    internal static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(250);

    private readonly ShellViewModel _shell;
    private readonly DispatcherTimer _searchDelay;
    private readonly Dictionary<BottomTab, (ToggleButton Tab, Control Pane)> _tabs;
    private bool _choosing;

    internal BottomPanelView(ShellViewModel shell)
    {
        _shell = shell;
        DataContext = shell;
        InitializeComponent();
        _tabs = new()
        {
            [BottomTab.Output] = (OutputTab, OutputList),
            [BottomTab.Transfers] = (TransfersTab, TransfersPane),
            [BottomTab.Problems] = (ProblemsTab, ProblemsPane),
            [BottomTab.Search] = (SearchTab, SearchPane),
            [BottomTab.History] = (HistoryTab, HistoryPane),
            [BottomTab.Follow] = (FollowTab, FollowPane),
        };
        foreach (var (tab, (button, _)) in _tabs)
        {
            button.IsCheckedChanged += (_, _) =>
            {
                if (!_choosing && button.IsChecked == true)
                {
                    Choose(tab);
                }
                else if (!_choosing)
                {
                    ShowTab();
                }
            };
        }

        _searchDelay = new DispatcherTimer { Interval = SearchDelay };
        _searchDelay.Tick += (_, _) => SearchAll();
        BottomSearchBox.TextChanged += (_, _) =>
        {
            _searchDelay.Stop();
            _searchDelay.Start();
        };
        BottomSearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                SearchAll();
                e.Handled = true;
            }
        };
        SearchList.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space && SearchList.SelectedItem is SearchHit hit)
            {
                _shell.Search.Reveal(hit);
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        SearchList.Tapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is SearchHit hit)
            {
                _shell.Search.Reveal(hit);
            }
        };

        PauseAllButton.Click += (_, _) => _shell.Transfers.PauseAll();
        ResumeAllButton.Click += (_, _) => _shell.Transfers.ResumeAll();
        ClearButton.Click += (_, _) => Clear();
        HideButton.Click += (_, _) => _shell.IsBottomPanelVisible = false;
        FollowClearButton.Click += (_, _) => _shell.Follow.Clear();
        FollowStopButton.Click += (_, _) => _shell.Follow.Stop();

        // Die Knöpfe in den Zeilen der Transfers und Löschvorgänge.
        TransfersPane.AddHandler(Button.ClickEvent, OnRowButton);

        // Listen, deren Zeilen gehen (Fertige entfernt, Probleme geleert, neue Treffer): Der Fokus bleibt im Bereich.
        foreach (var list in new ListBox[] { OutputList, TransfersList, ProblemsList, SearchList, HistoryList })
        {
            var keep = list;
            list.ContainerClearing += (_, e) =>
            {
                if (e.Container.IsKeyboardFocusWithin)
                {
                    keep.Focus();
                }
            };
            if (list != TransfersList)
            {
                list.ContainerPrepared += (_, e) => AutomationProperties.SetName(e.Container, Format.Visible(e.Container.DataContext?.ToString() ?? string.Empty));
            }
        }

        // Eine Zeile der Transfers ändert ihren Zustand, solange sie steht: Ihr Name folgt ihm nach jedem Abgleich (ShowTransfers).
        TransfersList.ContainerPrepared += (_, e) => ShowTransfer(e.Container, announce: false);

        DeletionsList.ContainerClearing += (_, e) =>
        {
            if (e.Container.IsKeyboardFocusWithin)
            {
                TransfersList.Focus();
            }
        };

        // Abbrechen, Wiederholen, „⋯“ und „Löschen abbrechen“ blenden sich aus, wenn sie getan haben (oder der Transfer fertig ist).
        FocusRescue.Watch(this, () =>
        {
            if (!(Tab == BottomTab.Transfers && TransfersList.IsEffectivelyVisible && TransfersList.Focus()))
            {
                _tabs[Tab].Tab.Focus();
            }
        });
        _shell.Output.CollectionChanged += OnOutputChanged;
        _shell.Problems.CollectionChanged += OnProblemsChanged;
        _shell.History.CollectionChanged += OnHistoryChanged;
        _shell.Transfers.Synced += ShowButtons;
        _shell.Transfers.Synced += ShowTransfers;
        _shell.Transfers.UploadsAdded += OnUploadsAdded;
        _shell.PropertyChanged += OnShellChanged;
        _shell.Transfers.Deletions.CollectionChanged += OnDeletionsChanged;
        _shell.Follow.LinesChanged += ShowFollowed;
        _shell.Follow.PropertyChanged += OnFollowChanged;
        _shell.UiRequested += OnUiRequested;
        Choose(_shell.BottomTab);
        ShowLists();
    }

    /// <summary>Der gewählte Reiter.</summary>
    internal BottomTab Tab { get; private set; }

    /// <summary>Gibt dem aktiven Reiter den Fokus: Was ihn hier hatte, verschwindet gleich.</summary>
    internal Action FocusTabs { get; set; } = () => { };

    /// <summary>Setzt den Fokus in den gewählten Reiter.</summary>
    internal bool FocusTab() => IsEffectivelyVisible && _tabs[Tab].Tab.Focus(NavigationMethod.Directional);

    internal void Release()
    {
        _searchDelay.Stop();
        _shell.Output.CollectionChanged -= OnOutputChanged;
        _shell.Problems.CollectionChanged -= OnProblemsChanged;
        _shell.History.CollectionChanged -= OnHistoryChanged;
        _shell.Transfers.Synced -= ShowButtons;
        _shell.Transfers.Synced -= ShowTransfers;
        _shell.Transfers.UploadsAdded -= OnUploadsAdded;
        _shell.PropertyChanged -= OnShellChanged;
        _shell.Transfers.Deletions.CollectionChanged -= OnDeletionsChanged;
        _shell.Follow.LinesChanged -= ShowFollowed;
        _shell.Follow.PropertyChanged -= OnFollowChanged;
        _shell.UiRequested -= OnUiRequested;
    }

    // Was eine Sprachausgabe an der Zeile liest: Datei, Server und Zustand (BottomLooks.TransferName); warum er scheiterte, in der
    // Beschreibung. Ein neuer Zustand wird gemeldet, ein neues Prozent nicht – das meldet der Balken der Zeile selbst.
    // Nach dem Abgleich, nicht bei jeder Eigenschaft: Mitten darin stünde noch der alte Zustand neben dem neuen Text. Gemeldet wird nur
    // ein neuer Zustand derselben Zeile – nicht, wenn ein Behälter eine andere Zeile bekommt (er trüge noch den Namen der vorigen).
    private void ShowTransfer(Control row, bool announce = true)
    {
        if (row.DataContext is not TransferItemViewModel item)
        {
            return;
        }

        var before = AutomationProperties.GetName(row);
        AutomationProperties.SetName(row, BottomLooks.TransferName(item));
        AutomationProperties.SetHelpText(row, item.DetailText);
        if (announce && before is not null && before != AutomationProperties.GetName(row))
        {
            Spoken.NameChanged(row, before);
        }
    }

    private void ShowTransfers()
    {
        foreach (var row in TransfersList.GetRealizedContainers())
        {
            ShowTransfer(row);
        }
    }

    // Die oberste Zeile der neuen Uploads, solange die Liste noch nicht dorthin geblättert hat.
    private TransferItemViewModel? _newUpload;

    // Mehrere Dateien auf einmal melden sich einzeln, bevor die Schleife weiterläuft: Es gilt die erste.
    private bool _collectingUploads;

    private void OnUploadsAdded(TransferItemViewModel first)
    {
        if (!_collectingUploads)
        {
            (_newUpload, _collectingUploads) = (first, true);
            ShowNewUpload();
        }
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.IsBottomPanelVisible) or nameof(ShellViewModel.ShowsBottom))
        {
            ShowNewUpload();
        }
    }

    // Blättert zu den neuen Uploads: die erste ihrer Zeilen nach oben, die übrigen darunter. Sind die Transfers gerade nicht zu
    // sehen, wartet das, bis sie es sind – der Reiter wechselt dafür nicht von selbst. Später in der Schleife: Neue Zeilen und ein
    // eben eingeblendeter Bereich sind dann ausgemessen. Erst ans Ende, dann zur Zeile: So steht sie oben statt am unteren Rand.
    private void ShowNewUpload()
    {
        if (_newUpload is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            _collectingUploads = false;
            if (_newUpload is not { } first || !_shell.ShowsBottom || !TransfersList.IsEffectivelyVisible)
            {
                return;
            }

            _newUpload = null;
            var at = _shell.Transfers.Items.IndexOf(first);
            if (at >= 0)
            {
                TransfersList.ScrollIntoView(_shell.Transfers.Items.Count - 1);
                TransfersList.UpdateLayout();
                TransfersList.ScrollIntoView(at);
            }
        }, DispatcherPriority.Background);
    }

    // Die Zeile unten und Befehle wählen den Reiter; der Bereich ist dann schon eingeblendet. Den Fokus nimmt das niemandem.
    private void OnUiRequested(UiRequest request)
    {
        if (request == UiRequest.ShowTransfers)
        {
            Choose(BottomTab.Transfers);
        }
        else if (request == UiRequest.ShowProblems)
        {
            Choose(BottomTab.Problems);
        }
    }

    // Ein neues Mitlesen holt seinen Reiter nach vorn.
    private void OnFollowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileFollowViewModel.Title) && _shell.Follow.Title.Length > 0)
        {
            Choose(BottomTab.Follow);
        }
    }

    internal void Choose(BottomTab tab)
    {
        var had = _tabs[Tab].Pane.IsKeyboardFocusWithin;
        Tab = tab;
        _shell.BottomTab = tab;
        _choosing = true;
        try
        {
            foreach (var (other, (button, pane)) in _tabs)
            {
                button.IsChecked = other == tab;
                pane.IsVisible = other == tab;
            }
        }
        finally
        {
            _choosing = false;
        }

        // Was den Fokus hatte, ist jetzt ausgeblendet: Er geht an den Reiter, der jetzt gilt.
        if (had && !_tabs[tab].Pane.IsKeyboardFocusWithin)
        {
            _tabs[tab].Tab.Focus();
        }

        var clear = tab switch
        {
            BottomTab.Problems => L.Get("ClearProblems"),
            BottomTab.History => L.Get("ClearHistory"),
            BottomTab.Transfers => L.Get("ClearFinished"),
            _ => null,
        };
        ClearButton.IsVisible = clear is not null;
        ShowNewUpload();
        ClearButton.Content = clear;
        AutomationProperties.SetName(ClearButton, clear);
        ShowButtons();
    }

    // Ein Reiter lässt sich nicht abwählen: Einer zeigt immer etwas.
    private void ShowTab() => Choose(Tab);

    private void Clear()
    {
        switch (Tab)
        {
            case BottomTab.Problems:
                _shell.ClearProblems();
                break;
            case BottomTab.History:
                _shell.ClearHistory();
                break;
            default:
                _shell.Transfers.ClearFinished();
                break;
        }
    }

    // „Alle anhalten“ und „Alle fortsetzen“ stehen nur da, wenn es dafür etwas gibt.
    private void ShowButtons()
    {
        var transfers = Tab == BottomTab.Transfers;
        Hide(PauseAllButton, !(transfers && _shell.Transfers.CanPauseAll));
        Hide(ResumeAllButton, !(transfers && _shell.Transfers.CanResumeAll));
        DeletionsList.IsVisible = _shell.Transfers.Deletions.Count > 0;
    }

    // Ein Knopf mit dem Fokus, der verschwindet, gibt ihn vorher dem Reiter.
    private void Hide(Control control, bool hidden)
    {
        if (hidden && control.IsKeyboardFocusWithin)
        {
            _tabs[Tab].Tab.Focus();
        }

        control.IsVisible = !hidden;
    }

    private void OnDeletionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ShowButtons();

    private void OnRowButton(object? sender, RoutedEventArgs e)
    {
        switch (e.Source)
        {
            case Button { Tag: DeletionViewModel deletion }:
                _shell.Transfers.Cancel(deletion);
                break;
            case Button { Tag: TransferItemViewModel transfer } button when button.Classes.Contains("cancel"):
                _shell.Transfers.Cancel(transfer);
                break;
            case Button { Tag: TransferItemViewModel transfer } button when button.Classes.Contains("retry"):
                _shell.Transfers.Retry(transfer);
                break;
            case Button { Tag: TransferItemViewModel transfer } button when button.Classes.Contains("more"):
                ShowTransferMenu(transfer, button);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    // Je Zeile: anhalten, in der Warteschlange umstellen, abbrechen – aus dem, was der Transfer gerade kann.
    private void ShowTransferMenu(TransferItemViewModel transfer, Button at) => CommandMenus.Show(TransferMenu(transfer), at, () => _tabs[Tab].Tab.Focus());

    /// <summary>Das Menü einer Zeile der Transfers, wie es gerade aussähe; der Selbsttest baut es auch.</summary>
    internal MenuFlyout TransferMenu(TransferItemViewModel transfer)
    {
        MenuItem Item(string text, bool enabled, Action run)
        {
            var item = CommandMenus.Item(text, string.Empty, run);
            item.IsEnabled = enabled;
            return item;
        }

        var menu = new MenuFlyout();
        menu.Items.Add(Item(L.Get("TransferPause"), transfer.CanCancel, () => _shell.Transfers.Pause(transfer)));
        if (transfer.IsWaiting)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Item(L.Get("TransferMoveFirst"), transfer.CanMoveUp, () => _shell.Transfers.Move(transfer, QueueMove.First)));
            menu.Items.Add(Item(L.Get("TransferMoveUp"), transfer.CanMoveUp, () => _shell.Transfers.Move(transfer, QueueMove.Up)));
            menu.Items.Add(Item(L.Get("TransferMoveDown"), transfer.CanMoveDown, () => _shell.Transfers.Move(transfer, QueueMove.Down)));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(Item(L.Get("CancelTransfer"), transfer.CanCancel, () => _shell.Transfers.Cancel(transfer)));
        return menu;
    }

    private void SearchAll()
    {
        _searchDelay.Stop();
        _shell.Search.ListQuery = BottomSearchBox.Text ?? string.Empty;
        _shell.Search.SearchAll();
    }

    private void OnOutputChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Neue Zeilen sind zu sehen, ohne dass man rollt.
        if (e.Action == NotifyCollectionChangedAction.Add && _shell.Output.Count > 0 && Tab == BottomTab.Output && IsEffectivelyVisible)
        {
            OutputList.ScrollIntoView(_shell.Output.Count - 1);
        }
    }

    private void OnProblemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ShowLists();

    private void OnHistoryChanged(object? sender, NotifyCollectionChangedEventArgs e) => ShowLists();

    private void ShowLists()
    {
        var problems = _shell.Problems.Count > 0;
        if (!problems && ProblemsList.IsKeyboardFocusWithin)
        {
            ProblemsTab.Focus();
        }

        (NoProblemsText.IsVisible, ProblemsList.IsVisible) = (!problems, problems);
        var history = _shell.History.Count > 0;
        if (!history && HistoryList.IsKeyboardFocusWithin)
        {
            HistoryTab.Focus();
        }

        (NoHistoryText.IsVisible, HistoryList.IsVisible) = (!history, history);
    }

    // Neue Zeilen werden angehängt; hat sich mehr geändert (Filter, Kürzen, Leeren), entsteht alles neu. Jede Zeile ist ein Run aus
    // reinem Text – was der Server schreibt, wird nie als Markup gelesen.
    private void ShowFollowed(bool appended)
    {
        var atEnd = FollowScroll.Offset.Y >= FollowScroll.Extent.Height - FollowScroll.Viewport.Height - 24;
        FollowText.Inlines ??= [];
        if (!appended)
        {
            FollowText.Inlines.Clear();
            Append(_shell.Follow.Shown);
        }
        else
        {
            Append(_shell.Follow.Added);
        }

        if (atEnd)
        {
            FollowScroll.ScrollToEnd();
        }
    }

    private void Append(IReadOnlyList<FollowLine> lines)
    {
        foreach (var line in lines)
        {
            var run = new Run(Format.Visible(line.Text) + "\n");
            // Hervorgehoben ist fett und unterstrichen: Eine eigene Farbe stünde nicht auf jeder Fläche jedes Themas lesbar.
            if (line.Highlighted)
            {
                run.FontWeight = FontWeight.Bold;
                run.TextDecorations = TextDecorations.Underline;
            }

            FollowText.Inlines!.Add(run);
        }
    }
}
