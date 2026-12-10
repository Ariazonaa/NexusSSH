namespace NexusSSH.Core.ViewModels;

/// <summary>Rechnen mit Reitern und Bereichen: wohin ein gezogener Reiter fällt, welcher Bereich der nächste ist.</summary>
public static class TabMoves
{
    /// <summary>
    /// An welche Stelle ein Reiter rückt, wenn er bei <paramref name="x"/> losgelassen wird: hinter jeden anderen, dessen Mitte
    /// links davon liegt.
    /// </summary>
    /// <param name="tabs">Links und Breite jedes Reiters, in ihrer Reihenfolge.</param>
    public static int Target(IReadOnlyList<(double Left, double Width)> tabs, int from, double x)
        => from < 0 || from >= tabs.Count
            ? -1
            : tabs.Where((tab, index) => index != from && x > tab.Left + (tab.Width / 2)).Count();

    /// <summary>Wo die Marke steht, während ein Reiter gezogen wird: an der Kante, die er dort haben wird.</summary>
    public static double Mark(IReadOnlyList<(double Left, double Width)> tabs, int from, int to)
        => from < 0 || from >= tabs.Count || to < 0 || to >= tabs.Count ? 0
            : to > from ? tabs[to].Left + tabs[to].Width
            : tabs[to].Left;

    /// <summary>
    /// So weit über oder unter der Reiterleiste muss ein Reiter losgelassen werden, damit sein Terminal ein eigenes Fenster
    /// bekommt: gut zwei Zeilen der Titelleiste, also klar im Terminal.
    /// </summary>
    public const double DetachDistance = 100;

    /// <summary>
    /// Ob ein Reiter weit genug von der Leiste weg losgelassen wurde, um sein Terminal in ein eigenes Fenster zu lösen: außerhalb
    /// des Fensters (daneben, auf einem anderen Bildschirm) oder weit über bzw. unter der Leiste. Daneben in der Titelleiste zählt
    /// nicht. Schon ein paar Pixel unter den Reitern hieß sonst „heraus“, und beim Umsortieren löste sich ein Terminal, ohne dass es
    /// gewollt war (Meldung des Users, 2026-11-06).
    /// </summary>
    /// <param name="x">Wo der Zeiger steht, in den Maßen des Fensters; links oben ist 0.</param>
    /// <param name="y">Ebenso.</param>
    /// <param name="width">Wie breit das Fenster ist.</param>
    /// <param name="stripTop">Wo die Leiste beginnt.</param>
    /// <param name="stripBottom">Wo sie endet.</param>
    public static bool IsFarFromStrip(double x, double y, double width, double stripTop, double stripBottom)
        => !(x >= 0 && x <= width && y >= stripTop - DetachDistance && y <= stripBottom + DetachDistance);

    /// <summary>
    /// Welches Feld der Reihe als nächstes dran ist (<paramref name="delta"/> +1 oder −1), im Kreis. Liegt der Fokus in keinem,
    /// ist es <paramref name="home"/>.
    /// </summary>
    public static T Next<T>(IReadOnlyList<T> zones, T? current, int delta, T home) where T : struct
    {
        var all = zones.ToList();
        if (current is { } zone && all.IndexOf(zone) is >= 0 and var index)
        {
            return all[(((index + delta) % all.Count) + all.Count) % all.Count];
        }

        return all.Contains(home) ? home : all[0];
    }
}
