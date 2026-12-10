using NexusSSH.Core.Terminals;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Wohin der Tastaturfokus gehört (<see cref="FocusArbiter"/>). Der X-Server, der Fenstermanager und der Benutzer sind hier
/// nachgespielt: Ein Test sagt, wo der Fokus liegt, und sieht nach, was daraus wird.
/// </summary>
public sealed class FocusArbiterTests
{
    private readonly FocusArbiter _arbiter = new();
    private TimeSpan _now = TimeSpan.FromMinutes(5);

    private FocusStep See(FocusPlace place, double after = 0) => Look(place, after).Step;

    private FocusDecision Look(FocusPlace place, double after = 0)
    {
        _now += TimeSpan.FromMilliseconds(after);
        return _arbiter.Decide(place, _now);
    }

    // --- Wohin er gehört ---

    [Theory]
    [InlineData(FocusWish.App, false, FocusPlace.App, FocusStep.Nothing)]
    [InlineData(FocusWish.App, false, FocusPlace.Page, FocusStep.TakeApp)]
    [InlineData(FocusWish.App, false, FocusPlace.Frame, FocusStep.TakeApp)]
    [InlineData(FocusWish.App, false, FocusPlace.Foreign, FocusStep.Nothing)]
    [InlineData(FocusWish.App, false, FocusPlace.None, FocusStep.Nothing)]
    [InlineData(FocusWish.Terminal, false, FocusPlace.App, FocusStep.TakePage)]
    [InlineData(FocusWish.Terminal, false, FocusPlace.Page, FocusStep.Nothing)]
    [InlineData(FocusWish.Terminal, false, FocusPlace.Frame, FocusStep.TakePage)]
    [InlineData(FocusWish.Terminal, false, FocusPlace.Foreign, FocusStep.Nothing)]
    [InlineData(FocusWish.Terminal, false, FocusPlace.None, FocusStep.Nothing)]
    [InlineData(FocusWish.App, true, FocusPlace.App, FocusStep.Nothing)]
    [InlineData(FocusWish.App, true, FocusPlace.Page, FocusStep.TakeApp)]
    [InlineData(FocusWish.App, true, FocusPlace.Frame, FocusStep.TakeApp)]
    [InlineData(FocusWish.App, true, FocusPlace.Foreign, FocusStep.Nothing)]
    [InlineData(FocusWish.App, true, FocusPlace.None, FocusStep.Nothing)]
    [InlineData(FocusWish.Terminal, true, FocusPlace.App, FocusStep.Nothing)]
    [InlineData(FocusWish.Terminal, true, FocusPlace.Page, FocusStep.TakeApp)]
    [InlineData(FocusWish.Terminal, true, FocusPlace.Frame, FocusStep.TakeApp)]
    [InlineData(FocusWish.Terminal, true, FocusPlace.Foreign, FocusStep.Nothing)]
    [InlineData(FocusWish.Terminal, true, FocusPlace.None, FocusStep.Nothing)]
    public void What_is_done_follows_from_the_wish_the_lock_and_the_place(FocusWish wish, bool locked, FocusPlace place, FocusStep step)
    {
        (_arbiter.Wish, _arbiter.IsLocked) = (wish, locked);

        Assert.Equal(step, See(place));
    }

    [Theory]
    [InlineData(FocusWish.App, false, false)]
    [InlineData(FocusWish.App, true, false)]
    [InlineData(FocusWish.Terminal, true, false)]
    [InlineData(FocusWish.Terminal, false, true)]
    public void The_page_takes_keys_only_when_the_terminal_is_wanted_and_nothing_locks_the_window(FocusWish wish, bool locked, bool allowed)
    {
        (_arbiter.Wish, _arbiter.IsLocked) = (wish, locked);

        Assert.Equal(allowed, _arbiter.KeysAllowed);
        Assert.Equal(allowed ? FocusWish.Terminal : FocusWish.App, _arbiter.Wanted);

        // Wo der Fokus liegt, ändert daran nichts.
        foreach (var place in Enum.GetValues<FocusPlace>())
        {
            See(place, 5000);
            Assert.Equal(allowed, _arbiter.KeysAllowed);
        }
    }

