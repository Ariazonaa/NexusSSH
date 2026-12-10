using NexusSSH.Core.Services;

namespace NexusSSH.Core.Terminals;

/// <summary>
/// Die Ausgabe einer Sitzung auf dem Weg zu ihrem Terminal – der eine Hörer, der bleibt, wenn das Terminal in ein
/// anderes Fenster umzieht. Solange kein Terminal angeschlossen ist, hebt er auf, was kommt; das neue Terminal
/// bekommt zuerst den Inhalt des alten (<see cref="CompleteMove"/>), dann das Aufgehobene, dann alles Weitere –
/// nichts doppelt, nichts verloren, gleich von welchem Thread die Ausgabe kommt.
/// </summary>
public sealed class TerminalFeed : IDisposable
{
    /// <summary>Mehr wird während eines Umzugs nicht aufgehoben; darüber zählt das Neueste.</summary>
    public const int MaxHeld = 16 * 1024 * 1024;

    /// <summary>
    /// Ab so viel Aufgehobenem hält ein echter Umzug (<see cref="BeginMove"/> mit <c>pauseWhenHeld</c>) die Sitzung an – lange
    /// bevor <see cref="MaxHeld"/> etwas wegwürfe.
    /// </summary>
    public const int PauseHeld = TerminalOutputPump.HighWater;

    private readonly Lock _gate = new();

    // Ordnet die Aufrufe von SetPaused am Terminal: Sie kommen vom Thread der Oberfläche und, beim Aufheben, von dem der Ausgabe.
    // Wer ihn hält, nimmt kurz _gate – nie umgekehrt.
    private readonly Lock _pauseGate = new();
    private readonly ITerminalSession _terminal;
    private MemoryStream _held = new();
    private Action<ReadOnlyMemory<byte>>? _sink;
    private TaskCompletionSource<byte[]>? _move;

    // Ob die Sitzung angehalten ist (unter _gate gelesen und gesetzt) und ob das Aufgehobene sie anhalten soll – nur, solange ein
    // echter Umzug läuft, nie bei verlorener Seite oder geschlossenem Fenster.
    private bool _paused;
    private bool _pauseWhenHeld;

    public TerminalFeed(ITerminalSession terminal)
    {
        _terminal = terminal;
        terminal.Output += OnOutput;
    }

    /// <summary>Ob gerade ein Terminal angeschlossen ist.</summary>
    public bool IsAttached
    {
        get
        {
            lock (_gate)
            {
                return _sink is not null;
            }
        }
    }

    /// <summary>
    /// Der Inhalt, den das vorige Terminal hinterlassen hat – fertig, sobald es ihn genannt hat. Ohne Umzug sofort
    /// und leer.
    /// </summary>
    public Task<byte[]> Moved
    {
        get
        {
            lock (_gate)
            {
                return _move?.Task ?? Task.FromResult<byte[]>([]);
            }
        }
    }

    /// <summary>
    /// Schließt ein Terminal an: <paramref name="first"/> (der Inhalt des vorigen), dann was unterdessen kam, dann
    /// alles Weitere gehen an <paramref name="sink"/>. Der Puffer gilt dort nur während des Aufrufs.
    /// </summary>
    public void Attach(Action<ReadOnlyMemory<byte>> sink, ReadOnlyMemory<byte> first = default)
    {
        bool resume;
        lock (_gate)
        {
            if (!first.IsEmpty)
            {
                sink(first);
            }

            if (_held.Length > 0)
            {
                sink(_held.ToArray());
            }

            _held = new MemoryStream();
            _sink = sink;
            _move = null;
            _pauseWhenHeld = false;
            resume = _paused;
        }

        // Das vorige Terminal hielt die Sitzung an (oder der Umzug tat es), und bestätigen wird es nichts mehr: Hier wartet noch nichts.
        if (resume)
        {
            SetPaused(false);
        }
    }

