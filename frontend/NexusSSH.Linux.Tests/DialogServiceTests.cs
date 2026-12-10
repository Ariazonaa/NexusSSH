using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Tests;

internal sealed class Clock : TimeProvider
{
    public TimeSpan Now { get; set; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Now.Ticks;
}

/// <summary>Ein Desktop, der aufschreibt, was ein Dialog von ihm will.</summary>
internal sealed class FakeFront : IDesktopFront
{
    public bool InFront { get; set; } = true;

    public List<string> Calls { get; } = [];

    public Action? OnOpened { get; set; }

    public bool IsInFront(Window window) => InFront;

    /// <summary>Das Fenster, in dem der Tastaturfokus des Bildschirms liegt.</summary>
    public Window? Focused { get; set; }

    public bool HasFocus(Window window) => ReferenceEquals(window, Focused);

    public void Attention(Window window, bool on) => Calls.Add($"{(on ? "attention" : "calm")} {window.Title}");

    public void Opened(Window dialog, Window owner)
    {
        Calls.Add($"opened over {owner.Title}");
        OnOpened?.Invoke();
    }

    public void Leaving(Window dialog, Window owner) => Calls.Add($"leaving {owner.Title}");

    public void Closed(Window dialog, Window owner) => Calls.Add($"closed over {owner.Title}");
}

/// <summary>Ein Fenster mit einem Dienst für Dialoge, bedient mit Tasten.</summary>
internal sealed class DialogStage : IDisposable
{
    private readonly List<Window> _windows = [];

    public DialogStage(bool show = true)
    {
        L.Init(AppLanguage.English, SystemKind.Linux);
        Service = new DialogService(Front, Time);
        Window = Add("main", show);
    }

    public FakeFront Front { get; } = new();

    public Clock Time { get; } = new();

    public DialogService Service { get; }

    public Window Window { get; }

    public TextBox Field { get; } = new();

    public AppDialog? Dialog => Service.Current;

    public T Shown<T>() where T : AppDialog => Assert.IsType<T>(Dialog);

    public Window Add(string title, bool show = true)
    {
        var window = new Window { Title = title, Content = _windows.Count == 0 ? Field : null };
        _windows.Add(window);
        Service.Attach(window);
        if (show)
        {
            window.Show();
            Run();
        }

        return window;
    }

    public static void Run() => Dispatcher.UIThread.RunJobs();

    /// <summary>Die Pause zu Beginn ist vorbei.</summary>
    public AppDialog Ready()
    {
        // Der nächste in der Reihe kommt über einen anderen Thread.
        Until(() => Dialog is not null);
        Time.Now += InputPause.Quiet;
        return Dialog!;
    }

    public void Key(Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        var dialog = Dialog!;
        dialog.KeyPress(key, modifiers, PhysicalKey.None, null);
        if (dialog.IsVisible)
        {
            dialog.KeyRelease(key, modifiers, PhysicalKey.None, null);
        }

        Run();
    }

    public void Type(string text)
    {
        Dialog!.KeyTextInput(text);
        Run();
    }

    public T Find<T>(string name) where T : Control => Dialog!.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    public void Click(string button)
    {
        var dialog = Dialog!;
        dialog.UpdateLayout();
        var control = Find<Control>(button);
        var at = control.TranslatePoint(new Avalonia.Point(control.Bounds.Width / 2, control.Bounds.Height / 2), dialog)!.Value;
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        dialog.MouseMove(at);
        dialog.MouseDown(at, MouseButton.Left);
        dialog.MouseUp(at, MouseButton.Left);
        Run();
    }

    public static ConnectionPrompt.HostKey Key(string host = "server.example", bool changed = false, Task? settled = null, string algorithm = "ssh-ed25519")
        => new(host, 2222, algorithm, "SHA256:abcdef", changed, changed ? "/home/a/known_hosts" : null, changed ? 4 : null, _ => { }, changed ? "SHA256:before" : null) { Settled = settled ?? Task.CompletedTask };

    public static ConnectionPrompt.Secret Password(int attempt = 1, bool canSave = true, string? notKept = null, Task? settled = null, string host = "server.example")
        => new(SecretKind.Password, "ubuntu", host, null, null, null, [new SecretField("", false)], canSave, attempt, _ => { }, notKept) { Settled = settled ?? Task.CompletedTask };

    public static ConnectionPrompt.Secret Questions(string? name, string? instructions, params SecretField[] fields)
        => new(SecretKind.KeyboardInteractive, "ubuntu", "server.example", null, name, instructions, fields, false, 1, _ => { });

