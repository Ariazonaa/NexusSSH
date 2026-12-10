using NexusSSH.Core.Backend.Native;

namespace NexusSSH.Core.Services;

/// <summary>Ein Arbeitsordner, in den andere hineinsehen könnten: In ihn wird nichts geholt.</summary>
public sealed class WorkFolderException(string folder, Exception? inner = null) : IOException($"the work folder is not private: {folder}", inner)
{
    public string Folder => folder;
}

/// <summary>
/// Arbeitsordner, einer je Prozess – für Dateien, die nur vorübergehend hier liegen. Was darin liegt, hat der Benutzer
/// am Server lesen dürfen, womöglich als root; auf diesem Rechner geht es niemanden sonst etwas an. Unter Windows
/// schützt der Temp-Ordner des Benutzers, anderswo legt <see cref="Create"/> jeden Ordner nur für ihn an: Nach der
/// <c>umask</c> läse sonst mit, wer bis zum Datenordner kommt.
/// </summary>
internal static class WorkFolders
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Rights = (UnixFileMode)0x1FF;

    /// <summary>
    /// Legt <paramref name="folder"/> im Ordner des Prozesses an – samt diesem und dem gemeinsamen darüber
    /// (<see cref="AppDataLocation.EditRoot"/>): Ein Ordner, den es von einem früheren Start weiter offen gibt, wird
    /// geschlossen.
    /// </summary>
    /// <exception cref="WorkFolderException">Er ist nicht privat zu bekommen.</exception>
    public static void Create(string workDirectory, string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
            return;
        }

        if (Path.GetDirectoryName(workDirectory) is { Length: > 0 } root)
        {
            MakePrivate(root);
        }

        MakePrivate(workDirectory);
        MakePrivate(folder);
    }

    /// <summary>Wie <see cref="Create"/>, nur für diesen einen Ordner: Die darüber hat schon jemand angelegt.</summary>
    /// <exception cref="WorkFolderException">Er ist nicht privat zu bekommen.</exception>
    public static void Ensure(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            MakePrivate(folder);
        }
    }

    /// <summary>
    /// Ein Ordner, der dem Benutzer gehört und in den nur er kommt. Nachgesehen wird danach, nicht davor: Ein Verweis,
    /// ein fremder Besitzer oder ein Dateisystem, das Rechte nicht kennt, fallen so auf – auch, was sich nicht
    /// feststellen lässt.
    /// </summary>
    /// <param name="read">Besitzer und Rechte des Ordners selbst (kein Verweis); sonst die dieses Rechners.</param>
    /// <param name="user">Wem er gehören muss; sonst dem, als der die App läuft.</param>
    internal static void MakePrivate(string folder, Func<string, FolderOwnership?>? read = null, uint? user = null)
    {
        read ??= path => PosixFolders.Read(path, follow: false);
        user ??= PosixFolders.User();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException();
            }

            // Mit den Rechten anlegen, nicht erst danach setzen: Dazwischen stünde er offen. Gibt es ihn, ändert das nichts.
            DataFolder.CreatePrivate(folder);

            // Nur am eigenen Ordner etwas ändern, und nie an einem, der zum Teilen da ist (/tmp).
            if (read(folder) is { } found && found.OwnerUid == user && !found.Mode.HasFlag(UnixFileMode.StickyBit))
            {
                if ((found.Mode & Rights) != Private)
                {
                    File.SetUnixFileMode(folder, Private);
                }

                if (read(folder) is { } now && now.OwnerUid == user && (now.Mode & Rights) == Private)
                {
                    return;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new WorkFolderException(folder, e);
        }

        throw new WorkFolderException(folder);
    }


    /// <summary>
    /// Der Ordner dieses Prozesses unter <paramref name="root"/>. Jeder Prozess hat seinen eigenen, damit zwei
    /// Fenster der App sich beim Aufräumen nicht die Dateien nehmen.
    /// </summary>
    public static string Of(string root, string prefix) => Path.Combine(root, prefix + Environment.ProcessId);

    /// <summary>
    /// Entfernt die Ordner von Prozessen, die es nicht mehr gibt – nach einem Absturz blieben die geholten Dateien
    /// sonst liegen. <paramref name="isRunning"/> sagt, ob ein Prozess mit dieser Nummer läuft.
    /// </summary>
    public static void RemoveStale(string root, string prefix, Func<int, bool> isRunning)
    {
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(root, prefix + "*"))
            {
                if (int.TryParse(Path.GetFileName(folder).AsSpan(prefix.Length), out var process) && !isRunning(process))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Nichts da oder gesperrt: dann eben beim nächsten Start.
        }
    }

    /// <summary>Löscht den Ordner samt Inhalt; ein gesperrter Rest stört nicht.</summary>
    public static void Remove(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Der Zwischenordner für alles, was ein anderes Programm aus dem Dateibrowser bekommt (Ziehen, „Kopieren“): Die
/// Dateien werden erst hierher geladen und von hier weitergereicht (<see cref="VirtualDrop"/>). Jeder Abruf bekommt
/// seinen eigenen Unterordner; der ganze Ordner verschwindet mit dem Ende der App.
/// </summary>
public sealed class DropFetcher(string workDirectory) : IDisposable
{
    private const string FolderPrefix = "drag-";

    /// <summary>Der Zwischenordner dieses Prozesses unter <paramref name="root"/>.</summary>
    public static string WorkDirectory(string root) => WorkFolders.Of(root, FolderPrefix);

    /// <summary>Entfernt Zwischenordner von Prozessen, die es nicht mehr gibt.</summary>
    public static void RemoveStale(string root, Func<int, bool> isRunning) => WorkFolders.RemoveStale(root, FolderPrefix, isRunning);

    /// <summary>Ein neuer, leerer Ordner im Zwischenordner – wer ihn bekommt, entfernt ihn auch wieder.</summary>
    /// <exception cref="WorkFolderException">Andere könnten hineinsehen.</exception>
    public string NewFolder()
    {
        var folder = Path.Combine(workDirectory, Guid.NewGuid().ToString("N"));
        WorkFolders.Create(workDirectory, folder);
        return folder;
    }

    /// <summary>Die geholten Kopien sollen nicht liegen bleiben.</summary>
    public void Dispose() => WorkFolders.Remove(workDirectory);
}
