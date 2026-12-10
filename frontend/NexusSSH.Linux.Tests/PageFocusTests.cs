using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using NexusSSH.Core.Terminals;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Die Zusage: Hat die Seite in Avalonia nicht den Fokus, steht ein Dialog über ihrem Fenster oder schließt es, erreicht sie
/// keine Taste (<see cref="PageFocus"/>). GTK und der X-Server sind hier nachgespielt; was sie sollen, steht der Reihe nach da.
/// </summary>
public sealed class PageFocusTests
{
    private sealed class Stage : IDisposable, IKeyGate, IFocusMover
    {
        public Stage(bool show = true, bool gate = true)
        {
            Panel.Children.Add(Field);
            Panel.Children.Add(Page);
            Window = new Window { Title = "first", Content = Panel };
            Focus = new PageFocus(Page, window => Started(window), Errors.Add);
            Focus.TitleChanged += title => Log.Add("title " + title);
            if (gate)
            {
                Focus.SetGate(this);
            }

            if (show)
            {
                Window.Show();
                Run();
            }

            Log.Clear();
        }

        public StackPanel Panel { get; } = new();

        public TextBox Field { get; } = new();

        public Border Page { get; } = new() { Focusable = true, Width = 100, Height = 100 };

        public Window Window { get; }

        public PageFocus Focus { get; }

        public List<string> Log { get; } = [];

        public List<Exception> Errors { get; } = [];

        public bool StaysIn { get; set; }

        public bool Open { get; private set; }

        public bool MouseLocked { get; private set; }

        public uint Xid => 7;

        public bool KeysAllowed
        {
            set
            {
                if (Open != value)
                {
                    Log.Add(value ? "gate open" : "gate shut");
                }

                Open = value;
            }
        }

        private IFocusMover? Started(Window window)
        {
            Log.Add("mover " + window.Title);
            return this;
        }

        void IKeyGate.Lock(bool locked)
        {
            if (MouseLocked != locked)
            {
                Log.Add(locked ? "mouse locked" : "mouse free");
            }

            MouseLocked = locked;
        }

        void IKeyGate.Activate(bool active) => Log.Add(active ? "active" : "inactive");

        public event Action<FocusPlace, bool>? PlaceChanged;

        void IFocusMover.SetPage(uint page) => Log.Add("page " + page);

        void IFocusMover.Wish(FocusWish wish) => Log.Add("wish " + wish);

        void IFocusMover.Lock(bool locked) => Log.Add(locked ? "lock" : "unlock");

        void IFocusMover.Renew() => Log.Add("renew");

        bool IFocusMover.WaitUntilOut(TimeSpan longest)
        {
            Log.Add(longest == PageFocus.LeaveWait ? "wait" : "wait " + longest);
            return !StaysIn;
        }

        void IDisposable.Dispose() => Log.Add("mover gone");

        public void At(FocusPlace place, bool keys = false)
        {
            PlaceChanged?.Invoke(place, keys);
            Run();
        }

        public List<string> Take()
        {
            Run();
            List<string> taken = [.. Log];
            Log.Clear();
            return taken;
        }

        public void Close()
        {
            Window.Close();
            Run();
        }

        public MessageDialog Ask()
        {
            var dialog = new MessageDialog("title", "text", "yes");
            _ = dialog.ShowDialog<bool>(Window);
            return dialog;
        }

        public static void Run() => Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void The_gate_is_shut_until_the_page_has_the_focus()
    {
        var stage = new Stage(show: false);
        Assert.False(stage.Open);
        stage.Window.Show();
        Assert.Equal(["mover first", "page 7"], stage.Take());

        stage.Page.Focus();
        Assert.Equal(["gate open", "wish Terminal"], stage.Take());

        stage.Field.Focus();
        Assert.Equal(["gate shut", "wish App"], stage.Take());
        stage.Close();
    }

    // Verschwindet das Fenster der Seite, während der Fokus darin liegt, liegt er danach nirgends (sway setzt ihn so), und von
    // dort holt ihn niemand zurück. Noch ist es zu sehen: Avalonia versteckt es erst nach dem nächsten Bild.
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_page_that_is_hidden_gives_the_focus_back_first(bool hidden)
    {
        var stage = new Stage();
        stage.Page.Focus();
        stage.Take();
        if (hidden)
        {
            stage.Panel.IsVisible = false;
        }
        else
        {
            stage.Field.Focus();
        }

        Assert.Equal(hidden ? ["gate shut", "wish App", "wait"] : ["gate shut", "wish App"], stage.Take());
        stage.Close();
    }

