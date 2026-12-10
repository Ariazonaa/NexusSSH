using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Mcp;

/// <summary>
/// Unter Linux der Weg vom Programm <c>nexusssh-mcp</c> zur laufenden App – das Gegenstück zur Named Pipe unter Windows
/// (<see cref="McpPipe"/>), mit denselben Nachrichten und derselben Regel: je Aufruf eine Verbindung; reißt sie, ist der Aufruf
/// abgebrochen. Ein Unix-Socket <c>nexusssh-mcp-&lt;Kennung&gt;.sock</c> (0600, die Kennung aus dem aufgelösten Datenordner – ein
/// Prüflauf mit <c>NEXUSSSH_DATA_DIR</c> landet nie in der App des Benutzers) im Ordner, den auch der Socket für weitere Starts nimmt
/// (<see cref="UnixSockets.Folder"/>: <c>$XDG_RUNTIME_DIR</c> oder ein eigener Ordner 0700, nie offen in <c>/tmp</c>). Jede Verbindung
/// prüft mit <c>SO_PEERCRED</c>, dass auf der anderen Seite derselbe Benutzer ist, in beiden Richtungen – auch root nicht still. Mehr
/// prüft der Socket nicht; die Sperren sitzen in der App (<c>ShellViewModel.Mcp.cs</c>).
/// Bewusst nicht die Named Pipe von .NET: Sie legt unter Linux ihren Socket offen in den Temp-Ordner.
/// </summary>
[SupportedOSPlatform("linux")]
public static class McpSocket
{
    /// <summary>So viele Aufrufe laufen höchstens zugleich, wie unter Windows.</summary>
    private const int MaxCallers = 4;

    /// <summary>So lange versucht es ein Aufruf: Die App öffnet den Socket gerade erst (die Einstellung kam eben).</summary>
    private static readonly TimeSpan Connecting = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan Again = TimeSpan.FromMilliseconds(50);

    /// <summary>Der Pfad des Sockets für diesen Datenordner, in <paramref name="folder"/> (<see cref="UnixSockets.Folder"/>).</summary>
    public static string PathIn(string folder, string dataFolder)
        => Path.Combine(folder, $"nexusssh-mcp-{LaunchHandOver.Key(UnixSockets.Resolved(dataFolder), SystemKind.Linux)}.sock");

