using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NexusSSH.App.Interop;
using NexusSSH.Core.Services;

namespace NexusSSH.App.Dialogs;

public sealed partial class DialogService
{
    /// <summary>
    /// Eine Rückfrage, die von selbst aufgeht (Host-Schlüssel, Passwort, „gibt es schon“, Abgleich, Ausschlüsse, ein Befehl eines
    /// KI-Programms): Wer gerade tippt, meint nicht sie. Ihre ersten Tasten und Klicks gelten erst nach einer kurzen Ruhe
    /// (<see cref="PausedInput"/>, gezählt, seit sie den Fokus hat) – sonst ginge, was einem Terminal zugedacht war, samt Enter an die
    /// Frage: ein sudo-Passwort an den Server, der fragt, oder „Übertragen“ ohne Blick auf die Ausschlüsse. Wie unter Linux
    /// (<c>AppDialog.Pause</c>).
    /// </summary>
    private static ContentDialog Paused(ContentDialog dialog)
    {
        var input = new PausedInput(TimeProvider.System);

        // Gezählt wird, seit die Frage da ist – nicht, seit sie gebaut wurde: Wartet sie hinter einer anderen, wäre die Ruhe sonst
        // beim Erscheinen längst um. Loaded kommt, bevor eine Taste oder ein Klick sie erreichen kann; dazu beim Öffnen und wenn sie den
        // Fokus wiederbekommt (das Fenster war hinten). Ist die Pause einmal vorbei, ändert das nichts mehr.
        dialog.Loaded += (_, _) => input.Focused();
        dialog.Opened += (_, _) => input.Focused();
        dialog.GotFocus += (_, _) => input.Focused();

        // Vor allem anderen im Dialog: Ein Textfeld bekommt so auch kein Zeichen, und ContentDialog keine Eingabetaste. Eine verworfene
        // tote Taste bliebe bei Windows anhängig und hinge sich ans erste Zeichen nach der Pause (DeadKey). Gezählt wird ab dem Drücken
        // (InputAge): Hing die Oberfläche, kämen gestaute Tasten sonst nach scheinbarer Ruhe.
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (input.SwallowsKeyDown((int)e.Key, InputAge.OfCurrentMessage()))
            {
                e.Handled = true;
                DeadKey.Forget();
            }
        };
        dialog.PreviewKeyUp += (_, e) => e.Handled |= input.SwallowsKeyUp((int)e.Key);

        // Zeiger kennen keinen Weg vor die Knöpfe: Gedrückt hat der Knopf schon, wenn es hier ankommt. Ohne die Maus gefangen löst er
        // beim Loslassen nichts aus – und die Knöpfe des Dialogs selbst lehnen den Klick ab, falls doch.
        dialog.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (input.SwallowsPress())
            {
                for (var element = e.OriginalSource as DependencyObject; element is not null && !ReferenceEquals(element, dialog); element = VisualTreeHelper.GetParent(element))
                {
                    if (element is ButtonBase button)
                    {
                        button.ReleasePointerCapture(e.Pointer);
                        break;
                    }
                }
            }
        }), handledEventsToo: true);
        dialog.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => input.Released()), handledEventsToo: true);
        dialog.PrimaryButtonClick += (_, e) => e.Cancel |= input.RefusesClick;
        dialog.SecondaryButtonClick += (_, e) => e.Cancel |= input.RefusesClick;
        dialog.CloseButtonClick += (_, e) => e.Cancel |= input.RefusesClick;
        return dialog;
    }
}
