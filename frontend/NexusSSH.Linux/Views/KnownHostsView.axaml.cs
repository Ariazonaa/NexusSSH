using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core.Models;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Die bekannten Server. Gelesen wird die Liste, wenn die Seite aufgeht (<see cref="ShellViewModel.HomePage"/>) – hier nur gezeigt.
/// Vergessen geht ohne Rückfrage, wie unter Windows: Beim nächsten Verbinden wird wieder nach dem Fingerabdruck gefragt.
/// </summary>
public sealed partial class KnownHostsView : UserControl
{
    private readonly ShellViewModel _shell;
    private readonly DialogService _dialogs;

    internal KnownHostsView(ShellViewModel shell, DialogService dialogs)
    {
        InitializeComponent();
        (_shell, _dialogs) = (shell, dialogs);
        DataContext = shell;
        AddAuthorityButton.Click += (_, _) => _ = AfterAsync(AddAuthorityAsync());
        AddHandler(Button.ClickEvent, OnClicked);
        ManagePages.KeepFocus(this, KnownHostsList, () => FocusFirst());
        shell.KnownHosts.CollectionChanged += OnHostsChanged;
        ShowHosts();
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

    /// <summary>„Zertifizierungsstelle hinzufügen“ – nie „Vergessen“, auf dem eine Taste gleich etwas täte.</summary>
    internal bool FocusFirst() => ManagePages.FocusFirst(this, AddAuthorityButton);

    internal void Release() => _shell.KnownHosts.CollectionChanged -= OnHostsChanged;

    private void OnHostsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ShowHosts();

    private void ShowHosts()
    {
        var any = _shell.KnownHosts.Count > 0;
        NoKnownHostsText.IsVisible = !any;
        KnownHostsList.IsVisible = any;
    }

    private void OnClicked(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { Name: "ForgetHost", Tag: KnownHost host })
        {
            e.Handled = true;
            _shell.ForgetHost(host);
        }
    }

    // Vertrauen für viele Server auf einmal: nur über diesen Dialog, in dem steht, was es bedeutet.
    private async Task AddAuthorityAsync()
    {
        if (ManagePages.Owner(this) is { } window)
        {
            await _dialogs.AddAuthorityAsync(window, _shell.TrustAuthority);
        }
    }
}
