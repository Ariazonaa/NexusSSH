using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Die Reiter in der Titelleiste. Was ein Klick oder eine Taste bedeutet, steht hier; was daraus wird, in der Shell. Wählt der
/// Benutzer einen Reiter oder öffnet er einen, ist danach das Terminal an der Reihe – wechselt der Tab von selbst, nicht.
/// </summary>
public sealed partial class SessionTabsView : UserControl
{
    // So weit rollt ein Klick auf einen der Pfeile und ein Schritt des Mausrads.
    private const double ScrollStep = 160;

    private readonly ShellViewModel _shell;
    private readonly DispatcherTimer _retries;

    public SessionTabsView(ShellViewModel shell)
    {
        _shell = shell;
        InitializeComponent();
        Tabs.ItemsSource = shell.Sessions;
        Tabs.Chosen += Show;
        Tabs.CloseRequested += session => shell.CloseSession(session);
        Tabs.RenameRequested += Rename;
        Tabs.Moved += (session, index) => shell.MoveTab(session, index);
        Tabs.MenuRequested += OnMenuRequested;
        Tabs.MarkMoved += ShowMark;

        // Aus der Leiste gezogen: Das Terminal bekommt ein eigenes Fenster, dort, wo der Zeiger steht. Der Reiter bleibt.
        Tabs.DroppedOutside += (session, at) =>
        {
            if (shell.CanDetach(session))
            {
                shell.Detach(session, WindowPlacement.AtPointer(at.X, at.Y, session.DetachedBounds));
            }
        };
        HomeButton.Click += (_, _) => shell.GoHome();
        AddButton.Click += (_, _) => ShowAddMenu();
        AllButton.Click += (_, _) => ShowAllMenu();
        LeftButton.Click += (_, _) => Scroll(-ScrollStep);
        RightButton.Click += (_, _) => Scroll(ScrollStep);
        Scroller.ScrollChanged += (_, _) => ShowOverflow();
        Scroller.AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);

        // Die Reiter zählen die Sekunden bis zum nächsten selbsttätigen Versuch herunter; ohne Sitzung, die es gerade
        // versucht, geschieht dabei nichts.
        _retries = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _retries.Tick += (_, _) => shell.RefreshRetries();
    }

    /// <summary>Führt einen Befehl aus, den der Benutzer hier gewählt hat.</summary>
    internal Action<string> Run { get; set; } = _ => { };

    /// <summary>Gibt dem aktiven Reiter den Fokus, sonst „Start“.</summary>
    internal void FocusTabs()
    {
        // Wer das verlangt, weiß vielleicht vor den Reitern, welcher der aktive ist.
        ShowActive();
        if (!Tabs.FocusTabs())
        {
            HomeButton.Focus(NavigationMethod.Tab);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _shell.PropertyChanged += OnShellChanged;
        ShowActive();
        _retries.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _retries.Stop();
        _shell.PropertyChanged -= OnShellChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.ActiveSession))
        {
            ShowActive();
        }
    }

    private void ShowActive()
    {
        Tabs.Active = _shell.ActiveSession;
        HomeButton.Classes.Set("on", _shell.HasNoActiveSession);
    }

    private void Show(SessionViewModel session)
    {
        if (_shell.Sessions.Contains(session))
        {
            _shell.ShowSession(session);
            _shell.FocusTerminal();
        }
    }

    private void Rename(SessionViewModel session)
    {
        _shell.ActiveSession = session;
        Run("session.rename");
    }

    // Die Befehle gelten der Sitzung unter dem Zeiger: Sie wird erst aktiv, und beim Wählen noch einmal. Bis dahin kann sie
    // geendet haben, und dann träfe der Befehl die nächste.
    private void OnMenuRequested(SessionViewModel session, SessionTab tab, ContextRequestedEventArgs e)
    {
        _shell.ActiveSession = session;
        CommandMenus.Show(TabMenu(session), tab, FocusTabs, atPointer: e.TryGetPosition(tab, out _), () => !_shell.Sessions.Contains(session));
    }

    /// <summary>Das Menü eines Reiters, wie es gerade aussähe; der Selbsttest baut es auch.</summary>
    internal MenuFlyout TabMenu(SessionViewModel session)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        CommandMenus.Fill(menu.Items, _shell, ShellViewModel.TabMenuIds, id => ForSession(() => Run(id)));
        CommandMenus.AddSplitWith(menu.Items, _shell, ForSession);
        return menu;

        void ForSession(Action action)
        {
            if (_shell.Sessions.Contains(session))
            {
                _shell.ActiveSession = session;
                action();
            }
        }
    }

    private void ShowAddMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var group in _shell.ProfileGroups)
        {
            if (menu.Items.Count > 0)
            {
                menu.Items.Add(new Separator());
            }

            menu.Items.Add(CommandMenus.Item(group.Name, string.Empty, null));
            foreach (var profile in group.Profiles)
            {
                menu.Items.Add(CommandMenus.Item(profile.Name, profile.Address, () =>
                {
                    _shell.OpenSession(profile);
                    _shell.FocusTerminal();
                }));
            }
        }

        if (menu.Items.Count > 0)
        {
            menu.Items.Add(new Separator());
        }

        CommandMenus.Fill(menu.Items, _shell, ["session.newLocal"], Run);
        CommandMenus.Show(menu, AddButton, FocusTabs, isOver: ActiveIsGone());
    }

    // Die Sitzung, die jetzt vorn ist, gibt es nicht mehr: Was danach vorn steht, hat mit dem Menü nichts zu tun.
    private Func<bool> ActiveIsGone()
    {
        var session = _shell.ActiveSession;
        return () => session is not null && !_shell.Sessions.Contains(session);
    }

    private void ShowAllMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var session in _shell.Sessions)
        {
            var item = CommandMenus.Item(session.Title, string.Empty, () => Show(session), TabText.Name(session));
            item.ToggleType = MenuItemToggleType.Radio;
            item.IsChecked = ReferenceEquals(session, _shell.ActiveSession);
            menu.Items.Add(item);
        }

        CommandMenus.Show(menu, AllButton, FocusTabs, isOver: ActiveIsGone());
    }

    private void ShowMark(double? x)
    {
        Mark.IsVisible = x is not null;
        Mark.Margin = new Thickness(Math.Max(0, (x ?? 0) - 3), 2, 0, 2);
    }

    // Dass die Reiter wieder passen, kann auch ein Server auslösen: Nirgends darf der Fokus danach nicht liegen.
    private void ShowOverflow()
    {
        var overflow = Scroller.Extent.Width > Scroller.Viewport.Width + 0.5;
        if (!overflow && Overflow.IsKeyboardFocusWithin)
        {
            FocusTabs();
        }

        Overflow.IsVisible = overflow;
    }

    private void Scroll(double by) => Scroller.Offset = Scroller.Offset.WithX(Math.Clamp(Scroller.Offset.X + by, 0, Math.Max(0, Scroller.Extent.Width - Scroller.Viewport.Width)));

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (Overflow.IsVisible)
        {
            Scroll(-ScrollStep * (e.Delta.X + e.Delta.Y));
            e.Handled = true;
        }
    }
}
