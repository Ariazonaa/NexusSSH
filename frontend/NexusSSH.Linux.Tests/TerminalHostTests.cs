using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>Eine Seite, die nur aufschreibt, was sie bekommt, und meldet, was der Test will.</summary>
internal sealed class FakeView : ITerminalView
{
    private readonly Border _border = new() { Focusable = true };
    private readonly PageFocus _focus;

    public FakeView() => _focus = new PageFocus(_border, _ => null);

    public Control Control => _border;

    public List<string> Posted { get; } = [];

    public List<string> Calls { get; } = [];

    public bool IsOpen { get; set; }

    public bool CanTakeFocus { get; set; } = true;

    public bool ExpectsFocus => _focus.ExpectsFocus;

    public event Action<string>? Message;

    public event Action<PageFailure>? Failed;

    public void Post(string json)
    {
        if (IsOpen)
        {
            Posted.Add(json);
        }
    }

    public Func<Task<string?>> Selection { get; set; } = () => Task.FromResult<string?>(null);

    public Task<string?> ReadSelectionAsync() => Selection();

    public Task<string?> RunAsync(string script) => Task.FromResult<string?>(null);

    // Wer ihn nehmen darf, entscheidet dieselbe Klasse wie in der App.
    public void Focus(FocusRequest request)
    {
        Calls.Add("focus");
        _focus.Focus(request);
    }

    public void Stop() => Calls.Add("stop");

    public void Reload()
    {
        IsOpen = false;
        Calls.Add("reload");
    }

    public Action? Releasing { get; set; }

    public void Release()
    {
        Calls.Add("release");
        Releasing?.Invoke();

        // Wie die Seite in der App: Von jetzt an bekommt sie keine Taste mehr und hört auf ihr Fenster nicht mehr.
        _focus.Release();
    }

    public void Say(string json)
    {
        IsOpen = true;
        Message?.Invoke(json);
        Dispatcher.UIThread.RunJobs();
    }

    public void Ready() => Say("""{"type":"ready"}""");

    public void Fail(PageFailure failure)
    {
        if (failure != PageFailure.Hangs)
        {
            IsOpen = false;
        }

        Failed?.Invoke(failure);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Was seit dem letzten Mal hinausging: die Art und, wo es einen gibt, der Text.</summary>
    public List<string> Take()
    {
        List<string> taken = [];
        foreach (var message in Posted.Select(json => JsonDocument.Parse(json).RootElement))
        {
            var type = message.GetProperty("type").GetString()!;
            taken.Add(type switch
            {
                "write" => "write " + Encoding.UTF8.GetString(Convert.FromBase64String(message.GetProperty("data").GetString()!)),
                "label" or "paste" => $"{type} {message.GetProperty("data").GetString()}",
                _ => type,
            });
        }

        Posted.Clear();

        // Listen zum Ergänzen schicken die Beispieldaten irgendwann dazwischen.
        return [.. taken.Where(line => line is not ("names" or "commands"))];
    }
}

/// <summary>Das Terminal im Hauptfenster, mit einer Seite aus dem Test statt eines Browsers.</summary>
public sealed class TerminalHostTests
{
    private static T Find<T>(Control root, string name) where T : Control
        => root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    // Die Beispieldaten geben zurück, was getippt wird.
    private static void Type(SessionViewModel session, string text)
    {
        session.Terminal.Write(Encoding.UTF8.GetBytes(text));
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class Stage : IDisposable
    {
        public Stage(AppSettings? settings = null, AppLanguage language = AppLanguage.English, bool page = true)
        {
            Test = new TestWindow(settings, language);
            Test.Window.CreateTerminal = () =>
            {
                Created++;
                return new TerminalHost(Test.Shell, Test.Log, null, _ => page ? View : null);
            };
            Test.Show();
        }

        public TestWindow Test { get; }

        public FakeView View { get; } = new();

        public int Created { get; private set; }

        public ShellViewModel Shell => Test.Shell;

        public TerminalHost Host => Test.Window.Terminal!;

        public SessionViewModel Open()
        {
            var session = Shell.OpenSession(Shell.Profiles.First(profile => !profile.IsLocal));
            Shell.ActiveSession = session;
            Dispatcher.UIThread.RunJobs();
            return session;
        }

        public SessionViewModel Ready()
        {
            var session = Open();
            View.Ready();
            View.Say($$"""{"type":"resize","id":"{{session.Id}}","cols":80,"rows":24}""");
            View.Take();
            View.Calls.Clear();
            return session;
        }

        public bool Shows(string name)
            => Test.Window.GetVisualDescendants().OfType<Control>().SingleOrDefault(control => control.Name == name) is { IsEffectivelyVisible: true };

        public string Problem => $"{Find<TextBlock>(Test.Window, "ProblemTitle").Text} {Find<SelectableTextBlock>(Test.Window, "ProblemText").Text}";

        public void Dispose() => Test.Dispose();
    }

    [AvaloniaFact]
    public void A_terminal_tab_opens_and_its_page_gets_open_label_and_layout()
    {
        using var stage = new Stage();
        Assert.Equal(0, stage.Created);
        Assert.True(stage.Shows("Home"));
        Assert.False(stage.Shows("TerminalCard"));

        var session = stage.Open();

        Assert.Equal(1, stage.Created);
        Assert.False(stage.Shows("Home"));
        Assert.True(stage.Shows("TerminalCard"));
        Assert.True(stage.View.Control.IsEffectivelyVisible);
        Assert.Empty(stage.View.Posted);

        stage.View.Ready();

        Assert.Equal(["options", "backdrop", "open", $"label {session.Title}", "layout"], stage.View.Take());
        Assert.True(stage.View.Control.IsFocused);
    }

    [AvaloniaFact]
    public void What_is_typed_reaches_the_session_and_what_it_prints_the_page()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        Dispatcher.UIThread.RunJobs();
        stage.View.Take();

        stage.View.Say($$"""{"type":"input","id":"{{session.Id}}","data":"x"}""");

        Assert.Contains(stage.View.Take(), line => line.StartsWith("write", StringComparison.Ordinal));
    }

