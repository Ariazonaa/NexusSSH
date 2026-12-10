using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.App.Dialogs;

public sealed partial class HostKeyDialog : ContentDialog
{
    public HostKeyDialog(ConnectionPrompt.HostKey prompt)
    {
        InitializeComponent();

        // Eine abgeleitete ContentDialog-Klasse findet den Standardstil nicht von selbst.
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];

        // Bei einem Zertifikat (FTPS) gehört der Port immer dazu: 22 wäre dort nicht der übliche.
        ServerText.Text = prompt.Port == 22 && !HostKeyWording.IsCertificate(prompt) ? prompt.Host : $"{prompt.Host}:{prompt.Port}";
        AlgorithmText.Text = HostKeyWording.Kind(prompt);
        FingerprintText.Text = prompt.Fingerprint;
        Title = HostKeyWording.Title(prompt);

        // „Mit diesem Server warst du noch nie verbunden“ stimmt nicht, wenn er unter einem anderen Schlüssel bekannt ist.
        var alarming = HostKeyWording.IsAlarming(prompt);
        Intro.Text = alarming && !prompt.Changed ? L.Get("HostKeyChangedIntro") : HostKeyWording.Intro(prompt);
        Hint.Text = HostKeyWording.Hint(prompt);
        PrimaryButtonText = HostKeyWording.Accept(prompt);

        // Geändert oder unter einer anderen Art bekannt: Die Warnung steht über allem, und zustimmen geht erst nach dem
        // Häkchen – nie mit einem Klick und nie mit Enter (die Vorgabe ist „Abbrechen“).
        if (alarming)
        {
            ChangedWarning.Title = L.Get("HostKeyChangedWarningTitle");
            ChangedWarning.Message = HostKeyWording.Alarm(prompt);
            ChangedWarning.Visibility = Visibility.Visible;
            UnderstoodText.Text = HostKeyWording.Understood(prompt);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(UnderstoodBox, UnderstoodText.Text);
            UnderstoodBox.Visibility = Visibility.Visible;
            IsPrimaryButtonEnabled = false;
            UnderstoodBox.Checked += (_, _) => IsPrimaryButtonEnabled = true;
            UnderstoodBox.Unchecked += (_, _) => IsPrimaryButtonEnabled = false;
        }

        // Der Fokus liegt beim Öffnen auf „Abbrechen“, nie auf dem Häkchen: Wer gerade im Terminal tippt, als die Frage aufgeht
        // (ein Neuverbinden von selbst), setzte es sonst mit einem Leerzeichen, und Tab und Enter stimmten zu. ContentDialog gibt
        // den ersten Fokus selbst dem ersten fokussierbaren Element des Inhalts – wann, hängt an der Reihenfolge in WinUI (im Gast
        // mal vor, mal nach Opened; jede Umleitung danach lief mit ihm um die Wette und verlor). Darum ist das Häkchen kein Ziel für
        // Tab, bis der Benutzer selbst etwas tut: Dann geht der erste Fokus an den Vorgabeknopf („Abbrechen“). Die erste Taste
        // (PreviewKeyDown kommt vor dem Weiterschalten mit Tab) oder ein Klick machen es zu einem gewöhnlichen Element; mit der
        // Maus und über die Sprachausgabe (Umschalten) ist es ohnehin erreichbar.
        UnderstoodBox.IsTabStop = false;
        PreviewKeyDown += (_, _) => UnderstoodBox.IsTabStop = true;
        AddHandler(PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => UnderstoodBox.IsTabStop = true), handledEventsToo: true);

        // Bei langem Inhalt (die Warnung „nicht prüfbar“) bekam mitunter gar nichts im Dialog den Fokus (im Gast gemessen): Dann
        // schlösse auch Enter nicht. Ist nach dem Öffnen nichts fokussiert, bekommt ihn „Abbrechen“ – es läuft mit nichts um die
        // Wette, denn das Häkchen ist bis dahin kein Ziel.
        Opened += (_, _) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is not Control)
            {
                CancelButton()?.Focus(FocusState.Programmatic);
            }
        });

        if (prompt is { Changed: true, PreviousFingerprint: { Length: > 0 } previous })
        {
            PreviousText.Text = previous;
            PreviousLabel.Visibility = PreviousText.Visibility = Visibility.Visible;
        }
    }

    // „Abbrechen“ im offenen Popup dieses Dialogs (Name aus dem Stil von ContentDialog); GetTemplateChild findet die Knöpfe nicht.
    private Button? CancelButton()
    {
        if (XamlRoot is null)
        {
            return null;
        }

        foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot))
        {
            if (Find(popup.Child) is { } found)
            {
                return found;
            }
        }

        return null;

        static Button? Find(DependencyObject? element)
        {
            if (element is Button { Name: "CloseButton" } button)
            {
                return button;
            }

            var count = element is null ? 0 : Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(element);
            for (var i = 0; i < count; i++)
            {
                if (Find(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(element, i)) is { } found)
                {
                    return found;
                }
            }

            return null;
        }
    }
}
