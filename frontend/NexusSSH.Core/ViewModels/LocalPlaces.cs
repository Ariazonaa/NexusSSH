using NexusSSH.Core.Localization;

namespace NexusSSH.Core.ViewModels;

/// <summary>
/// Was der lokale Ordner vom Rechner wissen muss – als Wert, damit Tests beide Systeme auf jedem Rechner durchlaufen.
/// </summary>
/// <param name="Kind">Das System, nach dem sich die Orte, das Versteckte und die Schreibung der Namen richten.</param>
/// <param name="Home">Der Ordner des Benutzers; dort beginnt der lokale Ordner.</param>
/// <param name="User">Der Anmeldename – unter Linux liegen die Laufwerke eines Benutzers in einem Ordner dieses Namens.</param>
/// <param name="Mounts">Linux: wo etwas eingehängt ist, als volle Pfade (auch <c>/proc</c> und Ähnliches).</param>
/// <param name="Drives">Windows: die Laufwerke.</param>
public sealed record LocalSystem(
    SystemKind Kind,
    string Home,
    string User,
    Func<IReadOnlyList<string>> Mounts,
    Func<IReadOnlyList<LocalEntry>> Drives)
{
    /// <summary>Dieser Rechner.</summary>
    public static LocalSystem Detect() => new(
        HostSystem.Current,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.UserName,
        ReadMounts,
        ReadDrives);

    // Nur die Namen: Nach Größe oder Bereitschaft zu fragen hinge an einer Freigabe, die nicht antwortet.
    private static List<string> ReadMounts()
    {
        try
        {
            return [.. DriveInfo.GetDrives().Select(drive => drive.Name)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static List<LocalEntry> ReadDrives()
        => [.. DriveInfo.GetDrives()
            .Where(drive => drive.IsReady)
            .Select(drive => new LocalEntry(drive.Name, drive.RootDirectory.FullName, IsDirectory: true, 0, null, IsDrive: true))];
}

/// <summary>Was je System ganz oben im lokalen Ordner steht („Dieser Rechner“) und was dort als versteckt gilt.</summary>
public static class LocalPlaces
{
    /// <summary>
    /// Die Orte, von denen aus man sucht. Windows: die Laufwerke. Linux: der Heimatordner, <c>/</c> und was unter
    /// <c>/media</c>, <c>/run/media/&lt;Benutzer&gt;</c> und <c>/mnt</c> eingehängt ist.
    /// </summary>
    public static List<LocalEntry> For(LocalSystem system)
    {
        if (system.Kind == SystemKind.Windows)
        {
            return [.. system.Drives()];
        }

        var places = new List<LocalEntry>();
        if (system.Home is not ("" or "/"))
        {
            places.Add(Place(L.Get("LocalPlaceHome"), system.Home));
        }

        places.Add(Place(L.Get("LocalPlaceRoot"), "/"));
        foreach (var mount in system.Mounts().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (mount != system.Home && DriveName(mount, system.User) is { } name)
            {
                places.Add(Place(name, mount));
            }
        }

        return places;
    }

    /// <summary>
    /// Unter welchem Namen etwas Eingehängtes als Laufwerk erscheint; <c>null</c>, wenn es keines ist. Es zählt nur,
    /// was wirklich eingehängt ist, nicht jeder Ordner: In <c>/media</c> liegt je Benutzer einer, und die der anderen
    /// haben hier nichts verloren. Unter <c>/mnt</c> hängt man von Hand ein, auch tiefer.
    /// </summary>
    public static string? DriveName(string mount, string user)
    {
        foreach (var folder in (string[])(user.Length > 0 ? ["/run/media/" + user, "/media/" + user] : []))
        {
            if (Below(mount, folder) is { } own)
            {
                return IsSingle(own) ? own : null;
            }
        }

        if (Below(mount, "/media") is { } shared)
        {
            return IsSingle(shared) && shared != user ? shared : null;
        }

        return mount == "/mnt" ? "mnt" : Below(mount, "/mnt") is { } manual && !manual.Split('/').Any(part => part.StartsWith('.')) ? manual : null;
    }

    /// <summary>
    /// Ob ein Eintrag als versteckt gilt. Windows: nach den Attributen „versteckt“ und „System“. Linux: wenn der Name
    /// mit einem Punkt beginnt.
    /// </summary>
    public static bool IsHidden(SystemKind system, string name, FileAttributes attributes)
        => system == SystemKind.Windows
            ? (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0
            : name.StartsWith('.');

    /// <summary>
    /// Ob zwei Pfade denselben Eintrag meinen: unter Windows auch bei anderer Schreibung, unter Linux nicht – dort sind
    /// <c>a.txt</c> und <c>A.txt</c> zwei Dateien.
    /// </summary>
    public static bool IsSame(SystemKind system, string left, string right)
        => string.Equals(left, right, system == SystemKind.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static LocalEntry Place(string name, string path) => new(name, path, IsDirectory: true, 0, null, IsDrive: true);

    // Was vom Pfad unter dem Ordner übrig bleibt; `null`, wenn er nicht darunter liegt.
    private static string? Below(string path, string folder)
        => path.Length > folder.Length + 1 && path.StartsWith(folder + "/", StringComparison.Ordinal) ? path[(folder.Length + 1)..] : null;

    private static bool IsSingle(string rest) => !rest.Contains('/') && !rest.StartsWith('.');
}
