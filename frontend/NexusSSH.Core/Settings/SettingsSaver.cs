using NexusSSH.Core.Services;

namespace NexusSSH.Core.Settings;

/// <summary>
/// Speichert die Einstellungen, sobald sich etwas geändert hat und eine Sekunde ruht – nicht erst beim Schließen. Endet die App
/// anders (ein Absturz, die Sitzung des Desktops reißt ab, ohne dass ein Signal kommt), wäre sonst alles weg, was seit dem Start
/// geändert wurde: Platz des Fensters, offene Tabs, jede Einstellung (gesehen 2026-12-03 unter Debian beim Abmelden).
/// <para>
/// Nachgesehen wird jede Sekunde auf dem Thread der Oberfläche – dort ändern sich die Einstellungen –, als Text verglichen mit dem,
/// was zuletzt geschrieben wurde; eine eigene Meldung je Einstellung braucht es so nicht. Geschrieben wird nebenher, nie von zweien
/// zugleich, und nach <see cref="Finish"/> nicht mehr: Was beim Schließen geschrieben wird, überschreibt kein älterer Stand.
/// </para>
/// </summary>
/// <param name="log">Was sich nicht schreiben ließ. Beliebiger Thread.</param>
public sealed class SettingsSaver(SettingsStore store, AppSettings settings, Action<Exception> log, TimeProvider? time = null) : IDisposable
{
    /// <summary>So oft wird nachgesehen, und so lange muss eine Änderung ruhen: Geschrieben wird 1–2 s nach der letzten.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>Länger als diese Frist wird nach wiederholten Schreibfehlern nicht gewartet.</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _writer = new();
    private Action? _collect;
    private ITimer? _timer;

    // Was in der Datei steht (oder beim Start dort stand; leer, wenn sie fehlte); null, solange nicht nachgesehen wird. Gesetzt nur
    // vom Schreiben im Hintergrund nach Erfolg – gelesen erst, wenn es fertig ist.
    private string? _written;

    // Ob das letzte Schreiben scheiterte: Ins Protokoll kommt nur das erste einer Reihe, und der Abstand verdoppelt sich bis MaxBackoff.
    private bool _failing;
    private long _failedAt;
    private TimeSpan _retryDelay;

    // Was sich geändert hat und seit wann – geschrieben wird es, wenn es so lange geblieben ist.
    private string? _pending;
    private long _pendingSince;
    private Task _writing = Task.CompletedTask;
    private bool _finished;

    /// <summary>
    /// Von jetzt an wird nachgesehen. Erst, wenn die Tabs vom letzten Mal wieder offen sind: Vorher hieße „offen“ keiner. Verglichen
    /// wird mit dem, was in der Datei steht – nicht mit dem Stand jetzt: Was sich schon vor dem Start änderte (die Version, die Zeit des
    /// Blicks nach Neuem, was beim Laden zurechtgerückt wurde), wird so auch geschrieben.
    /// </summary>
    /// <param name="collect">Schreibt vor jedem Blick hinein, was nur die Oberfläche weiß (offene Tabs, Platz des Fensters).</param>
    public void Start(IUiDispatcher dispatcher, Action? collect = null)
    {
        _collect = collect;
        _written = store.ReadText() ?? string.Empty;
        _timer = _time.CreateTimer(_ => dispatcher.Post(() => _ = Look()), null, Interval, Interval);
    }

    /// <summary>Ein Blick, auf dem Thread der Oberfläche. Gibt das Schreiben zurück, das er anstieß (die Tests warten darauf).</summary>
    public Task Look()
    {
        // Läuft das letzte Schreiben noch (ein Datenordner im Netz), schaut der nächste Blick wieder.
        if (_finished || _written is null || !_writing.IsCompleted)
        {
            return Task.CompletedTask;
        }

        string now;
        try
        {
            now = Snapshot();
        }
        catch (Exception e)
        {
            // Bewusst jede Ausnahme: Das Nachsehen ist Beiwerk und darf die Oberfläche nicht stören; das Schließen schreibt trotzdem.
            log(e);
            return Task.CompletedTask;
        }

        if (now == _written)
        {
            _pending = null;
            return Task.CompletedTask;
        }

        if (now != _pending)
        {
            (_pending, _pendingSince) = (now, _time.GetTimestamp());
            return Task.CompletedTask;
        }

        if (_time.GetElapsedTime(_pendingSince) < Interval)
        {
            return Task.CompletedTask;
        }

        if (_retryDelay > TimeSpan.Zero && _time.GetElapsedTime(_failedAt) < _retryDelay)
        {
            return Task.CompletedTask;
        }

        // Bleibt anstehend, bis es geschrieben ist: Scheitert es (ein Datenordner im Netz ist kurz fort), wächst die Pause bis
        // MaxBackoff; ins Protokoll kommt der Fehler nur einmal.
        return _writing = Task.Run(() => Write(now));
    }

    /// <summary>
    /// Das Ende: Es wird nicht mehr nachgesehen, und was jetzt dasteht, wird geschrieben – nach einem Schreiben, das noch läuft, nie
    /// gleichzeitig. Wirft, wenn es sich nicht schreiben lässt; <see cref="SettingsStore.NotPrivate"/> liest der Aufrufer.
    /// </summary>
    public void Finish()
    {
        _timer?.Dispose();
        lock (_writer)
        {
            _finished = true;
            store.Save(settings);
        }
    }

    public void Dispose() => _timer?.Dispose();

    private string Snapshot()
    {
        _collect?.Invoke();
        return SettingsStore.Serialize(settings);
    }

    private void Write(string text)
    {
        lock (_writer)
        {
            if (_finished)
            {
                return;
            }

            try
            {
                store.Save(text);
                (_written, _failing, _retryDelay) = (text, false, TimeSpan.Zero);
                if (store.NotPrivate is { } problem)
                {
                    log(problem);
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Bewusst jede Ausnahme: Hier im Hintergrund fängt sie sonst niemand, und sie ginge ungesehen verloren.
                if (!_failing)
                {
                    log(e);
                }

                _failing = true;
                _failedAt = _time.GetTimestamp();
                _retryDelay = _retryDelay == TimeSpan.Zero
                    ? Interval
                    : TimeSpan.FromTicks(Math.Min(_retryDelay.Ticks * 2, MaxBackoff.Ticks));
            }
        }
    }
}
