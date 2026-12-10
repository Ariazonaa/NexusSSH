using System.Runtime.InteropServices;
using NexusSSH.Core.Settings;

namespace NexusSSH.Linux.Interop;

/// <summary>Was Töne spielt; wirft <see cref="DllNotFoundException"/>, wenn es libcanberra nicht gibt.</summary>
internal interface ISoundSystem
{
    void Play(string id);
}

/// <summary>
/// Töne aus dem Klangthema des Desktops, mit den Namen der freedesktop-Spezifikation (wie unter Windows die Töne aus dessen
/// Klangschema; eigene Klangdateien bringt die App nicht mit). Fehlt libcanberra, bleibt es still – für immer, sie kommt nicht von
/// selbst. Gespielt wird neben dem Thread der Oberfläche: Der erste Ton verbindet sich erst mit dem Klangserver.
/// </summary>
internal sealed class Sounds(ISoundSystem system, Action<Action>? run = null)
{
    /// <summary>Die Glocke des Terminals (fehlt sie im Thema, nimmt libcanberra <c>bell</c>).</summary>
    public const string Bell = "bell-terminal";

    private readonly Lock _gate = new();
    private readonly Action<Action> _run = run ?? (action => _ = Task.Run(action));
    private volatile bool _missing;

    /// <summary>Der Name im Klangthema zu einem Ton der App.</summary>
    public static string IdOf(SoundTone tone) => tone switch
    {
        SoundTone.Error => "dialog-error",
        SoundTone.Warning => "dialog-warning",
        _ => "dialog-information",
    };

    public void Play(string id)
    {
        if (_missing)
        {
            return;
        }

        _run(() =>
        {
            lock (_gate)
            {
                if (_missing)
                {
                    return;
                }

                try
                {
                    system.Play(id);
                }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    _missing = true;
                }
            }
        });
    }
}

/// <summary>libcanberra (<c>libcanberra.so.0</c>). Nur Aufrufe ohne variable Argumente – die gingen über <c>LibraryImport</c> nicht sicher.</summary>
internal sealed partial class Canberra : ISoundSystem
{
    private const string Library = "libcanberra.so.0";

    // ca_context; einer für die ganze App, angelegt beim ersten Ton.
    private nint _context;

    public void Play(string id)
    {
        if (_context == 0)
        {
            if (ContextCreate(out var context) != 0)
            {
                return;
            }

            _context = context;
            if (ProplistCreate(out var names) == 0)
            {
                _ = ProplistSets(names, "application.name", Notifications.AppName);
                _ = ProplistSets(names, "application.id", "nexusssh");
                _ = ContextChangeProps(_context, names);
                _ = ProplistDestroy(names);
            }
        }

        if (ProplistCreate(out var properties) != 0)
        {
            return;
        }

        try
        {
            // Ein Fehler (kein Klangserver, kein Thema, der Ton fehlt) ist kein Grund, etwas zu sagen: Es bleibt still.
            _ = ProplistSets(properties, "event.id", id);
            _ = ContextPlay(_context, 0, properties, 0, 0);
        }
        finally
        {
            _ = ProplistDestroy(properties);
        }
    }

    [LibraryImport(Library, EntryPoint = "ca_context_create")]
    private static partial int ContextCreate(out nint context);

    [LibraryImport(Library, EntryPoint = "ca_context_change_props_full")]
    private static partial int ContextChangeProps(nint context, nint properties);

    [LibraryImport(Library, EntryPoint = "ca_context_play_full")]
    private static partial int ContextPlay(nint context, uint id, nint properties, nint finished, nint state);

    [LibraryImport(Library, EntryPoint = "ca_proplist_create")]
    private static partial int ProplistCreate(out nint properties);

    [LibraryImport(Library, EntryPoint = "ca_proplist_sets", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int ProplistSets(nint properties, string key, string value);

    [LibraryImport(Library, EntryPoint = "ca_proplist_destroy")]
    private static partial int ProplistDestroy(nint properties);
}
