namespace NexusSSH.Core.Services;

/// <summary>
/// Die Schalter eines Starts – dieselben wie unter Windows (dort liest sie <c>App.xaml.cs</c>).
/// </summary>
/// <param name="Demo">Beispieldaten statt des Rust-Kerns (<c>--demo</c>, <c>--demo-full</c>).</param>
/// <param name="FullDemo">Die Beispieldaten für Prüfläufe (<c>--demo-full</c>).</param>
/// <param name="NoActivate">Das Fenster nimmt den Fokus nicht (<c>--no-activate</c>).</param>
public sealed record StartOptions(bool Demo, bool FullDemo, bool NoActivate)
{
    /// <summary>Der Datenordner, ohne den ein Selbsttest nicht startet.</summary>
    public const string DataFolderVariable = "NEXUSSSH_DATA_DIR";

    /// <summary>Statt <c>~/.ssh</c>; ohne ihn startet der Selbsttest mit Verbindung nicht.</summary>
    public const string SshFolderVariable = "NEXUSSSH_SSH_DIR";

    /// <summary>
    /// Der Selbsttest der ausgelieferten Fassung (<c>--self-test</c>): mit den Beispieldaten für Prüfläufe, ohne den Fokus zu
    /// nehmen; er geht jede Seite einmal durch und endet mit 0 oder 3.
    /// </summary>
    public bool SelfTest { get; init; }

    /// <summary>
    /// Der Selbsttest mit einer echten Verbindung zum Testserver auf 127.0.0.1 und diesem Port (<c>--self-test-live &lt;port&gt;</c>);
    /// <c>null</c> ohne ihn.
    /// </summary>
    public int? LivePort { get; init; }

    /// <summary>So viele Zeilen schreibt der Testserver für die Messung des Terminals (<c>--self-test-flood &lt;zeilen&gt;</c>).</summary>
    public int? FloodLines { get; init; }

    /// <summary>Ein Selbsttest läuft: niemand sieht zu, und nichts davon bleibt in den Einstellungen.</summary>
    public bool Unattended => SelfTest || LivePort is not null;

    /// <summary>
    /// Was einem Selbsttest fehlt, um nie in den Daten des Benutzers zu laufen: der Name der Umgebungsvariablen, die gesetzt sein
    /// muss, oder <c>null</c>. Ein Selbsttest legt Profile an und merkt sich Host-Schlüssel.
    /// </summary>
    public string? MissingFolder(Func<string, string?> environment)
        => Unattended && string.IsNullOrEmpty(environment(DataFolderVariable)) ? DataFolderVariable
            : LivePort is not null && string.IsNullOrEmpty(environment(SshFolderVariable)) ? SshFolderVariable
            : null;

    /// <summary>
    /// Liest die Argumente; <c>null</c> heißt: gar nicht starten. Ein Link kommt als einziges Argument. Steht etwas
    /// daneben, hat ein Programm ihn ohne Kodierung weitergereicht, und aus einem <c>"</c> darin wurden Schalter der App.
    /// </summary>
    public static StartOptions? Parse(IReadOnlyList<string> arguments)
    {
        if (arguments.Count > 1 && arguments.Any(LaunchRequest.IsLink))
        {
            return null;
        }

        // Wie unter Windows: Mit beiden Schaltern läuft der Selbsttest mit Beispieldaten. Mit Verbindung spricht der Kern.
        var selfTest = Has("--self-test");
        var live = selfTest ? null : Number("--self-test-live", 65535);
        var full = selfTest || (live is null && Has("--demo-full"));
        return new StartOptions(full || (live is null && Has("--demo")), full, selfTest || live is not null || Has("--no-activate"))
        {
            SelfTest = selfTest,
            LivePort = live,
            FloodLines = live is null ? null : Number("--self-test-flood", 10_000_000),
        };

        bool Has(string argument) => arguments.Contains(argument, StringComparer.OrdinalIgnoreCase);

        // Die Zahl hinter dem Schalter, von 1 bis höchstens; sonst gilt er als nicht gegeben.
        int? Number(string argument, int most)
        {
            var at = arguments.ToList().FindIndex(given => given.Equals(argument, StringComparison.OrdinalIgnoreCase));
            return at >= 0 && at + 1 < arguments.Count
                && int.TryParse(arguments[at + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
                && value >= 1 && value <= most
                    ? value
                    : null;
        }
    }
}