    // Das Tor ist zu, aber der Fokus blieb in der Seite: Das geht nicht still vorbei.
    [AvaloniaTheory]
    [InlineData("dialog")]
    [InlineData("hidden")]
    [InlineData("page gone")]
    [InlineData("release")]
    public void A_focus_that_does_not_leave_the_page_in_time_is_logged(string why)
    {
        var stage = new Stage();
        stage.Page.Focus();
        Assert.Empty(stage.Errors);
        stage.StaysIn = true;
        MessageDialog? dialog = null;
        switch (why)
        {
            case "dialog":
                dialog = stage.Ask();
                break;
            case "hidden":
                stage.Panel.IsVisible = false;
                break;
            case "page gone":
                stage.Focus.SetGate(null);
                break;
            default:
                stage.Focus.Release();
                break;
        }

        Stage.Run();
        Assert.False(stage.Open);
        Assert.All(stage.Errors, error => Assert.IsType<TimeoutException>(error));
        Assert.NotEmpty(stage.Errors);
        dialog?.Close(false);
        stage.Close();
    }

    // Das Tor schließt zuerst: Was der Fokus des X-Servers noch macht, darf dauern.
    [AvaloniaFact]
    public void A_dialog_shuts_the_gate_and_takes_the_focus_out_before_it_is_shown()
    {
        var stage = new Stage();
        stage.Page.Focus();
        stage.Take();
        var dialog = new MessageDialog("title", "text", "yes");
        List<string>? before = null;
        dialog.Opened += (_, _) => before = [.. stage.Log];
        _ = dialog.ShowDialog<bool>(stage.Window);

        Assert.Equal(["gate shut", "mouse locked", "lock", "wait"], before!.Take(4));
        Assert.False(stage.Open);
        Assert.Empty(stage.Errors);

        dialog.Close(false);
        Stage.Run();
        Assert.False(stage.MouseLocked);
        Assert.Contains("unlock", stage.Take());
        stage.Close();
    }

    [AvaloniaFact]
    public void Under_a_dialog_the_page_gets_no_key_even_if_avalonia_gives_it_the_focus()
    {
        var stage = new Stage();
        var dialog = stage.Ask();
        Assert.False(stage.Focus.CanTakeFocus);

        stage.Page.RaiseEvent(new FocusChangedEventArgs(InputElement.GotFocusEvent));
        Stage.Run();
        Assert.Contains("wish Terminal", stage.Take());
        Assert.False(stage.Open);
        Assert.True(stage.MouseLocked);

        // Erst, wenn er zu ist.
        dialog.Close(false);
        Stage.Run();
        Assert.True(stage.Focus.CanTakeFocus);
        Assert.True(stage.Open);
        stage.Close();
    }

    [AvaloniaFact]
    public void Any_window_over_it_locks_not_only_a_dialog()
    {
        var stage = new Stage();
        stage.Page.Focus();
        var other = new Window();
        other.Show(stage.Window);
        Assert.False(stage.Open);
        other.Close();
        Stage.Run();
        Assert.False(stage.MouseLocked);
        stage.Close();
    }

    [AvaloniaFact]
    public void A_dialog_over_another_window_locks_nothing_here()
    {
        var stage = new Stage();
        var other = new Window();
        other.Show();
        stage.Page.Focus();
        stage.Take();
        var dialog = new MessageDialog("title", "text", "yes");
        _ = dialog.ShowDialog<bool>(other);
        Stage.Run();

        Assert.DoesNotContain("lock", stage.Take());
        Assert.False(stage.MouseLocked);
        dialog.Close(false);
        other.Close();
        stage.Close();
    }

    [AvaloniaFact]
    public void A_page_that_comes_while_a_dialog_is_open_is_locked_at_once()
    {
        var stage = new Stage(gate: false);
        stage.Page.Focus();
        var dialog = stage.Ask();
        stage.Take();

        stage.Focus.SetGate(stage);

        Assert.False(stage.Open);
        Assert.True(stage.MouseLocked);
        dialog.Close(false);
        stage.Close();
    }

