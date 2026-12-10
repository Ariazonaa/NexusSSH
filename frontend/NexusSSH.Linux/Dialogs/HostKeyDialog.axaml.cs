using Avalonia.Automation;
using Avalonia.Input;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.Linux.Dialogs;

/// <summary>Soll diesem Schlüssel vertraut werden? Ohne Antwort (Esc, geschlossen) nicht.</summary>
public sealed partial class HostKeyDialog : AppDialog
{
    public HostKeyDialog(ConnectionPrompt.HostKey prompt)
    {
        InitializeComponent();
        var alarming = HostKeyWording.IsAlarming(prompt);
        Title = HostKeyWording.Title(prompt);
        Heading.Text = Title;

        // „Mit diesem Server warst du noch nie verbunden“ stimmt nicht, wenn er unter einem anderen Schlüssel bekannt ist.
        Intro.Text = alarming && !prompt.Changed ? L.Get("HostKeyChangedIntro") : HostKeyWording.Intro(prompt);
        ServerText.Text = HostKeyWording.Server(prompt);
        KindText.Text = PromptText.Line(HostKeyWording.Kind(prompt));
        FingerprintText.Text = PromptText.Line(prompt.Fingerprint);
        Hint.Text = HostKeyWording.Hint(prompt);
        Hint.IsVisible = Hint.Text.Length > 0;
        AutomationProperties.SetName(KindText, $"{L.Get("HostKeyType")}: {KindText.Text}");
        AutomationProperties.SetName(FingerprintText, $"{L.Get("HostKeyFingerprint")}: {FingerprintText.Text}");
        AutomationProperties.SetName(ServerText, $"{L.Get("HostKeyServer")}: {ServerText.Text}");
        if (prompt is { Changed: true, PreviousFingerprint.Length: > 0 })
        {
            PreviousText.Text = PromptText.Line(prompt.PreviousFingerprint);
            AutomationProperties.SetName(PreviousText, $"{L.Get("HostKeyPrevious")}: {PreviousText.Text}");
            (PreviousLabel.IsVisible, PreviousText.IsVisible) = (true, true);
        }

        AlarmBox.IsVisible = alarming;
        AlarmText.Text = HostKeyWording.Alarm(prompt);
        UnderstoodBox.IsVisible = alarming;
        AcceptButton.IsEnabled = !alarming;
        // Bei einer Datei, die sich nicht lesen ließ, ist nichts „anders“: Dann sagt das Häkchen, was es dort heißt.
        UnderstoodText.Text = HostKeyWording.Understood(prompt);
        AutomationProperties.SetName(UnderstoodBox, UnderstoodText.Text);
        UnderstoodBox.IsCheckedChanged += (_, _) => AcceptButton.IsEnabled = UnderstoodBox.IsChecked == true;

        AcceptButton.Content = HostKeyWording.Accept(prompt);
        AcceptButton.Click += (_, _) => Finish(true);
        CancelButton.Click += (_, _) => Finish(false);

        // Der Fokus liegt auf „Abbrechen“; dort liest eine Sprachausgabe, worum es geht – die Warnung zuerst.
        AutomationProperties.SetHelpText(CancelButton, string.Join(' ', new[] { AlarmText.Text, Intro.Text, ServerText.Text }.Where(text => text is { Length: > 0 })));
    }

    protected override InputElement First => CancelButton;
}
