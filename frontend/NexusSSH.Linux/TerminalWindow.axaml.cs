using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Views;

namespace NexusSSH.Linux;

/// <summary>
/// Das Terminal einer Sitzung in einem eigenen Fenster. Das Fenster zu schließen holt den Tab zurück ins Hauptfenster und trennt
/// nichts (wie unter Windows, Entscheidung des Users 2026-10-11); geschlossen wird eine Sitzung wie immer am Reiter. Was dabei mit dem
/// Inhalt des Terminals geschieht, regelt <see cref="Core.Terminals.TerminalHostCore"/>. Anders als unter Windows zeichnet der
/// Fenstermanager Rahmen und Leiste: Eine eigene Leiste bräuchte wie die des Hauptfensters Griffe, Knöpfe und das Ziehen, und unter
/// sway zeichnet er seine ohnehin.
/// </summary>
public sealed partial class TerminalWindow : Window
{
    // So lange muss Ruhe sein, bis ein Platz als der des Fensters gilt (wie beim Hauptfenster).
    private static readonly TimeSpan PlaceSettles = TimeSpan.FromMilliseconds(300);

    // So lange nach dem Zeigen gilt eine Aktivierung eines Fensters vom letzten Mal als die des Fenstermanagers, nicht des Benutzers.
    private static readonly TimeSpan SettlesAfterStart = TimeSpan.FromSeconds(2);

    private readonly ShellViewModel _shell;
    private readonly DialogService _dialogs;
    private readonly TerminalHost _host;
    private readonly bool _remember;
    private readonly DispatcherTimer _settle;
    private readonly DispatcherTimer _holdDelay;
    private readonly HashSet<Key> _down = [];
    private string? _holding;
    private bool _wasLocked;
    private bool _leaving;
    private bool _closed;
    private IDisposable? _dot;
    private readonly bool _wanted;
    private long _opened;
    private bool _wantsTerminal;

    /// <param name="remember">Ob sich die Sitzung merkt, wo das Fenster steht; im Selbsttest nicht.</param>
    /// <param name="wanted">Ob der Benutzer es gerade selbst gelöst hat: Dann kommt es nach vorn. Sonst (beim Start) nimmt es sich nichts.</param>
    internal TerminalWindow(ShellViewModel shell, SessionViewModel session, DialogService dialogs, TerminalHost host, bool remember, bool wanted)
    {
        (_shell, Session, _dialogs, _host, _remember, _wanted) = (shell, session, dialogs, host, remember, wanted);
        ShowActivated = wanted;
        InitializeComponent();
        host.Confirm = dialogs.ConfirmInAsync;
        host.Left += OnLeft;
        host.BackgroundChanged += brush => TerminalArea.Background = brush;
        host.Shortcuts = RunShortcut;
        TerminalArea.Child = host;
        ReattachButton.Click += (_, _) => _shell.Reattach(Session);
        HoldButton.Click += (_, _) => _dialogs.LetGo(this);
        _holdDelay = new DispatcherTimer { Interval = MainWindow.HoldShows };
        _holdDelay.Tick += (_, _) => ShowHold();

        // Ein Fenster vom letzten Mal hat der Benutzer noch nicht benutzt: Rückfragen gehen vorerst nicht dorthin.
        dialogs.Attach(this, last: !wanted);
        dialogs.Waiting += OnWaiting;
        _opened = dialogs.Time.GetTimestamp();
        Opened += (_, _) => _opened = dialogs.Time.GetTimestamp();
        WindowLock.Changed += OnLockChanged;
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, (_, e) => e.Handled |= WindowLock.IsHeld(this), RoutingStrategies.Tunnel);
        Deactivated += (_, _) => _down.Clear();
        Activated += (_, _) => OnActivated();

