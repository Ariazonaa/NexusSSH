using System.Runtime.InteropServices;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Was von libxcb gebraucht wird. XCB statt Xlib: Fehler kommen als Werte zurück – der Fehlerbehandler von Xlib ist einer je
/// Prozess, GDK und WebKit setzen ihn selbst um –, und eine Verbindung darf von mehreren Threads benutzt werden.
/// </summary>
internal static partial class Xcb
{
    private const string Library = "libxcb.so.1";

    public const byte FocusIn = 9;
    public const byte FocusOut = 10;
    public const byte PropertyNotify = 28;

    public const byte NotifyGrab = 1;
    public const byte NotifyUngrab = 2;
    public const byte NotifyPointer = 5;

    public const uint FocusChangeMask = 1 << 21;
    public const uint PropertyChangeMask = 1 << 22;

    private const byte UnmapNotify = 18;
    private const byte ClientMessage = 33;
    private const uint EventMaskValue = 1 << 11;
    private const byte Format32 = 32;
    private const byte InputOnly = 2;

    // SubstructureNotify und SubstructureRedirect: Das liest der Fenstermanager.
    private const uint RedirectMask = (1 << 19) | (1 << 20);

    [StructLayout(LayoutKind.Sequential)]
    private struct Cookie
    {
        public uint Sequence;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenIterator
    {
        public nint Data;
        public int Remaining;
        public int Index;
    }

