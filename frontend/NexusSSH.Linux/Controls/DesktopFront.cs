using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using NexusSSH.Core.Services;

namespace NexusSSH.Linux.Controls;

/// <summary>Der Tastaturfokus des Bildschirms, so weit ihn Dialoge brauchen (<see cref="Interop.X11Windows"/>).</summary>
internal interface IWindowSystem
{
    /// <summary>Wo er liegt, von diesem Fenster aus gesehen.</summary>
    FocusSpot Where(Window window);

    /// <summary>Ob ein Fenstermanager sagt, welches Fenster aktiv ist.</summary>
    bool IsManaged { get; }

    /// <summary>Ob er eines der App nennt.</summary>
    bool IsActiveOurs { get; }

    /// <summary>Ob der Compositor weiß, dass etwas anderes vorn ist, auch wenn X den Fokus noch in der App sieht (sway).</summary>
    bool IsElsewhere { get; }

    /// <summary>Ob der Fenstermanager das Fenster kennt; sonst ist es vielleicht gar nicht zu sehen.</summary>
    bool IsShown(Window window);

    /// <summary>Nimmt es vom Bildschirm und zeigt es noch einmal.</summary>
    void ShowAgain(Window window);

    /// <summary>Setzt ihn in dieses Fenster, wenn er nirgends oder in einem anderen der App liegt.</summary>
    void Focus(Window window);

    /// <summary>Das Fenster nimmt wieder Tasten an – das weiß der Fenstermanager, bevor hier noch etwas geschieht.</summary>
    void AllowInput(Window window);

    /// <summary>Der Fenstermanager macht auf das Fenster aufmerksam, ohne es nach vorn zu holen.</summary>
    void SetUrgent(Window window, bool urgent);
}

/// <summary>Was ein Dialog vom Desktop braucht: ob die App vorn ist, und dass der Fokus ihm folgt.</summary>
internal interface IDesktopFront
{
    /// <summary>Ob die App gerade vorn ist; sonst geht nichts von selbst auf.</summary>
    bool IsInFront(Window window);

    /// <summary>
    /// Ob der Benutzer gerade in diesem Fenster ist: Es ist aktiv, oder der Tastaturfokus des Bildschirms liegt darin (auch in der
    /// Terminal-Seite). Unter sway gilt ein Fenster mit dem Fokus im Terminal für Avalonia nie als aktiv; der X-Server weiß es.
    /// </summary>
    bool HasFocus(Window window);

    /// <summary>Eine Frage wartet auf den Benutzer.</summary>
    void Attention(Window window, bool on);

    /// <summary>Ein Dialog wurde gezeigt.</summary>
    void Opened(Window dialog, Window owner);

    /// <summary>Er geht gleich zu; noch gibt es sein Fenster.</summary>
    void Leaving(Window dialog, Window owner);

    /// <summary>Er ist zu.</summary>
    void Closed(Window dialog, Window owner);
}

/// <summary>
/// Sorgt dafür, dass der Tastaturfokus im obersten Dialog liegt und danach wieder im Fenster darunter. Unter mutter, kwin, xfwm4
/// und openbox täte er das meist auch so; unter sway ist die Tastatur ohne diese Klasse nach einem Klick hinter den Dialog tot
/// (gemessen, Avalonia 12.1.4):
/// <list type="bullet">
/// <item>Avalonia sagt dem Fenstermanager, dass das Fenster hinter einem Dialog keine Tasten nimmt (<c>WM_HINTS.input</c>), und
/// nimmt es erst zurück, wenn der Dialog schon fort ist. Ein Fenstermanager, der sich daran hält, gibt ihn in diesem Augenblick
/// niemandem. Deshalb <see cref="Leaving"/>.</item>
/// <item>sway gibt den Fokus nicht weiter, wenn es ihn schon im Fenster darunter wähnt (ein Klick hinter den Dialog), und wlroots
/// nimmt ihn dann mit dem Dialog fort: Danach hilft auch kein Klick. Deshalb geht er hinüber, solange es den Dialog noch gibt.</item>
/// <item>Unter sway geht etwa jeder zwanzigste Dialog nicht auf: Kommt sein erstes Bild an, bevor wlroots (0.18) weiß, zu welchem Fenster
/// es gehört, wartet wlroots auf ein zweites und XWayland darauf, dass das erste zu sehen war. Den Fokus von X könnte er trotzdem haben –
/// ein Dialog, der nicht zu sehen ist und Tasten annimmt. Deshalb bekommt ihn keiner, den der Fenstermanager nicht nennt
/// (<c>_NET_CLIENT_LIST</c>), und er wird noch einmal gezeigt.</item>
/// <item>Ein Klick hinter den Dialog gibt dem Fenster dort den Fokus, das keine Taste annimmt. Deshalb wird nachgesehen, solange
/// einer offen ist.</item>
/// </list>
/// Einem anderen Programm nimmt sie nichts weg (<see cref="DialogFocus"/>).
/// </summary>
internal sealed class DesktopFront : IDesktopFront
{
    /// <summary>So oft wird nachgesehen.</summary>
    internal static readonly TimeSpan Every = TimeSpan.FromMilliseconds(60);