    // Das WebView-Control ruft in einer Methode, auf die niemand wartet: Eine Ausnahme von hier beendete den Prozess samt allen
    // Sitzungen. Wie unter Windows steht sie im Protokoll, und es geht weiter.
    [AvaloniaFact]
    public void A_message_that_fails_here_is_logged_and_ends_nothing()
    {
        using var stage = new Stage();
        stage.Ready();
        void Fail(UiRequest request) => throw new InvalidOperationException("here");
        stage.Shell.UiRequested += Fail;

        stage.View.Say("""{"type":"shortcut","key":"terminal.clear"}""");
        Assert.Equal(1, stage.Test.Log.Count);

        stage.Shell.UiRequested -= Fail;
        stage.View.Take();
        stage.View.Say("""{"type":"shortcut","key":"terminal.zoomIn"}""");
        Assert.Contains("options", stage.View.Take());
        Assert.Equal(1, stage.Test.Log.Count);
    }

    [AvaloniaFact]
    public void One_page_shows_every_tab_and_the_home_page_hides_it()
    {
        using var stage = new Stage();
        stage.Ready();
        stage.Open();
        Assert.Equal(1, stage.Created);

        stage.Shell.ShowHome();
        Assert.True(stage.Shows("Home"));
        Assert.False(stage.Shows("TerminalCard"));
        Assert.DoesNotContain("release", stage.View.Calls);

        stage.Shell.ActiveSession = stage.Shell.Sessions[0];
        Assert.False(stage.Shows("Home"));
        Assert.True(stage.Shows("TerminalCard"));
    }

    [AvaloniaFact]
    public void A_session_that_was_there_before_the_window_gets_its_terminal()
    {
        using var test = new TestWindow();
        var view = new FakeView();
        test.Window.CreateTerminal = () => new TerminalHost(test.Shell, test.Log, null, _ => view);
        test.Shell.ActiveSession = test.Shell.OpenSession(test.Shell.Profiles.First(profile => !profile.IsLocal));
        Assert.Null(test.Window.Terminal);

        test.Show();
        view.Ready();

        Assert.Contains("open", view.Take());
    }

    [AvaloniaFact]
    public void The_window_closes_and_the_page_is_released_before()
    {
        using var stage = new Stage();
        stage.Ready();
        stage.Test.Shell.ConfirmClose = false;
        var there = false;
        stage.View.Releasing = () => there = stage.Test.Window.PlatformImpl is not null && stage.View.Control.IsAttachedToVisualTree();

        stage.Test.Window.Close();

        // Es gab ihr Fenster noch: Nur dann kommt der Fokus zurück.
        Assert.True(there);
        Assert.Single(stage.View.Calls, call => call == "release");
    }

    [AvaloniaFact]
    public void A_window_that_stays_open_keeps_its_page()
    {
        using var stage = new Stage();
        stage.Ready();
        stage.Test.Answer = (_, _, _) => Task.FromResult(false);
        stage.Test.Window.Close();
        Dispatcher.UIThread.RunJobs();

        Assert.True(stage.Test.Window.IsVisible);
        Assert.DoesNotContain("release", stage.View.Calls);
    }

    // --- Fokus ---

