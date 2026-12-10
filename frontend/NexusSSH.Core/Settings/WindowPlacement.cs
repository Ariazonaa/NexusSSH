namespace NexusSSH.Core.Settings;

/// <summary>
/// Wo das Fenster wieder aufgeht. Ist die Titelleiste auf dem Bildschirm zu greifen, bleibt es, wo es war, auch wenn es
/// über den Rand oder auf einen zweiten Bildschirm ragt. Sonst (der Bildschirm von damals fehlt) rückt es herein: Ein
/// Fenster, das niemand sieht, ließe sich mit der Maus nicht zurückholen.
/// </summary>
public static class WindowPlacement
{
    // So hoch ist die Titelleiste, und so viel von ihr muss zu sehen sein, um sie zu greifen.
    private const int TitleHeight = 48;
    private const int Grip = 120;

    /// <summary>
    /// Was beim Schließen in die Einstellungen kommt: das normale Fenster, auch wenn es gerade maximiert ist. Bildschirmfüllend
    /// zählt nichts davon, minimiert bleibt „maximiert“, wie es war.
    /// </summary>
    /// <param name="normal">Das normale Fenster; <c>null</c>, wenn es sich nicht feststellen lässt.</param>
    public static void Remember(AppSettings settings, WindowBounds? normal, WindowShape shape)
    {
        if (shape == WindowShape.FullScreen)
        {
            return;
        }

        if (normal is { IsUsable: true })
        {
            (settings.WindowX, settings.WindowY) = (normal.X, normal.Y);
            (settings.WindowWidth, settings.WindowHeight) = (normal.Width, normal.Height);
        }

        if (shape != WindowShape.Minimized)
        {
            settings.WindowMaximized = shape == WindowShape.Maximized;
        }
    }

    // So viel eines Bildschirms nimmt ein maximiertes Fenster mindestens ein, in beiden Richtungen. Leisten, Docks und Lücken
    // nehmen den Rest; ein gekacheltes Fenster hat eine Hälfte oder zwei Drittel.
    private const double MostOfAScreen = 0.8;

    /// <summary>
    /// Ob ein Fenster, das maximiert werden sollte, es auch wurde. Verlangen kann das jeder; tun muss es der Fenstermanager,
    /// und mancher tut es nicht (sway meldet es sogar). Es zählt nur, was seine Größe änderte und danach fast einen
    /// Bildschirm einnimmt – verschoben oder gekachelt ist nicht maximiert. Nicht verlangt wird, dass es die Arbeitsfläche
    /// füllt: Die nennt X11 für alle Bildschirme zusammen, mit einer Leiste stimmt sie für keinen, und ein maximiertes
    /// Fenster würde zurückgenommen.
    /// </summary>
    /// <param name="before">Platz und Größe, als es verlangt wurde.</param>
    /// <param name="now">Platz und Größe danach.</param>
    /// <param name="screens">Die Bildschirme, jeder ganz.</param>
    public static bool WasMaximized(WindowBounds before, WindowBounds now, IReadOnlyList<WindowBounds> screens)
        => (now.Width, now.Height) != (before.Width, before.Height) && FillsMost(now, screens);

    /// <summary>
    /// Ob ein Fenster fast einen Bildschirm einnimmt. Ohne das gilt es nie als maximiert, auch wenn der Fenstermanager es von
    /// sich aus meldet: sway tut das unter X11 bei jedem gekachelten Fenster.
    /// </summary>
    public static bool FillsMost(WindowBounds window, IReadOnlyList<WindowBounds> screens)
        => screens.Any(screen => Shared(window.X, window.Width, screen.X, screen.Width) >= MostOfAScreen * screen.Width
            && Shared(window.Y, window.Height, screen.Y, screen.Height) >= MostOfAScreen * screen.Height);

    // Wie viel zwei Strecken gemeinsam haben.
    private static int Shared(int start, int length, int otherStart, int otherLength)
        => Math.Min(start + length, otherStart + otherLength) - Math.Max(start, otherStart);

    /// <summary>So groß ist das eigene Fenster eines Terminals, wenn seine Sitzung noch keines hatte, in Pixeln.</summary>
    public static WindowBounds TerminalWindowSize { get; } = new(0, 0, 980, 620);

    /// <summary>
    /// Wo das eigene Fenster eines Reiters steht, der aus der Leiste gezogen und bei <paramref name="x"/>/<paramref name="y"/>
    /// (Pixel des Bildschirms) losgelassen wurde: so, dass der Zeiger in seiner Titelzeile nahe der linken Ecke liegt – so groß wie
    /// das Fenster dieser Sitzung zuletzt war.
    /// </summary>
    /// <param name="last">Wo ihr Fenster zuletzt stand; <c>null</c>, wenn sie noch keines hatte.</param>
    public static WindowBounds AtPointer(int x, int y, WindowBounds? last)
    {
        var size = last ?? TerminalWindowSize;
        return new WindowBounds(x - 120, y - 20, size.Width, size.Height);
    }

    /// <param name="window">Der gemerkte Platz.</param>
    /// <param name="work">Die Arbeitsfläche des nächstgelegenen Bildschirms, ohne Taskleiste.</param>
    public static WindowBounds Fit(WindowBounds window, WindowBounds work)
    {
        var visible = Math.Min(window.X + window.Width, work.X + work.Width) - Math.Max(window.X, work.X);
        if (visible >= Grip && window.Y >= work.Y && window.Y <= work.Y + work.Height - TitleHeight)
        {
            return window;
        }

        var width = Math.Min(window.Width, work.Width);
        var height = Math.Min(window.Height, work.Height);
        return new WindowBounds(
            Math.Clamp(window.X, work.X, work.X + work.Width - width),
            Math.Clamp(window.Y, work.Y, work.Y + work.Height - height),
            width,
            height);
    }
}

/// <summary>Wie ein Fenster gerade dasteht.</summary>
public enum WindowShape
{
    Normal,
    Maximized,
    Minimized,
    FullScreen,
}
