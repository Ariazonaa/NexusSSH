using NexusSSH.Core.Backend.Native;

namespace NexusSSH.Core.Services;

/// <summary>
/// Der Datenordner beim Start einer Oberfläche: anlegen, und sagen, wenn dort andere schreiben dürfen. Unter Windows
/// schützt ihn der Benutzerordner, in dem er liegt; dort prüft die App seine Zugriffsliste selbst.
/// </summary>
public static class DataFolder
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const uint OldSharedFile = 0x1B4; // 0664 (umask 002)
    private const uint OldSharedFolder = 0x1FD; // 0775 (umask 002)
    private const uint PrivateFileBits = 0x180; // 0600
    private const uint PrivateFolderBits = 0x1C0; // 0700

    private static readonly string[] OwnRootFiles =
    [
        "settings.json",
        "settings.json.tmp",
        "transfers.json",
        "transfers.json.tmp",
        "profiles.json",
        "profiles.json.tmp",
        "known_hosts",
        "known_hosts.tmp",
        "trails.json",
        "trails.json.tmp",
        "tls_trust.json",
        "tls_trust.json.tmp",
        "keyring.json",
        "keyring.json.tmp",
        "app.lock",
    ];

    /// <summary>
    /// Eine neue Datei im Datenordner, unter Unix nur für den Benutzer – mit den Rechten angelegt, nicht erst danach: Dazwischen
    /// stünde sie nach der <c>umask</c> offen, mit 002 (Debian) auch zum Schreiben für die Gruppe. Was unter dem Namen schon liegt
    /// (eine Nachbardatei, die ein Absturz liegen ließ, vielleicht offener), wird vorher weggenommen: Beim Überschreiben blieben seine
    /// Rechte. Unter Windows wie <c>File.Create</c>.
    /// </summary>
    public static FileStream CreateFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        }

        File.Delete(path);
        return new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = PrivateFile });
    }

    /// <summary>Schreibt <paramref name="text"/> in eine neue Datei (<see cref="CreateFile"/>), UTF-8 ohne BOM wie <c>File.WriteAllText</c>.</summary>
    public static void WriteFile(string path, string text)
    {
        using var writer = new StreamWriter(CreateFile(path));
        writer.Write(text);
    }

    /// <summary>
    /// Ersetzt eine Datei im Datenordner ganz oder gar nicht: erst die Nachbardatei <c>.tmp</c> (<see cref="WriteFile"/>), dann
    /// getauscht. Danach hat sie die Rechte der neuen, auch wenn die alte offener war.
    /// </summary>
    public static void Replace(string path, string text)
    {
        var temp = path + ".tmp";
        WriteFile(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// Zum Anhängen: Fehlt die Datei, entsteht sie wie bei <see cref="CreateFile"/>; eine, die es gibt, behält ihre Rechte (der
    /// Benutzer kann sie so gewollt haben).
    /// </summary>
    public static FileStream Append(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = PrivateFile;
        }

        return new FileStream(path, options);
    }

    /// <summary>
    /// Legt den Ordner an, samt denen darüber, die noch fehlen – unter Unix nur für den Benutzer. Was es schon gibt,
    /// bleibt, wie es ist: Das kann der Benutzer so gewollt haben, und <see cref="Warning"/> sagt, was daran auffällt.
    /// </summary>
    public static void Create(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            CreatePrivate(Path.GetFullPath(folder));
        }
    }

    /// <summary>
    /// Jeder Ordner, den es noch nicht gibt, bekommt beim Anlegen seine Rechte – nicht erst danach: Dazwischen stünde er
    /// offen. Einer nach dem anderen, denn <c>Directory.CreateDirectory</c> legt die darüber nach der <c>umask</c> an:
    /// Mit 002 gehörte das Schreibrecht dort auch der Gruppe, und wer darüber schreiben darf, tauscht aus, was darin liegt.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static void CreatePrivate(string folder)
    {
        if (Path.GetDirectoryName(folder) is { Length: > 0 } above && !Directory.Exists(above))
        {
            CreatePrivate(above);
        }

        Directory.CreateDirectory(folder, Private);
    }

    /// <summary>
    /// Zieht alte Rechte aus früheren Fassungen (0664/0775 unter umask 002) bei eigenen Dateien und Unterordnern im
    /// Datenordner auf 0600/0700 nach. Der Datenordner selbst, fremde Dateien, Verweise und bewusst andere Rechte bleiben
    /// unberührt.
    /// </summary>
    public static void TightenOldPermissions(string folder)
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists(folder))
        {
            return;
        }

        foreach (var name in OwnRootFiles)
        {
            TightenFile(Path.Combine(folder, name));
        }

        TightenMatchingFiles(folder, name =>
            name.StartsWith("settings.json.unreadable-", StringComparison.Ordinal)
            || (name.StartsWith("keyring", StringComparison.Ordinal) && name.EndsWith(".lock", StringComparison.Ordinal)));

        TightenSubfolder(Path.Combine(folder, "logs"), name =>
            name is "app.log" or "transfers.csv"
            || name.StartsWith("app.log.", StringComparison.Ordinal));

        TightenSubfolder(Path.Combine(folder, "extensions"), name =>
            name is "state.json" or "state.json.tmp"
            || name.EndsWith(".nxext", StringComparison.Ordinal));

        var plugins = Path.Combine(folder, "plugins");
        if (TightenSubfolder(plugins, name =>
            name is "state.json" or "state.json.tmp"
            || name.EndsWith(".nxplugin", StringComparison.Ordinal)))
        {
            TightenSubfolder(Path.Combine(plugins, "data"), name =>
                name.EndsWith(".json", StringComparison.Ordinal)
                || name.EndsWith(".json.tmp", StringComparison.Ordinal));
        }
    }

    private static bool TightenSubfolder(string subfolder, Func<string, bool> ownFile)
    {
        if (!Directory.Exists(subfolder) || new FileInfo(subfolder).LinkTarget is not null)
        {
            return false;
        }

        try
        {
            PosixFolders.TightenOwnEntry(subfolder, directory: true, OldSharedFolder, PrivateFolderBits);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Fremder Ordner oder nicht änderbar: überspringen.
        }

        TightenMatchingFiles(subfolder, ownFile);
        return true;
    }

    private static void TightenMatchingFiles(string folder, Func<string, bool> ownFile)
    {
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var file in files)
        {
            if (ownFile(Path.GetFileName(file)))
            {
                TightenFile(file);
            }
        }
    }

    private static void TightenFile(string path)
    {
        try
        {
            PosixFolders.TightenOwnEntry(path, directory: false, OldSharedFile, PrivateFileBits);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Einzelne Fehler halten das Nachziehen der übrigen Dateien nicht auf.
        }
    }

    /// <summary>Was zum Datenordner zu sagen ist (<see cref="DataFolderCheck.Warning"/>), gefragt an diesem Rechner.</summary>
    /// <param name="user">Als wer die App läuft; <c>null</c> heißt „nicht festzustellen“.</param>
    /// <param name="read">Besitzer und Rechte eines Ordners; ein Verweis zählt als der, auf den er zeigt.</param>
    public static string? Warning(string folder, Func<uint?>? user = null, Func<string, FolderOwnership?>? read = null)
    {
        read ??= path => PosixFolders.Read(path, follow: true);
        return (user ?? PosixFolders.User)() is { } own
            ? DataFolderCheck.Warning(folder, own, read)
            : DataFolderCheck.Warning(folder, 0, _ => null);
    }
}
