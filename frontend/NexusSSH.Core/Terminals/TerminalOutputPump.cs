namespace NexusSSH.Core.Terminals;

/// <summary>
/// Bringt die Ausgabe der Sitzungen geordnet zum Terminal und bremst, wenn es nicht nachkommt
/// (<c>docs/architecture.md</c>, „Flusskontrolle“).
/// <para>
/// Ein Server kann viel schneller schreiben, als ein Terminal zeichnet (<c>cat</c> einer großen Datei). Ohne
/// Bremse wüchse die Warteschlange des UI-Threads ohne Grenze. Deshalb:
/// </para>
/// <list type="bullet">
/// <item>Blöcke, die zwischen zwei Durchläufen des UI-Threads eintreffen, werden je Sitzung zu einer Nachricht
/// zusammengefasst.</item>
/// <item>Das Terminal bestätigt, was es gezeichnet hat. Steht zu viel aus (<see cref="HighWater"/>), wird die
/// Sitzung angehalten – der Kern holt dann nichts mehr vom Server ab – und unter <see cref="LowWater"/>
/// fortgesetzt.</item>
/// </list>
/// </summary>
public sealed class TerminalOutputPump
{
    /// <summary>Ab so vielen unbestätigten Bytes wird eine Sitzung angehalten.</summary>
    public const int HighWater = 1024 * 1024;

    /// <summary>Unter so vielen unbestätigten Bytes läuft sie weiter.</summary>
    public const int LowWater = 256 * 1024;

    /// <summary>Größer wird eine einzelne Nachricht an das Terminal nicht.</summary>
    public const int MaxChunk = 256 * 1024;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, MemoryStream> _waiting = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _unacknowledged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LinkedList<ReadOnlyMemory<byte>>> _sent = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sentAgain = new(StringComparer.Ordinal);
    private readonly HashSet<string> _paused = new(StringComparer.Ordinal);

    // Was die Seite noch von vor einem Umzug zu zeichnen hat: Kehrt die Sitzung auf sie zurück, bestätigt sie das zuerst, und
    // geht die Seite unter, kommt es vor allem anderen zurück.
    private readonly Dictionary<string, LinkedList<ReadOnlyMemory<byte>>> _before = new(StringComparer.Ordinal);
    private readonly Action<string, ReadOnlyMemory<byte>> _post;
    private readonly Action<Action> _schedule;
    private readonly Action<string, bool> _setPaused;
    private bool _scheduled;

    /// <param name="post">Schickt einen Block an das Terminal der Sitzung. Läuft auf dem UI-Thread.</param>
    /// <param name="schedule">Führt eine Aktion demnächst auf dem UI-Thread aus.</param>
    /// <param name="setPaused">Hält die Ausgabe einer Sitzung an oder lässt sie weiterlaufen.</param>
    public TerminalOutputPump(Action<string, ReadOnlyMemory<byte>> post, Action<Action> schedule, Action<string, bool> setPaused)
    {
        _post = post;
        _schedule = schedule;
        _setPaused = setPaused;
    }

    /// <summary>Ausgabe einer Sitzung, von einem beliebigen Thread. Der Puffer wird kopiert.</summary>
    public void Add(string id, ReadOnlySpan<byte> data)
    {
        bool schedule;
        lock (_gate)
        {
            if (!_waiting.TryGetValue(id, out var buffer))
            {
                _waiting[id] = buffer = new MemoryStream();
            }

            buffer.Write(data);
            schedule = !_scheduled;
            _scheduled = true;
        }

        if (schedule)
        {
            _schedule(Flush);
        }
    }

    /// <summary>Das Terminal hat so viele Bytes der Sitzung gezeichnet. UI-Thread.</summary>
    public void Acknowledge(string id, long count)
    {
        bool resume;
        lock (_gate)
        {
            count = Math.Max(count, 0);
            if (count > 0)
            {
                _sentAgain.Remove(id);
            }

            count = Forget(_before, id, count);
            var left = Math.Max(_unacknowledged.GetValueOrDefault(id) - count, 0);
            _unacknowledged[id] = left;
            Forget(_sent, id, count);
            resume = left < LowWater && _paused.Remove(id);
        }

        if (resume)
        {
            _setPaused(id, false);
        }
    }

    /// <summary>
    /// So viele Bytes der Sitzung hat die Seite noch nicht bestätigt (wartend oder unterwegs). 0 heißt: Alles, was
    /// der Server geschickt hat, ist im Terminal angekommen – daran misst der Selbsttest das Tempo.
    /// </summary>
    public long Backlog(string id)
    {
        lock (_gate)
        {
            return (_waiting.TryGetValue(id, out var buffer) ? buffer.Length : 0) + _unacknowledged.GetValueOrDefault(id);
        }
    }