    [AvaloniaTheory]
    [InlineData(KeyModifiers.Control)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Shift)]
    public void Ctrl_f6_leads_into_the_terminal(KeyModifiers modifiers)
    {
        using var stage = new Stage();
        stage.Ready();
        stage.Test.Window.Focus();
        Assert.False(stage.Host.HasTerminalFocus);

        stage.Test.Window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F6, KeyModifiers = modifiers });
        Assert.True(stage.Host.HasTerminalFocus);
    }

    [AvaloniaTheory]
    [InlineData("view.nextPane")]
    [InlineData("view.previousPane")]
    public void The_page_reports_the_same_and_it_leads_out(string command)
    {
        using var stage = new Stage();
        stage.Ready();
        Assert.True(stage.Host.HasTerminalFocus);

        stage.View.Say($$"""{"type":"shortcut","key":"{{command}}"}""");
        Assert.False(stage.Host.HasTerminalFocus);
        Assert.NotNull(stage.Test.Window.FocusManager?.GetFocusedElement());
    }

    [AvaloniaTheory]
    [InlineData(Key.F6, KeyModifiers.Alt)]
    [InlineData(Key.F5, KeyModifiers.Control)]
    public void Other_keys_lead_nowhere(Key key, KeyModifiers modifiers)
    {
        using var stage = new Stage();
        stage.Ready();
        stage.Test.Window.Focus();
        var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };

        stage.Test.Window.RaiseEvent(args);

        Assert.False(args.Handled);
        Assert.False(stage.Host.HasTerminalFocus);
    }

    [AvaloniaFact]
    public void A_page_that_may_not_take_the_focus_does_not()
    {
        using var stage = new Stage();
        stage.Ready();
        stage.Test.Window.Focus();
        stage.View.CanTakeFocus = false;

        stage.Host.FocusTerminal();

        Assert.Empty(stage.View.Calls);
        Assert.False(stage.Host.HasTerminalFocus);
    }

    [AvaloniaFact]
    public void A_hidden_page_takes_no_focus()
    {
        using var stage = new Stage();
        stage.Ready();
        stage.Shell.ShowHome();
        stage.View.Calls.Clear();

        stage.Host.FocusTerminal();

        Assert.Empty(stage.View.Calls);
    }

    // --- Dialoge über dem Fenster ---

    [AvaloniaFact]
    public void A_dialog_locks_the_window_before_it_is_shown_until_it_is_gone()
    {
        using var stage = new Stage();
        stage.Ready();
        List<string> seen = [];
        MessageDialog? dialog = null;
        void Note(Window window) => seen.Add($"{WindowLock.IsLocked(window)} shown {dialog!.IsActive || dialog.PlatformImpl is null}");
        WindowLock.Changed += Note;
        try
        {
            dialog = new MessageDialog("title", "text", "yes");
            var opened = false;
            dialog.Opened += (_, _) =>
            {
                opened = true;
                Assert.True(WindowLock.IsLocked(stage.Test.Window));
                Assert.Single(seen);
            };
            var answer = dialog.ShowDialog<bool>(stage.Test.Window);
            Dispatcher.UIThread.RunJobs();
            Assert.True(opened);
            Assert.True(WindowLock.IsLocked(stage.Test.Window));

            dialog.Close(false);
            Dispatcher.UIThread.RunJobs();

            Assert.False(WindowLock.IsLocked(stage.Test.Window));
            Assert.True(answer.IsCompleted);
            Assert.Equal(2, seen.Count);
            Assert.StartsWith("True shown False", seen[0], StringComparison.Ordinal);
            Assert.StartsWith("False", seen[1], StringComparison.Ordinal);
        }
        finally
        {
            WindowLock.Changed -= Note;
        }
    }

    [AvaloniaFact]
    public void Two_dialogs_one_over_the_other_lock_until_both_are_gone()
    {
        using var stage = new Stage();
        stage.Ready();
        var first = new MessageDialog("1", "text", "yes");
        var second = new MessageDialog("2", "text", "yes");
        _ = first.ShowDialog<bool>(stage.Test.Window);
        _ = second.ShowDialog<bool>(stage.Test.Window);
        second.Close(false);
        Dispatcher.UIThread.RunJobs();
        Assert.True(WindowLock.IsLocked(stage.Test.Window));

        first.Close(false);
        Dispatcher.UIThread.RunJobs();
        Assert.False(WindowLock.IsLocked(stage.Test.Window));
    }

    // --- Einfügen und Kopieren ---

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Several_lines_are_pasted_only_after_the_question(bool agree)
    {
        using var stage = new Stage();
        var session = stage.Ready();
        stage.View.Say($$"""{"type":"confirmPaste","id":"{{session.Id}}","data":"one\ntwo","bracketed":false}""");

        var dialog = Assert.IsType<MessageDialog>(Assert.Single(stage.Test.Window.OwnedWindows));
        Assert.Contains("one", Find<TextBlock>(dialog, "Message").Text, StringComparison.Ordinal);
        Assert.Empty(stage.View.Take());
        Click(Find<Button>(dialog, agree ? "ConfirmButton" : "CancelButton"));

        Assert.Equal(agree ? ["paste one\ntwo"] : [], stage.View.Take());
    }

    [AvaloniaFact]
    public void A_question_that_is_closed_pastes_nothing()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        stage.View.Say($$"""{"type":"confirmPaste","id":"{{session.Id}}","data":"one\ntwo","bracketed":false}""");
        stage.Test.Window.OwnedWindows[0].Close();
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(stage.View.Take());
    }

    [AvaloniaFact]
    public async Task The_clipboard_is_read_only_when_the_user_asked()
    {
        using var stage = new Stage(new AppSettings { MouseCopyPaste = true });
        var session = stage.Ready();
        await stage.Test.Window.Clipboard!.SetTextAsync("from outside");
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(stage.View.Take());

        stage.View.Say($$"""{"type":"paste","id":"{{session.Id}}"}""");
        await Until(() => Task.FromResult(stage.View.Posted.Any(json => json.Contains("\"paste\"", StringComparison.Ordinal))));

        Assert.Equal(["paste from outside"], stage.View.Take());
    }

    [AvaloniaFact]
    public async Task The_output_of_the_last_command_has_the_line_ends_of_linux()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        stage.Shell.RunCommand("terminal.copyLastOutput");
        stage.View.Say($$"""{"type":"output","id":"{{session.Id}}","data":"one\ntwo","found":true}""");
        await Until(async () => await stage.Test.Window.Clipboard!.TryGetTextAsync() == "one\ntwo");
    }

    // Die Zwischenablage antwortet später, auf einem langsamen Rechner viel später.
    private static async Task Until(Func<Task<bool>> reached)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!await reached())
        {
            Assert.True(DateTime.UtcNow < end, "not reached");
            await Task.Delay(10, TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task A_middle_click_pastes_what_was_marked()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        stage.View.Selection = () => Task.FromResult<string?>("marked");

        stage.View.Say($$"""{"type":"pasteSelection","id":"{{session.Id}}"}""");
        await Until(() => Task.FromResult(stage.View.Posted.Any(json => json.Contains("\"paste\"", StringComparison.Ordinal))));

        Assert.Equal(["paste marked"], stage.View.Take());
    }

    // Wer die Zwischenablage anbietet und dann scheitert, hängt oder Unsinn liefert, fügt nichts ein und stört nicht.
    [AvaloniaFact]
    public async Task A_selection_that_cannot_be_read_pastes_nothing()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        ITerminalHostUi ui = stage.Host;
        foreach (var failure in (Exception[])[new InvalidOperationException(), new TimeoutException(), new IOException()])
        {
            stage.View.Selection = () => Task.FromException<string?>(failure);
            Assert.Null(await ui.ReadSelectionAsync());
            stage.View.Selection = () => Task.FromException<string?>(failure);
            stage.View.Say($$"""{"type":"pasteSelection","id":"{{session.Id}}"}""");
            stage.View.Selection = () => throw failure;
            stage.View.Say($$"""{"type":"pasteSelection","id":"{{session.Id}}"}""");
        }

        await Task.Delay(50, TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(stage.View.Take());
        Assert.Equal(0, stage.Test.Log.Count);
    }

    [AvaloniaFact]
    public async Task What_is_copied_has_three_forms()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        stage.Shell.RunCommand("terminal.copyFormatted");
        stage.View.Say($$"""{"type":"copied","id":"{{session.Id}}","key":"rich","data":"ab","fore":"#111111","back":"#222222","runs":[{"t":"ab","f":"#ff0000","b":null,"s":1}]}""");
        await Until(async () => await stage.Test.Window.Clipboard!.TryGetTextAsync() == "ab");

        var data = (await stage.Test.Window.Clipboard!.TryGetDataAsync())!;
        Assert.Equal("ab", await data.TryGetValueAsync(DataFormat.Text));
        var html = Encoding.UTF8.GetString((await data.TryGetValueAsync(DataFormat.CreateBytesPlatformFormat("text/html")))!);
        Assert.Contains("charset", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("StartFragment:", html, StringComparison.Ordinal);
        Assert.StartsWith(@"{\rtf1", Encoding.ASCII.GetString((await data.TryGetValueAsync(DataFormat.CreateBytesPlatformFormat("text/rtf")))!), StringComparison.Ordinal);
    }

    // --- Was über der Seite steht ---

    [AvaloniaTheory]
    [InlineData(AppLanguage.German, "Das Terminal konnte nicht gestartet werden. Auf diesem Rechner fehlt WebKitGTK 4.1")]
    [InlineData(AppLanguage.English, "The terminal could not be started. This computer lacks WebKitGTK 4.1")]
    [InlineData(AppLanguage.French, "Le terminal n'a pas pu être démarré. WebKitGTK 4.1")]
    [InlineData(AppLanguage.Spanish, "No se pudo iniciar el terminal. En este equipo falta WebKitGTK 4.1")]
    public void Without_webkit_the_app_says_what_is_missing_and_runs_on(AppLanguage language, string said)
    {
        using var stage = new Stage(language: language, page: false);
        stage.Open();

        Assert.True(stage.Shows("Problem"));
        Assert.StartsWith(said, stage.Problem, StringComparison.Ordinal);
        Assert.False(stage.Shows("ReloadButton"));
        Assert.Single(stage.Shell.Sessions);

        // Kopieren, Suchen, Schließen: Nichts davon fällt über die fehlende Seite.
        stage.Shell.RunCommand("terminal.copyFormatted");
        stage.Host.FocusTerminal();
        stage.Shell.CloseSession(stage.Shell.Sessions[0]);
        Assert.True(stage.Shows("Home"));
        Assert.Equal(0, stage.Test.Log.Count);
    }

    [AvaloniaFact]
    public void A_crash_is_said_the_sessions_run_on_and_reloading_shows_their_output()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        Type(session, "before");
        Dispatcher.UIThread.RunJobs();
        stage.View.Take();
        stage.View.Say($$"""{"type":"ack","id":"{{session.Id}}","count":1000000}""");

        stage.View.Fail(PageFailure.Crashed);
        Assert.True(stage.Shows("Problem"));
        Assert.False(stage.Shows("Page"));
        Assert.StartsWith("The terminal page crashed.", stage.Problem, StringComparison.Ordinal);
        Type(session, "meanwhile");
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(stage.View.Take());
        Assert.Contains(session, stage.Shell.Sessions);

        Click(Find<Button>(stage.Test.Window, "ReloadButton"));
        Assert.Equal(["reload"], stage.View.Calls.Where(call => call is "reload" or "stop"));
        Assert.False(stage.Shows("Problem"));
        Assert.True(stage.Shows("Page"));
        stage.View.Ready();

        var sent = stage.View.Take();
        Assert.Equal(["options", "backdrop", "open", $"label {session.Title}", "layout"], sent.Take(5));
        Assert.Contains("meanwhile", string.Concat(sent.Skip(5)), StringComparison.Ordinal);
        Assert.DoesNotContain("before", string.Concat(sent.Skip(5)), StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void A_page_that_hangs_may_come_back_by_itself()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        stage.View.Fail(PageFailure.Hangs);
        Assert.StartsWith("The terminal page no longer responds.", stage.Problem, StringComparison.Ordinal);
        Type(session, "kept");
        Dispatcher.UIThread.RunJobs();

        stage.View.Say($$"""{"type":"bell","id":"{{session.Id}}"}""");

        Assert.False(stage.Shows("Problem"));
        Assert.True(stage.Shows("Page"));

        // Nichts wurde neu geladen, nichts kam doppelt.
        Assert.Single(stage.View.Take(), line => line.Contains("kept", StringComparison.Ordinal));
        Assert.DoesNotContain(stage.View.Calls, call => call is "reload" or "stop");
    }

    [AvaloniaFact]
    public void Reloading_a_page_that_hangs_ends_it_first()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        Type(session, "hung");
        stage.View.Fail(PageFailure.Hangs);

        Click(Find<Button>(stage.Test.Window, "ReloadButton"));
        Assert.Equal(["stop"], stage.View.Calls.Where(call => call is "reload" or "stop"));
        Type(session, "kept");
        stage.View.Fail(PageFailure.Crashed);

        // Das bekam noch die alte; mit ihr ist es fort.
        Assert.Contains(stage.View.Take(), line => line.Contains("kept", StringComparison.Ordinal));

        Assert.Equal(["stop", "reload"], stage.View.Calls.Where(call => call is "reload" or "stop"));
        Assert.False(stage.Shows("Problem"));
        stage.View.Ready();
        Assert.Contains("hungkept", string.Concat(stage.View.Take()), StringComparison.Ordinal);
    }

    // Wer gerade „ls“ und die Eingabetaste tippt, lädt damit nicht die Seite neu.
    [AvaloniaFact]
    public void A_page_that_hangs_puts_the_focus_on_no_button_and_gets_it_back()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        Assert.True(stage.Host.HasTerminalFocus);

        stage.View.Fail(PageFailure.Hangs);
        Assert.False(stage.Host.HasTerminalFocus);
        foreach (var key in (PhysicalKey[])[PhysicalKey.L, PhysicalKey.S, PhysicalKey.Enter, PhysicalKey.Space])
        {
            stage.Test.Window.KeyPressQwerty(key, RawInputModifiers.None);
            stage.Test.Window.KeyReleaseQwerty(key, RawInputModifiers.None);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(stage.View.Calls, call => call is "reload" or "stop");
        Assert.True(stage.Shows("Problem"));

        stage.View.Say($$"""{"type":"bell","id":"{{session.Id}}"}""");
        Assert.True(stage.View.Control.IsFocused);
    }

    // Wer blind weitertippt, ergänzt (bash zeigt nach dem zweiten Tab, was es gibt) und drückt die Eingabetaste: Beides bleibt auf
    // der Karte – auch der Knopf eines anderen Teils des Fensters ist damit nicht gedrückt.
    [AvaloniaTheory]
    [InlineData(RawInputModifiers.None)]
    [InlineData(RawInputModifiers.Shift)]
    public void Tab_tab_enter_and_space_on_the_card_end_no_page(RawInputModifiers modifiers)
    {
        using var stage = new Stage();
        stage.Ready();
        stage.View.Fail(PageFailure.Hangs);
        var card = Find<Border>(stage.Test.Window, "Problem");
        List<Key> seen = [];
        stage.Test.Window.AddHandler(InputElement.KeyDownEvent, (_, e) => seen.Add(e.Key));
        foreach (var key in (PhysicalKey[])[PhysicalKey.Tab, PhysicalKey.Tab, PhysicalKey.Enter, PhysicalKey.Space, PhysicalKey.Tab, PhysicalKey.Enter])
        {
            stage.Test.Window.KeyPressQwerty(key, key == PhysicalKey.Tab ? modifiers : RawInputModifiers.None);
            stage.Test.Window.KeyReleaseQwerty(key, key == PhysicalKey.Tab ? modifiers : RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(card.IsFocused);
        }

        Assert.DoesNotContain(stage.View.Calls, call => call is "reload" or "stop");
        Assert.True(stage.Shows("Problem"));

        // Nur Tab bleibt dort; jede andere Taste geht ihren Weg.
        seen.Clear();
        stage.Test.Window.KeyPressQwerty(PhysicalKey.K, RawInputModifiers.None);
        stage.Test.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.Equal([Key.K], seen);
    }

    // Der Weg hinaus ist der aus dem Terminal: Strg+F6. Von dort an ist Tab wieder Tab.
    [AvaloniaFact]
    public void Control_f6_leads_from_the_card_to_the_button()
    {
        using var stage = new Stage();
        stage.Ready();
        stage.View.Fail(PageFailure.Hangs);
        var button = Find<Button>(stage.Test.Window, "ReloadButton");

        stage.Test.Window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.Control);
        Assert.True(button.IsFocused);

        stage.Test.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.False(button.IsFocused);
        stage.Test.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
        Assert.True(button.IsFocused);

        stage.Test.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        stage.Test.Window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("stop", stage.View.Calls);
    }

    // Stürzt sie danach ab, ist nichts mehr zu verlieren, und auf der Karte käme niemand mehr weiter.
    [AvaloniaFact]
    public void Once_the_page_crashed_the_focus_goes_from_the_card_to_the_button()
    {
        using var stage = new Stage();
        stage.Ready();
        stage.View.Fail(PageFailure.Hangs);
        stage.View.Fail(PageFailure.Crashed);
        Assert.True(Find<Button>(stage.Test.Window, "ReloadButton").IsFocused);

        stage.Test.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.False(Find<Button>(stage.Test.Window, "ReloadButton").IsFocused);

        // Auch ein Klick auf die Karte hält ihn dort nicht fest.
        var card = Find<Border>(stage.Test.Window, "Problem");
        card.Focus();
        Assert.True(card.IsFocused);
        stage.Test.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.False(card.IsFocused);
    }

    [AvaloniaFact]
    public void A_page_that_had_not_the_focus_does_not_get_it_by_coming_back()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        var field = new TextBox();
        stage.Test.Window.GetVisualDescendants().OfType<Panel>().First().Children.Add(field);
        Dispatcher.UIThread.RunJobs();

        // Vorher schon woanders.
        field.Focus();
        stage.View.Fail(PageFailure.Hangs);
        Assert.True(field.IsFocused);
        stage.View.Say($$"""{"type":"bell","id":"{{session.Id}}"}""");
        Assert.True(field.IsFocused);

        // Unterdessen woandershin gegangen.
        stage.View.Focus(FocusRequest.Asked);
        stage.View.Fail(PageFailure.Hangs);
        field.Focus();
        stage.View.Say($$"""{"type":"bell","id":"{{session.Id}}"}""");
        Assert.True(field.IsFocused);

        // Und damit ist es vergessen.
        stage.View.Fail(PageFailure.Hangs);
        stage.Test.Window.Focus();
        stage.View.Say($$"""{"type":"bell","id":"{{session.Id}}"}""");
        Assert.False(stage.View.Control.IsFocused);
    }

    [AvaloniaFact]
    public void A_page_that_comes_back_under_a_dialog_does_not_take_the_focus()
    {
        using var stage = new Stage();
        var session = stage.Ready();
        stage.View.Fail(PageFailure.Hangs);
        stage.View.CanTakeFocus = false;

        stage.View.Say($$"""{"type":"bell","id":"{{session.Id}}"}""");
        Assert.False(stage.View.Control.IsFocused);
    }

    [AvaloniaFact]
    public void Reloading_gives_the_focus_back_to_the_terminal_that_had_it()
    {
        using var stage = new Stage();
        stage.Ready();
        stage.View.Fail(PageFailure.Crashed);
        Click(Find<Button>(stage.Test.Window, "ReloadButton"));
        Assert.True(stage.View.Control.IsFocused);
    }

    [AvaloniaFact]
    public void A_page_loaded_again_is_like_a_new_one()
    {
        using var stage = new Stage();
        stage.Ready();
        stage.View.Fail(PageFailure.Crashed);
        Click(Find<Button>(stage.Test.Window, "ReloadButton"));
        stage.View.Ready();

        stage.View.Fail(PageFailure.Hangs);
        Assert.True(stage.Shows("Problem"));
        stage.View.Say("""{"type":"ready"}""");
        Assert.False(stage.Shows("Problem"));
    }

    // Ohne Absturz kam nie etwas: zweimal neu laden.
    [AvaloniaFact]
    public void A_page_that_crashes_again_can_be_loaded_again()
    {
        using var stage = new Stage();
        stage.Ready();
        for (var round = 0; round < 3; round++)
        {
            stage.View.Fail(PageFailure.Crashed);
            Assert.True(stage.Shows("Problem"));
            Click(Find<Button>(stage.Test.Window, "ReloadButton"));
            Assert.False(stage.Shows("Problem"));
        }

        Assert.Equal(3, stage.View.Calls.Count(call => call == "reload"));
    }

    [AvaloniaFact]
    public void The_focus_goes_to_the_button_when_the_terminal_had_it()
    {
        using var stage = new Stage();
        stage.Ready();
        Assert.True(stage.Host.HasTerminalFocus);
        stage.View.Fail(PageFailure.Crashed);
        Dispatcher.UIThread.RunJobs();

        Assert.True(Find<Button>(stage.Test.Window, "ReloadButton").IsFocused);
    }

    [AvaloniaFact]
    public void The_focus_stays_where_it_is_when_the_terminal_did_not_have_it()
    {
        using var stage = new Stage();
        stage.Ready();
        stage.Test.Window.Focus();
        stage.View.Fail(PageFailure.Crashed);

        Assert.False(Find<Button>(stage.Test.Window, "ReloadButton").IsFocused);
    }

    // --- Adressen ---

    [Theory]
    [InlineData("https://example.org/a?b=c&d=$(id)`id`;id", "https://example.org/a?b=c&d=$(id)%60id%60;id")]
    [InlineData("http://example.org", "http://example.org/")]
    [InlineData("https://example.org/ä b\"'", "https://example.org/%C3%A4%20b%22'")]
    public void A_link_is_one_argument_of_xdg_open_and_no_shell_reads_it(string link, string argument)
    {
        var start = OpenUri.Start(new Uri(link))!;

        Assert.Equal("xdg-open", start.FileName);
        Assert.False(start.UseShellExecute);
        Assert.Equal([argument], start.ArgumentList);
        Assert.Empty(start.Arguments);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.org/")]
    [InlineData("ssh://example.org")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,x")]
    [InlineData("vscode://file/x")]
    [InlineData("nexusssh-terminal://page/index.html")]
    public void Nothing_but_the_web_is_opened(string link) => Assert.Null(OpenUri.Start(new Uri(link)));

    [Fact]
    public void A_relative_address_is_not_opened() => Assert.Null(OpenUri.Start(new Uri("--help", UriKind.Relative)));

    // --- Die Dateien der Seite ---

    [AvaloniaFact]
    public void The_page_and_what_it_needs_are_in_the_program()
    {
        foreach (var address in TerminalFiles.Shared.Addresses)
        {
            var file = TerminalFiles.Shared.Find(address)!;
            Assert.True(file.Length > 100, address);
            var text = Marshal.PtrToStringUTF8(file.Memory, file.Length);
            Assert.NotEmpty(text);
        }

        var page = TerminalFiles.Shared.Find(TerminalFiles.Page)!;
        var html = Marshal.PtrToStringUTF8(page.Memory, page.Length);
        Assert.Contains("default-src 'none'; script-src 'self' 'wasm-unsafe-eval'", html, StringComparison.Ordinal);

        // Alles, worauf sie verweist, gibt es.
        foreach (var name in System.Text.RegularExpressions.Regex.Matches(html, "(?:src|href)=\"([^\"]+)\"").Select(match => match.Groups[1].Value))
        {
            Assert.NotNull(TerminalFiles.Shared.Find("nexusssh-terminal://page/" + name));
        }
    }

    [AvaloniaFact]
    public void A_page_whose_window_is_gone_says_what_helps_and_offers_nothing_that_does_not()
    {
        using var stage = new WindowStage();
        stage.Shell.FocusTerminal();
        Assert.True(stage.TerminalFocused);
        stage.View.Fail(PageFailure.Gone);

        Assert.Equal(L.Get("TerminalPageGone"), stage.Find<TextBlock>("ProblemTitle").Text);
        Assert.Equal(L.Get("TerminalPageGoneText"), stage.Find<SelectableTextBlock>("ProblemText").Text);
        Assert.False(stage.Shows("ReloadButton"));
        Assert.DoesNotContain("reload", stage.View.Calls);

        // Nirgends liegt der Fokus auch nicht: Die Karte hat ihn, und Strg+F6 führt wieder zu ihr.
        Assert.True(stage.Find<Border>("Problem").IsFocused);
        stage.Tab(0).Focus();
        stage.Window.Terminal!.FocusTerminal();
        Assert.True(stage.Find<Border>("Problem").IsFocused);
    }

    [AvaloniaTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nexusssh-terminal://page/")]
    [InlineData("nexusssh-terminal://page/index.html?x")]
    [InlineData("nexusssh-terminal://page/index.html#x")]
    [InlineData("nexusssh-terminal://page/INDEX.HTML")]
    [InlineData("nexusssh-terminal://other/index.html")]
    [InlineData("nexusssh-terminal://page/vendor/../index.html")]
    [InlineData("nexusssh-terminal://page/../../../../etc/passwd")]
    [InlineData("nexusssh-terminal://page//etc/passwd")]
    [InlineData("nexusssh-terminal://page/%2e%2e/%2e%2e/etc/passwd")]
    [InlineData("nexusssh-terminal://page/vendor/VERSIONS.txt")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://example.org/index.html")]
    public void No_other_address_leads_to_a_file(string? address) => Assert.Null(TerminalFiles.Shared.Find(address));

    // --- Ob WebKitGTK vollständig ist ---

    private const string Debian = "/usr/lib/x86_64-linux-gnu/libwebkit2gtk-4.1.so.0.19.5";

    // Fehlt eines der Programme, beendet WebKit den ganzen Prozess.
    [Theory]
    [InlineData(Debian, "/usr/lib/x86_64-linux-gnu/webkit2gtk-4.1", "WebKitWebProcess WebKitNetworkProcess", true)]
    [InlineData(Debian, "/usr/lib/x86_64-linux-gnu/webkit2gtk-4.1", "WebKitNetworkProcess", false)]
    [InlineData(Debian, "/usr/lib/x86_64-linux-gnu/webkit2gtk-4.1", "WebKitWebProcess", false)]
    [InlineData(Debian, "/usr/lib/x86_64-linux-gnu/webkit2gtk-4.1", "", false)]
    [InlineData("/usr/lib64/libwebkit2gtk-4.1.so.0", "/usr/libexec/webkit2gtk-4.1", "WebKitWebProcess WebKitNetworkProcess", true)]
    [InlineData("/usr/lib64/libwebkit2gtk-4.1.so.0", "/usr/libexec/webkit2gtk-4.1", "WebKitWebProcess", false)]
    [InlineData("/usr/lib/libwebkit2gtk-4.1.so.0", "/usr/lib/webkit2gtk-4.1", "WebKitWebProcess WebKitNetworkProcess", true)]
    [InlineData("/nix/store/abc/lib/libwebkit2gtk-4.1.so.0", "/nix/store/abc/libexec/webkit2gtk-4.1", "WebKitWebProcess WebKitNetworkProcess", true)]
    [InlineData("/nix/store/abc/lib/libwebkit2gtk-4.1.so.0", "/nix/store/abc/libexec/webkit2gtk-4.1", "WebKitNetworkProcess", false)]
    [InlineData("/opt/else/libwebkit2gtk-4.1.so.0", "/somewhere", "", true)]
    [InlineData(null, "/somewhere", "", true)]
    [InlineData(null, "/usr/libexec/webkit2gtk-4.1", "", false)]
    public void Without_its_programs_webkit_is_not_there(string? library, string folder, string programs, bool complete)
        => Assert.Equal(complete, WebKitInstall.HasPrograms(
            library,
            path => Unix(path) == folder,
            path => programs.Split(' ').Any(program => Unix(path) == $"{folder}/{program}")));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OpenSUSE_puts_webkit_programs_in_a_separate_directory(bool hasNetworkProcess)
    {
        const string bundles = "/usr/lib64/webkit2gtk-4.1";
        const string libexec = "/usr/libexec/libwebkit2gtk-4_1-0";

        Assert.Equal(hasNetworkProcess, WebKitInstall.HasPrograms(
            "/usr/lib64/libwebkit2gtk-4.1.so.0",
            path => Unix(path) is bundles or libexec,
            path => Unix(path) == libexec + "/WebKitWebProcess"
                || (hasNetworkProcess && Unix(path) == libexec + "/WebKitNetworkProcess")));
    }

    private static string Unix(string path) => path.Replace('\\', '/');

    [Theory]
    [InlineData("7f0000000000-7f0000001000 r-xp 00000000 08:01 1234   " + Debian, Debian)]
    [InlineData("7f0000000000-7f0000001000 r-xp 00000000 08:01 1234   /usr/lib/libwebkit2gtk-4.0.so.37", null)]
    [InlineData("7f0000000000-7f0000001000 r-xp 00000000 08:01 1234   /home/x/libwebkit2gtk-4.1.so.0/other", null)]
    [InlineData("7f0000000000-7f0000001000 rw-p 00000000 00:00 0", null)]
    [InlineData("", null)]
    public void Where_the_library_is_stands_in_the_list_of_the_system(string line, string? path)
        => Assert.Equal(path, WebKitInstall.LoadedFrom(["7f 00 /usr/lib/libc.so.6", line]));

    // --- Eingabemethode ---

    [Theory]
    [InlineData(null, "ibus", false, true)]
    [InlineData("", "ibus", false, true)]
    [InlineData(null, "ibus", true, false)]
    [InlineData("ibus", "ibus", false, false)]
    [InlineData("xim", "xim", false, false)]
    [InlineData("gtk-im-context-simple", "gtk-im-context-simple", false, false)]
    [InlineData(null, "fcitx", false, false)]
    [InlineData(null, "fcitx5", false, false)]
    [InlineData(null, "xim", false, false)]
    [InlineData(null, "gtk-im-context-simple", false, false)]
    [InlineData(null, null, false, false)]
    public void The_simple_method_only_when_gtk_takes_ibus_and_there_is_none(string? user, string? gtk, bool runs, bool simple)
        => Assert.Equal(simple, InputMethodGuard.NeedsSimple(user, gtk, runs));
}
