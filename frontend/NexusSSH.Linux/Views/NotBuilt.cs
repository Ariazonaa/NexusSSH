using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Befehle, deren Fläche die Linux-Fassung noch nicht hat (zurzeit keine): Sie fehlen in der Palette
/// und in der Liste der Tastenkürzel, sonst geschähe auf Enter nichts. Wer eine dieser Flächen baut, nimmt ihre Kennungen heraus.
/// Was es unter Linux gar nicht gibt (Sitzungen aus der Registry, eigene Skalierung), lässt schon Core weg.
/// </summary>
internal static class NotBuilt
{
    private static readonly HashSet<string> Ids = new(StringComparer.Ordinal)
    {
        // Zurzeit keine mehr: Hilfe, Tastenkürzel, Diagnosepaket, Update-Prüfung, tmux/screen und „nur das Terminal“ kamen mit L2.1.
    };

    // Einstellungen, auf die in dieser Fassung noch niemand hört – zurzeit keine mehr (Editor und Vergleich kamen mit dem Dateibrowser,
    // Hinweise und Töne mit den Anschlüssen an den Desktop). Was hier steht, fehlt auf der Seite der Einstellungen und in ihrer Suche;
    // LinuxNotBuiltTests (Core.Tests) prüft, dass wirklich niemand darauf hört.
    private static readonly HashSet<string> SettingKeys = new(StringComparer.Ordinal)
    {
    };

    // Aktionen des Dateibrowsers, die es hier nicht gibt: „In die Zwischenablage“ – unter Linux gehen Dateien aus der App nur über
    // „Herunterladen nach …“ in den Dateimanager.
    private static readonly HashSet<FileAction> FileActions =
    [
        FileAction.CopyFiles,
    ];

    /// <summary>Ob der Dateibrowser diese Aktion in dieser Fassung noch nicht anbietet.</summary>
    public static bool LacksFile(FileAction action) => FileActions.Contains(action);

    /// <summary>Ob es den Befehl in dieser Fassung schon gibt.</summary>
    public static bool Lacks(string? id) => id is not null && Ids.Contains(id);

    /// <summary>Ob auf diese Einstellung (Schlüssel wie in <c>Tag="set:…"</c>) in dieser Fassung noch niemand hört.</summary>
    public static bool LacksSetting(string key) => SettingKeys.Contains(key);

    /// <summary>Alle Einstellungen, auf die noch niemand hört.</summary>
    public static IReadOnlyCollection<string> Settings => SettingKeys;
}
