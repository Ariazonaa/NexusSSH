using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Views;

namespace NexusSSH.Linux.Tests;

/// <summary>Das Hauptfenster um die Dialoge herum: was zwischen zweien getippt wird, und wo der Fokus danach liegt.</summary>
public sealed class HoldTests
{
    private static DialogService Dialogs(WindowStage stage) => stage.Test.Dialogs;

    private static AppDialog Open(WindowStage stage, Task settled, bool password = false)
    {
        if (password)
        {
            _ = Dialogs(stage).AskSecretAsync(DialogStage.Password(settled: settled), CancellationToken.None);
        }
        else
        {
            _ = Dialogs(stage).ConfirmHostKeyAsync(DialogStage.Key(settled: settled), CancellationToken.None);
        }

        stage.Run();
        return Dialogs(stage).Current!;
    }

    private static void Close(WindowStage stage)
    {
        Dialogs(stage).Current!.Close();
        stage.Run();
    }

    [AvaloniaFact]
    public void Between_two_dialogs_no_key_does_anything_in_the_window()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shortcut("terminal.find");
        Assert.True(stage.Field.IsFocused);
        var settled = new TaskCompletionSource();
        Open(stage, settled.Task);
        Close(stage);
        Assert.True(WindowLock.IsHeld(stage.Window));

        stage.Field.Focus();
        stage.Type("geheim");
        stage.Key(Key.Enter);
        stage.Key(Key.F6);
        stage.Key(Key.T, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.T);
        Assert.True(string.IsNullOrEmpty(stage.Field.Text));
        Assert.Equal(2, stage.Shell.Sessions.Count);

        // Auch nicht auf einem Reiter: Die Eingabetaste wählte ihn und gäbe dem Terminal den Fokus.
        stage.Tab(0).Focus();
        stage.Key(Key.Enter);
        Assert.Same(stage.Shell.Sessions[1], stage.Shell.ActiveSession);
        Assert.False(stage.TerminalFocused);

