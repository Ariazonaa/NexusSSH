namespace NexusSSH.Linux.Interop;

/// <summary>
/// Die Erlaubnis, den markierten Text (PRIMARY) zu lesen: Es gibt sie nur, weil der Benutzer gerade mit der mittleren Taste
/// geklickt hat, je Klick einmal und nur kurz danach. Die Seite könnte sonst jederzeit darum bitten. Von jedem Thread aus.
/// </summary>
internal sealed class MiddleClick(TimeProvider clock)
{
    /// <summary>So lange nach dem Klick gilt sie.</summary>
    internal static readonly TimeSpan Lasts = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private long? _at;

    /// <summary>Eine Maustaste wurde gedrückt; jede andere nimmt die Erlaubnis zurück.</summary>
    public void Press(bool middle)
    {
        lock (_gate)
        {
            _at = middle ? clock.GetTimestamp() : null;
        }
    }

    public void Forget() => Press(false);

    /// <summary>Verbraucht sie.</summary>
    public bool Take()
    {
        lock (_gate)
        {
            var taken = _at is { } at && clock.GetElapsedTime(at) < Lasts;
            _at = null;
            return taken;
        }
    }
}
