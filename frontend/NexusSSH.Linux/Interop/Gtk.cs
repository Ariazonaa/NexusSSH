using System.Runtime.InteropServices;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Was von GTK 3, GDK, GLib und WebKitGTK gebraucht wird – Bibliotheken des Systems, nicht mitgeliefert. Alles davon nur auf
/// dem Thread von GTK (<see cref="Post"/>).
/// </summary>
internal static partial class Gtk
{
    private const string LibGtk = "libgtk-3.so.0";
    private const string LibGdk = "libgdk-3.so.0";
    private const string LibGLib = "libglib-2.0.so.0";
    private const string LibGObject = "libgobject-2.0.so.0";
    private const string LibGio = "libgio-2.0.so.0";

    /// <summary>Die Fassung, die libsoup 3 nimmt; mit der älteren (4.0) läuft die App nicht.</summary>
    public const string LibWebKit = "libwebkit2gtk-4.1.so.0";

    public const int True = 1;
    public const int False = 0;

    public const int KeyPressMask = 1 << 10;
    public const int KeyReleaseMask = 1 << 11;

    public const int FocusChange = 12;
    private const int PriorityHigh = -100;
    private const int PriorityLow = 300;

    [StructLayout(LayoutKind.Sequential)]
    public struct FocusEvent
    {
        public int Type;
        public nint Window;

        /// <summary>1: ausgedacht (von uns oder vom WebView-Control), 0: vom X-Server.</summary>
        public sbyte SendEvent;

