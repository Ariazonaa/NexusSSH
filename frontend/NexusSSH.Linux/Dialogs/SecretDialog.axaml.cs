using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.Linux.Dialogs;

/// <summary>Fragt nach Passwort, Passphrase oder den Antworten für den Server; ohne Antwort (Esc, geschlossen) nach nichts.</summary>
public sealed partial class SecretDialog : AppDialog
{
    private readonly List<TextBox> _inputs = [];

    /// <param name="notKept">Warum sich nichts speichern lässt; <c>null</c>, wenn es geht.</param>
    public SecretDialog(ConnectionPrompt.Secret prompt, string? notKept)
    {
        InitializeComponent();
        Title = SecretWording.Title(prompt);
        Heading.Text = Title;
        Intro.Text = SecretWording.Intro(prompt);
        ServerText.Text = SecretWording.FromServer(prompt);
        ServerBox.IsVisible = ServerText.Text.Length > 0;
        AutomationProperties.SetName(ServerText, $"{L.Get("PromptFromServer")} {ServerText.Text}");
        WrongBox.IsVisible = SecretWording.WasWrong(prompt);

        foreach (var field in prompt.Fields)
        {
            var label = SecretWording.Field(prompt, field);
            var input = field.Echo ? Plain() : new SecretBox();
            AutomationProperties.SetName(input, label);
            _inputs.Add(input);
            Fields.Children.Add(new StackPanel
            {
                Spacing = 4,
                Children = { new TextBlock { Text = label, TextWrapping = Avalonia.Media.TextWrapping.Wrap, ClipToBounds = true }, input },
            });
        }

        // Im ersten Feld liegt der Fokus; dort liest eine Sprachausgabe, für wen es ist – und zuerst, dass es vorhin falsch war.
        if (_inputs is [var first, ..])
        {
            AutomationProperties.SetHelpText(first, WrongBox.IsVisible ? $"{L.Get("SecretWrong")} {Intro.Text}" : Intro.Text);
        }

        SavePanel.IsVisible = prompt.CanSave;
        AutomationProperties.SetName(SaveBox, L.Get("SecretSave"));
        ShowNotKept(notKept);
        SubmitButton.Click += (_, _) => Finish(new SecretAnswer([.. _inputs.Select(input => input.Text ?? string.Empty)], SaveBox is { IsChecked: true, IsEnabled: true }));
        CancelButton.Click += (_, _) => Finish(null);
    }

    protected override InputElement? First => _inputs.Count > 0 ? _inputs[0] : SubmitButton;

    /// <summary>Der Schlüsselbund kann ausfallen und wiederkommen, solange der Dialog offen steht.</summary>
    internal void ShowNotKept(string? reason)
    {
        SaveBox.IsEnabled = reason is null;
        NotKeptText.Text = reason;
        NotKeptText.IsVisible = reason is not null;

        // Ein abgeschaltetes Kästchen hat nie den Fokus; den Grund liest eine Sprachausgabe am Knopf daneben.
        AutomationProperties.SetHelpText(SubmitButton, SavePanel.IsVisible ? reason : null);
    }

    protected override void Forget()
    {
        foreach (var input in _inputs)
        {
            input.Text = null;
        }
    }

    // Was zu sehen sein darf (ein Benutzername), ist trotzdem nichts für eine Eingabemethode, die mitlernt.
    private static TextBox Plain()
    {
        var input = new TextBox { MaxLength = 16 * 1024, IsUndoEnabled = false };
        TextInputOptions.SetIsSensitive(input, true);
        TextInputOptions.SetAutoCapitalization(input, false);
        return input;
    }
}
