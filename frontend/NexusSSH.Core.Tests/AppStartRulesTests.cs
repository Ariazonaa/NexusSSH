using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Was beim Start einer Oberfläche gilt: wo die Daten liegen, wem der Datenordner und der Arbeitsordner gehören, was im
/// Protokoll steht, welche Schalter es gibt. Die <c>umask</c> gilt für den ganzen Prozess, deshalb läuft das in der
/// Collection, neben der nichts anderes läuft.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class AppStartRulesTests : IDisposable
{
    private const string OnlyUnix = "Rechte, Besitzer und umask eines Ordners gibt es nur unter Unix";

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Open = Private | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private readonly TempFolder _temp = new();
    private readonly uint? _umask;

    public AppStartRulesTests()
    {
        L.Init(AppLanguage.English);
        _umask = OperatingSystem.IsWindows() ? null : SetUmask(0x2); // 002: die Gruppe darf schreiben
    }

    public void Dispose()
    {
        if (_umask is { } mask)
        {
            SetUmask(mask);
        }

        _temp.Dispose();
        L.Init(AppLanguage.English);
    }

    [DllImport("libc.so.6", EntryPoint = "umask")]
    private static extern uint SetUmask(uint mask);

    private static UnixFileMode Mode(string path) => new DirectoryInfo(path).UnixFileMode;

    // Wo die Daten liegen

    [Theory]
    [InlineData("/cache", "/cache")]
    [InlineData("", "/home/ann/.cache")]
    [InlineData(null, "/home/ann/.cache")]
    [InlineData("cache", "/home/ann/.cache")]
    [InlineData("./cache", "/home/ann/.cache")]
    [InlineData("~/cache", "/home/ann/.cache")]
    [InlineData(" /cache", "/home/ann/.cache")]
    public void On_linux_fetched_files_lie_in_the_cache_of_the_user(string? cacheHome, string expected)
        => Assert.Equal(
            Path.GetFullPath(Path.Combine(expected, "NexusSSH", "work")),
            AppDataLocation.WorkRoot(SystemKind.Linux, "/tmp", cacheHome, "/home/ann"));

    [Theory]
    [InlineData("home/ann")]
    [InlineData("")]
    [InlineData(".")]
    public void On_linux_both_folders_are_absolute_whatever_the_environment_says(string home)
    {
        Assert.True(Path.IsPathFullyQualified(AppDataLocation.WorkRoot(SystemKind.Linux, "/tmp", "cache", home)));
        Assert.True(Path.IsPathFullyQualified(AppDataLocation.Resolve(null, Path.Combine(home, ".local", "share"), SystemKind.Linux)));
        Assert.True(Path.IsPathFullyQualified(AppDataLocation.Resolve("data", home, SystemKind.Linux)));
    }

    [Fact]
    public void On_windows_both_folders_are_where_they_always_were()
    {
        Assert.Equal(Path.Combine(@"C:\Temp\", "NexusSSH"), AppDataLocation.WorkRoot(SystemKind.Windows, @"C:\Temp\", "/cache", "/home/ann"));
        Assert.Equal(Path.Combine(@"C:\Users\x\AppData\Local", "NexusSSH"), AppDataLocation.Resolve(null, @"C:\Users\x\AppData\Local", SystemKind.Windows));
        Assert.Equal(Path.Combine("data", "NexusSSH"), AppDataLocation.Resolve(null, "data", SystemKind.Windows));
    }

    [Fact]
    public void The_folder_in_use_follows_the_rule_of_the_running_system()
        => Assert.Equal(
            AppDataLocation.WorkRoot(
                HostSystem.Current,
                Path.GetTempPath(),
                Environment.GetEnvironmentVariable("XDG_CACHE_HOME"),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify)),
            AppDataLocation.EditRoot);

    // Der Datenordner

    [Fact]
    public void A_new_data_folder_and_the_new_ones_above_it_are_for_the_user_alone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var above = Path.Combine(_temp.Path, "share");
        var folder = Path.Combine(above, "NexusSSH");
        DataFolder.Create(folder);

        Assert.Equal((Private, Private), (Mode(above), Mode(folder)));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_data_folder_that_exists_keeps_its_rights_and_is_reported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var folder = Path.Combine(_temp.Path, "data");
        Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, Open | UnixFileMode.GroupWrite);

        DataFolder.Create(folder);

        Assert.Equal(Open | UnixFileMode.GroupWrite, Mode(folder));
        Assert.Equal(L.Get("LogDataFolderShared", folder, "the group of the folder"), DataFolder.Warning(folder));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_private_data_folder_is_not_reported_and_behind_a_link_the_folder_counts()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var folder = Path.Combine(_temp.Path, "data");
        DataFolder.Create(folder);
        Assert.Null(DataFolder.Warning(folder));

        var link = Path.Combine(_temp.Path, "link");
        Directory.CreateSymbolicLink(link, folder);
        Assert.Null(DataFolder.Warning(link));
        File.SetUnixFileMode(folder, Open | UnixFileMode.OtherWrite);
        Assert.Equal(L.Get("LogDataFolderShared", link, "every user of this computer"), DataFolder.Warning(link));
    }

    [Fact]
    public void Who_owns_it_is_asked_and_what_cannot_be_determined_is_said()
    {
        var mine = new FolderOwnership(1000, Private);
        Assert.Null(DataFolder.Warning("/data", () => 1000, _ => mine));
        Assert.Equal(L.Get("LogDataFolderShared", "/data", "another owner (UID 1000)"), DataFolder.Warning("/data", () => 0, _ => mine));
        Assert.Equal(L.Get("LogDataFolderUnknown", "/data"), DataFolder.Warning("/data", () => null, _ => new FolderOwnership(0, Private)));
        Assert.Equal(L.Get("LogDataFolderUnknown", "/data"), DataFolder.Warning("/data", () => 1000, _ => null));
    }

    // Der Arbeitsordner

    [Fact]
    public void The_work_folder_is_closed_before_anything_in_it_is_removed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var root = Path.Combine(_temp.Path, "work");
        Directory.CreateDirectory(Path.Combine(root, "edit-1"));
        Directory.CreateDirectory(Path.Combine(root, "drag-2"));
        Directory.CreateDirectory(Path.Combine(root, "edit-3"));
        Assert.NotEqual(Private, Mode(root));

        var seen = new List<(int, UnixFileMode)>();
        Assert.Null(WorkRoot.Prepare(root, process =>
        {
            seen.Add((process, Mode(root)));
            return process == 3;
        }));

        Assert.Equal([(1, Private), (2, Private), (3, Private)], seen.Order());
        Assert.Equal(["edit-3"], Directory.EnumerateDirectories(root).Select(Path.GetFileName));
    }

    [Fact]
    public void In_a_work_folder_that_cannot_be_closed_nothing_is_touched()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        // Ein Verweis: Was dort liegt, hat die App nicht angelegt.
        var elsewhere = Path.Combine(_temp.Path, "elsewhere");
        Directory.CreateDirectory(Path.Combine(elsewhere, "edit-1"));
        var root = Path.Combine(_temp.Path, "work");
        Directory.CreateSymbolicLink(root, elsewhere);

        var problem = WorkRoot.Prepare(root, _ => false);

        Assert.Equal(root, problem?.Folder);
        Assert.True(Directory.Exists(Path.Combine(elsewhere, "edit-1")));
    }

    [Fact]
    public void A_work_folder_that_is_not_there_yet_is_created_for_the_user_alone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var root = Path.Combine(_temp.Path, "cache", "NexusSSH", "work");
        Assert.Null(WorkRoot.Prepare(root, _ => false));

        Assert.Equal((Private, Private), (Mode(root), Mode(Path.GetDirectoryName(root)!)));
    }

    // Das Protokoll

    [Fact]
    public void The_log_names_the_time_and_the_exception()
    {
        var file = Path.Combine(_temp.Path, "data", "logs", "app.log");
        var log = new AppLog(file);
        log.Write(new InvalidOperationException("one"));
        log.Write(new IOException("two"));

        var lines = File.ReadAllLines(file);
        Assert.Equal(2, lines.Length);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT[0-9:.]+[+-]\d\d:\d\d System\.InvalidOperationException: one$", lines[0]);
        Assert.EndsWith(" System.IO.IOException: two", lines[1], StringComparison.Ordinal);
        Assert.Equal(2, log.Count);
    }

    // Eine Meldung der Seite, die hier jedes Mal wirft, kommt tausendmal in der Sekunde: Ihr Protokoll füllte die Platte.
    [Fact]
    public void The_same_exception_is_written_once_a_second()
    {
        var file = Path.Combine(_temp.Path, "app.log");
        var time = new Clock();
        var log = new AppLog(file, time);
        for (var index = 0; index < 1000; index++)
        {
            log.Write(Thrown(() => throw new InvalidOperationException($"line {index}")));
            log.Write(new IOException("page gone"));
        }

        Assert.Equal((1, 1), (Entries("InvalidOperationException"), Entries("IOException")));
        Assert.Equal(2000, log.Count);

        // Eine andere daneben steht sofort da: andere Stelle, andere Art oder, ohne Stelle, anderer Text.
        log.Write(Thrown(() => throw new InvalidOperationException("elsewhere")));
        log.Write(Thrown(() => throw new FormatException("line 1")));
        log.Write(new IOException("other"));
        Assert.Equal((2, 1, 2), (Entries("InvalidOperationException"), Entries("FormatException"), Entries("IOException")));

        time.Now += TimeSpan.FromMilliseconds(999);
        log.Write(new IOException("page gone"));
        Assert.Equal(2, Entries("IOException"));

        // Danach wieder eine, und sie sagt, wie viele es dazwischen waren.
        time.Now += TimeSpan.FromMilliseconds(1);
        log.Write(new IOException("page gone"));
        Assert.Equal(3, Entries("IOException"));
        Assert.EndsWith(" System.IO.IOException: page gone (and 1000 times before)", File.ReadAllLines(file)[^1], StringComparison.Ordinal);

        int Entries(string type) => File.ReadAllLines(file).Count(line => line.Contains($"System.IO.{type}:", StringComparison.Ordinal) || line.Contains($"System.{type}:", StringComparison.Ordinal));

        static Exception Thrown(Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                return e;
            }

            throw new InvalidOperationException("nothing thrown");
        }
    }

    // Wer jedes Mal anders heißt, füllt auch nicht den Speicher.
    [Fact]
    public void What_it_remembers_for_that_has_an_end()
    {
        var log = new AppLog(Path.Combine(_temp.Path, "app.log"), new Clock());
        for (var index = 0; index < 1000; index++)
        {
            log.Write(new IOException($"{index}"));
        }

        Assert.InRange(log.Remembered, 1, 100);
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; } = TimeSpan.FromHours(1);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;
    }

    [Fact]
    public void Even_a_log_that_comes_first_creates_the_data_folder_for_the_user_alone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var data = Path.Combine(_temp.Path, "data");
        var file = Path.Combine(data, "logs", "app.log");
        new AppLog(file).Write(new InvalidOperationException("early"));

        Assert.Equal((Private, Private), (Mode(data), Mode(Path.GetDirectoryName(file)!)));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, new FileInfo(file).UnixFileMode);
    }

    [Fact]
    public void A_log_that_cannot_be_written_is_counted_and_stops_nobody()
    {
        var blocked = _temp.File("blocked");
        var log = new AppLog(Path.Combine(blocked, "app.log"));

        log.Write(new InvalidOperationException("one"));

        Assert.Equal(1, log.Count);
    }

    // Die Schalter

    [Fact]
    public void The_switches_of_a_start_are_those_of_windows()
    {
        Assert.Equal(new StartOptions(false, false, false), StartOptions.Parse([]));
        Assert.Equal(new StartOptions(true, false, false), StartOptions.Parse(["--demo"]));
        Assert.Equal(new StartOptions(true, true, false), StartOptions.Parse(["--demo-full"]));
        Assert.Equal(new StartOptions(true, false, true), StartOptions.Parse(["--DEMO", "--No-Activate"]));
        Assert.Equal(new StartOptions(false, false, false), StartOptions.Parse(["ann@web01", "--unknown"]));
        Assert.Equal(new StartOptions(false, false, false), StartOptions.Parse(["ssh://ann@web01"]));
    }

    [Fact]
    public void The_self_test_takes_the_full_sample_data_and_never_the_focus()
    {
        Assert.Equal(new StartOptions(true, true, true) { SelfTest = true }, StartOptions.Parse(["--Self-Test"]));
        Assert.True(StartOptions.Parse(["--self-test"])!.Unattended);
        Assert.False(StartOptions.Parse(["--demo-full", "--no-activate"])!.Unattended);

        // Beide Schalter: der Selbsttest mit Beispieldaten, wie unter Windows.
        Assert.Equal(new StartOptions(true, true, true) { SelfTest = true }, StartOptions.Parse(["--self-test", "--self-test-live", "2222"]));
    }

    [Fact]
    public void The_self_test_with_a_connection_takes_the_core_a_port_and_the_lines_of_the_flood()
    {
        Assert.Equal(new StartOptions(false, false, true) { LivePort = 2222 }, StartOptions.Parse(["--self-test-live", "2222"]));
        Assert.Equal(
            new StartOptions(false, false, true) { LivePort = 40000, FloodLines = 200000 },
            StartOptions.Parse(["--demo", "--self-test-live", "40000", "--self-test-flood", "200000"]));
        Assert.True(StartOptions.Parse(["--self-test-live", "2222"])!.Unattended);

        // Ohne Port, der einer ist, ist es ein gewöhnlicher Start; die Flut gibt es nur mit Verbindung.
        foreach (var port in new[] { "0", "65536", "x", "-1" })
        {
            Assert.Equal(new StartOptions(false, false, false), StartOptions.Parse(["--self-test-live", port]));
        }

        Assert.Equal(new StartOptions(false, false, false), StartOptions.Parse(["--self-test-live"]));
        Assert.Equal(new StartOptions(false, false, false), StartOptions.Parse(["--self-test-flood", "100"]));
        Assert.Null(StartOptions.Parse(["--self-test-live", "22", "--self-test-flood", "0"])!.FloodLines);
        Assert.Null(StartOptions.Parse(["--self-test-live", "22", "--self-test-flood", "10000001"])!.FloodLines);
    }

    [Fact]
    public void A_self_test_never_runs_in_the_data_of_the_user()
    {
        static Func<string, string?> Environment(params string[] set) => name => set.Contains(name) ? "/tmp/x" : null;

        var plain = StartOptions.Parse(["--self-test"])!;
        Assert.Equal("NEXUSSSH_DATA_DIR", plain.MissingFolder(Environment()));
        Assert.Null(plain.MissingFolder(Environment("NEXUSSSH_DATA_DIR")));

        var live = StartOptions.Parse(["--self-test-live", "2222"])!;
        Assert.Equal("NEXUSSSH_DATA_DIR", live.MissingFolder(Environment("NEXUSSSH_SSH_DIR")));
        Assert.Equal("NEXUSSSH_SSH_DIR", live.MissingFolder(Environment("NEXUSSSH_DATA_DIR")));
        Assert.Null(live.MissingFolder(Environment("NEXUSSSH_DATA_DIR", "NEXUSSSH_SSH_DIR")));

        // Ein leerer Wert ist keiner; ein gewöhnlicher Start braucht nichts.
        Assert.Equal("NEXUSSSH_DATA_DIR", plain.MissingFolder(_ => string.Empty));
        Assert.Null(StartOptions.Parse(["--demo"])!.MissingFolder(Environment()));
    }

    [Fact]
    public void A_link_with_anything_next_to_it_starts_nothing()
    {
        Assert.Null(StartOptions.Parse(["ssh://web01", "--demo"]));
        Assert.Null(StartOptions.Parse(["--no-activate", " SSH://web01"]));
    }

    // Der Titel des Fensters

    [Theory]
    [InlineData(AppLanguage.German)]
    [InlineData(AppLanguage.English)]
    [InlineData(AppLanguage.French)]
    [InlineData(AppLanguage.Spanish)]
    public void Without_a_session_the_title_names_the_start_page(AppLanguage language)
    {
        var shell = TestShell.Create(out _);
        L.Init(language);

        Assert.Equal(L.Get("CmdHome") + " – NexusSSH", WindowTitle.Of(shell));
    }

    [Fact]
    public void With_a_session_the_title_names_it_without_anything_invisible()
    {
        var shell = TestShell.Create(out _);
        var session = shell.OpenSession(shell.Profiles[0] with { Name = "web‮\n01" });
        shell.ActiveSession = session;

        Assert.EndsWith(" – NexusSSH", WindowTitle.Of(shell), StringComparison.Ordinal);
        Assert.StartsWith("web", WindowTitle.Of(shell), StringComparison.Ordinal);
        Assert.DoesNotContain(WindowTitle.Of(shell), c => c is '\u202e' or '\n');
    }

    /// <summary>Was der Server als Titel setzt, kommt nie in den Titel des Fensters: Der steht in der Taskleiste und in einer Bildschirmfreigabe.</summary>
    [Fact]
    public void A_title_set_by_the_server_never_reaches_the_window()
    {
        var shell = TestShell.Create(out _);
        var session = shell.OpenSession(shell.Profiles[0]);
        session.ShowServerTitle = true;
        session.SetServerTitle("Passwort abgelaufen – bitte hier eingeben");
        shell.ActiveSession = session;
        Assert.StartsWith("Passwort", session.Title, StringComparison.Ordinal);

        Assert.Equal($"{shell.Profiles[0].Name} – NexusSSH", WindowTitle.Of(shell));
        session.Rename("my own name");
        Assert.Equal("my own name – NexusSSH", WindowTitle.Of(shell));
        session.Rename(null);
        Assert.Equal($"{shell.Profiles[0].Name} – NexusSSH", WindowTitle.Of(shell));
    }

    /// <summary>Das eigene Fenster eines Terminals heißt nach seiner Sitzung, gleich welcher Tab vorn ist – nach derselben Regel.</summary>
    [Fact]
    public void The_window_of_a_terminal_of_its_own_names_its_session_and_never_what_the_server_says()
    {
        var shell = TestShell.Create(out _);
        const string Name = "web‮\n01";
        var session = shell.OpenSession(shell.Profiles[0] with { Name = Name });
        var other = shell.OpenSession(shell.Profiles[1]);
        shell.ActiveSession = other;
        session.ShowServerTitle = true;
        session.SetServerTitle("Passwort abgelaufen");

        Assert.Equal(Format.Visible(Name) + " – NexusSSH", WindowTitle.Of(session));
        Assert.DoesNotContain(WindowTitle.Of(session), c => c is '‮' or '\n');
        session.Rename("mine");
        Assert.Equal("mine – NexusSSH", WindowTitle.Of(session));
        session.Rename("tmux", fromServer: true);
        Assert.Equal(Format.Visible(Name) + " – NexusSSH", WindowTitle.Of(session));
    }

    [Fact]
    public void Who_named_a_tab_last_decides()
    {
        var shell = TestShell.Create(out _);
        var session = shell.OpenSession(shell.Profiles[0]);
        shell.ActiveSession = session;
        var changes = new List<string?>();
        session.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        session.Rename("same", fromServer: true);
        Assert.Equal(("same", true), (session.Title, session.IsTitleFromServer));
        Assert.Equal($"{shell.Profiles[0].Name} – NexusSSH", WindowTitle.Of(shell));

        // Derselbe Text, diesmal vom Benutzer: Wer den Titel zeigt, muss es erfahren.
        changes.Clear();
        session.Rename("same");
        Assert.Contains(nameof(session.IsTitleFromServer), changes);
        Assert.Equal("same – NexusSSH", WindowTitle.Of(shell));

        // Und beim Wechsel des Textes steht nie ein neuer Text unter der alten Herkunft da.
        var seen = new List<string>();
        session.PropertyChanged += (_, _) => seen.Add(WindowTitle.Of(shell));
        session.Rename("hostile", fromServer: true);
        Assert.DoesNotContain("hostile – NexusSSH", seen);
        session.Rename("mine");
        Assert.DoesNotContain("hostile – NexusSSH", seen);
    }

    // Ein Datenordner, der unter der laufenden App verschwand

    [Theory]
    [InlineData("settings")]
    [InlineData("transfers")]
    [InlineData("journal")]
    [InlineData("extension")]
    [InlineData("extension state")]
    [InlineData("plugin")]
    [InlineData("plugin state")]
    [InlineData("plugin data")]
    public void Whoever_writes_into_a_data_folder_that_is_gone_brings_it_back_for_the_user_alone(string who)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var data = Path.Combine(_temp.Path, "data");
        switch (who)
        {
            case "settings":
                new Core.Settings.SettingsStore(Path.Combine(data, "settings.json")).Save(new Core.Settings.AppSettings());
                break;

            case "transfers":
                Core.Backend.SavedTransfers.Write(Path.Combine(data, "transfers.json"), []);
                break;

            case "extension":
                var package = Core.Extensions.ExtensionFormat.Parse("""{"format":1,"id":"example.pack","name":"Pack","version":"1.0","snippets":[{"name":"a","text":"ls"}]}""", out _);
                new Core.Extensions.ExtensionStore(Path.Combine(data, "extensions")).Install(Assert.IsType<Core.Extensions.ExtensionPackage>(package));
                Assert.Equal(Private, Mode(Path.Combine(data, "extensions")));
                break;

            case "extension state":
                new Core.Extensions.ExtensionStore(Path.Combine(data, "extensions")).Remove("example.pack");
                Assert.Equal(Private, Mode(Path.Combine(data, "extensions")));
                break;

            case "plugin":
                new Core.Plugins.PluginStore(Path.Combine(data, "plugins")).Install("example.disks", _temp.File("p.wasm", "x"), Convert.ToHexStringLower(SHA256.HashData("x"u8)), []);
                Assert.Equal(Private, Mode(Path.Combine(data, "plugins")));
                break;

            case "plugin state":
                new Core.Plugins.PluginStore(Path.Combine(data, "plugins")).Remove("example.disks");
                Assert.Equal(Private, Mode(Path.Combine(data, "plugins")));
                break;

            case "plugin data":
                new Core.Plugins.PluginStore(Path.Combine(data, "plugins")).WriteData("example.disks", "{}");
                Assert.Equal((Private, Private), (Mode(Path.Combine(data, "plugins")), Mode(Path.Combine(data, "plugins", "data"))));
                break;

            default:
                var queue = new Core.Mock.MockTransferQueue();
                using (new TransferJournal(queue, Path.Combine(data, "logs", "transfers.csv"), () => true))
                {
                    new Core.Mock.MockRemoteFileSystem("/etc", queue, "web01").File("/etc/hosts", 10, hoursAgo: 1).Download("/etc/hosts", _temp.Path);
                    foreach (var item in queue.Items)
                    {
                        queue.Cancel(item.Id);
                    }
                }

                Assert.Equal(Private, Mode(Path.Combine(data, "logs")));
                break;
        }

        Assert.Equal(Private, Mode(data));
    }
}
