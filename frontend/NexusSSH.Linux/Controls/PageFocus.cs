using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core.Terminals;

namespace NexusSSH.Linux.Controls;

/// <summary>Was die Terminal-Seite an Tasten und Maus bekommt (<see cref="Interop.GtkBridge"/>).</summary>
internal interface IKeyGate
{
    /// <summary>Ihr Fenster für den X-Server.</summary>
    uint Xid { get; }

    /// <summary>Ob sie Tasten bekommt. Gilt sofort, gleich wo der Fokus des X-Servers liegt.</summary>
    bool KeysAllowed { set; }

    /// <summary>Gesperrt nimmt sie auch die Maus nicht an.</summary>
    void Lock(bool locked);

    /// <summary>Ob sie sich für fokussiert halten soll.</summary>
    void Activate(bool active);
}

/// <summary>Wer den Fokus des X-Servers dorthin bringt, wo er hingehört (<see cref="Interop.X11Focus"/>).</summary>
internal interface IFocusMover : IDisposable
{
    /// <summary>Wo er jetzt liegt, und ob die Seite dann Tasten annehmen darf – von irgendeinem Thread.</summary>
    event Action<FocusPlace, bool>? PlaceChanged;

    void SetPage(uint page);

    void Wish(FocusWish wish);

    void Lock(bool locked);

    void Renew();

    bool WaitUntilOut(TimeSpan longest);
}

/// <summary>
/// Hält zusammen, was Avalonia für den Fokus hält, und was die Terminal-Seite an Tasten bekommt. Die Zusage, an der hier alles
/// hängt: <b>Hat die Seite in Avalonia nicht den Fokus, steht ein Dialog über ihrem Fenster oder schließt es, erreicht sie keine
/// Taste.</b> Sonst landete ein Passwort, das der Benutzer in ein Feld zu tippen glaubt, in der Shell eines Servers. Das Tor
/// (<see cref="IKeyGate.KeysAllowed"/>) schließt deshalb hier, auf dem Thread der Oberfläche, als Erstes und ohne auf jemanden
/// zu warten; der Fokus des X-Servers folgt.
/// </summary>
internal sealed class PageFocus
{
    // So lange wartet, wer gleich einen Dialog zeigt oder das Fenster schließt, dass der Fokus die Seite verlässt.
    internal static readonly TimeSpan LeaveWait = TimeSpan.FromMilliseconds(300);

    // So lange nach einem Klick in die Seite ist es der Benutzer, der den Fokus dorthin bringt.
    private static readonly TimeSpan ClickCounts = TimeSpan.FromSeconds(1);
    private const long LongAgo = long.MinValue / 2;

    private readonly Control _page;
    private readonly Func<Window, IFocusMover?> _createMover;
    private readonly Action<Exception>? _log;
    private IKeyGate? _gate;
    private IFocusMover? _mover;
    private Window? _window;
    private bool _wished;
    private bool _locked;
    private bool _wasWished;
    private bool _released;
    private bool _giving;
    private volatile FocusPlace _place;
    private long _clicked = LongAgo;

    /// <param name="page">Das Control der Seite: Hat es in Avalonia den Fokus, ist das Terminal gemeint.</param>
    /// <param name="createMover">Für das Fenster, in dem es steht; <c>null</c>, wo es keinen X-Server gibt.</param>
    public PageFocus(Control page, Func<Window, IFocusMover?> createMover, Action<Exception>? log = null)
    {
        (_page, _createMover, _log) = (page, createMover, log);
        page.GettingFocus += OnGettingFocus;
        page.GotFocus += (_, _) => Wish(true);
        page.LostFocus += (_, _) =>
        {
            // Der Klick, mit dem sie ihn bekam, ist damit verbraucht: Geht gleich darauf ein Menü auf, gilt er dort nicht.
            Volatile.Write(ref _clicked, LongAgo);
            Wish(false);
        };
        page.AttachedToVisualTree += (_, _) => Follow(TopLevel.GetTopLevel(page) as Window);
        page.DetachedFromVisualTree += (_, _) => Follow(null);
    }

    /// <summary>Das Fenster, in dem die Seite steht, heißt jetzt so.</summary>
    public event Action<string>? TitleChanged;

