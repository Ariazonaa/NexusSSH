namespace NexusSSH.Core.Terminals;

/// <summary>Wer in einem Fenster gerade die Tasten bekommt, bevor das Terminal sie will.</summary>
public enum FocusHolder
{
    /// <summary>Niemand, oder nur das Fenster selbst.</summary>
    Nobody,

    Terminal,

    /// <summary>Etwas, in das der Benutzer tippt: die Suchleiste, ein Name, eine Adresse.</summary>
    Field,

    /// <summary>Ein anderes Bedienelement: ein Reiter, ein Knopf, ein Menü.</summary>
    Control,
}

/// <summary>Warum das Terminal den Fokus bekommen soll.</summary>
public enum FocusRequest
{
    /// <summary>
    /// Es hat sich etwas geändert (Anordnung, aktiver Tab, Titel) – vielleicht, weil ein Server es wollte: ein Fenster von tmux,
    /// ein <c>exit</c>.
    /// </summary>
    Offered,

    /// <summary>Der Benutzer hat es verlangt: ein Klick auf einen Reiter, Esc in der Suche, Strg+F6.</summary>
    Asked,
}

/// <summary>
/// Wann das Terminal den Fokus innerhalb seines Fensters nehmen darf. Nie gelockert: Was ein Server auslösen kann, nimmt ihn
/// keinem Feld – was der Benutzer dort gerade tippt, landete sonst in der Shell.
/// </summary>
public static class FocusRules
{
    public static bool MayTake(FocusHolder holder, FocusRequest request)
        => request == FocusRequest.Asked || (request == FocusRequest.Offered && holder is FocusHolder.Nobody or FocusHolder.Terminal);

    /// <summary>Ob der Fokus, der gerade ankommt, beim Terminal bleiben darf.</summary>
    /// <param name="fromOpenPopup">Bisher hatte ihn etwas in einem Menü oder einer Liste, die noch offen ist.</param>
    /// <param name="asked">Die App gibt ihn dem Terminal, und das durfte sie (<see cref="MayTake"/>).</param>
    /// <param name="clicked">Der Benutzer hat gerade in das Terminal geklickt.</param>
    /// <param name="navigated">Er kam mit der Tastatur hierher.</param>
    public static bool MayReceive(bool fromOpenPopup, bool asked, bool clicked, bool navigated)
        => !fromOpenPopup || asked || clicked || navigated;

    /// <summary>
    /// Ob nach diesem Befehl das Terminal an der Reihe ist, gleich wo der Fokus war: Der Benutzer hat es geholt, geteilt oder
    /// gewechselt. Nach dem Schließen nicht – da bleibt der Fokus, wo er ist.
    /// </summary>
    public static bool LeadsIntoTerminal(string command) => command is
        "session.next" or "session.previous" or "session.newLocal" or "session.duplicate" or "session.reconnect" or "session.reconnectVerbose"
        or "terminal.splitRight" or "terminal.splitDown" or "terminal.unsplit" or "terminal.zoomPane" or "terminal.equalize"
        or "terminal.focusLeft" or "terminal.focusRight" or "terminal.focusUp" or "terminal.focusDown" or "tmux.newWindow";
}
