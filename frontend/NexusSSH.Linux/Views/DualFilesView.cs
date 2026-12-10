using Avalonia.Automation;
using Avalonia.Controls;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Settings;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Views;

/// <summary>
/// „Zwei Spalten“: links ein Ordner dieses Rechners, rechts der Dateibrowser des Servers – an der Stelle des Terminals, das darunter
/// weiterläuft. Rechts steht dieselbe Ansicht wie in der schmalen Leiste, nur ohne „Bereich ausblenden“.
/// </summary>
public sealed class DualFilesView : UserControl
{
    internal DualFilesView(FilesUi ui)
    {
        Local = new LocalBrowserView(ui) { Name = "LocalPane" };
        Remote = new SftpBrowserView(ui) { Name = "DualRemotePane", Embedded = true };
        Local.RemoteSelection = () => Remote.SelectedEntries;
        var columns = new Grid { ColumnDefinitions = new("*,Auto,*") };
        columns.ColumnDefinitions[0].MinWidth = AppSettings.MinPaneSize;
        columns.ColumnDefinitions[2].MinWidth = AppSettings.MinPaneSize;
        var splitter = new PaneSplitter
        {
            Name = "DualSplitter",
            Width = 4,
            ResizeDirection = GridResizeDirection.Columns,
        };
        AutomationProperties.SetName(splitter, L.Get("ResizeDualFiles"));
        splitter.Stepped += delta =>
        {
            var left = columns.ColumnDefinitions[0].ActualWidth;
            var right = columns.ColumnDefinitions[2].ActualWidth;
            var total = left + right;
            if (total <= 0)
            {
                return;
            }

            var min = Math.Min(AppSettings.MinPaneSize, total / 2);
            var next = Math.Clamp(left + delta, min, total - min);
            columns.ColumnDefinitions[0].Width = new GridLength(next, GridUnitType.Star);
            columns.ColumnDefinitions[2].Width = new GridLength(total - next, GridUnitType.Star);
        };
        splitter.ResetRequested += () =>
        {
            columns.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            columns.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
        };
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(Remote, 2);
        columns.Children.Add(Local);
        columns.Children.Add(splitter);
        columns.Children.Add(Remote);
        Content = columns;
    }

    internal LocalBrowserView Local { get; }

    internal SftpBrowserView Remote { get; }

    /// <summary>Setzt den Fokus in die Liste des Servers, sonst in die lokale.</summary>
    internal bool FocusList() => Remote.FocusList() || Local.FocusList();

    internal void Release()
    {
        Local.Release();
        Remote.Release();
    }
}