    public string? Title => _window?.Title;

    /// <summary>
    /// Ob sie den Fokus ihres Fensters nehmen darf: nicht unter einem Dialog und nicht, wenn ein anderes Fenster der App vorn
    /// ist. Der Fokus ist in Avalonia einer für alle Fenster, und das andere bekäme seine Tasten nicht mehr.
    /// </summary>
    public bool CanTakeFocus => !_locked && !_released && !OtherWindowIsActive;

    /// <summary>Die Seite steht (wieder); <c>null</c>: Es gibt sie nicht mehr.</summary>
    public void SetGate(IKeyGate? gate)
    {
        if (_gate is { } old && !ReferenceEquals(old, gate))
        {
            old.KeysAllowed = false;
            Leave();
            _mover?.SetPage(0);
        }

        _gate = gate;
        if (gate is not null)
        {
            Gate();
            gate.Lock(_locked);
            _mover?.SetPage(gate.Xid);
        }
    }

    /// <summary>Ob die Seite den Fokus vor dem Dialog hatte und ihn noch zurückbekommt.</summary>
    public bool ExpectsFocus => _wasWished && !_released;

    /// <summary>Ob der Fokus eines Fensters damit bei niemandem liegt. Ein Menü hat unter X11 ein Fenster für sich; dort ist jemand.</summary>
    internal static bool IsNobody(object? focused) => focused is not Visual || (focused is WindowBase and not PopupRoot);

    /// <summary>
    /// Wer die Tasten im Fenster der Seite gerade bekommt. Auch ein Menü zählt: Es steht in einem Fenster für sich, gehört
    /// aber zu diesem.
    /// </summary>
    public FocusHolder Holder
    {
        get
        {
            var focused = _window?.FocusManager?.GetFocusedElement() as Visual;
            return IsNobody(focused) ? FocusHolder.Nobody
                : _page.IsKeyboardFocusWithin ? FocusHolder.Terminal
                : focused!.FindAncestorOfType<TextBox>(includeSelf: true) is not null ? FocusHolder.Field
                : FocusHolder.Control;
        }
    }

    /// <summary>
    /// Gibt der Seite den Fokus, wenn sie ihn nehmen darf. Hier und nicht erst beim Fragenden: An dieser Stelle kommt jeder Weg der
    /// App vorbei, auf dem sie ihn bekommt. Was Avalonia ihr von selbst gibt (das Fenster wird aktiv, ein Menü schließt), kommt
    /// nur an <see cref="OnGettingFocus"/> vorbei, und dort hält es allein ein offenes Menü auf.
    /// </summary>
    public void Focus(FocusRequest request)
    {
        if (!_released && FocusRules.MayTake(Holder, request))
        {
            _mover?.Renew();
            _giving = true;
            try
            {
                _page.Focus();
            }
            finally
            {
                _giving = false;
            }
        }
    }

    /// <summary>Das Fenster schließt: Von jetzt an bekommt die Seite keine Taste mehr.</summary>
    public void Release()
    {
        if (!_released)
        {
            _released = true;
            Gate();
            SetGate(null);
            Follow(null);
        }
    }

    /// <summary>Der Benutzer hat gerade in die Seite geklickt. Von jedem Thread aus.</summary>
    /// <param name="ago">Nur für Tests: wie lange es her ist.</param>
    public void NoteClick(TimeSpan ago = default)
        => Volatile.Write(ref _clicked, Stopwatch.GetTimestamp() - (long)(ago.TotalSeconds * Stopwatch.Frequency));

    // Wird das Fenster unter einem offenen Menü aktiv (sway meldet das bei jedem Wechsel zwischen Seite und App), gibt Avalonia
    // den Fokus dem, der ihn in diesem Fenster zuletzt hatte: der Seite. Was jemand in dem Menü tippt, ginge in die Shell.
    private void OnGettingFocus(object? sender, FocusChangingEventArgs e)
    {
        var popup = e.OldFocusedElement is Visual old && old.FindLogicalAncestorOfType<Popup>() is { IsOpen: true };
        var clicked = Stopwatch.GetElapsedTime(Volatile.Read(ref _clicked)) < ClickCounts;
        if (!FocusRules.MayReceive(popup, _giving, clicked, e.NavigationMethod != NavigationMethod.Unspecified))
        {
            e.TryCancel();
        }
    }

