using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using NexusSSH.Core.Exchange;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Dialogs;

/// <summary>Welche Teile einer Export-Datei übernommen werden (<see cref="ImportChoice"/>); <c>null</c> heißt abgebrochen.</summary>
public sealed partial class ImportDataDialog : AppDialog
{
    public ImportDataDialog(ImportPlan plan)
    {
        InitializeComponent();
        Title = L.Get("DataImportTitle");
        var themes = plan.NewThemes + plan.ChangedThemes;
        Part(ProfilesBox, ProfilesText, L.Get("DataImportProfiles", plan.NewProfiles, plan.ChangedProfiles, plan.UnchangedProfiles), plan.NewProfiles + plan.ChangedProfiles > 0);
        Part(SnippetsBox, SnippetsText, L.Get("DataImportSnippets", plan.NewSnippets, plan.ChangedSnippets), plan.NewSnippets + plan.ChangedSnippets > 0);
        Part(
            SettingsBox,
            SettingsText,
            themes > 0 ? $"{L.Get("DataImportSettings")} – {L.Get("DataImportThemes", plan.NewThemes, plan.ChangedThemes)}" : L.Get("DataImportSettings"),
            plan.Settings is not null || themes > 0);
        foreach (var line in ShellViewModel.DescribeImport(plan))
        {
            var text = new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
            text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("TextFillColorSecondaryBrush"));
            Lines.Children.Add(text);
        }

        ImportButton.Click += (_, _) =>
        {
            if (Chosen() is { } choice)
            {
                Finish(choice);
            }
        };
        CancelButton.Click += (_, _) => Finish(null);
        Update();
    }

    // Der erste Teil, der sich ankreuzen lässt; Enter übernimmt, was angekreuzt ist.
    protected override InputElement First
        => new[] { ProfilesBox, SnippetsBox, SettingsBox }.FirstOrDefault(box => box.IsEnabled) ?? (InputElement)CancelButton;

    private void Part(CheckBox box, TextBlock text, string description, bool available)
    {
        text.Text = description;
        AutomationProperties.SetName(box, description);
        (box.IsChecked, box.IsEnabled) = (available, available);
        box.IsCheckedChanged += (_, _) => Update();
    }

    private ImportChoice? Chosen()
        => ProfilesBox.IsChecked == true || SnippetsBox.IsChecked == true || SettingsBox.IsChecked == true
            ? new ImportChoice(ProfilesBox.IsChecked == true, SnippetsBox.IsChecked == true, SettingsBox.IsChecked == true)
            : null;

    private void Update() => ImportButton.IsEnabled = Chosen() is not null;
}
