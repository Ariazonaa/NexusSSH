using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using NexusSSH.Core;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Tests;

/// <summary>Der Start in seiner Reihenfolge und das Ende – an echten Ordnern, ohne Fenster.</summary>
public sealed class AppStartTests : IDisposable
{
    private const string OnlyUnix = "Rechte eines Ordners gibt es nur unter Unix";

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly TempFolder _temp = new();
    private readonly AppPlaces _places;
    private readonly AppLog _log;

    public AppStartTests()
    {
        L.Init(AppLanguage.English, SystemKind.Linux);
        _places = new AppPlaces(Path.Combine(_temp.Path, "share", "NexusSSH"), Path.Combine(_temp.Path, "cache", "NexusSSH", "work"));
        _log = new AppLog(_places.LogFile);
    }

    public void Dispose()
    {
        _temp.Dispose();
        L.Init(AppLanguage.English, SystemKind.Linux);
    }

    private AppStart Start(Func<INexusBackend>? backend = null, bool demo = false, bool full = false)
        => new(_places, new StartOptions(Demo: demo, FullDemo: full, NoActivate: false), _log, backend ?? (() => new MockBackend()));

    private static ShellViewModel Open(AppStart start) => start.Open(new ImmediateDispatcher(), new NoPrompts());

    private static UnixFileMode Mode(string path) => new DirectoryInfo(path).UnixFileMode;

    [Fact]
    public void The_data_folder_comes_first_for_the_user_alone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        Start().Prepare();

        Assert.Equal((Private, Private), (Mode(_places.Root), Mode(Path.GetDirectoryName(_places.Root)!)));

        // Nichts ging schief, also gibt es noch kein Protokoll.
        Assert.Empty(Directory.EnumerateFileSystemEntries(_places.Root));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_data_folder_the_user_opened_stays_open()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        Directory.CreateDirectory(_places.Root);
        File.SetUnixFileMode(_places.Root, Private | UnixFileMode.GroupRead);

        Start().Prepare();

        Assert.Equal(Private | UnixFileMode.GroupRead, Mode(_places.Root));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void Old_shared_permissions_on_own_files_are_tightened_at_startup()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Rechte unter umask 002 gibt es nur unter Linux");
        const UnixFileMode oldFile = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead;
        const UnixFileMode oldFolder = Private | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        Directory.CreateDirectory(Path.Combine(_places.Root, "logs"));
        File.SetUnixFileMode(Path.Combine(_places.Root, "logs"), oldFolder);
        File.WriteAllText(_places.SettingsFile, "{}");
        File.SetUnixFileMode(_places.SettingsFile, oldFile);
        File.WriteAllText(_places.LogFile, "old\n");
        File.SetUnixFileMode(_places.LogFile, oldFile);
        var foreign = Path.Combine(_places.Root, "notes.txt");
        File.WriteAllText(foreign, "mine");
        File.SetUnixFileMode(foreign, oldFile);

