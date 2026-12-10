using Avalonia;
using Avalonia.Controls;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Welche Fenster gerade hinter einem Dialog stehen, samt der Zeit zwischen zweien (<see cref="Hold"/>). Gemeldet wird es, bevor
/// der Dialog zu sehen ist, für jeden, gleich welcher Teil der App ihn zeigt: Wer Tasten an einen Server gibt, hört damit auf,
/// bevor jemand in den Dialog tippt.
/// </summary>
internal static class WindowLock
{
    private static readonly Dictionary<Window, int> Held = [];

    static WindowLock() => WindowBase.OwnerProperty.Changed.AddClassHandler<Window>((_, e) =>
    {
        foreach (var owner in (ReadOnlySpan<object?>)[e.OldValue, e.NewValue])
        {
            if (owner is Window window)
            {
                Changed?.Invoke(window);
            }
        }
    });

    /// <summary>An diesem Fenster ging ein Dialog auf oder zu, oder es ist jetzt gehalten oder nicht mehr.</summary>
    public static event Action<Window>? Changed;

    public static bool IsLocked(Window window) => window.OwnedWindows.Count > 0 || IsHeld(window);

    /// <summary>
    /// Ob das Fenster, in dem <paramref name="visual"/> steht, hinter einem Dialog steht. Für alles, was sich den Fokus später nimmt (nach dem
    /// Laden, im nächsten Durchgang): Unter einem Dialog landete, was für ihn getippt wird, sonst dort.
    /// </summary>
    public static bool IsLocked(Visual visual) => TopLevel.GetTopLevel(visual) is Window window && IsLocked(window);

    /// <summary>Gehalten, auch wenn gerade kein Dialog offen ist.</summary>
    public static bool IsHeld(Window window) => Held.ContainsKey(window);

    /// <summary>
    /// Hält die Sperre über eine Reihe von Dialogen: Auf den Host-Schlüssel folgt das Passwort, und was jemand dazwischen schon
    /// tippt, gilt ihm. Frei wird das Fenster, wenn alle losgelassen haben und kein Dialog mehr offen ist.
    /// </summary>
    public static IDisposable Hold(Window window)
    {
        Held[window] = Held.GetValueOrDefault(window) + 1;
        var holding = new Holding(window);
        if (Held[window] == 1)
        {
            try
            {
                Changed?.Invoke(window);
            }
            catch
            {
                // Sonst bliebe es gehalten, und niemand könnte es loslassen.
                holding.Dispose();
                throw;
            }
        }

        return holding;
    }

    private sealed class Holding(Window window) : IDisposable
    {
        private bool _let;

        public void Dispose()
        {
            if (_let)
            {
                return;
            }

            _let = true;
            if (--Held[window] == 0)
            {
                Held.Remove(window);
                Changed?.Invoke(window);
            }
        }
    }
}
