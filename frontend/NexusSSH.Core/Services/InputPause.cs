namespace NexusSSH.Core.Services;

/// <summary>
/// Wann ein Dialog, der von selbst aufging, die erste Taste annimmt. Wer gerade tippt, wenn eine Rückfrage erscheint, meint
/// nicht sie: Was er einem Terminal zugedacht hat, ginge sonst mit der Eingabetaste an den Server, der fragt, und ein Klick
/// träfe einen Knopf, den es eben noch nicht gab. Sie nimmt erst etwas an, wenn eine kurze Zeit nichts kam – dann alles.
/// </summary>
public sealed class InputPause(TimeProvider time)
{
    /// <summary>So lange muss Ruhe sein.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// Kommt so lange immer dieselbe Taste, klemmt sie: Sie soll den Dialog nicht unbedienbar machen. Wer verschiedene tippt, tippt,
    /// auch wenn es länger dauert – ihm genügt eine kurze Ruhe.
    /// </summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(5);

    private int? _key;
    private long _since;
    private long _last = time.GetTimestamp();
    private bool _over;

    /// <summary>
    /// Der Dialog bekommt die Tasten erst jetzt: Was bis hier getippt wurde, kam nirgends an, und Ruhe war das keine. Wer schon
    /// etwas hineingetippt hat, behält es.
    /// </summary>
    public void Restart()
    {
        if (!_over)
        {
            (_key, _last) = (null, time.GetTimestamp());
        }
    }

    /// <summary>Ob diese Taste, dieses Zeichen oder dieser Klick verfällt.</summary>
    /// <param name="key">Welche Taste es ist; ohne sie ein Zeichen oder ein Klick.</param>
    /// <param name="age">
    /// Wie lange es her ist, dass sie gedrückt wurde, wenn die Oberfläche das weiß (unter Windows die Zeit der Nachricht). Hing die
    /// Oberfläche, kommen gestaute Tasten auf einen Schlag – gemessen am Verarbeiten wäre davor Ruhe gewesen, und die Pause gäbe auf
    /// (im Windows-Gast: 1,5 s angehalten, danach landete alles im Passwortfeld). Gezählt wird deshalb ab dem Drücken.
    /// </param>
    public bool Swallows(int? key = null, TimeSpan age = default)
    {
        var happened = time.GetTimestamp() - (long)(Math.Max(0, age.TotalSeconds) * time.TimestampFrequency);
        _over |= time.GetElapsedTime(_last, happened) >= Quiet;

        // Was vor dem Öffnen gedrückt, aber erst danach verarbeitet wurde, schiebt die Ruhe nicht nach vorn.
        _last = Math.Max(_last, happened);
        if (key is not null)
        {
            if (key != _key)
            {
                (_key, _since) = (key, happened);
            }

            _over |= time.GetElapsedTime(_since, happened) >= Longest;
        }

        return !_over;
    }
}
