namespace NexusSSH.Core.Terminals;

/// <summary>
/// Wie viele Zeilen jedes Terminal zum Zurückblättern und Suchen behält (<c>scrollback</c> von xterm.js) – und was
/// das ungefähr an Speicher kostet, wenn der Verlauf voll ist.
/// </summary>
public static class Scrollback
{
    /// <summary>So viele Zeilen waren es, bevor es diese Einstellung gab.</summary>
    public const int Default = 10_000;

    /// <summary>Darunter fänden Suche und „Verlauf speichern“ zu wenig.</summary>
    public const int Min = 1_000;

    /// <summary>Darüber kostete ein volles Terminal weit über ein halbes Gigabyte.</summary>
    public const int Max = 500_000;

    /// <summary>Darüber sagt die Einstellung, was ein volles Terminal an Speicher braucht.</summary>
    public const int WarnAbove = 50_000;

    // xterm.js hält jede Zelle in drei 32-Bit-Zahlen (Zeichen, Vorder- und Hintergrund); 120 Spalten sind ein
    // breites Fenster. Ohne die Verwaltung um jede Zeile – die Schätzung ist eine Untergrenze.
    private const int BytesPerCell = 12;
    private const int Columns = 120;

    /// <summary>Die Zahl der Zeilen in ihren Grenzen.</summary>
    public static int Lines(int lines) => Math.Clamp(lines, Min, Max);

    /// <summary>Ungefähr so viele Megabyte braucht ein Terminal, wenn sein Verlauf voll ist – auf zehn gerundet.</summary>
    public static int Megabytes(int lines) => (int)Math.Round((double)Lines(lines) * Columns * BytesPerCell / (1024 * 1024) / 10) * 10;
}
