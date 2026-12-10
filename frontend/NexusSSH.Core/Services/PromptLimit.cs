namespace NexusSSH.Core.Services;

/// <summary>
/// Bremst einen Server, der immer wieder fragt und die Frage selbst zurückzieht (er beendet die Verbindung, die App verbindet
/// neu, er fragt wieder): Jeder dieser Dialoge nähme dem Benutzer die Tasten weg. Wer antwortet oder ablehnt, hat es selbst in
/// der Hand und zählt nicht.
/// </summary>
public sealed class PromptLimit(TimeProvider time)
{
    /// <summary>So oft nacheinander darf ein Server seine Frage zurückziehen.</summary>
    public const int MaxWithdrawn = 3;

    /// <summary>So lange fragt die App dann nicht mehr für ihn.</summary>
    public static readonly TimeSpan Rest = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, (int Count, long Last)> _withdrawn = new(StringComparer.Ordinal);

    /// <summary>Ob für dieses Ziel gerade nicht gefragt wird.</summary>
    public bool Refuses(string target) => Count(target) >= MaxWithdrawn;

    /// <summary>
    /// Der Server hat die Frage hinfällig gemacht (<see cref="ConnectionPrompt.Withdrawn"/>): Er beendete die Verbindung, während sie
    /// offen war. Schließt der Benutzer den Tab, zählt das nicht.
    /// </summary>
    public void Withdrawn(string target) => _withdrawn[target] = (Count(target) + 1, time.GetTimestamp());

    /// <summary>Der Benutzer hat geantwortet, zugestimmt oder nicht.</summary>
    public void Answered(string target) => _withdrawn.Remove(target);

    private int Count(string target)
        => _withdrawn.TryGetValue(target, out var seen) && time.GetElapsedTime(seen.Last) < Rest ? seen.Count : 0;
}