        settled.SetResult();
        stage.Run();
        stage.Field.Focus();
        stage.Type("x");
        Assert.Equal("x", stage.Field.Text);
    }

    // Ein Knopf gilt als gedrückt, wenn die Leertaste losgelassen wird – gleich, wo sie gedrückt wurde.
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_space_pressed_for_something_else_presses_no_button(bool afterTheHold)
    {
        using var stage = new WindowStage(tabs: 2);
        var settled = new TaskCompletionSource();
        Open(stage, settled.Task);
        Close(stage);
        stage.Window.ShowHold();
        stage.Run();
        var button = stage.Find<Button>("HoldButton");
        var clicks = 0;
        button.Click += (_, _) => clicks++;
        if (afterTheHold)
        {
            // Gedrückt, solange es gehalten war, und losgelassen danach.
            button = stage.Find<Button>("AddButton");
            button.Click += (_, _) => clicks++;
            button.Focus();
            stage.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            settled.SetResult();
            stage.Run();
            Assert.False(WindowLock.IsHeld(stage.Window));
            button.Focus();
        }
        else
        {
            button.Focus();
        }

        stage.Window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        stage.Run();
        Assert.Equal(0, clicks);
        settled.TrySetResult();
        stage.Run();

        // Danach wieder wie immer.
        button = stage.Find<Button>("AddButton");
        button.Focus();
        var before = clicks;
        button.Click += (_, _) => clicks++;
        stage.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        stage.Window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        Assert.NotEqual(before, clicks);
    }

    // Gedrückt im Fenster, losgelassen im Dialog: Ein späteres Loslassen ohne eigenes Drücken gilt trotzdem nichts.
    [AvaloniaFact]
    public void A_key_released_in_a_dialog_is_not_left_pressed_in_the_window()
    {
        using var stage = new WindowStage();
        var button = stage.Find<Button>("AddButton");
        var clicks = 0;
        button.Click += (_, _) => clicks++;
        button.Focus();
        stage.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        _ = stage.Test.Dialogs.ConfirmInAsync(stage.Window, "t", "x", "ok");
        stage.Run();
        var shown = stage.Test.Dialogs.Current!;
        shown.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        shown.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        shown.Close();
        stage.Run();
        stage.Window.Activate();
        stage.Run();
        button.Focus();
        stage.Window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        Assert.Equal(0, clicks);
    }

    // Auf die Startseite geht der Benutzer selbst: Solange es Sitzungen gibt, rückt der Fokus nicht von allein auf die Reiter.
    [AvaloniaFact]
    public void Going_home_with_sessions_open_moves_nobody_to_the_tabs()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shortcut("terminal.find");
        Assert.True(stage.Field.IsFocused);
        stage.Shell.ActiveSession = null;
        stage.Run();
        Assert.False(stage.Strip.IsKeyboardFocusWithin);
    }

    [AvaloniaFact]
    public void Escape_gives_the_window_back_and_nothing_else_does()
    {
        using var stage = new WindowStage();
        var settled = new TaskCompletionSource();
        Open(stage, settled.Task);
        Close(stage);

        stage.Key(Key.Escape, RawInputModifiers.Shift);
        Assert.True(WindowLock.IsHeld(stage.Window));
        stage.Key(Key.Escape);
        Assert.False(WindowLock.IsHeld(stage.Window));
        settled.SetResult();
        stage.Run();
    }

    [AvaloniaFact]
    public void Why_no_key_arrives_is_shown_after_a_while_with_a_way_out()
    {
        using var stage = new WindowStage();
        var settled = new TaskCompletionSource();
        Open(stage, settled.Task);
        stage.Window.ShowHold();
        Assert.False(stage.Shows("HoldBar"));
        Close(stage);
        Assert.False(stage.Shows("HoldBar"));

        stage.Window.ShowHold();
        stage.Run();
        Assert.True(stage.Shows("HoldBar"));
        Assert.Contains("server.example:2222", stage.Find<TextBlock>("HoldText").Text, StringComparison.Ordinal);

        // Die nächste Frage kommt: Es steht nicht mehr da.
        Open(stage, settled.Task, password: true);
        Assert.False(stage.Shows("HoldBar"));
        Close(stage);
        stage.Window.ShowHold();
        stage.Run();
        stage.Click(stage.Find<Button>("HoldButton"));
        Assert.False(WindowLock.IsHeld(stage.Window));
        Assert.False(stage.Shows("HoldBar"));
        settled.SetResult();
        stage.Run();
    }

    [AvaloniaFact]
    public void The_terminal_takes_no_focus_between_two_dialogs_and_has_it_after_them()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shell.FocusTerminal();
        Assert.True(stage.TerminalFocused);
        var settled = new TaskCompletionSource();
        Open(stage, settled.Task);
        Assert.False(stage.Window.Terminal!.HasTerminalFocus && !WindowLock.IsLocked(stage.Window));
        Close(stage);
        Open(stage, settled.Task, password: true);
        Close(stage);
        settled.SetResult();
        stage.Run();
        Assert.True(stage.TerminalFocused);
    }

    // --- N3: Was den Fokus hatte, verschwindet unter dem Dialog ---

    [AvaloniaFact]
    public void What_disappears_under_a_dialog_leaves_the_focus_on_the_tabs()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Connect(stage.Shell.Sessions[0]);
        stage.Connect(stage.Shell.Sessions[1]).Disconnect();
        stage.Run();
        Assert.True(stage.Find<Button>("ReconnectButton").Focus());
        Open(stage, Task.CompletedTask, password: true);

        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        stage.Run();
        stage.Window.FocusManager!.Focus(null);
        Close(stage);
        stage.Run();

        Assert.Same(stage.Strip.TabOf(stage.Shell.ActiveSession), stage.Focused);
        Assert.False(stage.TerminalFocused);
    }

    // Ist eine Seite oder sind die Einstellungen offen, geht der Fokus nach dem Dialog dorthin. Was darunter ausgeblendet ist, hat ihn nicht,
    // auch wenn er noch darauf liegt.
    [AvaloniaTheory]
    [InlineData("Settings")]
    [InlineData("HelpPage")]
    public void After_a_dialog_the_focus_goes_to_the_open_page_not_to_what_it_hides(string page)
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Connect(stage.Shell.Sessions[0]);
        stage.Connect(stage.Shell.Sessions[1]).Disconnect();
        stage.Run();
        Assert.True(stage.Find<Button>("ReconnectButton").Focus());
        Open(stage, Task.CompletedTask, password: true);

        if (page == "Settings")
        {
            stage.Shell.IsSettingsOpen = true;
        }
        else
        {
            stage.Shell.IsHelpOpen = true;
        }

        stage.Run();
        Close(stage);
        stage.Run();

        var focused = Assert.IsAssignableFrom<Control>(stage.Focused);
        Assert.True(focused.IsEffectivelyVisible, focused.Name ?? focused.GetType().Name);
        Assert.True(stage.Find<Control>(page).IsVisualAncestorOf(focused));
    }

    // „Nur das Terminal“ gibt es keine Reiter: Was sonst dorthin fiele, geht ins Terminal – nach einem Dialog und wenn „Erneut verbinden“ weicht.
    [AvaloniaTheory]
    [InlineData("dialog")]
    [InlineData("reconnect")]
    public void In_terminal_only_the_focus_falls_into_the_terminal_instead_of_the_hidden_tabs(string why)
    {
        using var stage = new WindowStage(tabs: 1);
        var session = stage.Connect(stage.Shell.Sessions[0]);
        stage.Key(Key.F11);
        Assert.True(stage.Shell.IsTerminalOnly);
        if (why == "dialog")
        {
            stage.Window.FocusManager!.Focus(null);
            Open(stage, Task.CompletedTask, password: true);
            Close(stage);
        }
        else
        {
            session.Disconnect();
            stage.Run();
            Assert.True(stage.Shell.IsTerminalOnly);
            Assert.True(stage.Find<Button>("ReconnectButton").Focus());
            session.Reconnect();
        }

        stage.Run();
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void Who_still_has_the_focus_after_a_dialog_keeps_it()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shortcut("terminal.find");
        Open(stage, Task.CompletedTask, password: true);
        Close(stage);
        Assert.True(stage.Field.IsFocused);
    }

    // --- N7: Mit der letzten Sitzung verschwindet, was den Fokus hatte ---

    [AvaloniaTheory]
    [InlineData("find")]
    [InlineData("split")]
    public void With_the_last_session_the_focus_goes_to_the_tabs(string where)
    {
        using var stage = new WindowStage();
        if (where == "find")
        {
            stage.Shortcut("terminal.find");
            Assert.True(stage.Field.IsFocused);
        }
        else
        {
            Assert.True(stage.Find<Button>("SplitButton").Focus());
        }

        stage.Shell.CloseSession(stage.Shell.Sessions[0]);
        stage.Run();
        Assert.Equal("HomeButton", (stage.Focused as Control)?.Name);
    }

    [AvaloniaFact]
    public void Leaving_for_the_start_page_moves_nothing()
    {
        using var stage = new WindowStage(tabs: 2);
        stage.Shell.FocusTerminal();
        stage.Shell.GoHome();
        stage.Run();
        Assert.NotEqual("HomeButton", (stage.Focused as Control)?.Name);
    }

    // --- N1, N2: Ein Menü geht zu ---

    private static MenuFlyout Menu(WindowStage stage, SessionTab tab)
    {
        tab.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = tab });
        stage.Run();
        return stage.Menu!;
    }

    [AvaloniaFact]
    public void A_menu_opened_from_the_terminal_does_not_return_there_when_its_tab_is_gone()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Shell.FocusTerminal();
        Assert.True(stage.TerminalFocused);
        var menu = Menu(stage, stage.Tab(2));

        stage.Shell.CloseSession(stage.Shell.Sessions[2]);
        stage.Run();
        menu.Hide();
        stage.Run();

        Assert.False(stage.TerminalFocused);
        Assert.Same(stage.Strip.TabOf(stage.Shell.ActiveSession), stage.Focused);
    }

    [AvaloniaFact]
    public void A_menu_opened_from_the_terminal_returns_there_while_its_tab_exists()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Shell.FocusTerminal();
        var menu = Menu(stage, stage.Tab(2));
        menu.Hide();
        stage.Run();
        Assert.True(stage.TerminalFocused);
    }

    [AvaloniaFact]
    public void A_menu_whose_place_is_gone_leaves_a_field_alone()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Tab(2).Focus();
        var menu = Menu(stage, stage.Tab(2));
        stage.Shell.CloseSession(stage.Shell.Sessions[2]);
        stage.Shortcut("terminal.find");
        stage.Field.Focus();
        Assert.True(stage.Field.IsFocused);
        menu.Hide();
        stage.Run();
        Assert.True(stage.Field.IsFocused);
    }

    [AvaloniaFact]
    public void A_menu_that_closes_under_a_dialog_moves_nothing()
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Tab(2).Focus();
        var menu = Menu(stage, stage.Tab(2));
        stage.Shell.CloseSession(stage.Shell.Sessions[2]);
        var asked = 0;
        stage.Tab(0).GotFocus += (_, _) => asked++;
        stage.Tab(1).GotFocus += (_, _) => asked++;
        using (WindowLock.Hold(stage.Window))
        {
            menu.Hide();
            stage.Run();
            Assert.Equal(0, asked);
        }
    }

    // --- N5: Das Menü „Teilen“ der Titelleiste ---

    private static void Pick(WindowStage stage, MenuFlyout menu, string id)
    {
        var command = stage.Shell.Commands.Single(entry => entry.Id == id);
        var name = command.Shortcut is { } shortcut ? $"{command.Title}, {shortcut.Display}" : command.Title;
        menu.Items.OfType<MenuItem>().Single(entry => AutomationProperties.GetName(entry) == name).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide();
        stage.Run();
    }

    [AvaloniaFact]
    public void The_split_menu_splits_the_terminal_it_was_opened_for()
    {
        using var stage = new WindowStage(tabs: 3);
        var session = stage.Shell.Sessions[2];
        Assert.Same(session, stage.Shell.ActiveSession);
        stage.Click(stage.Find<Button>("SplitButton"));
        var menu = stage.Menu!;

        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        Pick(stage, menu, "terminal.splitRight");
        Assert.Contains(session, stage.Shell.Layout.Panes);
        Assert.DoesNotContain(stage.Shell.Sessions[0], stage.Shell.Layout.Panes);
    }

    [AvaloniaTheory]
    [InlineData("terminal.splitRight")]
    [InlineData("with")]
    public void The_split_menu_of_a_terminal_that_ended_splits_none(string id)
    {
        using var stage = new WindowStage(tabs: 3);
        stage.Click(stage.Find<Button>("SplitButton"));
        var menu = stage.Menu!;

        stage.Shell.CloseSession(stage.Shell.Sessions[2]);
        stage.Run();
        if (id == "with")
        {
            menu.Items.OfType<MenuItem>().Last().Items.OfType<MenuItem>().First().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
            stage.Run();
        }
        else
        {
            Pick(stage, menu, id);
        }

        Assert.Equal(2, stage.Shell.Sessions.Count);
        Assert.Single(stage.Shell.Layout.Panes);
        Assert.False(stage.TerminalFocused);
    }

    // --- Die Dialoge des Fensters laufen durch denselben Dienst ---

    [AvaloniaFact]
    public void Renaming_and_pasting_ask_one_after_the_other()
    {
        using var stage = new WindowStage();
        var name = stage.Window.AskText("Rename", "Name", "old");
        var paste = stage.Window.Terminal!.Confirm(stage.Window, "Paste?", "text", "Paste");
        stage.Run();
        Assert.IsType<TextDialog>(Dialogs(stage).Current);
        Assert.Single(stage.Window.OwnedWindows);
        Close(stage);
        Assert.Null(name.Result);
        DialogStage.Until(() => Dialogs(stage).Current is MessageDialog);
        Close(stage);
        Assert.False(paste.Result);
    }

    // --- Hinweise vom Start ---

    [AvaloniaFact]
    public void A_notice_of_the_start_is_shown_once_even_after_it_was_closed()
    {
        var notices = new Notices();
        Assert.True(notices.Add("start"));
        Assert.False(notices.Add("start"));
        Assert.Equal(["start"], notices.Items.Select(notice => notice.Text));

        notices.Items[0].DismissCommand.Execute(null);
        Assert.False(notices.Add("start"));
        Assert.Empty(notices.Items);
    }
}
