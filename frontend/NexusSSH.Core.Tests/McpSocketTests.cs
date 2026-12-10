using System.Net.Sockets;
using System.Runtime.Versioning;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Mcp;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Unter Linux der Weg vom Programm für MCP-Programme zur laufenden App: ein Unix-Socket nur für den Benutzer, eine Verbindung je
/// Aufruf – wie die Named Pipe unter Windows (<see cref="McpPipeTests"/>).
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class McpSocketTests : IDisposable
{
    private const string OnlyLinux = "Unix-Sockets mit SO_PEERCRED gibt es so nur unter Linux";

    private static readonly CancellationToken Cancellation = TestContext.Current.CancellationToken;

    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Socket => Path.Combine(_temp.Path, "mcp.sock");

    private static uint Own => PosixFolders.User()!.Value;

    private static Func<McpCall, CancellationToken, Task<McpResult>> Echo => (call, _) => Task.FromResult(new McpResult(call.Tool + call.Arguments));

    [Fact]
    public void Each_data_folder_has_its_own_socket_and_a_link_to_it_is_the_same_folder()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var data = Directory.CreateDirectory(Path.Combine(_temp.Path, "data")).FullName;
        var link = Path.Combine(_temp.Path, "link");
        File.CreateSymbolicLink(link, data);

        var socket = McpSocket.PathIn("/run/user/1000", data);
        Assert.StartsWith("/run/user/1000/nexusssh-mcp-", socket, StringComparison.Ordinal);
        Assert.EndsWith(".sock", socket, StringComparison.Ordinal);
        Assert.Equal(socket, McpSocket.PathIn("/run/user/1000", data + "/"));
        Assert.Equal(socket, McpSocket.PathIn("/run/user/1000", link));
        Assert.NotEqual(socket, McpSocket.PathIn("/run/user/1000", data.ToUpperInvariant()));

        // Nie derselbe wie der für weitere Starts.
        Assert.DoesNotContain("/nexusssh-" + LaunchHandOver.Key(data, SystemKind.Linux), socket, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_call_travels_to_the_app_and_back_through_a_socket_for_the_user_alone()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        using var stop = new CancellationTokenSource();
        var listening = McpSocket.ListenAsync(Socket, Echo, stop.Token);

        var result = await McpSocket.CallAsync(Socket, new McpCall("servers", """{"a":5}"""), Cancellation);

        Assert.Equal(new McpResult("""servers{"a":5}"""), result);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Socket));
        Assert.Equal(Own, PosixFolders.SocketOwner(Socket));

        // Danach ist der Socket weg, und ein Aufruf findet niemanden.
        await stop.CancelAsync();
        await listening;
        Assert.False(File.Exists(Socket));
        Assert.Null(await McpSocket.CallAsync(Socket, new McpCall("servers", "{}"), Cancellation));
    }

    [Fact]
    public async Task Another_user_on_either_side_gets_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var called = false;
        using var stop = new CancellationTokenSource();
        var listening = McpSocket.ListenAsync(
            Socket,
            (call, cancellation) =>
            {
                called = true;
                return Echo(call, cancellation);
            },
            stop.Token,
            peer: _ => Own + 1);

        // Die App spricht nicht mit einem anderen Benutzer …
        var answer = await McpSocket.CallAsync(Socket, new McpCall("servers", "{}"), Cancellation);
        Assert.True(answer is null or { IsError: true });

        Assert.False(called);
        await stop.CancelAsync();
        await listening;

        // … und das Programm nicht mit einer App, die einem anderen gehört: Es schickt ihr den Aufruf gar nicht.
        using var again = new CancellationTokenSource();
        listening = McpSocket.ListenAsync(
            Socket,
            (call, cancellation) =>
            {
                called = true;
                return Echo(call, cancellation);
            },
            again.Token);
        Assert.Null(await McpSocket.CallAsync(Socket, new McpCall("servers", "{}"), Cancellation, peer: _ => Own + 1));
        Assert.False(called);
        Assert.NotNull(await McpSocket.CallAsync(Socket, new McpCall("servers", "{}"), Cancellation));
        await again.CancelAsync();
        await listening;
    }

    [Fact]
    public async Task A_socket_left_behind_is_replaced_but_one_in_use_or_anything_else_stays()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);

        // Eine App endete, ohne aufzuräumen: Ihr Socket liegt noch da, niemand hört. (Beim Schließen löscht .NET seinen Socket selbst; ein
        // zweiter Name derselben Datei bleibt – wie nach einem Absturz.)
        var bound = Path.Combine(_temp.Path, "bound.sock");
        using (var left = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            left.Bind(new UnixDomainSocketEndPoint(bound));
            using var link = System.Diagnostics.Process.Start("ln", [bound, Socket]);
            await link.WaitForExitAsync(Cancellation);
            Assert.Equal(0, link.ExitCode);
        }

        Assert.Equal(Own, PosixFolders.SocketOwner(Socket));
        using var stop = new CancellationTokenSource();
        var listening = McpSocket.ListenAsync(Socket, Echo, stop.Token);
        Assert.Equal("x{}", (await McpSocket.CallAsync(Socket, new McpCall("x", "{}"), Cancellation))?.Text);

        // Eine zweite hört nicht daneben, und die erste bleibt erreichbar.
        await McpSocket.ListenAsync(Socket, (_, _) => Task.FromResult(new McpResult("second")), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        Assert.Equal("x{}", (await McpSocket.CallAsync(Socket, new McpCall("x", "{}"), Cancellation))?.Text);
        await stop.CancelAsync();
        await listening;

        // Eine gewöhnliche Datei an seinem Platz bleibt, wie sie ist.
        var file = _temp.File("mcp.sock", "mine");
        await McpSocket.ListenAsync(file, Echo, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        Assert.Equal("mine", await File.ReadAllTextAsync(file, Cancellation));
    }

    [Fact]
    public async Task A_live_socket_with_a_full_backlog_or_a_symlink_or_foreign_socket_is_not_removed()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);

        // Ein Verweis auf einen eigenen, liegengebliebenen Socket: Dem Verweis wird nicht gefolgt, weder Verweis noch Ziel verschwinden.
        var staleTarget = Path.Combine(_temp.Path, "stale-target.sock");
        await LeaveStaleSocketAsync(staleTarget);
        File.CreateSymbolicLink(Socket, staleTarget);
        await McpSocket.ListenAsync(Socket, Echo, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        Assert.True(new FileInfo(Socket).LinkTarget == staleTarget);
        Assert.Equal(Own, PosixFolders.SocketOwner(staleTarget));
        File.Delete(Socket);

        // Ein liegengebliebener Socket eines anderen Benutzers bleibt stehen.
        await McpSocket.ListenAsync(staleTarget, Echo, CancellationToken.None, user: Own + 1).WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        Assert.Equal(Own, PosixFolders.SocketOwner(staleTarget));
        File.Delete(staleTarget);

        // Volle Warteschlange (kein ConnectionRefused, sondern EAGAIN/Frist): Der lebende Socket bleibt stehen, und der zweite Aufruf hängt nicht.
        using var alive = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        alive.Bind(new UnixDomainSocketEndPoint(Socket));
        alive.Listen(1);
        var queued = new List<Socket>();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    using var quick = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
                    await client.ConnectAsync(new UnixDomainSocketEndPoint(Socket), quick.Token);
                    queued.Add(client);
                }
                catch (Exception exception) when (exception is SocketException or OperationCanceledException)
                {
                    client.Dispose();
                    break;
                }
            }

            await Task.Run(() => McpSocket.ListenAsync(Socket, Echo, CancellationToken.None), Cancellation).WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
            Assert.Equal(Own, PosixFolders.SocketOwner(Socket));
        }
        finally
        {
            foreach (var client in queued)
            {
                client.Dispose();
            }
        }
    }

    [Fact]
    public async Task A_transient_accept_error_does_not_stop_the_listener()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        using var stop = new CancellationTokenSource();
        var failed = 0;
        var listening = McpSocket.ListenAsync(
            Socket,
            Echo,
            stop.Token,
            peer: null,
            user: null,
            accept: (listener, token) => Interlocked.Increment(ref failed) == 1
                ? ValueTask.FromException<Socket>(new SocketException((int)SocketError.ConnectionAborted))
                : listener.AcceptAsync(token));
        try
        {
            var result = await McpSocket.CallAsync(Socket, new McpCall("servers", "{}"), Cancellation);
            Assert.Equal(new McpResult("servers{}"), result);
            Assert.True(Volatile.Read(ref failed) >= 2);
        }
        finally
        {
            await stop.CancelAsync();
            await listening;
        }
    }

    [Fact]
    public async Task Only_connection_refused_replaces_a_stale_socket_and_parallel_listeners_leave_one_running()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);

        // Andere Fehler als ConnectionRefused (etwa WouldBlock oder Fristende) dürfen den Socket nicht entfernen.
        await LeaveStaleSocketAsync(Socket);
        await McpSocket.ListenAsync(Socket, Echo, CancellationToken.None, peer: null, user: null, probe: (_, _) => Task.FromResult<SocketError?>(SocketError.WouldBlock))
            .WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        Assert.Equal(Own, PosixFolders.SocketOwner(Socket));

        await McpSocket.ListenAsync(Socket, Echo, CancellationToken.None, peer: null, user: null, probe: (_, _) => Task.FromResult<SocketError?>(null))
            .WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        Assert.Equal(Own, PosixFolders.SocketOwner(Socket));

        // Zwei parallele Aufrufe auf einen liegengebliebenen Socket: genau einer übernimmt, der andere löscht seinen Socket nicht.
        using var stop = new CancellationTokenSource();
        var first = McpSocket.ListenAsync(Socket, Echo, stop.Token);
        var second = McpSocket.ListenAsync(Socket, Echo, stop.Token);
        var done = await Task.WhenAny(first, second).WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        await done;
        var winner = ReferenceEquals(done, first) ? second : first;
        Assert.False(winner.IsCompleted);
        Assert.Equal("ok{}", (await McpSocket.CallAsync(Socket, new McpCall("ok", "{}"), Cancellation))?.Text);

        await stop.CancelAsync();
        await winner;
        Assert.False(File.Exists(Socket));
    }

    [Fact]
    public async Task A_new_listener_cannot_bind_during_a_stale_socket_probe()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        using var previous = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        previous.Bind(new UnixDomainSocketEndPoint(Socket));
        previous.Listen(1);

        using var stop = new CancellationTokenSource();
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probed = new TaskCompletionSource<SocketError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = McpSocket.ListenAsync(Socket, Echo, stop.Token, peer: null, user: null, probe: (_, _) =>
        {
            probing.SetResult();
            return probed.Task;
        });
        var newcomer = Task.CompletedTask;
        try
        {
            await probing.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
            previous.Dispose();

            // Der dritte Start kommt nach dem Ende des alten Listeners, aber noch während der Ersatzpfad den Socket prüft.
            newcomer = McpSocket.ListenAsync(Socket, Echo, stop.Token);
            Assert.False(File.Exists(Socket));
            probed.SetResult(SocketError.ConnectionRefused);

            await newcomer.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
            Assert.Equal(new McpResult("ok{}"), await McpSocket.CallAsync(Socket, new McpCall("ok", "{}"), Cancellation));
        }
        finally
        {
            probed.TrySetResult(null);
            await stop.CancelAsync();
            await Task.WhenAll(replacement, newcomer).WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        }
    }

    [Fact]
    public async Task The_lock_file_refuses_symlinks_and_is_tightened_to_owner_only()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);

        var lockPath = Socket + ".lock";
        var victim = _temp.File("victim.txt", "keep");
        var openMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.SetUnixFileMode(victim, openMode);
        File.CreateSymbolicLink(lockPath, victim);

        await McpSocket.ListenAsync(Socket, Echo, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

        Assert.Equal(victim, new FileInfo(lockPath).LinkTarget);
        Assert.Equal("keep", await File.ReadAllTextAsync(victim, Cancellation));
        Assert.Equal(openMode, File.GetUnixFileMode(victim));
        Assert.False(File.Exists(Socket));

        File.Delete(lockPath);
        File.WriteAllText(lockPath, string.Empty);
        var looseMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead;
        File.SetUnixFileMode(lockPath, looseMode);

        using var stop = new CancellationTokenSource();
        var listening = McpSocket.ListenAsync(Socket, Echo, stop.Token);
        try
        {
            Assert.Equal(new McpResult("ok{}"), await McpSocket.CallAsync(Socket, new McpCall("ok", "{}"), Cancellation));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(lockPath));
        }
        finally
        {
            await stop.CancelAsync();
            await listening;
        }
    }

    private async Task LeaveStaleSocketAsync(string path)
    {
        var bound = Path.Combine(_temp.Path, $"bound-{Guid.NewGuid():N}.sock");
        using var left = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        left.Bind(new UnixDomainSocketEndPoint(bound));
        using var link = System.Diagnostics.Process.Start("ln", [bound, path]);
        await link.WaitForExitAsync(Cancellation);
        Assert.Equal(0, link.ExitCode);
    }

    [Fact]
    public async Task Giving_up_on_a_call_cancels_it_in_the_app()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        using var stop = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var listening = McpSocket.ListenAsync(
            Socket,
            async (_, cancellation) =>
            {
                await using (cancellation.Register(cancelled.SetResult))
                {
                    started.SetResult();
                    await Task.Delay(Timeout.Infinite, cancellation);
                }

                return new McpResult("never");
            },
            stop.Token);

        using var giveUp = new CancellationTokenSource();
        var call = McpSocket.CallAsync(Socket, new McpCall("x", "{}"), giveUp.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        await giveUp.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        await stop.CancelAsync();
        await listening;
    }
}