    [AvaloniaFact]
    public void A_page_that_comes_while_it_has_the_focus_gets_the_keys()
    {
        var stage = new Stage(gate: false);
        stage.Page.Focus();
        stage.Take();

        stage.Focus.SetGate(stage);

        Assert.Equal(["gate open", "page 7"], stage.Take());
        stage.Close();
    }

    [AvaloniaFact]
    public void A_page_that_goes_gets_no_key_and_gives_the_focus_back_first()
    {
        var stage = new Stage();
        stage.Page.Focus();
        stage.Take();

        stage.Focus.SetGate(null);

        Assert.Equal(["gate shut", "wish App", "wait", "page 0"], stage.Take());
        stage.Close();
    }

    [AvaloniaFact]
    public void The_window_closes_and_the_page_gets_no_key_any_more()
    {
        var stage = new Stage();
        stage.Page.Focus();
        stage.Take();

        stage.Focus.Release();
        Assert.Equal("gate shut", stage.Log[0]);
        Assert.Equal("mover gone", stage.Log[^1]);
        Assert.Contains("wait", stage.Log);
        Assert.False(stage.Focus.CanTakeFocus);
        stage.Take();

        stage.Field.Focus();
        stage.Page.Focus();
        stage.Focus.SetGate(stage);
        Stage.Run();
        Assert.False(stage.Open);
        stage.Focus.Release();
        stage.Close();
        Assert.False(stage.Open);
    }

    [AvaloniaFact]
    public void Taken_out_of_the_window_it_gets_no_key()
    {
        var stage = new Stage();
        stage.Page.Focus();
        stage.Take();

        stage.Panel.Children.Remove(stage.Page);
        Stage.Run();

        Assert.False(stage.Open);
        Assert.Contains("mover gone", stage.Take());

        // In einem anderen Fenster beginnt es von vorn.
        var other = new Window { Title = "second", Content = stage.Page };
        other.Show();
        stage.Take();
        stage.Page.Focus();
        Assert.Equal(["gate open", "wish Terminal"], stage.Take());
        other.Close();
        Assert.False(stage.Open);
        stage.Close();
    }

    [AvaloniaFact]
    public void Put_into_a_window_with_a_dialog_it_is_locked_at_once()
    {
        var stage = new Stage();
        var other = new Window { Title = "second" };
        other.Show();
        var dialog = new MessageDialog("title", "text", "yes");
        _ = dialog.ShowDialog<bool>(other);
        stage.Panel.Children.Remove(stage.Page);
        Stage.Run();
        stage.Take();

        other.Content = stage.Page;
        Stage.Run();

        Assert.True(stage.MouseLocked);
        Assert.Contains("lock", stage.Take());
        stage.Page.RaiseEvent(new FocusChangedEventArgs(InputElement.GotFocusEvent));
        Assert.False(stage.Open);
        dialog.Close(false);
        other.Close();
        stage.Close();
    }

    [AvaloniaFact]
    public void Taken_out_of_a_window_with_a_dialog_it_is_free()
    {
        var stage = new Stage();
        var dialog = stage.Ask();
        Assert.True(stage.MouseLocked);
        stage.Panel.Children.Remove(stage.Page);
        Stage.Run();
        Assert.False(stage.MouseLocked);

        var other = new Window { Title = "second", Content = stage.Page };
        other.Show();
        stage.Page.RaiseEvent(new FocusChangedEventArgs(InputElement.GotFocusEvent));
        Assert.True(stage.Open);
        other.Close();
        dialog.Close(false);
        stage.Close();
    }

    [AvaloniaFact]
    public void Once_released_it_follows_no_other_window()
    {
        var stage = new Stage();
        stage.Focus.Release();
        stage.Panel.Children.Remove(stage.Page);
        Stage.Run();
        stage.Take();

        var other = new Window { Title = "second", Content = stage.Page };
        other.Show();
        Assert.Empty(stage.Take());
        other.Close();
        stage.Close();
    }

    [AvaloniaFact]
    public void Where_the_focus_is_says_whether_the_page_is_active()
    {
        var stage = new Stage();
        stage.At(FocusPlace.Page, keys: true);
        stage.At(FocusPlace.Page, keys: false);
        stage.At(FocusPlace.Foreign, keys: true);
        stage.At(FocusPlace.App, keys: true);

        Assert.Equal(["active", "inactive", "inactive", "inactive"], stage.Take());
        stage.Close();
    }

