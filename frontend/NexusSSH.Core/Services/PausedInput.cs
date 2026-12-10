namespace NexusSSH.Core.Services;

/// <summary>
/// Was eine Rückfrage unter Windows annimmt, die von selbst aufging: die Zeitregel von <see cref="InputPause"/>, dazu zweierlei, was
/// dort anders läuft als unter Linux. Ein Knopf löst bei der Leertaste erst beim Loslassen aus – eine Taste, die vor der Frage gedrückt
/// wurde, darf sie nicht beantworten. Und ein Klick ist erst mit dem Loslassen einer; ob er gilt, entschied sich beim Drücken.
/// Die Oberfläche fragt bei jeder Taste und jedem Drücken; Tasten sind Zahlen (unter Windows die virtuelle Taste).
/// </summary>
public sealed class PausedInput(TimeProvider time)
{
    private readonly InputPause _pause = new(time);
    private readonly HashSet<int> _down = [];

    /// <summary>Das letzte Drücken einer Maus oder eines Stifts galt nicht: Der Klick, den es auslöst, auch nicht.</summary>
    public bool RefusesClick { get; private set; }

    /// <summary>Die Frage hat den Fokus bekommen; erst ab jetzt zählt die Ruhe.</summary>
    public void Focused() => _pause.Restart();

    /// <param name="key">Die Taste.</param>
    /// <param name="age">Wie lange es her ist, dass sie gedrückt wurde (<see cref="InputPause.Swallows"/>).</param>
    public bool SwallowsKeyDown(int key, TimeSpan age = default)
    {
        if (_pause.Swallows(key, age))
        {
            return true;
        }

        _down.Add(key);
        RefusesClick = false;
        return false;
    }

    /// <summary>Nur das Loslassen einer Taste, deren Drücken die Frage bekam, gilt ihr.</summary>
    public bool SwallowsKeyUp(int key) => !_down.Remove(key);

    public bool SwallowsPress() => RefusesClick = _pause.Swallows();

    /// <summary>
    /// Losgelassen: Der Klick dieses Drückens ist vorbei (die Oberfläche meldet das Loslassen erst nach dem Klick des Knopfs). Ein
    /// späterer Klick ohne Drücken – ein Invoke eines Screenreaders – wird nicht mehr abgelehnt.
    /// </summary>
    public void Released() => RefusesClick = false;
}
