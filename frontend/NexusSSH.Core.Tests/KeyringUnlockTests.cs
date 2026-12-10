using NexusSSH.Core.Backend;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Wenn der Linux-Schlüsselbund entsperrt wird (<c>secrets.unlock</c>), hält die App eigene Passwort-Rückfragen
/// zurück, bis das Entsperren durch ist, abgelehnt wurde oder die 60-Sekunden-Frist abgelaufen ist.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class KeyringUnlockTests
{
    private const string PromptSecretJson =
        """{"event":"prompt.secret","session":1,"prompt":7,"kind":"password","user":"ubuntu","host":"10.0.1.10","fields":[{"text":"","echo":false}],"can_save":true,"attempt":1}""";

    private static readonly ServerProfile Profile = new("p1", "web01", "10.0.1.10", 22, "ubuntu", "", []);

    public KeyringUnlockTests() => L.Init(AppLanguage.English);

    private static CoreBackend CreateBackend(FakeTransport transport, string? persistent = null, string? unlocking = null)
    {
        var fields = new List<string> { "\"ok\":true", "\"profiles\":[]" };
        if (persistent is not null)
        {
            fields.Add($"\"secrets_persistent\":{persistent}");
        }

        if (unlocking is not null)
        {
            fields.Add($"\"secrets_unlocking\":{unlocking}");
        }

        transport.Responses["profiles.list"] = "{" + string.Join(",", fields) + "}";
        return new CoreBackend(transport);
    }

    private static SessionViewModel CreateSession(CoreBackend backend, FakePrompts prompts, FakeClock clock)
        => new(Profile, backend, new ImmediateDispatcher(), prompts) { KeyringTime = clock };

    [Fact]
    public void Core_unlock_state_defaults_to_false_and_tracks_unlock_events()
    {
        var transport = new FakeTransport();
        var backend = CreateBackend(transport, "false");
        var changes = 0;
        backend.SecretsUnlockingChanged += () => changes++;

        // Unter Windows sendet der Kern nie `secrets.unlock`: Der Zustand bleibt immer false.
        Assert.False(backend.SecretsUnlocking);

        transport.Raise("""{"event":"secrets.unlock","state":"unlocking"}""");
        Assert.True(backend.SecretsUnlocking);
        Assert.Equal(1, changes);

        // Wiederholtes `unlocking` meldet keine zweite Änderung.
        transport.Raise("""{"event":"secrets.unlock","state":"unlocking"}""");
        Assert.True(backend.SecretsUnlocking);
        Assert.Equal(1, changes);

        transport.Raise("""{"event":"secrets.unlock","state":"unlocked"}""");
        Assert.False(backend.SecretsUnlocking);
        Assert.Equal(2, changes);

        transport.Raise("""{"event":"secrets.unlock","state":"declined"}""");
        Assert.False(backend.SecretsUnlocking);
        Assert.Equal(2, changes);

        transport.Raise("""{"event":"secrets.unlock","state":"unlocking"}""");
        Assert.True(backend.SecretsUnlocking);
        Assert.Equal(3, changes);

        transport.Raise("""{"event":"secrets.unlock","state":"declined"}""");
        Assert.False(backend.SecretsUnlocking);
        Assert.Equal(4, changes);

        // Fehlender oder unbekannter Zustand ändert nichts.
        transport.Raise("""{"event":"secrets.unlock"}""");
        transport.Raise("""{"event":"secrets.unlock","state":"unknown"}""");
        Assert.False(backend.SecretsUnlocking);
        Assert.Equal(4, changes);

        // Beim Beenden des Backends bleibt kein Wartender hängen.
        transport.Raise("""{"event":"secrets.unlock","state":"unlocking"}""");
        Assert.True(backend.SecretsUnlocking);
        Assert.Equal(5, changes);

        backend.Dispose();
        Assert.False(backend.SecretsUnlocking);
        Assert.Equal(6, changes);
    }

    [Fact]
    public void Password_prompt_is_held_while_keyring_is_unlocking_and_shown_after_decline()
    {
        var transport = new FakeTransport();
        using var backend = CreateBackend(transport, "false");
        var prompts = new FakePrompts { Secret = new SecretAnswer(["geheim"], Save: true) };
        var clock = new FakeClock();
        using var session = CreateSession(backend, prompts, clock);
        session.Start();

        transport.Raise("""{"event":"secrets.unlock","state":"unlocking"}""");
        transport.Raise(PromptSecretJson);

        Assert.Empty(prompts.Asked);
        Assert.Empty(transport.Sent("prompt.answer"));

        transport.Raise("""{"event":"secrets.unlock","state":"declined"}""");

        var asked = Assert.IsType<ConnectionPrompt.Secret>(Assert.Single(prompts.Asked));
        Assert.Equal(L.Get("SecretsNotKept"), asked.NotKept);
        var answer = Assert.Single(transport.Sent("prompt.answer"));
        Assert.Equal(7UL, answer.GetProperty("prompt").GetUInt64());
        Assert.Equal("geheim", answer.GetProperty("values")[0].GetString());
        Assert.False(answer.GetProperty("save").GetBoolean());
    }

    [Fact]
    public void Password_prompt_waits_until_unlocked_and_then_offers_to_save()
    {
        var transport = new FakeTransport();
        using var backend = CreateBackend(transport, "false");
        var prompts = new FakePrompts { Secret = new SecretAnswer(["geheim"], Save: true) };
        var clock = new FakeClock();
        using var session = CreateSession(backend, prompts, clock);
        session.Start();

        transport.Raise("""{"event":"secrets.unlock","state":"unlocking"}""");
        transport.Raise(PromptSecretJson);
        Assert.Empty(prompts.Asked);

        // Der Kern meldet zuerst `secrets.persistent: true`, dann `secrets.unlock: unlocked`.
        transport.Raise("""{"event":"secrets.persistent","persistent":true}""");
        Assert.Empty(prompts.Asked);

        transport.Raise("""{"event":"secrets.unlock","state":"unlocked"}""");

        var asked = Assert.IsType<ConnectionPrompt.Secret>(Assert.Single(prompts.Asked));
        Assert.Null(asked.NotKept);
        var answer = Assert.Single(transport.Sent("prompt.answer"));
        Assert.True(answer.GetProperty("save").GetBoolean());
    }

    [Fact]
    public void Password_prompt_falls_back_after_sixty_second_deadline_if_core_never_ends_unlock()
    {
        var transport = new FakeTransport();
        using var backend = CreateBackend(transport, "false");
        var prompts = new FakePrompts { Secret = new SecretAnswer(["geheim"], Save: false) };
        var clock = new FakeClock();
        using var session = CreateSession(backend, prompts, clock);
        session.Start();

        Assert.Equal(TimeSpan.FromSeconds(60), SessionViewModel.KeyringUnlockLimit);

        transport.Raise("""{"event":"secrets.unlock","state":"unlocking"}""");
        transport.Raise(PromptSecretJson);

        clock.Advance(SessionViewModel.KeyringUnlockLimit - TimeSpan.FromSeconds(1));
        Assert.Empty(prompts.Asked);
        Assert.Empty(transport.Sent("prompt.answer"));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Single(prompts.Asked);
        Assert.Single(transport.Sent("prompt.answer"));
    }

    [Fact]
    public void Withdrawn_or_disconnected_prompt_while_waiting_for_keyring_is_never_shown()
    {
        // Rückfrage vom Kern zurückgezogen, bevor das Entsperren endet.
        var transport = new FakeTransport();
        using (var backend = CreateBackend(transport, "false"))
        {
            var prompts = new FakePrompts { Secret = new SecretAnswer(["geheim"], Save: false) };
            var clock = new FakeClock();
            using var session = CreateSession(backend, prompts, clock);
            session.Start();

            transport.Raise("""{"event":"secrets.unlock","state":"unlocking"}""");
            transport.Raise(PromptSecretJson);
            Assert.Empty(prompts.Asked);

            transport.Raise("""{"event":"prompt.withdrawn","session":1,"prompt":7}""");
            transport.Raise("""{"event":"secrets.unlock","state":"declined"}""");
            clock.Advance(SessionViewModel.KeyringUnlockLimit);

            Assert.Empty(prompts.Asked);
            Assert.Empty(transport.Sent("prompt.answer"));
        }

        // Benutzer trennt die Sitzung, während noch auf den Schlüsselbund gewartet wird.
        var transport2 = new FakeTransport();
        using (var backend = CreateBackend(transport2, "false"))
        {
            var prompts = new FakePrompts { Secret = new SecretAnswer(["geheim"], Save: false) };
            var clock = new FakeClock();
            using var session = CreateSession(backend, prompts, clock);
            session.Start();

            transport2.Raise("""{"event":"secrets.unlock","state":"unlocking"}""");
            transport2.Raise(PromptSecretJson);
            Assert.Empty(prompts.Asked);

            session.Disconnect();
            transport2.Raise("""{"event":"secrets.unlock","state":"declined"}""");
            clock.Advance(SessionViewModel.KeyringUnlockLimit);

            Assert.Empty(prompts.Asked);
            Assert.Empty(transport2.Sent("prompt.answer"));
        }
    }

    [Fact]
    public void When_keyring_is_not_unlocking_prompt_is_shown_immediately()
    {
        var transport = new FakeTransport();
        using var backend = CreateBackend(transport);
        var prompts = new FakePrompts { Secret = new SecretAnswer(["geheim"], Save: true) };
        var clock = new FakeClock();
        using var session = CreateSession(backend, prompts, clock);
        session.Start();

        transport.Raise(PromptSecretJson);

        var asked = Assert.IsType<ConnectionPrompt.Secret>(Assert.Single(prompts.Asked));
        Assert.Null(asked.NotKept);
        var answer = Assert.Single(transport.Sent("prompt.answer"));
        Assert.Equal("geheim", answer.GetProperty("values")[0].GetString());
        Assert.True(answer.GetProperty("save").GetBoolean());
    }

    [Fact]
    public void Core_started_while_unlock_is_running_reads_state_from_profiles_list_and_holds_prompt()
    {
        var transport = new FakeTransport();
        using var backend = CreateBackend(transport, persistent: "false", unlocking: "true");
        var changes = 0;
        backend.SecretsUnlockingChanged += () => changes++;

        Assert.True(backend.SecretsUnlocking);

        var prompts = new FakePrompts { Secret = new SecretAnswer(["geheim"], Save: true) };
        var clock = new FakeClock();
        using var session = CreateSession(backend, prompts, clock);
        session.Start();

        transport.Raise(PromptSecretJson);
        Assert.Empty(prompts.Asked);

        // Ein nachlaufendes `unlocking` meldet keine zweite Änderung.
        transport.Raise("""{"event":"secrets.unlock","state":"unlocking"}""");
        Assert.True(backend.SecretsUnlocking);
        Assert.Equal(0, changes);

        transport.Raise("""{"event":"secrets.persistent","persistent":true}""");
        transport.Raise("""{"event":"secrets.unlock","state":"unlocked"}""");

        Assert.False(backend.SecretsUnlocking);
        Assert.Equal(1, changes);
        var asked = Assert.IsType<ConnectionPrompt.Secret>(Assert.Single(prompts.Asked));
        Assert.Null(asked.NotKept);
        var answer = Assert.Single(transport.Sent("prompt.answer"));
        Assert.True(answer.GetProperty("save").GetBoolean());
    }

    [Fact]
    public void Profiles_list_response_does_not_overwrite_a_newer_unlock_event()
    {
        using var transport = new RacingTransport();
        using var backend = new CoreBackend(transport);

        Assert.False(backend.SecretsUnlocking);
    }

    [Fact]
    public void Withdrawn_prompt_just_as_unlock_ends_is_never_shown()
    {
        var transport = new FakeTransport();
        using var backend = CreateBackend(transport, persistent: "false", unlocking: "true");
        var prompts = new FakePrompts { Secret = new SecretAnswer(["geheim"], Save: false) };
        var clock = new FakeClock();
        var dispatcher = new QueuedDispatcher();
        using var session = new SessionViewModel(Profile, backend, dispatcher, prompts) { KeyringTime = clock };
        session.Start();
        dispatcher.Drain();

        transport.Raise(PromptSecretJson);
        dispatcher.Drain();
        Assert.Empty(prompts.Asked);

        // Das Entsperren endet zuerst (reiht die Fortsetzung ein), direkt danach zieht der Kern die Rückfrage zurück
        // (bricht prompt.Withdrawn ab, bevor die Dispatcher-Aktion für either.Cancel() läuft).
        transport.Raise("""{"event":"secrets.unlock","state":"declined"}""");
        transport.Raise("""{"event":"prompt.withdrawn","session":1,"prompt":7}""");
        dispatcher.Drain();

        Assert.Empty(prompts.Asked);
        Assert.Empty(transport.Sent("prompt.answer"));
    }

    /// <summary>Meldet während <c>profiles.list</c> bereits <c>unlocked</c>, bevor die ältere Antwort zurückkehrt.</summary>
    private sealed class RacingTransport : ICoreTransport
    {
        public event Action<string>? Event;
        public event Action<ulong, ReadOnlyMemory<byte>>? Output
        {
            add { }
            remove { }
        }

        public string Request(string json)
        {
            if (json.Contains("profiles.list", StringComparison.Ordinal))
            {
                Event?.Invoke("""{"event":"secrets.unlock","state":"unlocked"}""");
                return """{"ok":true,"profiles":[],"secrets_persistent":false,"secrets_unlocking":true}""";
            }

            return """{"ok":true}""";
        }

        public bool Write(ulong session, ReadOnlySpan<byte> data) => true;

        public void Dispose() => Event = null;
    }

    /// <summary>Sammelt UI-Aufgaben, damit Tests ihre Reihenfolge genau steuern können.</summary>
    private sealed class QueuedDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _queue = new();

        public void Post(Action action) => _queue.Enqueue(action);

        public void Drain()
        {
            while (_queue.Count > 0)
            {
                _queue.Dequeue()();
            }
        }
    }

    /// <summary>Nachgespielte Uhr für <see cref="SessionViewModel.KeyringTime"/>: keine echte Wartezeit.</summary>
    private sealed class FakeClock : TimeProvider
    {
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, dueTime);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            _now += delta;
            foreach (var timer in _timers.ToArray())
            {
                timer.Check(_now);
            }
        }

        private sealed class FakeTimer : ITimer
        {
            private readonly FakeClock _clock;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private DateTimeOffset? _due;
            private bool _disposed;

            public FakeTimer(FakeClock clock, TimerCallback callback, object? state, TimeSpan initialDueTime)
            {
                _clock = clock;
                _callback = callback;
                _state = state;
                _due = initialDueTime == Timeout.InfiniteTimeSpan ? null : clock._now + initialDueTime;
            }

            public void Check(DateTimeOffset now)
            {
                if (_disposed || _due is not { } due || now < due)
                {
                    return;
                }

                _due = null;
                _callback(_state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed)
                {
                    return false;
                }

                _due = dueTime == Timeout.InfiniteTimeSpan ? null : _clock._now + dueTime;
                return true;
            }

            public void Dispose()
            {
                _disposed = true;
                _due = null;
                _clock._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
