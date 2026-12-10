using Avalonia;
using Avalonia.Data.Converters;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>Was die Seiten eines Servers aus seinen Werten machen: die Farbe einer Zeile des Protokolls, eines Balkens der Belegung.</summary>
internal static class ServerLooks
{
    /// <summary>So hoch ist der Balken eines Kerns innen (ohne Rand).</summary>
    public const double CoreBarHeight = 28;

    /// <summary>Fehler: rot (Klasse <c>critical</c>).</summary>
    public static FuncValueConverter<UsageLevel, bool> IsCritical { get; } = new(level => level == UsageLevel.Critical);

    /// <summary>Warnung bzw. bald voll: gelb (Klasse <c>caution</c>).</summary>
    public static FuncValueConverter<UsageLevel, bool> IsCaution { get; } = new(level => level == UsageLevel.Warning);

    /// <summary>Wie hoch der Balken eines Kerns bei dieser Auslastung ist – mindestens ein Strich, damit man ihn sieht (wie unter Windows).</summary>
    public static FuncValueConverter<double, double> CoreBar { get; } = new(percent => Math.Max(1, (double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) : 0) / 100 * CoreBarHeight));

    /// <summary>Der Name des Schalters eines Tunnels – er steht in jeder Zeile, also mit dem Namen des Tunnels.</summary>
    public static FuncValueConverter<string?, string> TunnelSwitchName { get; } = new(name => L.Get("TunnelSwitch", Format.Visible(name ?? string.Empty)));

    /// <summary>
    /// Die Punkte einer Verlaufskurve aus Werten zwischen 0 und 1 für eine Fläche von 100 × 24, wie unter Windows (<c>Ui.Sparkline</c>): Der
    /// jüngste Wert steht rechts, bei wenigen Werten beginnt die Kurve rechts und wächst nach links.
    /// </summary>
    public static IList<Point> Sparkline(IReadOnlyList<double>? values)
    {
        var points = new List<Point>();
        if (values is not { Count: > 0 })
        {
            return points;
        }

        const double Width = 100, Height = 24;
        var step = Width / (ServerInspectorViewModel.HistoryLength - 1);
        var start = Width - (step * (values.Count - 1));
        for (var index = 0; index < values.Count; index++)
        {
            points.Add(new Point(start + (step * index), Height - (Math.Clamp(values[index], 0, 1) * (Height - 2)) - 1));
        }

        return points;
    }
}
