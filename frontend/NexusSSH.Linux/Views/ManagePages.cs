using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Was die Seiten der Verwaltung gemeinsam haben: Wer eine Zeile entfernt (vergessen, löschen) oder einen Knopf ausblendet, auf dem der
/// Fokus lag, gibt ihn an eine Stelle, die bleibt – sonst nähme ihn das Terminal bei der nächsten Anordnung.
/// </summary>
internal static class ManagePages
{
    /// <summary>Das Fenster, über dem ihre Dialoge aufgehen.</summary>
    public static Window? Owner(Control view) => TopLevel.GetTopLevel(view) as Window;

    /// <summary>Gibt den Fokus dem ersten, der ihn nehmen kann; sonst dem ersten Bedienelement der Seite.</summary>
    public static bool FocusFirst(Control page, params Control?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (candidate is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, Focusable: true } && candidate.Focus(NavigationMethod.Tab))
            {
                return true;
            }
        }

        return page.GetVisualDescendants().OfType<InputElement>()
            .FirstOrDefault(element => element is { Focusable: true, IsTabStop: true, IsEffectivelyVisible: true, IsEffectivelyEnabled: true }) is { } first
            && first.Focus(NavigationMethod.Tab);
    }

    /// <summary>So lange darf eine Zwischenablage brauchen, bevor aufgegeben wird.</summary>
    internal static readonly TimeSpan ClipboardPatience = TimeSpan.FromSeconds(3);

    /// <summary>Legt Text in die Zwischenablage; <c>false</c>, wenn es nicht ging (keine, oder sie antwortet nicht).</summary>
    public static Task<bool> CopyAsync(Control view, string text)
        => CopyAsync(TopLevel.GetTopLevel(view), text, ClipboardPatience);

    /// <summary>Legt Text über das Fenster mit Frist in die Zwischenablage; <c>false</c>, wenn es nicht ging.</summary>
    internal static Task<bool> CopyAsync(TopLevel? top, string text, TimeSpan patience)
        => top?.Clipboard is { } clipboard
            ? CopyWithPatienceAsync(data => clipboard.SetDataAsync(data), text, patience)
            : Task.FromResult(false);

    /// <summary>Legt Text über <paramref name="write"/> mit Frist ab; <c>false</c>, wenn sie abläuft.</summary>
    internal static async Task<bool> CopyWithPatienceAsync(Func<DataTransfer, Task> write, string text, TimeSpan patience)
    {
        var item = new DataTransferItem();
        item.SetText(text);
        var data = new DataTransfer();
        data.Add(item);
        try
        {
            await write(data).WaitAsync(patience);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Verschwindet eine Zeile oder ein Knopf mit dem Fokus, geht er an <paramref name="focus"/> – bei einer Zeile, sobald die neuen Zeilen
    /// stehen (eine Liste, die neu gelesen wird, räumt erst alle ab; wann der Fokus dabei verloren geht, sagt Avalonia nicht verlässlich –
    /// deshalb merkt sich die Seite, wo er zuletzt war). Findet die Seite nichts (eine leere Liste ohne Knopf darüber), steht er in der
    /// Seitenleiste der Startseite. Unter der Startseite ist das Terminal ausgeblendet; es nimmt ihn unterdessen nicht.
    /// </summary>
    public static void KeepFocus(Control page, ItemsControl list, Func<bool> focus)
    {
        WeakReference<Visual>? last = null;
        page.AddHandler(InputElement.GotFocusEvent, (_, e) => last = e.Source is Visual source ? new(source) : null, RoutingStrategies.Bubble, handledEventsToo: true);
        list.ContainerClearing += (_, _) => Dispatcher.UIThread.Post(
            () =>
            {
                if (page.IsEffectivelyVisible && last is { } weak && weak.TryGetTarget(out var before) && IsGone(before) && IsStranded(page))
                {
                    Rescue(page, focus);
                }
            },
            DispatcherPriority.Background);
        FocusRescue.Watch(page, () => Rescue(page, focus));
    }

    /// <summary>
    /// Nach einem Dialog der Seite (ändern, löschen, umbenennen): Der Fokus kommt auf die Seite zurück, wenn er nicht schon auf ihr steht –
    /// die Zeile, aus der der Dialog kam, kann fort sein, und das Fenster gab ihn nach dem Dialog den Reitern. Wer unterdessen in ein Feld
    /// anderswo getippt hat, bleibt dort.
    /// </summary>
    public static void Refocus(Control page, Func<bool> focus) => Dispatcher.UIThread.Post(
        () =>
        {
            var top = TopLevel.GetTopLevel(page);
            if (!page.IsEffectivelyVisible || (top is Window window && WindowLock.IsLocked(window)))
            {
                return;
            }

            var focused = top?.FocusManager?.GetFocusedElement() as Visual;
            if ((focused is not null && page.IsVisualAncestorOf(focused) && !IsGone(focused))
                || (focused?.FindAncestorOfType<TextBox>(includeSelf: true) is { } field && !page.IsVisualAncestorOf(field)))
            {
                return;
            }

            Rescue(page, focus);
        },
        DispatcherPriority.Background);

    private static void Rescue(Control page, Func<bool> focus)
    {
        if (!focus())
        {
            page.FindAncestorOfType<HomeView>()?.FocusNav();
        }
    }

    // Aus dem Baum genommen oder nicht zu sehen.
    private static bool IsGone(Visual visual) => TopLevel.GetTopLevel(visual) is null || !visual.IsEffectivelyVisible;

    // Der Fokus liegt nirgends – oder auf etwas, das es nicht mehr gibt.
    private static bool IsStranded(Control page)
        => TopLevel.GetTopLevel(page)?.FocusManager?.GetFocusedElement() is var focused && (PageFocus.IsNobody(focused) || (focused is Visual visual && IsGone(visual)));
}
