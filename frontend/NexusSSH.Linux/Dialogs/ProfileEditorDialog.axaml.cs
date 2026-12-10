using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Dialogs;

/// <summary>
/// Legt ein Profil an oder ändert es; <c>true</c> heißt speichern, was im Formular steht (<see cref="ProfileEditorViewModel.ToProfile"/>).
/// Ein Passwort gibt es hier nicht: Das fragt die Verbindung, und gespeichert wird es nur im Schlüsselbund.
/// </summary>
public sealed partial class ProfileEditorDialog : AppDialog
{
    private readonly ProfileEditorViewModel _editor;
    private readonly Func<ServerProfile, Task<string>> _probe;
    private readonly List<Action> _syncs = [];
    private bool _probing;

    /// <param name="groups">Die Gruppen, die es gibt – zur Wahl, eine neue lässt sich tippen.</param>
    /// <param name="probe">Testet, was gerade im Formular steht.</param>
    public ProfileEditorDialog(ProfileEditorViewModel editor, IReadOnlyList<string> groups, Func<ServerProfile, Task<string>> probe)
    {
        InitializeComponent();
        (_editor, _probe) = (editor, probe);
        DataContext = editor;
        Title = editor.Title;
        // Gruppen stammen auch aus Export-Dateien: Zur Wahl stehen sie gesäubert da.
        GroupBox.ItemTemplate = new FuncDataTemplate<string>((group, _) => new TextBlock { Text = Format.Visible(group ?? string.Empty) });
        GroupBox.ItemsSource = groups;

        // Die Wahl steht im Formular typisiert; eine Liste nennt object. Namen können aus einer fremden Datei stammen
        // (Einträge der ~/.ssh/config, Shells aus /etc/shells) und stehen deshalb gesäubert da.
        Choose(LinkBox, editor.LinkChoices, () => editor.Link, choice => editor.Link = choice);
        Choose(ColorBox, editor.Colors, () => editor.Color, choice => editor.Color = choice);
        Choose(ThemeBox, editor.ThemeChoices, () => editor.Theme, choice => editor.Theme = choice);
        Choose(IdentityBox, editor.IdentityChoices, () => editor.Identity, choice => editor.Identity = choice);
        Choose(JumpBox, editor.JumpChoices, () => editor.Jump, choice => editor.Jump = choice);
        Choose(AddressFamilyBox, editor.AddressFamilies, () => editor.AddressFamily, choice => editor.AddressFamily = choice);
        Choose(LocalShellBox, editor.LocalShells, () => editor.LocalShellIndex >= 0 && editor.LocalShellIndex < editor.LocalShells.Count ? editor.LocalShells[editor.LocalShellIndex] : null, choice => editor.LocalShellIndex = IndexOf(editor.LocalShells, choice));

        // In der Reihenfolge von ProfileEditorViewModel.FtpEncodings und TerminalCharset.Ids.
        FtpEncodingBox.ItemsSource = new List<string> { L.Get("ProfileFtpEncodingUtf8"), "ISO-8859-1 (Latin-1)", "Windows-1252" };
        FtpEncodingBox.SelectedIndex = editor.FtpEncodingIndex;
        CharsetBox.ItemsSource = new List<string> { "UTF-8", "ISO-8859-1 (Latin-1)", "ISO-8859-15 (Latin-9)", "Windows-1252" };
        CharsetBox.SelectedIndex = editor.CharsetIndex;

        Sections.SelectedIndex = 0;
        Sections.SelectionChanged += (_, _) => ShowSection();
        editor.PropertyChanged += OnEditorChanged;
        ShowLinked();
        ShowSection();

        PickKey = async () => await FilePicks.OpenAsync(this, L.Get("ProfileKeyFile")) is [var file, ..] ? file : null;
        PickFolder = () => FilePicks.FolderAsync(this, L.Get("ProfileLocalFolder"));
        KeyPathButton.Click += (_, _) => _ = BrowseKeyAsync();
        LocalFolderButton.Click += (_, _) => _ = BrowseFolderAsync();
        ProbeButton.Click += (_, _) => _ = ProbeAsync();
        SaveButton.Click += (_, _) =>
        {
            if (editor.IsValid)
            {
                Finish(true);
            }
        };
        CancelButton.Click += (_, _) => Finish(false);
    }

