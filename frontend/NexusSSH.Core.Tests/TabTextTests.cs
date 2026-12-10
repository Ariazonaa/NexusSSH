using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>Was ein Reiter sagt, als Text – nichts davon nur als Farbe oder Zeichen.</summary>
[Collection(LanguageCollection.Name)]
public sealed class TabTextTests
{
    private static (ShellViewModel Shell, SessionViewModel Session, ScriptedBackend Backend) Open()
    {
        var backend = new ScriptedBackend(new ServerProfile("p", "web01", "web01.example", 22, "anna", string.Empty, []));
        var shell = TestShell.Create(backend);
        return (shell, shell.OpenSession(shell.Profiles[0]), backend);
    }

    [Fact]
    public void The_name_says_title_and_state()
    {
        var (_, session, backend) = Open();
        Assert.Equal("web01, Disconnected", TabText.Name(session));
        Assert.Equal(TabDot.Offline, TabText.Dot(session));

        session.Start();
        backend.Last.Set(new ConnectionStatus(ConnectionState.Connecting));
        Assert.Equal("web01, Connecting …", TabText.Name(session));
        Assert.Equal(TabDot.Busy, TabText.Dot(session));

        backend.Last.Set(new ConnectionStatus(ConnectionState.Connected));
        Assert.Equal("web01, Connected", TabText.Name(session));
        Assert.Equal(TabDot.Online, TabText.Dot(session));
        Assert.Equal($"{session.Profile.Address} · Connected", TabText.Tip(session));

        backend.Last.Set(new ConnectionStatus(ConnectionState.Closed));
        Assert.Equal("web01, Disconnected", TabText.Name(session));
        Assert.Equal(TabDot.Offline, TabText.Dot(session));
    }

    [Fact]
    public void Each_mark_is_a_word()
    {
        var (shell, session, backend) = Open();
        session.Start();
        backend.Last.Set(new ConnectionStatus(ConnectionState.Connected));
        shell.TogglePin(session);
        shell.ToggleSilenceWatch(session);
        shell.Split(sideBySide: true);

        Assert.Equal("web01, Connected, Pinned, Split, Watching for silence", TabText.Name(session));
        Assert.Equal($"{session.Profile.Address} · Connected · Pinned · Split · Watching for silence", TabText.Tip(session));
    }

    [Fact]
    public void Output_and_the_bell_in_the_background_are_words()
    {
        var (shell, session, backend) = Open();
        session.Start();
        var connection = backend.Last;
        connection.Set(new ConnectionStatus(ConnectionState.Connected));
        shell.OpenSession(shell.Profiles[0]);

        connection.Emit("x");
        Assert.EndsWith(", New output", TabText.Name(session), StringComparison.Ordinal);

        shell.OnTerminalBell(session);
        Assert.EndsWith(", Bell", TabText.Name(session), StringComparison.Ordinal);
        Assert.DoesNotContain("New output", TabText.Name(session), StringComparison.Ordinal);

        shell.ActiveSession = session;
        Assert.Equal("web01, Connected", TabText.Name(session));
    }

    // Ein Titel vom Server steht am Reiter, wie unter Windows – als Text, gesäubert von der Sitzung.
    [Fact]
    public void The_title_of_the_server_is_text()
    {
        var (_, session, _) = Open();
        session.ShowServerTitle = true;
        session.SetServerTitle("evil‮\u001b]0;x_y");

        Assert.Equal($"{session.Title}, Disconnected", TabText.Name(session));
        Assert.NotEqual("web01", session.Title);
        Assert.DoesNotContain('‮', TabText.Name(session));
        Assert.DoesNotContain('\u001b', TabText.Name(session));
        Assert.DoesNotContain("evil", TabText.Tip(session), StringComparison.Ordinal);
    }