    public Task<bool> Ask(ConnectionPrompt.HostKey prompt, CancellationToken cancellation = default)
    {
        var asked = Service.ConfirmHostKeyAsync(prompt, cancellation);
        Run();
        return asked;
    }

    public Task<SecretAnswer?> Ask(ConnectionPrompt.Secret prompt, CancellationToken cancellation = default)
    {
        var asked = Service.AskSecretAsync(prompt, cancellation);
        Run();
        return asked;
    }

    /// <summary>Manches kommt auf einem anderen Thread zurück, bevor es hier weitergeht.</summary>
    public static void Until(Func<bool> done)
    {
        for (var i = 0; i < 400 && !done(); i++)
        {
            Run();
            Thread.Sleep(5);
        }

        Assert.True(done());
    }

    public static T Result<T>(Task<T> task)
    {
        Until(() => task.IsCompleted);
        Assert.True(task.IsCompletedSuccessfully, $"{task.Status} {task.Exception}");
        return task.Result;
    }

    public void Dispose()
    {
        Service.End();
        foreach (var window in _windows)
        {
            window.Close();
        }

        Run();
    }
}

/// <summary>Die Warteschlange der Dialoge: einer nach dem anderen, nie gegen den Willen des Benutzers, und im Zweifel die sichere Antwort.</summary>
public sealed class DialogServiceTests
{
    [AvaloniaFact]
    public void One_after_the_other_in_the_order_they_were_asked()
    {
        using var stage = new DialogStage();
        var first = stage.Ask(DialogStage.Key("one.example"));
        var second = stage.Ask(DialogStage.Password(host: "two.example"));
        var third = stage.Ask(DialogStage.Key("three.example"));

        Assert.Equal("one.example:2222", stage.Find<SelectableTextBlock>("ServerText").Text);
        Assert.Single(stage.Window.OwnedWindows);
        stage.Ready();
        stage.Key(Key.Escape);
        Assert.False(DialogStage.Result(first));

        stage.Ready();
        Assert.Equal("Password for ubuntu@two.example", stage.Find<TextBlock>("Intro").Text);
        Assert.Single(stage.Window.OwnedWindows);
        stage.Type("geheim");
        stage.Key(Key.Enter);
        Assert.Equal(["geheim"], DialogStage.Result(second)!.Values);

        stage.Ready();
        Assert.Equal("three.example:2222", stage.Find<SelectableTextBlock>("ServerText").Text);
        stage.Click("AcceptButton");
        Assert.True(DialogStage.Result(third));
        Assert.Empty(stage.Window.OwnedWindows);
        Assert.Null(stage.Dialog);
    }

    [AvaloniaFact]
    public void Closing_a_dialog_is_no_answer_and_no_answer_is_no()
    {
        using var stage = new DialogStage();
        var key = stage.Ask(DialogStage.Key());
        stage.Dialog!.Close();
        Assert.False(DialogStage.Result(key));

        var secret = stage.Ask(DialogStage.Password());
        stage.Ready();
        stage.Type("geheim");
        stage.Dialog!.Close();
        Assert.Null(DialogStage.Result(secret));

        var question = stage.Service.ConfirmAsync("title", "text", "yes");
        DialogStage.Run();
        stage.Dialog!.Close();
        Assert.False(DialogStage.Result(question));
    }

    [AvaloniaFact]
    public void A_question_whose_connection_ends_closes_and_one_that_waits_never_opens()
    {
        using var stage = new DialogStage();
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var open = stage.Ask(DialogStage.Password(), first.Token);
        var waiting = stage.Ask(DialogStage.Password(), second.Token);

        second.Cancel();
        DialogStage.Until(() => waiting.IsCanceled);
        Assert.Single(stage.Window.OwnedWindows);

        first.Cancel();
        DialogStage.Until(() => open.IsCanceled);
        Assert.Empty(stage.Window.OwnedWindows);
        Assert.False(WindowLock.IsLocked(stage.Window));
    }

    [AvaloniaFact]
    public void A_question_that_is_already_void_is_never_shown()
    {
        using var stage = new DialogStage();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var asked = stage.Ask(DialogStage.Key(), cancelled.Token);
        DialogStage.Until(() => asked.IsCanceled);
        Assert.Empty(stage.Front.Calls);
        Assert.False(WindowLock.IsLocked(stage.Window));
    }

