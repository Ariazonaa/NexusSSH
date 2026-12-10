using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;

namespace NexusSSH.Core.ViewModels;

/// <summary>Was mit einem eigenen Fenster geschieht, das der Benutzer schließen will.</summary>
public enum WindowClosing
{
    /// <summary>Es geht zu.</summary>
    Close,

    /// <summary>Es bleibt, bis das Terminal seiner Sitzung zurück ist; das beginnt jetzt.</summary>
    TakeBack,

    /// <summary>Es bleibt, bis das Terminal zurück ist; das läuft schon.</summary>
    Wait,
}

// Ein Tab in einem eigenen Fenster: Dort steht nur sein Terminal. Die Sitzung bleibt, wo sie ist – in der Liste der
// Sitzungen, mit ihrem Reiter im Hauptfenster; wählt man ihn dort, zeigen Dateibrowser und Server-Info sie wie
// jede andere, nur die Terminal-Fläche nennt statt des Terminals das Fenster. Die Fenster selbst baut die App.
public sealed partial class ShellViewModel
{
    /// <summary>
    /// Eine Sitzung ist in ein eigenes Fenster umgezogen oder daraus zurückgekehrt (<see cref="SessionViewModel.IsDetached"/>
    /// sagt, wohin). Die App öffnet oder schließt daraufhin das Fenster und zieht das Terminal um.
    /// </summary>
    public event Action<SessionViewModel>? DetachedChanged;

    /// <summary>Die Hörer der Ausgabe aller Sitzungen, gleich in welchem Fenster ihr Terminal steht.</summary>
    internal TerminalFeeds TerminalFeeds { get; }

    /// <summary>Ob diese Oberfläche Terminals in eigenen Fenstern zeigen kann; ohne löst sich keine Sitzung.</summary>
    public bool HasTerminalWindows { get; set; } = true;

    /// <summary>Ob der aktive Tab sein Terminal in einem eigenen Fenster hat – dann zeigt die Terminal-Fläche einen Hinweis.</summary>
    public bool ShowsDetachedNote => ActiveSession is { IsDetached: true } && ShowsTerminal;

    /// <summary>
    /// Ob sich die Sitzung in ein eigenes Fenster lösen lässt. Fenster von tmux und ihr Träger bleiben, wo sie sind:
    /// Ihre Anordnung gehört tmux.
    /// </summary>
    public bool CanDetach(SessionViewModel? session)
        => HasTerminalWindows && session is { IsVirtual: false, IsDetached: false } && Sessions.Contains(session) && !CarriesTmux(session);

    /// <summary>
    /// Löst die Sitzung in ein eigenes Fenster. Aus einer Teilung kommt sie dabei heraus – die übrigen bleiben geteilt.
    /// </summary>
    /// <param name="bounds">Wo das Fenster stehen soll; <c>null</c> lässt die App wählen.</param>
    public bool Detach(SessionViewModel session, WindowBounds? bounds = null)
    {
        if (!CanDetach(session))
        {
            return false;
        }

        RemoveFromSplit(session);
        session.DetachedBounds = bounds ?? session.DetachedBounds;
        session.IsDetached = true;
        UpdateLayout();
        DetachedChanged?.Invoke(session);
        return true;
    }

    /// <summary>
    /// Was geschieht, wenn der Benutzer das eigene Fenster der Sitzung schließt: Ihr Terminal kehrt erst zurück, dann geht das
    /// Fenster zu. Zieht es schon um (ein Doppelklick auf das ×), bleibt das Fenster, bis es fertig ist – sonst nähme es den
    /// Verlauf mit.
    /// </summary>
    public WindowClosing ClosingWindow(SessionViewModel session)
        => !Sessions.Contains(session) ? WindowClosing.Close : session.IsDetached ? WindowClosing.TakeBack : WindowClosing.Wait;

    /// <summary>Holt die Sitzung aus ihrem Fenster zurück ins Hauptfenster und macht ihren Tab aktiv.</summary>
    public bool Reattach(SessionViewModel session)
    {
        if (!session.IsDetached || !Sessions.Contains(session))
        {
            return false;
        }

        session.IsDetached = false;
        ActiveSession = session;
        UpdateLayout();
        DetachedChanged?.Invoke(session);
        return true;
    }

    /// <summary>
    /// Ob ein Kürzel auch im eigenen Fenster eines Terminals gilt: nur, was der Sitzung dieses Fensters oder ihrem Terminal gilt
    /// und dort sichtbar wird. Was eine Fläche des Hauptfensters braucht (Palette, Suche, Dateien, Seiten, ein Dialog über ihm),
    /// geschähe dort, wo der Benutzer gerade nicht ist. Den Wechsel der Bereiche (Strg+F6) führt das Fenster selbst.
    /// </summary>
    public static bool RunsInOwnWindow(string command) => OwnWindows.Contains(command);

    /// <summary>Die Befehle, die <see cref="RunsInOwnWindow"/> gelten lässt.</summary>
    public static IReadOnlyCollection<string> OwnWindowCommands => OwnWindows;

    /// <summary>
    /// Führt einen Befehl für die Sitzung eines eigenen Fensters aus: nur, was dort sichtbar wirkt
    /// (<see cref="RunsInOwnWindow"/>) und solange die Sitzung noch offen ist. Macht sie vorher zum aktiven Tab, weil die
    /// Befehle ihm gelten.
    /// </summary>
    public bool RunInOwnWindow(SessionViewModel session, string command)
    {
        if (!RunsInOwnWindow(command) || !Sessions.Contains(session))
        {
            return false;
        }

        ActiveSession = session;
        return RunCommand(command);
    }

    // Terminal: Inhalt, Schrift, Mitschnitt, Sprünge zwischen Befehlen – Dialoge dazu (Speichern) gehen über dem Fenster auf, das sie
    // braucht. Sitzung: zurückholen, trennen, neu verbinden, schließen, beobachten.
    private static readonly HashSet<string> OwnWindows = new(StringComparer.Ordinal)
    {
        "terminal.clear", "terminal.save", "terminal.log", "terminal.copyFormatted", "terminal.copyOneLine", "terminal.copyLastOutput",
        "terminal.previousCommand", "terminal.nextCommand", "terminal.zoomIn", "terminal.zoomOut", "terminal.zoomReset",
        "session.reattach", "session.reconnect", "session.reconnectVerbose", "session.disconnect", "session.close", "session.keep",
        "session.watchSilence", "session.unwatchSilence",
    };
}
