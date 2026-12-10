using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>Wann die Seite den markierten Text (PRIMARY) bekommt.</summary>
public sealed class MiddleClickTests
{
    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; } = TimeSpan.FromMinutes(1);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;
    }

    private readonly Clock _clock = new();
    private readonly MiddleClick _click;

    public MiddleClickTests() => _click = new MiddleClick(_clock);

    [Fact]
    public void Without_a_click_never() => Assert.False(_click.Take());

    [Fact]
    public void After_a_click_once()
    {
        _click.Press(middle: true);
        Assert.True(_click.Take());
        Assert.False(_click.Take());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(999, true)]
    [InlineData(1000, false)]
    [InlineData(60_000, false)]
    public void Only_just_after_it(int milliseconds, bool allowed)
    {
        _click.Press(middle: true);
        _clock.Now += TimeSpan.FromMilliseconds(milliseconds);
        Assert.Equal(allowed, _click.Take());
    }

    [Fact]
    public void Another_button_takes_it_back()
    {
        _click.Press(middle: true);
        _click.Press(middle: false);
        Assert.False(_click.Take());
    }

    [Fact]
    public void Forgotten_is_forgotten()
    {
        _click.Press(middle: true);
        _click.Forget();
        Assert.False(_click.Take());
    }

    [Fact]
    public void The_last_click_counts()
    {
        _click.Press(middle: true);
        _clock.Now += TimeSpan.FromSeconds(5);
        _click.Press(middle: true);
        Assert.True(_click.Take());
    }
}