        // Wer in die leere Fläche klickt, nimmt niemandem den Fokus.
        (Focusable, IsTabStop) = (true, false);
        AddHandler(GettingFocusEvent, (_, e) =>
        {
            if (e.NavigationMethod == NavigationMethod.Pointer && ReferenceEquals(e.NewFocusedElement, this))
            {
                e.TryCancel();
            }
        });

        Place(session.DetachedBounds);
        _settle = new DispatcherTimer { Interval = PlaceSettles };
        _settle.Tick += (_, _) => Rest();
        PositionChanged += (_, _) => PlaceMoved();
        Resized += (_, _) => PlaceMoved();

        ShowSession();
        session.PropertyChanged += OnSessionChanged;
        session.Inspector.PropertyChanged += OnSessionChanged;
        ShowDot();
    }

    public SessionViewModel Session { get; }

    /// <summary>Das Terminal dieses Fensters – der Selbsttest sieht dort nach, ob der Inhalt mitgekommen ist.</summary>
    internal TerminalHost Host => _host;

    /// <summary>Für den Selbsttest und die Tests: die Bereiche, die Strg+F6 der Reihe nach erreicht, und wo der Fokus liegt.</summary>
    internal string? FocusedPane
        => _host.HasTerminalFocus ? "Terminal" : ReattachButton.IsKeyboardFocusWithin || HoldBar.IsKeyboardFocusWithin ? "Title" : null;

    /// <summary>Ob der Fokus irgendwo in diesem Fenster liegt.</summary>
    internal bool HasFocus => IsKeyboardFocusWithin;

    /// <summary>Die App endet oder die Sitzung schloss: Das Fenster geht zu, ohne dass die Sitzung zurückkehrt.</summary>
    internal void CloseForExit()
    {
        _leaving = true;
        Close();
    }

    /// <summary>Setzt den Fokus in das Terminal, wie es der Benutzer verlangt (Strg+F6, ein Befehl, der dorthin führt).</summary>
    internal void FocusTerminal() => _host.FocusTerminal();

    /// <summary>
    /// Der Benutzer hat es gerade gelöst und will darin tippen – sobald es geht: Läuft noch eine Anmeldung seiner Sitzung, ist das Fenster
    /// gesperrt, und das Terminal bekommt den Fokus erst danach.
    /// </summary>
    internal void WantTerminal()
    {
        _wantsTerminal = true;
        TakeWantedFocus();
    }

    private void TakeWantedFocus()
    {
        if (_wantsTerminal && !_closed && !WindowLock.IsLocked(this))
        {
            _wantsTerminal = false;
            _host.FocusTerminal();
        }
    }

    // Wer zieht, tippt danach weiter, wo er war; wer das Fenster nach vorn holt, im Terminal – wenn sonst niemand den Fokus hat.
    private void OnActivated()
    {
        // Mancher Fenstermanager aktiviert ein neues Fenster gleich beim Zeigen. Das war nicht der Benutzer: Der aktive Tab im Hauptfenster
        // bleibt, und den Fokus bekommt hier niemand.
        if (_leaving || _closed || (!_wanted && _dialogs.Time.GetElapsedTime(_opened) < SettlesAfterStart))
        {
            return;
        }

        if (_shell.Sessions.Contains(Session))
        {
            _shell.ActiveSession = Session;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed && !WindowLock.IsLocked(this) && PageFocus.IsNobody(FocusManager?.GetFocusedElement()))
            {
                _host.OfferFocus();
            }
        }, DispatcherPriority.Background);
    }

    // --- Schließen ---

    // Schließen heißt zurückholen: Erst zieht das Terminal um (sein Inhalt wandert mit), dann geht das Fenster zu (OnLeft). Ein Dialog
    // darüber zieht dann in ein anderes Fenster um (DialogService) – sonst bliebe er ohne Antwort, und eine Rückfrage zum Host-Schlüssel
    // stünde als „nicht vertraut“ da (unter Windows gefunden, hostkey2). Der Benutzer selbst kann es unter einem Dialog nicht schließen:
    // Avalonia sperrt dann alle Fenster der App, und das Schließen kommt hier gar nicht an.
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_leaving || e.Cancel || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
        {
            return;
        }

        var what = _shell.ClosingWindow(Session);
        e.Cancel = what != WindowClosing.Close;
        if (what == WindowClosing.TakeBack)
        {
            _shell.Reattach(Session);
        }
    }

    // Das Terminal hat die Seite dieses Fensters verlassen, sein Inhalt ist übergeben.
    private void OnLeft(SessionViewModel session)
    {
        _leaving = true;
        var had = HasFocus || IsActive;
        Close();

        // Wer es zurückgeholt hat, tippt im Hauptfenster weiter – wenn das Hauptfenster jetzt vorn ist (FocusPage prüft es).
        if (had && _shell.Sessions.Contains(session) && ReferenceEquals(_shell.ActiveSession, session))
        {
            Dispatcher.UIThread.Post(_shell.FocusTerminal, DispatcherPriority.Background);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = _leaving = true;
        try
        {
            _settle.Stop();
            _holdDelay.Stop();
            Session.PropertyChanged -= OnSessionChanged;
            Session.Inspector.PropertyChanged -= OnSessionChanged;
            _dialogs.Waiting -= OnWaiting;
            WindowLock.Changed -= OnLockChanged;
            _host.Left -= OnLeft;
            _host.Release();
        }
        finally
        {
            base.OnClosed(e);
        }
    }

    // --- Name und Zustand ---

    private void ShowSession()
    {
        // Der Titel des Fensters steht in Leiste und Umschalter: nie Text des Servers. In der Zeile darüber steht, was der Reiter zeigt.
        Title = WindowTitle.Of(Session);
        TitleText.Text = Format.Visible(Session.Title);
        ToolTip.SetTip(TitleText, TitleText.Text);
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SessionViewModel.Title) or nameof(SessionViewModel.CustomTitle) or nameof(SessionViewModel.IsTitleFromServer):
                ShowSession();
                break;

            case nameof(ServerInspectorViewModel.IsOnline):
                ShowDot();
                break;
        }
    }

    private void ShowDot()
    {
        _dot?.Dispose();
        _dot = StateDot.Bind(Shape.FillProperty, this.GetResourceObservable(Session.Inspector.IsOnline ? "StateOkBrush" : "StatusOfflineBrush"));
    }

    // --- Platz ---

    // Gemerkt wird in Pixeln des Bildschirms, wie unter Windows und wie beim Hauptfenster. Nur dorthin, wo ein Bildschirm ist: Der
    // zweite Monitor von gestern steht heute vielleicht nicht da.
    private void Place(WindowBounds? wanted)
    {
        var place = wanted is { IsUsable: true } ? wanted : null;
        var screen = place is null
            ? Screens.Primary
            : Screens.ScreenFromPoint(new PixelPoint(place.X + (place.Width / 2), place.Y + (place.Height / 2))) ?? Screens.Primary ?? Screens.All.FirstOrDefault();
        if (place is not null && screen is not null)
        {
            var work = screen.WorkingArea;
            place = WindowPlacement.Fit(place, new WindowBounds(work.X, work.Y, work.Width, work.Height));
            Position = new PixelPoint(place.X, place.Y);
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        var size = place ?? WindowPlacement.TerminalWindowSize;
        var scaling = screen?.Scaling is > 0 and var factor ? factor : 1;
        Width = size.Width / scaling;
        Height = size.Height / scaling;
    }

    private void PlaceMoved()
    {
        _settle.Stop();
        _settle.Start();
    }

    /// <summary>Das Fenster ist zur Ruhe gekommen: Die Sitzung merkt sich, wo es steht – nicht, solange es minimiert oder maximiert ist.</summary>
    internal void Rest()
    {
        _settle.Stop();
        if (_remember && !_leaving && IsVisible && WindowState == WindowState.Normal)
        {
            Session.DetachedBounds = new WindowBounds(
                Position.X,
                Position.Y,
                (int)Math.Round(ClientSize.Width * RenderScaling),
                (int)Math.Round(ClientSize.Height * RenderScaling));
        }
    }

    // --- Tasten ---

    // Die Kürzel, die die Seite meldet. Hier gilt nur, was in diesem Fenster geschieht (ShellViewModel.RunsInOwnWindow); was eine
    // Fläche des Hauptfensters bräuchte, geht nicht an den Server und geschieht nicht. Erledigt ist damit jedes.
    private bool RunShortcut(string id)
    {
        Run(id);
        return true;
    }

    private bool Run(string id)
    {
        if (id is "view.nextPane" or "view.previousPane")
        {
            MovePaneFocus();
            return true;
        }

        if (NotBuilt.Lacks(id) || !_shell.RunInOwnWindow(Session, id))
        {
            return false;
        }

        if (FocusRules.LeadsIntoTerminal(id))
        {
            _host.FocusTerminal();
        }

        return true;
    }

    // Zwei Bereiche: die Zeile oben und das Terminal.
    private void MovePaneFocus()
    {
        if (_host.HasTerminalFocus || _host.IsKeyboardFocusWithin)
        {
            ReattachButton.Focus(NavigationMethod.Tab);
        }
        else
        {
            _host.FocusTerminal();
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // Eine Anmeldung läuft und die nächste Frage kann gleich kommen: Keine Taste gilt etwas in diesem Fenster. Hinaus führt Esc.
        if (WindowLock.IsHeld(this))
        {
            if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
            {
                _dialogs.LetGo(this);
            }

            e.Handled = true;
        }
        else
        {
            var field = (FocusManager?.GetFocusedElement() as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) is not null;
            if (Shortcuts.Find(_shell.Commands, e.Key, e.KeyModifiers, field) is { } id)
            {
                e.Handled = Run(id);
            }
        }

        if (e.Handled)
        {
            _down.Remove(e.Key);
        }
        else
        {
            _down.Add(e.Key);
        }
    }

    // Ein Knopf gilt beim Loslassen der Leertaste als gedrückt: Es zählt nur, was auch hier gedrückt wurde.
    private void OnKeyUp(object? sender, KeyEventArgs e) => e.Handled |= !_down.Remove(e.Key) || WindowLock.IsHeld(this);

    // --- Dialoge ---

    private void OnWaiting(Window window, string? target)
    {
        if (ReferenceEquals(window, this) && _holding != target)
        {
            _holding = target;
            _holdDelay.Stop();
            if (target is null)
            {
                ShowHold();
            }
            else
            {
                _holdDelay.Start();
            }
        }
    }

    private void ShowHold()
    {
        _holdDelay.Stop();
        HoldText.Text = _holding is { } target ? L.Get("PromptHolding", target) : string.Empty;
        HoldBar.IsVisible = _holding is not null;
    }

    // Was den Fokus hatte, kann unter dem Dialog verschwunden sein. Bekommt ihn danach das Terminal nicht zurück und hat ihn niemand,
    // steht der Benutzer auf „Zurückholen“ – nicht nirgends.
    private void OnLockChanged(Window window)
    {
        if (!ReferenceEquals(window, this))
        {
            return;
        }

        var locked = WindowLock.IsLocked(this);
        if (locked)
        {
            _down.Clear();
        }

        if (_wasLocked && !locked && !_closed)
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    TakeWantedFocus();
                    RescueFocus();
                },
                DispatcherPriority.Background);
        }

        _wasLocked = locked;
    }

    private void RescueFocus()
    {
        if (!_closed && IsActive && !WindowLock.IsLocked(this) && !_host.ExpectsFocus && PageFocus.IsNobody(FocusManager?.GetFocusedElement()))
        {
            ReattachButton.Focus(NavigationMethod.Tab);
        }
    }
}
