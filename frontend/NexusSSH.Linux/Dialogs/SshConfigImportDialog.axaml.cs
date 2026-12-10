using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Dialogs;

/// <summary>Wählt die Server aus <c>~/.ssh/config</c>, die Profile werden; <c>true</c> heißt übernehmen.</summary>
public sealed partial class SshConfigImportDialog : AppDialog
{
    public SshConfigImportDialog(SshConfigImportViewModel import)
    {
        InitializeComponent();
        DataContext = import;
        Title = import.Title;

        // Der Satz nennt den Pfad der Datei; er steht als Text da, nie als Titel.
        Intro.Text = Format.VisibleText(import.Intro);
        AutomationProperties.SetName(LinkedBox, L.Get("ImportLinked"));
        AutomationProperties.SetHelpText(LinkedBox, L.Get("ImportLinkedHint"));
        ImportButton.Click += (_, _) => Finish(true);
        CancelButton.Click += (_, _) => Finish(false);
    }

    // Der erste Server der Liste: Dort liest eine Sprachausgabe, worum es geht, und Enter übernimmt, was angekreuzt ist.
    protected override InputElement? First
        => Candidates.GetVisualDescendants().OfType<CheckBox>().FirstOrDefault() ?? (InputElement)CancelButton;
}
