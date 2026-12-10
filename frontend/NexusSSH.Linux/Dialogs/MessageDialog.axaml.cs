using Avalonia.Automation;
using Avalonia.Input;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.Linux.Dialogs;

/// <summary>Eine Meldung oder eine Ja/Nein-Frage. Ohne Antwort (Esc, geschlossen) heißt sie „nein“.</summary>
public sealed partial class MessageDialog : AppDialog
{
    /// <param name="title">Steht im Dialog, nicht als Titel des Fensters: Darin kann der Name einer Datei vom Server vorkommen.</param>
    /// <param name="confirm">Der Knopf, der zustimmt; <c>null</c>: nur eine Meldung.</param>
    public MessageDialog(string title, string text, string? confirm)
    {
        InitializeComponent();
        Title = "NexusSSH";
        Heading.Text = PromptText.Line(title, 320);
        Heading.IsVisible = Heading.Text.Length > 0 && Heading.Text != Title;
        Message.Text = Format.VisibleText(text);
        ConfirmButton.Content = confirm;
        ConfirmButton.IsVisible = confirm is not null;
        ConfirmButton.Click += (_, _) => Finish(true);
        CancelButton.Content = confirm is null ? L.Get("Close") : L.Get("Cancel");
        CancelButton.Click += (_, _) => Finish(false);
        AutomationProperties.SetHelpText(CancelButton, Heading.IsVisible ? $"{Heading.Text}. {Message.Text}" : Message.Text);
    }

    protected override InputElement First => CancelButton;
}
