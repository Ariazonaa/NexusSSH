using NexusSSH.Core.Localization;

namespace NexusSSH.Core.Services;

/// <summary>
/// Grenzen für Bilder im Betrachter, geteilt zwischen Windows und Linux. Die Datei kommt vom Server: Ein paar Hundert Bytes
/// können ein Bild von 40 000 × 40 000 Punkten ankündigen, und dekodiert bräuchte es Gigabytes. Beide Oberflächen lesen erst
/// den Kopf (Breite und Höhe, ohne zu dekodieren) und fragen hier, ob das Bild gezeigt werden darf.
/// </summary>
public static class ViewerImageLimits
{
    /// <summary>So viele Punkte hat eine Seite höchstens.</summary>
    public const int MaxSide = 16384;

    /// <summary>So viele Punkte hat ein Bild höchstens (64 Millionen, dekodiert gut 256 MB).</summary>
    public const long MaxPixels = 64L * 1024 * 1024;

    /// <summary>Ob ein Bild dieser Größe gezeigt wird.</summary>
    public static bool Fits(long width, long height)
        => width is > 0 and <= MaxSide && height is > 0 and <= MaxSide && width * height <= MaxPixels;

    /// <summary>
    /// Ob ein Bild dieser Größe gezeigt werden darf: <c>null</c>, wenn es in die Grenzen passt; sonst der Hinweis für den
    /// Betrachter (bei 0 oder negativ „kein Bild“, über den Grenzen „zu groß“).
    /// </summary>
    public static string? Problem(long width, long height)
        => width <= 0 || height <= 0 ? L.Get("PreviewNotText")
            : Fits(width, height) ? null
            : L.Get("ViewerImageTooLarge", width, height);
}
