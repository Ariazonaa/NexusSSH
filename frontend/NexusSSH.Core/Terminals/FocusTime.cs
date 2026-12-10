namespace NexusSSH.Core.Terminals;

/// <summary>
/// Mit welcher Zeit des X-Servers ein Wechsel des Tastaturfokus verlangt wird. Der Server nimmt ihn nur an, wenn sie nicht
/// älter ist als der letzte Wechsel – so entscheidet sie, wer gewinnt, wenn zwei zugleich etwas wollen.
/// <para>
/// Wechselt der Benutzer das Programm, setzt der Fenstermanager den Fokus mit der Zeit seines Tastendrucks, und das dauert
/// einen Moment. Nähme unser Wechsel die Zeit von jetzt, wäre der des Fenstermanagers danach zu alt: Der Server verwürfe ihn,
/// und wir hätten den Fokus gestohlen. Deshalb nimmt er die älteste, die sicher noch gilt.
/// </para>
/// </summary>
public static class FocusTime
{
    /// <summary>So lange (in Millisekunden) darf ein Fenstermanager für einen Wechsel brauchen.</summary>
    public const uint Margin = 100;

    /// <param name="now">Die Zeit des Servers, frisch geholt.</param>
    /// <param name="seen">Wann der Fokus zuletzt woanders war, als hier gesehen; <c>null</c>, wenn nie.</param>
    /// <param name="asked">
    /// Der Benutzer hat gerade hineingeklickt: Der Fenstermanager hat den Fokus mit diesem Klick noch einmal gesetzt, ohne dass
    /// sich etwas änderte. Oder es ist ein zweiter Versuch, weil der erste zu alt war oder jemand ihn zurücknahm.
    /// </param>
    public static uint Of(uint now, uint? seen, bool asked)
    {
        var time = asked ? now : now - Margin;
        if (seen is { } last && IsBefore(time, last))
        {
            time = last;
        }

        // 0 hieße „jetzt, was auch geschah“.
        return time == 0 ? uint.MaxValue : time;
    }

    /// <summary>Die Uhr des Servers läuft nach gut 49 Tagen über.</summary>
    public static bool IsBefore(uint one, uint other) => unchecked((int)(one - other)) < 0;
}
