using NexusSSH.Core.Localization;

namespace NexusSSH.Core.Services;

/// <summary>Die Sätze der Rückfrage zum Host-Schlüssel, die von den Umständen abhängen.</summary>
public static class HostKeyWording
{
    /// <summary>So nennt der Kern das „Verfahren“, wenn er nach einem TLS-Zertifikat fragt (FTPS) statt nach einem Host-Schlüssel.</summary>
    public const string Certificate = "x509";

    public static bool IsCertificate(ConnectionPrompt.HostKey prompt) => prompt.Algorithm == Certificate;

    public static string Title(ConnectionPrompt.HostKey prompt) => IsCertificate(prompt)
        ? prompt.Changed ? L.Get("TlsChangedTitle") : L.Get("TlsUnknownTitle")
        : IsUnreadable(prompt) ? L.Get("HostKeyUnreadableTitle")
        : prompt.Changed ? L.Get("HostKeyChangedTitle") : L.Get("HostKeyUnknownTitle");

    public static string Intro(ConnectionPrompt.HostKey prompt) => IsCertificate(prompt)
        ? prompt.Changed ? L.Get("TlsChangedIntro") : L.Get("TlsUnknownIntro")
        : IsUnreadable(prompt) ? L.Get("HostKeyUnreadableIntro")
        : prompt.Changed ? L.Get("HostKeyChangedIntro") : L.Get("HostKeyUnknownIntro");

    /// <summary>
    /// Ob eine <c>known_hosts</c> sich nicht lesen ließ: Dann ist nichts geprüft. Der Kern fragt wie bei einem geänderten
    /// Schlüssel (darin könnte ein anderer oder ein Widerruf stehen), aber die Warnung sagt, welche Datei und warum – sonst
    /// käme sie bei jeder Verbindung ohne Grund, und man lernte, sie wegzuklicken.
    /// </summary>
    public static bool IsUnreadable(ConnectionPrompt.HostKey prompt)
        => prompt is { Changed: true, KnownHostsUnreadable: not null } && !IsCertificate(prompt);

    /// <summary>Die Warnung über einem geänderten Schlüssel oder Zertifikat – oder über einer Datei, die sich nicht lesen ließ.</summary>
    public static string Warning(ConnectionPrompt.HostKey prompt)
        => IsCertificate(prompt) ? L.Get("TlsChangedWarning")
            : IsUnreadable(prompt) ? L.Get("HostKeyUnreadableWarning", Format.Visible(prompt.KnownHostsFile ?? string.Empty), Format.Visible(prompt.KnownHostsUnreadable!))
            : L.Get("HostKeyChangedWarning");

    /// <summary>Was unter dem Fingerabdruck steht: was eine Zustimmung bewirkt bzw. wo der alte Eintrag steht.</summary>
    public static string Hint(ConnectionPrompt.HostKey prompt) => prompt.Changed
        ? IsCertificate(prompt) || IsUnreadable(prompt) ? string.Empty : ChangedHint(prompt)
        : IsCertificate(prompt) ? L.Get("TlsUnknownHint") : L.Get("HostKeyUnknownHint");

    // Ohne lesbare Datei gibt es keinen alten Schlüssel, den ein neuer ersetzte.
    public static string Accept(ConnectionPrompt.HostKey prompt) => prompt.Changed && !IsUnreadable(prompt)
        ? IsCertificate(prompt) ? L.Get("TlsReplace") : L.Get("HostKeyReplace")
        : L.Get("HostKeyTrust");

    /// <summary>
    /// Das Häkchen, ohne das sich nicht zustimmen lässt. Ließ sich eine Datei nicht lesen, ist nichts „anders“, sondern nichts geprüft:
    /// Vergleichen lässt sich der Fingerabdruck dann nur auf anderem Weg.
    /// </summary>
    public static string Understood(ConnectionPrompt.HostKey prompt)
        => IsUnreadable(prompt) ? L.Get("HostKeyUnreadableUnderstood") : L.Get("HostKeyUnderstood");

    /// <summary>
    /// Ob hier mehr auf dem Spiel steht als ein neuer Server: Der Benutzer kennt ihn schon, nur nicht so. Zustimmen soll dann
    /// nicht mit einem Klick gehen.
    /// </summary>
    public static bool IsAlarming(ConnectionPrompt.HostKey prompt) => prompt.Changed || prompt.OtherTypes.Count > 0;

    /// <summary>Was dann über allem steht; sonst leer.</summary>
    public static string Alarm(ConnectionPrompt.HostKey prompt)
        => prompt.Changed ? Warning(prompt)
            : IsAlarming(prompt) ? L.Get("HostKeyOtherType", PromptText.Line(string.Join(", ", prompt.OtherTypes)), PromptText.Line(prompt.Algorithm))
            : string.Empty;

    /// <summary>Der Server mit seinem Port, wo es nicht der übliche ist – bei einem Zertifikat (FTPS) immer.</summary>
    public static string Server(ConnectionPrompt.HostKey prompt)
    {
        var host = PromptText.Line(prompt.Host, 320);
        return prompt.Port == 22 && !IsCertificate(prompt) ? host
            : host.Contains(':', StringComparison.Ordinal) ? $"[{host}]:{prompt.Port}"
            : $"{host}:{prompt.Port}";
    }

    /// <summary>Die Zeile „Verfahren“: bei einem Zertifikat ein Wort dafür statt der Kennung des Kerns.</summary>
    public static string Kind(ConnectionPrompt.HostKey prompt) => IsCertificate(prompt) ? L.Get("TlsKind") : prompt.Algorithm;

    /// <summary>
    /// Bei geändertem Schlüssel: wo der alte Eintrag steht – und was mit ihm geschieht, wenn der Benutzer dem neuen
    /// vertraut. In der Liste der App wird er ersetzt; in <c>~/.ssh/known_hosts</c> des Benutzers bleibt er stehen
    /// (die App ändert diese Datei nie), dort müsste man die Zeile selbst entfernen, damit auch <c>ssh</c> den
    /// Server wieder ohne Warnung annimmt.
    /// </summary>
    public static string ChangedHint(ConnectionPrompt.HostKey prompt)
    {
        if (prompt.KnownHostsFile is not { Length: > 0 } file)
        {
            return string.Empty;
        }

        var where = L.Get("HostKeyChangedHint", file, prompt.KnownHostsLine ?? 0);
        return prompt.KnownHostsForeign
            ? $"{where} {L.Get("HostKeyChangedForeign", prompt.KnownHostsLine ?? 0)}"
            : $"{where} {L.Get("HostKeyChangedOwn")}";
    }
}