    // Unter sway hält Avalonia sein Fenster nie für aktiv und gibt den Fokus nach einem Dialog niemandem zurück.
    [AvaloniaTheory]
    [InlineData(FocusPlace.App, true)]
    [InlineData(FocusPlace.Foreign, false)]
    [InlineData(FocusPlace.None, false)]
    public void After_a_dialog_the_page_gets_the_focus_back_that_it_had(FocusPlace place, bool back)
    {
        var stage = new Stage();
        stage.Page.Focus();
        var dialog = stage.Ask();
        Stage.Run();
        CloseForNobody(stage, dialog);

        stage.At(place);

        Assert.Equal(back, stage.Page.IsFocused);
        Assert.Equal(back, stage.Open);
        stage.Close();
    }

    [AvaloniaFact]
    public void A_page_that_did_not_have_the_focus_does_not_get_it_after_a_dialog()
    {
        var stage = new Stage();
        stage.Field.Focus();
        var dialog = stage.Ask();
        Stage.Run();
        dialog.Close(false);
        Stage.Run();
        Clear(stage);

        stage.At(FocusPlace.App);

        Assert.False(stage.Page.IsFocused);
        stage.Close();
    }

    [AvaloniaFact]
    public void Who_got_the_focus_meanwhile_keeps_it()
    {
        var stage = new Stage();
        stage.Page.Focus();
        var dialog = stage.Ask();
        Stage.Run();
        dialog.Close(false);
        Stage.Run();
        stage.Field.Focus();

        stage.At(FocusPlace.App);

        Assert.True(stage.Field.IsFocused);
        Assert.False(stage.Open);
        stage.Close();
    }

    // Nach dem Dialog tat der Benutzer etwas anderes; der Anspruch von vorher ist damit verbraucht.
    [AvaloniaFact]
    public void What_was_before_the_dialog_counts_until_the_next_wish_after_it()
    {
        var stage = new Stage();
        stage.Page.Focus();
        var dialog = stage.Ask();
        Stage.Run();
        dialog.Close(false);
        Stage.Run();
        stage.Page.Focus();
        stage.Field.Focus();
        Clear(stage);

        stage.At(FocusPlace.App);

        Assert.False(stage.Page.IsFocused);
        Assert.False(stage.Open);
        stage.Close();
    }

    [AvaloniaFact]
    public void The_focus_comes_back_once_and_not_while_the_dialog_is_open()
    {
        var stage = new Stage();
        stage.Page.Focus();
        var dialog = stage.Ask();
        Stage.Run();
        stage.At(FocusPlace.App);
        Assert.False(stage.Open);
        Assert.False(stage.Page.IsFocused && stage.Open);

        CloseForNobody(stage, dialog);
        stage.At(FocusPlace.App);
        Assert.True(stage.Page.IsFocused);

        Clear(stage);
        stage.At(FocusPlace.App);
        Assert.False(stage.Page.IsFocused);
        stage.Close();
    }

    // --- Eine Reihe von Dialogen ---

    [AvaloniaFact]
    public void Between_two_dialogs_the_gate_does_not_open_for_one_moment()
    {
        var stage = new Stage();
        stage.Page.Focus();
        Assert.True(stage.Open);
        using (WindowLock.Hold(stage.Window))
        {
            Assert.False(stage.Open);
            Assert.True(stage.MouseLocked);
            Assert.Equal(["gate shut", "mouse locked", "lock", "wait"], stage.Take().Where(entry => entry is not ("wish Terminal" or "renew" or "gate open")));
            for (var i = 0; i < 3; i++)
            {
                var dialog = stage.Ask();
                Stage.Run();
                dialog.Close(false);
                Stage.Run();
                stage.At(FocusPlace.App);
                stage.Page.Focus();
                stage.Focus.Focus(FocusRequest.Asked);
                Stage.Run();
                Assert.False(stage.Open);
            }

            Assert.DoesNotContain("gate open", stage.Take());
        }

        Stage.Run();
        Assert.True(stage.Open);
        Assert.False(stage.MouseLocked);
        stage.Close();
    }