    [AvaloniaFact]
    public void An_answer_that_comes_together_with_the_end_does_not_count()
    {
        using var stage = new DialogStage();
        using var end = new CancellationTokenSource();
        var asked = stage.Ask(DialogStage.Key(), end.Token);
        stage.Ready();

        // Der Klick beendet die Verbindung selbst (ein anderer Reiter derselben Sitzung), bevor die Antwort ankommt.
        stage.Find<Button>("AcceptButton").Click += (_, _) => end.Cancel();
        stage.Click("AcceptButton");
        DialogStage.Until(() => asked.IsCanceled);
    }

    // --- Kein Vordergrund ---

    [AvaloniaFact]
    public void Behind_another_program_nothing_opens_until_the_user_comes()
    {
        using var stage = new DialogStage();
        stage.Front.InFront = false;
        var asked = stage.Ask(DialogStage.Password());
        stage.Service.Look();
        DialogStage.Run();

        Assert.Null(stage.Dialog);
        Assert.Empty(stage.Window.OwnedWindows);
        Assert.Equal(["attention main"], stage.Front.Calls);
        Assert.False(asked.IsCompleted);

        // Gesperrt ist das Fenster schon: Kommt der Benutzer, gilt keine Taste mehr dem Terminal.
        Assert.True(WindowLock.IsLocked(stage.Window));

        stage.Front.InFront = true;
        stage.Service.Look();
        DialogStage.Run();
        Assert.NotNull(stage.Dialog);
        Assert.Equal(["attention main", "calm main", "opened over main"], stage.Front.Calls);
    }

    [AvaloniaFact]
    public void Who_clicks_or_types_in_the_window_is_there_whatever_the_window_manager_says()
    {
        using var stage = new DialogStage();
        stage.Front.InFront = false;
        _ = stage.Ask(DialogStage.Password());
        stage.Window.MouseDown(new Avalonia.Point(5, 5), MouseButton.Left);
        DialogStage.Run();
        Assert.NotNull(stage.Dialog);
        stage.Dialog!.Close();
        DialogStage.Run();

        _ = stage.Ask(DialogStage.Password());
        Assert.Null(stage.Dialog);
        stage.Window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.None, null);
        DialogStage.Run();
        Assert.NotNull(stage.Dialog);
    }

    [AvaloniaFact]
    public void A_question_that_waits_in_the_background_is_withdrawn_and_the_attention_with_it()
    {
        using var stage = new DialogStage();
        stage.Front.InFront = false;
        using var end = new CancellationTokenSource();
        var asked = stage.Ask(DialogStage.Password(), end.Token);
        end.Cancel();
        DialogStage.Until(() => asked.IsCanceled);
        Assert.Equal(["attention main", "calm main"], stage.Front.Calls);
        Assert.False(WindowLock.IsLocked(stage.Window));

        // Und die nächste kommt dran.
        stage.Front.InFront = true;
        _ = stage.Ask(DialogStage.Key());
        Assert.NotNull(stage.Dialog);
    }

    // --- Fenster ---

    [AvaloniaFact]
    public void Without_a_window_a_question_waits_for_one()
    {
        using var stage = new DialogStage(show: false);
        var asked = stage.Ask(DialogStage.Key());
        Assert.Null(stage.Dialog);

        stage.Window.Show();
        DialogStage.Run();
        Assert.NotNull(stage.Dialog);
        stage.Ready();
        stage.Click("AcceptButton");
        Assert.True(DialogStage.Result(asked));
    }

    [AvaloniaFact]
    public void A_question_appears_in_the_window_used_last()
    {
        using var stage = new DialogStage();
        var second = stage.Add("second");
        _ = stage.Ask(DialogStage.Key());
        Assert.Same(second, stage.Dialog!.Owner);
        stage.Dialog.Close();
        stage.Window.Activate();
        DialogStage.Run();

        _ = stage.Ask(DialogStage.Key());
        Assert.Same(stage.Window, stage.Dialog!.Owner);
    }

    [AvaloniaFact]
    public void When_its_window_closes_the_question_moves_to_another()
    {
        using var stage = new DialogStage();
        var second = stage.Add("second");
        var asked = stage.Ask(DialogStage.Password());
        var before = stage.Dialog;
        Assert.Same(second, before!.Owner);

        second.Close();
        DialogStage.Run();
        Assert.False(asked.IsCompleted);
        Assert.NotSame(before, stage.Dialog);
        Assert.Same(stage.Window, stage.Dialog!.Owner);
        Assert.True(WindowLock.IsHeld(stage.Window));
        Assert.False(WindowLock.IsHeld(second));

        stage.Ready();
        stage.Type("geheim");
        stage.Key(Key.Enter);
        Assert.Equal(["geheim"], DialogStage.Result(asked)!.Values);
    }

