using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Views;

/// <summary>Was die Zeile unten aus Zahlen macht.</summary>
internal static class StatusLooks
{
    /// <summary>Breite des Balkens (40 Punkte) zu einem Anteil in Prozent.</summary>
    public static FuncValueConverter<double, double> BarWidth { get; } = new(percent => double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) * 0.4 : 0);
}

/// <summary>
/// Die Zeile unten: Auslastung, Transfers, Probleme. „Transfers n“ und „Probleme n“ blenden den unteren Bereich mit ihrem Reiter ein –
/// oder aus, wenn er ihn gerade zeigt.
/// </summary>
public sealed partial class StatusRowView : UserControl
{
    private readonly ShellViewModel _shell;
    private ServerInspectorViewModel? _inspector;

    internal StatusRowView(ShellViewModel shell)
    {
        _shell = shell;
        DataContext = shell;
        InitializeComponent();
        DetailsPill.Click += (_, _) => _shell.ShowDetails();
        TransfersPill.Click += (_, _) => _shell.ToggleTransfers();
        ProblemsPill.Click += (_, _) => _shell.ToggleProblems();
        _shell.PropertyChanged += OnShellChanged;
        _shell.Transfers.Badge.PropertyChanged += OnBadgeChanged;
        Watch();
        ShowBadge(announce: false);
        ShowProblemCount();
    }

    internal void Release()
    {
        _shell.PropertyChanged -= OnShellChanged;
        _shell.Transfers.Badge.PropertyChanged -= OnBadgeChanged;
        _inspector?.PropertyChanged -= OnInspectorChanged;
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.ActiveSession):
                Watch();
                break;

            case nameof(ShellViewModel.ShowsMonitorBar) or nameof(ShellViewModel.MonitorBar):
                ShowMonitor();
                break;

            case nameof(ShellViewModel.ProblemCount):
                ShowProblemCount();
                break;
        }
    }

    private void Watch()
    {
        _inspector?.PropertyChanged -= OnInspectorChanged;
        _inspector = _shell.ActiveSession?.Inspector;
        _inspector?.PropertyChanged += OnInspectorChanged;
        ShowMonitor();
    }

    private void OnInspectorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ServerInspectorViewModel.HasMetrics) or nameof(ServerInspectorViewModel.IsUnavailable) or nameof(ServerInspectorViewModel.UnavailableText))
        {
            ShowMonitor();
        }
    }

    // Werte, wenn es welche gibt; sonst „Messe …“ oder warum es keine gibt.
    private void ShowMonitor()
    {
        var measuring = _shell is { ShowsMonitorBar: true, MonitorBar: true } && _inspector is not null;
        MonitorValues.IsVisible = measuring && _inspector!.HasMetrics;
        MonitorWaiting.IsVisible = measuring && !_inspector!.HasMetrics;
        MonitorWaiting.Text = _inspector is { IsUnavailable: true } ? Format.Visible(_inspector.UnavailableText) : L.Get("InspectorMeasuring");
    }

    private void ShowProblemCount()
    {
        ProblemsNumber.Text = _shell.ProblemCount.ToString(L.Culture);
        AutomationProperties.SetName(ProblemsPill, $"{L.Get("Problems")} {ProblemsNumber.Text}");
    }

    private void OnBadgeChanged(object? sender, PropertyChangedEventArgs e) => ShowBadge(announce: e.PropertyName == nameof(TransferBadge.Kind));

    // Farben nach dem Zustand der Pille; eine Sprachausgabe hört nur den Wechsel (Beginn, fertig, gescheitert), nicht jedes Prozent.
    private void ShowBadge(bool announce)
    {
        var badge = _shell.Transfers.Badge;
        var before = AutomationProperties.GetName(TransfersPill);
        TransfersText.Text = Format.Visible(badge.Text);
        TransfersNumber.Text = badge.Number;
        TransfersNumber.IsVisible = badge.HasNumber;
        TransfersProgress.IsVisible = badge.ShowsProgress;
        TransfersProgress.IsIndeterminate = badge.IsIndeterminate;
        TransfersProgress.Value = badge.Percent;
        ToolTip.SetTip(TransfersPill, Format.Visible(badge.ToolTip));
        AutomationProperties.SetName(TransfersPill, Format.Visible(badge.Name));
        foreach (var kind in new[] { "running", "paused", "done", "failed" })
        {
            TransfersPill.Classes.Set(kind, string.Equals(kind, badge.Kind.ToString(), StringComparison.OrdinalIgnoreCase));
        }

        if (announce)
        {
            Spoken.NameChanged(TransfersPill, before);
        }
    }
}
