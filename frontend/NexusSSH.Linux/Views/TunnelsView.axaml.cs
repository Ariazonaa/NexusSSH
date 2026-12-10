using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Views;

/// <summary>Alle Tunnel aller Server; anlegen, ändern, löschen und schalten. Lauschen und weiterreichen tut allein der Kern.</summary>
public sealed partial class TunnelsView : UserControl
{
    private readonly ShellViewModel _shell;
    private readonly DialogService _dialogs;

    internal TunnelsView(ShellViewModel shell, DialogService dialogs)
    {
        InitializeComponent();
        (_shell, _dialogs) = (shell, dialogs);
        DataContext = shell;
        AddTunnelButton.Click += (_, _) => _ = AfterAsync(EditAsync(shell.ActiveSession?.Profile, null));
        AddHandler(Button.ClickEvent, OnClicked);
        AddHandler(ToggleButton.IsCheckedChangedEvent, OnSwitched);
        ManagePages.KeepFocus(this, TunnelList, () => FocusFirst());
        shell.Tunnels.CollectionChanged += OnTunnelsChanged;
        shell.PropertyChanged += OnShellChanged;
        ShowEmpty();
    }

    // Nach dem Dialog steht der Fokus wieder auf der Seite – auch, wenn die Zeile fort ist, aus der er kam.
    private async Task AfterAsync(Task dialog)
    {
        try
        {
            await dialog;
        }
        finally
        {
            ManagePages.Refocus(this, FocusFirst);
        }
    }

    /// <summary>
    /// Der Fokus beim Öffnen und wenn, was ihn hatte, verschwand: „Tunnel hinzufügen“, sonst „⋯“ des ersten Tunnels – nie der Schalter, auf
    /// dem eine Taste gleich etwas täte.
    /// </summary>
    internal bool FocusFirst()
        => ManagePages.FocusFirst(this, AddTunnelButton, TunnelList.ContainerFromIndex(0) is Control first ? Named(first, "TunnelMore") : null);

    internal void Release()
    {
        _shell.Tunnels.CollectionChanged -= OnTunnelsChanged;
        _shell.PropertyChanged -= OnShellChanged;
    }

    /// <summary>Das Menü „⋯“ eines Tunnels; der Selbsttest baut es auch.</summary>
    internal MenuFlyout Menu(TunnelRow row)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(CommandMenus.Item(L.Get("TunnelEdit"), string.Empty, () => _ = AfterAsync(EditAsync(row.Profile, row))));
        menu.Items.Add(CommandMenus.Item(L.Get("TunnelDelete"), string.Empty, () => _ = AfterAsync(DeleteAsync(row))));
        return menu;
    }

    private static Control? Named(Control row, string name)
        => row.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name);

    private void OnTunnelsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ShowEmpty();

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.TunnelServers))
        {
            ShowEmpty();
        }
    }

    // Ohne Tunnel steht da, wozu sie gut sind – und ohne Server, dass es erst einen braucht.
    private void ShowEmpty()
    {
        var servers = _shell.TunnelServers.Count > 0;
        TunnelsEmptyText.Text = servers ? L.Get("TunnelsEmpty") : L.Get("TunnelsNoServers");
        TunnelsEmptyText.IsVisible = _shell.Tunnels.Count == 0;
        TunnelList.IsVisible = _shell.Tunnels.Count > 0;
        AddTunnelButton.IsEnabled = servers;
    }

    private void OnClicked(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { Name: "TunnelMore", Tag: TunnelRow row } more)
        {
            CommandMenus.Show(Menu(row), more, () => FocusFirst());
            e.Handled = true;
        }
    }

    // Der Schalter zeigt, was ist – und was er tun soll, geht als Bitte an die Verbindung. Kommt sie nicht zustande, springt er zurück.
    // Erst nachsehen, wenn alles gebunden ist: Bewegt hat ihn dann vielleicht die Liste, die eine Zeile neu belegt, nicht der Benutzer.
    private void OnSwitched(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not CheckBox { Name: "TunnelSwitch" } box)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (box.Tag is TunnelRow row && box.IsChecked != row.IsListening && !_shell.SwitchTunnel(row, box.IsChecked == true))
            {
                box.SetCurrentValue(ToggleButton.IsCheckedProperty, row.IsListening);
            }
        });
    }

    /// <summary>Legt einen Tunnel an (<paramref name="row"/> <c>null</c>) oder ändert einen.</summary>
    internal async Task EditAsync(ServerProfile? server, TunnelRow? row)
    {
        if (ManagePages.Owner(this) is not { } window
            || await _dialogs.EditTunnelAsync(window, _shell.TunnelServers, row?.Profile ?? server, row?.Tunnel) is not { } answer)
        {
            return;
        }

        if (!_shell.SaveTunnel(answer.Server, answer.Tunnel))
        {
            await _dialogs.TellInAsync(window, row is null ? L.Get("TunnelDialogNew") : L.Get("TunnelDialogEdit"), L.Get("TunnelSaveFailed"));
        }
    }

    private async Task DeleteAsync(TunnelRow row)
    {
        if (ManagePages.Owner(this) is { } window
            && await _dialogs.ConfirmInAsync(window, L.Get("TunnelDeleteTitle"), L.Get("TunnelDeleteText", Format.Visible(row.Name), row.Server), L.Get("TunnelDelete")))
        {
            _shell.DeleteTunnel(row);
        }
    }
}
