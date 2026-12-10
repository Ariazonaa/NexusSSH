using Avalonia.Headless.XUnit;
using NexusSSH.Core.Settings;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>Ein Dienst für Hinweise am Sitzungsbus, wie ihn die Tests stellen: Er merkt sich, was ankam.</summary>
internal sealed class FakeNotificationBus : INotificationBus
{
    public List<string> Capabilities { get; set; } = ["body", "body-markup", "body-hyperlinks", "actions"];

    /// <summary>Es gibt keinen Dienst (kein Sitzungsbus, niemand hat den Namen).</summary>
    public bool Missing { get; set; }

    public int Asked { get; private set; }

    public List<NotifyCall> Calls { get; } = [];

    public Task<IReadOnlyCollection<string>> CapabilitiesAsync()
    {
        Asked++;
        return Missing ? Task.FromException<IReadOnlyCollection<string>>(new IOException("no notification service")) : Task.FromResult<IReadOnlyCollection<string>>(Capabilities);
    }

    public Task NotifyAsync(NotifyCall call)
    {
        Calls.Add(call);
        return Missing ? Task.FromException(new IOException("no notification service")) : Task.CompletedTask;
    }
}

/// <summary>libcanberra, wie die Tests sie stellen: Sie merkt sich, was gespielt wurde – oder fehlt.</summary>
internal sealed class FakeSoundSystem : ISoundSystem
{
    public bool Missing { get; set; }

    public List<string> Played { get; } = [];

    public int Tried { get; private set; }

    public void Play(string id)
    {
        Tried++;
        if (Missing)
        {
            throw new DllNotFoundException("libcanberra.so.0");
        }

        Played.Add(id);
    }
}

/// <summary>
/// Hinweise, Töne und die Glocke unter Linux: Text vom Server geht nie als Markup oder Link hinaus, ohne Dienst oder Bibliothek bleibt
/// es still, und nur, wenn das Fenster nicht vorn ist – wie unter Windows.
/// </summary>
public sealed class DesktopAttentionTests
{
    private const char Joiner = '⁠';

    private static string Plain(string text) => text.Replace(Joiner.ToString(), string.Empty, StringComparison.Ordinal);

    // --- Die Naht zum Sitzungsbus ---

    [Fact]
    public async Task Markup_from_a_server_goes_out_masked_and_without_any_action()
    {
        var bus = new FakeNotificationBus();
        var notifications = new Notifications(bus, _ => { });

        await notifications.ShowAsync("web01: <b>Build</b>", "<a href=\"file:///etc/passwd\">fertig</a> & mehr");

        var call = Assert.Single(bus.Calls);
        Assert.Equal("&lt;a href=\"file:///etc/passwd\"&gt;fertig&lt;/a&gt; &amp; mehr", Plain(call.Body));
        Assert.Equal("web01: <b>Build</b>", Plain(call.Summary));
        Assert.Empty(call.Actions);
        Assert.Equal("NexusSSH", call.AppName);
        Assert.Equal(0u, call.ReplacesId);
    }

    // Links und Bilder im Text gibt es nur als Markup: Wer sie nennt, liest Markup, auch ohne body-markup zu sagen.
    [Theory]
    [InlineData("body-hyperlinks")]
    [InlineData("body-images")]
    public async Task A_service_with_links_or_images_gets_the_text_masked(string capability)
    {
        var bus = new FakeNotificationBus { Capabilities = ["body", capability] };
        var notifications = new Notifications(bus, _ => { });

        await notifications.ShowAsync("web01", "<a href=\"file:///x\">a</a>");

        Assert.Equal("&lt;a href=\"file:///x\"&gt;a&lt;/a&gt;", Plain(Assert.Single(bus.Calls).Body));
    }

