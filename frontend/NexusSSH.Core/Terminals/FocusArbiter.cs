namespace NexusSSH.Core.Terminals;

/// <summary>Wer die Tasten bekommen soll.</summary>
public enum FocusWish
{
    App,
    Terminal,
}

/// <summary>Wo der Tastaturfokus des X-Servers gerade liegt.</summary>
public enum FocusPlace
{
    /// <summary>Nirgends, oder dort, wo der Zeiger gerade steht.</summary>
    None,

    /// <summary>In einem Fenster, das nicht zu diesem Hauptfenster gehört.</summary>
    Foreign,

    /// <summary>In dem Fenster, dessen Tasten die App selbst liest.</summary>
    App,

    /// <summary>Im Fokusfenster der Seite: Alle Tasten gehen dorthin, gleich wo der Zeiger steht.</summary>
    Page,

    /// <summary>In der Seite, aber neben ihrem Fokusfenster: Dort bekäme sie die Tasten nur unter dem Zeiger.</summary>
    Frame,
}

/// <summary>Was zu tun ist.</summary>
public enum FocusStep
{
    Nothing,
    TakePage,
    TakeApp,
}

/// <param name="Step">Was zu tun ist.</param>
/// <param name="Again">Wann spätestens noch einmal nachzusehen ist, auch wenn sich nichts meldet.</param>
/// <param name="GaveUp">Gerade aufgegeben: Jemand anderes setzt den Fokus immer wieder zurück.</param>
/// <param name="Repair">Verlangt hat es niemand neu: Der Fokus lag richtig, oder der Wechsel dorthin kam nicht an.</param>
public readonly record struct FocusDecision(FocusStep Step, TimeSpan? Again = null, bool GaveUp = false, bool Repair = false);

/// <summary>
/// Entscheidet, wohin der Tastaturfokus eines Fensters gehört, in dem ein fremdes Fenster steckt (die Terminal-Seite unter
/// Linux: ein Fenster von GTK im Fenster von Avalonia, ohne XEmbed – der X-Server weiß nicht, wer von beiden gemeint ist).
/// Nur Regeln, kein X: Wo der Fokus liegt, sieht jemand anderes nach, und der führt auch aus, was hier herauskommt.
/// <list type="bullet">
/// <item>Es zählt, was zuletzt gewünscht ist, nicht der Verlauf. Ist das Fenster gesperrt (ein Dialog ist offen, es schließt),
/// gilt immer die App.</item>
/// <item>Liegt der Fokus woanders oder nirgends, geschieht nichts: Die App nimmt ihn sich nie.</item>
/// <item>Höchstens ein Wechsel ist unterwegs; der nächste kommt, wenn er angekommen ist oder nach
/// <see cref="Underway"/>. Der X-Server verwirft einen Wechsel still, wenn unterdessen jemand anderes ihn setzte.</item>
/// <item>Manche Fenstermanager (xfwm4, sway) setzen den Fokus verspätet noch einmal. Das wird zurückgenommen, höchstens
/// <see cref="MaxRepairs"/> Mal in <see cref="RepairSpan"/>; danach hört es auf, statt sich zu streiten, und sieht nach
/// <see cref="FirstRest"/> bzw. <see cref="Rest"/> noch einmal nach: Meldete sich niemand, läge der Fokus sonst für immer falsch.</item>
/// </list>
/// Ob die Seite eine Taste überhaupt annehmen darf (<see cref="KeysAllowed"/>), hängt nicht davon ab, wo der Fokus liegt: Auch
/// solange er noch falsch liegt, bekommt sie keine. Nicht thread-sicher.
/// </summary>
public sealed class FocusArbiter
{
    /// <summary>So lange darf ein Wechsel unterwegs sein.</summary>
    public static readonly TimeSpan Underway = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// So lange darf es ein Nachbessern sein. Kürzer: Wer den Fokus einmal verspätet setzt, setzt ihn manchmal gleich noch
    /// einmal (wlroots), und unterdessen kommt keine Taste an.
    /// </summary>
    public static readonly TimeSpan RepairUnderway = TimeSpan.FromMilliseconds(50);

    /// <summary>In dieser Zeit wird höchstens <see cref="MaxRepairs"/> Mal nachgebessert.</summary>
    public static readonly TimeSpan RepairSpan = TimeSpan.FromMilliseconds(200);

    /// <summary>So lange ist nach dem Aufgeben höchstens Ruhe; dann wird es wieder versucht, auch wenn sich nichts meldet.</summary>
    public static readonly TimeSpan Rest = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Beim ersten Mal nur so lange: wlroots setzt den Fokus nach einem Menü ein paar Mal nacheinander und ist dann still –
    /// unterdessen kommt keine Taste an.
    /// </summary>
    public static readonly TimeSpan FirstRest = TimeSpan.FromMilliseconds(250);

    /// <summary>Wer binnen dieser Zeit wieder aufgeben muss, hat es mit einem Streit zu tun.</summary>
    private static readonly TimeSpan Quarrel = TimeSpan.FromSeconds(3);