    /// <summary>
    /// Hält die Sitzung an oder lässt sie weiterlaufen, weil ihr Terminal nicht nachkommt. Zieht sie angehalten um, bleibt sie
    /// es, bis das nächste Terminal angeschlossen ist.
    /// </summary>
    public void SetPaused(bool paused)
    {
        lock (_pauseGate)
        {
            lock (_gate)
            {
                _paused = paused;
            }

            _terminal.SetPaused(paused);
        }
    }

    /// <summary>
    /// Das Terminal zieht um: Ab jetzt wird aufgehoben, bis das neue angeschlossen ist. Das alte nennt seinen Inhalt
    /// danach mit <see cref="CompleteMove"/>. War keines angeschlossen, nennt auch niemand etwas, und es gibt nichts zu warten;
    /// was ein früheres schon hinterließ und noch niemand nahm, bleibt.
    /// <para>
    /// <paramref name="pauseWhenHeld"/>: ein echter Umzug, dessen Ziel eine Seite ist, die steht oder bald steht (ein Tab wechselt das
    /// Fenster). Dann hält die Sitzung ab <see cref="PauseHeld"/> Aufgehobenem an, bis ein Terminal angeschlossen ist – sonst
    /// verlöre sie über <see cref="MaxHeld"/> das Älteste. Bei verlorener Seite, geschlossenem Fenster oder noch nicht bereiter
    /// Seite bleibt es <c>false</c>: Dort läuft die Sitzung weiter, und das Aufgehobene ist begrenzt.
    /// </para>
    /// </summary>
    public void BeginMove(bool pauseWhenHeld = false)
    {
        lock (_gate)
        {
            if (_sink is null)
            {
                return;
            }

            _sink = null;
            _pauseWhenHeld = pauseWhenHeld;
            _move = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Der Inhalt des alten Terminals – leer, wenn es keinen nennen konnte. Ein zweiter Aufruf tut nichts.</summary>
    public void CompleteMove(byte[] content)
    {
        TaskCompletionSource<byte[]>? move;
        lock (_gate)
        {
            move = _move;
        }

        move?.TrySetResult(content);
    }

    /// <summary>
    /// Die Seite, auf die ein laufender Umzug wartet, ist abgestürzt: Aufgehoben wird weiter (bis <see cref="MaxHeld"/>),
    /// aber die Sitzung läuft ohne sie weiter und wird unterwegs nicht angehalten.
    /// </summary>
    public void StopPausing()
    {
        bool resume;
        lock (_gate)
        {
            if (_sink is not null)
            {
                return;
            }

            _pauseWhenHeld = false;
            resume = _paused;
        }

        if (resume)
        {
            SetPaused(false);
        }
    }

    public void Dispose()
    {
        _terminal.Output -= OnOutput;
        lock (_gate)
        {
            _pauseWhenHeld = false;
        }

        CompleteMove([]);
    }

    private void OnOutput(ReadOnlyMemory<byte> data)
    {
        bool pause;
        lock (_gate)
        {
            if (_sink is { } sink)
            {
                sink(data);
                return;
            }

            if (_held.Length + data.Length > MaxHeld)
            {
                _held = new MemoryStream();
            }

            if (data.Length <= MaxHeld)
            {
                _held.Write(data.Span);
            }

            pause = _pauseWhenHeld && !_paused && _held.Length >= PauseHeld;
        }

        if (pause)
        {
            PauseForHeld();
        }
    }

    // Hält die Sitzung an, weil ein Umzug zu viel aufhebt. Ein Terminal, das sich unterdessen angeschlossen hat, hat sie
    // schon weiterlaufen lassen (Attach); dann ist nichts mehr zu tun – Aufrufe am Terminal stehen in der Reihenfolge von _pauseGate.
    private void PauseForHeld()
    {
        lock (_pauseGate)
        {
            lock (_gate)
            {
                if (_sink is not null || _paused || !_pauseWhenHeld)
                {
                    return;
                }

                _paused = true;
            }

            _terminal.SetPaused(true);
        }
    }
}