    // Steht das Terminal einer Sitzung in einem eigenen Fenster und ist der Benutzer dort, fragt sie dort. Sonst fragt sie, wo zuletzt
    // gearbeitet wurde: Über einem minimierten Fenster sähe niemand die Frage, und ein Dialog sperrt alle Fenster – die App wirkte erstarrt.
    // Gesperrt ist das Fenster ihres Terminals so oder so. Geht es zu, zieht die Frage um, samt der Sperre.
    [AvaloniaFact]
    public void A_session_with_a_window_of_its_own_asks_there_while_the_user_is_there()
    {
        using var stage = new DialogStage();
        var own = stage.Add("own");
        stage.Window.Activate();
        DialogStage.Run();
        stage.Service.SessionWindow = id => id == "s1" ? own : null;
        own.WindowState = WindowState.Minimized;
        DialogStage.Run();

        var asked = stage.Ask(DialogStage.Key() with { SessionId = "s1" });
        Assert.Same(stage.Window, stage.Dialog!.Owner);
        Assert.True(WindowLock.IsHeld(own));
        Assert.True(WindowLock.IsHeld(stage.Window));
        stage.Dialog.Close();
        DialogStage.Run();
        Assert.False(DialogStage.Result(asked));
        Assert.False(WindowLock.IsHeld(own));

        // Nicht minimiert, aber der Benutzer ist woanders (andere Arbeitsfläche, im Hintergrund): ebenso.
        own.WindowState = WindowState.Normal;
        stage.Window.Activate();
        DialogStage.Run();
        asked = stage.Ask(DialogStage.Key() with { SessionId = "s1" });
        Assert.Same(stage.Window, stage.Dialog!.Owner);
        Assert.True(WindowLock.IsHeld(own));
        stage.Dialog.Close();
        DialogStage.Run();
        Assert.False(DialogStage.Result(asked));

        // Der Benutzer ist im eigenen Fenster: Dort geht die Frage auf, und das Hauptfenster bleibt frei.
        own.WindowState = WindowState.Normal;
        stage.Front.Focused = own;
        DialogStage.Run();
        asked = stage.Ask(DialogStage.Key() with { SessionId = "s1" });
        Assert.Same(own, stage.Dialog!.Owner);
        Assert.False(WindowLock.IsHeld(stage.Window));
        own.Close();
        DialogStage.Run();
        Assert.False(asked.IsCompleted);
        Assert.Same(stage.Window, stage.Dialog!.Owner);
        Assert.True(WindowLock.IsHeld(stage.Window));

        stage.Ready();
        stage.Click("AcceptButton");
        Assert.True(DialogStage.Result(asked));
    }

    // Auf den Host-Schlüssel kann das Passwort folgen: Bis dahin bleibt gesperrt, wo das Terminal der Sitzung steht – auch wenn es umzieht.
    [AvaloniaFact]
    public void Between_two_questions_the_lock_follows_the_terminal_of_the_session()
    {
        using var stage = new DialogStage();
        var own = stage.Add("own");
        Window where = own;
        stage.Service.SessionWindow = id => id == "s1" ? where : null;
        stage.Front.Focused = own;
        var settled = new TaskCompletionSource();
        var asked = stage.Ask(DialogStage.Key(settled: settled.Task) with { SessionId = "s1" });
        Assert.Same(own, stage.Dialog!.Owner);
        stage.Ready();
        stage.Click("AcceptButton");
        Assert.True(DialogStage.Result(asked));
        Assert.True(WindowLock.IsHeld(own));
        Assert.False(WindowLock.IsHeld(stage.Window));

        // Zurückgeholt: Das Hauptfenster ist gesperrt, das eigene frei.
        where = stage.Window;
        stage.Service.Follow("s1");
        Assert.True(WindowLock.IsHeld(stage.Window));
        Assert.False(WindowLock.IsHeld(own));

        // Wieder gelöst.
        where = own;
        stage.Service.Follow("s1");
        Assert.True(WindowLock.IsHeld(own));
        Assert.False(WindowLock.IsHeld(stage.Window));

        // Das Fenster geht zu: Die Sperre bleibt nicht mit ihm verschwunden, sie steht im nächsten.
        own.Close();
        DialogStage.Run();
        Assert.True(WindowLock.IsHeld(stage.Window));

        settled.SetResult();
        DialogStage.Until(() => !WindowLock.IsHeld(stage.Window));
    }