    [Fact]
    public void Nothing_is_wanted_at_first_but_the_app()
    {
        Assert.Equal((FocusWish.App, false, false), (_arbiter.Wish, _arbiter.IsLocked, _arbiter.KeysAllowed));
    }

    // --- Nie stehlen ---

    [Theory]
    [InlineData(FocusPlace.Foreign)]
    [InlineData(FocusPlace.None)]
    public void A_focus_that_lies_elsewhere_stays_there(FocusPlace place)
    {
        for (var round = 0; round < 200; round++)
        {
            _arbiter.Wish = round % 2 == 0 ? FocusWish.Terminal : FocusWish.App;
            _arbiter.IsLocked = round % 3 == 0;
            Assert.Equal(new FocusDecision(FocusStep.Nothing), Look(place, round));
        }
    }

    [Fact]
    public void A_click_that_also_brings_the_window_to_the_front_moves_the_focus_when_it_is_there()
    {
        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.Foreign));

        // Jetzt hat der Fenstermanager das Fenster aktiviert.
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App, 15));
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.Page, 3));
    }

    [Fact]
    public void Coming_back_to_the_window_is_no_repair()
    {
        _arbiter.Wish = FocusWish.Terminal;
        for (var round = 0; round < 12; round++)
        {
            Assert.Equal(FocusStep.TakePage, See(FocusPlace.App, 10));
            Assert.Equal(FocusStep.Nothing, See(FocusPlace.Page, 2));
            Assert.Equal(FocusStep.Nothing, See(FocusPlace.Foreign, 2));
        }
    }

    // --- Höchstens ein Wechsel unterwegs ---

    [Fact]
    public void While_a_change_is_underway_there_is_no_second_one()
    {
        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(new FocusDecision(FocusStep.TakePage, FocusArbiter.Underway), Look(FocusPlace.App));
        Assert.Equal(new FocusDecision(FocusStep.Nothing, TimeSpan.FromMilliseconds(150)), Look(FocusPlace.App, 50));
        Assert.Equal(new FocusDecision(FocusStep.Nothing, TimeSpan.FromMilliseconds(1)), Look(FocusPlace.App, 149));
    }

    // Der X-Server verwirft einen Wechsel still, dessen Zeit älter ist als die letzte Änderung (kwin und wlroots setzen mit
    // CurrentTime).
    [Fact]
    public void A_change_that_was_dropped_silently_is_tried_again()
    {
        _arbiter.Wish = FocusWish.Terminal;
        Assert.False(Look(FocusPlace.App).Repair);
        Assert.Equal(new FocusDecision(FocusStep.TakePage, FocusArbiter.RepairUnderway, Repair: true), Look(FocusPlace.App, 200));
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.Page, 5));
    }

    [Fact]
    public void A_change_that_arrived_is_no_longer_underway()
    {
        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App));
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.Page, 5));
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App, 5));
    }

    [Fact]
    public void A_change_that_ended_elsewhere_is_no_longer_underway()
    {
        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App));
        See(FocusPlace.Foreign, 5);
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App, 5));
    }

    // wlroots kennt das Fenster der Seite und setzt den Fokus gleich auf dieses statt auf ihr Fokusfenster. Darauf wird nicht
    // gewartet: Der Wechsel ist angekommen, nur am falschen Ort.
    [Theory]
    [InlineData(FocusPlace.App, FocusPlace.Frame)]
    [InlineData(FocusPlace.Frame, FocusPlace.App)]
    public void A_change_that_ended_at_the_wrong_place_is_corrected_at_once(FocusPlace before, FocusPlace after)
    {
        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(FocusStep.TakePage, See(before));
        Assert.Equal(FocusStep.Nothing, See(before, 1));
        Assert.Equal(FocusStep.TakePage, See(after, 1));
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.Page, 1));
    }

    [Fact]
    public void The_last_wish_counts_not_the_way_there()
    {
        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App));

        // Zurück, bevor der Wechsel ankam: Noch liegt der Fokus richtig.
        _arbiter.Wish = FocusWish.App;
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.App, 1));

        // Jetzt kommt er doch an.
        Assert.Equal(FocusStep.TakeApp, See(FocusPlace.Page, 1));
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.App, 1));
    }

    [Fact]
    public void A_change_the_other_way_does_not_wait_for_the_first()
    {
        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App));
        _arbiter.IsLocked = true;
        Assert.Equal(FocusStep.TakeApp, See(FocusPlace.Page, 1));
        _arbiter.IsLocked = false;
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App, 1));
    }

    // Von dort führen beide Wege fort: Der eine wartet nicht auf den anderen.
    [Fact]
    public void A_change_to_the_app_does_not_wait_for_one_to_the_page_from_the_same_place()
    {
        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.Frame));
        _arbiter.Wish = FocusWish.App;
        Assert.Equal(FocusStep.TakeApp, See(FocusPlace.Frame, 1));
    }

    // --- Was Fenstermanager danach noch tun ---

    // xfwm4 und wlroots halten „zurück zur App“ für einen verlorenen Fokus und setzen ihn verspätet noch einmal aufs Fenster.
    [Fact]
    public void A_late_focus_of_the_window_manager_is_taken_back()
    {
        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App));
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.Page, 2));
        _arbiter.Wish = FocusWish.App;
        Assert.Equal(FocusStep.TakeApp, See(FocusPlace.Page, 5));
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.App, 1));
        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App, 5));
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.Page, 2));

        Assert.Equal(new FocusDecision(FocusStep.TakePage, FocusArbiter.RepairUnderway, Repair: true), Look(FocusPlace.App, 3));
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.Page, 2));
    }

    // wlroots setzt zweimal nacheinander: Der erste Versuch dazwischen ist zu alt, und nichts meldet sich. So lange wie beim
    // ersten Mal wird darauf nicht gewartet – unterdessen käme keine Taste an.
    [Fact]
    public void A_repair_that_was_dropped_is_tried_again_sooner()
    {
        _arbiter.Wish = FocusWish.Terminal;
        See(FocusPlace.App);
        Assert.Equal(new FocusDecision(FocusStep.TakePage, FocusArbiter.RepairUnderway, Repair: true), Look(FocusPlace.Frame, 2));
        Assert.Equal(new FocusDecision(FocusStep.Nothing, TimeSpan.FromMilliseconds(1)), Look(FocusPlace.Frame, 49));
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.Frame, 1));
    }

    // mutter und kwin setzen nichts neu: Nach einem Wechsel ist Ruhe.
    [Theory]
    [InlineData(FocusWish.Terminal, FocusPlace.App, FocusPlace.Page)]
    [InlineData(FocusWish.App, FocusPlace.Page, FocusPlace.App)]
    public void When_nobody_interferes_one_change_is_enough(FocusWish wish, FocusPlace before, FocusPlace after)
    {
        _arbiter.Wish = wish;
        if (wish == FocusWish.App)
        {
            _arbiter.IsLocked = true;
        }

        Assert.NotEqual(FocusStep.Nothing, See(before));
        for (var round = 0; round < 20; round++)
        {
            Assert.Equal(new FocusDecision(FocusStep.Nothing), Look(after, 10));
        }
    }

    [Theory]
    [InlineData(FocusWish.Terminal, FocusPlace.App, FocusPlace.Page)]
    [InlineData(FocusWish.App, FocusPlace.Page, FocusPlace.App)]
    public void After_three_repairs_it_stops_and_says_so_once(FocusWish wish, FocusPlace wrong, FocusPlace right)
    {
        _arbiter.Wish = wish;
        var steps = 0;
        var gaveUp = 0;
        for (var round = 0; round < 40; round++)
        {
            See(right, 2);
            var decision = Look(wrong, 3);
            steps += decision.Step == FocusStep.Nothing ? 0 : 1;
            gaveUp += decision.GaveUp ? 1 : 0;
        }

        // Der eine, den der Wunsch verlangte, und drei Nachbesserungen.
        Assert.Equal(4, steps);
        Assert.Equal(1, gaveUp);
    }

    // Meldet sich danach niemand, läge der Fokus für immer falsch, und die Tastatur wäre tot: Nach der Ruhe sieht jemand noch
    // einmal nach.
    [Fact]
    public void After_giving_up_it_looks_again_when_the_rest_is_over()
    {
        _arbiter.Wish = FocusWish.Terminal;
        FocusDecision decision = default;
        for (var round = 0; round < 10 && !decision.GaveUp; round++)
        {
            See(FocusPlace.Page, 2);
            decision = Look(FocusPlace.App, 3);
        }

        Assert.Equal(new FocusDecision(FocusStep.Nothing, FocusArbiter.FirstRest, GaveUp: true), decision);
        Assert.Equal(new FocusDecision(FocusStep.Nothing, FocusArbiter.FirstRest - TimeSpan.FromMilliseconds(100)), Look(FocusPlace.App, 100));
        Assert.Equal(new FocusDecision(FocusStep.Nothing, TimeSpan.FromMilliseconds(1)), Look(FocusPlace.App, 149));
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App, 1));
        Assert.Equal(new FocusDecision(FocusStep.Nothing), Look(FocusPlace.Page, 1));
    }

    // wlroots setzt nach einem Menü ein paar Mal nacheinander und ist dann still: Kurz warten genügt. Wer gleich weitermacht,
    // streitet wirklich; dem wird länger aus dem Weg gegangen.
    [Theory]
    [InlineData(100, 1000)]
    [InlineData(2900, 1000)]
    [InlineData(3100, 250)]
    public void The_second_rest_soon_after_the_first_is_longer(int later, int rest)
    {
        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(FocusArbiter.FirstRest, Quarrel().Again);

        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App, 250));
        See(FocusPlace.Page, 1);
        See(FocusPlace.Page, Math.Max(0, later - 260));
        _arbiter.Renew();
        Assert.Equal(TimeSpan.FromMilliseconds(rest), Quarrel().Again);

        FocusDecision Quarrel()
        {
            FocusDecision decision = default;
            for (var round = 0; round < 10 && !decision.GaveUp; round++)
            {
                See(FocusPlace.Page, 1);
                decision = Look(FocusPlace.App, 1);
            }

            Assert.True(decision.GaveUp);
            return decision;
        }
    }

    // Auch dann nicht, wenn er unterdessen woanders liegt.
    [Theory]
    [InlineData(FocusPlace.Foreign)]
    [InlineData(FocusPlace.None)]
    public void After_giving_up_it_takes_nothing_from_anyone(FocusPlace elsewhere)
    {
        _arbiter.Wish = FocusWish.Terminal;
        FocusDecision decision = default;
        for (var round = 0; round < 10 && !decision.GaveUp; round++)
        {
            See(FocusPlace.Page, 2);
            decision = Look(FocusPlace.App, 3);
        }

        Assert.Equal(new FocusDecision(FocusStep.Nothing), Look(elsewhere, 1000));
        Assert.Equal(new FocusDecision(FocusStep.Nothing), Look(elsewhere, 1000));
    }

    [Fact]
    public void The_repairs_of_long_ago_do_not_count()
    {
        _arbiter.Wish = FocusWish.Terminal;
        for (var round = 0; round < 30; round++)
        {
            Assert.Equal(FocusStep.TakePage, See(FocusPlace.App, 100));
            See(FocusPlace.Page, 1);
        }
    }

    [Theory]
    [InlineData("wish")]
    [InlineData("lock")]
    [InlineData("asked")]
    [InlineData("away")]
    [InlineData("nowhere")]
    [InlineData("rest")]
    public void Given_up_is_not_for_ever(string why)
    {
        _arbiter.Wish = FocusWish.Terminal;
        for (var round = 0; round < 10; round++)
        {
            See(FocusPlace.Page, 1);
            See(FocusPlace.App, 1);
        }

        Assert.Equal(FocusStep.Nothing, See(FocusPlace.App, 1));
        switch (why)
        {
            case "wish":
                _arbiter.Wish = FocusWish.App;
                _arbiter.Wish = FocusWish.Terminal;
                break;
            case "lock":
                _arbiter.IsLocked = true;
                _arbiter.IsLocked = false;
                break;
            case "asked":
                _arbiter.Renew();
                break;
            case "away":
                See(FocusPlace.Foreign);
                break;
            case "nowhere":
                See(FocusPlace.None);
                break;
            default:
                Assert.Equal(FocusStep.Nothing, See(FocusPlace.App, 200));
                _now += TimeSpan.FromMilliseconds(100);
                break;
        }

        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App, 1));
    }

    [Fact]
    public void The_same_wish_again_is_no_new_one()
    {
        _arbiter.Wish = FocusWish.Terminal;
        for (var round = 0; round < 10; round++)
        {
            (_arbiter.Wish, _arbiter.IsLocked) = (FocusWish.Terminal, false);
            See(FocusPlace.Page, 1);
            See(FocusPlace.App, 1);
        }

        (_arbiter.Wish, _arbiter.IsLocked) = (FocusWish.Terminal, false);
        See(FocusPlace.Page, 1);
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.App, 1));
    }

    // Unter einem Dialog geht es um ein Passwort: Dort hört niemand auf, weil ein anderer nicht aufhört.
    [Fact]
    public void While_the_window_is_locked_the_focus_is_taken_out_however_often_it_comes()
    {
        _arbiter.Wish = FocusWish.Terminal;
        _arbiter.IsLocked = true;
        for (var round = 0; round < 200; round++)
        {
            var decision = Look(round % 2 == 0 ? FocusPlace.Page : FocusPlace.Frame, 1);
            Assert.Equal((FocusStep.TakeApp, false), (decision.Step, decision.GaveUp));
            Assert.Equal(new FocusDecision(FocusStep.Nothing), Look(FocusPlace.App, 1));
        }

        // Danach gilt der Wunsch, und nichts davon bremst ihn.
        _arbiter.IsLocked = false;
        Assert.Equal(FocusStep.TakePage, See(FocusPlace.App, 1));
    }

    [Fact]
    public void Too_many_changes_before_do_not_keep_the_focus_in_a_locked_window()
    {
        for (var round = 0; round < 100; round++)
        {
            _arbiter.Wish = round % 2 == 0 ? FocusWish.Terminal : FocusWish.App;
            See(round % 2 == 0 ? FocusPlace.App : FocusPlace.Page, 1);
        }

        _arbiter.Wish = FocusWish.Terminal;
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.App, 1));
        _arbiter.IsLocked = true;
        Assert.Equal(FocusStep.TakeApp, See(FocusPlace.Page, 1));
    }

    [Fact]
    public void Locked_or_not_one_that_is_underway_is_waited_for()
    {
        _arbiter.IsLocked = true;
        Assert.Equal(new FocusDecision(FocusStep.TakeApp, FocusArbiter.Underway), Look(FocusPlace.Page));
        Assert.Equal(FocusStep.Nothing, See(FocusPlace.Page, 1));
    }

    // Auch wer aufgegeben hat, lässt keine Taste in die Seite, die nicht dorthin gehört.
    [Fact]
    public void Given_up_the_page_still_takes_no_key()
    {
        _arbiter.IsLocked = true;
        _arbiter.Wish = FocusWish.Terminal;
        for (var round = 0; round < 10; round++)
        {
            See(FocusPlace.App, 1);
            See(FocusPlace.Page, 1);
        }

        Assert.Equal(FocusStep.Nothing, See(FocusPlace.Page, 1));
        Assert.False(_arbiter.KeysAllowed);
    }

    // Ohne Fenstermanager meldet Avalonia bei jedem Wechsel ein anderes „aktiv“, und jeder ist ein neuer Wunsch.
    [Fact]
    public void Two_that_never_agree_do_not_change_it_without_end()
    {
        var steps = 0;
        TimeSpan? again = null;
        for (var round = 0; round < 1000; round++)
        {
            _arbiter.Wish = round % 2 == 0 ? FocusWish.Terminal : FocusWish.App;
            var decision = Look(round % 2 == 0 ? FocusPlace.App : FocusPlace.Page, 1);
            steps += decision.Step == FocusStep.Nothing ? 0 : 1;
            again = decision.Again;
        }

        Assert.InRange(steps, 1, 2 * FocusArbiter.MaxStepsPerSecond);
        Assert.NotNull(again);

        // Am Ende gilt doch, was zuletzt gewünscht war.
        _arbiter.Wish = FocusWish.App;
        Assert.Equal(FocusStep.TakeApp, See(FocusPlace.Page, 1001));
    }

    // --- Ein Benutzer, der schnell wechselt ---

    [Theory]
    [InlineData(5)]
    [InlineData(20)]
    [InlineData(50)]
    public void After_a_hundred_quick_changes_the_focus_is_where_it_is_wanted(int apart)
    {
        var place = FocusPlace.App;
        FocusPlace? arriving = null;
        var arrives = TimeSpan.Zero;
        var late = TimeSpan.MaxValue;
        var next = _now;
        var wishes = 0;
        var end = _now + TimeSpan.FromMilliseconds((200 * apart) + 3000);
        while (_now < end)
        {
            if (wishes < 200 && _now >= next)
            {
                wishes++;
                _arbiter.Wish = wishes % 2 == 1 ? FocusWish.Terminal : FocusWish.App;
                next += TimeSpan.FromMilliseconds(apart);
            }

            // Der Wechsel in die Seite braucht 3 ms, der zurück gilt gleich; danach setzt der Fenstermanager nach 8 ms noch
            // einmal auf das Fenster.
            if (arriving is { } target && _now >= arrives)
            {
                (place, arriving) = (target, null);
            }

            if (_now >= late)
            {
                (place, late) = (FocusPlace.App, TimeSpan.MaxValue);
            }

            switch (_arbiter.Decide(place, _now).Step)
            {
                case FocusStep.TakePage:
                    (arriving, arrives) = (FocusPlace.Page, _now + TimeSpan.FromMilliseconds(3));
                    break;
                case FocusStep.TakeApp:
                    (place, late) = (FocusPlace.App, _now + TimeSpan.FromMilliseconds(8));
                    break;
            }

            _now += TimeSpan.FromMilliseconds(1);
        }

        Assert.Equal(200, wishes);
        Assert.Equal((FocusWish.App, FocusPlace.App), (_arbiter.Wanted, place));
    }

    [Fact]
    public void Whatever_happens_the_focus_is_never_taken_from_others_and_keys_never_allowed_without_the_wish()
    {
        var random = new Random(8);
        var places = Enum.GetValues<FocusPlace>();
        for (var round = 0; round < 20_000; round++)
        {
            switch (random.Next(5))
            {
                case 0:
                    _arbiter.Wish = random.Next(2) == 0 ? FocusWish.App : FocusWish.Terminal;
                    break;
                case 1:
                    _arbiter.IsLocked = random.Next(2) == 0;
                    break;
                case 2:
                    _arbiter.Renew();
                    break;
            }

            var place = places[random.Next(places.Length)];
            var decision = Look(place, random.Next(300));
            Assert.Equal(_arbiter is { IsLocked: false, Wish: FocusWish.Terminal }, _arbiter.KeysAllowed);
            if (decision.Step != FocusStep.Nothing)
            {
                Assert.DoesNotContain(place, (FocusPlace[])[FocusPlace.None, FocusPlace.Foreign]);
                Assert.Equal(_arbiter.KeysAllowed ? FocusStep.TakePage : FocusStep.TakeApp, decision.Step);
                Assert.NotEqual(_arbiter.KeysAllowed ? FocusPlace.Page : FocusPlace.App, place);
            }
        }
    }
}
