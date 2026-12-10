using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Tests;

/// <summary>Server anlegen und ändern, Import aus <c>~/.ssh/config</c>.</summary>
public sealed class ProfileDialogTests
{
    private static T Dialog<T>(WindowStage stage) where T : AppDialog
    {
        stage.Run();
        return Assert.IsType<T>(stage.Test.Dialogs.Current);
    }

    private static T In<T>(Window dialog, string name) where T : Control
        => dialog.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static void Press(WindowStage stage, Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
    }

    private static ProfileEditorDialog Edit(WindowStage stage, string name)
    {
        var tile = stage.Window.GetVisualDescendants().OfType<Button>().Single(button => button is { Name: "Tile", Tag: ServerProfile { Name: var shown } } && shown == name);
        tile.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = tile });
        stage.Run();
        var edit = stage.Menu!.Items.OfType<MenuItem>().Single(entry => AutomationProperties.GetName(entry) == L.Get("Edit"));
        edit.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        stage.Menu.Hide();
        return Dialog<ProfileEditorDialog>(stage);
    }

    [AvaloniaFact]
    public void A_new_server_is_made_in_the_editor_and_nothing_that_weakens_or_forwards_is_on_by_default()
    {
        using var stage = new WindowStage(tabs: 0);
        var before = stage.Shell.Profiles.Count;
        stage.Click(stage.Find<Button>("NewServerButton"));
        var dialog = Dialog<ProfileEditorDialog>(stage);

        Assert.Equal(L.Get("ProfileNewTitle"), dialog.Title);
        Assert.Same(In<TextBox>(dialog, "HostBox"), dialog.FocusManager!.GetFocusedElement());
        Assert.False(In<Button>(dialog, "SaveButton").IsEnabled);
        foreach (var box in (string[])["ForwardAgentBox", "ForwardX11Box", "MoshBox", "LegacyBox", "TelnetBox", "FtpBox", "LocalBox"])
        {
            Assert.False(In<CheckBox>(dialog, box).IsChecked, box);
        }

        // Seriell gibt es unter Linux nicht; ein Passwortfeld gibt es nie.
        Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == L.Get("ProfileSerial"));
        Assert.Empty(dialog.GetVisualDescendants().OfType<SecretBox>());

        In<TextBox>(dialog, "HostBox").Text = "new.example.org";
        In<TextBox>(dialog, "UserBox").Text = "bad user";
        stage.Run();
        Assert.False(In<Button>(dialog, "SaveButton").IsEnabled);
        In<TextBox>(dialog, "UserBox").Text = "deploy";
        stage.Run();
        Assert.True(In<Button>(dialog, "SaveButton").IsEnabled);

        Press(stage, In<Button>(dialog, "SaveButton"));
        Assert.Null(stage.Test.Dialogs.Current);
        Assert.Equal(before + 1, stage.Shell.Profiles.Count);
        var saved = stage.Shell.Profiles.Single(profile => profile.Host == "new.example.org");
        Assert.Equal(("deploy", 22, false, false), (saved.User, saved.Port, saved.ForwardAgent, saved.ForwardX11));
    }

    [AvaloniaFact]
    public void Cancel_saves_nothing_and_a_local_terminal_has_only_its_own_sections()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.RunCommand("server.add");
        var dialog = Dialog<ProfileEditorDialog>(stage);
        var sections = In<TabStrip>(dialog, "Sections");
        sections.SelectedIndex = 2;
        stage.Run();
        Assert.True(In<StackPanel>(dialog, "RoutePanel").IsVisible);

        In<CheckBox>(dialog, "LocalBox").IsChecked = true;
        stage.Run();
        Assert.Equal(0, sections.SelectedIndex);
        Assert.Equal(
            [L.Get("ProfileSectionServer"), L.Get("ProfileSectionNotes")],
            sections.GetVisualDescendants().OfType<TabStripItem>().Where(item => item.IsVisible).Select(item => (string)item.Content!));

        var before = stage.Shell.Profiles.Count;
        Press(stage, In<Button>(dialog, "CancelButton"));
        Assert.Equal(before, stage.Shell.Profiles.Count);
    }

    // Was der Editor nicht zeigt (Tunnel), bleibt; die Schlüsseldatei kommt aus der Wahl des Benutzers.
    [AvaloniaFact]
    public void Editing_keeps_what_the_editor_does_not_show_and_a_key_file_comes_from_the_picker()
    {
        using var stage = new WindowStage(tabs: 0);
        var dialog = Edit(stage, "database01");
        Assert.Equal(L.Get("ProfileEditTitle"), dialog.Title);
        Assert.Equal("10.0.1.20", In<TextBox>(dialog, "HostBox").Text);

        dialog.PickKey = () => Task.FromResult<string?>("/home/me/.ssh/id_ed25519");
        Press(stage, In<Button>(dialog, "KeyPathButton"));
        Assert.Equal("/home/me/.ssh/id_ed25519", In<TextBox>(dialog, "KeyPathBox").Text);

        // Ein Sprung-Server aus der Liste der anderen Server.
        var jump = In<ComboBox>(dialog, "JumpBox");
        jump.SelectedIndex = jump.ItemCount - 1;
        stage.Run();

        Press(stage, In<Button>(dialog, "SaveButton"));
        var saved = stage.Shell.Profiles.Single(profile => profile.Name == "database01");
        Assert.Equal("/home/me/.ssh/id_ed25519", saved.KeyPath);
        Assert.Equal(2, saved.Tunnels?.Count);
        Assert.NotNull(saved.JumpId);
        Assert.NotEqual(saved.Id, saved.JumpId);
    }

    // Aus dem Dialog des Systems kommt nur ein absoluter Pfad dieses Rechners ohne Steuerzeichen.
    [Fact]
    public void Only_a_plain_absolute_path_comes_from_the_picker()
    {
        var file = Path.Combine(Path.GetTempPath(), "id_ed25519");
        Assert.Equal(file, ProfileEditorDialog.LocalPath(file));
        Assert.Null(ProfileEditorDialog.LocalPath(Path.Combine("keys", "id_ed25519")));
        Assert.Null(ProfileEditorDialog.LocalPath(file + "\n" + file));
        Assert.Null(ProfileEditorDialog.LocalPath(file + "\u0007"));
        Assert.Null(ProfileEditorDialog.LocalPath(string.Empty));
        Assert.Null(ProfileEditorDialog.LocalPath(null));
    }

    // Gruppen kommen auch aus Export-Dateien: Zur Wahl stehen sie gesäubert.
    [AvaloniaFact]
    public void The_groups_offered_in_the_editor_are_shown_plainly()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.SaveProfile(stage.Shell.Profiles.First(profile => profile.Name == "staging") with { Group = "Kunde‮A" });
        stage.Run();
        stage.Click(stage.Find<Button>("NewServerButton"));
        var dialog = Dialog<ProfileEditorDialog>(stage);
        var groups = In<AutoCompleteBox>(dialog, "GroupBox");

        Assert.NotEmpty(groups.ItemsSource!.Cast<string>());
        var shown = Assert.IsType<TextBlock>(groups.ItemTemplate!.Build("Kunde‮A"));
        Assert.Equal(Format.Visible("Kunde‮A"), shown.Text);
        Assert.DoesNotContain('‮', shown.Text!);
        Press(stage, In<Button>(dialog, "CancelButton"));
    }

    [AvaloniaFact]
    public void Import_from_ssh_config_preselects_what_is_new_says_what_is_skipped_and_takes_over_the_chosen()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.RunCommand("server.import");
        var dialog = Dialog<SshConfigImportDialog>(stage);

        var boxes = dialog.GetVisualDescendants().OfType<CheckBox>().Where(box => box.Name != "LinkedBox").ToList();
        Assert.Equal(["bastion", "build01", "web01"], boxes.Select(box => AutomationProperties.GetName(box)));
        Assert.Equal([true, true, false], boxes.Select(box => box.IsChecked == true));
        Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text?.Contains("ProxyCommand", StringComparison.Ordinal) == true);
        Assert.True(In<TextBlock>(dialog, "UncheckedText").IsEffectivelyVisible);
        Assert.False(In<CheckBox>(dialog, "LinkedBox").IsChecked);
        Assert.Same(boxes[0], dialog.FocusManager!.GetFocusedElement());

        boxes[0].IsChecked = false;
        stage.Run();
        Press(stage, In<Button>(dialog, "ImportButton"));

        Assert.Contains(stage.Shell.Profiles, profile => profile.Name == "build01");
        Assert.DoesNotContain(stage.Shell.Profiles, profile => profile.Name == "bastion" && profile.SshAlias is not null);
    }

    [AvaloniaFact]
    public void Nothing_chosen_means_nothing_to_import()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Shell.RunCommand("server.import");
        var dialog = Dialog<SshConfigImportDialog>(stage);
        foreach (var box in dialog.GetVisualDescendants().OfType<CheckBox>())
        {
            box.IsChecked = false;
        }

        stage.Run();
        Assert.False(In<Button>(dialog, "ImportButton").IsEnabled);
        var before = stage.Shell.Profiles.Count;
        Press(stage, In<Button>(dialog, "CancelButton"));
        Assert.Equal(before, stage.Shell.Profiles.Count);
    }

    [AvaloniaFact]
    public void Several_servers_get_tags_and_a_group_in_one_go()
    {
        using var stage = new WindowStage(tabs: 0);
        stage.Click(stage.Find<Button>("HomeMoreButton"));
        var select = stage.Menu!.Items.OfType<MenuItem>().Single(entry => AutomationProperties.GetName(entry) == L.Get("HomeSelect"));
        select.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        stage.Menu.Hide();
        stage.Run();
        stage.Find<ListBox>("ProfileTable").SelectAll();
        stage.Run();

        Press(stage, stage.Find<Button>("BulkTagsButton"));
        var tags = Dialog<TagsDialog>(stage);
        Assert.Equal(L.Get("BulkTagsTitle", stage.Shell.HomeTable.Count), tags.Title);
        In<TextBox>(tags, "AddBox").Text = "linux";
        Press(stage, In<Button>(tags, "ApplyButton"));
        Assert.All(stage.Shell.Profiles.Where(profile => !profile.IsLocal), profile => Assert.Contains("linux", profile.Tags));

        // Gespeichert ist neu geladen: Die Auswahl gilt den Zeilen von vorher.
        stage.Find<ListBox>("ProfileTable").SelectAll();
        stage.Run();
        Press(stage, stage.Find<Button>("BulkGroupButton"));
        var group = Dialog<TextDialog>(stage);
        In<TextBox>(group, "Field").Text = "Moved";
        Press(stage, In<Button>(group, "ConfirmButton"));
        Assert.All(stage.Shell.Profiles.Where(profile => !profile.IsLocal), profile => Assert.Equal("Moved", profile.Group));
    }
}