    [AvaloniaFact]
    public void When_the_last_window_closes_the_question_waits_and_the_end_answers_it()
    {
        using var stage = new DialogStage();
        var asked = stage.Ask(DialogStage.Key());
        stage.Window.Close();
        DialogStage.Run();
        Assert.False(asked.IsCompleted);
        Assert.Null(stage.Dialog);
        Assert.False(WindowLock.IsHeld(stage.Window));

        stage.Service.End();
        Assert.False(DialogStage.Result(asked));
    }

    [AvaloniaFact]
    public void The_end_of_the_app_answers_what_is_open_what_waits_and_what_comes_later()
    {
        using var stage = new DialogStage();
        var open = stage.Ask(DialogStage.Key());
        var waiting = stage.Ask(DialogStage.Password());
        var question = stage.Service.ConfirmAsync("title", "text", "yes");

        // Gleich, nicht erst später: Der Thread der Oberfläche läuft vielleicht nicht mehr.
        var dialog = stage.Dialog!;
        stage.Service.End();
        Assert.False(dialog.IsVisible);
        Assert.False(DialogStage.Result(open));
        Assert.Null(DialogStage.Result(waiting));
        Assert.False(DialogStage.Result(question));
        Assert.False(DialogStage.Result(stage.Ask(DialogStage.Key())));
        Assert.Null(DialogStage.Result(stage.Ask(DialogStage.Password())));
        Assert.Empty(stage.Window.OwnedWindows);
        Assert.False(WindowLock.IsLocked(stage.Window));
    }

    [AvaloniaFact]
    public void The_end_lets_go_of_a_window_that_a_sign_in_still_holds()
    {
        using var stage = new DialogStage();
        _ = stage.Ask(DialogStage.Key(settled: new TaskCompletionSource().Task));
        stage.Ready();
        stage.Click("AcceptButton");
        Assert.True(WindowLock.IsHeld(stage.Window));
        stage.Service.End();
        Assert.False(WindowLock.IsHeld(stage.Window));
    }

    [AvaloniaFact]
    public void The_end_answers_a_question_that_waits_behind_another_program()
    {
        using var stage = new DialogStage();
        stage.Front.InFront = false;
        var asked = stage.Ask(DialogStage.Key());
        stage.Service.End();
        Assert.False(DialogStage.Result(asked));
    }

    [AvaloniaFact]
    public void What_must_be_asked_now_is_asked_over_the_open_dialog()
    {
        using var stage = new DialogStage();
        var secret = stage.Ask(DialogStage.Password());
        stage.Ready();
        stage.Type("ge");
        var below = stage.Dialog;

        var close = stage.Service.ConfirmNowAsync(stage.Window, "Quit?", "text", "Quit");
        DialogStage.Run();
        Assert.NotSame(below, stage.Dialog);
        Assert.Same(below, stage.Dialog!.Owner);
        stage.Key(Key.Escape);
        Assert.False(DialogStage.Result(close));

        // Darunter steht noch, was getippt war.
        Assert.Same(below, stage.Dialog);
        stage.Type("heim");
        stage.Key(Key.Enter);
        Assert.Equal(["geheim"], DialogStage.Result(secret)!.Values);

        var over = stage.Service.ConfirmNowAsync(stage.Window, "Quit?", "text", "Quit");
        DialogStage.Run();
        Assert.Same(stage.Window, stage.Dialog!.Owner);
        stage.Click("ConfirmButton");
        Assert.True(DialogStage.Result(over));
    }

    [AvaloniaFact]
    public void The_desktop_hears_of_every_dialog_before_it_goes_and_after()
    {
        using var stage = new DialogStage();
        var asked = stage.Service.AskTextAsync(stage.Window, "Rename", "Name", "old", "Rename");
        DialogStage.Run();
        stage.Type("new");
        stage.Key(Key.Enter);
        Assert.Equal("new", DialogStage.Result(asked));
        Assert.Equal(["opened over main", "leaving main", "closed over main"], stage.Front.Calls);
    }

    // --- Die Sperre über eine Reihe ---

