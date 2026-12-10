using System.Text.Json;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Settings;

namespace NexusSSH.Core.Tests;

/// <summary>Hell, dunkel, Kontrast, Akzent und Titelleiste: die Regeln und was davon in den Einstellungen steht.</summary>
[Collection(LanguageCollection.Name)]
public sealed class AppearanceTests
{
    public AppearanceTests() => L.Init(AppLanguage.English);

    [Theory]
    // Ohne Wahl immer dunkel, wie unter Windows
    [InlineData(AppearanceChoice.Dark, true, false, Look.Dark)]
    [InlineData(AppearanceChoice.Dark, false, false, Look.Dark)]
    [InlineData(AppearanceChoice.Light, true, false, Look.Light)]
    [InlineData(AppearanceChoice.Light, false, false, Look.Light)]
    [InlineData(AppearanceChoice.System, true, false, Look.Dark)]
    [InlineData(AppearanceChoice.System, false, false, Look.Light)]
    // Hoher Kontrast ist keine Frage des Geschmacks: Er gilt immer, und zwar so, wie der Desktop ihn zeigt
    [InlineData(AppearanceChoice.Dark, true, true, Look.ContrastDark)]
    [InlineData(AppearanceChoice.Dark, false, true, Look.ContrastLight)]
    [InlineData(AppearanceChoice.Light, true, true, Look.ContrastDark)]
    [InlineData(AppearanceChoice.Light, false, true, Look.ContrastLight)]
    [InlineData(AppearanceChoice.System, true, true, Look.ContrastDark)]
    [InlineData(AppearanceChoice.System, false, true, Look.ContrastLight)]
    [InlineData((AppearanceChoice)42, false, false, Look.Dark)]
    public void The_choice_and_the_desktop_decide_together(AppearanceChoice choice, bool dark, bool contrast, Look expected)
        => Assert.Equal(expected, Appearance.LookOf(choice, dark, contrast));

    [Theory]
    [InlineData("sky", "#123456", "#5fb3ff")]
    [InlineData("red", null, "#e5484d")]
    [InlineData("unknown", "#123456", "#5fb3ff")]
    [InlineData(null, "#123456", "#5fb3ff")]
    [InlineData(AccentColors.WindowsId, "#123456", "#123456")]
    [InlineData(AccentColors.WindowsId, "#ABCDEF", "#ABCDEF")]
    [InlineData(AccentColors.WindowsId, null, "#5fb3ff")]
    [InlineData(AccentColors.WindowsId, "", "#5fb3ff")]
    [InlineData(AccentColors.WindowsId, "red", "#5fb3ff")]
    [InlineData(AccentColors.WindowsId, "#12345", "#5fb3ff")]
    [InlineData(AccentColors.WindowsId, "#12345g", "#5fb3ff")]
    public void The_accent_of_the_desktop_counts_only_where_it_is_wanted_and_known(string? id, string? desktop, string expected)
        => Assert.Equal(expected, Appearance.AccentOf(id, desktop));

    [Fact]
    public void The_shades_of_an_accent_are_those_of_windows()
    {
        Assert.Equal(((byte)0x7f, (byte)0xc2, (byte)0xff), Appearance.Mix((0x5f, 0xb3, 0xff), 0xFF, 0.2));
        Assert.Equal(((byte)0x26, (byte)0x48, (byte)0x66), Appearance.Mix((0x5f, 0xb3, 0xff), 0x00, 0.6));
    }

