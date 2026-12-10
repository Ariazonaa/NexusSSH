using NexusSSH.Core.Terminals;

namespace NexusSSH.Core.Tests;

/// <summary>Mit welcher Zeit der Fokus verlangt wird (<see cref="FocusTime"/>), gegen einen nachgespielten X-Server.</summary>
public sealed class FocusTimeTests
{
    /// <summary>Was der X-Server tut: Älter als der letzte Wechsel oder aus der Zukunft gilt nicht, und niemand erfährt es.</summary>
    private sealed class Server
    {
        public uint Now { get; set; } = 1_000_000;

        public string Focus { get; private set; } = "app";

        private uint _last = 900_000;

        public void Set(string window, uint time)
        {
            if (!FocusTime.IsBefore(time, _last) && !FocusTime.IsBefore(Now, time))
            {
                (Focus, _last) = (window, time);
            }
        }
    }

    [Theory]
    [InlineData(5000, null, false, 4900)]
    [InlineData(5000, 4000, false, 4900)]
    [InlineData(5000, 4900, false, 4900)]
    [InlineData(5000, 4950, false, 4950)]
    [InlineData(5000, 5000, false, 5000)]
    [InlineData(5000, 4950, true, 5000)]
    [InlineData(5000, null, true, 5000)]
    public void The_oldest_time_that_still_counts(int now, int? seen, bool asked, int time)
        => Assert.Equal((uint)time, FocusTime.Of((uint)now, (uint?)seen, asked));

    [Theory]
    [InlineData(50u, 4294967290u, false, 4294967290u)]
    [InlineData(50u, 4294967200u, false, 4294967246u)]
    [InlineData(150u, 4294967290u, false, 50u)]
    [InlineData(100u, null, false, 4294967295u)]
    [InlineData(0u, null, true, 4294967295u)]
    public void The_clock_of_the_server_runs_over(uint now, uint? seen, bool asked, uint time)
        => Assert.Equal(time, FocusTime.Of(now, seen, asked));

    // Der Benutzer wechselt das Programm (Taste bei t), und im selben Moment verlangt das Terminal den Fokus. Wie lange der
    // Fenstermanager auch braucht: Am Ende hat ihn das andere Programm, gleich wer zuerst kam.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_window_manager_wins_however_late_it_comes(bool first)
    {
        for (var late = 0u; late < FocusTime.Margin; late++)
        {
            var server = new Server();
            var pressed = server.Now;
            server.Now += late;
            if (first)
            {
                server.Set("other", pressed);
            }

            server.Set("page", FocusTime.Of(server.Now, 950_000, asked: false));
            server.Now++;
            if (!first)
            {
                server.Set("other", pressed);
            }

            Assert.Equal("other", server.Focus);
        }
    }

    // Die Gegenprobe: Mit der Zeit von jetzt stähle es ihn.
    [Fact]
    public void With_the_time_of_now_the_focus_would_be_stolen()
    {
        var server = new Server();
        var pressed = server.Now;
        server.Now += 5;
        server.Set("page", server.Now);
        server.Set("other", pressed);

        Assert.Equal("page", server.Focus);
    }

    // kwin und wlroots setzen mit CurrentTime: Was danach kommt, muss jünger sein als das.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(60)]
    [InlineData(500)]
    public void Right_after_the_window_was_activated_the_change_counts(uint later)
    {
        var server = new Server();
        server.Set("app", server.Now);
        var seen = server.Now;
        server.Now += later;

        server.Set("page", FocusTime.Of(server.Now, seen, asked: false));

        Assert.Equal("page", server.Focus);
    }

    // Ein Klick ins Terminal, während das Feld den Fokus hat: Der Fenstermanager setzt ihn noch einmal auf dasselbe Fenster,
    // und das meldet der Server nicht.
    [Fact]
    public void A_click_counts_although_the_window_manager_set_the_focus_once_more()
    {
        var server = new Server();
        server.Set("app", server.Now);
        server.Now++;

        server.Set("page", FocusTime.Of(server.Now, 950_000, asked: false));
        Assert.Equal("app", server.Focus);
        server.Set("page", FocusTime.Of(server.Now, 950_000, asked: true));
        Assert.Equal("page", server.Focus);
    }

    [Fact]
    public void Quick_changes_one_after_the_other_all_count()
    {
        var server = new Server();
        uint? seen = null;
        for (var round = 0; round < 200; round++)
        {
            server.Now += 5;
            var window = round % 2 == 0 ? "page" : "app";
            server.Set(window, FocusTime.Of(server.Now, seen, asked: false));
            Assert.Equal(window, server.Focus);
            seen = server.Now;
        }
    }
}
