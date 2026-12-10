namespace NexusSSH.Linux.Interop;

/// <summary>
/// Beenden von außen (SIGTERM, SIGINT, SIGHUP). Das erste Signal schließt das Fenster ohne Frage, die App endet wie nach dem X mit
/// gespeicherten Einstellungen. Ein zweites wird nicht mehr abgefangen und beendet den Prozess sofort – hängt die App, kommt man so
/// noch heraus (Strg+C zweimal, ein zweites <c>kill</c>).
/// </summary>
internal sealed class EndSignals
{
    private int _caught;

    /// <summary><c>true</c> nur beim ersten Signal: Dieses wartet auf das Fenster.</summary>
    internal bool Catch() => Interlocked.Exchange(ref _caught, 1) == 0;
}
