using NexusSSH.Core.Settings;

namespace NexusSSH.Core.Tests;

/// <summary>Wo das Fenster wieder aufgeht – auch wenn der Bildschirm von damals fehlt.</summary>
public sealed class WindowPlacementTests
{
    private static readonly WindowBounds Screen = new(0, 0, 1920, 1040);

    [Fact]
    public void A_window_on_the_screen_stays_where_it_was()
    {
        var window = new WindowBounds(200, 150, 1000, 700);

        Assert.Equal(window, WindowPlacement.Fit(window, Screen));
    }

    [Fact]
    public void A_window_partly_off_the_screen_stays_as_long_as_its_title_bar_can_be_reached()
    {
        var window = new WindowBounds(1500, 900, 1000, 700);

        Assert.Equal(window, WindowPlacement.Fit(window, Screen));
    }

    [Fact]
    public void A_window_on_a_screen_that_is_gone_comes_back()
    {
        var fitted = WindowPlacement.Fit(new WindowBounds(3000, 200, 1000, 700), Screen);

        Assert.Equal(new WindowBounds(920, 200, 1000, 700), fitted);
    }

    [Fact]
    public void A_title_bar_above_the_screen_comes_back()
    {
        var fitted = WindowPlacement.Fit(new WindowBounds(100, -400, 1000, 700), Screen);

        Assert.Equal(new WindowBounds(100, 0, 1000, 700), fitted);
    }

    [Fact]
    public void A_title_bar_below_the_screen_comes_back()
    {
        var fitted = WindowPlacement.Fit(new WindowBounds(100, 1500, 1000, 700), Screen);

        Assert.Equal(new WindowBounds(100, 340, 1000, 700), fitted);
    }

    [Fact]
    public void A_window_larger_than_a_smaller_screen_shrinks_when_it_must_move()
    {
        var fitted = WindowPlacement.Fit(new WindowBounds(4000, 100, 2500, 1400), Screen);

        Assert.Equal(new WindowBounds(0, 0, 1920, 1040), fitted);
    }

    [Fact]
    public void A_screen_to_the_left_has_negative_positions()
    {
        var left = new WindowBounds(-1920, 0, 1920, 1040);
        var window = new WindowBounds(-1700, 100, 1000, 700);

        Assert.Equal(window, WindowPlacement.Fit(window, left));
    }

    [Fact]
    public void A_task_bar_on_top_moves_the_working_area()
    {
        var fitted = WindowPlacement.Fit(new WindowBounds(100, 0, 1000, 700), new WindowBounds(0, 48, 1920, 1032));

        Assert.Equal(new WindowBounds(100, 48, 1000, 700), fitted);
    }

    [Theory]
    [InlineData(100, 200, 100, 200)]
    [InlineData(-3000, 50, -3000, 50)]
    [InlineData(100, null, null, null)]
    [InlineData(null, 200, null, null)]
    [InlineData(200000, 200, null, null)]
    public void Only_a_whole_position_of_a_sane_size_is_kept(int? x, int? y, int? expectedX, int? expectedY)
    {
        var settings = new AppSettings { WindowX = x, WindowY = y }.Sanitize();

        Assert.Equal((expectedX, expectedY), (settings.WindowX, settings.WindowY));
    }

    [Fact]
    public void A_fresh_installation_leaves_the_place_to_windows()
    {
        var settings = new AppSettings();

        Assert.Null(settings.WindowX);
        Assert.Null(settings.WindowY);
        Assert.False(settings.WindowMaximized);
    }

    [Fact]
    public void The_place_of_the_window_stays_on_this_computer()
        => Assert.DoesNotContain(typeof(Exchange.ExportedSettings).GetProperties(), property => property.Name.StartsWith("Window", StringComparison.Ordinal));

    [Theory]
    [InlineData(WindowShape.Normal, true, false, true)]
    [InlineData(WindowShape.Maximized, false, true, true)]
    [InlineData(WindowShape.Minimized, true, true, true)]
    [InlineData(WindowShape.Minimized, false, false, true)]
    [InlineData(WindowShape.FullScreen, true, true, false)]
    [InlineData(WindowShape.FullScreen, false, false, false)]
    public void What_is_remembered_is_the_normal_window(WindowShape shape, bool before, bool maximized, bool place)
    {
        var settings = new AppSettings { WindowX = 1, WindowY = 2, WindowWidth = 900, WindowHeight = 600, WindowMaximized = before };

        WindowPlacement.Remember(settings, new WindowBounds(10, 20, 1200, 800), shape);

        Assert.Equal(maximized, settings.WindowMaximized);
        Assert.Equal(place ? (10, 20, 1200, 800) : (1, 2, 900, 600), (settings.WindowX, settings.WindowY, settings.WindowWidth, settings.WindowHeight));
    }

