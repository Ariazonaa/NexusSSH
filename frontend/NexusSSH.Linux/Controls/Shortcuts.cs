using Avalonia.Input;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Controls;

/// <summary>Welcher Befehl zu einer Taste gehört, solange sie Avalonia erreicht und nicht die Terminal-Seite.</summary>
internal static class Shortcuts
{
    /// <param name="field">Ob der Fokus in einem Textfeld liegt.</param>
    /// <returns>Die Kennung des Befehls.</returns>
    public static string? Find(IReadOnlyList<ShellCommand> commands, Key key, KeyModifiers modifiers, bool field)
    {
        // Außerhalb des Terminals wechselt auch F6 allein den Bereich; dort gehört die Taste dem Programm auf dem Server.
        if (key == Key.F6 && modifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            return modifiers == KeyModifiers.None ? "view.nextPane" : "view.previousPane";
        }

        // F11 allein: nur das Terminal, wie im Browser und unter Windows. Im Terminal meldet die Seite die Taste selbst.
        if (key == Key.F11 && modifiers == KeyModifiers.None)
        {
            return "view.terminalOnly";
        }

        if (modifiers is not (KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift)) || CodeOf(key) is not { } code)
        {
            return null;
        }

        var chord = new KeyChord(code, modifiers.HasFlag(KeyModifiers.Shift));
        return field && BelongsToField(chord) ? null : commands.FirstOrDefault(command => command.Shortcut == chord)?.Id;
    }

    // Strg+Umschalt+Pfeil markiert dort Wort für Wort, Strg+Umschalt+Z stellt wieder her.
    private static bool BelongsToField(KeyChord chord) => chord.Code.StartsWith("Arrow", StringComparison.Ordinal) || chord is { Shift: true, Code: "KeyZ" };

    /// <summary>Wie <see cref="KeyChord"/> die Taste nennt.</summary>
    internal static string? CodeOf(Key key) => key switch
    {
        >= Key.A and <= Key.Z => $"Key{(char)('A' + (key - Key.A))}",
        >= Key.D0 and <= Key.D9 => $"Digit{key - Key.D0}",
        >= Key.F1 and <= Key.F12 => $"F{key - Key.F1 + 1}",
        Key.NumPad0 => "Digit0",
        Key.Tab => "Tab",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.OemPlus or Key.Add => "Equal",
        Key.OemMinus or Key.Subtract => "Minus",
        Key.Left => "ArrowLeft",
        Key.Right => "ArrowRight",
        Key.Up => "ArrowUp",
        Key.Down => "ArrowDown",
        _ => null,
    };
}