    // Wer den Namen zeigt, muss wissen, wann er neu zu lesen ist.
    [Fact]
    public void Every_change_of_the_text_is_announced()
    {
        var (shell, session, backend) = Open();
        var name = (TabText.Name(session), TabText.Tip(session), TabText.Dot(session));
        List<string> silent = [];
        var changes = 0;

        // Was jemand zeigt, der nur auf diese Meldungen hört.
        var shown = name;
        session.PropertyChanged += (_, e) =>
        {
            if (TabText.DependsOn(e.PropertyName))
            {
                shown = (TabText.Name(session), TabText.Tip(session), TabText.Dot(session));
            }
        };

        Step("rename", () => session.Rename("other"));
        Step("start", session.Start);
        var connection = backend.Last;
        Step("connecting", () => connection.Set(new ConnectionStatus(ConnectionState.Connecting)));
        Step("connected", () => connection.Set(new ConnectionStatus(ConnectionState.Connected)));
        Step("pin", () => shell.TogglePin(session));
        Step("watch", () => shell.ToggleSilenceWatch(session));
        Step("split", () => shell.Split(sideBySide: true));
        Step("unsplit", () => shell.Unsplit(session));
        Step("home", shell.ShowHome);
        Step("output", () => connection.Emit("x"));
        Step("bell", () => shell.OnTerminalBell(session));
        Step("seen", () => shell.ActiveSession = session);
        Step("closed", () => connection.Set(new ConnectionStatus(ConnectionState.Closed)));

        Assert.Empty(silent);
        Assert.True(changes >= 11, $"{changes}");

        void Step(string what, Action change)
        {
            change();
            var now = (TabText.Name(session), TabText.Tip(session), TabText.Dot(session));
            changes += now != name ? 1 : 0;
            if (now != shown)
            {
                silent.Add(what);
            }

            name = now;
        }
    }

    // Versucht die Sitzung es von selbst neu, sagt der Reiter das statt „getrennt“.
    [Fact]
    public void An_attempt_of_its_own_comes_before_the_state()
    {
        var backend = new ScriptedBackend(new ServerProfile("p", "web01", "web01.example", 22, "anna", string.Empty, []));
        L.Init(AppLanguage.English);
        var retry = new SessionRetry(() => true, (_, _) => new Nothing());
        using var session = new SessionViewModel(backend.GetProfiles()[0], backend, new ImmediateDispatcher(), new FakePrompts(), null, null, retry);
        session.Start();
        backend.Last.Set(new ConnectionStatus(ConnectionState.Connected));
        backend.Last.Set(new ConnectionStatus(ConnectionState.Closed, CloseReason.ConnectionLost));
        Assert.StartsWith("attempt 1 in ", session.RetryText, StringComparison.Ordinal);

        Assert.Equal("web01, attempt 1…", TabText.Name(session));
        Assert.DoesNotContain("Disconnected", TabText.Tip(session), StringComparison.Ordinal);
        Assert.Contains(session.RetryText, TabText.Tip(session), StringComparison.Ordinal);
        Assert.Equal(TabDot.Busy, TabText.Dot(session));
    }

    // Die Sekunden zählt nur, was man sieht: Eine Sprachausgabe läse sonst jede Sekunde einen neuen Namen.
    [Fact]
    public void The_seconds_until_the_next_attempt_are_not_in_the_name()
    {
        var backend = new ScriptedBackend(new ServerProfile("p", "web01", "web01.example", 22, "anna", string.Empty, []));
        L.Init(AppLanguage.English);
        var now = DateTimeOffset.UtcNow;
        var retry = new SessionRetry(() => true, (_, _) => new Nothing(), () => now);
        using var session = new SessionViewModel(backend.GetProfiles()[0], backend, new ImmediateDispatcher(), new FakePrompts(), null, null, retry);
        session.Start();
        backend.Last.Set(new ConnectionStatus(ConnectionState.Connected));
        backend.Last.Set(new ConnectionStatus(ConnectionState.Closed, CloseReason.ConnectionLost));
        HashSet<string> names = [], tips = [];
        for (var second = 0; second < 3; second++)
        {
            session.RefreshRetry(now + TimeSpan.FromSeconds(second));
            names.Add(TabText.Name(session));
            tips.Add(TabText.Tip(session));
        }

        Assert.Equal(["web01, attempt 1…"], names);
        Assert.True(tips.Count > 1);
    }

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }

    [Theory]
    [InlineData(nameof(SessionViewModel.Title), true)]
    [InlineData(nameof(SessionViewModel.RetryText), true)]
    [InlineData(nameof(SessionViewModel.IsDetached), true)]
    [InlineData(nameof(SessionViewModel.IsLogging), true)]
    [InlineData(nameof(SessionViewModel.IsMcpActive), true)]
    [InlineData(nameof(SessionViewModel.HasSilence), true)]
    [InlineData(nameof(SessionViewModel.IsMosh), true)]
    [InlineData(nameof(SessionViewModel.ShellDirectory), false)]
    [InlineData(nameof(SessionViewModel.PathNames), false)]
    [InlineData(nameof(SessionViewModel.LatencyText), false)]
    [InlineData(null, false)]
    public void What_does_not_show_costs_nothing(string? property, bool depends) => Assert.Equal(depends, TabText.DependsOn(property));
}