    /// <summary>Ein Ereignis, so weit es hier zählt: Alle sind 32 Byte lang.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    public struct Event
    {
        [FieldOffset(0)]
        public byte Type;

        /// <summary>Bei einem Wechsel des Fokus: wohin im Baum der Fenster er ging.</summary>
        [FieldOffset(1)]
        public byte Detail;

        [FieldOffset(4)]
        public uint Window;

        [FieldOffset(8)]
        public byte FocusMode;

        [FieldOffset(8)]
        public uint Atom;

        [FieldOffset(12)]
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Reply
    {
        public byte Type;
        public byte Detail;
        public ushort Sequence;
        public uint Length;
        public uint First;
        public uint Second;
        public uint Third;
    }

    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private struct ClientMessageData
    {
        public byte Type;
        public byte Format;
        public ushort Sequence;
        public uint Window;
        public uint MessageType;
        public uint Data0;
        public uint Data1;
        public uint Data2;
        public uint Data3;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFile
    {
        public int File;
        public short Events;
        public short Returned;
    }

    [LibraryImport(Library, EntryPoint = "xcb_connect")]
    public static partial nint Connect(nint display, out int screen);

    [LibraryImport(Library, EntryPoint = "xcb_disconnect")]
    public static partial void Disconnect(nint connection);

    [LibraryImport(Library, EntryPoint = "xcb_connection_has_error")]
    public static partial int HasError(nint connection);

    [LibraryImport(Library, EntryPoint = "xcb_flush")]
    public static partial int Flush(nint connection);

    [LibraryImport(Library, EntryPoint = "xcb_poll_for_event")]
    private static partial nint PollForEvent(nint connection);

    [LibraryImport(Library, EntryPoint = "xcb_wait_for_event")]
    private static partial nint WaitForEvent(nint connection);

    [LibraryImport(Library)]
    private static partial int xcb_get_file_descriptor(nint connection);

    [LibraryImport(Library)]
    private static partial uint xcb_generate_id(nint connection);

    [LibraryImport(Library)]
    private static partial nint xcb_get_setup(nint connection);

    [LibraryImport(Library)]
    private static partial ScreenIterator xcb_setup_roots_iterator(nint setup);

    [LibraryImport(Library)]
    private static partial void xcb_screen_next(ref ScreenIterator iterator);

    [LibraryImport(Library)]
    private static unsafe partial Cookie xcb_create_window(nint connection, byte depth, uint window, uint parent, short x, short y, ushort width, ushort height, ushort border, ushort windowClass, uint visual, uint valueMask, uint* values);

    [LibraryImport(Library)]
    private static unsafe partial Cookie xcb_change_window_attributes_checked(nint connection, uint window, uint valueMask, uint* values);

    [LibraryImport(Library)]
    private static unsafe partial Cookie xcb_change_property(nint connection, byte mode, uint window, uint property, uint type, byte format, uint length, void* data);

    [LibraryImport(Library)]
    private static unsafe partial Cookie xcb_send_event_checked(nint connection, byte propagate, uint destination, uint eventMask, void* data);

    [LibraryImport(Library)]
    private static unsafe partial Cookie xcb_send_event(nint connection, byte propagate, uint destination, uint eventMask, void* data);

    [LibraryImport(Library)]
    private static partial Cookie xcb_set_input_focus_checked(nint connection, byte revertTo, uint focus, uint time);

    [LibraryImport(Library)]
    private static partial Cookie xcb_map_window(nint connection, uint window);

    [LibraryImport(Library)]
    private static partial Cookie xcb_unmap_window(nint connection, uint window);

    [LibraryImport(Library)]
    private static partial nint xcb_request_check(nint connection, Cookie cookie);

    [LibraryImport(Library)]
    private static partial Cookie xcb_get_input_focus(nint connection);

    [LibraryImport(Library)]
    private static partial nint xcb_get_input_focus_reply(nint connection, Cookie cookie, nint error);

    [LibraryImport(Library)]
    private static partial Cookie xcb_query_tree(nint connection, uint window);

    [LibraryImport(Library)]
    private static partial nint xcb_query_tree_reply(nint connection, Cookie cookie, out nint error);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial Cookie xcb_intern_atom(nint connection, byte onlyIfExists, ushort length, string name);

    [LibraryImport(Library)]
    private static partial nint xcb_intern_atom_reply(nint connection, Cookie cookie, nint error);

    [LibraryImport(Library)]
    private static partial Cookie xcb_get_property(nint connection, byte delete, uint window, uint property, uint type, uint offset, uint length);

    [LibraryImport(Library)]
    private static partial nint xcb_get_property_reply(nint connection, Cookie cookie, out nint error);

    [LibraryImport(Library)]
    private static partial nint xcb_get_property_value(nint reply);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void Free(nint memory);

    [LibraryImport("libc", EntryPoint = "poll")]
    private static partial int Poll(ref PollFile files, ulong count, int timeout);

    /// <summary>Das nächste Ereignis, wenn schon eines da ist.</summary>
    public static bool TryNext(nint connection, out Event next) => Take(PollForEvent(connection), out next);

    /// <summary>Wartet auf das nächste Ereignis. <c>false</c>, wenn die Verbindung abriss.</summary>
    public static bool WaitNext(nint connection, out Event next) => Take(WaitForEvent(connection), out next);

    private static unsafe bool Take(nint memory, out Event taken)
    {
        if (memory == 0)
        {
            taken = default;
            return false;
        }

        taken = *(Event*)memory;

        // Das oberste Bit sagt nur, dass jemand es geschickt hat.
        taken.Type &= 0x7f;
        Free(memory);
        return true;
    }

    /// <summary>Wartet, bis vom Server etwas kommt oder die Zeit um ist (−1: ohne Grenze).</summary>
    public static void Wait(nint connection, int milliseconds)
    {
        var file = new PollFile { File = xcb_get_file_descriptor(connection), Events = 1 };
        _ = Poll(ref file, 1, milliseconds);
    }

    public static unsafe uint Root(nint connection, int screen)
    {
        var screens = xcb_setup_roots_iterator(xcb_get_setup(connection));
        for (; screen > 0 && screens.Remaining > 1; screen--)
        {
            xcb_screen_next(ref screens);
        }

        return *(uint*)screens.Data;
    }

    /// <summary>Ein Fenster, das nie jemand sieht: Es bekommt Nachrichten an sich selbst und die Zeit des Servers.</summary>
    public static unsafe uint CreateHelper(nint connection, uint root)
    {
        var window = xcb_generate_id(connection);
        var mask = PropertyChangeMask;
        xcb_create_window(connection, 0, window, root, -1, -1, 1, 1, 0, InputOnly, 0, EventMaskValue, &mask);
        return window;
    }

    public static unsafe bool Listen(nint connection, uint window, uint mask)
        => Succeeded(connection, xcb_change_window_attributes_checked(connection, window, EventMaskValue, &mask));

    /// <summary>Ändert eine Eigenschaft, ohne dass sich etwas ändert: Der Server meldet es mit seiner Zeit.</summary>
    public static unsafe void Touch(nint connection, uint window, uint property)
        => xcb_change_property(connection, 2 /* Append */, window, property, 19 /* INTEGER */, Format32, 0, null);

    /// <summary>Schickt eine Nachricht an ein Fenster, und zwar nur dem, der es angelegt hat.</summary>
    public static unsafe bool Send(nint connection, uint window, uint type, uint data0, uint data1)
    {
        var message = new ClientMessageData { Type = ClientMessage, Format = Format32, Window = window, MessageType = type, Data0 = data0, Data1 = data1 };
        return Succeeded(connection, xcb_send_event_checked(connection, 0, window, 0, &message));
    }

    /// <summary>Wie <see cref="Send"/>, ohne auf eine Antwort zu warten: zum Wecken, von jedem Thread aus.</summary>
    public static unsafe void Post(nint connection, uint window, uint type)
    {
        var message = new ClientMessageData { Type = ClientMessage, Format = Format32, Window = window, MessageType = type };
        _ = xcb_send_event(connection, 0, window, 0, &message);
        _ = Flush(connection);
    }

    /// <summary>
    /// Verlangt den Fokus für ein Fenster; verschwindet es, bekommt ihn das darüber. <c>false</c> bei einem Fehler. Ist die
    /// Zeit zu alt, verwirft der Server es ohne Fehler – deshalb danach nachsehen.
    /// </summary>
    public static bool SetFocus(nint connection, uint window, uint time)
        => Succeeded(connection, xcb_set_input_focus_checked(connection, 2 /* Parent */, window, time));

    private static bool Succeeded(nint connection, Cookie cookie)
    {
        var error = xcb_request_check(connection, cookie);
        if (error == 0)
        {
            return true;
        }

        Free(error);
        return false;
    }

    /// <summary>Wer den Fokus hat: 0 niemand, 1 wer unter dem Zeiger liegt, sonst ein Fenster.</summary>
    public static unsafe uint Focus(nint connection)
    {
        var reply = xcb_get_input_focus_reply(connection, xcb_get_input_focus(connection), 0);
        if (reply == 0)
        {
            return 0;
        }

        var focus = ((Reply*)reply)->First;
        Free(reply);
        return focus;
    }

    /// <summary>Das Fenster darüber; 0, wenn es keines gibt oder dieses unterdessen fort ist.</summary>
    public static unsafe uint Parent(nint connection, uint window)
    {
        var reply = xcb_query_tree_reply(connection, xcb_query_tree(connection, window), out var error);
        if (reply == 0)
        {
            Free(error);
            return 0;
        }

        // First ist das oberste Fenster des Bildschirms.
        var parent = ((Reply*)reply)->Second;
        Free(reply);
        return parent;
    }

    public static unsafe uint Intern(nint connection, string name)
    {
        var reply = xcb_intern_atom_reply(connection, xcb_intern_atom(connection, 0, (ushort)name.Length, name), 0);
        if (reply == 0)
        {
            return 0;
        }

        var atom = ((Reply*)reply)->First;
        Free(reply);
        return atom;
    }

    /// <summary>Die Eigenschaft eines Fensters, die ein Fenster nennt; 0 ohne sie.</summary>
    public static unsafe uint WindowProperty(nint connection, uint window, uint property)
    {
        var reply = xcb_get_property_reply(connection, xcb_get_property(connection, 0, window, property, 33 /* WINDOW */, 0, 1), out var error);
        if (reply == 0)
        {
            Free(error);
            return 0;
        }

        // Detail ist die Breite der Werte, Third ihre Zahl.
        var found = ((Reply*)reply)->Third == 1 && ((Reply*)reply)->Detail == Format32
            ? *(uint*)xcb_get_property_value(reply)
            : 0;
        Free(reply);
        return found;
    }

    /// <summary>Ob eine Eigenschaft, die Fenster aufzählt, dieses nennt; <c>null</c>, wenn es sie nicht gibt.</summary>
    public static unsafe bool? Lists(nint connection, uint window, uint property, uint listed)
    {
        var reply = xcb_get_property_reply(connection, xcb_get_property(connection, 0, window, property, 33 /* WINDOW */, 0, 64 * 1024), out var error);
        if (reply == 0)
        {
            Free(error);
            return null;
        }

        bool? found = ((Reply*)reply)->Detail == Format32
            ? new ReadOnlySpan<uint>((void*)xcb_get_property_value(reply), (int)((Reply*)reply)->Third).Contains(listed)
            : null;
        Free(reply);
        return found;
    }

    /// <summary>Nimmt ein Fenster vom Bildschirm und zeigt es wieder; der Fenstermanager fängt damit von vorn an (ICCCM 4.1.4).</summary>
    public static unsafe void Remap(nint connection, uint root, uint window)
    {
        var gone = new ClientMessageData { Type = UnmapNotify, Window = root, MessageType = window };
        _ = xcb_unmap_window(connection, window);
        _ = xcb_send_event(connection, 0, root, RedirectMask, &gone);
        _ = xcb_map_window(connection, window);
        _ = Focus(connection);
    }

    /// <summary>Die Werte einer Eigenschaft, genau so viele; <c>null</c>, wenn es sie so nicht gibt.</summary>
    public static unsafe uint[]? Words(nint connection, uint window, uint property, int count)
    {
        var reply = xcb_get_property_reply(connection, xcb_get_property(connection, 0, window, property, 0, 0, (uint)count), out var error);
        if (reply == 0)
        {
            Free(error);
            return null;
        }

        var found = ((Reply*)reply)->Third == count && ((Reply*)reply)->Detail == Format32
            ? new ReadOnlySpan<uint>((void*)xcb_get_property_value(reply), count).ToArray()
            : null;
        Free(reply);
        return found;
    }

    /// <summary>Ersetzt eine Eigenschaft und wartet, bis der Server es getan hat.</summary>
    public static unsafe void Replace(nint connection, uint window, uint property, uint type, uint[] words)
    {
        fixed (uint* data = words)
        {
            xcb_change_property(connection, 0 /* Replace */, window, property, type, Format32, (uint)words.Length, data);
        }

        _ = Focus(connection);
    }

    /// <summary>
    /// Schickt Text in Stücken zu 20 Bytes an alle, die am Wurzelfenster auf Eigenschaften lauschen (startup-notification): das erste
    /// Stück als <paramref name="first"/>, die übrigen als <paramref name="more"/>.
    /// </summary>
    public static unsafe void Broadcast(nint connection, uint root, uint window, uint first, uint more, IReadOnlyList<byte[]> pieces)
    {
        var message = stackalloc byte[32];
        for (var index = 0; index < pieces.Count; index++)
        {
            new Span<byte>(message, 32).Clear();
            message[0] = ClientMessage;
            message[1] = 8;
            *(uint*)(message + 4) = window;
            *(uint*)(message + 8) = index == 0 ? first : more;
            pieces[index].AsSpan(0, Math.Min(20, pieces[index].Length)).CopyTo(new Span<byte>(message + 12, 20));
            _ = xcb_send_event(connection, 0, root, PropertyChangeMask, message);
        }

        _ = Flush(connection);
    }

    /// <summary>Setzt eine Eigenschaft aus Text (UTF8_STRING).</summary>
    public static unsafe void SetText(nint connection, uint window, uint property, uint type, string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        fixed (byte* data = bytes)
        {
            xcb_change_property(connection, 0 /* Replace */, window, property, type, 8, (uint)bytes.Length, data);
        }

        _ = Flush(connection);
    }

    /// <summary>Bittet den Fenstermanager um etwas (EWMH).</summary>
    public static unsafe void SendRoot(nint connection, uint root, uint window, uint type, uint data0, uint data1, uint data2, uint data3)
    {
        var message = new ClientMessageData { Type = ClientMessage, Format = Format32, Window = window, MessageType = type, Data0 = data0, Data1 = data1, Data2 = data2, Data3 = data3 };
        _ = xcb_send_event(connection, 0, root, RedirectMask, &message);
        _ = Flush(connection);
    }
}
