using Avalonia.Controls;
using NexusSSH.Core.Settings;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Was die App tut, wenn die Shell um Aufmerksamkeit bittet – wie unter Windows (<c>Interop/Attention</c> dort): ein Hinweis des
/// Desktops und das Fenster hervorgehoben, nur wenn es nicht vorn ist; ein Ton aus dem Klangthema; die Glocke. Den Fokus nimmt sich die
/// App dafür nie: Hervorgehoben heißt „dringend“ für den Fenstermanager, bis das Fenster wieder vorn ist.
/// </summary>
internal sealed class DesktopAttention(IDesktopFront front, Window window, Func<string, string, Task> notify, Action<string> play)
{
    /// <summary>Etwas wurde im Hintergrund fertig (die Shell hat entschieden, dass es gemeldet wird).</summary>
    public void Notify(string title, string text)
    {
        if (front.IsInFront(window))
        {
            return;
        }

        front.Attention(window, true);
        _ = notify(title, text);
    }

    /// <summary>Ein Ton zu einem Ereignis; mit <paramref name="onlyInBackground"/> nur, wenn das Fenster nicht vorn ist.</summary>
    public void Sound(SoundEvent sound, bool onlyInBackground)
    {
        if (onlyInBackground && front.IsInFront(window))
        {
            return;
        }

        play(Sounds.IdOf(SoundEvents.ToneOf(sound)));
    }

    /// <summary>Die Glocke des Terminals: der Ton, und das Fenster hervorgehoben, wenn es nicht vorn ist.</summary>
    public void Bell(bool sound, bool flash)
    {
        if (sound)
        {
            play(Sounds.Bell);
        }

        if (flash && !front.IsInFront(window))
        {
            front.Attention(window, true);
        }
    }
}
