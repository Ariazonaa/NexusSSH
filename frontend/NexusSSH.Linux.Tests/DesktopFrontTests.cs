using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using NexusSSH.Core.Services;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Tests;

/// <summary>Dass der Tastaturfokus einem Dialog folgt und danach wieder im Fenster liegt – und keinem anderen Programm genommen wird.</summary>
public sealed class DesktopFrontTests
{
    private sealed class Stage : IWindowSystem, IDisposable
    {
        public Stage()
        {
            Front = new DesktopFront(this, Time);
            Owner.Show();
            Dialog.Show(Owner);
            Dispatcher.UIThread.RunJobs();
        }

        public Clock Time { get; } = new();

        public DesktopFront Front { get; }

        public Window Owner { get; } = new() { Title = "owner" };

        public Window Dialog { get; } = new() { Title = "dialog" };

        public List<string> Calls { get; } = [];

        /// <summary>In welchem Fenster der Fokus liegt; <c>null</c> nirgends, sonst ein fremdes.</summary>
        public object? Focused { get; set; }

        public bool IsManaged { get; set; } = true;

        public bool IsActiveOurs { get; set; }

        public bool IsElsewhere { get; set; }

        /// <summary>Ob der Fenstermanager den Dialog nennt.</summary>
        public bool IsThere { get; set; } = true;

        public bool IsShown(Window window) => IsThere;

        public void ShowAgain(Window window) => Calls.Add("again " + window.Title);

        public FocusSpot Where(Window window) => Focused switch
        {
            null => FocusSpot.Nowhere,
            Window focused => ReferenceEquals(focused, window) ? FocusSpot.Here : FocusSpot.Ours,
            _ => FocusSpot.Foreign,
        };

        public void Focus(Window window) => Calls.Add("focus " + window.Title);

        public void AllowInput(Window window) => Calls.Add("allow " + window.Title);

        public void SetUrgent(Window window, bool urgent) => Calls.Add($"{(urgent ? "urgent" : "calm")} {window.Title}");

        public List<string> Look(double milliseconds = 60)
        {
            Time.Now += TimeSpan.FromMilliseconds(milliseconds);
            Calls.Clear();
            Front.Look();
            return [.. Calls];
        }

