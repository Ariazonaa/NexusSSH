using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

public sealed class TabMovesTests
{
    // Drei Reiter, 100, 50 und 200 breit, mit 4 dazwischen.
    private static readonly (double, double)[] Tabs = [(10, 100), (114, 50), (168, 200)];

    [Theory]
    [InlineData(0, 60, 0)]
    [InlineData(0, -500, 0)]
    [InlineData(0, 138, 0)]
    [InlineData(0, 140, 1)]
    [InlineData(0, 267, 1)]
    [InlineData(0, 269, 2)]
    [InlineData(0, 5000, 2)]
    [InlineData(1, 140, 1)]
    [InlineData(1, 61, 1)]
    [InlineData(1, 59, 0)]
    [InlineData(1, 269, 2)]
    [InlineData(2, 59, 0)]
    [InlineData(2, 61, 1)]
    [InlineData(2, 138, 1)]
    [InlineData(2, 140, 2)]
    public void A_tab_falls_behind_every_other_whose_middle_lies_left_of_the_pointer(int from, double x, int to)
        => Assert.Equal(to, TabMoves.Target(Tabs, from, x));

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public void A_tab_that_is_gone_falls_nowhere(int from) => Assert.Equal(-1, TabMoves.Target(Tabs, from, 50));

    [Fact]
    public void A_single_tab_stays() => Assert.Equal(0, TabMoves.Target([(0, 50)], 0, 400));

    [Theory]
    [InlineData(4, 0)]
    [InlineData(int.MaxValue, 0)]
    [InlineData(-1, 0)]
    public void Where_the_mark_of_a_dragged_tab_stands_is_the_edge_it_falls_to(int from, int none)
        => Assert.Equal(none, TabMoves.Mark([], from, 0));

    // Vor dem Reiter an der Stelle, wenn er nach links rückt; dahinter, wenn nach rechts; sonst an seiner eigenen Kante.
    [Theory]
    [InlineData(2, 0, 10)]
    [InlineData(2, 1, 114)]
    [InlineData(0, 1, 164)]
    [InlineData(0, 2, 368)]
    [InlineData(1, 1, 114)]
    public void The_mark_stands_at_the_edge_the_tab_will_have(int from, int to, double x)
        => Assert.Equal(x, TabMoves.Mark(Tabs, from, to));

    private enum Zone
    {
        Tabs,
        Find,
        Terminal,
        Bottom,
    }

    [Theory]
    [InlineData("Tabs", 1, "Find")]
    [InlineData("Find", 1, "Terminal")]
    [InlineData("Terminal", 1, "Tabs")]
    [InlineData("Terminal", -1, "Find")]
    [InlineData("Find", -1, "Tabs")]
    [InlineData("Tabs", -1, "Terminal")]
    [InlineData(null, 1, "Terminal")]
    [InlineData(null, -1, "Terminal")]
    [InlineData("Bottom", 1, "Terminal")]
    public void Zones_follow_each_other_in_a_circle(string? current, int delta, string next)
    {
        Zone[] zones = [Zone.Tabs, Zone.Find, Zone.Terminal];

        Assert.Equal(Enum.Parse<Zone>(next), TabMoves.Next(zones, current is null ? null : Enum.Parse<Zone>(current), delta, Zone.Terminal));
    }

    [Fact]
    public void Without_the_wanted_zone_the_first_one_is_next()
    {
        Assert.Equal(Zone.Tabs, TabMoves.Next([Zone.Tabs], null, 1, Zone.Terminal));
        Assert.Equal(Zone.Tabs, TabMoves.Next([Zone.Tabs], Zone.Tabs, -1, Zone.Terminal));
    }

    // Ein Fenster 1000 breit, die Leiste von 0 bis 40.
    [Theory]
    [InlineData(500, 20, false)]
    [InlineData(500, 60, false)]
    [InlineData(500, 140, false)]
    [InlineData(500, 141, true)]
    [InlineData(500, -100, false)]
    [InlineData(500, -101, true)]
    [InlineData(0, 20, false)]
    [InlineData(-1, 20, true)]
    [InlineData(1000, 20, false)]
    [InlineData(1001, 20, true)]
    [InlineData(1500, 400, true)]
    public void A_tab_comes_loose_only_far_from_the_strip(double x, double y, bool far)
        => Assert.Equal(far, TabMoves.IsFarFromStrip(x, y, 1000, 0, 40));
}
