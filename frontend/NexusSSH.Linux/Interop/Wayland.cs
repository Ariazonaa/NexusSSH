using System.Runtime.InteropServices;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Avalonia setzt <c>WAYLAND_DISPLAY</c> beim Start von GTK auf einen Ort, den es nicht gibt (GTK soll X11 nehmen, wie das Fenster).
/// Das erreicht nur Programme, die diese App startet: Ein Browser oder Editor fände seine Anzeige nicht. Deshalb steht danach wieder,
/// was vorher dastand – sobald GTK läuft (<see cref="SettleAsync()"/>), nicht erst mit der ersten Terminal-Seite: Davor kann schon ein
/// Dateidialog von GTK gelaufen sein (sway, Xfce ohne Portal).
/// </summary>
internal static class Wayland
{
    private const string Name = "WAYLAND_DISPLAY";

    private static readonly string? Display = Environment.GetEnvironmentVariable(Name);

    /// <summary>Merkt sich die Anzeige, bevor GTK startet.</summary>
    public static void Remember() => _ = Display;

    public static void Restore() => Environment.SetEnvironmentVariable(Name, Display);

    /// <summary>
    /// Gleich nach dem Start: GTK nebenher starten (wie es die Terminal-Seite und der Dateidialog ohnehin tun; es geschieht nur einmal)
    /// und danach die Anzeige zurücksetzen. Später liest GTK sie nicht mehr.
    /// <para>
    /// WebKit wird vorher fertig geladen, auf diesem Thread: Sein libsoup ruft beim Laden <c>g_module_open</c> und hält dabei die Sperre
    /// des Laders; GTK ruft beim Start dasselbe und nimmt die beiden Sperren andersherum. Lud die erste Terminal-Seite WebKit, während
    /// GTK startete, hing die App manchmal für immer (0.8.0 bis 0.8.3). <c>tools/start-race-linux.sh</c> stellt es nach.
    /// </para>
    /// </summary>
    public static Task SettleAsync()
    {
        _ = NativeLibrary.TryLoad(Gtk.LibWebKit, out _); // fehlt es, sagt es die Terminal-Seite (WebKitInstall)
        return SettleAsync(() => Avalonia.X11.Interop.GtkInteropHelper.RunOnGlibThread(() => 0), Display);
    }

    /// <param name="startGtk">Startet GTK; die Tests stellen es nach.</param>
    /// <param name="display">Was vorher dastand; <c>null</c>: nichts.</param>
    internal static async Task SettleAsync(Func<Task> startGtk, string? display)
    {
        try
        {
            await startGtk().ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Ohne GTK gibt es keine Terminal-Seite und keinen Dateidialog von GTK; das sagen die, wenn es so weit ist. Verbogen sein kann
            // die Anzeige trotzdem schon.
        }
        finally
        {
            Environment.SetEnvironmentVariable(Name, display);
        }
    }
}