    public const int MaxRepairs = 3;

    /// <summary>Mehr Wechsel in einer Sekunde sind kein Mensch, sondern zwei Programme, die sich nicht einig werden.</summary>
    public const int MaxStepsPerSecond = 30;

    private readonly Queue<TimeSpan> _repairs = new();
    private readonly Queue<TimeSpan> _steps = new();
    private FocusWish _wish = FocusWish.App;
    private bool _locked;
    private FocusStep _underway;
    private FocusPlace _from;
    private TimeSpan _since;
    private TimeSpan _limit;
    private bool _wished = true;
    private TimeSpan? _gaveUp;
    private TimeSpan? _lastGaveUp;
    private TimeSpan _rest;

    /// <summary>Was die Oberfläche will.</summary>
    public FocusWish Wish
    {
        get => _wish;
        set
        {
            if (_wish != value)
            {
                _wish = value;
                Renew();
            }
        }
    }

    /// <summary>Das Fenster ist gesperrt (ein Dialog ist offen) oder schließt.</summary>
    public bool IsLocked
    {
        get => _locked;
        set
        {
            if (_locked != value)
            {
                _locked = value;

                // Auf einen von vorher wartet die Sperre nicht: Unterdessen kann der Fokus fort und wieder da gewesen sein.
                _underway = FocusStep.Nothing;
                Renew();
            }
        }
    }

    /// <summary>Wohin der Fokus gehört.</summary>
    public FocusWish Wanted => _locked ? FocusWish.App : _wish;

    /// <summary>Ob die Seite Tasten annehmen darf.</summary>
    public bool KeysAllowed => Wanted == FocusWish.Terminal;

    /// <summary>Was zu tun ist, wenn der Fokus jetzt dort liegt.</summary>
    /// <param name="now">Eine Uhr, die nur vorwärts geht.</param>
    public FocusDecision Decide(FocusPlace place, TimeSpan now)
    {
        // Nicht bei uns: nichts tun, und was davor war, zählt nicht mehr.
        if (place is FocusPlace.None or FocusPlace.Foreign)
        {
            _underway = FocusStep.Nothing;
            Renew();
            return default;
        }

        var step = Wanted switch
        {
            FocusWish.Terminal when place != FocusPlace.Page => FocusStep.TakePage,
            FocusWish.App when place != FocusPlace.App => FocusStep.TakeApp,
            _ => FocusStep.Nothing,
        };
        if (step == FocusStep.Nothing)
        {
            _underway = FocusStep.Nothing;
            return default;
        }

        // Einer ist unterwegs, und der Fokus liegt noch, wo er vorher lag.
        if (_underway == step && _from == place && now - _since < _limit)
        {
            return new FocusDecision(FocusStep.Nothing, _limit - (now - _since));
        }

        // Unter einem Dialog tippt vielleicht jemand ein Passwort: Hinaus geht es, so oft es nötig ist. Was bremst, gilt einem
        // Streit, in dem beide Seiten recht haben können.
        if (!_locked && Brake(now) is { } brake)
        {
            return brake;
        }

        var repair = !_wished;
        (_underway, _from, _since, _limit, _wished) = (step, place, now, repair ? RepairUnderway : Underway, false);
        return new FocusDecision(step, _limit, Repair: repair);
    }

    private FocusDecision? Brake(TimeSpan now)
    {
        if (_gaveUp is { } gaveUp)
        {
            if (now - gaveUp < _rest)
            {
                return new FocusDecision(FocusStep.Nothing, _rest - (now - gaveUp));
            }

            Renew();
        }

        Forget(_steps, now, TimeSpan.FromSeconds(1));
        if (_steps.Count >= MaxStepsPerSecond)
        {
            return new FocusDecision(FocusStep.Nothing, _steps.Peek() + TimeSpan.FromSeconds(1) - now);
        }

        if (!_wished)
        {
            Forget(_repairs, now, RepairSpan);
            if (_repairs.Count >= MaxRepairs)
            {
                _underway = FocusStep.Nothing;
                _rest = _lastGaveUp is { } last && now - last < Quarrel ? Rest : FirstRest;
                (_gaveUp, _lastGaveUp) = (now, now);
                return new FocusDecision(FocusStep.Nothing, _rest, GaveUp: true);
            }

            _repairs.Enqueue(now);
        }

        _steps.Enqueue(now);
        return null;
    }

    /// <summary>
    /// Der Benutzer hat es noch einmal verlangt, etwa mit einem Klick, oder es hat sich etwas geändert: Der erste Wechsel
    /// danach ist keine Nachbesserung, und aufgegeben ist nichts. Was unterwegs ist, bleibt es.
    /// </summary>
    public void Renew()
    {
        _wished = true;
        _gaveUp = null;
        _repairs.Clear();
    }

    private static void Forget(Queue<TimeSpan> times, TimeSpan now, TimeSpan span)
    {
        while (times.TryPeek(out var oldest) && now - oldest >= span)
        {
            times.Dequeue();
        }
    }
}