    [AvaloniaFact]
    public void Between_two_dialogs_the_window_stays_locked()
    {
        using var stage = new DialogStage();
        var settled = new TaskCompletionSource();
        List<bool> seen = [];
        void Note(Window window) => seen.Add(WindowLock.IsLocked(window));
        WindowLock.Changed += Note;
        try
        {
            var key = stage.Ask(DialogStage.Key(settled: settled.Task));
            stage.Ready();
            stage.Click("AcceptButton");
            Assert.True(DialogStage.Result(key));
            Assert.Empty(stage.Window.OwnedWindows);
            Assert.True(WindowLock.IsLocked(stage.Window));

            var wrong = stage.Ask(DialogStage.Password(settled: settled.Task));
            stage.Ready();
            stage.Key(Key.Enter);
            Assert.NotNull(DialogStage.Result(wrong));
            Assert.True(WindowLock.IsLocked(stage.Window));

            var right = stage.Ask(DialogStage.Password(2, settled: settled.Task));
            stage.Ready();
            stage.Key(Key.Enter);
            Assert.NotNull(DialogStage.Result(right));
            Assert.True(WindowLock.IsLocked(stage.Window));
            Assert.DoesNotContain(false, seen);

            settled.SetResult();
            DialogStage.Run();
            Assert.False(WindowLock.IsLocked(stage.Window));
            Assert.Single(seen, false);
        }
        finally
        {
            WindowLock.Changed -= Note;
        }
    }

    [AvaloniaFact]
    public void Two_connections_hold_it_until_both_are_through()
    {
        using var stage = new DialogStage();
        var (one, two) = (new TaskCompletionSource(), new TaskCompletionSource());
        _ = stage.Ask(DialogStage.Key("one.example", settled: one.Task));
        _ = stage.Ask(DialogStage.Key("two.example", settled: two.Task));
        stage.Ready();
        stage.Click("AcceptButton");
        stage.Ready();
        stage.Click("AcceptButton");
        Assert.Null(stage.Dialog);

        one.SetResult();
        DialogStage.Run();
        Assert.True(WindowLock.IsLocked(stage.Window));
        two.SetResult();
        DialogStage.Run();
        Assert.False(WindowLock.IsLocked(stage.Window));
    }

    [AvaloniaFact]
    public void The_user_can_have_the_window_back_but_not_from_under_a_question()
    {
        using var stage = new DialogStage();
        var settled = new TaskCompletionSource();
        _ = stage.Ask(DialogStage.Key(settled: settled.Task));
        Assert.False(stage.Service.LetGo(stage.Window));
        Assert.True(WindowLock.IsHeld(stage.Window));

        stage.Ready();
        stage.Click("AcceptButton");
        Assert.True(WindowLock.IsHeld(stage.Window));
        Assert.True(stage.Service.LetGo(stage.Window));
        Assert.False(WindowLock.IsLocked(stage.Window));

        // Fragt sie danach doch noch, gilt die Sperre wieder; ihr Ende hebt nichts doppelt auf.
        _ = stage.Ask(DialogStage.Password(settled: settled.Task));
        Assert.True(WindowLock.IsHeld(stage.Window));
        settled.SetResult();
        DialogStage.Run();
        Assert.True(WindowLock.IsHeld(stage.Window));
        stage.Ready();
        stage.Key(Key.Escape);
        Assert.False(WindowLock.IsLocked(stage.Window));
    }

    [AvaloniaFact]
    public void Who_waits_for_the_next_question_is_told()
    {
        using var stage = new DialogStage();
        List<string?> told = [];
        stage.Service.Waiting += (_, target) => told.Add(target);
        var settled = new TaskCompletionSource();
        _ = stage.Ask(DialogStage.Key(settled: settled.Task));
        Assert.All(told, Assert.Null);

        stage.Ready();
        stage.Click("AcceptButton");
        Assert.Equal("server.example:2222", told[^1]);
        _ = stage.Ask(DialogStage.Password(settled: settled.Task));
        Assert.Null(told[^1]);
        stage.Ready();
        stage.Key(Key.Enter);
        Assert.NotNull(told[^1]);
        settled.SetResult();
        DialogStage.Run();
        Assert.Null(told[^1]);
    }

    [AvaloniaFact]
    public void A_window_that_closes_passes_its_lock_on_to_the_next()
    {
        using var stage = new DialogStage();
        var second = stage.Add("second");
        var settled = new TaskCompletionSource();
        _ = stage.Ask(DialogStage.Key(settled: settled.Task));
        stage.Ready();
        stage.Click("AcceptButton");
        Assert.True(WindowLock.IsHeld(second));
        second.Close();
        DialogStage.Run();
        Assert.False(WindowLock.IsHeld(second));

        // Die nächste Frage ginge dort auf, und was jemand vorher tippt, gälte ihr.
        Assert.True(WindowLock.IsHeld(stage.Window));
        settled.SetResult();
        DialogStage.Run();
        Assert.False(WindowLock.IsHeld(stage.Window));
    }

    // --- Die erste Taste ---

