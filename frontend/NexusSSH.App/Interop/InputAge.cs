using System.Runtime.InteropServices;

namespace NexusSSH.App.Interop;

/// <summary>
/// Wie lange es her ist, dass die Eingabe geschah, die gerade verarbeitet wird: Windows stempelt jede Nachricht beim Entstehen
/// (<c>GetMessageTime</c>, Millisekunden seit dem Start wie <see cref="Environment.TickCount"/>). Hängt die Oberfläche, stauen sich
/// Tasten und kommen später auf einen Schlag – ihr Stempel sagt, dass dazwischen keine Ruhe war (Pause einer Rückfrage,
/// <see cref="Core.Services.InputPause"/>).
/// </summary>
internal static partial class InputAge
{
    // Was älter scheint, ist kein Stau, sondern ein Stempel, der nicht zu dieser Eingabe gehört: dann wie bisher ab dem Verarbeiten.
    private const int Plausible = 10_000;

    public static TimeSpan OfCurrentMessage()
    {
        var age = unchecked(Environment.TickCount - GetMessageTime());
        return age is >= 0 and <= Plausible ? TimeSpan.FromMilliseconds(age) : TimeSpan.Zero;
    }

    [LibraryImport("user32.dll")]
    private static partial int GetMessageTime();
}