    /// <summary>Die Sitzung ist zu; was noch für sie wartet, entfällt.</summary>
    public void Remove(string id)
    {
        lock (_gate)
        {
            _waiting.Remove(id);
            _unacknowledged.Remove(id);
            _before.Remove(id);
            _sent.Remove(id);
            _sentAgain.Remove(id);
            _paused.Remove(id);
        }
    }

    /// <summary>
    /// Das Terminal der Sitzung zieht in ein anderes Fenster um: Was noch für sie wartet, kommt zurück statt zu
    /// entfallen, und von hier aus gilt sie nicht mehr als angehalten. Was die Seite davon noch bestätigt, zählt nicht mehr,
    /// auch nicht für das, was danach an sie geht. Geht die Seite unter, bevor es bestätigt ist, kommt es mit
    /// <see cref="TakeBack"/> zurück.
    /// </summary>
    public byte[] Take(string id) => Take(id, sent: false);

    /// <summary>
    /// Die Seite ist fort (abgestürzt, oder sie hing und wurde beendet): Was sie nie bestätigte, kommt zurück – nie mehr, als
    /// unterwegs sein darf (<see cref="HighWater"/> und ein Durchlauf) –, danach, was noch wartete. Einmal: Geht auch die
    /// nächste unter, ohne etwas davon zu bestätigen, war es vielleicht gerade das.
    /// </summary>
    public byte[] TakeBack(string id) => Take(id, sent: true);

    private byte[] Take(string id, bool sent)
    {
        using var taken = new MemoryStream();
        bool resume;
        lock (_gate)
        {
            var again = _sentAgain.Remove(id);
            _before.Remove(id, out var blocks);
            blocks ??= [];
            if (_sent.Remove(id, out var since))
            {
                foreach (var block in since)
                {
                    blocks.AddLast(block);
                }
            }

            if (sent && !again && blocks.Count > 0)
            {
                _sentAgain.Add(id);
                foreach (var block in blocks)
                {
                    taken.Write(block.Span);
                }
            }

            if (_waiting.Remove(id, out var buffer))
            {
                buffer.WriteTo(taken);
            }

            if (!sent)
            {
                if (again && blocks.Count > 0)
                {
                    _sentAgain.Add(id);
                }

                if (taken.Length > 0)
                {
                    blocks.AddLast(taken.ToArray());
                }

                if (blocks.Count > 0)
                {
                    _before[id] = blocks;
                }
            }

            _unacknowledged.Remove(id);
            resume = _paused.Remove(id);
        }

        if (resume)
        {
            _setPaused(id, false);
        }

        return taken.ToArray();
    }

    /// <summary>
    /// Die Terminal-Seite wurde neu geladen: Ihre Bestätigungen für das, was unterwegs war, kommen nie – sonst
    /// bliebe eine angehaltene Sitzung für immer stehen.
    /// </summary>
    public void Reset()
    {
        List<string> resumed;
        lock (_gate)
        {
            _unacknowledged.Clear();
            _before.Clear();
            _sent.Clear();
            resumed = [.. _paused];
            _paused.Clear();
        }

        foreach (var id in resumed)
        {
            _setPaused(id, false);
        }
    }

    // Bestätigt wird der Reihe nach, meist eine Nachricht ganz. Zurück kommt, was davon übrig ist.
    private static long Forget(Dictionary<string, LinkedList<ReadOnlyMemory<byte>>> all, string id, long count)
    {
        if (!all.TryGetValue(id, out var blocks))
        {
            return count;
        }

        while (count > 0 && blocks.First is { } first)
        {
            var part = (int)Math.Min(count, first.Value.Length);
            count -= part;
            if (part < first.Value.Length)
            {
                first.Value = first.Value[part..];
            }
            else
            {
                blocks.RemoveFirst();
            }
        }

        return count;
    }

    // Läuft auf dem UI-Thread: alles, was sich angesammelt hat, je Sitzung in einem Stück weiterreichen.
    private void Flush()
    {
        List<(string Id, byte[] Data)> blocks;
        List<string> pause = [];
        lock (_gate)
        {
            _scheduled = false;
            blocks = [.. _waiting.Where(pair => pair.Value.Length > 0).Select(pair => (pair.Key, pair.Value.ToArray()))];
            _waiting.Clear();
            foreach (var (id, data) in blocks)
            {
                var total = _unacknowledged.GetValueOrDefault(id) + data.Length;
                _unacknowledged[id] = total;
                if (!_sent.TryGetValue(id, out var sent))
                {
                    _sent[id] = sent = [];
                }

                sent.AddLast(data);
                if (total > HighWater && _paused.Add(id))
                {
                    pause.Add(id);
                }
            }
        }

        foreach (var id in pause)
        {
            _setPaused(id, true);
        }

        foreach (var (id, data) in blocks)
        {
            for (var offset = 0; offset < data.Length; offset += MaxChunk)
            {
                _post(id, data.AsMemory(offset, Math.Min(MaxChunk, data.Length - offset)));
            }
        }
    }
}