    [AvaloniaFact]
    public void After_a_row_of_dialogs_the_page_has_the_focus_again_although_it_came_back_earlier()
    {
        var stage = new Stage();
        stage.Page.Focus();
        var hold = WindowLock.Hold(stage.Window);
        var dialog = stage.Ask();
        Stage.Run();
        dialog.Close(false);
        Stage.Run();

        // Der Fokus des X-Servers ist schon wieder im Fenster, und Avalonia hat ihn niemandem gegeben (sway).
        Clear(stage);
        stage.At(FocusPlace.App);
        Assert.False(stage.Page.IsFocused);
        Assert.True(stage.Focus.ExpectsFocus);

        hold.Dispose();
        Stage.Run();
        Assert.True(stage.Page.IsFocused);
        Assert.True(stage.Open);
        Assert.False(stage.Focus.ExpectsFocus);
        stage.Close();
    }

    [AvaloniaFact]
    public void After_a_row_of_dialogs_the_page_takes_the_focus_from_nobody()
    {
        var stage = new Stage();
        stage.Field.Focus();
        var hold = WindowLock.Hold(stage.Window);
        stage.At(FocusPlace.App);
        hold.Dispose();
        Stage.Run();
        Assert.False(stage.Page.IsFocused);

        // Und wer ihn vorher hatte, aber unterdessen nicht mehr will, auch nicht.
        stage.Page.Focus();
        hold = WindowLock.Hold(stage.Window);
        stage.Field.Focus();
        stage.At(FocusPlace.App);
        hold.Dispose();
        Stage.Run();
        Assert.True(stage.Field.IsFocused);
        Assert.False(stage.Open);
        stage.Close();
    }

    [AvaloniaFact]
    public void Two_hold_it_until_both_let_go_and_letting_go_twice_counts_once()
    {
        var window = new Window();
        var other = new Window();
        List<bool> seen = [];
        void Note(Window changed)
        {
            Assert.Same(window, changed);
            seen.Add(WindowLock.IsLocked(changed));
        }

        WindowLock.Changed += Note;
        try
        {
            var (one, two) = (WindowLock.Hold(window), WindowLock.Hold(window));
            Assert.Equal([true], seen);
            Assert.False(WindowLock.IsLocked(other));
            one.Dispose();
            one.Dispose();
            Assert.True(WindowLock.IsLocked(window));
            two.Dispose();
            Assert.False(WindowLock.IsHeld(window));
            Assert.Equal([true, false], seen);
        }
        finally
        {
            WindowLock.Changed -= Note;
        }
    }

    [AvaloniaFact]
    public void The_title_of_the_window_is_the_one_of_the_page()
    {
        var stage = new Stage();
        Assert.Equal("first", stage.Focus.Title);
        stage.Window.Title = "renamed";
        Assert.Equal(["title renamed"], stage.Take());
        stage.Close();
    }

    [AvaloniaFact]
    public void Without_an_x_server_the_gate_still_works()
    {
        var stage = new Stage(show: false);
        var page = new Border { Focusable = true };
        var focus = new PageFocus(page, _ => null);
        focus.SetGate(stage);
        var window = new Window { Content = page };
        window.Show();
        page.Focus();
        Assert.True(stage.Open);
        var dialog = new MessageDialog("title", "text", "yes");
        _ = dialog.ShowDialog<bool>(window);
        Assert.False(stage.Open);
        dialog.Close(false);
        window.Close();
        Assert.False(stage.Open);
    }

    // --- Was die Seite ungefragt nehmen darf ---

    [AvaloniaTheory]
    [InlineData(FocusRequest.Offered, false)]
    [InlineData(FocusRequest.Asked, true)]
    public void Out_of_a_field_the_page_takes_the_focus_only_when_the_user_wants_it(FocusRequest request, bool takes)
    {
        var stage = new Stage();
        stage.Field.Focus();
        Assert.Equal(FocusHolder.Field, stage.Focus.Holder);
        stage.Take();

        stage.Focus.Focus(request);

        Assert.Equal(takes, stage.Page.IsFocused);
        Assert.Equal(takes, stage.Open);
        Assert.Equal(!takes, stage.Field.IsFocused);
        Assert.Equal(takes, stage.Take().Contains("renew"));
        stage.Close();
    }

    // Ein Menü hat unter X11 ein Fenster für sich, und auch darin liegt der Fokus bei jemandem. Das gilt für jeden, der es wissen
    // will (PageFocus.Holder, TerminalHost.HideProblem).
    [AvaloniaFact]
    public void The_window_of_a_menu_is_somebody()
    {
        var popup = (PopupRoot)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PopupRoot));
        GC.SuppressFinalize(popup);

