using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Zeigt die Einzelheiten der Sitzung, die <see cref="ShellViewModel.Details"/> nennt. Die Werte setzt der Code, nicht eine Bindung: Die Seite
/// gibt es auch ohne Sitzung, und dann klagte jede Bindung über einen leeren Pfad. Eine Messung ändert viele Werte nacheinander; gezeigt
/// wird einmal danach.
/// </summary>
public sealed partial class ServerDetailsView : UserControl
{
    private readonly ShellViewModel _shell;
    private SessionViewModel? _session;
    private bool _showing;

    internal ServerDetailsView(ShellViewModel shell)
    {
        _shell = shell;
        InitializeComponent();
        DetailsCloseButton.Click += (_, _) => _shell.CloseDetails();
        DetailsLogsButton.Click += (_, _) => _shell.RunCommand("server.logs");
        LoadHistoryButton.Click += (_, _) => _shell.RunCommand("server.loadHistory");
        MeasureButton.Click += (_, _) => _ = _session?.MeasureLatencyAsync();
        TraceButton.Click += (_, _) => _shell.TraceRoute(_session);
        TunnelsList.ItemsSource = _shell.SessionTunnels;
        TunnelsList.AddHandler(ToggleButton.IsCheckedChangedEvent, OnTunnelToggled);
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Bubble);

