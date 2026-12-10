using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Die gemerkten Abgleiche: erneut abgleichen (über eine stehende Verbindung zu seinem Server oder einen neuen Tab, wie immer mit der
/// Vorschau davor), umbenennen, löschen. Gemerkt wird ein Abgleich im Dateibrowser über „Ordner abgleichen“ – mit einem Namen.
/// </summary>
public sealed partial class SyncsView : UserControl
{
    private readonly ShellViewModel _shell;
    private readonly DialogService _dialogs;

    internal SyncsView(ShellViewModel shell, DialogService dialogs)
    {
        InitializeComponent();
        (_shell, _dialogs) = (shell, dialogs);
        DataContext = shell;
        AddHandler(Button.ClickEvent, OnClicked);
        ManagePages.KeepFocus(this, SyncList, () => FocusFirst());
    }

    // Nach dem Dialog steht der Fokus wieder auf der Seite – auch, wenn die Zeile fort ist, aus der er kam.
    private async Task AfterAsync(Task dialog)
    {
        try
        {
            await dialog;
        }
        finally
        {
            ManagePages.Refocus(this, FocusFirst);
        }
    }

    /// <summary>„Abgleichen“ des ersten; ohne gemerkte Abgleiche gibt es auf der Seite nichts zu bedienen.</summary>
    internal bool FocusFirst()
        => ManagePages.FocusFirst(this, SyncList.ContainerFromIndex(0)?.GetVisualDescendants().OfType<Button>().FirstOrDefault());

    private void OnClicked(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { Tag: SavedSync sync } button)
        {
            return;
        }

        e.Handled = true;
        switch (button.Name)
        {
            // Die Vorschau kommt wie beim ersten Mal; die Verbindung sucht oder öffnet die Shell.
            case "SyncRun":
                _ = _shell.RunSavedSyncAsync(sync);
                break;

            case "SyncRename":
                _ = AfterAsync(RenameAsync(sync));
                break;

            case "SyncDelete":
                _ = AfterAsync(DeleteAsync(sync));
                break;
        }
    }

    private async Task RenameAsync(SavedSync sync)
    {
        // Der eigene Name gilt als frei: Sonst ließe sich die Schreibweise nicht ändern.
        bool IsFree(string name) => SavedSync.IsValidName(name) && (!_shell.HasSavedSync(name) || string.Equals(name.Trim(), sync.Name, StringComparison.CurrentCultureIgnoreCase));
        if (ManagePages.Owner(this) is { } window
            && await _dialogs.AskTextAsync(window, L.Get("SyncRenameTitle"), L.Get("SyncNameLabel"), sync.Name, L.Get("Rename"), IsFree) is { } name)
        {
            _shell.RenameSync(sync, name);
        }
    }

    private async Task DeleteAsync(SavedSync sync)
    {
        if (ManagePages.Owner(this) is { } window
            && await _dialogs.ConfirmInAsync(window, L.Get("SyncDeleteTitle", Format.Visible(sync.Name)), L.Get("SyncDeleteText"), L.Get("Delete")))
        {
            _shell.DeleteSync(sync);
        }
    }
}
