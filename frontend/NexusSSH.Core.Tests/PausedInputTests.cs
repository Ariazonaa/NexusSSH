using NexusSSH.Core.Services;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Was eine Rückfrage unter Windows annimmt, die von selbst aufging (<see cref="PausedInput"/>): die Zeitregel von
/// <see cref="InputPause"/>, dazu Tasten, die vor ihr gedrückt wurden, und Klicks, deren Drücken nicht galt.
/// </summary>
public sealed class PausedInputTests
{
    private const int Enter = 13;
    private const int Space = 32;
    private const int Letter = 65;

    private readonly Clock _clock = new();
    private readonly PausedInput _input;

    public PausedInputTests() => _input = new PausedInput(_clock);

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; } = TimeSpan.FromHours(1);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;
    }

    private void Wait(TimeSpan time) => _clock.Now += time;

    // Wer gerade „sudo …“ und Enter ins Terminal tippt, als die Passwortfrage aufgeht, schickt sie nicht ab.
    [Fact]
    public void What_is_typed_on_when_it_appears_does_not_count_until_a_quiet_moment()
    {
        _input.Focused();
        foreach (var key in new[] { Letter, Letter + 1, Enter })
        {
            Wait(TimeSpan.FromMilliseconds(90));
            Assert.True(_input.SwallowsKeyDown(key), $"{key}");
            Assert.True(_input.SwallowsKeyUp(key), $"{key}");
        }

        Wait(InputPause.Quiet);
        Assert.False(_input.SwallowsKeyDown(Enter));
        Assert.False(_input.SwallowsKeyUp(Enter));
    }

    // Die Zeit zählt ab dem Augenblick, in dem die Frage die Tasten bekommt – gebaut kann sie viel früher sein (eine andere stand davor).
    [Fact]
    public void The_pause_begins_when_the_dialog_gets_the_keys()
    {
        Wait(InputPause.Longest);
        _input.Focused();
        Wait(TimeSpan.FromMilliseconds(50));

        Assert.True(_input.SwallowsKeyDown(Enter));
    }

    // Ein Knopf gilt unter Windows als gedrückt, wenn die Leertaste losgelassen wird – auch eine, die vor dem Dialog gedrückt wurde.
    [Fact]
    public void A_key_released_that_was_pressed_before_does_not_press_a_button()
    {
        _input.Focused();
        Wait(InputPause.Quiet);

        Assert.True(_input.SwallowsKeyUp(Space));
        Assert.False(_input.SwallowsKeyDown(Space));
        Assert.False(_input.SwallowsKeyUp(Space));
        Assert.True(_input.SwallowsKeyUp(Space));
    }

    // Klicken löst ein Knopf erst beim Loslassen aus; ob es gilt, entschied sich beim Drücken.
    [Fact]
    public void A_click_whose_press_came_too_early_is_refused()
    {
        _input.Focused();
        Wait(TimeSpan.FromMilliseconds(100));
        Assert.True(_input.SwallowsPress());
        Assert.True(_input.RefusesClick);

        Wait(InputPause.Quiet);
        Assert.False(_input.SwallowsPress());
        Assert.False(_input.RefusesClick);
    }

    // Ein abgelehnter Klick hängt der Eingabetaste danach nicht an.
    [Fact]
    public void A_key_that_counts_after_a_refused_click_presses_its_button()
    {
        _input.Focused();
        Assert.True(_input.SwallowsPress());

        Wait(InputPause.Quiet);
        Assert.False(_input.SwallowsKeyDown(Enter));
        Assert.False(_input.RefusesClick);
    }

    // Der Klick zum abgelehnten Drücken ist mit dem Loslassen vorbei: Danach lehnt nichts mehr ab, auch kein Invoke eines Screenreaders.
    [Fact]
    public void A_refused_click_ends_with_its_release()
    {
        _input.Focused();
        Assert.True(_input.SwallowsPress());
        Assert.True(_input.RefusesClick);
        _input.Released();
        Assert.False(_input.RefusesClick);
    }

    [Fact]
    public void Nothing_is_refused_once_the_pause_is_over()
    {
        _input.Focused();
        Wait(InputPause.Quiet);
        Assert.False(_input.SwallowsKeyDown(Letter));

        for (var i = 0; i < 10; i++)
        {
            Wait(TimeSpan.FromMilliseconds(30));
            Assert.False(_input.SwallowsKeyDown(Letter + i));
            Assert.False(_input.SwallowsPress());
        }
    }

    // Hing die Oberfläche nach dem Öffnen, kommen gestaute Tasten auf einen Schlag. Gezählt wird ab dem Drücken: Dazwischen war keine
    // Ruhe, sie fallen (im Windows-Gast landeten sie vorher im Passwortfeld).
    [Fact]
    public void Keys_held_up_by_a_hanging_interface_still_fall_in_the_pause()
    {
        _input.Focused();
        Wait(TimeSpan.FromMilliseconds(1500));
        // Alle 60 ms eine Taste, gedrückt ab kurz nach dem Öffnen, verarbeitet erst jetzt.
        foreach (var ago in Enumerable.Range(0, 24).Select(step => 1440 - (step * 60)))
        {
            Assert.True(_input.SwallowsKeyDown(Letter, TimeSpan.FromMilliseconds(ago)), $"{ago}");
        }

        Wait(InputPause.Quiet);
        Assert.False(_input.SwallowsKeyDown(Letter));
    }

    // Was vor dem Öffnen gedrückt, aber erst danach verarbeitet wurde, schiebt die Ruhe nicht nach vorn.
    [Fact]
    public void A_key_pressed_before_the_question_does_not_move_the_quiet_back()
    {
        _input.Focused();
        Assert.True(_input.SwallowsKeyDown(Letter, TimeSpan.FromMilliseconds(500)));
        Wait(TimeSpan.FromMilliseconds(150));
        Assert.True(_input.SwallowsKeyDown(Letter + 1));
        Wait(TimeSpan.FromMilliseconds(150));
        Assert.True(_input.SwallowsKeyDown(Letter + 2));

        // Wer nach einer Ruhe tippt, wird gehört, auch wenn die Taste erst etwas später ankommt.
        Wait(InputPause.Quiet + TimeSpan.FromMilliseconds(200));
        Assert.False(_input.SwallowsKeyDown(Letter, TimeSpan.FromMilliseconds(100)));
    }
}