        // Was den Fokus hat und verschwindet (die Protokolle gibt es nicht mehr, ein Tunnel fällt weg), gibt ihn an „Schließen“.
        FocusRescue.Watch(this, () => DetailsCloseButton.Focus());
        _shell.PropertyChanged += OnShellChanged;
        Watch();
    }

    /// <summary>Geht die Seite auf, bekommt „Schließen“ den Fokus – von dort führt Tab durch die Seite.</summary>
    internal void FocusFirst() => DetailsCloseButton.Focus();

    internal void Release()
    {
        _shell.PropertyChanged -= OnShellChanged;
        Unwatch();
        _session = null;
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.Details):
                Watch();
                break;

            case nameof(ShellViewModel.HasSessionTunnels):
                Later();
                break;
        }
    }

    private void Unwatch()
    {
        _session?.PropertyChanged -= OnSessionChanged;
        _session?.Inspector.PropertyChanged -= OnSessionChanged;
    }

    private void Watch()
    {
        Unwatch();
        _session = _shell.Details;
        _session?.PropertyChanged += OnSessionChanged;
        _session?.Inspector.PropertyChanged += OnSessionChanged;
        Show();
        DetailsScroll.Offset = default;
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e) => Later();

    // Eine Messung setzt viele Werte nacheinander: gezeigt wird einmal, wenn sie fertig ist.
    private void Later()
    {
        if (_showing)
        {
            return;
        }

        _showing = true;
        Dispatcher.UIThread.Post(Show, DispatcherPriority.Background);
    }

    /// <summary>Zeigt, was die Sitzung gerade weiß.</summary>
    internal void Show()
    {
        _showing = false;
        if (_session is not { } session)
        {
            CoresList.ItemsSource = DisksList.ItemsSource = InterfacesList.ItemsSource = DiskIoList.ItemsSource = null;
            return;
        }

        var inspector = session.Inspector;
        DetailsTitleText.Text = L.Get("ServerDetailsTitle", Format.Visible(session.Profile.Name));
        DetailsDot.Classes.Set("online", inspector.IsOnline);
        DetailsStatusText.Text = Format.Visible(inspector.StatusText);
        DetailsLogsButton.IsVisible = _shell.CanShowLogs;

        MetricsGrid.IsVisible = MeasuredPanel.IsVisible = inspector.HasMetrics;
        Text(CpuValue, inspector.CpuText);
        Text(MemoryValue, inspector.MemoryText);
        Text(DiskValue, inspector.DiskText);
        Text(NetworkValue, inspector.NetworkText);
        LoadLabel.IsVisible = LoadValue.IsVisible = inspector.HasLoad;
        Text(LoadValue, inspector.LoadText);
        Text(SystemValue, string.Join(" · ", new[] { inspector.OsName, inspector.UptimeSinceText }.Where(part => part.Length > 0)));
        MeasuringPanel.IsVisible = inspector.IsMeasuring;
        UnavailableValue.IsVisible = inspector.IsUnavailable;
        UnavailableValue.Text = Format.Visible(inspector.UnavailableText);

        CpuPanel.IsVisible = inspector.HasCpuDetails;
        Shown(SplitValue, inspector.SplitText);
        CoresList.IsVisible = inspector.HasCores;
        Items(CoresList, inspector.Cores);
        AutomationProperties.SetName(CoresList, inspector.CoresText);
        Shown(MemorySplitValue, inspector.MemorySplitText);
        Shown(SwapValue, inspector.SwapText);
        DisksPanel.IsVisible = inspector.HasDisks;
        Items(DisksList, inspector.Disks);

        Shown(MachineValue, inspector.MachineText, MachinePanel);
        Shown(ProcessorValue, inspector.ProcessorText, ProcessorPanel);
        Shown(VirtualizationValue, inspector.VirtualizationText, VirtualizationPanel);
        Shown(ClockValue, inspector.ClockText, ClockPanel);
        InterfacesPanel.IsVisible = inspector.HasInterfaces;
        Items(InterfacesList, inspector.Interfaces);
        DiskIoPanel.IsVisible = inspector.HasDiskIo;
        Text(DiskIoValue, inspector.DiskIoText);
        DiskIoLine.Points = ServerLooks.Sparkline(inspector.DiskIoHistory);
        DiskIoList.IsVisible = inspector.HasDiskIoDevices;
        Items(DiskIoList, inspector.DiskIoDevices);

        TunnelsPanel.IsVisible = _shell.HasSessionTunnels;
        Text(HostValue, session.Profile.Address);
        Text(LatencyValue, session.LatencyText);
        Shown(GroupValue, session.Profile.Group, GroupPanel);
        Shown(NotesValue, session.Profile.Notes, NotesPanel, multiline: true);
    }

    // Eine Zeile bleibt eine Zeile; nur die Notiz des Benutzers darf mehrere haben.
    private static void Text(SelectableTextBlock block, string text, bool multiline = false)
    {
        var shown = multiline ? Format.VisibleText(text) : Format.Visible(text);
        if (block.Text != shown)
        {
            block.Text = shown;
        }
    }

    // Ein Wert, den es nur gibt, wenn der Server ihn nennt: Ohne ihn verschwindet er samt seiner Beschriftung.
    private static void Shown(SelectableTextBlock block, string text, Control? around = null, bool multiline = false)
    {
        Text(block, text, multiline);
        (around ?? block).IsVisible = text.Length > 0;
    }

    // Eine neue Liste kommt mit jeder Messung; eine, die schon gezeigt wird, nicht noch einmal.
    private static void Items(ItemsControl list, System.Collections.IEnumerable items)
    {
        if (!ReferenceEquals(list.ItemsSource, items))
        {
            list.ItemsSource = items;
        }
    }

    // Ein Schalter hat sich bewegt – vom Benutzer oder weil die Liste seine Zeile gerade neu belegt. Erst nachsehen, wenn alles gebunden ist:
    // Stimmen Schalter und Tunnel dann überein, war es die Liste (wie unter Windows, TunnelActions.Toggled).
    private void OnTunnelToggled(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not ToggleSwitch toggle)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (toggle.DataContext is TunnelRow row && toggle.IsChecked != row.IsListening && !_shell.SwitchTunnel(row, toggle.IsChecked == true))
            {
                toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, row.IsListening);
            }
        });
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (!e.Handled && e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            _shell.CloseDetails();
            e.Handled = true;
        }
    }
}