        Assert.False(PageFocus.IsNobody(popup));
        Assert.False(PageFocus.IsNobody(new Button()));
        Assert.True(PageFocus.IsNobody(new Window()));
        Assert.True(PageFocus.IsNobody(null));
    }

    [AvaloniaFact]
    public void Who_holds_the_focus_is_known()
    {
        var button = new Button { Content = "x" };
        var field = new TextBox();
        var popupField = new TextBox();
        var popup = new Popup { Child = popupField, IsLightDismissEnabled = false };
        var page = new Border { Focusable = true };
        var window = new Window { Focusable = true, Content = new StackPanel { Children = { button, field, popup, page } } };
        var focus = new PageFocus(page, _ => null);
        Assert.Equal(FocusHolder.Nobody, focus.Holder);
        window.Show();
        Assert.Equal(FocusHolder.Nobody, focus.Holder);

        window.Focus();
        Assert.Equal(FocusHolder.Nobody, focus.Holder);
        button.Focus();
        Assert.Equal(FocusHolder.Control, focus.Holder);
        field.Focus();
        Assert.Equal(FocusHolder.Field, focus.Holder);
        page.Focus();
        Assert.Equal(FocusHolder.Terminal, focus.Holder);

        // Auch was in einem Fenster für sich liegt, das zu diesem gehört.
        popup.PlacementTarget = button;
        popup.IsOpen = true;
        Stage.Run();
        popupField.Focus();
        Assert.True(popupField.IsFocused);
        Assert.Equal(FocusHolder.Field, focus.Holder);
        popup.IsOpen = false;

        // Und in einem anderen Fenster der App.
        var other = new Window { Content = new TextBox() };
        other.Show();
        Assert.True(((TextBox)other.Content).Focus());
        Assert.Equal(FocusHolder.Field, focus.Holder);
        other.Close();
        window.Close();
    }

    // Wie unter sway: Ein Menü geht auf, das Fenster darunter wird aktiv, und Avalonia gibt den Fokus dem Terminal zurück.
    [AvaloniaFact]
    public void An_open_popup_keeps_the_focus_when_avalonia_gives_it_back()
    {
        var (focus, page, popup, field, window) = Popup();
        page.Focus();

        Assert.True(field.IsFocused);
        Assert.False(page.IsFocused);

        // Ein Klick in das Terminal ist etwas anderes.
        focus.NoteClick();
        page.Focus();
        Assert.True(page.IsFocused);
        popup.IsOpen = false;
        window.Close();
    }

    [AvaloniaFact]
    public void Out_of_an_open_popup_the_user_gets_back()
    {
        var (focus, page, popup, field, window) = Popup();
        focus.Focus(FocusRequest.Offered);
        Assert.True(field.IsFocused);

        focus.Focus(FocusRequest.Asked);
        Assert.True(page.IsFocused);
        popup.IsOpen = false;
        window.Close();
    }

    [AvaloniaFact]
    public void A_click_of_long_ago_does_not_count()
    {
        var (focus, page, popup, field, window) = Popup();
        focus.NoteClick(TimeSpan.FromSeconds(2));
        page.Focus();

        Assert.True(field.IsFocused);
        popup.IsOpen = false;
        window.Close();
    }

    [AvaloniaFact]
    public void A_popup_that_closes_gives_it_back()
    {
        var (_, page, popup, _, window) = Popup();

        popup.IsOpen = false;
        Stage.Run();
        Assert.True(page.IsFocused);

        page.Focus();
        Assert.True(page.IsFocused);
        window.Close();
    }

    // Ein Klick in das Terminal, und gleich darauf geht ein Menü auf: Gibt Avalonia den Fokus dann zurück, war das nicht der
    // Klick, und was jemand in dem Menü tippt, ginge in die Shell.
    [AvaloniaFact]
    public void A_click_before_the_popup_opened_does_not_count()
    {
        var (focus, page, popup, field, window) = Popup(clicked: true);
        page.Focus();
        Assert.True(field.IsFocused);

        // Einer in die Seite, während er offen ist, gilt – bis sie den Fokus wieder hergibt.
        focus.NoteClick();
        page.Focus();
        Assert.True(page.IsFocused);
        field.Focus();
        page.Focus();
        Assert.True(field.IsFocused);
        popup.IsOpen = false;
        window.Close();
    }

    private static (PageFocus Focus, Border Page, Popup Popup, TextBox Field, Window Window) Popup(bool clicked = false)
    {
        var page = new Border { Focusable = true, Width = 50, Height = 50 };
        var field = new TextBox();
        var popup = new Popup { Child = field, IsLightDismissEnabled = false };
        var window = new Window { Content = new StackPanel { Children = { page, popup } } };
        var focus = new PageFocus(page, _ => null);
        window.Show();
        Stage.Run();

        // Was die App einmal gab, gilt nur dieses eine Mal.
        focus.Focus(FocusRequest.Asked);
        Assert.True(page.IsFocused);
        if (clicked)
        {
            focus.NoteClick();
        }

        popup.PlacementTarget = page;
        popup.IsOpen = true;
        Stage.Run();
        field.Focus();
        Assert.True(field.IsFocused);
        return (focus, page, popup, field, window);
    }

    [AvaloniaFact]
    public void Offered_to_nobody_and_to_the_page_itself_it_is_taken()
    {
        var stage = new Stage();
        Clear(stage);
        stage.Focus.Focus(FocusRequest.Offered);
        Assert.True(stage.Page.IsFocused);

        stage.Focus.Focus(FocusRequest.Offered);
        Assert.True(stage.Page.IsFocused);
        stage.Close();
    }

    // Beliebige Folgen: Offen ist das Tor nie, ohne dass die Seite gemeint ist.
    [AvaloniaFact]
    public void Whatever_happens_the_gate_is_open_only_when_the_page_is_meant()
    {
        var random = new Random(8);
        for (var run = 0; run < 12; run++)
        {
            var stage = new Stage();
            List<MessageDialog> dialogs = [];
            var gone = false;
            var opened = 0;
            for (var step = 0; step < 80; step++)
            {
                switch (random.Next(10))
                {
                    case 9:
                        // Ungefragt: Aus dem Feld holt sie ihn nicht.
                        var typing = stage.Field.IsFocused;
                        stage.Focus.Focus(FocusRequest.Offered);
                        Assert.True(!typing || (stage.Field.IsFocused && !stage.Open));
                        break;
                    case 0 or 1:
                        stage.Focus.Focus(FocusRequest.Asked);
                        break;
                    case 2:
                        stage.Field.Focus();
                        break;
                    case 3 when dialogs.Count < 2:
                        dialogs.Add(stage.Ask());
                        break;
                    case 4 or 5 when dialogs.Count > 0:
                        dialogs[^1].Close(false);
                        dialogs.RemoveAt(dialogs.Count - 1);
                        break;
                    case 6:
                        stage.At((FocusPlace)random.Next(5), random.Next(2) == 0);
                        break;
                    case 7 when random.Next(6) == 0:
                        stage.Focus.SetGate(random.Next(2) == 0 ? null : stage);
                        break;
                    case 8 when random.Next(40) == 0:
                        stage.Focus.Release();
                        gone = true;
                        break;
                }

                Check();
                Stage.Run();
                Check();

                void Check()
                {
                    opened += stage.Open ? 1 : 0;
                    Assert.True(
                        !stage.Open || (stage.Page.IsFocused && stage.Window.OwnedWindows.Count == 0 && !gone),
                        $"run {run} step {step}: focused {stage.Page.IsFocused}, dialogs {stage.Window.OwnedWindows.Count}, released {gone}");
                }
            }

            Assert.True(opened > 0);
            foreach (var dialog in dialogs)
            {
                dialog.Close(false);
            }

            stage.Close();
            Assert.False(stage.Open);
        }
    }

    // Wie unter sway: Nach dem Dialog hat den Fokus niemand.
    private static void CloseForNobody(Stage stage, MessageDialog dialog)
    {
        (stage.Page.Focusable, stage.Field.Focusable) = (false, false);
        dialog.Close(false);
        Stage.Run();
        (stage.Page.Focusable, stage.Field.Focusable) = (true, true);
        Assert.False(stage.Page.IsFocused);
        Assert.False(stage.Field.IsFocused);
    }

    // Avalonia hat den Fokus niemandem gegeben.
    private static void Clear(Stage stage)
    {
        stage.Window.FocusManager!.Focus(null);
        Stage.Run();
        Assert.False(stage.Page.IsFocused);
        Assert.False(stage.Field.IsFocused);
    }
}
