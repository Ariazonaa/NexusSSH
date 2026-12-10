namespace NexusSSH.Core.Services;

/// <summary>Wo der Tastaturfokus des Bildschirms gerade liegt, von einem bestimmten Fenster der App aus gesehen.</summary>
public enum FocusSpot
{
    /// <summary>Nirgends.</summary>
    Nowhere,

    /// <summary>In diesem Fenster.</summary>
    Here,

    /// <summary>In einem anderen Fenster der App.</summary>
    Ours,

    /// <summary>In einem anderen Programm.</summary>
    Foreign,
}

/// <summary>
/// Was mit dem Tastaturfokus geschieht, während eine Rückfrage offen ist, und wann eine überhaupt aufgehen darf. Nie gelockert:
/// Einem anderen Programm nimmt die App ihn nicht weg – auch nicht, um etwas zu fragen. Nur Regeln; nachsehen und ausführen tut
/// jemand anderes.
/// </summary>
public static class DialogFocus
{
    /// <summary>
    /// So lange nach dem Auf- oder Zugehen eines Dialogs darf ein Fokus, der nirgends liegt, geholt werden. Später hat ihn
    /// vielleicht der Benutzer selbst fortgegeben.
    /// </summary>
    public static readonly TimeSpan Settles = TimeSpan.FromSeconds(1);

    /// <summary>So lange hat der Fenstermanager, einen Dialog selbst nach vorn zu bringen.</summary>
    public static readonly TimeSpan Appears = TimeSpan.FromMilliseconds(400);

    /// <summary>So lange hat er, einen neuen Dialog überhaupt zu bemerken; danach wird der noch einmal gezeigt.</summary>
    public static readonly TimeSpan Noticed = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Ob die App vorn ist: Nur dann geht ein Dialog von selbst auf. Liegt der Fokus nirgends, entscheidet, welches Fenster der
    /// Fenstermanager für das aktive hält – unter sway ist der Fokus von X auch dann nirgends, wenn ein Programm ihn hat, das
    /// X nicht benutzt.
    /// </summary>
    /// <param name="spot">Wo der Fokus liegt.</param>
    /// <param name="managed">Ob es einen Fenstermanager gibt, der sagt, welches Fenster aktiv ist.</param>
    /// <param name="activeIsOurs">Ob er eines der App nennt.</param>
    public static bool IsInFront(FocusSpot spot, bool managed, bool activeIsOurs) => spot switch
    {
        FocusSpot.Here or FocusSpot.Ours => true,
        FocusSpot.Nowhere => !managed || activeIsOurs,
        _ => false,
    };

    /// <summary>Ob der Fokus in das Fenster gehört, in dem er sein soll, und die App ihn dorthin setzen darf.</summary>
    /// <param name="spot">Wo er liegt, von diesem Fenster aus gesehen.</param>
    /// <param name="isDialog">Es ist ein offener Dialog; sonst das Fenster, über dem eben noch einer stand.</param>
    /// <param name="hadIt">Beim letzten Nachsehen lag er in der App.</param>
    /// <param name="since">Wie lange der Dialog offen oder zu ist.</param>
    /// <param name="activeIsOurs">Ob der Fenstermanager ein Fenster der App für das aktive hält.</param>
    public static bool Fetches(FocusSpot spot, bool isDialog, bool hadIt, TimeSpan since, bool activeIsOurs) => spot switch
    {
        // Hinter einem Dialog nützt er niemandem: Das Fenster dort nimmt keine Taste an. Einem, der eben erst aufging, gibt ihn der
        // Fenstermanager noch selbst – greift man ihm vor (sway), hält er weiter das alte Fenster für das mit dem Fokus.
        FocusSpot.Ours => isDialog && since >= Appears,

        // Mit dem Dialog verschwand das Fenster, das ihn hatte, und der Fenstermanager gab ihn keinem anderen – oder er gab ihn dem
        // Fenster hinter einem Dialog, und das nimmt ihn nicht.
        FocusSpot.Nowhere => hadIt && (since >= Appears || !isDialog) && (since < Settles || (isDialog && activeIsOurs)),
        _ => false,
    };
}
