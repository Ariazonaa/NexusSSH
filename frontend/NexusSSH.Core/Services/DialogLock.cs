namespace NexusSSH.Core.Services;

/// <summary>
/// Hält fest, ob gerade ein Dialog offen ist oder auf die nächste Rückfrage einer laufenden Anmeldung gewartet wird
/// (<see cref="ConnectionPrompt.Settled"/>). Was sich den Fokus erst später nimmt (der Editor des Betrachters nach dem Laden),
/// fragt zuerst <see cref="IsLocked"/>: Zwischen zwei Rückfragen einer Anmeldung ist kein Dialog offen, und ein vorgetipptes
/// Passwort landete sonst dort.
/// </summary>
public sealed class DialogLock
{
    private int _count;

    /// <summary>Ob gerade ein Dialog offen ist oder eine Anmeldung noch Rückfragen stellen kann.</summary>
    public bool IsLocked => Volatile.Read(ref _count) > 0;

    /// <summary>Sperrt, bis der Rückgabewert freigegeben wird (einmalig).</summary>
    public IDisposable Hold()
    {
        Interlocked.Increment(ref _count);
        return new Release(this);
    }

    /// <summary>
    /// Sperrt, solange <paramref name="settled"/> noch nicht beendet ist (auch bei Abbruch oder Fehler wird wieder freigegeben).
    /// Ist <paramref name="settled"/> schon fertig, wird nichts gesperrt.
    /// </summary>
    public void HoldUntil(Task settled)
    {
        if (settled.IsCompleted)
        {
            return;
        }

        var hold = Hold();
        _ = ReleaseWhenDoneAsync(hold, settled);
    }

    private static async Task ReleaseWhenDoneAsync(IDisposable hold, Task settled)
    {
        try
        {
            await settled.ConfigureAwait(false);
        }
        catch
        {
            // Auch wenn die Aufgabe abgebrochen oder gescheitert endet, gilt die Anmeldung als abgeschlossen.
        }
        finally
        {
            hold.Dispose();
        }
    }

    private sealed class Release(DialogLock owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Interlocked.Decrement(ref owner._count);
            }
        }
    }
}