    [Fact]
    public void A_place_that_is_not_known_or_not_usable_is_not_remembered()
    {
        var settings = new AppSettings { WindowX = 1, WindowY = 2 };

        WindowPlacement.Remember(settings, null, WindowShape.Normal);
        WindowPlacement.Remember(settings, new WindowBounds(10, 20, 1, 1), WindowShape.Maximized);

        Assert.Equal((1, 2, true), (settings.WindowX, settings.WindowY, settings.WindowMaximized));
    }

    private static readonly WindowBounds Before = new(100, 100, 1000, 700);

    private static readonly WindowBounds[] OneScreen = [new(0, 0, 1920, 1080)];

    private static readonly WindowBounds[] TwoScreens = [new(0, 0, 1920, 1080), new(1920, 0, 2560, 1440)];

    [Theory]
    [InlineData(0, 0, 1920, 1080)]
    [InlineData(0, 0, 1920, 1040)] // eine Leiste unten
    [InlineData(72, 27, 1848, 1053)] // Dock links, Leiste oben (Ubuntu)
    [InlineData(-4, -4, 1928, 1048)] // Rahmen über den Rand
    [InlineData(10, 10, 1900, 1060)] // Lücken
    [InlineData(0, 0, 1536, 864)] // gerade noch: vier Fünftel
    public void A_window_that_grew_over_most_of_its_screen_was_maximized(int x, int y, int width, int height)
        => Assert.True(WindowPlacement.WasMaximized(Before, new(x, y, width, height), OneScreen));

    [Theory]
    [InlineData(100, 100, 1000, 700)] // nichts geschah
    [InlineData(300, 250, 1000, 700)] // verschoben
    [InlineData(0, 0, 960, 1080)] // eine Hälfte
    [InlineData(0, 0, 1920, 540)]
    [InlineData(0, 25, 1400, 875)] // gekachelt, ohne zu füllen
    [InlineData(0, 0, 1535, 1080)]
    [InlineData(0, 0, 1920, 863)]
    public void A_window_that_was_only_moved_or_tiled_was_not(int x, int y, int width, int height)
        => Assert.False(WindowPlacement.WasMaximized(Before, new(x, y, width, height), OneScreen));

    /// <summary>Die Arbeitsfläche, die X11 nennt, gilt für alle Bildschirme zusammen und stimmt mit einer Leiste für keinen: Gefragt wird sie nicht.</summary>
    [Theory]
    [InlineData(0, 40, 1920, 1040, true)]
    [InlineData(1920, 0, 2560, 1400, true)]
    [InlineData(1920, 0, 2000, 1440, false)] // nur für den kleinen groß genug
    [InlineData(0, 0, 4480, 1440, true)] // über beide
    public void Each_screen_is_measured_by_itself(int x, int y, int width, int height, bool expected)
        => Assert.Equal(expected, WindowPlacement.WasMaximized(Before, new(x, y, width, height), TwoScreens));

    /// <summary>Füllt ein Fenster den Schirm schon, ist nicht zu sehen, ob etwas geschah – sway meldet es auch dann und tut nichts.</summary>
    [Fact]
    public void A_window_whose_size_stays_was_not_maximized_even_if_it_fills_the_screen()
    {
        Assert.False(WindowPlacement.WasMaximized(OneScreen[0], OneScreen[0], OneScreen));
        Assert.False(WindowPlacement.WasMaximized(new(0, 25, 1920, 1055), new(0, 0, 1920, 1055), OneScreen));
        Assert.True(WindowPlacement.WasMaximized(new(0, 0, 1920, 1040), new(0, 0, 1920, 1080), OneScreen));
    }

    [Fact]
    public void Without_a_screen_nothing_counts()
        => Assert.False(WindowPlacement.WasMaximized(Before, new(0, 0, 1920, 1080), []));

    // Ein Terminal, aus der Leiste gezogen: Der Zeiger liegt in der Titelzeile seines Fensters, nahe der linken Ecke.
    [Fact]
    public void A_terminal_pulled_out_stands_under_the_pointer_as_large_as_its_window_was()
    {
        Assert.Equal(new WindowBounds(380, 280, 980, 620), WindowPlacement.AtPointer(500, 300, null));
        Assert.Equal(new WindowBounds(-120, -20, 700, 500), WindowPlacement.AtPointer(0, 0, new WindowBounds(40, 40, 700, 500)));
    }
}
