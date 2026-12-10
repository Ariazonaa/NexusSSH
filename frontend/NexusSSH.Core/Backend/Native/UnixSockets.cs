using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Backend.Native;

/// <summary>
/// Was die Unix-Sockets der App gemeinsam haben – der für weitere Starts (<c>LaunchSocket</c>) und der für KI-Programme
/// (<see cref="Mcp.McpSocket"/>): wo sie liegen, wer auf der anderen Seite ist und welcher Ordner gemeint ist.
/// </summary>
[SupportedOSPlatform("linux")]
public static partial class UnixSockets
{
    private const string Library = "libc.so.6";

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Rights = Private | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    // SOL_SOCKET und SO_PEERCRED (asm-generic, gleich auf x64 und arm64); dahinter `struct ucred` aus pid, uid und gid.
    private const int SocketLevel = 1;
    private const int PeerCredentials = 17;

    /// <summary>
    /// Wo ein Socket liegt: <paramref name="runtime"/> (<c>$XDG_RUNTIME_DIR</c>), wenn der ein absoluter Pfad ist und nur dem Benutzer
    /// gehört; sonst <c>nexusssh-&lt;uid&gt;</c> im Temp-Ordner, angelegt mit 0700, und nur, wenn er danach dem Benutzer allein gehört und
    /// kein Verweis ist – nie offen in <c>/tmp</c>. <c>null</c>: nirgends.
    /// </summary>
    public static string? Folder(string? runtime, string temp, uint user, Func<string, FolderOwnership?>? read = null)
    {
        read ??= path => PosixFolders.Read(path, follow: false);
        if (runtime is { Length: > 0 } && Path.IsPathFullyQualified(runtime) && IsPrivate(read(runtime), user))
        {
            return runtime;
        }

        var own = Path.Combine(temp, "nexusssh-" + user.ToString(CultureInfo.InvariantCulture));
        try
        {
            // Gibt es ihn schon (auch als Verweis), bleibt er, wie er ist; geprüft wird gleich.
            Directory.CreateDirectory(own, Private);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return IsPrivate(read(own), user) ? own : null;
    }

    private static bool IsPrivate(FolderOwnership? found, uint user) => found is { } folder && folder.OwnerUid == user && (folder.Mode & Rights) == Private;

    /// <summary>Der Benutzer auf der anderen Seite der Verbindung (<c>SO_PEERCRED</c>); <c>null</c>, wenn er sich nicht feststellen lässt.</summary>
    public static uint? PeerUser(Socket socket)
    {
        Span<byte> credentials = stackalloc byte[12];
        try
        {
            return socket.GetRawSocketOption(SocketLevel, PeerCredentials, credentials) == credentials.Length
                ? MemoryMarshal.Read<uint>(credentials[4..])
                : null;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>Der Ordner ohne Verweise und ohne Strich am Ende: Über einen Verweis ist es derselbe Ordner und derselbe Socket.</summary>
    public static string Resolved(string folder)
    {
        try
        {
            var found = RealPath(folder, 0);
            if (found == 0)
            {
                return folder;
            }

            try
            {
                return Marshal.PtrToStringUTF8(found) ?? folder;
            }
            finally
            {
                Free(found);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return folder;
        }
    }

    [LibraryImport(Library, EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint RealPath(string path, nint resolved);

    [LibraryImport(Library, EntryPoint = "free")]
    private static partial void Free(nint pointer);
}
