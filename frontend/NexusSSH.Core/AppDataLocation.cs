namespace NexusSSH.Core;

/// <summary>
/// Wo NexusSSH seine Daten ablegt: <c>%LOCALAPPDATA%\NexusSSH</c>, unter Linux <c>~/.local/share/NexusSSH</c>
/// (<c>$XDG_DATA_HOME</c>). Die Umgebungsvariable
/// <c>NEXUSSSH_DATA_DIR</c> legt einen anderen Ordner fest – für Tests an der laufenden App, die die echten
/// Profile nicht anfassen sollen.
/// </summary>
public static class AppDataLocation
{
    public const string OverrideVariable = "NEXUSSSH_DATA_DIR";

    /// <summary>
    /// Umgebungsvariable für einen anderen Ordner als <c>~/.ssh</c>: Aus ihm kommen <c>known_hosts</c>, die
    /// Standardschlüssel und die <c>config</c> für den Import.
    /// </summary>
    public const string SshDirectoryVariable = "NEXUSSSH_SSH_DIR";

    public static string Root { get; } = Resolve(
        Environment.GetEnvironmentVariable(OverrideVariable),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, FolderOption(HostSystem.Current)));

    /// <summary>
    /// Wie der Ordner des Systems erfragt wird. Unter Linux ohne nachzusehen, ob es ihn gibt: <c>~/.local/share</c>
    /// fehlt in einem frischen Konto, und .NET nennte dann einen leeren Pfad – der Datenordner läge im aktuellen Ordner.
    /// </summary>
    public static Environment.SpecialFolderOption FolderOption(SystemKind system)
        => system == SystemKind.Windows ? Environment.SpecialFolderOption.None : Environment.SpecialFolderOption.DoNotVerify;

    /// <summary>
    /// Der Datenordner: ausdrücklich genannt, sonst unter dem Benutzerprofil. Immer ein absoluter Pfad – unter Linux kann
    /// <c>HOME</c> relativ sein, und der Ordner wanderte sonst mit dem aktuellen.
    /// </summary>
    public static string Resolve(string? custom, string localApplicationData, SystemKind? system = null)
        => custom is { Length: > 0 } ? Path.GetFullPath(custom)
            : (system ?? HostSystem.Current) == SystemKind.Windows ? Path.Combine(localApplicationData, "NexusSSH")
            : Path.GetFullPath(Path.Combine(localApplicationData, "NexusSSH"));

    /// <summary>Der Ordner aus <see cref="SshDirectoryVariable"/>; <c>null</c>, wenn der des Benutzers gilt.</summary>
    public static string? SshDirectory { get; } = Environment.GetEnvironmentVariable(SshDirectoryVariable) is { Length: > 0 } custom
        ? Path.GetFullPath(custom)
        : null;

    public static string SettingsFile => Path.Combine(Root, "settings.json");

    /// <summary>Transfers, die sich noch einmal versuchen lassen – auch nach einem Neustart.</summary>
    public static string TransfersFile => Path.Combine(Root, "transfers.json");

    /// <summary>Benutzerdaten des eingebetteten Browsers (WebView2) für das Terminal.</summary>
    public static string WebViewData => Path.Combine(Root, "WebView2");

    public static string LogFile => Path.Combine(Root, "logs", "app.log");

    /// <summary>Das Transfer-Protokoll – nur geschrieben, wenn der Benutzer es eingeschaltet hat.</summary>
    public static string TransferLogFile => Path.Combine(Root, "logs", "transfers.csv");

    /// <summary>
    /// Unter diesem Ordner liegen die Dateien, die zum Bearbeiten vom Server geholt wurden – im Temp-Ordner, weil
    /// sie nur für die Dauer der Sitzung da sind. Unter Linux im Cache des Benutzers (<c>~/.cache/NexusSSH/work</c>): Der
    /// Temp-Ordner gehört dort allen Benutzern, und wer den Ordner darin zuerst anlegt, könnte lesen und ändern, was
    /// geholt wird. Der Cache kommt in keine Sicherung, anders als der Datenordner.
    /// </summary>
    public static string EditRoot => WorkRoot(
        HostSystem.Current,
        Path.GetTempPath(),
        Environment.GetEnvironmentVariable("XDG_CACHE_HOME"),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, FolderOption(HostSystem.Current)));

    /// <summary>
    /// Wo <see cref="EditRoot"/> auf einem System liegt. Ein leeres oder relatives <c>XDG_CACHE_HOME</c> gilt nicht (so
    /// verlangt es die XDG Base Directory Specification); der Pfad ist immer absolut, auch wenn <c>HOME</c> es nicht ist.
    /// </summary>
    public static string WorkRoot(SystemKind system, string temp, string? cacheHome, string home)
        => system == SystemKind.Windows
            ? Path.Combine(temp, "NexusSSH")
            : Path.GetFullPath(Path.Combine(cacheHome is ['/', ..] ? cacheHome : Path.Combine(home, ".cache"), "NexusSSH", "work"));
}
