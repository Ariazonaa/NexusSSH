using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Die Startseite: links die Seitenleiste, rechts die Seite, die <see cref="ShellViewModel.HomePage"/> nennt. Die Seiten der Verwaltung
/// entstehen, wenn sie das erste Mal zu sehen sind, und bleiben dann. Wer auf einer Seite stand, die weicht, steht danach auf der neuen
/// (oder in der Seitenleiste) – sonst läge der Fokus auf etwas Unsichtbarem.
/// </summary>
public sealed partial class HomeView : UserControl
{
    private readonly ShellViewModel _shell;
    private readonly DialogService _dialogs;
    private readonly Dictionary<HomePage, Control> _pages = [];

    // Während die Ansicht Auswahl und Umschalter selbst setzt, sind deren Ereignisse kein Wählen des Benutzers.
    private bool _filling;

    // „Mehr“ wurde eben gewählt: Derselbe Klick kommt danach noch als Tippen an – der soll nicht gleich wieder umklappen.
    private bool _moreChosen;

    internal HomeView(ShellViewModel shell, DialogService dialogs)
    {
        InitializeComponent();
        (_shell, _dialogs) = (shell, dialogs);
        Servers = new ServerListView(shell, dialogs) { Name = "ServersPage" };
        _pages[HomePage.Servers] = Servers;
        PageFrame.Children.Add(Servers);

        HomeNav.SelectionChanged += (_, _) => OnEntryChosen();
        HomeNav.ContainerPrepared += (_, _) => ShowMore();
        HomeNav.AddHandler(KeyDownEvent, OnNavKey, RoutingStrategies.Tunnel);
        HomeNav.AddHandler(TappedEvent, OnNavTapped, handledEventsToo: true);
        SettingsEntry.Click += (_, _) => shell.IsSettingsOpen = true;
        KeysToggle.IsCheckedChanged += (_, _) => Toggled(KeysToggle, HomePage.Keys);
        IdentitiesToggle.IsCheckedChanged += (_, _) => Toggled(IdentitiesToggle, HomePage.Identities);
        shell.PropertyChanged += OnShellChanged;
        ShowPage();
    }

    public ServerListView Servers { get; }

    /// <summary>Die Seite, die gerade zu sehen ist.</summary>
    internal Control Page => PageOf(_shell.HomePage);

    /// <summary>Wohin der Fokus kommt (F6, nach den Einstellungen): auf die Seite, und hat sie nichts, in die Seitenleiste.</summary>
    internal void FocusFirst()
    {
        if (!FocusPage())
        {
            FocusNav();
        }
    }

    /// <summary>Auf die Seite, die zu sehen ist; <c>false</c>, wenn sie nichts hat, das den Fokus nimmt.</summary>
    internal bool FocusPage()
    {
        UpdateLayout();
        switch (Page)
        {
            case ServerListView servers:
                servers.FocusFirst();
                return servers.IsKeyboardFocusWithin;

            case TunnelsView tunnels:
                return tunnels.FocusFirst();

            case KeysView keys:
                return keys.FocusFirst();

            case IdentitiesView identities:
                return identities.FocusFirst();

            case KnownHostsView hosts:
                return hosts.FocusFirst();

            case SyncsView syncs:
                return syncs.FocusFirst();

            case OverviewView overview:
                return overview.FocusFirst();

            case SnippetsView snippets:
                return snippets.FocusFirst();

            default:
                return false;
        }
    }

    /// <summary>Der gewählte Eintrag der Seitenleiste.</summary>
    internal void FocusNav()
    {
        if (HomeNav.ContainerFromIndex(Math.Max(0, HomeNav.SelectedIndex)) is { } entry && entry.Focus(NavigationMethod.Tab))
        {
            return;
        }

        HomeNav.Focus(NavigationMethod.Tab);
    }

