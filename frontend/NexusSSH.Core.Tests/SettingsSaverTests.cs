using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Die Einstellungen werden gespeichert, sobald eine Änderung ruht – nicht erst beim Schließen: Endet die App anders (Absturz, die
/// Sitzung des Desktops reißt ab), wäre sonst alles weg, was seit dem Start geändert wurde.
/// </summary>
public sealed class SettingsSaverTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly Clock _clock = new();
    private readonly AppSettings _settings = new();
    private readonly List<Exception> _logged = [];
    private readonly SettingsSaver _saver;

    public SettingsSaverTests()
    {
        _saver = new SettingsSaver(new SettingsStore(File), _settings, _logged.Add, _clock);
    }

    public void Dispose()
    {
        _saver.Dispose();
        _temp.Dispose();
    }

    private string File => Path.Combine(_temp.Path, "data", "settings.json");

    private string? Written => System.IO.File.Exists(File) ? System.IO.File.ReadAllText(File) : null;

    // Der Timer bleibt still: Die Tests sehen selbst nach.
    private sealed class Silent : IUiDispatcher
    {
        public void Post(Action action)
        {
        }
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; } = TimeSpan.FromHours(1);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;
    }

    private async Task LookAfter(double seconds)
    {
        _clock.Now += TimeSpan.FromSeconds(seconds);
        await _saver.Look();
    }

    [Fact]
    public async Task A_change_is_written_once_it_has_rested_for_a_second()
    {
        _saver.Start(new Silent());
        _settings.WindowWidth = 1234;

        await LookAfter(0);
        await LookAfter(0.5);
        Assert.Null(Written);

        await LookAfter(0.5);
        Assert.Contains("\"WindowWidth\": 1234", Written, StringComparison.Ordinal);
        Assert.Empty(_logged);
    }

    [Fact]
    public async Task Nothing_is_written_while_nothing_changes()
    {
        new SettingsStore(File).Save(_settings);
        var before = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        System.IO.File.SetLastWriteTimeUtc(File, before);
        _saver.Start(new Silent());

        for (var look = 0; look < 5; look++)
        {
            await LookAfter(1);
        }

        Assert.Equal(before, System.IO.File.GetLastWriteTimeUtc(File));
    }

    // Was sich vor dem Start änderte (die Version, die Zeit des Blicks nach Neuem, was Sanitize zurechtrückte), steht noch nicht in der
    // Datei: Verglichen wird mit ihr, nicht mit dem Stand beim Start.
    [Fact]
    public async Task What_changed_before_the_start_is_written()
    {
        new SettingsStore(File).Save(_settings);
        _settings.WindowWidth = 1234;
        _saver.Start(new Silent());

        await LookAfter(1);
        await LookAfter(1);

        Assert.Contains("\"WindowWidth\": 1234", Written, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_file_the_settings_are_written()
    {
        _saver.Start(new Silent());

        await LookAfter(1);
        await LookAfter(1);

        Assert.Equal(SettingsStore.Serialize(_settings), Written);
    }

    // Ein Datenordner im Netz kann kurz fort sein: Sobald er wieder da ist, steht es drin – nicht erst bei der nächsten Änderung. Ins
    // Protokoll kommt es einmal, nicht bei jedem Blick.
    [Fact]
    public async Task A_failed_write_is_tried_again_at_the_next_look_and_logged_once()
    {
        Directory.CreateDirectory(File);
        _saver.Start(new Silent());
        _settings.WindowWidth = 1234;

        await LookAfter(1);
        await LookAfter(1);
        await LookAfter(1);
        await LookAfter(1);
        Assert.Single(_logged);

        Directory.Delete(File);
        await LookAfter(1);
        Assert.Contains("\"WindowWidth\": 1234", Written, StringComparison.Ordinal);
        Assert.Single(_logged);
    }

    // Scheitert das Schreiben dauerhaft, verdoppelt sich die Pause zwischen den Versuchen bis zur Obergrenze – und nach Erfolg
    // beginnt es wieder kurz.
    [Fact]
    public async Task Repeated_failures_double_the_wait_up_to_the_limit_and_reset_on_success()
    {
        Task LookIn(double seconds)
        {
            _clock.Now += TimeSpan.FromSeconds(seconds);
            return _saver.Look();
        }

        Directory.CreateDirectory(File);
        _saver.Start(new Silent());
        _settings.WindowWidth = 1234;

        // Erst merken, dann erster Schreibversuch (scheitert -> Pause 1 s).
        Assert.Same(Task.CompletedTask, LookIn(1));
        var first = LookIn(1);
        Assert.NotSame(Task.CompletedTask, first);
        await first;
        Assert.Single(_logged);

        // Jeder weitere Fehlschlag verdoppelt die Pause: 1 s, 2 s, 4 s, 8 s, 16 s, 32 s, 60 s, 60 s.
        foreach (var wait in (int[])[1, 2, 4, 8, 16, 32, 60, 60])
        {
            if (wait > 1)
            {
                Assert.Same(Task.CompletedTask, LookIn(wait - 1));
                var attempt = LookIn(1);
                Assert.NotSame(Task.CompletedTask, attempt);
                await attempt;
            }
            else
            {
                var attempt = LookIn(1);
                Assert.NotSame(Task.CompletedTask, attempt);
                await attempt;
            }
        }

        Assert.Single(_logged);

        // Ist der Weg wieder frei, schreibt der nächste fällige Versuch – und setzt die Pause zurück.
        Directory.Delete(File);
        Assert.Same(Task.CompletedTask, LookIn(59));
        var recovered = LookIn(1);
        Assert.NotSame(Task.CompletedTask, recovered);
        await recovered;
        Assert.Contains("\"WindowWidth\": 1234", Written, StringComparison.Ordinal);

        // Danach gilt bei einem neuen Fehler wieder die kurze Pause und ein neuer Eintrag im Protokoll.
        System.IO.File.Delete(File);
        Directory.CreateDirectory(File);
        _settings.WindowWidth = 1235;
        Assert.Same(Task.CompletedTask, LookIn(1));
        var failAgain = LookIn(1);
        Assert.NotSame(Task.CompletedTask, failAgain);
        await failAgain;
        Assert.Equal(2, _logged.Count);
        var quickRetry = LookIn(1);
        Assert.NotSame(Task.CompletedTask, quickRetry);
        await quickRetry;
    }

    // Im Hintergrund fängt niemand sonst: Was dort wirft, ginge ungesehen verloren.
    [Fact]
    public async Task Any_failure_in_the_background_is_logged()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, "{");
        var store = new SettingsStore(File, keepUnreadable: true) { MakePrivate = _ => throw new InvalidOperationException("odd") };
        var settings = store.Load();
        using var saver = new SettingsSaver(store, settings, _logged.Add, _clock);
        saver.Start(new Silent());
        settings.WindowWidth = 1234;

        _clock.Now += TimeSpan.FromSeconds(1);
        await saver.Look();
        _clock.Now += TimeSpan.FromSeconds(1);
        await saver.Look();

        Assert.IsType<InvalidOperationException>(Assert.Single(_logged));
    }

    [Fact]
    public async Task What_keeps_changing_is_written_when_it_rests()
    {
        _saver.Start(new Silent());

        for (var width = 1000; width < 1005; width++)
        {
            _settings.WindowWidth = width;
            await LookAfter(1);
        }

        Assert.Null(Written);
        await LookAfter(1);
        Assert.Contains("\"WindowWidth\": 1004", Written, StringComparison.Ordinal);

        // Und das nächste Mal wieder.
        _settings.WindowHeight = 777;
        await LookAfter(1);
        await LookAfter(1);
        Assert.Contains("\"WindowHeight\": 777", Written, StringComparison.Ordinal);
    }

    // Offene Tabs und der Platz des Fensters stehen erst in den Einstellungen, wenn die Oberfläche sie hineinschreibt.
    [Fact]
    public async Task What_only_the_window_knows_is_collected_before_every_look()
    {
        List<string> tabs = ["web01"];
        _settings.OpenTabs = [.. tabs];
        new SettingsStore(File).Save(_settings);
        var saved = Written;
        _saver.Start(new Silent(), () => _settings.OpenTabs = [.. tabs]);

        // Was schon in der Datei steht, wird nicht noch einmal geschrieben.
        await LookAfter(1);
        await LookAfter(1);
        Assert.Equal(saved, Written);

        tabs.Add("db01");
        await LookAfter(1);
        await LookAfter(1);
        Assert.Contains("\"db01\"", Written, StringComparison.Ordinal);
    }

    // Nach dem Ende fragt kein Blick mehr die Oberfläche: Ihr Fenster kann schon fort sein.
    [Fact]
    public async Task The_end_writes_what_is_there_and_after_it_nothing_is_written_or_collected()
    {
        var collected = 0;
        _saver.Start(new Silent(), () => collected++);
        _settings.WindowWidth = 1111;
        await LookAfter(1);

        _saver.Finish();
        Assert.Contains("\"WindowWidth\": 1111", Written, StringComparison.Ordinal);

        var before = collected;
        _settings.WindowWidth = 2222;
        await LookAfter(1);
        await LookAfter(1);
        Assert.Contains("\"WindowWidth\": 1111", Written, StringComparison.Ordinal);
        Assert.Equal(before, collected);
    }

    // Wie beim Schließen: Was sich nicht schreiben lässt, steht im Protokoll, und die App läuft weiter.
    [Fact]
    public async Task A_write_that_fails_is_logged()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        Directory.CreateDirectory(File);
        _saver.Start(new Silent());
        _settings.WindowWidth = 1234;

        await LookAfter(1);
        await LookAfter(1);

        Assert.Single(_logged);
    }
}
