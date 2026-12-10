using Avalonia.Automation;
using Avalonia.Input;
using NexusSSH.Core.Localization;

namespace NexusSSH.Linux.Dialogs;

/// <summary>Fragt nach einer Zeile Text; <c>null</c> heißt abgebrochen (Esc, geschlossen).</summary>
public sealed partial class TextDialog : AppDialog
{
    /// <param name="valid">Was sich übernehmen lässt; ohne Angabe jeder Text. Sonst geht der Knopf erst mit einem passenden.</param>
    public TextDialog(string title, string label, string text, string confirm, Func<string, bool>? valid = null)
    {
        InitializeComponent();
        Title = title;
        Label.Text = label;
        Field.Text = text;
        AutomationProperties.SetName(Field, label);
        ConfirmButton.Content = confirm;
        ConfirmButton.Click += (_, _) =>
        {
            if (valid?.Invoke(Field.Text ?? string.Empty) != false)
            {
                Finish(Field.Text ?? string.Empty);
            }
        };
        CancelButton.Content = L.Get("Cancel");
        CancelButton.Click += (_, _) => Finish(null);
        if (valid is not null)
        {
            ConfirmButton.IsEnabled = valid(text);
            Field.TextChanged += (_, _) => ConfirmButton.IsEnabled = valid(Field.Text ?? string.Empty);
        }
    }

    protected override InputElement First => Field;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Field.SelectAll();
    }
}
