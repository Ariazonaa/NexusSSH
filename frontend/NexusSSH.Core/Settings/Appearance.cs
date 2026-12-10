namespace NexusSSH.Core.Settings;

/// <summary>Was der Benutzer als Aussehen gewählt hat.</summary>
public enum AppearanceChoice
{
    /// <summary>Immer dunkel, reines Schwarz – die Vorgabe, wie unter Windows.</summary>
    Dark,

    /// <summary>Hell oder dunkel, wie der Desktop.</summary>
    System,

    /// <summary>Immer hell.</summary>
    Light,
}

/// <summary>Das Aussehen, das gilt.</summary>
public enum Look
{
    Dark,
    Light,

    /// <summary>Hoher Kontrast, helle Schrift auf Schwarz.</summary>
    ContrastDark,

    /// <summary>Hoher Kontrast, schwarze Schrift auf Weiß.</summary>
    ContrastLight,
}

/// <summary>
/// Welches Aussehen und welcher Akzent gelten – aus der Wahl des Benutzers und dem, was der Desktop meldet. Die
/// Oberfläche fragt nur den Desktop und setzt das Ergebnis.
/// </summary>
public static class Appearance
{
    /// <param name="desktopDark">Ob der Desktop dunkel ist.</param>
    /// <param name="highContrast">Ob der Desktop hohen Kontrast verlangt. Der gilt immer, samt hell oder dunkel des Desktops.</param>
    public static Look LookOf(AppearanceChoice choice, bool desktopDark, bool highContrast)
        => highContrast ? (desktopDark ? Look.ContrastDark : Look.ContrastLight)
            : choice == AppearanceChoice.Light || (choice == AppearanceChoice.System && !desktopDark) ? Look.Light
            : Look.Dark;

    /// <summary>
    /// Die Akzentfarbe (<c>#rrggbb</c>) zur Wahl in den Einstellungen. „Wie das System“ nimmt die des Desktops; nennt er
    /// keine, gilt die eigene der App.
    /// </summary>
    public static string AccentOf(string? id, string? desktop)
        => AccentColors.Find(id).Hex
            ?? (desktop is ['#', .. { Length: 6 } digits] && digits.All(char.IsAsciiHexDigit) ? desktop : AccentColors.Find(AccentColors.DefaultId).Hex!);

    /// <summary>Der Kontrast zweier Farben, wie WCAG 2 ihn rechnet: 1 (gleich) bis 21 (Schwarz auf Weiß).</summary>
    public static double Contrast((byte R, byte G, byte B) one, (byte R, byte G, byte B) other)
    {
        var (a, b) = (Luminance(one), Luminance(other));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);

        static double Luminance((byte R, byte G, byte B) color) => (0.2126 * Part(color.R)) + (0.7152 * Part(color.G)) + (0.0722 * Part(color.B));

        static double Part(byte value)
        {
            var share = value / 255.0;
            return share <= 0.04045 ? share / 12.92 : Math.Pow((share + 0.055) / 1.055, 2.4);
        }
    }

    /// <summary>
    /// Die Schrift auf einer Fläche in der Akzentfarbe: das Dunkelblau des Entwurfs, solange es sich lesen lässt, sonst
    /// Weiß, sonst Schwarz. Schwarz oder Weiß geht auf jeder Farbe.
    /// </summary>
    public static (byte R, byte G, byte B) OnAccent((byte R, byte G, byte B) accent)
        => Contrast(accent, DraftText) >= TextContrast ? DraftText
            : Contrast(accent, White) >= TextContrast ? White
            : Black;

    /// <summary>
    /// Der Akzent als Symbol auf einer Fläche: er selbst, solange er sich mit <see cref="SymbolContrast"/> abhebt, sonst so
    /// weit aufgehellt oder abgedunkelt, bis er es tut.
    /// </summary>
    public static (byte R, byte G, byte B) AsSymbol((byte R, byte G, byte B) accent, (byte R, byte G, byte B) surface)
    {
        var toward = Contrast(surface, White) >= Contrast(surface, Black) ? byte.MaxValue : byte.MinValue;
        for (var step = 0; step < 20; step++)
        {
            var symbol = Mix(accent, toward, step / 20.0);
            if (Contrast(symbol, surface) >= SymbolContrast)
            {
                return symbol;
            }
        }

        return (toward, toward, toward);
    }

    private static readonly (byte R, byte G, byte B) White = (0xFF, 0xFF, 0xFF);

    private static readonly (byte R, byte G, byte B) Black = (0x00, 0x00, 0x00);

    // Die Schrift auf dem Akzent, wie der Entwurf sie hat (OnDraftAccentBrush der Windows-App).
    private static readonly (byte R, byte G, byte B) DraftText = (0x00, 0x12, 0x1F);

    /// <summary>So viel Kontrast braucht Schrift …</summary>
    public const double TextContrast = 4.5;

    /// <summary>… und so viel ein Symbol oder ein Rand, der etwas sagt.</summary>
    public const double SymbolContrast = 3;

    /// <summary>Eine hellere (<paramref name="toward"/> 255) oder dunklere (0) Stufe einer Farbe, um den Anteil <paramref name="share"/>.</summary>
    public static (byte R, byte G, byte B) Mix((byte R, byte G, byte B) color, byte toward, double share)
    {
        return (Channel(color.R), Channel(color.G), Channel(color.B));

        byte Channel(byte value) => (byte)Math.Round(value + ((toward - value) * share));
    }
}
