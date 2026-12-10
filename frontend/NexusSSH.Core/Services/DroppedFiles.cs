namespace NexusSSH.Core.Services;

/// <summary>
/// Was ein anderes Programm in die App zieht (der Dateimanager, unter Linux als <c>text/uri-list</c>): genommen werden nur Dateien
/// dieses Rechners – <c>file://</c> ohne fremden Rechner im Namen und mit einem absoluten Pfad. Ist auch nur ein Eintrag etwas anderes
/// (ein Link ins Netz, ein Pfad auf einem anderen Rechner), wird gar nichts genommen: Was gezogen wird, hat der Benutzer nicht Zeile für
/// Zeile vor Augen.
/// </summary>
public static class DroppedFiles
{
    /// <summary>Die lokalen Pfade (Linux) der gezogenen Einträge; <c>null</c>, wenn nichts genommen wird.</summary>
    public static IReadOnlyList<string>? Paths(IEnumerable<Uri?> uris)
    {
        List<string> paths = [];
        foreach (var uri in uris)
        {
            if (uri is not { IsAbsoluteUri: true } || uri.Scheme != Uri.UriSchemeFile
                || !(uri.Host.Length == 0 || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\0', StringComparison.Ordinal) || path == "/")
            {
                return null;
            }

            paths.Add(path);
        }

        return paths.Count > 0 ? paths : null;
    }

    /// <summary>
    /// Ob sich der Pfad übertragen lässt: ein Ordner oder eine gewöhnliche Datei (auch hinter einem Verweis) – keine Pipe (sie hielte einen
    /// Upload für immer an), kein Gerät (<c>/dev/zero</c> liefe ohne Ende), kein Socket, und kein Verweis auf einen Ordner: Dem folgt der
    /// Kern nicht (in Ordnern übergeht er Verweise, sonst liefe ein Verweis im Kreis ohne Ende), er lehnte ihn als „keine Datei“ ab. Gilt
    /// das für einen der abgelegten Pfade nicht, wird keiner genommen. Sieht auf der Platte nach – ein hängendes Netzlaufwerk hält es an,
    /// also nie auf dem Thread der Oberfläche.
    /// </summary>
    public static bool IsPlain(string path)
        => (Directory.Exists(path) && new FileInfo(path).LinkTarget is null) || IsRegularFile(path, HostSystem.Current);

    /// <summary>
    /// Ob am Pfad (Verweise verfolgt) eine gewöhnliche Datei liegt, die sich zu Ende lesen lässt. Unter Linux fragt <c>statx</c>: Eine
    /// Pipe hielte das Lesen für immer an, ein Gerät liefe ohne Ende. Unter Windows genügt, dass es eine Datei ist.
    /// </summary>
    public static bool IsRegularFile(string path, SystemKind system)
        => system == SystemKind.Linux ? Backend.Native.PosixFolders.IsRegularFile(path) == true : File.Exists(path);
}
