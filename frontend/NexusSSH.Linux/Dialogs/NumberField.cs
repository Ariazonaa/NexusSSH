using System.Globalization;
using Avalonia.Data.Converters;

namespace NexusSSH.Linux.Dialogs;

/// <summary>
/// Zahlen im Formular: Das Formular rechnet in <see cref="double"/>, ein leeres Feld ist <see cref="double.NaN"/> („wie allgemein
/// eingestellt“); das Feld von Avalonia nennt <see cref="decimal"/> und leer <c>null</c>.
/// </summary>
public sealed class NumberField : IValueConverter
{
    public static NumberField Value { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is double number && double.IsFinite(number) && Math.Abs(number) < 1e15 ? (decimal?)(decimal)number : null;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is decimal number ? (double)number : double.NaN;
}
