namespace NexusSSH.Core.Services;

/// <summary>
/// Sucht ein Programm unter Linux nach seinem Namen. Nötig, weil <c>Process.Start</c> einen bloßen Namen zuerst neben
/// der App und im aktuellen Ordner sucht und erst dann im <c>PATH</c> – läge dort eine Datei namens <c>kate</c>, wäre
/// sie der Editor. Hier zählen nur absolute Ordner des <c>PATH</c>, und heraus kommt ein absoluter Pfad.
/// </summary>
public static class ProgramFinder
{
    /// <summary>
    /// Der Pfad des ersten Programms dieses Namens. Ein relativer oder leerer Eintrag im <c>PATH</c> (<c>.</c>,
    /// <c>bin</c>, <c>::</c>) meint den aktuellen Ordner und wird übergangen; ein Name mit <c>/</c> ist keiner.
    /// </summary>
    /// <param name="path">Der <c>PATH</c>: Ordner, mit <c>:</c> getrennt.</param>
    /// <param name="isProgram">Ob unter diesem Pfad eine ausführbare Datei liegt.</param>
    public static string? OnPath(string name, string? path, Func<string, bool> isProgram)
        => path is null || name is "" or "." or ".." || name.Contains('/') || name.Contains('\0')
            ? null
            : path.Split(':')
                .Where(folder => folder.StartsWith('/'))
                .Select(folder => $"{folder.TrimEnd('/')}/{name}")
                .FirstOrDefault(isProgram);

    /// <summary>Wie <see cref="OnPath"/>, mit dem <c>PATH</c> und den Dateien dieses Rechners.</summary>
    public static string? Find(string name) => OnPath(name, Environment.GetEnvironmentVariable("PATH"), IsProgram);

    /// <summary>
    /// Ob hier eine Datei liegt, die jemand ausführen darf. Ein Verweis zählt als das, worauf er zeigt – seine eigenen
    /// Rechte sagen unter Linux nichts.
    /// </summary>
    public static bool IsProgram(string path)
    {
        const UnixFileMode Execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        try
        {
            return (File.ResolveLinkTarget(path, returnFinalTarget: true) ?? new FileInfo(path)) is FileInfo { Exists: true } file
                && (file.UnixFileMode & Execute) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
