using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NexusSSH.Linux.Controls;
using static NexusSSH.Linux.Interop.Gtk;

namespace NexusSSH.Linux.Interop;

/// <summary>Was an der Seite schiefging.</summary>
internal enum PageFailure
{
    /// <summary>Ihr Prozess ist abgestürzt oder wurde beendet.</summary>
    Crashed,

    /// <summary>Sie antwortet seit einer Weile nicht mehr.</summary>
    Hangs,

    /// <summary>Ihr Fenster ist fort; ein Neuladen brächte es nicht wieder.</summary>
    Gone,
}

/// <summary>
/// Die Seite von GTK aus: was sie darf, welche Tasten sie bekommt und ob sie noch lebt. Alles hier läuft auf dem Thread von GTK,
/// außer wo es anders dasteht; die Meldungen kommen auch von dort.
/// <para>
/// <b>Tasten.</b> Eine Taste, die die Seite bekommt, geht an den Server. Deshalb gibt es ein Tor (<see cref="KeysAllowed"/>):
/// Ist es zu, verwirft das Fenster von GTK jede Taste, noch bevor WebKit oder eine Eingabemethode sie sieht – gleich, wo der
/// Fokus des X-Servers liegt, denn der hinkt hinterher. Wer das Tor schließt, wartet auf niemanden. Dazu wählt das Fenster
/// keine Tasten aus: Steht der Zeiger über dem Terminal, während ein Feld der App den Fokus hat, reicht der X-Server sie an die
/// App weiter. Die Tasten der Seite kommen über das Fokusfenster von GDK (<see cref="X11Focus"/>).
/// </para>
/// <para>
/// <b>Was GTK für den Fokus hält,</b> bestimmt allein die App: Meldungen des X-Servers darüber werden verworfen. Das
/// WebView-Control meldete eine verspätete sonst an Avalonia weiter, und das holte den Fokus zurück ins Terminal, nachdem
/// der Benutzer es verlassen hat.
/// </para>
/// </summary>
internal sealed unsafe class GtkBridge : IKeyGate
{
    private const int MatchId = 1;
    private const int Swapped = 2;
    private const int After = 1;

    private readonly nint _view;
    private readonly nint _toplevel;
    private readonly nint _context;
    private readonly uint _focusIn;
    private readonly uint _focusOut;
    private readonly GCHandle _self;
    private readonly List<(nint Instance, nuint Handler)> _signals = [];
    private readonly KeyGate _gate;
    private readonly MiddleClick _middle = new(TimeProvider.System);
    private int _load;
    private bool _disposed;
    private bool _locked;

