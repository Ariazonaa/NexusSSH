using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using NexusSSH.Core.Services;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Was ein Dialog vom X-Server und vom Fenstermanager braucht, über eine eigene Verbindung; alles auf dem Thread der Oberfläche.
/// </summary>
internal sealed class X11Windows : IWindowSystem
{
    // WM_HINTS: welche Angaben gelten, und die beiden, um die es geht.
    private const int HintsLength = 9;
    private const uint InputGiven = 1;
    private const uint Urgent = 1 << 8;

    private readonly Sway _sway = new();
    private readonly nint _connection;
    private readonly uint _root;
    private readonly uint _helper;
    private readonly uint _hints;
    private readonly uint _time;
    private readonly uint _active;
    private readonly uint _check;
    private readonly uint _clients;
    private readonly uint _state;
    private readonly uint _attention;
    private readonly uint _startupId;
    private readonly uint _text;
    private readonly uint _infoBegin;
    private readonly uint _info;

    private X11Windows(nint connection, int screen)
    {
        _connection = connection;
        _root = Xcb.Root(connection, screen);
        _helper = Xcb.CreateHelper(connection, _root);
        _hints = Xcb.Intern(connection, "WM_HINTS");
        _time = Xcb.Intern(connection, "_NEXUSSSH_TIME");
        _active = Xcb.Intern(connection, "_NET_ACTIVE_WINDOW");
        _check = Xcb.Intern(connection, "_NET_SUPPORTING_WM_CHECK");
        _clients = Xcb.Intern(connection, "_NET_CLIENT_LIST");
        _state = Xcb.Intern(connection, "_NET_WM_STATE");
        _attention = Xcb.Intern(connection, "_NET_WM_STATE_DEMANDS_ATTENTION");
        _startupId = Xcb.Intern(connection, "_NET_STARTUP_ID");
        _text = Xcb.Intern(connection, "UTF8_STRING");
        _infoBegin = Xcb.Intern(connection, "_NET_STARTUP_INFO_BEGIN");
        _info = Xcb.Intern(connection, "_NET_STARTUP_INFO");
    }

    /// <summary>
    /// Ein Start, den der Desktop verfolgt (<see cref="StartupNotice"/>), ist bei diesem Fenster angekommen: Die Startanzeige endet.
    /// Mit <paramref name="show"/> (ein zweiter Start) bittet die App den Fenstermanager außerdem, das Fenster zu zeigen – mit der Zeit
    /// des Klicks, der den Start auslöste. Ob es nach vorn darf, entscheidet er: Hat der Benutzer seither woanders weitergemacht, nicht.
    /// Ohne diese Zeit wird nur hervorgehoben.
    /// </summary>
    public void Started(Window window, string token, bool show)
    {
        if (show && Xid(window) is not 0 and var xid && StartupNotice.Time(token) is { } time)
        {
            Xcb.SetText(_connection, xid, _startupId, _text, token);
            Xcb.SendRoot(_connection, _root, xid, _active, 1 /* ein Programm, kein Pager */, time, 0, 0);
        }

        Xcb.Broadcast(_connection, _root, _helper, _infoBegin, _info, StartupNotice.Pieces("remove: ID=" + token));
    }

    /// <summary><c>null</c> ohne Verbindung zum X-Server.</summary>
    public static X11Windows? Connect()
    {
        try
        {
            var connection = Xcb.Connect(0, out var screen);
            if (connection != 0 && Xcb.HasError(connection) == 0)
            {
                return new X11Windows(connection, screen);
            }

            if (connection != 0)
            {
                Xcb.Disconnect(connection);
            }
        }
        catch (DllNotFoundException)
        {
        }

        return null;
    }

    public FocusSpot Where(Window window)
    {
        var focus = Xcb.Focus(_connection);
        if (focus <= 1)
        {
            return FocusSpot.Nowhere;
        }

        var here = Xid(window);
        var ours = Ours().ToHashSet();
        for (var (at, depth) = (focus, 0); at != 0 && depth < 64; (at, depth) = (Xcb.Parent(_connection, at), depth + 1))
        {
            if (at == here)
            {
                return FocusSpot.Here;
            }

            if (ours.Contains(at))
            {
                return FocusSpot.Ours;
            }
        }

        return FocusSpot.Foreign;
    }

    public bool IsManaged => Xcb.WindowProperty(_connection, _root, _check) != 0;

    public bool IsActiveOurs => Xcb.WindowProperty(_connection, _root, _active) is not 0 and var active && Ours().Contains(active);

    public bool IsElsewhere => _sway.IsElsewhere(Environment.GetEnvironmentVariable("SWAYSOCK"), Environment.ProcessId);

    public bool IsShown(Window window) => !IsManaged || Xid(window) is not (not 0 and var xid) || Xcb.Lists(_connection, _root, _clients, xid) != false;

    public void ShowAgain(Window window)
    {
        if (Xid(window) is not 0 and var xid)
        {
            Xcb.Remap(_connection, _root, xid);
        }
    }

    // Die Zeit kommt vor dem Nachsehen: Setzt unterdessen jemand anderes den Fokus, ist unsere die ältere, und der Server verwirft sie.
    public void Focus(Window window)
    {
        var time = ServerTime();
        if (Xid(window) is not 0 and var xid && Where(window) is FocusSpot.Nowhere or FocusSpot.Ours)
        {
            Xcb.SetFocus(_connection, xid, time);
        }
    }

    public void AllowInput(Window window) => ChangeHints(window, hints => (hints[0], hints[1]) = (hints[0] | InputGiven, 1));

    public void SetUrgent(Window window, bool urgent)
    {
        ChangeHints(window, hints => hints[0] = urgent ? hints[0] | Urgent : hints[0] & ~Urgent);
        if (Xid(window) is not 0 and var xid)
        {
            Xcb.SendRoot(_connection, _root, xid, _state, urgent ? 1u : 0u, _attention, 0, 1);
        }
    }

    private static uint Xid(Window window) => window.TryGetPlatformHandle() is { HandleDescriptor: "XID" } handle ? (uint)handle.Handle : 0;

    private static IEnumerable<uint> Ours()
        => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows.Select(Xid).Where(xid => xid != 0) ?? [];

    private void ChangeHints(Window window, Action<uint[]> change)
    {
        if (Xid(window) is not 0 and var xid)
        {
            var hints = Xcb.Words(_connection, xid, _hints, HintsLength) ?? new uint[HintsLength];
            change(hints);

            // Erst wenn der Server es hat, geht es weiter: Was danach kommt, sieht der Fenstermanager danach.
            Xcb.Replace(_connection, xid, _hints, _hints, hints);
        }
    }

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
        }

        return 0;
    }
}