    [Fact]
    public void A_fresh_installation_is_dark_with_its_own_title_bar_and_writes_neither_down()
    {
        var settings = new AppSettings();

        Assert.Equal(AppearanceChoice.Dark, settings.Theme);
        Assert.False(settings.SystemTitleBar);

        // Unter Windows gibt es beides nicht; seine Datei bleibt, wie sie war.
        var written = JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings);
        Assert.DoesNotContain("\"Theme\"", written, StringComparison.Ordinal);
        Assert.DoesNotContain("SystemTitleBar", written, StringComparison.Ordinal);
    }

    [Fact]
    public void What_was_chosen_is_kept_and_nonsense_falls_back()
    {
        using var folder = new TempFolder();
        var store = new SettingsStore(Path.Combine(folder.Path, "settings.json"));
        store.Save(new AppSettings { Theme = AppearanceChoice.System, SystemTitleBar = true });

        var read = store.Load();
        Assert.Equal((AppearanceChoice.System, true), (read.Theme, read.SystemTitleBar));
        Assert.Equal(AppearanceChoice.Dark, new AppSettings { Theme = (AppearanceChoice)42 }.Sanitize().Theme);
    }

    [Fact]
    public void The_title_bar_is_switched_in_the_shell_and_remembered()
    {
        var settings = new AppSettings { SystemTitleBar = true };
        var shell = TestShell.Create(out _, settings);
        Assert.True(shell.SystemTitleBar);

        var changes = new List<string?>();
        shell.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        shell.SystemTitleBar = false;

        Assert.False(settings.SystemTitleBar);
        Assert.Contains(nameof(shell.SystemTitleBar), changes);
    }

    [Theory]
    [InlineData("#000000", "#ffffff", 21)]
    [InlineData("#ffffff", "#000000", 21)]
    [InlineData("#767676", "#ffffff", 4.54)]
    [InlineData("#5fb3ff", "#5fb3ff", 1)]
    public void Contrast_is_the_one_of_wcag(string one, string other, double expected)
        => Assert.Equal(expected, Appearance.Contrast(Rgb(one), Rgb(other)), 0.01);

    [Fact]
    public void Text_needs_more_contrast_than_a_symbol()
        => Assert.Equal((4.5, 3.0), (Appearance.TextContrast, Appearance.SymbolContrast));

    [Theory]
    [InlineData("#5fb3ff", "#00121f")] // der Entwurf
    [InlineData("#9141ac", "#ffffff")] // Lila von GNOME
    [InlineData("#3584e4", "#00121f")] // Blau von GNOME
    [InlineData("#123456", "#ffffff")]
    [InlineData("#000000", "#ffffff")]
    [InlineData("#ffff00", "#00121f")]
    public void The_text_on_an_accent_follows_its_brightness(string accent, string expected)
        => Assert.Equal(Rgb(expected), Appearance.OnAccent(Rgb(accent)));

    [Fact]
    public void Text_on_an_accent_can_be_read_whatever_the_accent()
    {
        foreach (var accent in EveryColor())
        {
            Assert.True(Appearance.Contrast(accent, Appearance.OnAccent(accent)) >= Appearance.TextContrast, accent.ToString());
        }
    }

    [Theory]
    [InlineData("#1d2a38")]
    [InlineData("#1d1d21")]
    [InlineData("#e0e0e6")]
    [InlineData("#000000")]
    [InlineData("#ffffff")]
    public void An_accent_as_a_symbol_stands_out_from_any_surface_and_stays_itself_where_it_can(string surface)
    {
        foreach (var accent in EveryColor())
        {
            var symbol = Appearance.AsSymbol(accent, Rgb(surface));
            Assert.True(Appearance.Contrast(symbol, Rgb(surface)) >= Appearance.SymbolContrast, $"{accent} → {symbol}");
            if (Appearance.Contrast(accent, Rgb(surface)) >= Appearance.SymbolContrast)
            {
                Assert.Equal(accent, symbol);
            }
        }
    }

    private static IEnumerable<(byte, byte, byte)> EveryColor()
    {
        for (var r = 0; r < 256; r += 15)
        {
            for (var g = 0; g < 256; g += 15)
            {
                for (var b = 0; b < 256; b += 15)
                {
                    yield return ((byte)r, (byte)g, (byte)b);
                }
            }
        }
    }

    private static (byte, byte, byte) Rgb(string hex) => (Convert.ToByte(hex[1..3], 16), Convert.ToByte(hex[3..5], 16), Convert.ToByte(hex[5..7], 16));
}