    private GtkBridge(nint view)
    {
        _view = view;
        _toplevel = gtk_widget_get_toplevel(view);
        _context = webkit_web_view_get_context(view);
        g_object_ref(_view);
        g_object_ref(_toplevel);
        g_object_ref(_context);
        _self = GCHandle.Alloc(this);
        _gate = new KeyGate { Owner = this };
        _focusIn = g_signal_lookup("focus-in-event", gtk_widget_get_type());
        _focusOut = g_signal_lookup("focus-out-event", gtk_widget_get_type());

        Xid = (uint)gdk_x11_window_get_xid(gtk_widget_get_window(_toplevel));
        Harden();
        Serve();

        Guard("key-press-event", (delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnKey);
        Guard("key-release-event", (delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnKey);
        Guard("focus-in-event", (delegate* unmanaged[Cdecl]<nint, FocusEvent*, nint, int>)&OnFocus);
        Guard("focus-out-event", (delegate* unmanaged[Cdecl]<nint, FocusEvent*, nint, int>)&OnFocus);
        Connect(_toplevel, "realize", (delegate* unmanaged[Cdecl]<nint, nint, void>)&OnShown, After);
        Connect(_toplevel, "unrealize", (delegate* unmanaged[Cdecl]<nint, nint, void>)&OnVanished);
        Connect(_toplevel, "map-event", (delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnMapped);
        Connect(_view, "button-press-event", (delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnButton);
        StripKeys();
    }

    /// <summary>Das Fenster der Seite für den X-Server.</summary>
    public uint Xid { get; private set; }

    /// <summary>
    /// Ob die Seite Tasten bekommt. Von jedem Thread aus zu setzen, und es gilt sofort: Eine Taste, die GTK danach sieht,
    /// kommt nicht mehr in die Seite.
    /// </summary>
    public bool KeysAllowed
    {
        get => _gate.Open;
        set
        {
            _gate.Open = value;
            if (!value)
            {
                _middle.Forget();
            }

            GateMoved?.Invoke(value);
        }
    }

    /// <summary>Das Tor für die Tasten ging auf oder zu.</summary>
    public event Action<bool>? GateMoved;

    /// <summary>Sie hängt oder ist abgestürzt – und beim wievielten Laden.</summary>
    public event Action<PageFailure, int>? Failed;

    /// <summary>Das Fenster der Seite ist fort, bevor sich jemand abgemeldet hat.</summary>
    public event Action? Vanished;

    /// <summary>Der Benutzer hat in die Seite geklickt.</summary>
    public event Action? Clicked;

    /// <summary>Eine Taste kam durch oder wurde verworfen – nie, welche.</summary>
    public event Action<bool>? KeySeen;

    /// <summary>Legt die Brücke an; danach darf die Seite geladen werden. Von jedem Thread aus.</summary>
    public static Task<GtkBridge> AttachAsync(nint view)
    {
        // Bis GTK so weit ist, kann die Seite schon abgebaut sein; ihr Speicher darf es nicht.
        _ = g_object_ref(view);
        return PostAsync(() =>
        {
            try
            {
                return gtk_widget_get_window(gtk_widget_get_toplevel(view)) == 0
                    ? throw new InvalidOperationException("The window of the terminal page is gone.")
                    : new GtkBridge(view);
            }
            finally
            {
                g_object_unref(view);
            }
        });
    }

    /// <summary>Lädt die Seite (neu). Von jedem Thread aus.</summary>
    /// <param name="number">Das wievielte Mal: Was davor geschah, gilt der Seite von vorher.</param>
    public void Load(int number) => Run(() =>
    {
        _load = number;
        webkit_web_view_load_uri(_view, TerminalFiles.Page);
    });

    /// <summary>Beendet ihren Prozess: Aus einer, die nicht mehr antwortet, wird eine abgestürzte.</summary>
    public void Terminate() => Run(() => webkit_web_view_terminate_web_process(_view));

    /// <summary>
    /// Ein Dialog ist offen: Die Seite nimmt auch die Maus nicht an. Sonst machte ein Klick in sie das Terminal zu dem, was
    /// die Tasten bekommt. Von jedem Thread aus.
    /// </summary>
    public void Lock(bool locked)
    {
        _middle.Forget();
        Run(() =>
        {
            if (_locked != locked)
            {
                _locked = locked;
                gtk_widget_set_sensitive(_toplevel, locked ? False : True);

                // Ein Klick, der bis hier noch ankam.
                _middle.Forget();
            }
        });
    }

    /// <summary>
    /// Ob die Seite sich für fokussiert halten soll (Cursor, Eingabemethode). Von jedem Thread aus.
    /// </summary>
    public void Activate(bool active) => Run(() =>
    {
        if (active && !_gate.Open)
        {
            return;
        }

        // Dem WebView-Control verschwiegen: Es gäbe dies als Fokus an Avalonia weiter, das ihn gerade vergeben hat.
        _ = g_signal_handlers_block_matched(_view, MatchId, _focusIn, 0, 0, 0, 0);
        _ = g_signal_handlers_block_matched(_view, MatchId, _focusOut, 0, 0, 0, 0);
        try
        {
            if (active)
            {
                gtk_widget_grab_focus(_view);
            }

            var change = (FocusEvent*)gdk_event_new(FocusChange);
            change->Window = g_object_ref(gtk_widget_get_window(_toplevel));
            change->SendEvent = 1;
            change->In = active ? (short)1 : (short)0;
            _ = gtk_widget_send_focus_change(_toplevel, (nint)change);
            gdk_event_free((nint)change);
        }
        finally
        {
            _ = g_signal_handlers_unblock_matched(_view, MatchId, _focusIn, 0, 0, 0, 0);
            _ = g_signal_handlers_unblock_matched(_view, MatchId, _focusOut, 0, 0, 0, 0);
        }
    });

    /// <summary>
    /// Der Text, der zuletzt irgendwo markiert wurde – nur, wenn der Benutzer gerade mit der mittleren Taste in die Seite
    /// geklickt hat, und je Klick einmal; sonst <c>null</c>. Von jedem Thread aus.
    /// </summary>
    public Task<string?> ReadSelectionAsync() => _middle.Take() ? Gtk.ReadSelectionAsync() : Task.FromResult<string?>(null);

    /// <summary>Der Name des Fensters, den eine Sprachausgabe ansagt. Von jedem Thread aus.</summary>
    public void SetTitle(string title) => Run(() => gtk_window_set_title(_toplevel, title));

    /// <summary>
    /// Meldet alles ab; die Seite selbst gehört dem WebView-Control. Nur das Tor bleibt, zu, solange es ihr Fenster gibt. Von
    /// jedem Thread aus.
    /// </summary>
    public void Dispose()
    {
        _gate.Shut();
        _middle.Forget();
        Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _gate.Owner = null;
            foreach (var (instance, handler) in _signals)
            {
                g_signal_handler_disconnect(instance, handler);
            }

            // Das Schema bleibt beim Kontext gemeldet und hängt an nichts von hier.
            g_object_unref(_context);
            g_object_unref(_toplevel);
            g_object_unref(_view);
            _self.Free();
        });
    }

    // Nach dem Abmelden gibt es die Fenster vielleicht nicht mehr. Was hier festgehalten wird, lebt bis dahin.
    private void Run(Action action) => Post(() =>
    {
        if (!_disposed && gtk_widget_get_window(_toplevel) != 0)
        {
            action();
        }
    });

    private void Connect(nint instance, string signal, void* handler, int flags = 0)
        => _signals.Add((instance, g_signal_connect_data(instance, signal, handler, GCHandle.ToIntPtr(_self), 0, flags)));

    // Diese vier bleiben, bis das Fenster fort ist: Ginge das Tor mit der Brücke, nähme GTK bis dahin wieder jede Taste an.
    // Sie halten deshalb nur sich selbst fest.
    private void Guard(string signal, void* handler)
        => _ = g_signal_connect_data(_toplevel, signal, handler, GCHandle.ToIntPtr(GCHandle.Alloc(_gate)), (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&Free, 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Free(nint data, nint closure) => GCHandle.FromIntPtr(data).Free();

    // Ob GTK Tasten annimmt. Einmal geschlossen, bleibt es zu.
    private sealed class KeyGate
    {
        private volatile bool _open;
        private volatile bool _shut;

        public volatile GtkBridge? Owner;

        public bool Open
        {
            get => _open && !_shut;
            set => _open = value;
        }

        public void Shut() => _shut = true;
    }

    // --- Was die Seite darf ---

    private void Harden()
    {
        // Nichts davon braucht sie. Speichern, abspielen, aufnehmen kann sie damit nicht, und es wird nicht einmal geladen.
        var settings = webkit_web_view_get_settings(_view);
        SetWebGl(settings, False);
        SetWebAudio(settings, False);
        SetMedia(settings, False);
        SetMediaStream(settings, False);
        SetMediaSource(settings, False);
        SetDatabase(settings, False);
        SetLocalStorage(settings, False);
        SetPageCache(settings, False);
        SetGestures(settings, False);
        SetOpensWindows(settings, False);
        SetFullscreen(settings, False);
        SetDeveloperExtras(settings, False);

        // Sie bleibt, wo sie ist, fragt nach nichts, zeigt keine Dialoge, öffnet kein Menü, lädt nichts herunter.
        Connect(_view, "decide-policy", (delegate* unmanaged[Cdecl]<nint, nint, int, nint, int>)&OnPolicy);
        Connect(_view, "permission-request", (delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnPermission);
        Connect(_view, "run-file-chooser", (delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnFileChooser);
        Connect(_context, "download-started", (delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnDownload);
        Connect(_view, "create", (delegate* unmanaged[Cdecl]<nint, nint>)&Nothing, Swapped);
        foreach (var signal in (string[])["script-dialog", "context-menu", "print", "enter-fullscreen", "authenticate", "show-notification", "query-permission-state"])
        {
            Connect(_view, signal, (delegate* unmanaged[Cdecl]<nint, int>)&Refuse, Swapped);
        }

        Connect(_view, "web-process-terminated", (delegate* unmanaged[Cdecl]<nint, int, nint, void>)&OnTerminated);
        Connect(_view, "notify::is-web-process-responsive", (delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnResponsive);
    }

    // Jeder Wirt hat seinen eigenen Kontext (der des WebView-Controls, ohne Speicher auf der Platte).
    private void Serve()
    {
        // „Sicher“ heißt hier nur: Die Seite darf in die Zwischenablage schreiben, wenn der Benutzer etwas tut.
        webkit_security_manager_register_uri_scheme_as_secure(webkit_web_context_get_security_manager(_context), TerminalFiles.Scheme);
        webkit_web_context_register_uri_scheme(_context, TerminalFiles.Scheme, &OnRequest, 0, 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRequest(nint request, nint data)
    {
        try
        {
            if (TerminalFiles.Shared.Find(RequestedUri(request)) is { } file)
            {
                var stream = g_memory_input_stream_new_from_data(file.Memory, file.Length, 0);
                webkit_uri_scheme_request_finish(request, stream, file.Length, file.Type);
                g_object_unref(stream);
                return;
            }

            var error = g_error_new_literal(g_quark_from_string("nexusssh"), 404, "not found");
            webkit_uri_scheme_request_finish_error(request, error);
            g_error_free(error);
        }
        catch (Exception exception)
        {
            Report(exception);
        }
    }

    // Der Adapter des WebView-Controls hört vorher und entscheidet nichts, solange niemand an ihm NavigationStarted hört.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnPolicy(nint view, nint decision, int type, nint data)
    {
        // 0: hier weiter, 1: ein neues Fenster.
        if (type == 0 && string.Equals(UriOf(decision), TerminalFiles.Page, StringComparison.Ordinal))
        {
            webkit_policy_decision_use(decision);
        }
        else
        {
            webkit_policy_decision_ignore(decision);
        }

        return True;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnPermission(nint view, nint request, nint data)
    {
        webkit_permission_request_deny(request);
        return True;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnFileChooser(nint view, nint request, nint data)
    {
        webkit_file_chooser_request_cancel(request);
        return True;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDownload(nint context, nint download, nint data) => webkit_download_cancel(download);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Refuse(nint data) => True;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Nothing(nint data) => 0;

    // --- Ob sie noch lebt ---

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnTerminated(nint view, int reason, nint data) => Tell(data, bridge => bridge.Failed?.Invoke(PageFailure.Crashed, bridge._load));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnResponsive(nint view, nint property, nint data) => Tell(data, bridge =>
    {
        if (webkit_web_view_get_is_web_process_responsive(bridge._view) == False)
        {
            bridge.Failed?.Invoke(PageFailure.Hangs, bridge._load);
        }
    });

    // --- Tasten und Fokus ---

    // Vor allem, was GTK mit einer Taste täte.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnKey(nint widget, nint pressed, nint data)
    {
        // Im Zweifel nicht in die Seite.
        var gate = GCHandle.FromIntPtr(data).Target as KeyGate;
        var passes = gate is { Open: true };
        Tell(gate?.Owner, bridge =>
        {
            bridge._middle.Forget();
            bridge.KeySeen?.Invoke(passes);
        });
        return passes ? False : True;
    }

    // Nur was wir selbst sagen, gilt; was der X-Server meldet, sieht GTK nicht.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnFocus(nint widget, FocusEvent* change, nint data)
    {
        Tell((GCHandle.FromIntPtr(data).Target as KeyGate)?.Owner, bridge => bridge.StripKeysSoon());
        return change->SendEvent == 0 ? True : False;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnButton(nint widget, nint pressed, nint data)
    {
        Tell(data, bridge =>
        {
            bridge._middle.Press(ButtonOf(pressed) == 2);
            bridge.Clicked?.Invoke();
        });
        return False;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnShown(nint widget, nint data) => Tell(data, bridge => bridge.StripKeysSoon());

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnMapped(nint widget, nint mapped, nint data)
    {
        Tell(data, bridge => bridge.StripKeysSoon());
        return False;
    }

    // Vor allen anderen: Eine Nummer, die es nicht mehr gibt, gehört vielleicht bald einem fremden Fenster.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnVanished(nint widget, nint data) => Tell(data, bridge =>
    {
        bridge.KeysAllowed = false;
        bridge.Xid = 0;
        bridge.Vanished?.Invoke();
    });

    private static void Tell(nint data, Action<GtkBridge> action) => Tell(GCHandle.FromIntPtr(data).Target as GtkBridge, action);

    private static void Tell(GtkBridge? to, Action<GtkBridge> action)
    {
        try
        {
            if (to is { _disposed: false } bridge)
            {
                action(bridge);
            }
        }
        catch (Exception exception)
        {
            // Durch GLib hindurch kommt keine Ausnahme.
            Report(exception);
        }
    }

    // Erst danach: Eine Eingabemethode (xim) macht das Fenster von WebKit beim ersten Fokus zu einem eigenen des X-Servers,
    // und das wählt dann selbst Tasten aus.
    private void StripKeysSoon() => Run(StripKeys);

    private void StripKeys()
    {
        if (gtk_widget_get_window(_toplevel) is var window and not 0)
        {
            StripKeys(window);
        }
    }

    private static void StripKeys(nint window)
    {
        if (gdk_window_has_native(window) != False)
        {
            var events = gdk_window_get_events(window);
            if ((events & (KeyPressMask | KeyReleaseMask)) != 0)
            {
                // Nur hier, mit der Falle von GDK: Ein Fenster kann unterdessen fort sein.
                var display = gdk_window_get_display(window);
                gdk_x11_display_error_trap_push(display);
                gdk_window_set_events(window, events & ~(KeyPressMask | KeyReleaseMask));
                _ = gdk_x11_display_error_trap_pop(display);
            }
        }

        // Die Liste gehört GDK.
        for (var child = (List*)gdk_window_peek_children(window); child != null; child = (List*)child->Next)
        {
            StripKeys(child->Data);
        }
    }
}
