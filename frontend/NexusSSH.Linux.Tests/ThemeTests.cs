using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core.Settings;
using NexusSSH.Linux.Themes;

namespace NexusSSH.Linux.Tests;

/// <summary>Hell, dunkel, Kontrast und Akzent – an den Ressourcen und am Fenster selbst.</summary>
public sealed class ThemeTests : IDisposable
{
    private static Application App => Application.Current!;

    private static readonly DesktopLook Desktop = new(Dark: true, HighContrast: false, Accent: "#123456");

    public void Dispose() => AppThemes.Apply(App, new AppSettings(), Desktop);

    private static Color ColorOf(string key)
        => Assert.IsAssignableFrom<ISolidColorBrush>(App.TryGetResource(key, App.ActualThemeVariant, out var found) ? found : null).Color;

    [AvaloniaFact]
    public void A_fresh_installation_is_black_whatever_the_desktop_says()
    {
        AppThemes.Apply(App, new AppSettings(), Desktop with { Dark = false });

        Assert.Equal(ThemeVariant.Dark, App.ActualThemeVariant);
        Assert.Equal(Color.Parse("#ff000000"), ColorOf("WindowBackgroundBrush"));
        Assert.Equal(Color.Parse("#ff0f0f10"), ColorOf("CardBackgroundBrush"));
    }

    [AvaloniaFact]
    public void The_window_and_its_cards_follow_a_switch_while_they_are_open()
    {
        var settings = new AppSettings { Theme = AppearanceChoice.System };
        AppThemes.Apply(App, settings, Desktop);
        using var test = new TestWindow(settings);
        test.Show();
        Assert.Equal((Colors.Black, Color.Parse("#ff0f0f10")), Seen(test.Window));

        AppThemes.Apply(App, settings, Desktop with { Dark = false });
        Assert.Equal((Color.Parse("#fff3f3f5"), Colors.White), Seen(test.Window));

        AppThemes.Apply(App, settings, Desktop with { HighContrast = true });
        Assert.Equal((Colors.Black, Colors.Black), Seen(test.Window));

        AppThemes.Apply(App, settings, Desktop with { Dark = false, HighContrast = true });
        Assert.Equal((Colors.White, Colors.White), Seen(test.Window));

        AppThemes.Apply(App, settings, Desktop);
        Assert.Equal((Colors.Black, Color.Parse("#ff0f0f10")), Seen(test.Window));

        static (Color Window, Color Card) Seen(Window window)
        {
            var card = (Border)window.GetVisualDescendants().OfType<Panel>().Single(panel => panel.Name == "Card").Parent!;
            return (((ISolidColorBrush)window.Background!).Color, ((ISolidColorBrush)card.Background!).Color);
        }
    }

    private static readonly (Look Look, DesktopLook Desktop)[] Looks =
    [
        (Look.Dark, new(true, false, null)),
        (Look.Light, new(false, false, null)),
        (Look.ContrastDark, new(true, true, null)),
        (Look.ContrastLight, new(false, true, null)),
    ];

    // Die der App, die neun von GNOME, dazu was ein Portal sonst nennen kann: ganz dunkel, ganz hell, ganz bunt.
    private static readonly string[] Accents =
    [
        .. AccentColors.All.Select(accent => accent.Hex).OfType<string>(),
        "#3584e4", "#2190a4", "#3a944a", "#c88800", "#ed5b00", "#e62d42", "#d56199", "#9141ac", "#6f8396",
        "#000000", "#123456", "#1a1a2e", "#813d9c", "#ffffff", "#ffff00", "#0000ff", "#7f7f7f",
    ];

    // Worauf Schrift und Symbole stehen. Gewähltes und eingeschaltete Schalter haben ihre eigenen Farben dafür (unten); die
    // Fläche des Terminals hat die Farbe seines Schemas.
    private static readonly string[] Surfaces =
    [
        "WindowBackgroundBrush", "CardBackgroundBrush", "RaisedBackgroundBrush", "FieldBackgroundBrush", "TileBackgroundBrush",
        "PillHoverBrush", "PillSelectedBrush", "RowHoverBrush",
    ];

    private static readonly string[] Texts =
    [
        "TextFillColorPrimaryBrush", "TextFillColorSecondaryBrush", "TextFillColorTertiaryBrush", "SecondaryTextBrush", "MutedTextBrush",
        "SyntaxCommentBrush", "SyntaxStringBrush", "SyntaxNumberBrush", "SyntaxKeyBrush", "SyntaxTagBrush",
        "CriticalTextBrush", "CautionTextBrush",
    ];

