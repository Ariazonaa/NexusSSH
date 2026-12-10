using Tmds.DBus.Protocol;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// GTK nimmt die Eingabemethode ibus auch dann, wenn gar kein ibus läuft (ihr Modul meldet sich für alle Sprachen). Das
/// Modul verschweigt dann, was mit toten Tasten gerade entsteht, WebKit meldet eine Komposition, die nie begann, und das
/// Terminal bekommt den ganzen Inhalt seines Eingabefelds noch einmal. Deshalb gilt, solange GTK ibus wählt und niemand ibus
/// anbietet, die einfache Methode von GTK (tote Tasten, Compose) – als Einstellung dieses Programms, die auch im laufenden
/// Betrieb wirkt und sich zurücknehmen lässt. Kein <c>setenv</c>: Das gälte auch für die Shell im lokalen Terminal. Hat der
/// Benutzer <c>GTK_IM_MODULE</c> gesetzt, gilt seine Wahl; andere Eingabemethoden (fcitx, xim) bleiben unberührt.
/// </summary>
internal sealed class InputMethodGuard
{
    public const string Simple = "gtk-im-context-simple";

    private const string Property = "gtk-im-module";

    // Wer ibus anbietet: der Dienst selbst oder, in einer Sandbox, sein Portal.
    private static readonly string[] Names = ["org.freedesktop.IBus", "org.freedesktop.portal.IBus"];

    private static InputMethodGuard? _running;

    /// <summary>Für einen Prüflauf: was gilt.</summary>
    public static event Action<string>? Applied;

    private readonly HashSet<string> _owned = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    // Muss jemandem gehören, sonst endet die Verbindung mit der nächsten Speicherbereinigung.
    private DBusConnection? _connection;

    /// <summary>
    /// Was gelten soll: <c>true</c> die einfache Methode, <c>false</c> was GTK von selbst nimmt.
    /// </summary>
    /// <param name="chosenByUser">Der Wert von <c>GTK_IM_MODULE</c>.</param>
    /// <param name="chosenByGtk">Was GTK von selbst nimmt.</param>
    internal static bool NeedsSimple(string? chosenByUser, string? chosenByGtk, bool ibusRuns)
        => string.IsNullOrEmpty(chosenByUser) && chosenByGtk == "ibus" && !ibusRuns;

    /// <summary>Sieht nach und folgt von da an ibus. GTK muss schon laufen; ein zweiter Aufruf tut nichts.</summary>
    public static Task StartAsync()
    {
        if (_running is not null)
        {
            return Task.CompletedTask;
        }

        _running = new InputMethodGuard();
        return _running.FollowAsync();
    }

    private async Task FollowAsync()
    {
        // Ohne Sitzungsbus gibt es kein ibus, dem zu folgen wäre.
        try
        {
            if (DBusAddress.Session is { Length: > 0 } address)
            {
                var connection = new DBusConnection(address);
                await connection.ConnectAsync().ConfigureAwait(false);
                _connection = connection;
                // Erst hören, dann fragen: Was sich dazwischen ändert, ginge sonst verloren.
                await connection.WatchSignalAsync(
                    "org.freedesktop.DBus",
                    "/org/freedesktop/DBus",
                    "org.freedesktop.DBus",
                    "NameOwnerChanged",
                    static (Message message, object? _) =>
                    {
                        var reader = message.GetBodyReader();
                        var name = reader.ReadString();
                        _ = reader.ReadString();
                        return (Name: name, Owner: reader.ReadString());
                    },
                    (Notification<(string Name, string Owner)> change) =>
                    {
                        if (change.HasValue && Names.Contains(change.Value.Name))
                        {
                            Note(change.Value.Name, change.Value.Owner.Length > 0);
                        }
                    },
                    ObserverFlags.None,
                    emitOnCapturedContext: false).ConfigureAwait(false);
                foreach (var name in Names)
                {
                    if (await HasOwnerAsync(connection, name).ConfigureAwait(false))
                    {
                        Note(name, true);
                    }
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Kein Bus oder einer, der nicht antwortet: Dann läuft auch kein ibus, das GTK erreichte.
        }

        Apply();
    }

    private static Task<bool> HasOwnerAsync(DBusConnection connection, string name)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "s");
        writer.WriteString(name);
        return connection.CallMethodAsync(writer.CreateMessage(), static (message, _) => message.GetBodyReader().ReadBool());
    }

    private void Note(string name, bool owned)
    {
        lock (_gate)
        {
            if (owned ? !_owned.Add(name) : !_owned.Remove(name))
            {
                return;
            }
        }

        Apply();
    }

    private void Apply() => Gtk.Post(() =>
    {
        bool runs;
        lock (_gate)
        {
            runs = _owned.Count > 0;
        }

        // Was GTK von selbst nimmt, zeigt sich nur, solange hier nichts gesetzt ist.
        var settings = Gtk.gtk_settings_get_default();
        Gtk.gtk_settings_reset_property(settings, Property);
        var probe = Gtk.gtk_im_multicontext_new();
        var chosen = Gtk.ContextOf(probe);
        Gtk.g_object_unref(probe);
        var simple = NeedsSimple(Environment.GetEnvironmentVariable("GTK_IM_MODULE"), chosen, runs);
        if (simple)
        {
            Gtk.gtk_settings_set_string_property(settings, Property, Simple, "NexusSSH");
        }

        Applied?.Invoke($"input method {chosen}, ibus {(runs ? "runs" : "absent")}{(simple ? ", simple instead" : string.Empty)}");
    });
}
