namespace NexusSSH.Core.Settings;

/// <summary>
/// Die Maße der Oberfläche, gewöhnlich oder kompakt (<see cref="AppSettings.Compact"/>): Abstand zwischen zwei Karten (und zum Rand des
/// Fensters), ihre Rundung, und wie hoch eine Zeile einer Liste mindestens ist und wie viel Rand sie oben und unten hat. <c>null</c>
/// heißt: wie das Aussehen der Oberfläche es vorgibt. Die Werte sind die der Windows-App (<c>Ui.ApplyDensity</c>).
/// </summary>
public sealed record UiDensity(double Gap, double CardRadius, double? RowHeight, double? RowPadding)
{
    /// <summary>Wie nach der Installation.</summary>
    public static UiDensity Regular { get; } = new(8, 10, null, null);

    /// <summary>Dichtere Listen, kleinere Rundungen und Abstände.</summary>
    public static UiDensity Compact { get; } = new(4, 6, 24, 2);

    public static UiDensity Of(bool compact) => compact ? Compact : Regular;
}
