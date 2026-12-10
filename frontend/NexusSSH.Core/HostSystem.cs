namespace NexusSSH.Core;

/// <summary>Das Betriebssystem, für das Core etwas anders tut.</summary>
public enum SystemKind
{
    Windows,

    /// <summary>Linux – und alles andere, was sich wie ein Unix verhält.</summary>
    Linux,
}

/// <summary>
/// Das laufende System. Regeln und Listen, die je System anders sind (Schriften, Editoren, Orte, Texte), nehmen ein
/// <see cref="SystemKind"/> entgegen und haben dieses als Vorgabe – so durchlaufen Tests beide Zweige auf jedem
/// Rechner. Systemaufrufe (einen Prozess starten, Besitzer und Rechte lesen, Eingehängtes nennen) kommen als Funktion
/// hinein.
/// </summary>
public static class HostSystem
{
    public static SystemKind Current { get; } = OperatingSystem.IsWindows() ? SystemKind.Windows : SystemKind.Linux;
}
