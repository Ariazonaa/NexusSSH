using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using NexusSSH.Core.Settings;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Themes;

/// <summary>Was der Desktop zum Aussehen sagt. <see cref="Accent"/> als <c>#rrggbb</c>; <c>null</c>: er nennt keinen.</summary>
public sealed record DesktopLook(bool Dark, bool HighContrast, string? Accent)
{
    /// <summary>Der Desktop sagt nichts (kein Portal): dunkel wie die App, kein Kontrast, ihr eigener Akzent.</summary>
    public static DesktopLook Unknown { get; } = new(Dark: true, HighContrast: false, Accent: null);
}

/// <summary>Setzt das Aussehen, das nach <see cref="Appearance"/> gilt, und folgt dem Desktop, wenn er es ändert.</summary>
public static class AppThemes
{
    /// <summary>Hoher Kontrast; was die Farben nicht eigens festlegen, kommt von der dunklen Fassung.</summary>
    public static ThemeVariant ContrastDark { get; } = new("ContrastDark", ThemeVariant.Dark);

    /// <summary>Wie <see cref="ContrastDark"/>, über der hellen.</summary>
    public static ThemeVariant ContrastLight { get; } = new("ContrastLight", ThemeVariant.Light);

    public static ThemeVariant Of(Look look) => look switch
    {
        Look.Light => ThemeVariant.Light,
        Look.ContrastDark => ContrastDark,
        Look.ContrastLight => ContrastLight,
        _ => ThemeVariant.Dark,
    };

    /// <summary>
    /// Deutet die Werte von <c>org.freedesktop.appearance</c>. Sie kommen von außen: Was nicht die richtige Form hat oder
    /// außerhalb des Erlaubten liegt, gilt als nicht gesagt. „Keine Vorliebe“ (0) heißt hell, so zeigt es der Desktop dann.
    /// </summary>
    public static DesktopLook Read(IReadOnlyDictionary<string, object> values)
        => new(
            !(values.GetValueOrDefault("color-scheme") is uint scheme and not 1),
            values.GetValueOrDefault("contrast") is 1u,
            values.GetValueOrDefault("accent-color") is (double r, double g, double b) && IsShare(r) && IsShare(g) && IsShare(b)
                ? $"#{Byte(r):x2}{Byte(g):x2}{Byte(b):x2}"
                : null);

    public static void Apply(Application app, AppSettings settings, DesktopLook desktop)
    {
        var look = Appearance.LookOf(settings.Theme, desktop.Dark, desktop.HighContrast);

        // Im Kontrast ist der Akzent die Farbe für Hervorgehobenes, nicht die Wahl des Benutzers: Sie muss sich abheben.
        var accent = look switch
        {
            Look.ContrastDark or Look.ContrastLight => Highlight(app, Of(look)),
            _ => Color.Parse(Appearance.AccentOf(settings.Accent, desktop.Accent)),
        };
        app.Resources["SystemAccentColor"] = accent;
        app.Resources["SystemAccentColorLight1"] = Mix(accent, 0xFF, 0.2);
        app.Resources["SystemAccentColorLight2"] = Mix(accent, 0xFF, 0.4);
        app.Resources["SystemAccentColorLight3"] = Mix(accent, 0xFF, 0.6);
        app.Resources["SystemAccentColorDark1"] = Mix(accent, 0x00, 0.2);
        app.Resources["SystemAccentColorDark2"] = Mix(accent, 0x00, 0.4);
        app.Resources["SystemAccentColorDark3"] = Mix(accent, 0x00, 0.6);
        var onAccent = Appearance.OnAccent(Rgb(accent));
        app.Resources["OnAccentColor"] = Argb(onAccent);

        // Unter der Maus von der Schrift weg, nie auf sie zu: Sonst läse sie sich gerade dann schlechter.
        app.Resources["AccentHoverColor"] = onAccent == ((byte)0xFF, (byte)0xFF, (byte)0xFF) ? Mix(accent, 0x00, 0.2) : Mix(accent, 0xFF, 0.4);

        // Die Fläche, von der er sich am schlechtesten abhebt: eingeschaltet und gewählt.
        app.Resources["AccentSymbolColor"] = Argb(Appearance.AsSymbol(Rgb(accent), Rgb(Brush(app, "ToggleOnBrush", Of(look)))));
        app.RequestedThemeVariant = Of(look);
    }

    /// <summary>
    /// Wendet das Aussehen an und folgt dem Desktop, solange die App läuft. Auf das Portal wird nicht gewartet: Ein
    /// Desktop, der nicht antwortet, hält den Start nicht auf.
    /// </summary>
    public static void Follow(Application app, AppSettings settings)
    {
        Apply(app, settings, DesktopLook.Unknown);
        _ = Task.Run(() => DesktopPortal.FollowAsync(look => Dispatcher.UIThread.Post(() => Apply(app, settings, look))));
    }

    private static Color Highlight(Application app, ThemeVariant variant)
        => app.TryGetResource("SystemColorHighlightColor", variant, out var found) && found is Color color ? color : Colors.White;

    private static Color Mix(Color color, byte toward, double share)
        => Argb(Appearance.Mix(Rgb(color), toward, share));

    private static Color Brush(Application app, string key, ThemeVariant variant)
        => app.TryGetResource(key, variant, out var found) && found is ISolidColorBrush brush ? brush.Color : Colors.Black;

    private static (byte R, byte G, byte B) Rgb(Color color) => (color.R, color.G, color.B);

    private static Color Argb((byte R, byte G, byte B) color) => Color.FromRgb(color.R, color.G, color.B);

    private static bool IsShare(double value) => value is >= 0 and <= 1;

    private static byte Byte(double share) => (byte)Math.Round(share * 255);
}
