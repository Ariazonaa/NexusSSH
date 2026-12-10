using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Views;

/// <summary>Die Identitäten: anlegen, ändern, löschen. Gefragt wird beim Löschen nur, wenn Profile daran hängen.</summary>
public sealed partial class IdentitiesView : UserControl
{
    private readonly ShellViewModel _shell;
    private readonly DialogService _dialogs;

    internal IdentitiesView(ShellViewModel shell, DialogService dialogs)
    {
        InitializeComponent();
        (_shell, _dialogs) = (shell, dialogs);
        DataContext = shell;
        AddIdentityButton.Click += (_, _) => _ = AfterAsync(EditAsync(null));
        AddHandler(Button.ClickEvent, OnClicked);
        ManagePages.KeepFocus(this, IdentityList, () => FocusFirst());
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

    /// <summary>„Bearbeiten“ der ersten Identität, sonst „Identität hinzufügen“.</summary>
    internal bool FocusFirst()
        => ManagePages.FocusFirst(this, IdentityList.ContainerFromIndex(0)?.GetVisualDescendants().OfType<Button>().FirstOrDefault(), AddIdentityButton);

    private void OnClicked(object? sender, RoutedEventArgs e)
    {
        switch (e.Source)
        {
            case Button { Name: "IdentityEdit", Tag: Identity identity }:
                e.Handled = true;
                _ = AfterAsync(EditAsync(identity));
                break;

            case Button { Name: "IdentityDelete", Tag: Identity identity }:
                e.Handled = true;
                _ = AfterAsync(DeleteAsync(identity));
                break;
        }
    }

    internal async Task EditAsync(Identity? identity)
    {
        if (ManagePages.Owner(this) is { } window
            && await _dialogs.EditIdentityAsync(window, identity, async owner => await FilePicks.OpenAsync(owner, L.Get("ProfileKeyFile")) is [var file, ..] ? file : null) is { } edited)
        {
            _shell.SaveIdentity(edited);
        }
    }

    // Gefragt wird nur, wenn Profile daran hängen – sie behalten dann Benutzer und Schlüssel als eigene Angaben.
    private async Task DeleteAsync(Identity identity)
    {
        var used = _shell.ProfilesUsing(identity);
        if (used == 0
            || (ManagePages.Owner(this) is { } window
                && await _dialogs.ConfirmInAsync(window, L.Get("IdentityDeleteTitle", Format.Visible(identity.Name)), L.Get("IdentityDeleteText", used), L.Get("Delete"))))
        {
            _shell.DeleteIdentity(identity);
        }
    }
}
