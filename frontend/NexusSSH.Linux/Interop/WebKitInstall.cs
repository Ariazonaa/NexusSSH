using System.Runtime.InteropServices;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Ob WebKitGTK auf diesem Rechner vollständig ist. Die Bibliothek allein genügt nicht: Sie startet eigene Programme für die
/// Seite, und fehlt eines davon, beendet sie den ganzen Prozess – mit allen Sitzungen. Deshalb vorher nachsehen.
/// </summary>
internal static class WebKitInstall
{
    private const string Name = "webkit2gtk-4.1";

    private static readonly string[] Programs = ["WebKitWebProcess", "WebKitNetworkProcess"];

    /// <summary>Ob es ein Terminal geben kann.</summary>
    public static bool IsComplete
        => NativeLibrary.TryLoad(Gtk.LibWebKit, out _) && HasPrograms(LoadedFrom(Maps()), Directory.Exists, File.Exists);

    /// <summary>
    /// Wo die Verteilungen die Programme hinlegen: neben die Bibliothek (Debian, Ubuntu, Arch) oder nach <c>libexec</c>
    /// (Fedora, NixOS). openSUSE verwendet unter <c>libexec</c> den Namen des Bibliothekspakets.
    /// Gibt es einen dieser Ordner, müssen beide Programme in einem davon liegen. Kennt niemand den Ordner, ist es eine
    /// Verteilung, die es anders macht – dann gilt die Bibliothek.
    /// </summary>
    internal static bool HasPrograms(string? library, Func<string, bool> folderExists, Func<string, bool> fileExists)
    {
        List<string> folders = ["/usr/libexec/" + Name, "/usr/libexec/libwebkit2gtk-4_1-0"];
        if (library is not null && Path.GetDirectoryName(library) is { Length: > 0 } folder)
        {
            folders.Insert(0, Path.Combine(folder, Name));
            if (Path.GetDirectoryName(folder) is { Length: > 0 } above)
            {
                folders.Add(Path.Combine(above, "libexec", Name));
            }
        }

        var found = folders.Where(folderExists).ToList();
        return found.Count == 0 || found.Any(place => Programs.All(program => fileExists(Path.Combine(place, program))));
    }

    /// <summary>Woher die Bibliothek geladen ist, aus der Liste des Systems (<c>/proc/self/maps</c>).</summary>
    internal static string? LoadedFrom(IEnumerable<string> maps)
        => maps.Select(line => line.IndexOf('/') is >= 0 and var start ? line[start..].Trim() : string.Empty)
            .FirstOrDefault(path => Path.GetFileName(path).StartsWith("lib" + Name + ".so", StringComparison.Ordinal));

    private static IEnumerable<string> Maps()
    {
        try
        {
            return File.ReadAllLines("/proc/self/maps");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
