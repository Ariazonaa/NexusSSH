using Avalonia.Input;
using NexusSSH.Core.Localization;

namespace NexusSSH.Linux.Dialogs;

/// <summary>Fragt, welche Schlagworte mehrere Server dazubekommen und welche sie verlieren; <c>null</c> heißt abgebrochen.</summary>
public sealed partial class TagsDialog : AppDialog
{
    public TagsDialog(int count)
    {
        InitializeComponent();
        Title = L.Get("BulkTagsTitle", count);
        AddBox.PlaceholderText = "web, nginx";
        ApplyButton.Click += (_, _) => Finish((AddBox.Text ?? string.Empty, RemoveBox.Text ?? string.Empty));
        CancelButton.Click += (_, _) => Finish(null);
    }

    protected override InputElement First => AddBox;
}