    private static readonly string[] Symbols =
    [
        "IconBrush", "TitleIconBrush", "FolderIconBrush", "StateOkBrush", "StateWaitBrush", "StatusOnlineBrush", "StatusOfflineBrush",
        "AccentFillColorDefaultBrush",
    ];

    // Schrift mit ihrer eigenen Fläche.
    private static readonly (string Text, string Surface)[] TextPairs =
    [
        ("CaptionHoverTextBrush", "CaptionHoverBrush"),
        ("CloseHoverTextBrush", "CloseHoverBrush"),
        ("ProblemTextBrush", "ProblemBackgroundBrush"),
        ("OnDraftAccentBrush", "DraftAccentBrush"),
        ("OnDraftAccentBrush", "DraftAccentHoverBrush"),
        ("TransferRunningTextBrush", "TransferRunningBackgroundBrush"),
        ("TransferDoneTextBrush", "TransferDoneBackgroundBrush"),
        ("TransferFailedTextBrush", "TransferFailedBackgroundBrush"),
        ("ListSelectedTextBrush", "ListSelectedBrush"),
        ("ListSelectedSecondaryTextBrush", "ListSelectedBrush"),
        ("ToggleOnTextBrush", "ToggleOnBrush"),
    ];

    private static readonly (string Symbol, string Surface)[] SymbolPairs =
    [
        ("CheckMarkBrush", "DraftAccentBrush"),
        ("ToggleOnIconBrush", "ToggleOnBrush"),
        ("ListSelectedIconBrush", "ListSelectedBrush"),
    ];

    // Ränder, die etwas sagen. Dunkel sind es die der Windows-App (LinuxXamlTests verlangt dieselben Werte), und die des
    // Kästchens ist dort schwächer; die übrigen Ränder sind Zierde.
    private static readonly (string Border, string Surface)[] BorderPairs =
    [
        ("CheckBoxBorderBrush", "FieldBackgroundBrush"),
        ("FieldBorderBrush", "FieldBackgroundBrush"),
    ];

    public static TheoryData<Look, string> LooksAndAccents()
        => new(Looks.SelectMany(look => Accents.Select(accent => (look.Look, accent))));

    [AvaloniaTheory]
    [MemberData(nameof(LooksAndAccents))]
    public void Text_and_symbols_can_be_read_on_every_surface_with_every_accent(Look look, string accent)
    {
        AppThemes.Apply(
            App,
            new AppSettings { Theme = AppearanceChoice.System, Accent = AccentColors.WindowsId },
            Looks.Single(entry => entry.Look == look).Desktop with { Accent = accent });
        Assert.Equal(AppThemes.Of(look), App.ActualThemeVariant);

        var contrast = look is Look.ContrastDark or Look.ContrastLight;
        var text = contrast ? 7 : 4.5;
        IEnumerable<(string Fore, string Back, double Least)> all =
        [
            .. Surfaces.SelectMany(surface => Texts.Select(fore => (fore, surface, text))),
            .. Surfaces.SelectMany(surface => Symbols.Select(fore => (fore, surface, 3.0))),
            .. TextPairs.Select(pair => (pair.Text, pair.Surface, text)),
            .. SymbolPairs.Select(pair => (pair.Symbol, pair.Surface, 3.0)),
            .. look == Look.Dark ? [] : BorderPairs.Select(pair => (pair.Border, pair.Surface, 3.0)),
            .. contrast ? [("CardBorderBrush", "WindowBackgroundBrush", 3.0), ("PillSelectedBorderBrush", "WindowBackgroundBrush", 3.0), ("TileBorderBrush", "CardBackgroundBrush", 3.0)] : Array.Empty<(string, string, double)>(),
        ];

        var bad = all
            .Select(entry => (entry.Fore, entry.Back, entry.Least, Is: Contrast(ColorOf(entry.Fore), ColorOf(entry.Back))))
            .Where(entry => entry.Is < entry.Least)
            .Select(entry => $"{entry.Fore} on {entry.Back}: {entry.Is:0.00}");
        Assert.Empty(bad);
    }

    private static IEnumerable<string> DarkBrushes()
        => App.Resources.MergedDictionaries
            .Select(entry => entry is ResourceInclude include ? include.Loaded : entry)
            .OfType<ResourceDictionary>()
            .Where(dictionary => dictionary.ThemeDictionaries.ContainsKey(ThemeVariant.Dark))
            .SelectMany(dictionary => ((ResourceDictionary)dictionary.ThemeDictionaries[ThemeVariant.Dark]).Keys)
            .OfType<string>();

