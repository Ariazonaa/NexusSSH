using System.Collections.Concurrent;
using System.Diagnostics;
using NexusSSH.Core.Terminals;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Hält den Tastaturfokus des X-Servers dort, wo er hingehört: in der Terminal-Seite oder im Fenster der App. Die Seite ist ein
/// Fenster von GTK, das ohne XEmbed in dem von Avalonia steckt; von selbst gingen die Tasten an das, was gerade unter dem
/// Zeiger liegt. Was zu tun ist, entscheidet <see cref="FocusArbiter"/>; hier wird nachgesehen und ausgeführt, auf einem
/// eigenen Thread mit einer eigenen Verbindung – beides blockiert weder die Oberfläche noch GTK.
/// <list type="bullet">
/// <item>Die Zeit kommt vom Server, und <em>vor</em> dem Nachsehen. Setzt unterdessen jemand anderes den Fokus, ist sie zu
/// alt, und der Server verwirft unseren Wechsel. Wie alt sie sein darf: <see cref="FocusTime"/>. Mit <c>CurrentTime</c> gewänne
/// er immer und stähle den Fokus.</item>
/// <item>In die Seite führt eine Nachricht <c>WM_TAKE_FOCUS</c> an ihr Fenster: GDK setzt dann selbst sein
/// Fokusfenster, in seiner eigenen Fehlerfalle. Das ist ein unsichtbares Fenster neben dem Zeiger, alle Tasten gehen dorthin.
/// </item>
/// <item>Beide Fenster werden beobachtet: Ein Fenstermanager kann den Fokus verspätet noch einmal setzen.</item>
/// </list>
/// </summary>
internal sealed class X11Focus : IFocusMover
{
    // So lange nach einem Klick gehört ein Wechsel noch zu ihm.
    private static readonly TimeSpan ClickCounts = TimeSpan.FromMilliseconds(500);

    private readonly FocusArbiter _arbiter = new();
    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Queue<Xcb.Event> _read = new();
    private readonly Action<Exception> _log;
    private readonly Thread _thread;
    private readonly Lock _closing = new();
    private readonly uint _app;
    private readonly nint _connection;
    private readonly uint _root;
    private readonly uint _helper;
    private readonly uint _protocols;
    private readonly uint _takeFocus;
    private readonly uint _userTimeWindow;
    private readonly uint _wake;
    private readonly uint _time;
    private uint _page;
    private uint _focusWindow;
    private FocusPlace _place;
    private FocusPlace? _told;
    private int _unanswered;
    private uint? _seen;
    private TimeSpan? _clicked;
    private TimeSpan? _again;
    private bool _closed;
    private volatile bool _stop;
    private volatile FocusPlace _shown;

    private X11Focus(nint connection, int screen, uint app, Action<Exception> log)
    {
        (_connection, _app, _log) = (connection, app, log);
        _root = Xcb.Root(connection, screen);
        _helper = Xcb.CreateHelper(connection, _root);
        _protocols = Xcb.Intern(connection, "WM_PROTOCOLS");
        _takeFocus = Xcb.Intern(connection, "WM_TAKE_FOCUS");
        _userTimeWindow = Xcb.Intern(connection, "_NET_WM_USER_TIME_WINDOW");
        _wake = Xcb.Intern(connection, "_NEXUSSSH_WAKE");
        _time = Xcb.Intern(connection, "_NEXUSSSH_TIME");
        _thread = new Thread(Run) { Name = "x11-focus", IsBackground = true };
    }

    /// <summary>Beobachtet den Fokus dieses Fensters der App. <c>null</c> ohne Verbindung zum X-Server.</summary>
    public static X11Focus? Start(uint app, Action<Exception> log)
    {
        var connection = Xcb.Connect(0, out var screen);
        if (connection == 0 || Xcb.HasError(connection) != 0)
        {
            if (connection != 0)
            {
                Xcb.Disconnect(connection);
            }

            return null;
        }

        var focus = new X11Focus(connection, screen, app, log);
        focus._thread.Start();
        return focus;
    }

    /// <summary>Der Fokus liegt jetzt woanders – vom eigenen Thread. Dazu, ob die Seite Tasten annehmen darf.</summary>
    public event Action<FocusPlace, bool>? PlaceChanged;

    /// <summary>Nachgebessert oder aufgegeben, für das Protokoll eines Prüflaufs; nichts davon sagt, was getippt wurde.</summary>
    public event Action<string>? Trace;