        public short In;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ButtonEvent
    {
        public int Type;
        public nint Window;
        public sbyte SendEvent;
        public uint Time;
        public double X;
        public double Y;
        public nint Axes;
        public uint State;
        public uint Button;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct List
    {
        public nint Data;
        public nint Next;
        public nint Previous;
    }

    [LibraryImport(LibGLib)]
    private static unsafe partial uint g_timeout_add_full(int priority, uint interval, delegate* unmanaged[Cdecl]<nint, int> function, nint data, nint notify);

    [LibraryImport(LibGLib)]
    public static partial void g_free(nint memory);

    [LibraryImport(LibGLib)]
    public static partial void g_list_free(nint list);

    [LibraryImport(LibGLib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial uint g_quark_from_string(string text);

    [LibraryImport(LibGLib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint g_error_new_literal(uint domain, int code, string message);

    [LibraryImport(LibGLib)]
    public static partial void g_error_free(nint error);

    [LibraryImport(LibGObject)]
    public static partial nint g_object_ref(nint instance);

    [LibraryImport(LibGObject)]
    public static partial void g_object_unref(nint instance);

    [LibraryImport(LibGObject, StringMarshalling = StringMarshalling.Utf8)]
    public static unsafe partial nuint g_signal_connect_data(nint instance, string signal, void* handler, nint data, nint destroy, int flags);

    [LibraryImport(LibGObject)]
    public static partial void g_signal_handler_disconnect(nint instance, nuint handler);

    [LibraryImport(LibGObject, StringMarshalling = StringMarshalling.Utf8)]
    public static partial uint g_signal_lookup(string name, nuint type);

    [LibraryImport(LibGObject)]
    public static partial uint g_signal_handlers_block_matched(nint instance, int mask, uint signal, uint detail, nint closure, nint function, nint data);

    [LibraryImport(LibGObject)]
    public static partial uint g_signal_handlers_unblock_matched(nint instance, int mask, uint signal, uint detail, nint closure, nint function, nint data);

    [LibraryImport(LibGio)]
    public static partial nint g_memory_input_stream_new_from_data(nint data, nint length, nint destroy);

    [LibraryImport(LibGtk)]
    public static partial nint gtk_widget_get_toplevel(nint widget);

    [LibraryImport(LibGtk)]
    public static partial nint gtk_widget_get_window(nint widget);

    [LibraryImport(LibGtk)]
    public static partial nuint gtk_widget_get_type();

    [LibraryImport(LibGtk)]
    public static partial void gtk_widget_set_sensitive(nint widget, int sensitive);

    [LibraryImport(LibGtk)]
    public static partial void gtk_widget_grab_focus(nint widget);

    [LibraryImport(LibGtk)]
    public static partial int gtk_widget_send_focus_change(nint widget, nint focusEvent);

    [LibraryImport(LibGtk, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void gtk_window_set_title(nint window, string title);

    [LibraryImport(LibGtk)]
    private static partial nint gtk_clipboard_get(nint selection);

    [LibraryImport(LibGtk)]
    private static unsafe partial void gtk_clipboard_request_text(nint clipboard, delegate* unmanaged[Cdecl]<nint, nint, nint, void> received, nint data);

    [LibraryImport(LibGtk)]
    public static partial nint gtk_settings_get_default();

    [LibraryImport(LibGtk, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void gtk_settings_set_string_property(nint settings, string name, string value, string origin);

    [LibraryImport(LibGtk, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void gtk_settings_reset_property(nint settings, string name);

    [LibraryImport(LibGtk)]
    public static partial nint gtk_im_multicontext_new();

    [LibraryImport(LibGtk)]
    private static partial nint gtk_im_multicontext_get_context_id(nint context);

    [LibraryImport(LibGdk)]
    public static partial nint gdk_event_new(int type);

    [LibraryImport(LibGdk)]
    public static partial void gdk_event_free(nint created);

    [LibraryImport(LibGdk)]
    public static partial int gdk_window_get_events(nint window);

    [LibraryImport(LibGdk)]
    public static partial void gdk_window_set_events(nint window, int events);

    [LibraryImport(LibGdk)]
    public static partial nint gdk_window_peek_children(nint window);

    [LibraryImport(LibGdk)]
    public static partial int gdk_window_has_native(nint window);

    [LibraryImport(LibGdk)]
    public static partial nint gdk_x11_window_get_xid(nint window);

    [LibraryImport(LibGdk)]
    public static partial nint gdk_window_get_display(nint window);

    [LibraryImport(LibGdk)]
    public static partial void gdk_x11_display_error_trap_push(nint display);

    [LibraryImport(LibGdk)]
    public static partial int gdk_x11_display_error_trap_pop(nint display);

    [LibraryImport(LibWebKit)]
    public static partial nint webkit_web_view_get_context(nint view);

    [LibraryImport(LibWebKit)]
    public static partial nint webkit_web_view_get_settings(nint view);

    [LibraryImport(LibWebKit, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void webkit_web_view_load_uri(nint view, string uri);

    [LibraryImport(LibWebKit)]
    public static partial void webkit_web_view_terminate_web_process(nint view);

    [LibraryImport(LibWebKit)]
    public static partial int webkit_web_view_get_is_web_process_responsive(nint view);

    [LibraryImport(LibWebKit)]
    public static partial nint webkit_navigation_policy_decision_get_navigation_action(nint decision);

    [LibraryImport(LibWebKit)]
    public static partial nint webkit_navigation_action_get_request(nint action);

    [LibraryImport(LibWebKit)]
    private static partial nint webkit_uri_request_get_uri(nint request);

    [LibraryImport(LibWebKit)]
    public static partial void webkit_policy_decision_use(nint decision);

    [LibraryImport(LibWebKit)]
    public static partial void webkit_policy_decision_ignore(nint decision);

    [LibraryImport(LibWebKit)]
    public static partial void webkit_permission_request_deny(nint request);

    [LibraryImport(LibWebKit)]
    public static partial void webkit_file_chooser_request_cancel(nint request);

    [LibraryImport(LibWebKit)]
    public static partial void webkit_download_cancel(nint download);

    [LibraryImport(LibWebKit)]
    public static partial nint webkit_web_context_get_security_manager(nint context);

    [LibraryImport(LibWebKit, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void webkit_security_manager_register_uri_scheme_as_secure(nint manager, string scheme);

    [LibraryImport(LibWebKit, StringMarshalling = StringMarshalling.Utf8)]
    public static unsafe partial void webkit_web_context_register_uri_scheme(nint context, string scheme, delegate* unmanaged[Cdecl]<nint, nint, void> function, nint data, nint destroy);

    [LibraryImport(LibWebKit)]
    private static partial nint webkit_uri_scheme_request_get_uri(nint request);

    [LibraryImport(LibWebKit, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void webkit_uri_scheme_request_finish(nint request, nint stream, long length, string contentType);

    [LibraryImport(LibWebKit)]
    public static partial void webkit_uri_scheme_request_finish_error(nint request, nint error);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_enable_webgl")]
    public static partial void SetWebGl(nint settings, int enabled);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_enable_webaudio")]
    public static partial void SetWebAudio(nint settings, int enabled);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_enable_media")]
    public static partial void SetMedia(nint settings, int enabled);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_enable_media_stream")]
    public static partial void SetMediaStream(nint settings, int enabled);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_enable_mediasource")]
    public static partial void SetMediaSource(nint settings, int enabled);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_enable_html5_database")]
    public static partial void SetDatabase(nint settings, int enabled);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_enable_html5_local_storage")]
    public static partial void SetLocalStorage(nint settings, int enabled);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_enable_page_cache")]
    public static partial void SetPageCache(nint settings, int enabled);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_enable_back_forward_navigation_gestures")]
    public static partial void SetGestures(nint settings, int enabled);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_javascript_can_open_windows_automatically")]
    public static partial void SetOpensWindows(nint settings, int enabled);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_enable_fullscreen")]
    public static partial void SetFullscreen(nint settings, int enabled);

    [LibraryImport(LibWebKit, EntryPoint = "webkit_settings_set_enable_developer_extras")]
    public static partial void SetDeveloperExtras(nint settings, int enabled);

    /// <summary>
    /// Führt etwas demnächst auf dem Thread von GTK aus, vor dem, was dort schon wartet. Nicht über
    /// <c>g_main_context_invoke</c>: Gehört der Kontext gerade niemandem, liefe es auf dem Thread des Aufrufers.
    /// </summary>
    public static unsafe void Post(Action action)
        => _ = g_timeout_add_full(PriorityHigh, 0, &RunOnce, GCHandle.ToIntPtr(GCHandle.Alloc(action)), 0);

    /// <summary>Wie <see cref="Post"/>; die Aufgabe ist fertig, wenn es lief, und trägt, was es ergab.</summary>
    public static Task<T> PostAsync<T>(Func<T> action)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                done.SetResult(action());
            }
            catch (Exception exception)
            {
                done.SetException(exception);
            }
        });
        return done.Task;
    }

    /// <summary>Fertig, wenn der Thread von GTK alles getan hat, was dort bis jetzt wartete.</summary>
    public static unsafe Task SettleAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = g_timeout_add_full(PriorityLow, 0, &RunOnce, GCHandle.ToIntPtr(GCHandle.Alloc((Action)done.SetResult)), 0);
        return done.Task;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int RunOnce(nint data)
    {
        var handle = GCHandle.FromIntPtr(data);
        var action = (Action)handle.Target!;
        handle.Free();
        try
        {
            action();
        }
        catch (Exception exception)
        {
            // Bewusst jede: Durch GLib hindurch kommt keine, das Programm endete.
            Failed?.Invoke(exception);
        }

        return False;
    }

    /// <summary>Der zuletzt irgendwo markierte Text (PRIMARY); <c>null</c>, wenn es keinen gibt. Von jedem Thread aus.</summary>
    public static unsafe Task<string?> ReadSelectionAsync()
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() => gtk_clipboard_request_text(
            gtk_clipboard_get(1 /* GDK_SELECTION_PRIMARY */),
            &OnSelection,
            GCHandle.ToIntPtr(GCHandle.Alloc(done))));
        return done.Task;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void OnSelection(nint clipboard, nint text, nint data)
    {
        var handle = GCHandle.FromIntPtr(data);
        var done = (TaskCompletionSource<string?>)handle.Target!;
        handle.Free();
        done.SetResult(Marshal.PtrToStringUTF8(text));
    }

    /// <summary>Die Taste eines Mausklicks (GdkEventButton).</summary>
    public static unsafe uint ButtonOf(nint pressed) => ((ButtonEvent*)pressed)->Button;

    /// <summary>Etwas auf dem Thread von GTK scheiterte.</summary>
    public static event Action<Exception>? Failed;

    /// <summary>Meldet einen Fehler aus einem Rückruf.</summary>
    public static void Report(Exception exception) => Failed?.Invoke(exception);

    /// <summary>Die Adresse, um die es bei einer Entscheidung geht; <c>null</c> ohne eine.</summary>
    public static string? UriOf(nint decision)
        => webkit_navigation_policy_decision_get_navigation_action(decision) is var action and not 0
            && webkit_navigation_action_get_request(action) is var request and not 0
            ? Marshal.PtrToStringUTF8(webkit_uri_request_get_uri(request))
            : null;

    public static string? RequestedUri(nint request) => Marshal.PtrToStringUTF8(webkit_uri_scheme_request_get_uri(request));

    public static string? ContextOf(nint multicontext) => Marshal.PtrToStringUTF8(gtk_im_multicontext_get_context_id(multicontext));
}
