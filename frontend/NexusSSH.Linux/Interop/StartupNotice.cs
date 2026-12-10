using System.Globalization;
using System.Text;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Die Startanzeige des Desktops (startup-notification, X11): Ein Starter legt für jeden Start ein Zeichen an
/// (<c>DESKTOP_STARTUP_ID</c>) und zeigt eine Sanduhr, bis das gestartete Programm <c>remove: ID=…</c> meldet. Bei einem zweiten
/// Start meldet das die laufende App – sonst liefe die Sanduhr, bis der Desktop aufgibt.
/// </summary>
internal static class StartupNotice
{
    /// <summary>So viel Text trägt eine Nachricht an den X-Server.</summary>
    private const int PieceLength = 20;

    private const string TimeMark = "_TIME";

    /// <summary>
    /// Das Zeichen dieses Starts (<c>DESKTOP_STARTUP_ID</c>, sonst <c>XDG_ACTIVATION_TOKEN</c>), geprüft wie in
    /// <see cref="Core.Services.LaunchHandOver.StartupToken"/>. Beide Variablen sind danach fort, für .NET und für libc
    /// (<see cref="NativeEnvironment"/>): Ein Programm, das die App startet (der Browser über <c>xdg-open</c>, WebKitWebProcess über
    /// GLib), nähme sonst dieses Zeichen für seinen eigenen Start, und GDK beendete die Startanzeige zu früh. Am Anfang von
    /// <c>Main</c> rufen, vor GTK und vor weiteren Threads.
    /// </summary>
    public static string? Take()
    {
        var token = Environment.GetEnvironmentVariable("DESKTOP_STARTUP_ID") is { Length: > 0 } x11
            ? x11
            : Environment.GetEnvironmentVariable("XDG_ACTIVATION_TOKEN");
        NativeEnvironment.Remove("DESKTOP_STARTUP_ID");
        NativeEnvironment.Remove("XDG_ACTIVATION_TOKEN");
        return Core.Services.LaunchHandOver.StartupToken(token);
    }

    /// <summary>
    /// Die Nachricht in Stücken zu 20 Bytes, wie sie als <c>_NET_STARTUP_INFO_BEGIN</c> und <c>_NET_STARTUP_INFO</c> hinausgehen; ein
    /// Nullbyte schließt sie ab. Das Zeichen ist geprüftes ASCII ohne Leerzeichen (<c>LaunchHandOver.StartupToken</c>), maskiert wird
    /// nichts.
    /// </summary>
    public static IReadOnlyList<byte[]> Pieces(string message)
    {
        var bytes = Encoding.ASCII.GetBytes(message + "\0");
        List<byte[]> pieces = [];
        for (var start = 0; start < bytes.Length; start += PieceLength)
        {
            var piece = new byte[PieceLength];
            bytes.AsSpan(start, Math.Min(PieceLength, bytes.Length - start)).CopyTo(piece);
            pieces.Add(piece);
        }

        return pieces;
    }

    /// <summary>
    /// Die Zeit des Klicks, der den Start auslöste (<c>…_TIME&lt;Zeit&gt;</c> am Ende des Zeichens). Mit ihr entscheidet der
    /// Fenstermanager, ob das Fenster nach vorn darf – hat der Benutzer seither woanders geklickt oder getippt, nicht. <c>null</c>: Das
    /// Zeichen nennt keine (etwa eines von XDG activation), dann wird nur hervorgehoben.
    /// </summary>
    public static uint? Time(string token)
    {
        var at = token.LastIndexOf(TimeMark, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        var digits = token.AsSpan(at + TimeMark.Length);
        return digits.Length > 0 && !digits.ContainsAnyExceptInRange('0', '9')
            && uint.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var time) && time != 0
            ? time
            : null;
    }
}
