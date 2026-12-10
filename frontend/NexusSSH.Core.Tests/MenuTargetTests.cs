using System.Text.RegularExpressions;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Ein Menü gilt der Sitzung, für die es aufging – auch wenn sie unterdessen nicht mehr aktiv ist. Gibt es sie nicht mehr
/// (das kann ein Server auslösen), geschieht nichts, und schon gar nicht mit der nächsten.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class MenuTargetTests
{
    private readonly ScriptedBackend _backend;
    private readonly ShellViewModel _shell;
    private readonly SessionViewModel _first;
    private readonly SessionViewModel _second;
    private readonly SessionViewModel _third;
    private readonly Clock _clock = new();

    public MenuTargetTests()
    {
        _backend = new ScriptedBackend([.. Enumerable.Range(0, 3).Select(index => new ServerProfile($"p{index}", $"server{index}", $"host{index}.example", 22, "anna", string.Empty, []))]);
        L.Init(AppLanguage.English);
        _shell = new ShellViewModel(_backend, new ImmediateDispatcher(), new AppSettings(), new FakePrompts());
        (_first, _second, _third) = (Open(0), Open(1), Open(2));

        // Alles, was ein Menü anbieten kann, ginge auch beim Nachbarn.
        _shell.ActiveSession = _second;
        _shell.Split(sideBySide: true);
        _shell.ActiveSession = _first;

        SessionViewModel Open(int profile)
        {
            var session = _shell.OpenSession(_shell.Profiles[profile]);
            session.Start();
            _backend.Last.Set(new ConnectionStatus(ConnectionState.Connected));
            return session;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;
    }

    public static TheoryData<string> TabMenu => [.. ShellViewModel.TabMenuIds.OfType<string>()];

    private string State => string.Join('\n', [
        $"{_shell.Sessions.IndexOf(_shell.ActiveSession!)} {_backend.Connections.Count} {_shell.BroadcastInput} {_shell.IsDualFiles} {string.Join(',', _shell.Layout.Panes.Select(_shell.Sessions.IndexOf))}",
        .. _shell.Sessions.Select(session => $"{session.Title} {session.State} {session.IsPinned} {session.IsDetached} {session.IsSplit} {session.IsLogging}"),
    ]);

    [Fact]
    public void A_command_acts_on_the_session_the_menu_opened_for_even_if_another_one_is_active_now()
    {
        var menu = new MenuTarget(_shell);
        _shell.ActiveSession = _third;

        Assert.True(menu.RunCommand("session.pin"));

        Assert.True(_first.IsPinned);
        Assert.False(_third.IsPinned);
        Assert.Same(_first, _shell.ActiveSession);
    }

    [Theory]
    [MemberData(nameof(TabMenu))]
    public void No_command_acts_on_another_session_once_that_one_is_gone(string id)
    {
        var menu = new MenuTarget(_shell);
        _shell.CloseSession(_first);
        Assert.NotNull(_shell.ActiveSession);
        var (before, asked) = (State, 0);
        _shell.UiRequested += _ => asked++;

        Assert.False(menu.RunCommand(id));
        Assert.False(menu.Run(() => asked++));

        Assert.Equal(before, State);
        Assert.Equal(0, asked);
    }

    [Fact]
    public void A_command_that_does_not_fit_the_session_any_more_is_not_run()
    {
        var menu = new MenuTarget(_shell);
        _first.IsPinned = true;

        Assert.False(menu.RunCommand("session.pin"));
    }

    [Fact]
    public void Opened_without_a_session_it_concerns_none()
    {
        _shell.ActiveSession = null;
        var menu = new MenuTarget(_shell);
        var ran = 0;

        Assert.True(menu.Run(() => ran++));

        Assert.Equal(1, ran);
        Assert.Null(_shell.ActiveSession);
    }

    [Fact]
    public void What_is_shown_belongs_to_the_session_only_while_it_is_the_active_one()
    {
        var menu = new MenuTarget(_shell);
        Assert.True(menu.IsShown);

        _shell.ActiveSession = _third;
        Assert.False(menu.IsShown);
        _shell.ActiveSession = _first;
        Assert.True(menu.IsShown);

        _shell.CloseSession(_first);
        Assert.False(menu.IsShown);
    }

    // --- Die Befehlspalette ---

    // Sie sucht bei Enter noch einmal: Auch was sie dann findet, meint die Sitzung, für die sie aufging.
    [Theory]
    [InlineData("> close tab", false)]
    [InlineData("> rename tab", false)]
    [InlineData("uptime", false)]
    [InlineData("> close tab", true)]
    public void A_line_of_the_palette_acts_on_no_other_session_and_the_second_enter_counts_for_it(string query, bool refocused)
    {
        _shell.SetSnippets([new Snippet("uptime", "uptime", Run: true)]);
        var palette = new CommandPalette(_shell, _clock);
        palette.Open();
        var before = palette.Search(query)[0];
        _shell.CloseSession(_first);

        // Ein Dialog ging von selbst zu, und der Fokus kommt zurück: Was im Feld steht, meint noch dieselbe.
        var now = refocused ? palette.Search(query)[0] : before;
        Assert.False(palette.Accepts(now));

        // Jetzt hat es nichts getan und gilt der Sitzung, die da ist – sobald das zu sehen war.
        palette.Seen();
        _clock.Now += InputPause.Quiet;
        var lines = palette.Search(query);
        Assert.Equal(PaletteKind.Notice, lines[0].Kind);
        Assert.True(palette.Accepts(lines[1]));
        Assert.True(palette.Accepts(now));
    }

    // Nach „Tab schließen“ für A, das es nicht mehr gibt, schließt ein schnelles zweites Enter nicht B, ohne dass es dastand.
    [Fact]
    public void A_refusal_is_said_and_the_second_enter_counts_only_once_it_was_seen()
    {
        _shell.RenameTab(_first, "alpha\u001b[31m");
        var palette = new CommandPalette(_shell, _clock);
        palette.Open();
        var close = palette.Search("> close tab")[0];
        _shell.CloseSession(_first);
        _shell.ActiveSession = _third;
        _shell.Output.Clear();

        Assert.False(palette.Accepts(close));
        var said = $"This was meant for alpha␛[31m; that tab is no longer active. Press Enter again to run it for {_third.Title}.";
        Assert.Equal(said, palette.Notice);
        Assert.Equal((LogSeverity.Warning, said), (_shell.Problems[^1].Severity, _shell.Problems[^1].Text));
        var lines = palette.Search("> close tab");
        Assert.Equal((PaletteKind.Notice, said), (lines[0].Kind, lines[0].Title));
        Assert.False(lines[0].ForSession);

        // Noch nicht zu sehen gewesen: Auch die neue Zeile zählt nicht.
        Assert.False(palette.Accepts(lines[1]));
        Assert.False(palette.Accepts(close));
        Assert.False(palette.Accepts(lines[0]));
        palette.Seen();
        _clock.Now += InputPause.Quiet;
        Assert.True(palette.Accepts(lines[1]));

        // Ausgeführt, geleert oder neu geöffnet: Es gibt nichts mehr zu sagen.
        palette.Run(lines[1]);
        Assert.Null(palette.Notice);
        Assert.DoesNotContain(palette.Search("> close tab"), line => line.Kind == PaletteKind.Notice);
        _shell.ActiveSession = _second;
        Assert.False(palette.Accepts(lines[1]));
        Assert.NotNull(palette.Notice);
        palette.NoteText(string.Empty);
        Assert.Null(palette.Notice);
    }

    // Die Zeilen gehen als ItemsSource an die Oberfläche: Unter Native AOT nur als echte List<T>, auch mit dem Satz davor.
    [Fact]
    public void The_lines_with_the_notice_are_a_real_list()
    {
        var palette = new CommandPalette(_shell, _clock);
        palette.Open();
        var close = palette.Search("> close tab")[0];
        _shell.CloseSession(_first);
        Assert.False(palette.Accepts(close));

        var lines = palette.Search("> close tab");

        Assert.Equal(PaletteKind.Notice, lines[0].Kind);
        Assert.IsType<List<PaletteItem>>(lines);
        palette.NoteText(string.Empty);
        Assert.IsType<List<PaletteItem>>(palette.Search("> close tab"));
    }

    // Nichts geschah, also gleich noch einmal Enter: Das gilt noch dem Abgelehnten, nicht schon dem neuen Tab.
    [Fact]
    public void Enter_soon_after_a_refusal_does_nothing_at_all()
    {
        var palette = new CommandPalette(_shell, _clock);
        palette.Open();
        var close = palette.Search("> close tab")[0];
        _shell.CloseSession(_first);
        _shell.ActiveSession = _third;
        Assert.False(palette.Accepts(close));
        Assert.True(palette.IsUnseen);
        var (notice, logged) = (palette.Notice, _shell.Output.Count);
        var lines = palette.Search("> close tab");

        // Gezeigt, aber gleich danach Enter, und weiter, solange Enter kommt.
        palette.Seen();
        Assert.False(palette.IsUnseen);
        for (var i = 0; i < 4; i++)
        {
            _clock.Now += TimeSpan.FromMilliseconds(100);
            Assert.False(palette.Accepts(lines[1]));
            Assert.False(palette.Accepts(lines[0]));
        }

        // Kein zweiter Satz, kein neues Ziel: Erst nach einer Pause meint Enter den Tab, der jetzt aktiv ist.
        Assert.Equal((notice, logged), (palette.Notice, _shell.Output.Count));
        Assert.False(palette.IsUnseen);
        _clock.Now += InputPause.Quiet;
        Assert.True(palette.Accepts(lines[1]));
        Assert.Same(_third, _shell.ActiveSession);
    }

    // Enter auf den Satz selbst: Es geschieht nichts, und das Ziel wechselt nicht still zum neuen Tab.
    [Fact]
    public void Enter_on_the_notice_runs_nothing_and_changes_nothing()
    {
        var palette = new CommandPalette(_shell, _clock);
        palette.Open();
        var close = palette.Search("> close tab")[0];
        _shell.CloseSession(_first);
        _shell.ActiveSession = _third;
        Assert.False(palette.Accepts(close));
        var notice = palette.Search("> close tab")[0];
        Assert.Equal(PaletteKind.Notice, notice.Kind);

        Assert.False(palette.Accepts(notice));
        Assert.True(palette.IsUnseen);
        Assert.Equal(notice.Title, palette.Notice);
        palette.Seen();
        _clock.Now += InputPause.Quiet;
        Assert.False(palette.Accepts(notice));
        Assert.Equal(notice.Title, palette.Notice);
        Assert.Equal(PaletteKind.Notice, palette.Search("> close tab")[0].Kind);
    }

    [Theory]
    [InlineData(AppLanguage.German, "Das galt", "Nichts geschehen: Das Menü")]
    [InlineData(AppLanguage.French, "Ceci était destiné", "Rien n’a été fait : le menu")]
    [InlineData(AppLanguage.Spanish, "Esto era para", "No se ha hecho nada: el menú")]
    public void Refusals_are_said_in_every_language(AppLanguage language, string palette, string menu)
    {
        var target = new MenuTarget(_shell);
        var refusing = new CommandPalette(_shell, _clock);
        refusing.Open();
        var close = refusing.Search("> close tab")[0];
        _shell.ActiveSession = _third;
        L.Init(language);
        try
        {
            Assert.True(target.IsTooLate());
            Assert.StartsWith(menu, _shell.Problems[^1].Text, StringComparison.Ordinal);
            Assert.Contains(_first.Title, _shell.Problems[^1].Text, StringComparison.Ordinal);
            Assert.False(refusing.Accepts(close));
            Assert.StartsWith(palette, refusing.Notice, StringComparison.Ordinal);
            Assert.Equal(refusing.Notice, _shell.Problems[^1].Text);
        }
        finally
        {
            L.Init(AppLanguage.English);
        }
    }

    [Fact]
    public void A_menu_entry_that_comes_too_late_says_so()
    {
        var menu = new MenuTarget(_shell);
        Assert.False(menu.IsTooLate());
        Assert.Empty(_shell.Problems);

        _shell.CloseSession(_first);
        Assert.True(menu.IsTooLate());
        Assert.Equal((LogSeverity.Warning, "Nothing was done: the menu was opened for server0, and that tab is no longer active."), (_shell.Problems[^1].Severity, _shell.Problems[^1].Text));
    }

    [Fact]
    public void The_palette_belongs_to_the_session_it_was_opened_for_until_the_field_is_empty()
    {
        var palette = new CommandPalette(_shell, _clock);
        palette.Open();
        var close = palette.Search("> close tab")[0];
        Assert.True(palette.Accepts(close));

        _shell.ActiveSession = _third;
        palette.Search("> close t");
        palette.NoteText("> close");
        Assert.False(palette.Accepts(close));
        palette.Seen();
        _clock.Now += InputPause.Quiet;

        // Geleert beginnt sie von vorn, neu geöffnet auch.
        _shell.ActiveSession = _first;
        palette.NoteText(string.Empty);
        palette.Search("> close tab");
        Assert.True(palette.Accepts(close));
        _shell.ActiveSession = _third;
        palette.Search(string.Empty);
        Assert.True(palette.Accepts(close));
        _shell.ActiveSession = _first;
        _shell.ActiveSession = _third;
        palette.Open();
        Assert.True(palette.Accepts(close));
    }

    [Fact]
    public void What_has_nothing_to_do_with_a_session_always_runs_from_the_palette()
    {
        _shell.SetSnippets([new Snippet("uptime", "uptime", Run: true)]);
        var palette = new CommandPalette(_shell, _clock);
        palette.Open();
        var lines = palette.Search("> ").Concat(palette.Search("server")).ToList();
        _shell.CloseSession(_first);

        Assert.All(lines.Where(line => line.Kind is PaletteKind.Server or PaletteKind.Tab), line => Assert.True(palette.Accepts(line), line.Title));
        foreach (var title in (string[])["Settings", "Help and what's new", "Add server…", "Color scheme: Dracula", "New local terminal"])
        {
            Assert.True(palette.Accepts(lines.First(line => line.Title == title)), title);
        }

        Assert.All(lines.Where(line => line.Kind == PaletteKind.Snippet || line.Title == "Close tab"), line => Assert.True(line.ForSession, line.Title));

        // Ein Tab, den es nicht mehr gibt, wird nicht aktiv.
        var tab = lines.First(line => line.Kind == PaletteKind.Tab && line.Title.Contains("server2", StringComparison.Ordinal));
        _shell.CloseSession(_third);
        var active = _shell.ActiveSession;
        tab.Run();
        Assert.Same(active, _shell.ActiveSession);
    }

    // Wer ohne aktiven Tab nicht geht, hat mit ihm zu tun – außer, was zwischen den Tabs wechselt oder die Ansicht betrifft.
    [Fact]
    public void Every_command_that_needs_a_session_says_so()
    {
        var available = _shell.Commands.Where(command => command.IsAvailable).Select(command => command.Id).ToHashSet();
        _shell.ActiveSession = null;
        var wrong = _shell.Commands
            .Where(command => command.Anywhere && available.Contains(command.Id) && !command.IsAvailable)
            .Select(command => command.Id);

        Assert.Equal(["view.home"], wrong.Where(id => id is not ("session.next" or "session.previous")));
        Assert.All(
            _shell.Commands.Where(command => command.Id.StartsWith("terminal.", StringComparison.Ordinal) && !command.Id.Contains("zoom", StringComparison.OrdinalIgnoreCase)),
            command => Assert.False(command.Anywhere, command.Id));
        Assert.All(["server.logs", "server.details", "session.close", "session.closeOthers", "session.rename", "files.refresh"], id => Assert.False(_shell.Commands.Single(command => command.Id == id).Anywhere));
    }

    // Ein Menü der Windows-App führt einen Befehl nie geradewegs aus: Der träfe, wer dann aktiv ist. Ebenso die Palette.
    [Fact]
    public void No_menu_of_the_app_runs_a_command_past_its_target()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "Sources", "App");
        var files = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories).ToDictionary(file => file, File.ReadAllText);
        Assert.Contains(files.Keys, file => Path.GetFileName(file) == "MainWindow.xaml.cs");
        foreach (var (file, text) in files)
        {
            foreach (var line in text.Split('\n'))
            {
                Assert.False(Regex.IsMatch(line, @"\b(command|item)\.Run\(\)"), $"{file}: {line}");
                Assert.False(Regex.IsMatch(line, @"\.Click \+=.*\bShell\.RunCommand\("), $"{file}: {line}");
            }
        }

        // Was die XAML eines Menüs nennt.
        var handlers = Directory.GetFiles(root, "*.xaml", SearchOption.AllDirectories)
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"<\w*MenuFlyoutItem\b[^>]*?\bClick=""(\w+)""").Select(match => (Code: file + ".cs", Name: match.Groups[1].Value)))
            .ToList();
        Assert.Contains(handlers, handler => handler.Name == "OnMenuUploadClicked");
        foreach (var (code, name) in handlers)
        {
            var text = files[code];
            var start = text.IndexOf($" void {name}(", StringComparison.Ordinal);
            Assert.True(start >= 0, $"{code}: {name}");
            var body = text[start..text.IndexOf("\n\n", start, StringComparison.Ordinal)];
            Assert.False(Regex.IsMatch(body, @"Shell\.RunCommand\(""(terminal|session(?!.newLocal)|server\.logs|server\.load)"), $"{code}: {name}");
        }
    }
}