    [Fact]
    public async Task A_service_without_markup_gets_the_text_as_it_is()
    {
        var bus = new FakeNotificationBus { Capabilities = ["body"] };
        var notifications = new Notifications(bus, _ => { });

        await notifications.ShowAsync("web01", "a < b & c");

        Assert.Equal("a < b & c", Plain(Assert.Single(bus.Calls).Body));
    }

    [Fact]
    public async Task Without_a_service_it_stays_silent_and_says_so_once()
    {
        var bus = new FakeNotificationBus { Missing = true };
        List<string> logged = [];
        var notifications = new Notifications(bus, logged.Add);

        await notifications.ShowAsync("web01", "eins");
        await notifications.ShowAsync("web01", "zwei");

        Assert.Single(logged);

        // Kommt der Dienst später doch (er startet nach der App), erscheinen die Hinweise ab da.
        bus.Missing = false;
        await notifications.ShowAsync("web01", "drei");
        Assert.Equal("drei", Plain(bus.Calls[^1].Body));
        Assert.Single(logged);
    }

    // --- Was die App bei einem Hinweis, einem Ton und der Glocke tut ---

    private sealed class Attending
    {
        public Attending(bool inFront)
        {
            Front.InFront = inFront;
            Attention = new DesktopAttention(Front, Window, (title, text) =>
            {
                Notified.Add($"{title}|{text}");
                return Task.CompletedTask;
            }, Played.Add);
        }

        public FakeFront Front { get; } = new();

        public Avalonia.Controls.Window Window { get; } = new() { Title = "main" };

        public List<string> Notified { get; } = [];

        public List<string> Played { get; } = [];

        public DesktopAttention Attention { get; }
    }

    [AvaloniaFact]
    public void A_notice_waits_for_the_window_to_be_behind()
    {
        var front = new Attending(inFront: true);
        front.Attention.Notify("web01", "fertig");
        Assert.Empty(front.Notified);
        Assert.Empty(front.Front.Calls);

        var behind = new Attending(inFront: false);
        behind.Attention.Notify("web01", "fertig");
        Assert.Equal(["web01|fertig"], behind.Notified);

        // Hervorgehoben, nie nach vorn geholt.
        Assert.Equal(["attention main"], behind.Front.Calls);
    }

    [AvaloniaTheory]
    [InlineData(SoundEvent.ConnectFailed, "dialog-error")]
    [InlineData(SoundEvent.AuthFailed, "dialog-error")]
    [InlineData(SoundEvent.TransferFailed, "dialog-error")]
    [InlineData(SoundEvent.ConnectionLost, "dialog-warning")]
    [InlineData(SoundEvent.Connected, "dialog-information")]
    [InlineData(SoundEvent.TransferDone, "dialog-information")]
    public void Each_event_plays_its_sound_from_the_theme(SoundEvent sound, string id)
    {
        var attending = new Attending(inFront: true);
        attending.Attention.Sound(sound, onlyInBackground: false);

        Assert.Equal([id], attending.Played);
    }

    [AvaloniaFact]
    public void Only_in_the_background_means_not_while_the_window_is_in_front()
    {
        var front = new Attending(inFront: true);
        front.Attention.Sound(SoundEvent.ConnectFailed, onlyInBackground: true);
        Assert.Empty(front.Played);

        var behind = new Attending(inFront: false);
        behind.Attention.Sound(SoundEvent.ConnectFailed, onlyInBackground: true);
        Assert.Equal(["dialog-error"], behind.Played);
    }

    [AvaloniaFact]
    public void The_bell_rings_and_highlights_the_window_only_when_it_is_behind()
    {
        var front = new Attending(inFront: true);
        front.Attention.Bell(sound: true, flash: true);
        Assert.Equal(["bell-terminal"], front.Played);
        Assert.Empty(front.Front.Calls);

        var behind = new Attending(inFront: false);
        behind.Attention.Bell(sound: false, flash: true);
        Assert.Empty(behind.Played);
        Assert.Equal(["attention main"], behind.Front.Calls);
    }

    // --- libcanberra ---