    internal void Release()
    {
        _shell.PropertyChanged -= OnShellChanged;
        Servers.Release();
        foreach (var page in _pages.Values)
        {
            switch (page)
            {
                case TunnelsView tunnels:
                    tunnels.Release();
                    break;

                case KeysView keys:
                    keys.Release();
                    break;

                case KnownHostsView hosts:
                    hosts.Release();
                    break;

                case OverviewView overview:
                    overview.Release();
                    break;

                case SnippetsView snippets:
                    snippets.Release();
                    break;
            }
        }
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.HomePage) or nameof(ShellViewModel.IsHomeMoreOpen))
        {
            ShowPage();
        }
    }

    // Eine Seite entsteht, wenn sie das erste Mal zu sehen ist.
    private Control PageOf(HomePage page)
    {
        if (_pages.TryGetValue(page, out var shown))
        {
            return shown;
        }

        Control created = page switch
        {
            HomePage.Snippets => new SnippetsView(_shell) { Name = "SnippetsPage" },
            HomePage.Keys => new KeysView(_shell, _dialogs) { Name = "KeysPage" },
            HomePage.Identities => new IdentitiesView(_shell, _dialogs) { Name = "IdentitiesPage" },
            HomePage.Tunnels => new TunnelsView(_shell, _dialogs) { Name = "TunnelsPage" },
            HomePage.Syncs => new SyncsView(_shell, _dialogs) { Name = "SyncsPage" },
            HomePage.KnownHosts => new KnownHostsView(_shell, _dialogs) { Name = "KnownHostsPage" },
            HomePage.Overview => new OverviewView(_shell) { Name = "OverviewPage" },
            _ => Servers,
        };
        _pages[page] = created;
        if (!PageFrame.Children.Contains(created))
        {
            PageFrame.Children.Add(created);
        }

        return created;
    }

    // Die Einträge der Seitenleiste stehen in der Reihenfolge von HomeSidebar.Entries.
    private void ShowPage()
    {
        var page = _shell.HomePage;
        var open = _shell.IsHomeMoreOpen;
        var highlighted = HomeSidebar.Highlighted(page, open);

        _filling = true;
        try
        {
            ShowMore();
            if (HomeNav.SelectedIndex != (int)highlighted)
            {
                HomeNav.SelectedIndex = (int)highlighted;
            }

            KeysToggle.IsChecked = page == HomePage.Keys;
            IdentitiesToggle.IsChecked = page == HomePage.Identities;
        }
        finally
        {
            _filling = false;
        }

        MoreArrow.RenderTransform = open ? null : new RotateTransform(-90);
        KeysSwitch.IsVisible = page is HomePage.Keys or HomePage.Identities;
        var current = PageOf(page);
        var left = _pages.Values.FirstOrDefault(other => other.IsVisible && !ReferenceEquals(other, current) && other.IsKeyboardFocusWithin);
        foreach (var other in _pages.Values)
        {
            other.IsVisible = ReferenceEquals(other, current);
        }

        // Wer auf der Seite stand, die eben wich, steht danach auf der neuen – sonst läge der Fokus auf etwas Unsichtbarem. Steht bis dahin ein
        // Dialog davor, bleibt er, wo er ist: Nach dem Dialog holt ihn das Fenster (RescueFocus).
        if (left is not null)
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (!WindowLock.IsLocked(this))
                    {
                        FocusFirst();
                    }
                },
                DispatcherPriority.Background);
        }
    }

    // Die drei Einträge unter „Mehr“ – auch, wenn die Liste ihre Zeilen (neu) aufbaut.
    private void ShowMore() => SyncsEntry.IsVisible = KnownHostsEntry.IsVisible = OverviewEntry.IsVisible = _shell.IsHomeMoreOpen;

    private void OnEntryChosen()
    {
        if (_filling || HomeNav.SelectedIndex < 0 || !Enum.IsDefined((HomeEntry)HomeNav.SelectedIndex))
        {
            return;
        }

        var entry = (HomeEntry)HomeNav.SelectedIndex;
        if (entry == HomeEntry.More)
        {
            _moreChosen = true;
            Dispatcher.UIThread.Post(() => _moreChosen = false, DispatcherPriority.Background);
        }

        _shell.ChooseHomeEntry(entry);
        ShowPage();
    }

    // Steht „Mehr“ schon hervorgehoben da (zugeklappt, eine Seite darunter ist offen), meldet die Liste keine neue Auswahl – dann klappt
    // es hier auf: mit Eingabe oder Leertaste, oder mit einem Klick.
    private void OnNavKey(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && e.KeyModifiers == KeyModifiers.None && MoreEntry.IsSelected && MoreEntry.IsKeyboardFocusWithin)
        {
            _shell.ChooseHomeEntry(HomeEntry.More);
            e.Handled = true;
        }
    }

    private void OnNavTapped(object? sender, TappedEventArgs e)
    {
        if (MoreEntry.IsSelected && !_moreChosen && e.Source is Avalonia.Visual source && (ReferenceEquals(source, MoreEntry) || MoreEntry.IsVisualAncestorOf(source)))
        {
            _shell.ChooseHomeEntry(HomeEntry.More);
        }
    }

    // Die beiden Umschalter verhalten sich wie Optionsfelder: Ausschalten des gewählten nimmt ShowPage zurück.
    private void Toggled(Avalonia.Controls.Primitives.ToggleButton toggle, HomePage page)
    {
        if (_filling)
        {
            return;
        }

        if (toggle.IsChecked == true)
        {
            _shell.HomePage = page;
        }

        ShowPage();
    }
}
