using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Öffnet eine Adresse im Browser des Benutzers: über das Portal des Desktops (<c>org.freedesktop.portal.OpenURI</c>), und gibt es
/// das nicht, über <c>xdg-open</c>. Geöffnet wird, was auch die Windows-App öffnet – nur <c>http</c> und <c>https</c>.
/// </summary>
internal static class OpenUri
{
    private const string Service = "org.freedesktop.portal.Desktop";
    private const string Path = "/org/freedesktop/portal/desktop";
    private const string Interface = "org.freedesktop.portal.OpenURI";

    /// <summary>
    /// Die Adresse stand in der Ausgabe eines Servers: nur das Web mit Host, ohne Anmeldedaten. Anderes – eine Datei, ein Schema, das
    /// ein Programm startet, etwas, das wie ein Schalter aussieht – gibt es hier nicht.
    /// </summary>
    public static bool IsWeb(Uri link)
        => link.IsAbsoluteUri && link.Scheme is ("http" or "https") && link.Host.Length > 0 && link.UserInfo.Length == 0;

    /// <summary>
    /// Ohne Portal: Die Adresse geht als ein Argument an <c>xdg-open</c>, nie durch eine Shell (der Launcher von Avalonia ruft unter
    /// Linux eine).
    /// </summary>
    public static ProcessStartInfo? Start(Uri link)
    {
        if (!IsWeb(link))
        {
            return null;
        }

        var start = new ProcessStartInfo("xdg-open") { UseShellExecute = false, RedirectStandardInput = true };
        start.ArgumentList.Add(link.AbsoluteUri);
        return start;
    }

    /// <summary>Ein Ordner der App (etwa der des Protokolls der Transfers) im Dateimanager; das Portal öffnet keine Dateien über eine Adresse.</summary>
    public static ProcessStartInfo FolderStart(string folder)
    {
        var start = new ProcessStartInfo("xdg-open") { UseShellExecute = false, RedirectStandardInput = true };
        start.ArgumentList.Add(folder);
        return start;
    }

    /// <summary>
    /// So lange darf das Portal brauchen, bis es die Anfrage angenommen hat; dann öffnet <c>xdg-open</c>. Hat es sie angenommen,
    /// arbeitet es daran – vielleicht fragt es den Benutzer nach dem Programm –, und seine Antwort zählt, wann immer sie kommt.
    /// </summary>
    internal static readonly TimeSpan PortalPatience = TimeSpan.FromSeconds(3);

    /// <param name="portal">Fragt das Portal; <c>false</c>, wenn es keines gibt oder es einen Fehler meldet. Die Tests stellen eines.</param>
    /// <param name="start">Startet <c>xdg-open</c>; die Tests merken es sich nur.</param>
    public static async Task OpenAsync(
        Uri link,
        Action<Exception> log,
        Func<string, Task<bool>>? portal = null,
        Action<ProcessStartInfo>? start = null)
    {
        if (Start(link) is not { } fallback)
        {
            return;
        }

        if (!await (portal ?? PortalAsync)(link.AbsoluteUri))
        {
            Run(fallback, log, start);
        }
    }

    /// <summary>
    /// Was die Antwort des Portals (<c>Request.Response</c>) heißt: 0 geöffnet, 1 hat der Benutzer abgebrochen – beides erledigt;
    /// alles andere ein Fehler, dann öffnet <c>xdg-open</c>.
    /// </summary>
    internal static bool Handled(uint response) => response is 0 or 1;

