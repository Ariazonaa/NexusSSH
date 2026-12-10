using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Was den Fokus hat und unsichtbar oder gesperrt wird – ein Knopf, der sich mit seinem Klick selbst ausblendet oder deaktiviert
/// („Schließen“ einer Meldung, „Abbrechen“ in einer Zeile der Transfers oder einer lokalen Kopie), ein Feld, dessen Bereich beim Wechsel
/// der Sitzung verschwindet, ein Knopf, den ein Server ausblendet (der Transfer ist fertig) –, ließe ihn nirgends. Dann nähme ihn das
/// Terminal bei der nächsten Anordnung, und was der Benutzer weitertippt, ginge in eine Shell. Eine Ansicht meldet sich hier an und sagt,
/// wohin er dann gehört.
/// </summary>
internal static class FocusRescue
{
    // Je Ansicht ihre Rettung. Die greift auf die Ansicht zurück; in einer gewöhnlichen Liste hielte sie die Ansicht samt Fenster für
    // immer fest (in den Tests lebten so 81 Hauptfenster, 4 GB). Hier lebt der Eintrag nur so lange wie die Ansicht.
    private static readonly ConditionalWeakTable<Control, Watched> Scopes = [];

    static FocusRescue()
    {
        Visual.IsVisibleProperty.Changed.AddClassHandler<Control>(OnUnavailableChanged);
        InputElement.IsEnabledProperty.Changed.AddClassHandler<Control>(OnUnavailableChanged);
    }

    /// <param name="scope">Die Ansicht; was darin unsichtbar oder gesperrt wird, wird hier gesehen.</param>
    /// <param name="rescue">Gibt den Fokus an eine Stelle, die bleibt.</param>
    public static void Watch(Control scope, Action rescue)
    {
        var watched = new Watched(rescue);
        scope.AddHandler(InputElement.GotFocusEvent, (_, e) => watched.Last = new WeakReference<Visual>((Visual)e.Source!), RoutingStrategies.Bubble, handledEventsToo: true);
        Scopes.AddOrUpdate(scope, watched);
    }

    private static void OnUnavailableChanged(Control unavailable, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is not false)
        {
            return;
        }

        foreach (var (scope, watched) in Scopes.ToArray())
        {
            // Verschwindet oder sperrt die Ansicht selbst, gibt das Fenster den Fokus weiter (MainWindow.ShowTerminal).
            if (ReferenceEquals(unavailable, scope) || !scope.IsVisualAncestorOf(unavailable) || !scope.IsEffectivelyVisible || !scope.IsEffectivelyEnabled)
            {
                continue;
            }

            var focused = TopLevel.GetTopLevel(scope)?.FocusManager?.GetFocusedElement() as Visual;
            var hadIt = watched.Last is { } last && last.TryGetTarget(out var before) && (ReferenceEquals(before, unavailable) || unavailable.IsVisualAncestorOf(before));
            var within = focused is not null && (ReferenceEquals(focused, unavailable) || unavailable.IsVisualAncestorOf(focused));
            if (within || (hadIt && PageFocus.IsNobody(focused)))
            {
                watched.Rescue();
            }
        }
    }

    private sealed class Watched(Action rescue)
    {
        public Action Rescue { get; } = rescue;

        public WeakReference<Visual>? Last { get; set; }
    }
}
