using Avalonia.Data.Converters;
using NexusSSH.Core;
using NexusSSH.Core.Localization;

namespace NexusSSH.Linux.Views;

/// <summary>Namen für eine Sprachausgabe auf der Seite der Einstellungen: Knöpfe, die in jeder Zeile stehen, heißen nach ihr.</summary>
internal static class SettingsLooks
{
    // Titel von Befehlen eines Plugins kommen aus seiner Datei: auch hier nur gesäubert.
    public static FuncValueConverter<string?, string> ChangeName { get; } = new(title => $"{L.Get("ShortcutChange")}: {Format.Visible(title ?? string.Empty)}");

    public static FuncValueConverter<string?, string> ResetName { get; } = new(title => $"{L.Get("ShortcutReset")}: {Format.Visible(title ?? string.Empty)}");
}