        Start().Prepare();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, new FileInfo(_places.SettingsFile).UnixFileMode);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, new FileInfo(_places.LogFile).UnixFileMode);
        Assert.Equal(Private, Mode(Path.Combine(_places.Root, "logs")));
        Assert.Equal(oldFile, new FileInfo(foreign).UnixFileMode);
    }

    [Fact]
    public void Settings_and_language_stand_before_the_core_starts()
    {
        Directory.CreateDirectory(_places.Root);
        new SettingsStore(_places.SettingsFile).Save(new AppSettings { Language = AppLanguage.French });
        AppLanguage? spoken = null;
        var start = Start(() =>
        {
            spoken = L.Language;
            return new MockBackend();
        });

        start.Prepare();
        Assert.Equal(AppLanguage.French, L.Language);

        using var shell = Open(start);
        Assert.Equal(AppLanguage.French, spoken);
        Assert.Same(start.Settings, shell.Settings);
    }

    [Fact]
    public void A_core_that_does_not_start_is_passed_on_before_anything_is_tidied()
    {
        var left = Path.Combine(_places.WorkRoot, "edit-" + int.MaxValue);
        Directory.CreateDirectory(left);
        var start = Start(() => throw new DllNotFoundException("nexus_core"));
        start.Prepare();

        Assert.Throws<DllNotFoundException>(() => Open(start));
        Assert.True(Directory.Exists(left));

        // Und das Ende kommt damit zurecht, dass es nichts zu beenden gibt.
        start.Close();
        Assert.Equal(0, _log.Count);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void The_work_folder_is_closed_before_it_is_tidied()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        // Ein Prozess mit dieser Nummer läuft nie.
        var left = Path.Combine(_places.WorkRoot, "edit-" + int.MaxValue);
        Directory.CreateDirectory(left);
        File.SetUnixFileMode(_places.WorkRoot, Private | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        var start = Start();
        start.Prepare();

        using var shell = Open(start);

        Assert.Equal(Private, Mode(_places.WorkRoot));
        Assert.False(Directory.Exists(left));
        Assert.Empty(start.Notices.Items);
    }

    [Fact]
    public void A_work_folder_that_cannot_be_closed_is_left_alone_and_reported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var elsewhere = Path.Combine(_temp.Path, "elsewhere", "edit-" + int.MaxValue);
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(Path.GetDirectoryName(_places.WorkRoot)!);
        Directory.CreateSymbolicLink(_places.WorkRoot, Path.GetDirectoryName(elsewhere)!);
        var start = Start();
        start.Prepare();

        using var shell = Open(start);

        Assert.True(Directory.Exists(elsewhere));
        var expected = L.Get("LogWorkFolderOpen", _places.WorkRoot);
        Assert.Equal(expected, Assert.Single(start.Notices.Items).Text);
        Assert.Contains(shell.Problems, entry => entry.Text == expected);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_data_folder_others_may_write_to_is_shown_once_and_logged_as_a_problem()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        Directory.CreateDirectory(_places.Root);
        File.SetUnixFileMode(_places.Root, Private | UnixFileMode.GroupWrite);
        var start = Start();
        start.Prepare();
        using var shell = Open(start);

        await start.CheckDataFolderAsync(new ImmediateDispatcher());
        await start.CheckDataFolderAsync(new ImmediateDispatcher());

        var expected = L.Get("LogDataFolderShared", _places.Root, "the group of the folder");
        Assert.Equal(expected, Assert.Single(start.Notices.Items).Text);
        Assert.Single(shell.Problems, entry => entry.Text == expected && entry.Severity == LogSeverity.Warning);
        Assert.Equal(Private | UnixFileMode.GroupWrite, Mode(_places.Root));
    }

    [Fact]
    public async Task A_private_data_folder_gives_no_notice_and_a_check_that_fails_is_logged()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var start = Start();
        start.Prepare();
        using var shell = Open(start);
        await start.CheckDataFolderAsync(new ImmediateDispatcher());
        Assert.Empty(start.Notices.Items);

        await start.CheckDataFolderAsync(new ImmediateDispatcher(), _ => throw new InvalidOperationException("no"));
        Assert.Empty(start.Notices.Items);
        Assert.Equal(1, _log.Count);
    }

    // Je Datenordner eine App

    private AppStart Started(AppPlaces places, bool demo = false)
    {
        var start = new AppStart(places, new StartOptions(Demo: demo, FullDemo: false, NoActivate: false), _log, () => new MockBackend());
        start.Prepare();
        return start;
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void A_second_start_of_the_same_data_folder_hands_its_target_to_the_first_and_ends()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Unix-Sockets mit SO_PEERCRED gibt es nur unter Linux");
        var run = Path.Combine(_temp.Path, "run");
        Directory.CreateDirectory(run, Private);
        var places = _places with { RuntimeFolder = run };

        var first = Started(places);
        Assert.False(first.HandOver(["ssh://deploy@build.example"]));
        Assert.Equal(new QuickTarget("deploy", "build.example", 22), first.Launch!.Target);
        using var socket = first.Socket!;
        var received = new List<LaunchRequest?>();
        socket.Listen(received.Add, action => action());

        Assert.True(Started(places).HandOver(["ssh://ops@other.example"]));
        Assert.Equal(new QuickTarget("ops", "other.example", 22), Assert.Single(received)!.Target);

        // Mit Beispieldaten bleibt es außen vor, wie unter Windows.
        var demo = Started(places, demo: true);
        Assert.False(demo.HandOver(["ssh://ops@other.example"]));
        Assert.Null(demo.Socket);
        Assert.Null(demo.Launch);
        Assert.Single(received);
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void Without_a_place_for_the_socket_the_app_keeps_the_lock_and_says_so()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Unix-Sockets mit SO_PEERCRED gibt es nur unter Linux");
        var temp = Path.Combine(_temp.Path, "tmp");
        Directory.CreateDirectory(temp);
        Directory.CreateSymbolicLink(Path.Combine(temp, $"nexusssh-{PosixFolders.User()}"), _temp.Path);

        var start = Started(_places with { RuntimeFolder = null, TempFolder = temp });
        Assert.False(start.HandOver([]));
        using var socket = start.Socket!;
        Assert.False(socket.IsListening);
        using var shell = Open(start);

        Assert.Equal(L.Get("LogLaunchNoSocket"), Assert.Single(start.Notices.Items).Text);
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void Without_a_lock_the_app_starts_and_says_so()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Unix-Sockets mit SO_PEERCRED gibt es nur unter Linux");
        var temp = Directory.CreateDirectory(Path.Combine(_temp.Path, "tmp")).FullName;
        var start = Started(_places with { TempFolder = temp });
        Directory.CreateDirectory(Path.Combine(_places.Root, Interop.LaunchSocket.LockName));

        Assert.False(start.HandOver([]));
        Assert.Null(start.Socket);
        using var shell = Open(start);

        Assert.Equal(L.Get("LogSingleInstanceOff"), Assert.Single(start.Notices.Items).Text);
    }

    // Über den Karten stehen nur die Hinweise vom Start; was unterwegs schiefgeht, zählt „Probleme n“ in der Zeile unten.
    [Fact]
    public void What_goes_wrong_on_the_way_is_counted_below_and_not_shown_above_the_cards()
    {
        var start = Start();
        start.Prepare();
        using var shell = Open(start);

        shell.Log("only said");
        shell.Log("could not be saved", LogSeverity.Warning);
        shell.Log(new string('x', 5000) + "\n", LogSeverity.Error);

        Assert.Empty(start.Notices.Items);
        Assert.Equal(2, shell.ProblemCount);
    }

    // Das Ende

    /// <summary>Startet mit zwei Sitzungen und gibt zurück, was danach beim Beenden geschieht.</summary>
    private (AppStart Start, RecordingBackend Backend) Running()
    {
        var backend = new RecordingBackend();
        var start = Start(() => backend);
        start.Prepare();
        var shell = Open(start);
        foreach (var profile in shell.Profiles.Where(profile => !profile.IsLocal).Take(2).ToList())
        {
            shell.OpenSession(profile);
        }

        Assert.Equal(2, shell.Sessions.Count);
        backend.Calls.Clear();
        backend.Ending = true;
        return (start, backend);
    }

    private static string Session(RecordingBackend backend, int index)
        => "session " + backend.Profiles.GetProfiles().Where(profile => !profile.IsLocal).ElementAt(index).Name;

    private static string[] WholeEnd(RecordingBackend backend) => ["suspend", Session(backend, 0), Session(backend, 1), "core", "shell"];

    [Fact]
    public void The_end_goes_settings_transfers_sessions_core_window()
    {
        var (start, backend) = Running();
        start.Settings.SystemTitleBar = true;
        var saved = new Dictionary<string, bool>();
        backend.Recording = call => saved[call] = File.Exists(_places.SettingsFile) && new SettingsStore(_places.SettingsFile).Load().SystemTitleBar;

        start.Close();

        Assert.Equal(WholeEnd(backend), backend.Calls);
        Assert.All(saved, entry => Assert.True(entry.Value, entry.Key + ": not saved yet"));
        Assert.Equal(0, _log.Count);

        // Ein zweites Mal beendet nichts noch einmal.
        start.Close();
        Assert.Equal(WholeEnd(backend), backend.Calls);
    }

    // Der Timer bleibt still: Die Tests sehen selbst nach.
    private sealed class Silent : IUiDispatcher
    {
        public void Post(Action action)
        {
        }
    }

    // Wie unter Windows: Nach einem Update wird die Version gemerkt (die Hilfe ginge auf, wenn „Was ist neu“ unter Linux etwas nennte), und
    // es wird leise nach einer neueren Version gesehen – mit Beispieldaten und im Selbsttest beides nicht, und dann fragt auch niemand im Netz.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task After_an_update_the_version_is_remembered_and_a_newer_one_is_looked_for(bool demo, bool selfTest)
    {
        var asked = 0;
        var start = new AppStart(_places, new StartOptions(Demo: demo, FullDemo: false, NoActivate: selfTest) { SelfTest = selfTest }, _log, () => new MockBackend())
        {
            CreateUpdates = () =>
            {
                asked++;
                return new FoundUpdate();
            },
        };
        start.Prepare();
        start.Settings.LastSeenVersion = "0.0.1";
        using var shell = Open(start);

        await start.GreetAsync();

        var greeted = !demo && !selfTest;

        // Die Hilfe geht nur auf, wenn es auf diesem System etwas Neues gibt – unter Linux nichts, unter Windows (dort laufen diese
        // Tests auch) etwas. Die Texte folgen L.Platform, also dem Rechner des Tests.
        Assert.Equal(greeted && HelpContent.WhatsNew().Count > 0, shell.IsHelpOpen);
        Assert.Equal(greeted, shell.HasUpdate);
        Assert.Equal(greeted ? 1 : 0, asked);
        Assert.Equal(greeted ? typeof(AppStart).Assembly.GetName().Version!.ToString(3) : "0.0.1", start.Settings.LastSeenVersion);
    }

    [Fact]
    public async Task Only_a_release_with_a_linux_package_shows_the_link_and_never_self_updates()
    {
        static UpdateAsset Asset(string name)
            => new(name, 40_000_000, new string('a', 64), new Uri($"https://github.com/{UpdateCheck.Repository}/releases/download/v9.9.9/{name}"));

        var windowsOnly = new UpdateInfo("9.9.9", "NexusSSH v9.9.9", $"https://github.com/{UpdateCheck.Repository}/releases/tag/v9.9.9")
        {
            Tag = "v9.9.9",
            Assets = [Asset("NexusSSH-Setup-9.9.9.exe")],
        };
        var withLinux = windowsOnly with { Assets = [.. windowsOnly.Assets, Asset("nexusssh_9.9.9_amd64.deb")] };

        var first = new AppStart(_places, new StartOptions(Demo: false, FullDemo: false, NoActivate: false), _log, () => new MockBackend())
        {
            CreateUpdates = () => AppStart.ForLinux(new FixedUpdate(windowsOnly), Architecture.X64),
        };
        first.Prepare();
        using (var shell = Open(first))
        {
            await first.GreetAsync();
            Assert.False(shell.HasUpdate);
            Assert.False(shell.CanInstallUpdate);
        }

        var second = new AppStart(_places, new StartOptions(Demo: false, FullDemo: false, NoActivate: false), _log, () => new MockBackend())
        {
            CreateUpdates = () => AppStart.ForLinux(new FixedUpdate(withLinux), Architecture.X64),
        };
        second.Prepare();
        using (var shell = Open(second))
        {
            await second.GreetAsync();
            Assert.True(shell.HasUpdate);
            Assert.Same(withLinux, shell.AvailableUpdate);
            Assert.False(shell.CanInstallUpdate);
        }
    }

    private sealed class FixedUpdate(UpdateInfo? update) : IUpdateService
    {
        public Task<UpdateInfo?> CheckAsync(Version current, CancellationToken cancellationToken = default) => Task.FromResult(update);
    }

    // Nicht erst beim Ende: Reißt die Sitzung des Desktops ab, ohne dass ein Signal kommt, stünde sonst alles vom letzten Mal da.
    [Fact]
    public async Task While_the_app_runs_what_changes_is_saved_once_it_rests()
    {
        var start = Start();
        start.Prepare();
        using var shell = Open(start);
        Assert.Empty(start.OpenTabs());
        start.KeepSaving(new Silent());

        shell.RestoreTabs = true;
        shell.OpenSession(shell.Profiles.First(profile => !profile.IsLocal));
        start.Settings.SystemTitleBar = true;
        await start.Saver.Look();
        await Task.Delay(SettingsSaver.Interval + TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        await start.Saver.Look();

        var saved = new SettingsStore(_places.SettingsFile).Load();
        Assert.True(saved.SystemTitleBar);
        Assert.Equal([shell.Sessions[0].Profile.Id], saved.OpenTabs);
        start.Close();
        Assert.Equal(0, _log.Count);
    }

    // Wie unter Windows: Mit Beispieldaten bleibt bis zum Ende nichts in den Einstellungen, was auf ihre Profile verweist.
    [Fact]
    public async Task With_example_data_nothing_is_saved_along_the_way()
    {
        var start = Start(demo: true);
        start.Prepare();
        using var shell = Open(start);
        start.OpenTabs();
        start.KeepSaving(new Silent());

        start.Settings.SystemTitleBar = true;
        await start.Saver.Look();
        await Task.Delay(SettingsSaver.Interval + TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        await start.Saver.Look();

        Assert.False(File.Exists(_places.SettingsFile));
        start.Close();
    }

    [Fact]
    public void Settings_that_cannot_be_saved_keep_nothing_from_ending()
    {
        var (start, backend) = Running();

        // Auch root kann an die Stelle eines Ordners keine Datei schreiben.
        Directory.CreateDirectory(_places.SettingsFile);
        start.Close();

        Assert.Equal(WholeEnd(backend), backend.Calls);
        Assert.Equal(1, _log.Count);
    }

    [Theory]
    [InlineData("suspend")]
    [InlineData("session 0")]
    [InlineData("session 1")]
    [InlineData("core")]
    [InlineData("shell")]
    public void A_step_that_fails_keeps_none_of_the_others_from_ending_and_is_logged(string step)
    {
        var (start, backend) = Running();
        backend.Fail.Add(step switch { "session 0" => Session(backend, 0), "session 1" => Session(backend, 1), _ => step });

        start.Close();

        Assert.Equal(WholeEnd(backend), backend.Calls);
        Assert.Equal(1, _log.Count);
        Assert.True(File.Exists(_places.SettingsFile));
    }

    // Einstellungen, die sich nicht lesen lassen

    [Theory]
    [InlineData("this is not json")]
    [InlineData("""{"Theme":"Blau","Snippets":[{"Name":"mine","Text":"ls","Run":true}]}""")]
    public async Task Settings_that_cannot_be_read_are_said_once_and_kept_before_the_first_save(string content)
    {
        Directory.CreateDirectory(_places.Root);
        File.WriteAllText(_places.SettingsFile, content);
        var start = Start();
        start.Prepare();
        var shell = Open(start);

        var expected = L.Get("LogSettingsUnreadable", _places.SettingsFile);
        Assert.Equal(expected, Assert.Single(start.Notices.Items).Text);
        Assert.Single(shell.Problems, entry => entry.Text == expected && entry.Severity == LogSeverity.Warning);
        await start.CheckDataFolderAsync(new ImmediateDispatcher(), _ => null);
        Assert.Single(start.Notices.Items);
        Assert.Equal(content, File.ReadAllText(_places.SettingsFile));

        start.Close();
        Assert.Equal(content, File.ReadAllText(_places.SettingsFile + ".unreadable-1"));
        Assert.Equal(0, _log.Count);

        // Beim nächsten Mal ist alles gut, und es gibt nichts zu sagen.
        var next = Start();
        next.Prepare();
        using var again = Open(next);
        Assert.Empty(next.Notices.Items);
    }

    [Fact]
    public void A_kept_file_that_does_not_become_private_is_logged_and_costs_nothing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        Directory.CreateDirectory(_places.Root);
        File.WriteAllText(_places.SettingsFile, "this is not json");
        var start = Start();
        start.Prepare();
        Open(start);
        start.Store.MakePrivate = _ => throw new UnauthorizedAccessException("not yours");
        start.Settings.SystemTitleBar = true;
        start.Close();

        Assert.True(new SettingsStore(_places.SettingsFile).Load().SystemTitleBar);
        Assert.Equal(1, _log.Count);
        Assert.Contains("not yours", File.ReadAllText(_places.LogFile), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"Language":"German"}""")]
    [InlineData("""{"Theme":42,"NobodyKnowsThis":1}""")]
    public void Settings_that_can_be_read_or_are_not_there_give_no_notice(string? content)
    {
        Directory.CreateDirectory(_places.Root);
        if (content is not null)
        {
            File.WriteAllText(_places.SettingsFile, content);
        }

        var start = Start();
        start.Prepare();
        Open(start);
        Assert.Empty(start.Notices.Items);

        start.Close();
        Assert.Equal([_places.SettingsFile], Directory.GetFiles(_places.Root, "settings*"));
    }

    /// <summary>Was davon abhängt, steht bei <see cref="Program.UseUiContext"/>; geprüft wird es am laufenden Programm (start-test-linux.sh).</summary>
    [AvaloniaFact]
    public void The_thread_of_the_interface_gets_its_context_before_anything_is_built()
    {
        SynchronizationContext? before = null, after = null;
        var thread = new Thread(() =>
        {
            before = SynchronizationContext.Current;
            Program.UseUiContext();
            after = SynchronizationContext.Current;
        });
        thread.Start();
        thread.Join();

        Assert.Null(before);
        Assert.IsType<AvaloniaSynchronizationContext>(after);
    }

    [Fact]
    public void Sample_data_needs_no_core_and_says_so()
    {
        var start = new AppStart(_places, new StartOptions(Demo: true, FullDemo: false, NoActivate: false), _log);
        start.Prepare();

        using var shell = Open(start);

        // In der Sprache, die der Start gewählt hat: die des Rechners, auf dem der Test läuft. Ohne die Version davor.
        var sentence = L.Get("LogStartedDemo", "\u0001").Split('\u0001')[1];
        Assert.NotEqual(string.Empty, sentence);
        Assert.Contains(shell.Output, entry => entry.Text.EndsWith(sentence, StringComparison.Ordinal));
        Assert.NotEmpty(shell.Profiles);
    }

    [Theory]
    [InlineData("--self-test")]
    [InlineData("--self-test-live")]
    public void A_self_test_hands_nothing_over_keeps_no_transfer_log_and_saves_no_settings(string which)
    {
        string[] arguments = which == "--self-test" ? [which] : [which, "2222"];
        var start = new AppStart(_places, StartOptions.Parse(arguments)!, _log, () => new MockBackend());
        start.Prepare();

        // Läuft eine App mit diesem Datenordner, stört der Selbsttest sie nicht, und sie ihn nicht.
        Assert.False(start.HandOver(arguments));
        Assert.Null(start.Socket);
        using var shell = Open(start);
        Assert.Null(shell.TransferLogFile);
        Assert.NotNull(start.Transfers);

        start.Close();
        Assert.False(File.Exists(_places.SettingsFile));
        Assert.Equal(0, _log.Count);
    }

    // --- Womit die App beginnt ---

    [Fact]
    public void Terminals_can_have_windows_of_their_own()
    {
        var start = Start();
        start.Prepare();
        using var shell = Open(start);

        Assert.True(shell.HasTerminalWindows);
    }

    [Fact]
    public void The_tabs_of_the_last_time_come_back_with_their_split()
    {
        var first = Start();
        first.Prepare();
        using (var shell = Open(first))
        {
            Assert.Empty(first.OpenTabs());
            Assert.Empty(shell.Sessions);
            var profiles = shell.Profiles.Where(profile => !profile.IsLocal).Take(3).ToList();
            shell.OpenSession(profiles[0]);
            shell.OpenSession(profiles[1]);
            shell.OpenSession(profiles[2]);
            shell.RestoreTabs = true;
            shell.SplitWith(shell.Sessions[1], sideBySide: true);
            shell.ActiveSession = shell.Sessions[1];
            first.Close();
        }

        var second = Start();
        second.Prepare();
        using var again = Open(second);
        Assert.Empty(second.OpenTabs());

        Assert.Equal(3, again.Sessions.Count);
        Assert.Same(again.Sessions[1], again.ActiveSession);
        Assert.Equal([false, true, true], again.Sessions.Select(session => session.IsSplit));
        Assert.Equal(0, _log.Count);
    }

    // Was beim letzten Mal in einem eigenen Fenster stand, steht wieder dort, wo es stand.
    [Fact]
    public void A_tab_that_had_a_window_of_its_own_comes_back_with_it()
    {
        Directory.CreateDirectory(_places.Root);
        var profile = new MockBackend().Profiles.GetProfiles()[0];
        var bounds = new WindowBounds(100, 80, 900, 600);
        new SettingsStore(_places.SettingsFile).Save(new AppSettings { RestoreTabs = true, OpenTabs = [profile.Id], DetachedTabs = [new SavedWindow(0, bounds)], ActiveTab = 0 });
        var start = Start();
        start.Prepare();
        using var shell = Open(start);

        start.OpenTabs();

        var session = Assert.Single(shell.Sessions);
        Assert.True(session.IsDetached);
        Assert.Equal(bounds, session.DetachedBounds);
        Assert.Empty(shell.Layout.Panes);
    }

    [Fact]
    public void The_demo_shows_the_tabs_of_the_picture_and_remembers_none()
    {
        var start = Start(() => new MockBackend(TimeProvider.System, showcase: true), demo: true);
        start.Prepare();
        using var shell = Open(start);

        shell.RestoreTabs = true;
        var waiting = start.OpenTabs();

        Assert.Equal(["web01", "db02", "nas"], shell.Sessions.Select(session => session.Profile.Id));
        Assert.Equal("web01", shell.ActiveSession!.Profile.Id);
        Assert.Equal(["db02", "nas"], waiting.Select(session => session.Profile.Id));

        start.Close();
        Assert.Empty(new SettingsStore(_places.SettingsFile).Load().OpenTabs);
    }

    [Fact]
    public void The_full_demo_opens_the_first_server()
    {
        var start = Start(demo: true, full: true);
        start.Prepare();
        using var shell = Open(start);

        Assert.Empty(start.OpenTabs());

        Assert.Same(shell.SearchProfiles(null)[0], Assert.Single(shell.Sessions).Profile);
    }

    [Fact]
    public void Without_a_core_there_is_nothing_to_open() => Assert.Empty(Start().OpenTabs());
}
