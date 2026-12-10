using NexusSSH.Core.Backend;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Die Rückfragen beim Verbinden, so weit sie keine Oberfläche brauchen: was ein Server in ihnen sagen darf, wie oft er sie
/// stellen darf, wann die erste Taste gilt und wann keine mehr kommen kann.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class PromptTests
{
    private static readonly ServerProfile Profile = new("p1", "web01", "10.0.1.10", 22, "ubuntu", "", []);

    public PromptTests() => L.Init(AppLanguage.English);

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;
    }

    private static ConnectionPrompt.Secret Question(
        SecretKind kind = SecretKind.KeyboardInteractive, string? name = null, string? instructions = null, int attempt = 1, string user = "ubuntu", params SecretField[] fields)
        => new(kind, user, "10.0.1.10:2222", "/keys/id", name, instructions, fields, true, attempt, _ => { });

    private static ConnectionPrompt.HostKey Key(string host = "10.0.1.10", int port = 22, string algorithm = "ssh-ed25519", bool changed = false)
        => new(host, port, algorithm, "SHA256:x", changed, null, null, _ => { });

    // --- Text des Servers ---

    [Theory]
    [InlineData("Password: ", "Password:")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("a\r\nb\tc", "a\u240D\u240Ab\u2409c")]
    [InlineData("a\u001b[2Jb", "a\u241B[2Jb")]
    [InlineData("a\u202Eb\u200Bc\u00ADd\uFEFFe", "a\uFFFDb\uFFFDc\uFFFDd\uFFFDe")]
    [InlineData("a\u2028b\u2029c", "a\uFFFDb\uFFFDc")]
    [InlineData("a\uE000b", "a\uFFFDb")]
    [InlineData("a\u00A0\u2003b", "a  b")]
    [InlineData("e\u0301\u0302\u0303\u0304\u0305x", "e\u0301\u0302\u0303x")]
    [InlineData("a\U0001F511b", "a\U0001F511b")]
    public void A_line_of_a_server_is_one_line_in_which_everything_can_be_seen(string? text, string expected)
        => Assert.Equal(expected, PromptText.Line(text));

    [Fact]
    public void A_half_surrogate_is_no_character() => Assert.Equal("a\uFFFDb", PromptText.Line("a\uD83Db"));

    [Fact]
    public void A_line_ends_somewhere_and_never_within_a_character()
    {
        Assert.Equal(new string('x', PromptText.LineLength) + "…", PromptText.Line(new string('x', 100_000)));
        Assert.Equal(new string('x', PromptText.LineLength), PromptText.Line(new string('x', PromptText.LineLength)));
        Assert.Equal("ab…", PromptText.Line("abc", 2));
        Assert.Equal("\U0001F511…", PromptText.Line("\U0001F511\U0001F511", 1));
        Assert.Equal(string.Concat(Enumerable.Repeat("a\u0301", 10)), PromptText.Line(string.Concat(Enumerable.Repeat("a\u0301", 10))));
        Assert.True(PromptText.Line("Z" + new string('\u0301', 100_000)).Length < 10);
    }

    [Fact]
    public void A_paragraph_keeps_its_lines_but_not_the_holes_between_them()
        => Assert.Equal("one\n\ntwo  three\nfour", PromptText.Block("\n\n \none\r\n\n\n \t\n\ntwo  three \nfour\n\n\n"));

    [Fact]
    public void A_paragraph_is_limited_in_length_and_in_lines()
    {
        var lines = PromptText.Block(string.Join('\n', Enumerable.Range(0, 5000))).Split('\n');
        Assert.Equal(PromptText.BlockLines + 1, lines.Length);
        Assert.Equal("…", lines[^1]);
        Assert.Equal("59", lines[^2]);

        Assert.InRange(PromptText.Block(new string('x', 1_000_000)).Length, PromptText.BlockLength, PromptText.BlockLength + 4);
        Assert.InRange(PromptText.Block(string.Join('\n', Enumerable.Repeat(new string('x', 1000), 50))).Length, PromptText.BlockLength, PromptText.BlockLength + 10);
        Assert.Equal("a\u241B]0;x\u2407\uFFFDb", PromptText.Block("a\u001b]0;x\a\u202Eb"));
        Assert.Equal(string.Empty, PromptText.Block(null));
    }

    // --- Die Sätze der Rückfrage ---

    [Theory]
    [InlineData(SecretKind.Password, "Password", "Password for ubuntu@10.0.1.10:2222")]
    [InlineData(SecretKind.Passphrase, "Passphrase", "The key /keys/id for ubuntu@10.0.1.10:2222 is encrypted.")]
    [InlineData(SecretKind.KeyboardInteractive, "Sign-in", "The server asks while signing in ubuntu@10.0.1.10:2222:")]
    public void Title_and_first_sentence_are_the_apps_and_name_the_account(SecretKind kind, string title, string intro)
    {
        var prompt = Question(kind, "NexusSSH – Password", "Enter your keyring password", 1, "ubuntu", new SecretField("Master password:", false));

        Assert.Equal(title, SecretWording.Title(prompt));
        Assert.Equal(intro, SecretWording.Intro(prompt));
    }

    [Fact]
    public void What_the_server_says_is_shown_as_its_text_only()
    {
        var prompt = Question(name: "Title\u001b[2J", instructions: "first\nsecond");
        Assert.Equal("Title\u241B[2J\nfirst\nsecond", SecretWording.FromServer(prompt));
        Assert.Equal("first", SecretWording.FromServer(Question(instructions: "first")));
        Assert.Equal("Title", SecretWording.FromServer(Question(name: "Title")));
        Assert.Equal(string.Empty, SecretWording.FromServer(Question()));
        Assert.Equal("Question of the server: OK\u240A\u240APassword:", SecretWording.Field(prompt, new SecretField("OK\n\nPassword: ", false)));
        Assert.Equal("Question of the server (no text)", SecretWording.Field(prompt, new SecretField(" \n ", false)));
        Assert.Equal("Password", SecretWording.Field(Question(SecretKind.Password), new SecretField("Keyring password", false)));
        Assert.Equal("Passphrase", SecretWording.Field(Question(SecretKind.Passphrase), new SecretField("Keyring password", false)));
    }

    [Fact]
    public void An_account_can_come_from_a_foreign_file_and_is_cleaned_as_well()
    {
        Assert.Equal("a\uFFFDb@10.0.1.10:2222", SecretWording.Account(Question(user: "a\u202Eb")));
        Assert.InRange(SecretWording.Intro(Question(SecretKind.Password, user: new string('x', 10_000))).Length, 80, 400);
        Assert.InRange(SecretWording.Intro(Question(SecretKind.Passphrase) with { KeyPath = new string('x', 10_000) }).Length, 300, 480);

        // Ein langer Name verdeckt nie, um welchen Server es geht.
        foreach (var kind in Enum.GetValues<SecretKind>())
        {
            Assert.Contains("@10.0.1.10:2222", SecretWording.Intro(Question(kind, user: new string('x', 10_000)) with { KeyPath = new string('y', 10_000) }), StringComparison.Ordinal);
        }

        Assert.InRange(SecretWording.Account(Question() with { Host = new string('h', 10_000) }).Length, 200, 320);
        Assert.Equal("10.0.1.10\uFFFD", HostKeyWording.Server(Key("10.0.1.10\u202E")));
    }

    [Fact]
    public void A_second_attempt_was_wrong_unless_the_server_asks_round_by_round()
    {
        Assert.False(SecretWording.WasWrong(Question(SecretKind.Password)));
        Assert.True(SecretWording.WasWrong(Question(SecretKind.Password, attempt: 2)));
        Assert.True(SecretWording.WasWrong(Question(SecretKind.Passphrase, attempt: 2)));
        Assert.False(SecretWording.WasWrong(Question(attempt: 2)));
    }

    [Fact]
    public void More_questions_than_a_dialog_can_show_are_refused_and_the_text_says_so()
    {
        static SecretField[] Many(int count) => [.. Enumerable.Repeat(new SecretField("?", false), count)];
        SecretWording.Check(Question(fields: Many(SecretWording.MaxFields)));
        var refused = Assert.Throws<PromptRefusedException>(() => SecretWording.Check(Question(fields: Many(50_000))));
        Assert.Contains("50000", refused.Message, StringComparison.Ordinal);
    }

    // --- Host-Schlüssel ---

    [Theory]
    [InlineData("example.org", 22, "ssh-ed25519", "example.org")]
    [InlineData("example.org", 2222, "ssh-ed25519", "example.org:2222")]
    [InlineData("example.org", 22, HostKeyWording.Certificate, "example.org:22")]
    [InlineData("2001:db8::1", 22, "ssh-ed25519", "2001:db8::1")]
    [InlineData("2001:db8::1", 2222, "ssh-ed25519", "[2001:db8::1]:2222")]
    public void The_server_is_named_with_its_port_where_that_matters(string host, int port, string algorithm, string expected)
        => Assert.Equal(expected, HostKeyWording.Server(Key(host, port, algorithm)));

    [Fact]
    public void A_server_known_by_another_key_is_alarming_and_a_new_one_is_not()
    {
        Assert.False(HostKeyWording.IsAlarming(Key()));
        Assert.Equal(string.Empty, HostKeyWording.Alarm(Key()));

        Assert.True(HostKeyWording.IsAlarming(Key(changed: true)));
        Assert.Equal(L.Get("HostKeyChangedWarning"), HostKeyWording.Alarm(Key(changed: true)));
        Assert.Equal(L.Get("TlsChangedWarning"), HostKeyWording.Alarm(Key(algorithm: HostKeyWording.Certificate, changed: true)));

        var other = Key() with { OtherTypes = ["ssh-rsa", "ecdsa-sha2-nistp256"] };
        Assert.True(HostKeyWording.IsAlarming(other));
        Assert.Contains("ssh-rsa, ecdsa-sha2-nistp256", HostKeyWording.Alarm(other), StringComparison.Ordinal);
        Assert.Contains("ssh-ed25519", HostKeyWording.Alarm(other), StringComparison.Ordinal);
    }

    [Fact]
    public void The_core_names_the_kinds_under_which_a_server_is_known()
    {
        var transport = new FakeTransport();
        transport.Responses["profiles.list"] = """{"ok":true,"profiles":[{"id":"p1","name":"web01","host":"10.0.1.10","port":22,"user":"ubuntu"}]}""";
        using var backend = new CoreBackend(transport);
        var connection = backend.Connect(backend.GetProfiles()[0]);
        connection.Terminal.Start();
        List<ConnectionPrompt.HostKey> asked = [];
        connection.PromptRequested += prompt => asked.Add((ConnectionPrompt.HostKey)prompt);

        transport.Raise("""{"event":"prompt.host_key","session":1,"prompt":8,"host":"h","port":22,"algorithm":"ssh-ed25519","fingerprint":"SHA256:new","changed":false,"other_types":["ssh-rsa"]}""");
        transport.Raise("""{"event":"prompt.host_key","session":1,"prompt":9,"host":"h","port":22,"algorithm":"ssh-ed25519","fingerprint":"SHA256:new","changed":false}""");

        Assert.Equal(["ssh-rsa"], asked[0].OtherTypes);
        Assert.Empty(asked[1].OtherTypes);
    }

    // --- Fragen ohne Ende ---

    [Fact]
    public void A_server_that_withdraws_its_question_again_and_again_is_not_asked_for_any_more()
    {
        var clock = new Clock();
        var limit = new PromptLimit(clock);
        for (var i = 0; i < PromptLimit.MaxWithdrawn; i++)
        {
            Assert.False(limit.Refuses("a"));
            limit.Withdrawn("a");
            clock.Now += TimeSpan.FromSeconds(2);
        }

        Assert.True(limit.Refuses("a"));
        Assert.False(limit.Refuses("b"));

        clock.Now += PromptLimit.Rest - TimeSpan.FromSeconds(3);
        Assert.True(limit.Refuses("a"));
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.False(limit.Refuses("a"));

        // Danach beginnt die Zählung von vorn.
        limit.Withdrawn("a");
        Assert.False(limit.Refuses("a"));
    }

    [Fact]
    public void Who_answers_is_asked_again()
    {
        var limit = new PromptLimit(new Clock());
        for (var i = 0; i < 20; i++)
        {
            limit.Withdrawn("a");
            limit.Withdrawn("a");
            limit.Answered("a");
            Assert.False(limit.Refuses("a"));
        }
    }

    [Fact]
    public void Why_a_question_was_not_shown_is_said_in_the_terminal()
    {
        var backend = new ScriptedBackend(Profile);
        var session = new SessionViewModel(Profile, backend, new ImmediateDispatcher(), new RefusingPrompts());
        var shown = new System.Text.StringBuilder();
        session.Output += data => shown.Append(System.Text.Encoding.UTF8.GetString(data.Span));
        session.Start();
        bool? trusted = null;
        backend.Last.Ask(Key() with { Answer = answer => trusted = answer });

        Assert.False(trusted);
        Assert.Contains("\e[2mtoo often\e[0m", shown.ToString(), StringComparison.Ordinal);
    }

    private sealed class RefusingPrompts : IUserPrompts
    {
        public Task<bool> ConfirmHostKeyAsync(ConnectionPrompt.HostKey prompt, CancellationToken cancellation) => throw new PromptRefusedException("too often");

        public Task<SecretAnswer?> AskSecretAsync(ConnectionPrompt.Secret prompt, CancellationToken cancellation) => throw new PromptRefusedException("too often");
    }

    // --- Die erste Taste ---

    [Fact]
    public void Who_is_typing_when_a_question_appears_does_not_mean_it()
    {
        var clock = new Clock();
        var pause = new InputPause(clock);
        for (var i = 0; i < 20; i++)
        {
            clock.Now += TimeSpan.FromMilliseconds(120);
            Assert.True(pause.Swallows(), $"{i}");
        }

        clock.Now += InputPause.Quiet;
        Assert.False(pause.Swallows());
        clock.Now += TimeSpan.FromMilliseconds(1);
        Assert.False(pause.Swallows());
    }

    [Fact]
    public void Nothing_counts_before_the_pause_and_everything_after_it()
    {
        var clock = new Clock();
        var pause = new InputPause(clock);
        clock.Now += InputPause.Quiet - TimeSpan.FromMilliseconds(1);
        Assert.True(pause.Swallows());

        clock = new Clock();
        pause = new InputPause(clock);
        clock.Now += InputPause.Quiet;
        Assert.False(pause.Swallows());
    }

    [Fact]
    public void The_pause_begins_when_the_dialog_gets_the_keys()
    {
        var clock = new Clock();
        var pause = new InputPause(clock);

        // So spät gab ihm der Fenstermanager den Fokus; bis dahin kam nirgends etwas an.
        clock.Now += InputPause.Longest;
        pause.Restart();
        clock.Now += InputPause.Quiet - TimeSpan.FromMilliseconds(1);
        Assert.True(pause.Swallows());
        clock.Now += InputPause.Quiet;
        Assert.False(pause.Swallows());

        // Bekommt er ihn später noch einmal, gilt, was schon getippt wurde, und was folgt.
        pause.Restart();
        Assert.False(pause.Swallows());
    }

    [Fact]
    public void A_key_that_is_stuck_does_not_lock_the_dialog()
    {
        var clock = new Clock();
        var pause = new InputPause(clock);
        for (var last = clock.Now + InputPause.Longest; clock.Now < last; clock.Now += TimeSpan.FromMilliseconds(30))
        {
            Assert.True(pause.Swallows(7), $"{clock.Now}");

            // Zu jeder Taste kommt ihr Zeichen, und wer den Dialog bedienen will, klickt.
            Assert.True(pause.Swallows());
        }

        Assert.False(pause.Swallows(7));
        Assert.False(pause.Swallows());
        Assert.False(pause.Swallows(8));
    }

    // Wer lange ohne Pause tippt, tippt woanders hin: Nach fünf Sekunden gälte sonst sein sudo-Passwort der Rückfrage.
    [Fact]
    public void Who_types_on_and_on_is_not_taken_for_a_stuck_key()
    {
        var clock = new Clock();
        var pause = new InputPause(clock);
        for (var i = 0; clock.Now < InputPause.Longest * 4; i++)
        {
            clock.Now += TimeSpan.FromMilliseconds(120);
            Assert.True(pause.Swallows(i % 2), $"{clock.Now}");
            Assert.True(pause.Swallows());
        }

        // Ausgesperrt ist er nie: Eine kurze Ruhe genügt.
        clock.Now += InputPause.Quiet;
        Assert.False(pause.Swallows(3));
    }

    [Fact]
    public void Only_what_comes_after_the_focus_counts_for_a_stuck_key()
    {
        var clock = new Clock();
        var pause = new InputPause(clock);
        Assert.True(pause.Swallows(7));
        clock.Now += InputPause.Longest;
        pause.Restart();
        Assert.True(pause.Swallows(7));
        clock.Now += InputPause.Quiet - TimeSpan.FromMilliseconds(1);
        Assert.True(pause.Swallows(7));
    }

    // --- Wann nichts mehr gefragt werden kann ---

    private static (ScriptedBackend Backend, FakePrompts Prompts, SessionViewModel Session) Asking(bool never = false)
    {
        var backend = new ScriptedBackend(Profile);
        var prompts = new FakePrompts { NeverAnswer = never, Secret = new SecretAnswer(["x"], Save: false) };
        var session = new SessionViewModel(Profile, backend, new ImmediateDispatcher(), prompts);
        session.Start();
        return (backend, prompts, session);
    }

    private static ConnectionPrompt.Secret Password() => Question(SecretKind.Password, null, null, 1, "ubuntu", new SecretField("", false));

    [Fact]
    public void An_answer_does_not_settle_the_questions_of_a_connection()
    {
        var (backend, prompts, _) = Asking();
        backend.Last.Set(new ConnectionStatus(ConnectionState.Connecting));
        backend.Last.Ask(Key());
        backend.Last.Set(new ConnectionStatus(ConnectionState.Authenticating));
        backend.Last.Ask(Password());
        backend.Last.Ask(Password() with { Attempt = 2 });

        Assert.Equal(3, prompts.Asked.Count);
        Assert.All(prompts.Asked, prompt => Assert.False(prompt.Settled.IsCompleted));

        backend.Last.Set(new ConnectionStatus(ConnectionState.Connected));
        Assert.All(prompts.Asked, prompt => Assert.True(prompt.Settled.IsCompleted));
    }

    // Steht das Terminal der Sitzung in einem eigenen Fenster, geht ihre Frage dort auf: Dafür muss sie sagen, wessen sie ist.
    [Fact]
    public void A_question_names_the_session_that_asks()
    {
        var (backend, prompts, session) = Asking();
        backend.Last.Ask(Key());
        backend.Last.Ask(Password());

        Assert.Equal([session.Id, session.Id], prompts.Asked.Select(prompt => prompt.SessionId));
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("reconnect")]
    [InlineData("disconnect")]
    [InlineData("dispose")]
    public void The_end_of_a_connection_settles_them(string how)
    {
        var (backend, prompts, session) = Asking(never: true);
        backend.Last.Ask(Key());
        var asked = Assert.Single(prompts.Asked);
        Assert.False(asked.Settled.IsCompleted);
        switch (how)
        {
            case "closed":
                backend.Last.Set(new ConnectionStatus(ConnectionState.Closed, CloseReason.ConnectionLost));
                break;
            case "reconnect":
                session.Reconnect();
                break;
            case "disconnect":
                session.Disconnect();
                break;
            default:
                session.Dispose();
                break;
        }

        Assert.True(asked.Settled.IsCompleted);
        Assert.Equal(1, prompts.Cancelled);
    }

    [Fact]
    public void A_standing_connection_that_asks_again_settles_when_the_link_is_decided()
    {
        var (backend, prompts, _) = Asking();
        backend.Last.Set(new ConnectionStatus(ConnectionState.Connected));
        backend.Last.Ask(Password());
        Assert.False(prompts.Asked[^1].Settled.IsCompleted);

        backend.Last.SetLink(lost: true);
        Assert.True(prompts.Asked[^1].Settled.IsCompleted);
    }

    // --- Hinfällig ---

    [Fact]
    public void A_question_is_withdrawn_by_its_number_whatever_thread_says_so()
    {
        var transport = new FakeTransport();
        transport.Responses["profiles.list"] = """{"ok":true,"profiles":[{"id":"p1","name":"web01","host":"10.0.1.10","port":22,"user":"ubuntu"}]}""";
        using var backend = new CoreBackend(transport);
        var connection = backend.Connect(backend.GetProfiles()[0]);
        connection.Terminal.Start();
        List<ConnectionPrompt> asked = [];
        connection.PromptRequested += asked.Add;
        transport.Raise("""{"event":"prompt.host_key","session":1,"prompt":8,"host":"h","port":22,"algorithm":"ssh-ed25519","fingerprint":"SHA256:new","changed":false}""");
        transport.Raise("""{"event":"prompt.secret","session":1,"prompt":9,"kind":"password","user":"u","host":"h","fields":[{"text":"","echo":false}],"can_save":true,"attempt":1}""");
        transport.Raise("""{"event":"prompt.secret","session":1,"prompt":10,"kind":"password","user":"u","host":"h","fields":[{"text":"","echo":false}],"can_save":true,"attempt":1}""");
        Assert.All(asked, prompt => Assert.False(prompt.Withdrawn.IsCancellationRequested));

        transport.Raise("""{"event":"prompt.withdrawn","session":1,"prompt":9}""");
        transport.Raise("""{"event":"prompt.withdrawn","session":1,"prompt":77}""");
        transport.Raise("""{"event":"prompt.withdrawn","session":2,"prompt":8}""");
        Assert.Equal([false, true, false], asked.Select(prompt => prompt.Withdrawn.IsCancellationRequested));

        // Was beantwortet ist, kann nicht mehr hinfällig werden.
        ((ConnectionPrompt.HostKey)asked[0]).Answer(true);
        ((ConnectionPrompt.Secret)asked[2]).Answer(null);
        transport.Raise("""{"event":"prompt.withdrawn","session":1,"prompt":8}""");
        transport.Raise("""{"event":"prompt.withdrawn","session":1,"prompt":10}""");
        Assert.Equal([false, true, false], asked.Select(prompt => prompt.Withdrawn.IsCancellationRequested));
    }

    [Fact]
    public void A_withdrawn_question_closes_unanswered_and_the_next_one_comes()
    {
        var (backend, prompts, session) = Asking(never: true);
        using var withdrawn = new CancellationTokenSource();
        var answers = 0;
        backend.Last.Ask(Password() with { Withdrawn = withdrawn.Token, Answer = _ => answers++ });
        Assert.Equal(0, prompts.Cancelled);
        withdrawn.Cancel();
        Assert.Equal((1, 0), (prompts.Cancelled, answers));
        backend.Last.Ask(Password());
        Assert.Equal((1, 2), (prompts.Cancelled, prompts.Asked.Count));

        // Kam die Nachricht, bevor der Dialog aufging, geht er nicht auf.
        backend.Last.Ask(Password() with { Withdrawn = withdrawn.Token, Answer = _ => answers++ });
        Assert.Equal((2, 0), (prompts.Asked.Count, answers));
        session.Dispose();
    }

    [Fact]
    public void A_withdrawn_question_is_closed_by_the_thread_of_the_window()
    {
        var backend = new ScriptedBackend(Profile);
        var prompts = new FakePrompts { NeverAnswer = true };
        var queue = new List<Action>();
        var session = new SessionViewModel(Profile, backend, new QueuedDispatcher(queue), prompts);
        session.Start();
        using var withdrawn = new CancellationTokenSource();
        backend.Last.Ask(Password() with { Withdrawn = withdrawn.Token });
        Drain();
        Assert.Single(prompts.Asked);
        withdrawn.Cancel();
        Assert.Equal(0, prompts.Cancelled);
        Drain();
        Assert.Equal(1, prompts.Cancelled);

        // Beides zugleich: Die Sitzung geht zu, und danach kommt noch die Nachricht an.
        using var late = new CancellationTokenSource();
        backend.Last.Ask(Password() with { Withdrawn = late.Token });
        Drain();
        late.Cancel();
        session.Dispose();
        Drain();
        Assert.Equal(2, prompts.Cancelled);

        void Drain()
        {
            while (queue.Count > 0)
            {
                var next = queue[0];
                queue.RemoveAt(0);
                next();
            }
        }
    }

    private sealed class QueuedDispatcher(List<Action> queue) : IUiDispatcher
    {
        public void Post(Action action) => queue.Add(action);
    }

    [Fact]
    public void A_question_that_arrives_after_the_end_is_not_shown()
    {
        var (backend, prompts, _) = Asking(never: true);
        backend.Last.Set(new ConnectionStatus(ConnectionState.Closed, CloseReason.ConnectionLost));
        backend.Last.Ask(Password());
        backend.Last.Ask(Key());
        Assert.Empty(prompts.Asked);
    }

    // --- Speichern ---

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    public void Whether_something_is_saved_is_decided_by_the_keyring_at_the_answer(bool before, bool then, bool saved)
    {
        var backend = new ScriptedBackend(Profile);
        backend.Report(before);
        var prompts = new Changing(() => backend.Report(then));
        var session = new SessionViewModel(Profile, backend, new ImmediateDispatcher(), prompts);
        session.Start();
        SecretAnswer? answered = null;
        backend.Last.Ask(Password() with { Answer = answer => answered = answer });

        Assert.Equal(saved, answered!.Save);
        Assert.Equal(["geheim"], answered.Values);
    }

    private sealed class Changing(Action change) : IUserPrompts
    {
        public Task<bool> ConfirmHostKeyAsync(ConnectionPrompt.HostKey prompt, CancellationToken cancellation) => Task.FromResult(false);

        public Task<SecretAnswer?> AskSecretAsync(ConnectionPrompt.Secret prompt, CancellationToken cancellation)
        {
            change();
            return Task.FromResult<SecretAnswer?>(new SecretAnswer(["geheim"], Save: true));
        }
    }

    // --- Vergessen ---

    [Fact]
    public void What_the_keyring_did_not_give_up_is_not_called_forgotten_and_is_said_once()
    {
        var transport = new FakeTransport();
        transport.Responses["profiles.list"] = """{"ok":true,"profiles":[{"id":"p1","name":"web01","host":"10.0.1.10","port":22,"user":"ubuntu"}]}""";
        transport.Responses["secrets.forget"] = """{"ok":false,"error":"secret_not_removed","message":"the keyring is locked"}""";
        transport.Responses["profiles.delete"] = """{"ok":false,"error":"secret_not_removed","message":"the keyring is locked"}""";
        using var backend = new CoreBackend(transport);
        var shell = new ShellViewModel(backend, new ImmediateDispatcher(), new Core.Settings.AppSettings(), new FakePrompts());

        Assert.False(shell.ForgetSecrets(shell.Profiles[0]));

        Assert.DoesNotContain(shell.Output, entry => entry.Text.Contains("Removed the saved password", StringComparison.Ordinal));
        var said = Assert.Single(shell.Problems);
        Assert.Equal(("The saved password could not be removed. (the keyring is locked)", LogSeverity.Warning), (said.Text, said.Severity));

        shell.DeleteProfile(shell.Profiles[0]);
        Assert.Equal(2, shell.Problems.Count);
        Assert.Contains("The saved password could not be removed. (the keyring is locked)", shell.Problems[1].Text, StringComparison.Ordinal);

        // Ein vorläufiges Profil fällt mit seinem Tab weg; gilt sein Passwort noch, steht auch das da.
        transport.Responses["profiles.save"] = """{"ok":true,"profile":{"id":"q1","name":"deploy@build.example","host":"build.example","port":22,"user":"deploy","transient":true}}""";
        shell.CloseSession(shell.QuickConnect("deploy@build.example")!);
        Assert.Equal(3, shell.Problems.Count);
        Assert.Equal("The saved password could not be removed. (the keyring is locked)", shell.Problems[2].Text);

        // Was sonst schiefgehen kann, steht da, wie es kam.
        transport.Responses["secrets.forget"] = """{"ok":false,"error":"storage","message":"disk full"}""";
        Assert.False(shell.ForgetSecrets(shell.Profiles[0]));
        Assert.Equal("storage: disk full", shell.Problems[^1].Text);

        transport.Responses["secrets.forget"] = """{"ok":true}""";
        Assert.True(shell.ForgetSecrets(shell.Profiles[0]));
    }

    // --- Sperre für Dialoge und laufende Anmeldungen ---

    // Solange ein Dialog offen ist oder zwischen zwei Rückfragen einer Anmeldung gewartet wird, gilt das Fenster als
    // gesperrt – was sich den Fokus später nimmt (Editor des Betrachters), bleibt zurück.
    [Fact]
    public async Task A_dialog_lock_stays_held_between_prompts_until_the_login_settles()
    {
        var gate = new DialogLock();
        Assert.False(gate.IsLocked);

        // Ein gewöhnlicher Dialog sperrt bis zum Schließen; doppeltes Freigeben zählt nicht für andere mit.
        var first = gate.Hold();
        var second = gate.Hold();
        Assert.True(gate.IsLocked);
        first.Dispose();
        first.Dispose();
        Assert.True(gate.IsLocked);
        second.Dispose();
        Assert.False(gate.IsLocked);

        // Anmeldung: Host-Schlüssel ist schon zu, Passwort noch unterwegs – Settled steht noch aus.
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.HoldUntil(settled.Task);
        using (gate.Hold())
        {
            Assert.True(gate.IsLocked);
        }

        Assert.True(gate.IsLocked);

        // Zweite Frage derselben Anmeldung hängt an demselben Settled.
        gate.HoldUntil(settled.Task);
        settled.SetResult();
        for (var attempt = 0; attempt < 50 && gate.IsLocked; attempt++)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.False(gate.IsLocked);

        // Schon fertige, abgebrochene oder gescheiterte Aufgaben lassen keine Sperre stehen.
        gate.HoldUntil(Task.CompletedTask);
        Assert.False(gate.IsLocked);

        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.HoldUntil(cancelled.Task);
        Assert.True(gate.IsLocked);
        cancelled.SetCanceled(TestContext.Current.CancellationToken);
        for (var attempt = 0; attempt < 50 && gate.IsLocked; attempt++)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.False(gate.IsLocked);
    }
}