    /// <summary>Das Fenster der Seite; 0, wenn es keine mehr gibt.</summary>
    public void SetPage(uint page) => Do(() =>
    {
        (_page, _focusWindow) = (page, page == 0 ? 0 : Xcb.WindowProperty(_connection, page, _userTimeWindow));
        if (page != 0)
        {
            Listen(page);
            Tell($"app {_app:x} page {page:x} focus {_focusWindow:x}");
        }
    });

    public void Wish(FocusWish wish) => Do(() =>
    {
        if (_arbiter.Wish != wish)
        {
            Tell("wish " + wish);
        }

        (_arbiter.Wish, _unanswered) = (wish, 0);
    });

    public void Lock(bool locked) => Do(() =>
    {
        if (_arbiter.IsLocked != locked)
        {
            Tell(locked ? "locked" : "unlocked");
        }

        (_arbiter.IsLocked, _unanswered) = (locked, 0);
    });

    /// <summary>Der Benutzer hat in die Seite geklickt. Aufgegeben ist damit nichts mehr.</summary>
    public void Click() => Do(() =>
    {
        _clicked = _clock.Elapsed;
        _arbiter.Renew();
    });

    /// <summary>Die App will es noch einmal. Aufgegeben ist damit nichts mehr.</summary>
    public void Renew() => Do(_arbiter.Renew);

    /// <summary>
    /// Wartet, bis alles ausgeführt ist, was bis hier verlangt wurde, und der Fokus die Seite verlassen hat – höchstens so
    /// lange. Für die Stellen, hinter denen er dort nicht mehr liegen darf (ein Dialog geht auf, das Fenster schließt).
    /// </summary>
    public bool WaitUntilOut(TimeSpan longest)
    {
        var started = Stopwatch.StartNew();
        while (started.Elapsed < longest && !_stop)
        {
            // Nach jedem Befehl wird einmal nachgesehen; der zweite meldet, dass das für alles davor geschehen ist.
            var done = new ManualResetEventSlim();
            Do(() => { });
            Do(done.Set);
            if (!done.Wait(longest))
            {
                return false;
            }

            if (_shown is not (FocusPlace.Page or FocusPlace.Frame))
            {
                return true;
            }

            Thread.Sleep(1);
        }

        return false;
    }

    public void Dispose()
    {
        if (_stop)
        {
            return;
        }

        _stop = true;
        Wake();
        if (Thread.CurrentThread != _thread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }
    }

    private void Do(Action command)
    {
        _commands.Enqueue(command);
        Wake();
    }

    // Die Verbindung gehört dem Thread; nach seinem Ende gibt es sie nicht mehr.
    private void Wake()
    {
        lock (_closing)
        {
            if (!_closed)
            {
                Xcb.Post(_connection, _helper, _wake);
            }
        }
    }

    private void Run()
    {
        try
        {
            Listen(_app);
            Look();
            while (!_stop && Xcb.HasError(_connection) == 0)
            {
                var look = false;
                while (Next(out var next))
                {
                    look |= Counts(next);
                }

                // Was der Reihe nach verlangt wurde, zählt einzeln: Auf jeden Wunsch wird einmal nachgesehen.
                if (_commands.TryDequeue(out var command))
                {
                    command();
                    look = true;
                }

                var now = _clock.Elapsed;
                if (look || (_again is { } again && now >= again))
                {
                    Look();
                    continue;
                }

                // Ein Ereignis kann beim Lesen einer Antwort schon mitgekommen sein; dann weckt der Server nicht mehr.
                if (_commands.IsEmpty && _read.Count == 0 && !Peek())
                {
                    Xcb.Wait(_connection, _again is { } due ? Math.Max(1, (int)(due - now).TotalMilliseconds + 1) : -1);
                }
            }
        }
        catch (Exception exception)
        {
            // Bewusst jede: Auf diesem Thread finge sie sonst niemand, und das Programm endete.
            _log(exception);
        }
        finally
        {
            lock (_closing)
            {
                (_stop, _closed) = (true, true);
                Xcb.Disconnect(_connection);
            }
        }
    }

    // Ohne das erfährt es nicht, wenn ein anderer den Fokus versetzt; nachgesehen wird trotzdem bei jedem Wunsch.
    private void Listen(uint window)
    {
        if (!Xcb.Listen(_connection, window, Xcb.FocusChangeMask))
        {
            _log(new IOException($"The X server does not report the focus of window {window:x}."));
        }
    }

