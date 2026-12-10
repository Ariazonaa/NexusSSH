using NexusSSH.Linux.Themes;
using Tmds.DBus.Protocol;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Was der Desktop zum Aussehen sagt: das Portal <c>org.freedesktop.portal.Settings</c> am Sitzungsbus. Avalonia fragt dort
/// nach hell/dunkel und Akzent, aber nicht nach dem Kontrast, und ohne Portal nennt es eine Farbe, die niemand gewählt hat
/// – deshalb hier selbst.
/// </summary>
internal static class DesktopPortal
{
    private const string Service = "org.freedesktop.portal.Desktop";
    private const string Path = "/org/freedesktop/portal/desktop";
    private const string Settings = "org.freedesktop.portal.Settings";
    private const string Appearance = "org.freedesktop.appearance";

    // Muss jemandem gehören, sonst endet die Verbindung mit der nächsten Speicherbereinigung.
    private static DBusConnection? _connection;

    /// <summary>
    /// Meldet, was der Desktop sagt, jetzt und nach jeder Änderung – von einem beliebigen Thread. Ohne Sitzungsbus oder
    /// Portal kommt nichts; das ist kein Fehler, sondern ein Desktop, der nichts dazu sagt.
    /// </summary>
    public static async Task FollowAsync(Action<DesktopLook> changed)
    {
        if (DBusAddress.Session is not { Length: > 0 } address)
        {
            return;
        }

        try
        {
            var connection = _connection = new DBusConnection(address);
            await connection.ConnectAsync().ConfigureAwait(false);

            // Erst hören, dann fragen: Was sich dazwischen ändert, ginge sonst verloren.
            await connection.WatchSignalAsync(
                Service,
                Path,
                Settings,
                "SettingChanged",
                (Notification notification) =>
                {
                    if (!notification.IsCompletion)
                    {
                        _ = TellAsync(connection, changed);
                    }
                },
                ObserverFlags.None,
                emitOnCapturedContext: false).ConfigureAwait(false);
            await TellAsync(connection, changed).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Kein Bus, kein Portal: Es bleibt beim Aussehen ohne Desktop.
        }
    }

    private static async Task TellAsync(DBusConnection connection, Action<DesktopLook> changed)
    {
        try
        {
            changed(AppThemes.Read(await ReadAsync(connection).ConfigureAwait(false)));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Wie oben.
        }
    }

    private static Task<Dictionary<string, object>> ReadAsync(DBusConnection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, Path, Settings, "ReadAll", "as");
        writer.WriteArray((string[])[Appearance]);
        return connection.CallMethodAsync(
            writer.CreateMessage(),
            static (message, _) =>
            {
                // a{sa{sv}}: je Bereich seine Werte. Gefragt ist nur nach einem, andere zählen nicht.
                var reader = message.GetBodyReader();
                var found = new Dictionary<string, object>(StringComparer.Ordinal);
                var areas = reader.ReadDictionaryStart();
                while (reader.HasNext(areas))
                {
                    var area = reader.ReadString();
                    foreach (var (key, value) in reader.ReadDictionaryOfStringToVariantValue())
                    {
                        if (area == Appearance && Plain(value) is { } plain)
                        {
                            found[key] = plain;
                        }
                    }
                }

                return found;
            });
    }

    // Was hier gebraucht wird, als gewöhnlicher Wert; alles andere fällt weg.
    private static object? Plain(VariantValue value) => value.Type switch
    {
        VariantValueType.Variant => Plain(value.GetVariantValue()),
        VariantValueType.UInt32 => value.GetUInt32(),
        VariantValueType.Struct when value.Count == 3 && Enumerable.Range(0, 3).All(index => value.GetItem(index).Type == VariantValueType.Double)
            => (value.GetItem(0).GetDouble(), value.GetItem(1).GetDouble(), value.GetItem(2).GetDouble()),
        _ => null,
    };
}
