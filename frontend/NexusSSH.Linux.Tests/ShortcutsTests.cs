using Avalonia.Input;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Tests;

/// <summary>Welcher Befehl zu einer Taste gehört, die nicht im Terminal gedrückt wurde.</summary>
public sealed class ShortcutsTests
{
    private const KeyModifiers Both = KeyModifiers.Control | KeyModifiers.Shift;

    private static ShellCommand Command(string code, bool shift = true) => new($"{(shift ? "shift+" : string.Empty)}{code}", code, () => { }, new KeyChord(code, shift));

    private static readonly ShellCommand[] Commands =
    [
        .. KeyChord.Codes.SelectMany(code => (ShellCommand[])[Command(code), Command(code, shift: false)]),
        new("none", "none", () => { }),
    ];

    [Theory]
    [InlineData(Key.A, "KeyA")]
    [InlineData(Key.Z, "KeyZ")]
    [InlineData(Key.D0, "Digit0")]
    [InlineData(Key.D9, "Digit9")]
    [InlineData(Key.NumPad0, "Digit0")]
    [InlineData(Key.F1, "F1")]
    [InlineData(Key.F12, "F12")]
    [InlineData(Key.Tab, "Tab")]
    [InlineData(Key.PageUp, "PageUp")]
    [InlineData(Key.PageDown, "PageDown")]
    [InlineData(Key.OemPlus, "Equal")]
    [InlineData(Key.Add, "Equal")]
    [InlineData(Key.OemMinus, "Minus")]
    [InlineData(Key.Subtract, "Minus")]
    [InlineData(Key.Left, "ArrowLeft")]
    [InlineData(Key.Right, "ArrowRight")]
    [InlineData(Key.Up, "ArrowUp")]
    [InlineData(Key.Down, "ArrowDown")]
    public void Each_key_has_the_name_of_the_page(Key key, string code)
    {
        Assert.Contains(code, KeyChord.Codes);
        Assert.Equal($"shift+{code}", Shortcuts.Find(Commands, key, Both, field: false));
        Assert.Equal(code, Shortcuts.Find(Commands, key, KeyModifiers.Control, field: false));
    }

    [Fact]
    public void Every_key_that_can_be_assigned_is_known()
        => Assert.Empty(KeyChord.Codes.Except(Enum.GetValues<Key>().Select(Shortcuts.CodeOf).OfType<string>()));

    [Theory]
    [InlineData(Key.A, KeyModifiers.None)]
    [InlineData(Key.A, KeyModifiers.Shift)]
    [InlineData(Key.A, KeyModifiers.Alt)]
    [InlineData(Key.A, KeyModifiers.Control | KeyModifiers.Alt)]
    [InlineData(Key.A, KeyModifiers.Meta | KeyModifiers.Control)]
    [InlineData(Key.Tab, KeyModifiers.None)]
    [InlineData(Key.F6, KeyModifiers.Alt)]
    [InlineData(Key.F11, KeyModifiers.Shift)]
    [InlineData(Key.Escape, KeyModifiers.Control)]
    public void Without_exactly_ctrl_it_belongs_to_whoever_has_the_focus(Key key, KeyModifiers modifiers)
        => Assert.Null(Shortcuts.Find(Commands, key, modifiers, field: false));

    [Theory]
    [InlineData(KeyModifiers.None, "view.nextPane")]
    [InlineData(KeyModifiers.Shift, "view.previousPane")]
    public void F6_alone_changes_the_zone(KeyModifiers modifiers, string id)
    {
        Assert.Equal(id, Shortcuts.Find(Commands, Key.F6, modifiers, field: false));
        Assert.Equal(id, Shortcuts.Find(Commands, Key.F6, modifiers, field: true));
    }

    // F11 allein: nur das Terminal, wie unter Windows – auch aus einem Feld heraus.
    [Fact]
    public void F11_alone_leaves_only_the_terminal()
    {
        Assert.Equal("view.terminalOnly", Shortcuts.Find(Commands, Key.F11, KeyModifiers.None, field: false));
        Assert.Equal("view.terminalOnly", Shortcuts.Find(Commands, Key.F11, KeyModifiers.None, field: true));
    }

    [Theory]
    [InlineData(Key.Left)]
    [InlineData(Key.Right)]
    [InlineData(Key.Up)]
    [InlineData(Key.Down)]
    [InlineData(Key.Z)]
    public void What_a_field_needs_stays_with_the_field(Key key)
    {
        Assert.Null(Shortcuts.Find(Commands, key, Both, field: true));
        Assert.NotNull(Shortcuts.Find(Commands, key, Both, field: false));
        Assert.NotNull(Shortcuts.Find(Commands, Key.W, Both, field: true));
    }

    [Fact]
    public void A_command_without_a_shortcut_is_none() => Assert.Null(Shortcuts.Find([Commands[^1]], Key.A, Both, field: false));
}