        public void Dispose()
        {
            Dialog.Close();
            Owner.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void A_dialog_that_did_not_get_the_focus_gets_it_from_the_window_below()
    {
        using var stage = new Stage { Focused = null };
        stage.Focused = stage.Owner;
        stage.Front.Opened(stage.Dialog, stage.Owner);

        // Erst ist der Fenstermanager dran.
        Assert.Empty(stage.Look());
        Assert.Empty(stage.Look(DialogFocus.Appears.TotalMilliseconds - 61));
        Assert.Equal(["focus dialog"], stage.Look());
        stage.Focused = stage.Dialog;
        Assert.Empty(stage.Look());

        // Auch viel später: ein Klick hinter den Dialog.
        stage.Focused = stage.Owner;
        Assert.Equal(["focus dialog"], stage.Look(60_000));
        Assert.True(stage.Front.IsLooking);
    }

    [AvaloniaFact]
    public void Another_program_keeps_it()
    {
        using var stage = new Stage();
        stage.Focused = stage.Dialog;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        stage.Focused = "other";
        Assert.Empty(stage.Look());

        // Geht dessen Fenster zu und liegt der Fokus dann nirgends, ist es nicht an uns.
        stage.Focused = null;
        Assert.Empty(stage.Look());

        stage.Focused = "other";
        stage.Front.Leaving(stage.Dialog, stage.Owner);
        stage.Calls.Clear();
        stage.Front.Closed(stage.Dialog, stage.Owner);
        Assert.Empty(stage.Calls);
        stage.Focused = null;
        Assert.Empty(stage.Look());
    }

    [AvaloniaFact]
    public void A_focus_that_went_with_the_dialog_comes_back_to_the_window()
    {
        using var stage = new Stage();
        stage.Focused = stage.Dialog;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        stage.Look();
        stage.Front.Leaving(stage.Dialog, stage.Owner);

        // Er geht hinüber, solange es den Dialog noch gibt – und kam nicht an.
        Assert.Equal(["allow owner", "focus owner"], stage.Calls);
        stage.Focused = null;
        stage.Calls.Clear();
        stage.Front.Closed(stage.Dialog, stage.Owner);
        Assert.Equal(["focus owner"], stage.Calls);
        Assert.Equal(["focus owner"], stage.Look());

        stage.Focused = stage.Owner;
        Assert.Empty(stage.Look());

        // Danach ist Ruhe: Wer ihn später fortgibt, tut es selbst.
        stage.Look(DialogFocus.Settles.TotalMilliseconds);
        Assert.False(stage.Front.IsLooking);
        stage.Focused = null;
        Assert.Empty(stage.Look());
    }

    [AvaloniaFact]
    public void A_click_behind_the_dialog_before_it_closes_counts_as_ours()
    {
        using var stage = new Stage();
        stage.Focused = stage.Dialog;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        stage.Focused = stage.Owner;
        stage.Front.Leaving(stage.Dialog, stage.Owner);
        Assert.Equal(["allow owner"], stage.Calls);
        stage.Focused = null;
        stage.Front.Closed(stage.Dialog, stage.Owner);
        Assert.Contains("focus owner", stage.Calls);
    }

    [AvaloniaFact]
    public void Nowhere_for_long_is_where_the_user_put_it()
    {
        using var stage = new Stage();
        stage.Focused = stage.Dialog;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        stage.Look();
        stage.Focused = null;
        Assert.Empty(stage.Look());
        Assert.Equal(["focus dialog"], stage.Look(DialogFocus.Appears.TotalMilliseconds));
        Assert.Empty(stage.Look(DialogFocus.Settles.TotalMilliseconds));
        Assert.Empty(stage.Look());
        Assert.True(stage.Front.IsLooking);

        // sway: ein Klick hinter den Dialog. Aktiv ist dort unser Fenster, und das nimmt den Fokus nicht.
        stage.IsActiveOurs = true;
        Assert.Equal(["focus dialog"], stage.Look());
    }

    // sway: ein Dialog, den niemand sieht. Er bekommt keine Taste.
    [AvaloniaFact]
    public void A_dialog_the_window_manager_does_not_know_is_shown_again_and_gets_no_keys_before()
    {
        using var stage = new Stage { IsThere = false };
        stage.Focused = stage.Owner;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        Assert.Empty(stage.Look());
        Assert.Empty(stage.Look(DialogFocus.Noticed.TotalMilliseconds - 61));
        Assert.Equal(["again dialog"], stage.Look());

        // Dann ist wieder erst der Fenstermanager dran.
        Assert.Empty(stage.Look());
        Assert.Equal(["again dialog"], stage.Look(DialogFocus.Noticed.TotalMilliseconds - 60));

        stage.IsThere = true;
        Assert.Empty(stage.Look());
        Assert.Equal(["focus dialog"], stage.Look(DialogFocus.Appears.TotalMilliseconds));
    }

    [AvaloniaFact]
    public void A_window_manager_that_does_not_list_dialogs_gets_along_with_them_all_the_same()
    {
        using var stage = new Stage { IsThere = false };
        stage.Focused = stage.Owner;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        for (var i = 0; i < 5; i++)
        {
            // Auch wenn lange niemand nachsah, bekommt ihn erst einer, den man sieht.
            Assert.Equal(["again dialog"], stage.Look(DialogFocus.Appears.TotalMilliseconds));
        }

        Assert.Equal(["focus dialog"], stage.Look(DialogFocus.Appears.TotalMilliseconds));

        // Das Fenster darunter wird nicht noch einmal gezeigt, gleich was genannt wird.
        stage.Focused = stage.Dialog;
        stage.Front.Leaving(stage.Dialog, stage.Owner);
        stage.Calls.Clear();
        stage.Front.Closed(stage.Dialog, stage.Owner);
        Assert.Empty(stage.Look(DialogFocus.Appears.TotalMilliseconds));

        // Einmal kann Pech sein: Der nächste wird noch einmal gezeigt. Nach zweien in Folge nennt dieser Fenstermanager eben keine.
        Unlisted(stage, again: true);
        Unlisted(stage, again: false);
        Unlisted(stage, again: false);

        // Bis er doch einen nennt.
        stage.IsThere = true;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        Assert.Equal(["focus dialog"], stage.Look(DialogFocus.Appears.TotalMilliseconds));
        stage.Front.Closed(stage.Dialog, stage.Owner);
        stage.IsThere = false;
        Unlisted(stage, again: true);
    }

    private static void Unlisted(Stage stage, bool again)
    {
        stage.Focused = stage.Owner;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        for (var i = 0; again && i < 5; i++)
        {
            Assert.Equal(["again dialog"], stage.Look(DialogFocus.Appears.TotalMilliseconds));
        }

        Assert.Equal(["focus dialog"], stage.Look(DialogFocus.Appears.TotalMilliseconds));
        stage.Front.Closed(stage.Dialog, stage.Owner);
        stage.Look(DialogFocus.Settles.TotalMilliseconds);
    }

    // sway gäbe einem Fenster, das neu erscheint, den Fokus – auch wenn der Benutzer gerade anderswo tippt.
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_dialog_is_not_shown_again_while_the_user_is_elsewhere(bool compositor)
    {
        using var stage = new Stage { IsThere = false };
        stage.Focused = stage.Owner;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        Assert.Empty(stage.Look());
        (stage.Focused, stage.IsElsewhere) = compositor ? (stage.Owner, true) : ((object)"other", false);
        for (var i = 0; i < 20; i++)
        {
            Assert.Empty(stage.Look(DialogFocus.Appears.TotalMilliseconds));
        }

        // Er kommt zurück: Jetzt erst, und der Fenstermanager hat wieder seine Zeit.
        (stage.Focused, stage.IsElsewhere) = (stage.Owner, false);
        Assert.Empty(stage.Look(DialogFocus.Noticed.TotalMilliseconds - 1));
        Assert.Equal(["again dialog"], stage.Look(1));

        // Geht ein anderes Programm zu und hat den Fokus danach niemand, ist es nicht an uns.
        stage.Focused = "other";
        Assert.Empty(stage.Look());
        (stage.Focused, stage.IsThere) = (null, true);
        Assert.Empty(stage.Look(DialogFocus.Appears.TotalMilliseconds));
    }

    [AvaloniaFact]
    public void After_a_dialog_that_was_never_shown_the_focus_comes_back_to_whom_it_belongs()
    {
        using var stage = new Stage { IsThere = false };
        stage.Focused = "other";
        stage.Front.Opened(stage.Dialog, stage.Owner);
        stage.Focused = stage.Owner;
        Assert.Empty(stage.Look());
        stage.IsThere = true;
        stage.Focused = null;
        Assert.Equal(["focus dialog"], stage.Look(DialogFocus.Appears.TotalMilliseconds));
    }

    [AvaloniaFact]
    public void With_two_dialogs_over_one_window_the_focus_goes_to_the_one_that_stays()
    {
        using var stage = new Stage();
        var sibling = new Window { Title = "sibling" };
        sibling.Show(stage.Owner);
        stage.Focused = stage.Dialog;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        stage.Front.Opened(sibling, stage.Owner);
        stage.Focused = sibling;
        stage.Front.Leaving(sibling, stage.Owner);
        sibling.Close();
        stage.Focused = stage.Owner;
        stage.Front.Closed(sibling, stage.Owner);
        Assert.Equal(["focus dialog"], stage.Look(DialogFocus.Appears.TotalMilliseconds));
    }

    [AvaloniaFact]
    public void The_window_below_takes_keys_again_before_the_dialog_goes()
    {
        using var stage = new Stage();
        stage.Focused = stage.Dialog;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        stage.Calls.Clear();
        stage.Front.Leaving(stage.Dialog, stage.Owner);
        Assert.Equal(["allow owner", "focus owner"], stage.Calls);

        // Hat ihn ein anderes Programm, geht er nirgendwohin.
        stage.Calls.Clear();
        stage.Focused = "other";
        stage.Front.Leaving(stage.Dialog, stage.Owner);
        Assert.Equal(["allow owner"], stage.Calls);
    }

    [AvaloniaFact]
    public void With_two_dialogs_the_focus_belongs_to_the_upper_one_and_then_to_the_lower()
    {
        using var stage = new Stage();
        var upper = new Window { Title = "upper" };
        upper.Show(stage.Dialog);
        stage.Focused = stage.Dialog;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        stage.Front.Opened(upper, stage.Dialog);
        Assert.Equal(["focus upper"], stage.Look(DialogFocus.Appears.TotalMilliseconds));

        stage.Focused = upper;
        stage.Front.Leaving(upper, stage.Dialog);
        upper.Close();
        stage.Focused = stage.Owner;
        stage.Calls.Clear();
        stage.Front.Closed(upper, stage.Dialog);
        Assert.Empty(stage.Calls);
        Assert.Equal(["focus dialog"], stage.Look(DialogFocus.Appears.TotalMilliseconds));
    }

    [AvaloniaFact]
    public void A_dialog_opened_while_another_program_is_in_front_waits_for_the_user()
    {
        using var stage = new Stage();
        stage.Focused = "other";
        stage.Front.Opened(stage.Dialog, stage.Owner);
        stage.Focused = null;
        Assert.Empty(stage.Look(DialogFocus.Appears.TotalMilliseconds));
        stage.Focused = "other";
        Assert.Empty(stage.Look());
        stage.Focused = null;
        Assert.Empty(stage.Look());
        stage.Focused = stage.Owner;
        Assert.Equal(["focus dialog"], stage.Look(DialogFocus.Appears.TotalMilliseconds));
    }

    [AvaloniaTheory]
    [InlineData("here", true, false, true)]
    [InlineData("ours", true, false, true)]
    [InlineData("foreign", true, true, false)]
    [InlineData("nowhere", true, true, true)]
    [InlineData("nowhere", true, false, false)]
    [InlineData("nowhere", false, false, true)]
    public void In_front_is_who_has_the_keys_or_whom_the_window_manager_names(string where, bool managed, bool active, bool expected)
    {
        using var stage = new Stage { IsManaged = managed, IsActiveOurs = active };
        stage.Focused = where switch
        {
            "here" => stage.Owner,
            "ours" => stage.Dialog,
            "foreign" => "other",
            _ => null,
        };
        Assert.Equal(expected, stage.Front.IsInFront(stage.Owner));
    }

    [AvaloniaFact]
    public void A_window_that_is_gone_is_not_looked_after()
    {
        using var stage = new Stage();
        stage.Focused = stage.Dialog;
        stage.Front.Opened(stage.Dialog, stage.Owner);
        stage.Dialog.Close();
        stage.Owner.Close();
        Dispatcher.UIThread.RunJobs();
        stage.Focused = null;
        Assert.Empty(stage.Look());
        Assert.False(stage.Front.IsLooking);
    }

    [AvaloniaFact]
    public void The_compositor_knows_better_than_x()
    {
        using var stage = new Stage();
        stage.Focused = stage.Owner;
        Assert.True(stage.Front.IsInFront(stage.Owner));
        stage.IsElsewhere = true;
        Assert.False(stage.Front.IsInFront(stage.Owner));
    }
}