    [AvaloniaFact]
    public void Who_is_typing_when_the_question_appears_sends_nothing_to_the_server()
    {
        using var stage = new DialogStage();
        var asked = stage.Ask(DialogStage.Password());
        foreach (var letter in "sudopasswort")
        {
            stage.Time.Now += TimeSpan.FromMilliseconds(90);
            stage.Type(letter.ToString());
        }

        stage.Time.Now += TimeSpan.FromMilliseconds(90);
        stage.Key(Key.Enter);
        Assert.False(asked.IsCompleted);
        Assert.Equal(string.Empty, stage.Dialog!.GetVisualDescendants().OfType<TextBox>().Single().Text ?? string.Empty);

        stage.Time.Now += InputPause.Quiet;
        stage.Type("geheim");
        stage.Key(Key.Enter);
        Assert.Equal(["geheim"], DialogStage.Result(asked)!.Values);
    }

    [AvaloniaFact]
    public void A_dialog_that_gets_the_keys_late_begins_its_pause_then()
    {
        using var stage = new DialogStage();
        var other = stage.Add("other");
        var asked = stage.Ask(DialogStage.Password());
        other.Activate();
        DialogStage.Run();
        stage.Time.Now += InputPause.Longest;
        stage.Dialog!.Activate();
        DialogStage.Run();
        Assert.True(stage.Dialog.IsActive);
        stage.Time.Now += TimeSpan.FromMilliseconds(100);
        stage.Type("passwort");
        stage.Key(Key.Enter);
        Assert.False(asked.IsCompleted);
        stage.Ready();
        stage.Type("geheim");
        stage.Key(Key.Enter);
        Assert.Equal(["geheim"], DialogStage.Result(asked)!.Values);
    }

    [AvaloniaFact]
    public void A_click_or_escape_meant_for_what_was_there_before_does_not_count()
    {
        using var stage = new DialogStage();
        var asked = stage.Ask(DialogStage.Key());
        stage.Click("AcceptButton");
        Assert.False(asked.IsCompleted);
        stage.Key(Key.Escape);
        Assert.False(asked.IsCompleted);
        stage.Key(Key.Space);
        Assert.False(asked.IsCompleted);

        stage.Ready();
        stage.Click("AcceptButton");
        Assert.True(DialogStage.Result(asked));
    }

    [AvaloniaFact]
    public void What_the_user_asked_for_himself_takes_the_first_key()
    {
        using var stage = new DialogStage();
        var asked = stage.Service.AskTextAsync(stage.Window, "Rename", "Name", "old", "Rename");
        DialogStage.Run();
        stage.Type("n");
        stage.Key(Key.Enter);
        Assert.Equal("n", DialogStage.Result(asked));
    }

    // --- Ohne Ende fragen ---

    [AvaloniaFact]
    public void A_server_that_keeps_withdrawing_its_question_is_declined_without_a_dialog()
    {
        using var stage = new DialogStage();
        for (var i = 0; i < PromptLimit.MaxWithdrawn; i++)
        {
            using var end = new CancellationTokenSource();
            var asked = stage.Ask(DialogStage.Password() with { Withdrawn = end.Token }, end.Token);
            Assert.NotNull(stage.Dialog);
            end.Cancel();
            DialogStage.Until(() => asked.IsCanceled);
        }

        var refused = stage.Ask(DialogStage.Password());
        DialogStage.Until(() => refused.IsFaulted);
        Assert.Null(stage.Dialog);
        Assert.IsType<PromptRefusedException>(refused.Exception?.InnerException);
        Assert.False(WindowLock.IsLocked(stage.Window));

        // Ein anderer Server darf fragen, und nach einer Weile auch dieser wieder.
        _ = stage.Ask(DialogStage.Password(host: "other.example"));
        Assert.NotNull(stage.Dialog);
        stage.Dialog!.Close();
        DialogStage.Run();
        stage.Time.Now += PromptLimit.Rest;
        _ = stage.Ask(DialogStage.Password());
        Assert.NotNull(stage.Dialog);
    }

    // Ein Tab, den der Benutzer schließt, ist keine Frage, die der Server zurückzog.
    [AvaloniaFact]
    public void Who_closes_the_tab_under_the_question_does_not_bring_the_server_to_be_refused()
    {
        using var stage = new DialogStage();
        for (var i = 0; i < PromptLimit.MaxWithdrawn * 2; i++)
        {
            using var end = new CancellationTokenSource();
            var asked = stage.Ask(DialogStage.Password(), end.Token);
            Assert.NotNull(stage.Dialog);
            end.Cancel();
            DialogStage.Until(() => asked.IsCanceled);
        }
    }