    [Fact]
    public void Without_libcanberra_it_stays_silent()
    {
        var system = new FakeSoundSystem { Missing = true };
        var sounds = new Sounds(system, run: action => action());

        sounds.Play("bell-terminal");
        sounds.Play("dialog-error");

        // Einmal versucht, danach nicht mehr: Die Bibliothek kommt nicht von selbst.
        Assert.Equal(1, system.Tried);
        Assert.Empty(system.Played);
    }

    [Fact]
    public void With_libcanberra_each_sound_is_played()
    {
        var system = new FakeSoundSystem();
        var sounds = new Sounds(system, run: action => action());

        sounds.Play("bell-terminal");
        sounds.Play("dialog-error");

        Assert.Equal(["bell-terminal", "dialog-error"], system.Played);
    }

    // --- Gegen einen echten Dienst ---

    // Nur in einer Sitzung mit Benachrichtigungsdienst (etwa dunst an einem eigenen Sitzungsbus), wenn NEXUSSSH_LIVE_NOTIFY gesetzt ist:
    // Ein Hinweis voller Markup geht über den Bus; was der Dienst daraus macht, liest der Aufrufer dort nach (bei dunst:
    // `dunstctl history`). Dazu libcanberra, wie sie hier ist – fehlt sie oder spielt sie nicht, bleibt es still.
    [Fact]
    public async Task A_live_notice_full_of_markup()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("NEXUSSSH_LIVE_NOTIFY") is { Length: > 0 }, "braucht einen Benachrichtigungsdienst");
        List<string> logged = [];
        var notifications = new Notifications(new DesktopNotifications(), logged.Add);

        await notifications.ShowAsync(
            "web01: <b>Build</b> <i>fertig</i>",
            "<a href=\"file:///etc/passwd\">Klick</a> &amp; <img src=\"x\"/> <u>https://evil.example/x</u>\nZeile 2\u001b[31m");

        Assert.Empty(logged);
        new Sounds(new Canberra(), run: action => action()).Play(Sounds.Bell);
    }

    // --- Das Fenster hört auf die Shell ---

    [AvaloniaFact]
    public void The_window_passes_what_the_shell_asks_for()
    {
        using var stage = new WindowStage();
        var session = stage.Shell.Sessions[0];
        stage.Shell.Notifications = true;
        stage.Shell.BellSound = true;
        stage.Shell.BellTaskbar = true;
        stage.Test.Front.InFront = false;
        List<string> notified = [];
        List<string> played = [];
        stage.Window.Attend(
            new DesktopAttention(stage.Test.Front, stage.Window, (title, text) =>
            {
                notified.Add(title);
                return Task.CompletedTask;
            }, played.Add),
            notifyAndSound: true);

        stage.Shell.OnTerminalBell(session);
        stage.Shell.PreviewSound(SoundEvent.TransferFailed);

        Assert.Equal([session.Profile.Name], notified);
        Assert.Equal(["bell-terminal", "dialog-error"], played);
    }

    // Mit Beispieldaten laufen Transfers von selbst: Sie melden sich nicht und tönen nicht, wie unter Windows. Die Glocke bleibt.
    [AvaloniaFact]
    public void With_sample_data_only_the_bell_is_heard()
    {
        using var stage = new WindowStage();
        var session = stage.Shell.Sessions[0];
        stage.Shell.Notifications = true;
        stage.Shell.BellSound = true;
        stage.Test.Front.InFront = false;
        List<string> notified = [];
        List<string> played = [];
        stage.Window.Attend(
            new DesktopAttention(stage.Test.Front, stage.Window, (title, text) =>
            {
                notified.Add(title);
                return Task.CompletedTask;
            }, played.Add),
            notifyAndSound: false);

        stage.Shell.OnTerminalBell(session);
        stage.Shell.PreviewSound(SoundEvent.TransferFailed);

        Assert.Empty(notified);
        Assert.Equal(["bell-terminal"], played);
    }
}
