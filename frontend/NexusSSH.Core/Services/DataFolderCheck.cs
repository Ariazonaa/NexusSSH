using NexusSSH.Core.Localization;

namespace NexusSSH.Core.Services;

/// <summary>
/// Ein Eintrag der Zugriffsliste eines Ordners, so weit er hier zählt: wer, und ob ihm damit das Schreiben erlaubt ist.
/// </summary>
/// <param name="Sid">Die Kennung des Kontos oder der Gruppe (<c>S-1-5-…</c>).</param>
/// <param name="Name">Der Name dazu, wenn Windows ihn kennt – sonst die Kennung.</param>
/// <param name="Rights">Die erlaubten Rechte als Bits, wie Windows sie führt.</param>
public sealed record FolderGrant(string Sid, string Name, int Rights);

/// <summary>Besitzer und Rechte eines Ordners unter Linux.</summary>
/// <param name="OwnerUid">Die Nummer des Besitzers.</param>
/// <param name="Mode">Die Rechte (<c>rwxrwxrwx</c>).</param>
public sealed record FolderOwnership(uint OwnerUid, UnixFileMode Mode);

/// <summary>
/// Prüft, wem der Datenordner gehört. Die App vertraut ihm ganz: Dort steht, welches Programm „Bearbeiten“ und
/// „Vergleichen“ starten, welche Transfers sich wiederholen lassen, welchen Servern und Zertifikaten sie traut und
/// wohin ein Profil führt. Wer dort schreiben kann, kann das alles ändern – das soll nur der Benutzer selbst sein
/// (und, wer den Rechner verwaltet). Ob es so ist, sagt die Zugriffsliste des Ordners (Linux: Besitzer
/// und Rechte); die liest die Oberfläche, hier steht nur die Auswertung.
/// </summary>
public static class DataFolderCheck
{
    // Schreiben, anhängen, Unterordner leeren, Rechte ändern, Besitz übernehmen – und die allgemeinen Rechte
    // „Schreiben“ und „Alles“, wie sie in vererbten Einträgen stehen.
    private const int WriteData = 0x2;
    private const int AppendData = 0x4;
    private const int DeleteChild = 0x40;
    private const int Delete = 0x10000;
    private const int ChangePermissions = 0x40000;
    private const int TakeOwnership = 0x80000;
    private const int GenericWrite = 0x40000000;
    private const int GenericAll = 0x10000000;
    private const int Writes = WriteData | AppendData | DeleteChild | Delete | ChangePermissions | TakeOwnership | GenericWrite | GenericAll;

    // Wer den Rechner verwaltet, kann ohnehin alles: das System, die Administratoren, der Installer von Windows.
    // „Ersteller-Besitzer“ und „Besitzerrechte“ meinen den, der eine Datei angelegt hat – hier den Benutzer selbst.
    private static readonly string[] Trusted = ["S-1-5-18", "S-1-5-32-544", "S-1-3-0", "S-1-3-4"];
    private const string TrustedInstallerPrefix = "S-1-5-80-";

    /// <summary>
    /// Die Namen aller, die außer dem Benutzer und den Verwaltern des Rechners im Ordner schreiben dürfen – jeder
    /// einmal, in der Reihenfolge der Liste. Leer heißt: Der Ordner gehört dem Benutzer allein.
    /// </summary>
    public static IReadOnlyList<string> OthersWhoCanWrite(IEnumerable<FolderGrant> grants, string ownSid)
    {
        var others = new List<string>();
        foreach (var grant in grants)
        {
            if ((grant.Rights & Writes) == 0
                || string.Equals(grant.Sid, ownSid, StringComparison.OrdinalIgnoreCase)
                || Trusted.Contains(grant.Sid, StringComparer.OrdinalIgnoreCase)
                || grant.Sid.StartsWith(TrustedInstallerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Der Name kommt aus dem Verzeichnis des Rechners oder der Domäne – wie jeder fremde Text ohne Steuerzeichen.
            var name = Format.Visible(grant.Name is { Length: > 0 } ? grant.Name : grant.Sid);
            if (!others.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                others.Add(name);
            }
        }

        return others;
    }

    /// <summary>
    /// Wer außer dem Benutzer im Ordner schreiben darf, nach den Regeln von POSIX: ein anderer Besitzer (auch root – die
    /// App liefe dann mit einem Ordner, den sie nicht selbst angelegt hat), die Gruppe, alle anderen. Ein fremder
    /// Besitzer zählt auch ohne Schreibrecht: Er kann es sich geben.
    /// </summary>
    public static IReadOnlyList<string> OthersWhoCanWrite(FolderOwnership folder, uint ownUid)
    {
        var others = new List<string>();
        if (folder.OwnerUid != ownUid)
        {
            others.Add(L.Get("DataFolderOwner", folder.OwnerUid));
        }

        if (folder.Mode.HasFlag(UnixFileMode.GroupWrite))
        {
            others.Add(L.Get("DataFolderGroup"));
        }

        if (folder.Mode.HasFlag(UnixFileMode.OtherWrite))
        {
            others.Add(L.Get("DataFolderEveryone"));
        }

        return others;
    }

    /// <summary>
    /// Was zum Datenordner unter Linux zu sagen ist; <c>null</c>, wenn er dem Benutzer allein gehört. Lässt sich das
    /// nicht feststellen, wird das gesagt – „nicht nachgesehen“ heißt nicht „in Ordnung“.
    /// </summary>
    /// <param name="ownUid">Die Nummer des Benutzers, unter der die App läuft (<c>geteuid</c>).</param>
    /// <param name="read">
    /// Besitzer und Rechte eines Ordners, wie <c>stat</c> sie nennt; <c>null</c> oder eine Ausnahme heißt „nicht zu
    /// lesen“. Ist der Ordner ein Verweis, zählt der, auf den er zeigt (also nicht <c>lstat</c>) – die Rechte eines
    /// Verweises selbst sind unter Linux immer 0777.
    /// </param>
    public static string? Warning(string folder, uint ownUid, Func<string, FolderOwnership?> read)
    {
        FolderOwnership? ownership;
        try
        {
            ownership = read(folder);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ownership = null;
        }

        if (ownership is null)
        {
            return L.Get("LogDataFolderUnknown", Format.Visible(folder));
        }

        return OthersWhoCanWrite(ownership, ownUid) is { Count: > 0 } others
            ? L.Get("LogDataFolderShared", Format.Visible(folder), string.Join(", ", others))
            : null;
    }
}