    [AvaloniaFact]
    public void A_question_that_opens_by_itself_takes_no_key_meant_for_the_terminal()
    {
        using var stage = new DialogStage();
        var asked = stage.Service.ConfirmAsync("Overwrite?", "text", "Overwrite");
        DialogStage.Run();
        stage.Click("ConfirmButton");
        stage.Key(Key.Tab);
        stage.Key(Key.Enter);
        Assert.False(asked.IsCompleted);
        stage.Ready();
        stage.Click("ConfirmButton");
        Assert.True(DialogStage.Result(asked));
    }

    [AvaloniaFact]
    public void A_confirmation_the_user_asked_for_himself_takes_the_first_click()
    {
        using var stage = new DialogStage();
        var asked = stage.Service.ConfirmDirectAsync("Discard?", "text", "Discard");
        DialogStage.Run();
        stage.Click("ConfirmButton");
        Assert.True(DialogStage.Result(asked));
    }

    // Ausschlüsse und Abgleich fragen erst nach einem langen Lauf (Suchen, Vergleichen): Wer da tippt, meint nicht sie.
    [AvaloniaTheory]
    [InlineData("excludes")]
    [InlineData("sync")]
    public void A_question_after_a_long_run_takes_no_click_or_key_meant_for_something_else(string which)
    {
        using var stage = new DialogStage();
        Task<object?> asked = which == "excludes"
            ? Boxed(stage.Service.AskExcludesAsync(stage.Window, new TransferExcludes(["*.log"]), _ => Task.FromResult<IReadOnlyList<ExcludedItem>>([new("*.log", "/srv/a.log", false)])))
            : Boxed(stage.Service.ConfirmSyncAsync(stage.Window, new SyncPlan(SyncDirection.Upload, "/home/anna/site", "/srv/site", [new("index.html", 10, true, "/home/anna/site/index.html", "/srv/site/index.html")], 0, [])));
        DialogStage.Until(() => stage.Dialog is not null);
        stage.Click("FirstButton");
        stage.Key(Key.Enter);
        Assert.False(asked.IsCompleted);

        stage.Ready();
        stage.Click("FirstButton");
        Assert.NotNull(DialogStage.Result(asked));

        static async Task<object?> Boxed<T>(Task<T> task) => await task;
    }

    // --- Wenn unterwegs etwas wirft ---

    [AvaloniaTheory]
    [InlineData("lock")]
    [InlineData("waiting")]
    [InlineData("opened")]
    public void Whatever_throws_leaves_no_dialog_and_no_window_held(string where)
    {
        using var stage = new DialogStage();
        var broken = true;
        Action<Window> onLock = _ => Throw("lock");
        WindowLock.Changed += onLock;
        stage.Service.Waiting += (_, _) => Throw("waiting");
        stage.Front.OnOpened = () => Throw("opened");
        try
        {
            var asked = stage.Ask(DialogStage.Password());
            DialogStage.Until(() => asked.IsCompleted);
            Assert.True(asked.IsFaulted);
        }
        finally
        {
            broken = false;
            WindowLock.Changed -= onLock;
        }

        DialogStage.Run();
        Assert.Null(stage.Dialog);
        Assert.Empty(stage.Window.OwnedWindows);
        Assert.False(WindowLock.IsHeld(stage.Window));

        // Und der nächste darf fragen.
        _ = stage.Ask(DialogStage.Password());
        Assert.NotNull(stage.Dialog);

        void Throw(string at)
        {
            if (broken && at == where)
            {
                broken = false;
                throw new InvalidOperationException(at);
            }
        }
    }

    [AvaloniaFact]
    public void Who_declines_does_not_bring_himself_to_be_refused()
    {
        using var stage = new DialogStage();
        for (var i = 0; i < 10; i++)
        {
            var asked = stage.Ask(DialogStage.Password());
            stage.Ready();
            stage.Key(Key.Escape);
            Assert.Null(DialogStage.Result(asked));
        }
    }

    [AvaloniaFact]
    public void More_fields_than_fit_are_declined_without_a_dialog()
    {
        using var stage = new DialogStage();
        var refused = stage.Ask(DialogStage.Questions(null, null, [.. Enumerable.Repeat(new SecretField("?", false), 5000)]));
        DialogStage.Until(() => refused.IsFaulted);
        Assert.Null(stage.Dialog);
        Assert.IsType<PromptRefusedException>(refused.Exception?.InnerException);
        Assert.False(WindowLock.IsLocked(stage.Window));
    }
}