    private bool OtherWindowIsActive
        => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.Windows.Any(window => !ReferenceEquals(window, _window) && window.IsActive);

    private void Wish(bool wished)
    {
        if (_wished != wished && !_released)
        {
            _wished = wished;
            if (!_locked)
            {
                // Wer den Fokus vor dem Dialog hatte, ist von jetzt an nicht mehr die Frage.
                _wasWished = false;
            }

            Gate();
            _mover?.Wish(wished ? FocusWish.Terminal : FocusWish.App);

            // Gleich verschwindet ihr Fenster, und ein Fokus darin verschwände mit ihm.
            if (!wished && !_page.IsEffectivelyVisible)
            {
                WaitUntilOut();
            }
        }
    }

    private void Gate()
    {
        if (_gate is { } gate)
        {
            gate.KeysAllowed = _wished && !_locked && !_released;
        }
    }

    private void Leave()
    {
        _mover?.Wish(FocusWish.App);
        WaitUntilOut();
    }

    // Das Tor ist da schon zu: Was jetzt noch dort getippt wird, verwirft GTK. Verschwiegen wird es trotzdem nicht.
    private void WaitUntilOut()
    {
        if (_mover?.WaitUntilOut(LeaveWait) == false)
        {
            _log?.Invoke(new TimeoutException("The keyboard focus did not leave the terminal page in time."));
        }
    }

    private void Follow(Window? window)
    {
        if (ReferenceEquals(_window, window))
        {
            return;
        }

        if (_window is { } left)
        {
            left.PropertyChanged -= OnWindowChanged;
            WindowLock.Changed -= OnLockChanged;
            (_wished, _place) = (false, FocusPlace.None);
            Gate();
            Leave();
            _mover?.Dispose();
            (_mover, _locked) = (null, false);
            _gate?.Lock(false);
        }

        _window = window;
        if (window is null || _released)
        {
            return;
        }

        window.PropertyChanged += OnWindowChanged;
        WindowLock.Changed += OnLockChanged;
        _mover = _createMover(window);
        if (_mover is { } mover)
        {
            mover.PlaceChanged += OnPlaceChanged;
            mover.SetPage(_gate?.Xid ?? 0);
        }

        OnLockChanged(window);
    }

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.TitleProperty && Title is { } title)
        {
            TitleChanged?.Invoke(title);
        }
    }

    // Ein Dialog geht auf oder zu. Er wird erst gezeigt, wenn der Fokus die Seite verlassen hat.
    private void OnLockChanged(Window window)
    {
        if (!ReferenceEquals(window, _window))
        {
            return;
        }

        var locked = WindowLock.IsLocked(window);
        if (locked == _locked)
        {
            return;
        }

        (_locked, _wasWished) = (locked, locked ? _wished : _wasWished);
        Gate();
        _gate?.Lock(locked);
        _mover?.Lock(locked);
        if (locked)
        {
            WaitUntilOut();
        }
        else if (_place == FocusPlace.App)
        {
            // Er kam an, als das Fenster noch gehalten wurde (eine Reihe von Dialogen): Von selbst meldet sich niemand mehr.
            Dispatcher.UIThread.Post(GiveBack);
        }
    }

    // Von dem Thread, der den Fokus beobachtet.
    private void OnPlaceChanged(FocusPlace place, bool keysAllowed)
    {
        _place = place;
        _gate?.Activate(place == FocusPlace.Page && keysAllowed);
        if (place == FocusPlace.App)
        {
            Dispatcher.UIThread.Post(GiveBack);
        }
    }

    // Der Dialog ist zu und der Fokus wieder im Fenster, aber Avalonia hat ihn niemandem gegeben (unter sway hält es sein
    // Fenster nie für aktiv): Er gehört dem, der ihn vorher hatte.
    private void GiveBack()
    {
        if (_wasWished && !_locked && !_released && _window is { } window)
        {
            // Geht es noch nicht, bleibt es dabei, dass sie ihn bekommt.
            _wasWished = window.FocusManager?.GetFocusedElement() is null or Window && !_page.Focus();
        }
    }
}
