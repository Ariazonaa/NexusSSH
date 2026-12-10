using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.Versioning;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Services;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>Eine App je Datenordner: Sperre, Socket und Übergabe der Argumente – an echten Sockets in einem eigenen Ordner.</summary>
[SupportedOSPlatform("linux")]
public sealed class LaunchSocketTests : IDisposable
{
    private const string OnlyLinux = "Unix-Sockets mit SO_PEERCRED gibt es nur unter Linux";

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);

    private readonly TempFolder _temp = new();
    private readonly List<IDisposable> _open = [];
    private readonly ConcurrentQueue<LaunchRequest?> _received = new();

    public LaunchSocketTests()
    {
        Run = Path.Combine(_temp.Path, "run");
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(Run, Private);
            User = PosixFolders.User()!.Value;
        }
    }

    private string Run { get; }

    private uint User { get; }

    // Den Datenordner gibt es beim Start schon (AppStart.Prepare); die Sperre liegt darin.
    private string Data(string name = "data") => Directory.CreateDirectory(Path.Combine(_temp.Path, name)).FullName;

    public void Dispose()
    {
        foreach (var open in _open)
        {
            open.Dispose();
        }

        _temp.Dispose();
    }

    private LaunchStart Begin(
        IReadOnlyList<string> arguments,
        string? data = null,
        Func<Socket, uint?>? peer = null,
        TimeSpan? patience = null,
        string? run = null,
        Func<string, (FileStream? Held, bool Taken)>? lockFile = null)
    {
        var begun = LaunchSocket.Begin(run ?? Run, data ?? Data(), arguments, User, patience ?? Short, peer, lockFile);
        if (begun.Socket is { } socket)
        {
            _open.Add(socket);
        }

        return begun;
    }

    // Die erste App: Sie hat den Datenordner und nimmt Starts an; ihre „Oberfläche“ nimmt sie sofort entgegen.
    private LaunchSocket First(string? data = null, Func<Socket, uint?>? peer = null)
    {
        var first = Begin([], data, peer);
        Assert.Equal(LaunchClaim.Owner, first.Claim);
        first.Socket!.Listen(_received.Enqueue, action => action());
        return first.Socket;
    }

    private static Socket Raw(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Connect(new UnixDomainSocketEndPoint(path));
        return socket;
    }

    // Die App hat aufgelegt, ohne zu antworten (bei Ungelesenem meldet Linux das als zurückgesetzt); eine Frist, die abläuft, lässt den
    // Test scheitern.
    private static bool Answered(Socket socket)
    {
        socket.ReceiveTimeout = 5000;
        try
        {
            return socket.Receive(new byte[1]) > 0;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
        {
            return false;
        }
    }

    [Fact]
    public void A_second_start_hands_its_link_to_the_first_and_ends()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        First();

        Assert.Equal(new LaunchStart(LaunchClaim.HandedOver, null), Begin(["ssh://deploy@build.example:2222"]));
        Assert.Equal(new LaunchStart(LaunchClaim.HandedOver, null), Begin([]));

        Assert.Equal(2, _received.Count);
        Assert.Equal(new QuickTarget("deploy", "build.example", 2222), _received.First()!.Target);
        Assert.Null(_received.Last());
    }

    // Das Zeichen des Desktops kommt mit hinüber – auch bei einem Start, dessen Argumente nichts verlangen: Seine Startanzeige soll enden.
    [Fact]
    public void A_second_start_hands_over_its_startup_token()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var first = Begin([]);
        ConcurrentQueue<string> tokens = new();
        first.Socket!.Listen(_received.Enqueue, action => action(), tokens.Enqueue);

        var data = Path.Combine(_temp.Path, "data");
        Assert.Equal(LaunchClaim.HandedOver, LaunchSocket.Begin(Run, data, [], User, Short, startupToken: "kwin-1_TIME42").Claim);
        Assert.Equal(LaunchClaim.HandedOver, LaunchSocket.Begin(Run, data, ["--no-activate"], User, Short, startupToken: "kwin-2").Claim);
        Assert.Equal(LaunchClaim.HandedOver, LaunchSocket.Begin(Run, data, [], User, Short, startupToken: "kein Zeichen").Claim);

        Assert.Equal(["kwin-1_TIME42", "kwin-2"], tokens);
        Assert.Equal([null, null], _received);
    }

    [Fact]
    public void A_caller_of_another_user_is_turned_away_root_too()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var foreign = User == 0 ? 1u : 0u;
        First(peer: _ => foreign);

        Assert.Equal(LaunchClaim.Blocked, Begin(["ssh://deploy@build.example"]).Claim);
        Assert.Empty(_received);
    }

    [Fact]
    public void A_second_start_tells_nothing_to_a_socket_of_another_user()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        First();

        Assert.Equal(LaunchClaim.Blocked, Begin(["ssh://deploy@build.example"], peer: _ => User + 1).Claim);
        Assert.Empty(_received);
    }

    [Fact]
    public void A_stale_socket_is_replaced()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        // Was eine abgestürzte App hinterließ: die Datei des Sockets, aber niemand mehr dahinter und keine Sperre.
        var first = First();
        var path = first.Path!;
        first.Dispose();
        _open.Remove(first);
        File.Delete(path);

        // .NET löscht die Datei eines Sockets, den es gebunden hat, beim Schließen; ein abgestürzter Prozess tut das nicht. Unter einem
        // anderen Namen bleibt sie liegen.
        using (var stale = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            stale.Bind(new UnixDomainSocketEndPoint(path + ".was"));
            File.Move(path + ".was", path);
        }

        Assert.Equal(User, PosixFolders.SocketOwner(path));
        Assert.Throws<SocketException>(() => Raw(path).Dispose());

        First();
        Assert.Equal(LaunchClaim.HandedOver, Begin(["ssh://deploy@build.example"]).Claim);
        Assert.Single(_received);
    }

    [Fact]
    public void Something_else_at_the_place_of_the_socket_is_never_deleted_and_the_lock_stays()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var first = First();
        var path = first.Path!;
        first.Dispose();
        _open.Remove(first);
        File.Delete(path);
        File.WriteAllText(path, "not mine to delete");

        // Die App läuft ohne Socket, behält aber den Datenordner: Ein weiterer Start wird keine zweite App.
        var alone = Begin([]);
        Assert.Equal(LaunchClaim.Owner, alone.Claim);
        Assert.False(alone.Socket!.IsListening);
        Assert.Equal("not mine to delete", File.ReadAllText(path));
        Assert.Null(PosixFolders.SocketOwner(path));
        Assert.Equal(LaunchClaim.Blocked, Begin(["ssh://deploy@build.example"]).Claim);
    }

    [Fact]
    public void A_link_or_a_trailing_slash_to_the_data_folder_finds_the_same_app()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        First();
        var link = Path.Combine(_temp.Path, "link");
        Directory.CreateSymbolicLink(link, Data());

        Assert.Equal(LaunchClaim.HandedOver, Begin(["ssh://deploy@build.example"], link).Claim);
        Assert.Equal(LaunchClaim.HandedOver, Begin(["ssh://deploy@build.example"], Data() + "/").Claim);
        Assert.Equal(2, _received.Count);
    }

    [Fact]
    public void A_start_with_another_runtime_folder_becomes_no_second_app()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        // su -, cron, systemd-run: ein anderes $XDG_RUNTIME_DIR. Den Socket findet der Start dann nicht, die Sperre im Datenordner schon.
        First();
        var other = Path.Combine(_temp.Path, "other-run");
        Directory.CreateDirectory(other, Private);

        Assert.Equal(LaunchClaim.Blocked, Begin(["ssh://deploy@build.example"], run: other).Claim);
        Assert.Empty(_received);
    }

    [Fact]
    public void Without_working_file_locks_the_socket_of_a_living_app_is_never_deleted()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        // DOTNET_SYSTEM_IO_DISABLEFILELOCKING oder ein Dateisystem, auf dem flock still nichts tut: Jeder Start bekommt die Sperre.
        var first = First();
        var fake = Path.Combine(_temp.Path, "no-lock");
        var second = Begin(["ssh://deploy@build.example"], lockFile: _ => (new FileStream(fake, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite), false));

        Assert.Equal(LaunchClaim.HandedOver, second.Claim);
        Assert.Single(_received);
        Assert.Equal(User, PosixFolders.SocketOwner(first.Path!));
        Assert.Equal(LaunchClaim.HandedOver, Begin([]).Claim);
    }

    [Fact]
    public void A_second_start_waits_a_moment_for_a_first_one_that_has_no_socket_yet()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        // Zwei Starts fast zugleich: Der erste hat die Sperre schon, aber noch keinen Socket.
        var early = new FileStream(Path.Combine(Data(), LaunchSocket.LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _ = Task.Delay(Short, TestContext.Current.CancellationToken).ContinueWith(
            _ =>
            {
                early.Dispose();
                First();
            },
            TaskScheduler.Default);

        Assert.Equal(LaunchClaim.HandedOver, Begin(["ssh://deploy@build.example"], patience: TimeSpan.Zero).Claim);
        Assert.Single(_received);
    }

    // Ein zweiter Start kurz nach einem kalten Start: Die erste App hat den Datenordner, aber noch kein Fenster. Er wartet, bis sie
    // annimmt – länger, als eine Antwort dauern darf –, und übergibt dann; nie sagt er „läuft schon“, während sie ihn später doch öffnet.
    [Fact]
    public void A_second_start_soon_after_a_cold_start_waits_for_the_window_and_hands_over_once()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var first = Begin([]);
        Assert.Equal(LaunchClaim.Owner, first.Claim);
        _ = Task.Delay(TimeSpan.FromSeconds(9), TestContext.Current.CancellationToken).ContinueWith(
            _ => first.Socket!.Listen(_received.Enqueue, action => action()),
            TaskScheduler.Default);

        Assert.Equal(LaunchClaim.HandedOver, Begin(["ssh://deploy@build.example"], patience: TimeSpan.FromSeconds(20)).Claim);
        Assert.Single(_received);
    }

    // Hört die erste App, nimmt den Start aber nicht an (die Oberfläche hängt), schickt ihn der zweite nicht noch einmal: Sie könnte ihn
    // später doch öffnen – dann doppelt.
    [Fact]
    public void A_start_that_was_sent_but_not_taken_is_not_sent_again()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var first = Begin([]);
        ConcurrentQueue<Action> later = new();
        _ = Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken).ContinueWith(
            _ => first.Socket!.Listen(_received.Enqueue, later.Enqueue),
            TaskScheduler.Default);

        Assert.Equal(LaunchClaim.Blocked, Begin(["ssh://deploy@build.example"], patience: TimeSpan.FromSeconds(8)).Claim);
        foreach (var action in later)
        {
            action();
        }

        Assert.Single(_received);
    }

    [Fact]
    public void Two_data_folders_have_two_sockets()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var first = First(Data("one"));
        var second = First(Data("two"));

        Assert.NotEqual(first.Path, second.Path);
        Assert.Equal(LaunchClaim.HandedOver, Begin(["ssh://deploy@build.example"], Data("two")).Claim);
        Assert.Single(_received);
    }

    [Fact]
    public void Only_the_user_reaches_the_socket_and_its_folder()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var first = First();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(first.Path!));
        Assert.Equal(Run, Path.GetDirectoryName(first.Path));

        // Ohne einen Laufzeitordner nur für den Benutzer: ein eigener Ordner im Temp-Ordner, 0700 – angelegt, wenn es ihn nicht gibt.
        var temp = Path.Combine(_temp.Path, "tmp");
        Directory.CreateDirectory(temp);
        var own = Path.Combine(temp, $"nexusssh-{User}");
        Assert.Equal(own, LaunchSocket.Folder(null, temp, User));
        Assert.Equal(Private, new DirectoryInfo(own).UnixFileMode);
        Assert.Equal(Run, LaunchSocket.Folder(Run, temp, User));

        // Ein Laufzeitordner, den andere lesen, oder einer eines anderen Benutzers gilt nicht.
        var open = Path.Combine(_temp.Path, "open");
        Directory.CreateDirectory(open);
        File.SetUnixFileMode(open, Private | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        Assert.Equal(own, LaunchSocket.Folder(open, temp, User));
        Assert.Equal(own, LaunchSocket.Folder(Run, temp, User, path => path == Run ? new FolderOwnership(User + 1, Private) : PosixFolders.Read(path, follow: false)));
        Assert.Equal(own, LaunchSocket.Folder("relative/run", temp, User));

        // Gehört der eigene Ordner im Temp-Ordner jemand anderem oder ist er ein Verweis: gar keiner.
        Assert.Null(LaunchSocket.Folder(null, temp, User, path => path == own ? new FolderOwnership(User + 1, Private) : null));
        Directory.Delete(own);
        Directory.CreateSymbolicLink(own, Run);
        Assert.Null(LaunchSocket.Folder(null, temp, User));
    }

    [Fact]
    public void A_message_too_large_or_broken_is_dropped_and_the_next_one_arrives()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var first = First();

        using (var large = Raw(first.Path!))
        {
            var head = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(head, LaunchHandOver.MaxBytes + 1);
            large.Send(head);
            Assert.False(Answered(large));
        }

        using (var broken = Raw(first.Path!))
        {
            broken.Send(new byte[] { 1, 0 });
        }

        Assert.Equal(LaunchClaim.HandedOver, Begin(["ssh://deploy@build.example"]).Claim);
        Assert.Single(_received);
    }

    [Fact]
    public void A_start_counts_as_delivered_only_when_the_window_took_it()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        // Die Oberfläche der ersten App hängt: Sie nimmt nichts entgegen, also hat der zweite Start nichts zugestellt.
        var first = Begin([]);
        first.Socket!.Listen(_received.Enqueue, _ => { });

        Assert.Equal(LaunchClaim.Blocked, Begin(["ssh://deploy@build.example"]).Claim);
        Assert.Empty(_received);
    }

    [Fact]
    public void While_the_first_app_ends_a_second_start_waits_and_takes_over()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var first = First();
        first.Stop();
        _ = Task.Delay(Short, TestContext.Current.CancellationToken).ContinueWith(_ => first.Dispose(), TaskScheduler.Default);

        var second = Begin(["ssh://deploy@build.example"], patience: TimeSpan.FromSeconds(10));

        Assert.Equal(LaunchClaim.Owner, second.Claim);
        Assert.Empty(_received);
    }

    [Fact]
    public void Without_a_folder_for_the_socket_the_lock_still_holds_and_without_a_lock_the_app_starts_unguarded()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        using var alone = LaunchSocket.Begin(null, Data(), [], User, Short).Socket!;
        Assert.False(alone.IsListening);
        Assert.Equal(new LaunchStart(LaunchClaim.Blocked, null), LaunchSocket.Begin(null, Data(), [], User, Short));

        // Die Sperre lässt sich gar nicht anlegen.
        Directory.CreateDirectory(Path.Combine(Data("locked"), LaunchSocket.LockName));
        Assert.Equal(new LaunchStart(LaunchClaim.Unguarded, null), LaunchSocket.Begin(Run, Data("locked"), [], User, Short));
    }
}