    /// <summary>
    /// Wählt eine Schlüsseldatei; die Tests antworten selbst. <c>null</c>: nichts gewählt. Gewählt wird über das Portal des Desktops,
    /// wo es eins gibt und es antwortet, sonst über den Dialog von GTK (<see cref="FilePicks"/>).
    /// </summary>
    internal Func<Task<string?>> PickKey { get; set; }

    /// <summary>Wählt den Startordner eines lokalen Terminals; die Tests antworten selbst.</summary>
    internal Func<Task<string?>> PickFolder { get; set; }

    protected override InputElement? First => _editor.IsRemote && HostBox.IsEnabled ? HostBox : NameBox;


    protected override void OnClosed(EventArgs e)
    {
        _editor.PropertyChanged -= OnEditorChanged;
        base.OnClosed(e);
    }

    /// <summary>Der Pfad, wenn er absolut ist und kein Steuerzeichen enthält; sonst <c>null</c>.</summary>
    internal static string? LocalPath(string? path) => FilePicks.LocalPath(path);

    private async Task BrowseKeyAsync()
    {
        if (await PickKey() is { } path && _editor.CanEditSignIn)
        {
            _editor.KeyPath = path;
        }
    }

    private async Task BrowseFolderAsync()
    {
        if (await PickFolder() is { } path)
        {
            _editor.LocalDirectory = path;
        }
    }

    // Testet, was gerade im Formular steht. Der Dialog bleibt bedienbar; ein zweiter Klick währenddessen tut nichts.
    private async Task ProbeAsync()
    {
        if (_probing || !_editor.IsValid)
        {
            return;
        }

        _probing = true;
        ProbeResult.Text = L.Get("ProbeRunning");
        try
        {
            ProbeResult.Text = Format.VisibleText(await _probe(_editor.ToProfile()));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ProbeResult.Text = L.Get("ProbeFailed");
        }
        finally
        {
            _probing = false;
        }
    }

    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        foreach (var sync in _syncs)
        {
            sync();
        }

        if (e.PropertyName is nameof(ProfileEditorViewModel.IsLocal))
        {
            ShowSection();
        }

        ShowLinked();
    }

    // Der Eintrag der ~/.ssh/config, dem das Profil folgt, ist fremder Text.
    private void ShowLinked() => LinkedText.Text = Format.Visible(_editor.LinkedText);

    // Ein lokales Terminal hat keine Anmeldung, keinen Weg und keine Verbindung: War einer davon offen, geht es zurück zum ersten.
    private void ShowSection()
    {
        if (_editor.IsLocal && Sections.SelectedItem != ServerSection && Sections.SelectedItem != NotesSection)
        {
            Sections.SelectedItem = ServerSection;
        }

        var selected = Sections.SelectedItem;
        ServerPanel.IsVisible = selected == ServerSection || selected is null;
        AuthPanel.IsVisible = selected == AuthSection;
        RoutePanel.IsVisible = selected == RouteSection;
        LinkPanel.IsVisible = selected == LinkSection;
        NotesPanel.IsVisible = selected == NotesSection;
        Scroller.Offset = default;
    }

    private void Choose<T>(ComboBox box, IReadOnlyList<T> choices, Func<T?> get, Action<T> set)
        where T : class
    {
        box.ItemTemplate = new FuncDataTemplate<T>((choice, _) => new TextBlock { Text = Format.Visible(choice?.ToString() ?? string.Empty) });
        box.ItemsSource = choices;
        var filling = false;

        void Show()
        {
            filling = true;
            box.SelectedItem = get();
            filling = false;
        }

        box.SelectionChanged += (_, _) =>
        {
            if (!filling && box.SelectedItem is T choice && !Equals(choice, get()))
            {
                set(choice);
            }
        };
        _syncs.Add(Show);
        Show();
    }

    private static int IndexOf<T>(IReadOnlyList<T> list, T item)
    {
        for (var index = 0; index < list.Count; index++)
        {
            if (Equals(list[index], item))
            {
                return index;
            }
        }

        return -1;
    }
}
