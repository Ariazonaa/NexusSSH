using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using NexusSSH.Core;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Services;

namespace NexusSSH.Linux.Interop;

/// <summary>Wie ein Start mit der Sperre seines Datenordners ausging.</summary>
internal enum LaunchClaim
{
    /// <summary>Diese App hat den Datenordner; weitere Starts kommen über ihren Socket.</summary>
    Owner,

    /// <summary>Eine andere App hat ihn und hat die Argumente dieses Starts angenommen: Er endet.</summary>
    HandedOver,

    /// <summary>Eine andere App hat ihn, antwortet aber nicht und gibt ihn nicht frei.</summary>
    Blocked,

    /// <summary>Ob eine andere App läuft, lässt sich nicht feststellen; diese startet ohne Sperre.</summary>
    Unguarded,
}

/// <summary>
/// Das Ergebnis von <see cref="LaunchSocket.Begin"/>; <see cref="Socket"/> bei <see cref="LaunchClaim.Owner"/> – er hält die Sperre,
/// auch wenn er keine Starts annimmt (<see cref="LaunchSocket.IsListening"/>).
/// </summary>
internal sealed record LaunchStart(LaunchClaim Claim, LaunchSocket? Socket);

/// <summary>
/// Je Datenordner läuft eine App – wie unter Windows (<c>LaunchPipe</c>). Zwei Apps auf einem Datenordner verwürfen sich
/// gegenseitig Einstellungen, Profile und die Spuren der Transfers. Ein zweiter Start reicht seine Argumente (ein Ziel, ein
/// <c>ssh://</c>-Link) an die laufende weiter und endet, vor dem Kern.
/// <list type="bullet">
/// <item>Ob eine läuft, sagt eine Sperre (<c>flock</c> über <see cref="FileShare.None"/>) auf <see cref="LockName"/> im Datenordner
/// selbst: Über einen Verweis, mit einem Strich am Ende oder mit einem anderen <c>$XDG_RUNTIME_DIR</c> (su -, cron, systemd-run) ist
/// es dieselbe Datei. Sie gehört dem Prozess, bis er endet, auch nach einem Absturz.</item>
/// <item>Der Socket <c>nexusssh-&lt;Kennung&gt;.sock</c> (0600, die Kennung aus dem aufgelösten Datenordner) liegt in
/// <c>$XDG_RUNTIME_DIR</c>, wenn der nur dem Benutzer gehört, sonst in einem eigenen Ordner 0700 im Temp-Ordner (<see cref="Folder"/>) –
/// nie offen in <c>/tmp</c>. Findet ein zweiter Start ihn nicht, sagt er nach <see cref="Patience"/>, dass schon eine App läuft: nie
/// eine zweite.</item>
/// <item>Ein Socket, der noch daliegt, wird ersetzt, wenn niemand dahinter hört und er ein Socket des Benutzers ist. Hört dort doch eine
/// App, obwohl die Sperre frei war (Sperren wirken nicht: <c>DOTNET_SYSTEM_IO_DISABLEFILELOCKING</c>, ein Dateisystem ohne flock), bekommt
/// sie die Argumente; gelöscht wird ihr Socket nie. Lässt sich keiner binden, läuft die App mit der Sperre, aber ohne Socket.</item>
/// <item>Jede Verbindung prüft mit <c>SO_PEERCRED</c>, dass auf der anderen Seite derselbe Benutzer ist, in beiden Richtungen – auch
/// root nicht still, obwohl er die Rechte am Socket übergehen kann.</item>
/// <item>Angekommen ist ein Start erst mit der Antwort (<see cref="LaunchHandOver.Taken"/>), und die geht erst hinaus, wenn die
/// Oberfläche ihn angenommen hat: Verbinden und Schreiben erledigt der Kernel auch für eine App, die hängt. Deshalb hört die App erst mit
/// ihrem Fenster (<see cref="Listen"/>); bis dahin versucht es ein zweiter Start immer wieder, bis zu <see cref="Patience"/>. Sonst hinge er
/// nach einem kalten Start in der Warteschlange, sagte nach seiner Frist „läuft schon“ – und die App öffnete ihn danach doch. Was
/// verbunden war und keine Antwort bekam, schickt er nicht noch einmal. Wirken Sperren nicht, kann ein Start in dieser Zeit den Socket
/// einer App, die noch nicht hört, für einen alten halten.</item>
/// </list>
/// Was ankommt, ist fremde Eingabe wie jedes Argument (<see cref="LaunchHandOver.Read"/>), und ein Ziel verbindet erst nach der
/// Rückfrage.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LaunchSocket : IDisposable
{
    /// <summary>Die Sperre im Datenordner.</summary>
    internal const string LockName = "app.lock";

    /// <summary>So lange wartet ein Start, bis eine App, die nicht antwortet, den Datenordner freigibt – meist beendet sie sich gerade.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    // Hört eine App, hat sie ihr Fenster: Sie antwortet, sobald die Oberfläche den Start nahm (höchstens nach Taking) – mit etwas Luft.
    private static readonly TimeSpan Reply = TimeSpan.FromSeconds(8);

    // Zwei Starts fast zugleich: Der erste hat die Sperre, aber noch keinen Socket – so lange versucht es der zweite (wie Connect(1000)
    // unter Windows). Auch die Frist eines einzelnen Versuchs: Ist die Warteschlange der App voll, wartete das Verbinden sonst ohne Ende.
    private static readonly TimeSpan Connecting = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Reading = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Taking = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan Again = TimeSpan.FromMilliseconds(100);
    private static readonly byte[] TakenReply = [LaunchHandOver.Taken];

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Rights = Private | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    // SOL_SOCKET und SO_PEERCRED (asm-generic, gleich auf x64 und arm64); dahinter `struct ucred` aus pid, uid und gid.
    private const int SocketLevel = 1;
    private const int PeerCredentials = 17;

    private const string Library = "libc.so.6";

    private readonly FileStream _lock;
    private readonly Socket? _listener;
    private readonly uint _user;
    private readonly Func<Socket, uint?> _peer;
    private readonly CancellationTokenSource _stop = new();

    private LaunchSocket(FileStream held, Socket? listener, string? path, uint user, Func<Socket, uint?> peer)
        => (_lock, _listener, Path, _user, _peer) = (held, listener, path, user, peer);

    /// <summary>Der Pfad des Sockets; <c>null</c>, wenn es keinen Ordner dafür gibt.</summary>
    internal string? Path { get; }

    /// <summary>
    /// Ob weitere Starts hereinkommen (sobald <see cref="Listen"/> läuft); sonst hält die App nur die Sperre, und ein zweiter Start sagt,
    /// dass sie schon läuft.
    /// </summary>
    internal bool IsListening => _listener is not null;

    /// <summary>
    /// Wo der Socket liegt: <paramref name="runtime"/> (<c>$XDG_RUNTIME_DIR</c>), wenn der ein absoluter Pfad ist und nur dem Benutzer
    /// gehört; sonst <c>nexusssh-&lt;uid&gt;</c> im Temp-Ordner, angelegt mit 0700, und nur, wenn er danach dem Benutzer allein gehört und
    /// kein Verweis ist. <c>null</c>: nirgends.
    /// </summary>
    internal static string? Folder(string? runtime, string temp, uint user, Func<string, FolderOwnership?>? read = null)
        => UnixSockets.Folder(runtime, temp, user, read);

    /// <summary>
    /// Nimmt den Datenordner für diese App in Anspruch oder gibt die Argumente der App, die ihn hat. Antwortet die nicht, wartet der
    /// Start bis zu <paramref name="patience"/> darauf, dass sie ihn freigibt, und übernimmt dann.
    /// </summary>
    /// <param name="folder">Wo der Socket liegt (<see cref="Folder"/>); <c>null</c>: ohne Socket, nur mit der Sperre.</param>
    /// <param name="dataFolder">Der Datenordner; es gibt ihn schon (<c>AppStart.Prepare</c>).</param>
    /// <param name="peer">Der Benutzer auf der anderen Seite einer Verbindung (<see cref="PeerUser"/>); die Tests stellen ihn.</param>
    /// <param name="lockFile">Nimmt die Sperre (<see cref="Lock"/>); die Tests stellen eine, die nicht wirkt.</param>
    /// <param name="startupToken">Das Zeichen des Desktops für diesen Start (<see cref="StartupNotice"/>); es geht mit hinüber.</param>
    internal static LaunchStart Begin(
        string? folder,
        string dataFolder,
        IReadOnlyList<string> arguments,
        uint user,
        TimeSpan patience,
        Func<Socket, uint?>? peer = null,
        Func<string, (FileStream? Held, bool Taken)>? lockFile = null,
        string? startupToken = null)
    {
        peer ??= PeerUser;
        lockFile ??= Lock;
        var lockPath = System.IO.Path.Combine(dataFolder, LockName);
        var socket = folder is null ? null : System.IO.Path.Combine(folder, $"nexusssh-{LaunchHandOver.Key(Resolved(dataFolder), SystemKind.Linux)}.sock");
        var (held, taken) = lockFile(lockPath);
        if (held is null)
        {
            if (!taken)
            {
                return new LaunchStart(LaunchClaim.Unguarded, null);
            }

            var handed = socket is null ? Delivery.Unreached : HandOver(socket, arguments, startupToken, user, peer, Connecting);
            if (handed == Delivery.Taken)
            {
                return new LaunchStart(LaunchClaim.HandedOver, null);
            }

            // Nicht angekommen: Meist startet die andere noch (sie hört erst mit ihrem Fenster) oder beendet sich gerade – dann bekommt sie
            // die Argumente, sobald sie hört, bzw. dieser Start übernimmt, sobald sie weg ist. Hängt sie, oder findet er ihren Socket nicht,
            // sagt er das, statt eine zweite daneben zu öffnen.
            Func<Delivery>? again = handed == Delivery.Unreached && socket is not null
                ? () => HandOver(socket, arguments, startupToken, user, peer, TimeSpan.Zero)
                : null;
            (held, var delivered) = AwaitLock(lockPath, patience, lockFile, again);
            if (delivered)
            {
                return new LaunchStart(LaunchClaim.HandedOver, null);
            }

            if (held is null)
            {
                return new LaunchStart(LaunchClaim.Blocked, null);
            }
        }
        else if (socket is not null && PosixFolders.SocketOwner(socket) == user && Connect(socket, TimeSpan.Zero) is { } alive)
        {
            // Die Sperre war frei, und doch hört dort eine App: Sperren wirken hier nicht. Sie bekommt die Argumente, ihr Socket bleibt.
            alive.Dispose();
            if (HandOver(socket, arguments, startupToken, user, peer, TimeSpan.Zero) == Delivery.Taken)
            {
                held.Dispose();
                return new LaunchStart(LaunchClaim.HandedOver, null);
            }

            return new LaunchStart(LaunchClaim.Owner, new LaunchSocket(held, null, socket, user, peer));
        }

        return new LaunchStart(LaunchClaim.Owner, Own(held, socket, user, peer));
    }

    // Unter Unix nimmt .NET für FileShare.None ein flock (LOCK_EX | LOCK_NB) – frei wird es mit dem Ende des Prozesses, und an Kinder
    // vererbt wird es nicht (O_CLOEXEC). Hält es ein anderer, scheitert das Öffnen einer Datei, die es gibt.
    private static (FileStream? Held, bool Taken) Lock(string path)
    {
        try
        {
            return (new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }), false);
        }
        catch (IOException) when (File.Exists(path))
        {
            return (null, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, false);
        }
    }

    // Wartet bis zu `patience` auf die Sperre; `handOver` versucht es derweil immer wieder bei der App, die sie hat (bis sie hört).
    // `Delivered`: Sie hat die Argumente angenommen.
    private static (FileStream? Held, bool Delivered) AwaitLock(string path, TimeSpan patience, Func<string, (FileStream? Held, bool Taken)> lockFile, Func<Delivery>? handOver)
    {
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            var (held, taken) = lockFile(path);
            if (held is not null || !taken)
            {
                return (held, false);
            }

            // Verbunden, aber nicht angenommen (die Oberfläche hängt): nicht noch einmal schicken – sie könnte es später doch öffnen.
            switch (handOver?.Invoke())
            {
                case Delivery.Taken:
                    return (null, true);
                case Delivery.Unanswered:
                    handOver = null;
                    break;
            }

            if (Stopwatch.GetElapsedTime(since) >= patience)
            {
                return (null, false);
            }

            Thread.Sleep(Again);
        }
    }

    // Der Datenordner ohne Verweise und ohne Strich am Ende: Über einen Verweis ist es derselbe Ordner und derselbe Socket.
    private static string Resolved(string folder) => UnixSockets.Resolved(folder);

    private static LaunchSocket Own(FileStream held, string? path, uint user, Func<Socket, uint?> peer)
    {
        if (path is null)
        {
            return new LaunchSocket(held, null, null, user, peer);
        }

        // Die Sperre ist frei, also hört hinter einem Socket, der noch daliegt, niemand mehr (die App endete, ohne aufzuräumen). Weg
        // kommt nur ein Socket des Benutzers; liegt dort etwas anderes, scheitert gleich das Binden.
        if (PosixFolders.SocketOwner(path) == user)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            // Gehört wird erst mit dem Fenster (Listen): Bis dahin nimmt der Kernel keine Verbindung an, und ein zweiter Start wartet,
            // statt in einer Warteschlange zu hängen, aus der die App ihn erst holt, wenn er schon „läuft schon“ gesagt hat.
            listener.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return new LaunchSocket(held, listener, path, user, peer);
        }
        catch (Exception e) when (e is SocketException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // ArgumentException: Der Pfad ist zu lang für einen Socket. Die Sperre bleibt: lieber kein Socket als eine zweite App.
            listener.Dispose();
            return new LaunchSocket(held, null, path, user, peer);
        }
    }

    // Verbindet, und versucht es bis zu `patience` lang wieder (fehlt der Socket noch, oder hört dort noch niemand); `null`: nicht.
    private static Socket? Connect(string path, TimeSpan patience)
    {
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                using var connecting = new CancellationTokenSource(Connecting);
                socket.ConnectAsync(new UnixDomainSocketEndPoint(path), connecting.Token).AsTask().GetAwaiter().GetResult();
                return socket;
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or ArgumentException)
            {
                socket.Dispose();
                if (Stopwatch.GetElapsedTime(since) >= patience)
                {
                    return null;
                }
            }

            Thread.Sleep(Again);
        }
    }

    // Wie eine Übergabe ausging.
    private enum Delivery
    {
        Taken,

        // Keine Verbindung: Dort hört (noch) niemand – ein neuer Versuch schadet nicht.
        Unreached,

        // Verbunden, aber nicht angenommen (oder auf der anderen Seite ein anderer Benutzer): Ein neuer Versuch könnte doppelt ankommen.
        Unanswered,
    }

    private static Delivery HandOver(string path, IReadOnlyList<string> arguments, string? startupToken, uint user, Func<Socket, uint?> peer, TimeSpan patience)
    {
        if (LaunchHandOver.Encode(arguments, startupToken) is not { } message)
        {
            return Delivery.Unanswered;
        }

        if (Connect(path, patience) is not { } socket)
        {
            return Delivery.Unreached;
        }

        using (socket)
        {
            try
            {
                // Nur einer App desselben Benutzers – ein fremder Prozess, der den Socket anlegen konnte, erführe sonst das Ziel.
                if (peer(socket) != user)
                {
                    return Delivery.Unanswered;
                }

                socket.SendTimeout = (int)Reading.TotalMilliseconds;
                socket.Send(message);
                socket.ReceiveTimeout = (int)Reply.TotalMilliseconds;
                var answer = new byte[1];
                return socket.Receive(answer) == 1 && answer[0] == LaunchHandOver.Taken ? Delivery.Taken : Delivery.Unanswered;
            }
            catch (Exception e) when (e is SocketException or IOException)
            {
                return Delivery.Unanswered;
            }
        }
    }

    /// <summary>Der Benutzer auf der anderen Seite der Verbindung (<c>SO_PEERCRED</c>); <c>null</c>, wenn er sich nicht feststellen lässt.</summary>
    internal static uint? PeerUser(Socket socket) => UnixSockets.PeerUser(socket);

    /// <summary>
    /// Nimmt Starts entgegen, bis <see cref="Stop"/> fällt. <paramref name="received"/> läuft über <paramref name="post"/> im Thread
    /// der Oberfläche, mit dem Ziel oder mit <c>null</c> für einen Start ohne Argumente (dann soll sich die App nur zeigen); einer,
    /// dessen Argumente nichts verlangen, kommt dort gar nicht an. Bis hierher wartet ein Start, der schon verbunden ist.
    /// </summary>
    /// <param name="started">Das Zeichen des Desktops, das ein Start mitbrachte – auch, wenn seine Argumente nichts verlangen.</param>
    internal void Listen(Action<LaunchRequest?> received, Action<Action> post, Action<string>? started = null)
    {
        if (_listener is not { } listener)
        {
            return;
        }

        try
        {
            listener.Listen(8);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // Dann sagt ein zweiter Start, dass sie schon läuft – nie eine zweite.
            return;
        }

        var stop = _stop.Token;
        _ = Task.Run(
            async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    Socket caller;
                    try
                    {
                        caller = await listener.AcceptAsync(stop);
                    }
                    catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
                    {
                        return;
                    }

                    using (caller)
                    {
                        try
                        {
                            await TakeAsync(caller, received, post, started, stop);
                        }
                        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or TimeoutException)
                        {
                            // Ein Start, der nichts Lesbares schickte, oder eine Oberfläche, die nicht antwortete – ohne Antwort sagt der
                            // Start das selbst. Der nächste darf.
                        }
                    }
                }
            },
            CancellationToken.None);
    }

    private async Task TakeAsync(Socket caller, Action<LaunchRequest?> received, Action<Action> post, Action<string>? started, CancellationToken stop)
    {
        // Nur derselbe Benutzer – root nicht still, obwohl ihn die Rechte am Socket nicht aufhalten.
        if (_peer(caller) != _user)
        {
            return;
        }

        await using var stream = new NetworkStream(caller, ownsSocket: false);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(stop);
        reading.CancelAfter(Reading);
        var head = new byte[4];
        await stream.ReadExactlyAsync(head, reading.Token);
        if (LaunchHandOver.Length(head) is not { } length)
        {
            return;
        }

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, reading.Token);
        var act = LaunchHandOver.Read(payload, out var request, out var token);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        post(() =>
        {
            try
            {
                if (act)
                {
                    received(request);
                }

                if (token is not null)
                {
                    started?.Invoke(token);
                }
            }
            finally
            {
                taken.TrySetResult();
            }
        });

        await taken.Task.WaitAsync(Taking, stop);
        await stream.WriteAsync(TakenReply, stop);
    }

    /// <summary>
    /// Nimmt keine Starts mehr an: Die App beendet sich. Die Sperre bleibt bis zum Ende des Prozesses – ein Start in dieser Zeit
    /// wartet, bis er weg ist, und übernimmt dann, statt an eine App zu gehen, die nichts mehr zeigt.
    /// </summary>
    internal void Stop()
    {
        _stop.Cancel();
        _listener?.Dispose();
    }

    /// <summary>Gibt auch die Sperre frei (die Tests; die App lässt sie mit dem Prozess enden).</summary>
    public void Dispose()
    {
        Stop();
        _lock.Dispose();
    }
}