    /// <summary>Der Pfad des Sockets für diesen Datenordner an diesem Rechner; <c>null</c>, wenn es keinen Ordner dafür gibt.</summary>
    public static string? PathFor(string dataFolder)
        => PosixFolders.User() is { } user && UnixSockets.Folder(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), Path.GetTempPath(), user) is { } folder
            ? PathIn(folder, dataFolder)
            : null;

    /// <summary>Schickt einen Aufruf an die App. <c>null</c>, wenn dort niemand lauscht oder ein anderer Benutzer.</summary>
    /// <param name="peer">Der Benutzer auf der anderen Seite (<see cref="UnixSockets.PeerUser"/>); die Tests stellen ihn.</param>
    /// <param name="user">Der eigene Benutzer; sonst der, als der dieses Programm läuft.</param>
    public static async Task<McpResult?> CallAsync(string path, McpCall call, CancellationToken cancellation, Func<Socket, uint?>? peer = null, uint? user = null)
    {
        peer ??= UnixSockets.PeerUser;
        if ((user ?? PosixFolders.User()) is not { } own || await ConnectAsync(path, cancellation) is not { } socket)
        {
            return null;
        }

        using (socket)
        {
            // Nur einer App desselben Benutzers: Ein fremder Prozess, der den Socket anlegen konnte, erführe sonst den Aufruf.
            if (peer(socket) != own)
            {
                return null;
            }

            await using var stream = new NetworkStream(socket, ownsSocket: false);
            try
            {
                await McpPipe.WriteAsync(stream, McpPipe.EncodeCall(call), cancellation);
                return await McpPipe.ReadAsync(stream, cancellation) is { } answer && McpPipe.ParseResult(answer) is { } result
                    ? result
                    : new McpResult("NexusSSH ended the call without an answer", IsError: true);
            }
            catch (Exception exception) when (exception is IOException or SocketException)
            {
                return new McpResult("NexusSSH ended the call without an answer", IsError: true);
            }
        }
    }

    // Verbindet und versucht es eine Weile wieder: Die App bindet den Socket erst, wenn die Einstellung an ist.
    private static async Task<Socket?> ConnectAsync(string path, CancellationToken cancellation)
    {
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            var connected = false;
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellation);
                connected = true;
                return socket;
            }
            catch (Exception exception) when (exception is SocketException or ArgumentException)
            {
                // ArgumentException: Der Pfad ist zu lang für einen Socket – dann gibt es dort auch keinen.
                if (exception is ArgumentException || Stopwatch.GetElapsedTime(since) >= Connecting)
                {
                    return null;
                }
            }
            finally
            {
                if (!connected)
                {
                    socket.Dispose();
                }
            }

            await Task.Delay(Again, cancellation);
        }
    }

    /// <summary>
    /// Nimmt Aufrufe an, bis <paramref name="stop"/> fällt; <paramref name="call"/> läuft auf einem Thread des Pools. Danach ist der
    /// Socket weg. Liegt an seinem Platz schon einer des Benutzers, hinter dem niemand hört, wird er ersetzt; hört dort eine App (Sperren
    /// wirken nicht) oder liegt dort etwas anderes, lauscht diese nicht.
    /// </summary>
    /// <param name="peer">Der Benutzer auf der anderen Seite (<see cref="UnixSockets.PeerUser"/>); die Tests stellen ihn.</param>
    /// <param name="user">Der eigene Benutzer; sonst der, als der die App läuft.</param>
    public static Task ListenAsync(string path, Func<McpCall, CancellationToken, Task<McpResult>> call, CancellationToken stop, Func<Socket, uint?>? peer = null, uint? user = null)
        => ListenAsync(path, call, stop, peer, user, accept: null, probe: null);

    internal static async Task ListenAsync(
        string path,
        Func<McpCall, CancellationToken, Task<McpResult>> call,
        CancellationToken stop,
        Func<Socket, uint?>? peer,
        uint? user,
        Func<Socket, CancellationToken, ValueTask<Socket>>? accept = null,
        Func<string, CancellationToken, Task<SocketError?>>? probe = null)
    {
        peer ??= UnixSockets.PeerUser;
        accept ??= static (listener, token) => listener.AcceptAsync(token);
        if ((user ?? PosixFolders.User()) is not { } own || await BindAsync(path, own, stop, probe) is not { } listener)
        {
            return;
        }

        var serving = new List<Task>();
        using var free = new SemaphoreSlim(MaxCallers, MaxCallers);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await free.WaitAsync(stop);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                Socket caller;
                try
                {
                    caller = await accept(listener, stop);
                }
                catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
                {
                    free.Release();
                    break;
                }
                catch (SocketException) when (!stop.IsCancellationRequested)
                {
                    // Eine abgebrochene Verbindung oder kurzzeitig knappe Deskriptoren beenden den Dienst nicht (wie McpPipe).
                    free.Release();
                    try
                    {
                        await Task.Delay(Again, stop);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }
                catch (SocketException)
                {
                    free.Release();
                    break;
                }

                serving.RemoveAll(task => task.IsCompleted);
                serving.Add(Task.Run(() => ServeAsync(caller, peer, own, call, free, stop), CancellationToken.None));
            }
        }
        finally
        {
            // .NET entfernt seinen gebundenen Unix-Socket beim Dispose selbst – ein Delete danach träfe einen schon neu gebundenen.
            listener.Dispose();
        }

        await Task.WhenAll(serving);
    }

    private static async Task ServeAsync(Socket caller, Func<Socket, uint?> peer, uint own, Func<McpCall, CancellationToken, Task<McpResult>> call, SemaphoreSlim free, CancellationToken stop)
    {
        try
        {
            using (caller)
            {
                // Nur derselbe Benutzer – root nicht still, obwohl ihn die Rechte am Socket nicht aufhalten.
                if (peer(caller) == own)
                {
                    await McpPipe.ServeAsync(new NetworkStream(caller, ownsSocket: false), call, stop);
                }
            }
        }
        finally
        {
            free.Release();
        }
    }

    // Schon das erste Binden steht unter der Sperre: Endet ein Listener während der Probe, kann kein dritter Start vor dem Ersetzen binden.
    // Nur einen eigenen Socket ersetzen, hinter dem niemand hört (ConnectionRefused).
    private static async Task<Socket?> BindAsync(string path, uint own, CancellationToken stop, Func<string, CancellationToken, Task<SocketError?>>? probe)
    {
        using var held = await AcquireLockAsync(path + ".lock", stop);
        if (held is null)
        {
            return null;
        }

        if (TryBind(path, out var error) is { } direct)
        {
            return direct;
        }

        if (error != SocketError.AddressAlreadyInUse || PosixFolders.SocketOwner(path) != own)
        {
            return null;
        }

        if (await (probe ?? ProbeAsync)(path, stop) != SocketError.ConnectionRefused)
        {
            return null;
        }

        Remove(path, own);
        return TryBind(path, out _);
    }

    private static Socket? TryBind(string path, out SocketError error)
    {
        error = SocketError.Success;
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(MaxCallers * 2);
            return listener;
        }
        catch (SocketException exception)
        {
            error = exception.SocketErrorCode;
            listener.Dispose();
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // ArgumentException: Der Pfad ist zu lang für einen Socket.
            error = SocketError.SocketError;
            listener.Dispose();
            return null;
        }
    }

    // Kurze Sperre um Binden, Prüfen und Ersetzen (O_NOFOLLOW, lstat/fstat-Vergleich, 0600 und flock).
    private static async Task<FileStream?> AcquireLockAsync(string lockPath, CancellationToken stop)
    {
        var since = Stopwatch.GetTimestamp();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                return new FileStream(PosixFolders.OpenLockFile(lockPath), FileAccess.ReadWrite);
            }
            catch (IOException exception) when (exception.HResult == PosixFolders.WouldBlockHResult && Stopwatch.GetElapsedTime(since) < Connecting)
            {
                try
                {
                    await Task.Delay(Again, stop);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return null;
    }

    // Prüft mit Frist, ob hinter dem Socket noch jemand hört; Fristende zählt nicht als tot (etwa bei voller Warteschlange).
    private static async Task<SocketError?> ProbeAsync(string path, CancellationToken stop)
    {
        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(stop);
        patience.CancelAfter(Connecting);
        try
        {
            await probe.ConnectAsync(new UnixDomainSocketEndPoint(path), patience.Token);
            return SocketError.Success;
        }
        catch (SocketException exception)
        {
            return exception.SocketErrorCode;
        }
        catch (Exception exception) when (exception is OperationCanceledException or ArgumentException)
        {
            return null;
        }
    }

    // Nur einen Socket des Benutzers, nie etwas anderes, das an seinem Platz liegt.
    private static void Remove(string path, uint own)
    {
        if (PosixFolders.SocketOwner(path) != own)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Beim nächsten Mal: Ein Socket, hinter dem niemand hört, wird dann ersetzt.
        }
    }
}
