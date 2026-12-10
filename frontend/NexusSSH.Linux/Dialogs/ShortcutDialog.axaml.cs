using Avalonia.Input;
using Avalonia.Interactivity;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Dialogs;

/// <summary>Fragt nach dem neuen Kürzel eines Befehls. Die Antwort ist das Kürzel (<c>null</c> = keines) oder, bei Abbruch, nichts.</summary>
public sealed partial class ShortcutDialog : AppDialog
{
    private readonly Func<KeyChord?, string?> _problem;

    /// <param name="problem">Was gegen ein Kürzel spricht (<see cref="ShellViewModel.ShortcutProblem"/>); <c>null</c>, wenn es geht.</param>
    public ShortcutDialog(ShortcutRow row, Func<KeyChord?, string?> problem)
    {
        _problem = problem;
        InitializeComponent();
        Title = L.Get("SettingsShortcuts");
        Heading.Text = Format.Visible(row.Title);
        KeyBox.ItemsSource = new List<string> { L.Get("ShortcutNone") }.Concat(KeyChord.Codes.Select(KeyChord.KeyName)).ToList();
        KeyBox.SelectedIndex = row.Chord is { } current ? KeyChord.Codes.ToList().IndexOf(current.Code) + 1 : 0;
        ShiftBox.IsChecked = row.Chord?.Shift ?? true;

        // Strg (+ Umschalt) + Taste wählt die Taste in der Liste und setzt das Kästchen. Ohne Strg bleiben die Tasten, was sie sind –
        // Tab geht weiter, Esc schließt den Dialog.
        PressBox.AddHandler(KeyDownEvent, OnPressed, RoutingStrategies.Tunnel);
        KeyBox.SelectionChanged += (_, _) => Check();
        ShiftBox.IsCheckedChanged += (_, _) => Check();
        SaveButton.Click += (_, _) =>
        {
            if (_problem(Chosen) is null)
            {
                Finish(new ShortcutAnswer(Chosen));
            }
        };
        CancelButton.Click += (_, _) => Finish(null);
        Check();
    }

    protected override InputElement First => PressBox;

    private KeyChord? Chosen => KeyBox.SelectedIndex > 0 ? new KeyChord(KeyChord.Codes[KeyBox.SelectedIndex - 1], ShiftBox.IsChecked == true) : null;

    private void OnPressed(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && Shortcuts.CodeOf(e.Key) is { } code && KeyChord.Codes.ToList().IndexOf(code) is >= 0 and var index)
        {
            ShiftBox.IsChecked = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            KeyBox.SelectedIndex = index + 1;
            e.Handled = true;
        }
    }

    private void Check()
    {
        var chord = Chosen;
        Preview.Text = chord?.Display ?? L.Get("ShortcutNone");
        Problem.Text = _problem(chord) ?? string.Empty;
        SaveButton.IsEnabled = Problem.Text.Length == 0;
    }
}

/// <summary>Die Wahl im Dialog: das Kürzel, oder <c>null</c> für keines.</summary>
public sealed record ShortcutAnswer(KeyChord? Chord);