    private bool Next(out Xcb.Event next) => _read.TryDequeue(out next) || Xcb.TryNext(_connection, out next);

    private bool Peek()
    {
        if (!Xcb.TryNext(_connection, out var next))
        {
            return false;
        }

        _read.Enqueue(next);
        return true;
    }

    private static bool Counts(Xcb.Event next)
        => next.Type is Xcb.FocusIn or Xcb.FocusOut
            && next.FocusMode is not (Xcb.NotifyGrab or Xcb.NotifyUngrab)
            && next.Detail != Xcb.NotifyPointer;

    private void Look()
    {
        for (var round = 0; round < 8; round++)
        {
            _place = Where();
            TellPlace();
            var now = _clock.Elapsed;
            var decision = _arbiter.Decide(_place, now);
            _again = decision.Again is { } again ? now + again : null;
            if (decision.GaveUp)
            {
                Tell($"gave up at {_place}");
                return;
            }

            switch (decision.Step)
            {
                case FocusStep.TakePage:
                    TakePage(decision.Repair);
                    return;

                // Gilt gleich; nachgesehen wird trotzdem, denn der Server sagt nicht, wenn er es verwarf.
                case FocusStep.TakeApp:
                    TakeApp(decision.Repair);
                    break;

                default:
                    return;
            }
        }
    }

    private void TellPlace()
    {
        _shown = _place;
        if (_told == _place)
        {
            return;
        }

        (_told, _unanswered, _seen) = (_place, 0, ServerTime());

        Tell("at " + _place);
        PlaceChanged?.Invoke(_place, _arbiter.KeysAllowed);
    }

    private FocusPlace Where()
    {
        var focus = Xcb.Focus(_connection);
        if (focus <= 1)
        {
            return FocusPlace.None;
        }

        // Nur ein Fenster unter der Seite, nie die Seite selbst, bekommt die Tasten, gleich wo der Zeiger steht.
        for (var (window, depth) = (focus, 0); window != 0 && depth < 64; (window, depth) = (Xcb.Parent(_connection, window), depth + 1))
        {
            if (_page != 0 && (window == _page || window == _focusWindow))
            {
                return focus == _page ? FocusPlace.Frame : FocusPlace.Page;
            }

            if (window == _app)
            {
                return FocusPlace.App;
            }
        }

        return FocusPlace.Foreign;
    }

    private void TakePage(bool repair)
    {
        if (_page == 0)
        {
            return;
        }

        var time = Time(repair);
        if (Where() is not (FocusPlace.App or FocusPlace.Frame))
        {
            return;
        }

        // Kam auf die Nachricht nichts, setzt der nächste Versuch das Fokusfenster selbst.
        var direct = _unanswered++ > 0 && _focusWindow != 0;
        Tell($"take page {time} {(direct ? "direct" : "by gdk")}");
        if (direct)
        {
            Xcb.SetFocus(_connection, _focusWindow, time);
        }
        else
        {
            Xcb.Send(_connection, _page, _protocols, _takeFocus, time);
        }

        _ = Xcb.Flush(_connection);
    }

    private void TakeApp(bool repair)
    {
        // Verwarf der Server den ersten Versuch und liegt der Fokus noch hier, war nur die Zeit zu alt.
        for (var round = 0; round < 2; round++)
        {
            var time = Time(repair);
            if (Where() is not (FocusPlace.Page or FocusPlace.Frame))
            {
                return;
            }

            _unanswered++;
            Tell($"take app {time}");
            Xcb.SetFocus(_connection, _app, time);
        }
    }

    // Beim Nachbessern hat gerade jemand anderes den Fokus gesetzt, vielleicht zweimal nacheinander.
    private uint Time(bool repair)
        => FocusTime.Of(ServerTime(), _seen, repair || _unanswered > 0 || (_clicked is { } clicked && _clock.Elapsed - clicked < ClickCounts));

    // Eine Zeit gibt der Server nur mit einem Ereignis her.
    private uint ServerTime()
    {
        Xcb.Touch(_connection, _helper, _time);
        _ = Xcb.Flush(_connection);
        while (Xcb.WaitNext(_connection, out var next))
        {
            if (next.Type == Xcb.PropertyNotify && next.Window == _helper && next.Atom == _time)
            {
                return next.Time;
            }

            _read.Enqueue(next);
        }

        throw new IOException("The connection to the X server is gone.");
    }

    private void Tell(string what) => Trace?.Invoke($"{_clock.Elapsed.TotalMilliseconds:F0} {what}");
}
