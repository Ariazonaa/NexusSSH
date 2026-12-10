using Tmds.DBus.Protocol;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Eine Verbindung zum Sitzungsbus für Hinweise und das Portal, aufgebaut beim ersten Gebrauch. Ohne Bus oder wenn sie nicht
/// zustande kommt: <c>null</c> – beim nächsten Mal wird es noch einmal versucht.
/// </summary>
internal static class SessionBus
{
    private static readonly Lock Gate = new();
    private static Task<DBusConnection?>? _connecting;

    public static Task<DBusConnection?> ConnectAsync()
    {
        lock (Gate)
        {
            if (_connecting is not { } connecting || (connecting.IsCompleted && connecting.Result is null))
            {
                connecting = _connecting = OpenAsync();
            }

            return connecting;
        }
    }

    private static async Task<DBusConnection?> OpenAsync()
    {
        if (DBusAddress.Session is not { Length: > 0 } address)
        {
            return null;
        }

        var connection = new DBusConnection(address);
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
            return connection;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            connection.Dispose();
            return null;
        }
    }
}
