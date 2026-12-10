using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using NexusSSH.Core;
using NexusSSH.Core.Settings;

namespace NexusSSH.Linux.Views;

/// <summary>Was die Ansichten des Terminals umrechnen: die Kennfarbe eines Profils (nur bekannte) und Text vom Server.</summary>
public static class TabLooks
{
    public static FuncValueConverter<string?, IBrush?> Color { get; } = new(color => ProfileColors.Find(color).Hex is { } hex ? ToBrush(hex) : null);

    public static FuncValueConverter<string?, bool> HasColor { get; } = new(color => ProfileColors.Find(color).Hex is not null);

    /// <summary>Text vom Server, wie er gezeigt wird.</summary>
    public static FuncValueConverter<string?, string> Visible { get; } = new(text => Format.Visible(text ?? string.Empty));

    private static ImmutableSolidColorBrush ToBrush(string hex) => new(Avalonia.Media.Color.Parse(hex));
}