    // Danach gilt für diesen Dialog: Der Fenstermanager nennt ihn eben nicht. Nach zweien in Folge gilt es für alle weiteren,
    // bis er doch einen nennt – einmal kann Pech sein.
    private const int MostAgain = 5;

    private readonly IWindowSystem _system;
    private readonly TimeProvider _time;
    private readonly DispatcherTimer _timer;
    private readonly List<Window> _dialogs = [];
    private Window? _target;
    private long _since;
    private bool _had;
    private int _again;
    private bool _unlisted;
    private int _unlistedInRow;

    public DesktopFront(IWindowSystem system, TimeProvider? time = null)
    {
        (_system, _time) = (system, time ?? TimeProvider.System);
        _timer = new DispatcherTimer { Interval = Every };
        _timer.Tick += (_, _) => Look();
    }

    /// <summary>Nachgesehen oder geholt, für das Protokoll eines Prüflaufs.</summary>
    public static Action<string>? Trace { get; set; }

    /// <summary>Ob noch nachgesehen wird.</summary>
    internal bool IsLooking => _timer.IsEnabled;

    public bool IsInFront(Window window)
        => DialogFocus.IsInFront(_system.Where(window), _system.IsManaged, _system.IsActiveOurs) && !_system.IsElsewhere;

    public bool HasFocus(Window window) => window.IsActive || _system.Where(window) == FocusSpot.Here;

    public void Attention(Window window, bool on) => _system.SetUrgent(window, on);

    public void Opened(Window dialog, Window owner)
    {
        _had = IsInFront(owner);
        _dialogs.Add(dialog);
        Follow(dialog);
    }

    public void Leaving(Window dialog, Window owner)
    {
        _had = _system.Where(dialog) switch
        {
            FocusSpot.Here or FocusSpot.Ours => true,
            FocusSpot.Nowhere => _had,
            _ => false,
        };
        _system.AllowInput(owner);
        if (_system.Where(dialog) == FocusSpot.Here)
        {
            // Solange es den Dialog noch gibt: Ginge der Fokus mit ihm, müsste der Fenstermanager ihn weitergeben.
            _system.Focus(owner);
        }
    }

    public void Closed(Window dialog, Window owner)
    {
        _dialogs.Remove(dialog);
        Follow(_dialogs.LastOrDefault() ?? owner);
        Look();
    }

    internal void Look()
    {
        if (_target is not { IsVisible: true } target)
        {
            _timer.Stop();
            return;
        }

        var isDialog = _dialogs.Count > 0;
        var since = _time.GetElapsedTime(_since);
        var spot = _system.Where(target);
        var shown = !isDialog || _system.IsShown(target);
        if (shown && isDialog)
        {
            _unlistedInRow = 0;
        }

        if (!shown && !_unlisted && _unlistedInRow < 2)
        {
            // Unter sway bekäme er beim Erscheinen den Fokus. Ist der Benutzer anderswo, wartet er, bis er wiederkommt.
            if (spot == FocusSpot.Foreign || _system.IsElsewhere)
            {
                (_had, _since) = (false, _time.GetTimestamp());
                return;
            }

            _had |= spot != FocusSpot.Nowhere;
            if (_again >= MostAgain)
            {
                (_unlisted, _unlistedInRow) = (true, _unlistedInRow + 1);
            }
            else if (since >= DialogFocus.Noticed)
            {
                Trace?.Invoke("front: show again");
                _again++;
                _since = _time.GetTimestamp();
                _system.ShowAgain(target);
            }

            if (!_unlisted)
            {
                return;
            }
        }

        if (DialogFocus.Fetches(spot, isDialog, _had, since, _system.IsActiveOurs))
        {
            Trace?.Invoke($"front: fetch from {spot} after {since.TotalMilliseconds:F0}");
            _system.Focus(target);
        }
        else if (spot != FocusSpot.Nowhere)
        {
            _had = spot != FocusSpot.Foreign;
        }

        if (!isDialog && since >= DialogFocus.Settles)
        {
            _timer.Stop();
        }
    }

    private void Follow(Window target)
    {
        (_target, _since, _again, _unlisted) = (target, _time.GetTimestamp(), 0, false);
        _timer.Start();
    }
}

/// <summary>Ohne X-Server (Wayland direkt, Tests): was Avalonia selbst weiß, und niemand holt einen Fokus.</summary>
internal sealed class PlainWindows : IWindowSystem
{
    public FocusSpot Where(Window window) => window.IsActive ? FocusSpot.Here : IsActiveOurs ? FocusSpot.Ours : FocusSpot.Foreign;

    public bool IsManaged => true;

    public bool IsElsewhere => false;

    public bool IsShown(Window window) => true;

    public void ShowAgain(Window window)
    {
    }

    public bool IsActiveOurs => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows.Any(window => window.IsActive) == true;

    public void Focus(Window window)
    {
    }

    public void AllowInput(Window window)
    {
    }

    public void SetUrgent(Window window, bool urgent)
    {
    }
}
