using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using Tmds.DBus.Protocol;

namespace NexusSSH.Linux.Interop;

/// <summary>Ein Aufruf von <c>Notify</c> (<c>org.freedesktop.Notifications</c>), wie er auf den Bus geht.</summary>
internal sealed record NotifyCall(
    string AppName,
    uint ReplacesId,
    string AppIcon,
    string Summary,
    string Body,
    IReadOnlyList<string> Actions,
    IReadOnlyDictionary<string, string> Hints,
    int ExpireTimeout);

/// <summary>Der Dienst für Hinweise am Sitzungsbus; die Tests stellen einen eigenen. Beides wirft, wenn es keinen Dienst gibt.</summary>
internal interface INotificationBus
{
    Task<IReadOnlyCollection<string>> CapabilitiesAsync();

    Task NotifyAsync(NotifyCall call);
}

/// <summary>
/// Hinweise des Desktops (<c>org.freedesktop.Notifications</c>), wie unter Windows die Hinweise von Windows. Ob einer erscheint, hat
/// die Shell entschieden (Einstellung, Pause) und das Fenster (nur, wenn es nicht vorn ist).
/// <list type="bullet">
/// <item>Der Text kann vom Server stammen (Dateiname, Meldung eines Programms): gesäubert und begrenzt, und nennt der Dienst
/// <c>body-markup</c>, maskiert – sonst machte ein Server daraus fett, ein Bild oder einen Link (<see cref="DesktopNotice"/>).</item>
/// <item>Keine Aktionen: Ein Knopf im Hinweis täte etwas ohne die Rückfrage der App.</item>
/// <item>Ohne Dienst (kein Sitzungsbus, kein Daemon) bleibt es still; einmal steht es im Protokoll.</item>
/// </list>
/// </summary>
internal sealed class Notifications(INotificationBus bus, Action<string> log)
{
    /// <summary>So heißt die App im Hinweis und ihre <c>.desktop</c>-Datei (<c>packaging/nexusssh.desktop</c>).</summary>
    public const string AppName = "NexusSSH";

    private const string DesktopEntry = "nexusssh";

    private bool _told;

    public async Task ShowAsync(string title, string text)
    {
        try
        {
            // Jedes Mal gefragt: Ein anderer Dienst (der Desktop startet einen neuen) liest Markup vielleicht anders. Links und Bilder im
            // Text gibt es nur als Markup – wer sie nennt, liest es, auch ohne body-markup zu sagen.
            var markup = (await bus.CapabilitiesAsync()).Any(capability => capability is "body-markup" or "body-hyperlinks" or "body-images");
            await bus.NotifyAsync(new NotifyCall(
                AppName,
                0,
                DesktopEntry,
                DesktopNotice.Summary(title),
                DesktopNotice.Body(text, markup),
                [],
                new Dictionary<string, string>(StringComparer.Ordinal) { ["desktop-entry"] = DesktopEntry },
                -1));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Bewusst fast jede Ausnahme, wie beim Portal (DesktopPortal): kein Bus, kein Dienst, eine Antwort mit Fehler – ein Hinweis
            // darf die App nie stören.
            if (!_told)
            {
                _told = true;
                log(L.Get("LogNoNotifications"));
            }
        }
    }
}

/// <summary>Der Dienst am Sitzungsbus.</summary>
internal sealed class DesktopNotifications : INotificationBus
{
    private const string Service = "org.freedesktop.Notifications";
    private const string Path = "/org/freedesktop/Notifications";

    public async Task<IReadOnlyCollection<string>> CapabilitiesAsync()
    {
        var connection = await SessionBus.ConnectAsync() ?? throw new InvalidOperationException("no session bus");
        return await connection.CallMethodAsync(
            Capabilities(connection),
            static (message, _) => (IReadOnlyCollection<string>)message.GetBodyReader().ReadArrayOfString());
    }

    public async Task NotifyAsync(NotifyCall call)
    {
        var connection = await SessionBus.ConnectAsync() ?? throw new InvalidOperationException("no session bus");
        await connection.CallMethodAsync(Notify(connection, call));
    }

    // Der Schreiber lebt nur bis zur fertigen Nachricht – über ein await darf er nicht.
    private static MessageBuffer Capabilities(DBusConnection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, Path, Service, "GetCapabilities");
        return writer.CreateMessage();
    }

    private static MessageBuffer Notify(DBusConnection connection, NotifyCall call)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, Path, Service, "Notify", "susssasa{sv}i");
        writer.WriteString(call.AppName);
        writer.WriteUInt32(call.ReplacesId);
        writer.WriteString(call.AppIcon);
        writer.WriteString(call.Summary);
        writer.WriteString(call.Body);
        writer.WriteArray(call.Actions.ToArray());
        writer.WriteDictionary(call.Hints.Select(hint => KeyValuePair.Create(hint.Key, VariantValue.String(hint.Value))));
        writer.WriteInt32(call.ExpireTimeout);
        return writer.CreateMessage();
    }
}