    /// <summary>
    /// Was aus einer Anfrage wird; <c>true</c>: Das Portal hat die Adresse übernommen. Nimmt es sie nicht binnen
    /// <paramref name="patience"/> an (es hängt), öffnet <c>xdg-open</c> – und eine Annahme, die danach noch kommt, wird gleich wieder
    /// geschlossen: Das Portal öffnete die Adresse sonst ein zweites Mal (etwa nach seinem Dialog zur Wahl des Programms). Hat es sie
    /// angenommen, wird auf seine Antwort gewartet, so lange sie dauert; nur wenn es geht oder einen Fehler meldet, öffnet
    /// <c>xdg-open</c>.
    /// </summary>
    /// <param name="expected">Der Pfad, an dem auf die Antwort gehört wird.</param>
    internal static async Task<bool> AwaitAsync(IPortalRequest request, string expected, TimeSpan patience)
    {
        var accepted = request.Accepted;
        if (await Task.WhenAny(accepted, request.Gone, Task.Delay(patience)).ConfigureAwait(false) != accepted || !accepted.IsCompletedSuccessfully)
        {
            // Lehnt es ab (kein Portal), ist der Fehler hier gesehen – sonst stünde er später als „nicht beobachtet“ im Protokoll.
            _ = accepted.ContinueWith(
                late =>
                {
                    if (late.IsCompletedSuccessfully)
                    {
                        request.Close(late.Result);
                    }
                    else
                    {
                        _ = late.Exception;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
            return false;
        }

        // Ein altes Portal kennt handle_token nicht: Es hat die Adresse genommen, seine Antwort kommt woanders an.
        if (accepted.Result != expected)
        {
            return true;
        }

        var answered = request.Answered;
        return await Task.WhenAny(answered, request.Gone).ConfigureAwait(false) == answered
            && answered.IsCompletedSuccessfully
            && Handled(answered.Result.Code);
    }

    /// <summary>Für den Terminal-Host, der nicht wartet.</summary>
    public static void Open(Uri link, Action<Exception> log) => _ = OpenAsync(link, log);

    public static void OpenFolder(string folder, Action<Exception> log) => Run(FolderStart(folder), log, null);

    private static void Run(ProcessStartInfo info, Action<Exception> log, Action<ProcessStartInfo>? start)
    {
        if (start is not null)
        {
            start(info);
            return;
        }

        try
        {
            using var process = Process.Start(info);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            // xdg-open gibt es hier nicht; die Adresse steht weiter im Terminal.
            log(e);
        }
    }

    /// <summary>
    /// Prüft vor <c>OpenURI</c> mit einer nebenwirkungsfreien Anfrage (<c>Peer.Ping</c>), ob das Portal binnen
    /// <paramref name="patience"/> antwortet. Antwortet es nicht rechtzeitig, wird <c>OpenURI</c> gar nicht erst gesendet –
    /// so öffnet ein verspätet erwachendes Portal die Adresse nicht ein zweites Mal neben <c>xdg-open</c>.
    /// </summary>
    internal static async Task<bool> ProbeThenOpenAsync(Func<Task> ping, Func<Task<bool>> open, TimeSpan patience)
    {
        Task probe;
        try
        {
            probe = ping();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return false;
        }

        if (await Task.WhenAny(probe, Task.Delay(patience)).ConfigureAwait(false) != probe || !probe.IsCompletedSuccessfully)
        {
            _ = probe.ContinueWith(
                finished => _ = finished.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            return false;
        }

        return await open().ConfigureAwait(false);
    }

    // OpenURI(s parent_window, s uri, a{sv} options) → o, ohne Fenster. Vorab prüft Peer.Ping ohne Nebenwirkung, ob das
    // Portal rechtzeitig antwortet; ob es die Adresse öffnete, sagt erst das Signal Response am Pfad der Anfrage.
    private static async Task<bool> PortalAsync(string uri)
    {
        if (await SessionBus.ConnectAsync().ConfigureAwait(false) is not { } connection)
        {
            return false;
        }

        return await ProbeThenOpenAsync(
            () => connection.CallMethodAsync(PingRequest(connection)),
            () => PortalFiles.RequestAsync(
                (bus, token) => Request(bus, uri, token),
                (request, expected) => AwaitAsync(request, expected, PortalPatience),
                false),
            PortalPatience).ConfigureAwait(false);
    }

    private static MessageBuffer PingRequest(DBusConnection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, Path, "org.freedesktop.DBus.Peer", "Ping");
        return writer.CreateMessage();
    }

    private static MessageBuffer Request(DBusConnection connection, string uri, string token)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, Path, Interface, "OpenURI", "ssa{sv}");
        writer.WriteString(string.Empty);
        writer.WriteString(uri);
        writer.WriteDictionary(new Dictionary<string, VariantValue>(StringComparer.Ordinal) { ["handle_token"] = VariantValue.String(token) });
        return writer.CreateMessage();
    }
}
