namespace NexusSSH.Core.Models;

/// <summary>
/// Etwas, das ein Download anlegen würde: eine Datei oder ein Verzeichnis des Servers samt dem Ort, an dem es auf
/// diesem Rechner landet.
/// </summary>
/// <param name="RemotePath">Voller Pfad auf dem Server.</param>
/// <param name="LocalPath">
/// Relativ zum Zielordner, mit <c>/</c> getrennt. Die Namen legt das Backend fest – sie müssen nicht die des Servers
/// sein (<c>a:b</c> wird unter Windows zu <c>a_b</c>).
/// </param>
/// <param name="Modified"><see cref="DateTimeOffset.MinValue"/>, wenn der Server keine Zeit nennt.</param>
/// <param name="Grain">
/// So viel lässt <paramref name="Modified"/> weg, weil die Liste des Servers keine Sekunden nennt (eine Minute oder
/// einen Tag); null, wenn die Zeit genau ist. Wie die beiden danach nur auf Nachfrage bekannt.
/// </param>
/// <param name="TimeNotKept">Der Server nimmt keine Zeiten an: Ein Upload trägt dort die der Übertragung.</param>
/// <param name="ZoneUnknown"><paramref name="Modified"/> steht in einer Zeitzone, die sich nicht herausfinden lässt: Wer sie setzt, setzte eine falsche.</param>
/// <param name="TimeNotKeptHere">Ein Download trägt die Zeit der Übertragung: Hier kam eine nicht an, oder der Server nennt keine.</param>
public sealed record RemoteTreeEntry(
    string RemotePath,
    string LocalPath,
    bool IsDirectory,
    long Size,
    DateTimeOffset Modified,
    TimeSpan Grain = default,
    bool TimeNotKept = false,
    bool TimeNotKeptHere = false,
    bool ZoneUnknown = false);