    [AvaloniaFact]
    public void Every_brush_is_a_surface_a_text_a_symbol_or_named_as_decoration()
    {
        string[] decoration =
        [
            "CardBorderBrush", "PillSelectedBorderBrush", "TileBorderBrush", "BarTrackBrush", "TerminalCardBrush", "TextFillColorDisabledBrush",
        ];
        var known = Surfaces.Concat(Texts).Concat(Symbols).Concat(decoration)
            .Concat(TextPairs.SelectMany(pair => (string[])[pair.Text, pair.Surface]))
            .Concat(SymbolPairs.SelectMany(pair => (string[])[pair.Symbol, pair.Surface]))
            .Concat(BorderPairs.SelectMany(pair => (string[])[pair.Border, pair.Surface]))
            .ToHashSet();

        Assert.Empty(DarkBrushes().Except(known));
        Assert.Empty(known.Except(DarkBrushes()));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void In_high_contrast_the_controls_of_fluent_can_be_read_in_each_state(bool dark)
    {
        AppThemes.Apply(App, new AppSettings(), new DesktopLook(dark, HighContrast: true, null));
        (string Text, string Surface)[] pairs =
        [
            ("ButtonForeground", "ButtonBackground"),
            ("ButtonForegroundPointerOver", "ButtonBackgroundPointerOver"),
            ("ButtonForegroundPressed", "ButtonBackgroundPressed"),
            ("MenuFlyoutItemForeground", "MenuFlyoutPresenterBackground"),
            ("MenuFlyoutItemForegroundPointerOver", "MenuFlyoutItemBackgroundPointerOver"),
            ("MenuFlyoutItemForegroundPressed", "MenuFlyoutItemBackgroundPressed"),
            ("ToolTipForeground", "ToolTipBackground"),
            ("TextControlForeground", "TextControlBackground"),
            ("TextControlForegroundPointerOver", "TextControlBackgroundPointerOver"),
            ("TextControlForegroundFocused", "TextControlBackgroundFocused"),
            ("TextControlPlaceholderForeground", "TextControlBackground"),
            ("TextControlPlaceholderForegroundFocused", "TextControlBackgroundFocused"),
            ("TextControlSelectionTextBrush", "TextControlSelectionHighlightColor"),
            ("TextControlBorderBrush", "TextControlBackground"),
            ("TextControlBorderBrushFocused", "TextControlBackgroundFocused"),
            ("ToggleButtonForeground", "ToggleButtonBackground"),
            ("ToggleButtonForegroundPointerOver", "ToggleButtonBackgroundPointerOver"),
            ("ToggleButtonForegroundPressed", "ToggleButtonBackgroundPressed"),
            ("ToggleButtonForegroundChecked", "ToggleButtonBackgroundChecked"),
            ("ToggleButtonForegroundCheckedPointerOver", "ToggleButtonBackgroundCheckedPointerOver"),
            ("ToggleButtonForegroundCheckedPressed", "ToggleButtonBackgroundCheckedPressed"),
            .. new[] { "", "PointerOver", "Pressed", "Disabled" }.SelectMany(state => new[]
            {
                ("CheckBoxForegroundUnchecked" + state, "CardBackgroundBrush"),
                ("CheckBoxForegroundChecked" + state, "CardBackgroundBrush"),
                ("CheckBoxCheckBackgroundStrokeUnchecked" + state, "CheckBoxCheckBackgroundFillUnchecked" + state),
                ("CheckBoxCheckGlyphForegroundChecked" + state, "CheckBoxCheckBackgroundFillChecked" + state),
                ("CheckBoxCheckBackgroundFillChecked" + state, "CardBackgroundBrush"),
            }),
        ];

        Assert.All(pairs, pair =>
        {
            Assert.Equal(255, ColorOf(pair.Surface).A);
            Assert.True(Contrast(ColorOf(pair.Text), ColorOf(pair.Surface)) >= 7, pair.ToString());
        });

        // Die gewählte Schrift kennt Fluent nicht; sie gilt am Feld.
        var field = new TextBox { Text = "text" };
        var window = new Window { Content = field };
        window.Show();
        Assert.Equal(ColorOf("TextControlSelectionTextBrush"), Assert.IsAssignableFrom<ISolidColorBrush>(field.SelectionForegroundBrush).Color);
        Assert.Equal(ColorOf("TextControlSelectionHighlightColor"), Assert.IsAssignableFrom<ISolidColorBrush>(field.SelectionBrush).Color);
        window.Close();

        // Und am Fenster: der Knopf im Hinweis, dessen Fläche die Farbe für Hervorgehobenes hat.
        using var test = new TestWindow();
        test.Show();
        test.Notices.Add("Others may write here.");
        Dispatcher.UIThread.RunJobs();
        test.Window.UpdateLayout();
        var button = Assert.Single(test.Window.GetVisualDescendants().OfType<Button>(), candidate => candidate.Command is not null);
        Assert.Equal(ColorOf("ButtonBackground"), ((ISolidColorBrush)button.Background!).Color);
        Assert.Equal(ColorOf("ButtonForeground"), ((ISolidColorBrush)button.Foreground!).Color);
    }

    // 4,5 gilt für gewöhnlichen Text, 7 für hohen Kontrast, 3 für Symbole und Ränder. Wie gerechnet wird, prüft AppearanceTests.
    private static double Contrast(Color one, Color other) => Appearance.Contrast((one.R, one.G, one.B), (other.R, other.G, other.B));

    [AvaloniaTheory]
    [InlineData("sky", "#ff5fb3ff")]
    [InlineData("red", "#ffe5484d")]
    [InlineData(AccentColors.WindowsId, "#ff123456")]
    public void The_accent_is_the_one_chosen_or_that_of_the_desktop(string id, string expected)
    {
        AppThemes.Apply(App, new AppSettings { Accent = id }, Desktop);

        Assert.Equal(Color.Parse(expected), ColorOf("DraftAccentBrush"));
        Assert.Equal(Color.Parse(expected), App.Resources["SystemAccentColor"]);
    }

    [AvaloniaFact]
    public void Where_the_desktop_names_no_accent_the_one_of_the_app_counts()
    {
        AppThemes.Apply(App, new AppSettings { Accent = AccentColors.WindowsId }, Desktop with { Accent = null });
        Assert.Equal(Color.Parse("#ff5fb3ff"), ColorOf("AccentFillColorDefaultBrush"));

    }

    [AvaloniaFact]
    public void In_high_contrast_the_accent_is_the_colour_that_stands_out()
    {
        AppThemes.Apply(App, new AppSettings { Accent = "red" }, Desktop with { HighContrast = true });
        Assert.Equal(Color.Parse("#ff1aebff"), App.Resources["SystemAccentColor"]);

        AppThemes.Apply(App, new AppSettings { Accent = "red" }, Desktop with { HighContrast = true, Dark = false });
        Assert.Equal(Color.Parse("#ff37006e"), App.Resources["SystemAccentColor"]);
    }

    private static Dictionary<string, object> Values(object? scheme = null, object? contrast = null, object? accent = null)
    {
        var values = new Dictionary<string, object>();
        foreach (var (key, value) in ((string, object?)[])[("color-scheme", scheme), ("contrast", contrast), ("accent-color", accent)])
        {
            if (value is not null)
            {
                values[key] = value;
            }
        }

        return values;
    }

    [AvaloniaFact]
    public void What_the_desktop_reports_is_read()
    {
        Assert.Equal(new DesktopLook(true, true, "#e63333"), AppThemes.Read(Values(1u, 1u, (0.9, 0.2, 0.2))));
        Assert.Equal(new DesktopLook(false, false, "#000000"), AppThemes.Read(Values(2u, 0u, (0.0, 0.0, 0.0))));
        Assert.Equal(new DesktopLook(false, false, "#ffffff"), AppThemes.Read(Values(0u, 0u, (1.0, 1.0, 1.0))));
    }

    [AvaloniaFact]
    public void What_the_desktop_does_not_say_or_says_wrong_counts_as_not_said()
    {
        Assert.Equal(DesktopLook.Unknown, AppThemes.Read(Values()));
        Assert.Equal(DesktopLook.Unknown, AppThemes.Read(Values("dark", "high", "red")));
        Assert.Equal(DesktopLook.Unknown, AppThemes.Read(Values(1, true, 0.5)));

        // Das Portal nennt „kein Akzent“ mit Werten außerhalb des Erlaubten.
        Assert.Null(AppThemes.Read(Values(accent: (-1.0, -1.0, -1.0))).Accent);
        Assert.Null(AppThemes.Read(Values(accent: (0.1, 0.1, 1.01))).Accent);
        Assert.Null(AppThemes.Read(Values(accent: (0.1, double.NaN, 0.1))).Accent);
    }
}
