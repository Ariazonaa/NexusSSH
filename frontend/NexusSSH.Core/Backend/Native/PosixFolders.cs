using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Backend.Native;

/// <summary>
/// Dateityp, Besitzer und Rechte unter Linux. Das Ergebnis von <c>statx</c> sieht, anders als das von <c>stat</c>, auf jedem Prozessor
/// gleich aus.
/// </summary>
public static unsafe partial class PosixFolders
{
    private const string Library = "libc.so.6";

    private const int WorkingDirectory = -100;
    private const int NoFollow = 0x100;
    private const int EmptyPath = 0x1000;
    private const int ReadOnly = 0;
    private const int ReadWrite = 2;
    private const int Create = 0x40;
    private const int NonBlocking = 0x800;
    private const int CloseOnExec = 0x80000;
    private const int SharedLock = 1;
    private const int ExclusiveLock = 2;
    private const int NonBlockingLock = 4;
    private const int WouldBlock = 11;
    private const int CrossDevice = 18;
    private const int InvalidArgument = 22;
    private const int NotATypewriter = 25;
    private const int NotImplemented = 38;
    private const int Loop = 40;
    private const int OperationNotSupported = 95;
    private const uint PrivateFileMode = 0x180;
    private const nuint FiClone = 0x40049409;
    private const uint TypeModeAndOwner = 0x1 | 0x2 | 0x8;
    private const uint TypeModeOwnerAndInode = TypeModeAndOwner | 0x100;

    internal const int WouldBlockHResult = unchecked((int)0x80070021);

    // O_NOFOLLOW hängt unter Linux vom Prozessor ab (x86/x64: 0400000, ARM/ARM64: 0100000).
    private static int NoFollowOpen => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 or Architecture.X86 => 0x20000,
        Architecture.Arm64 or Architecture.Arm => 0x10000,
        _ => 0,
    };

    private static readonly bool DisableFileLocking = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING") switch
    {
        "1" => true,
        "0" => false,
        var value when bool.TryParse(value, out var off) => off,
        _ => AppContext.TryGetSwitch("System.IO.DisableFileLocking", out var off) && off,
    };

    // Aufbau von `struct statx` (linux/stat.h): die Maske am Anfang, uid, mode, ino und dev weiter hinten.
    private const int Size = 256;
    private const int OwnerOffset = 20;
    private const int ModeOffset = 28;
    private const int InodeOffset = 32;
    private const int DevMajorOffset = 136;
    private const int DevMinorOffset = 140;
    private const int TypeMask = 0xF000;
    private const int DirectoryType = 0x4000;
    private const int RegularType = 0x8000;
    private const int SocketType = 0xC000;
    private const uint TypeOnly = 0x1;

    /// <summary>
    /// Was über den Ordner zu erfahren ist; <c>null</c>, wenn es ihn nicht gibt, er keiner ist oder sich nichts
    /// feststellen lässt.
    /// </summary>
    /// <param name="follow">Ob ein Verweis als der Ordner zählt, auf den er zeigt – sonst ist er keiner.</param>
    public static FolderOwnership? Read(string path, bool follow)
        => Stat(path, follow) is ({ } owner, var mode) && (mode & TypeMask) == DirectoryType ? new FolderOwnership(owner, (UnixFileMode)(mode & 0xFFF)) : null;

    /// <summary>
    /// Wem der Unix-Socket an diesem Pfad gehört (einem Verweis wird nicht gefolgt); <c>null</c>, wenn dort keiner liegt oder
    /// sich nichts feststellen lässt.
    /// </summary>
    public static uint? SocketOwner(string path)
        => Stat(path, follow: false) is ({ } owner, var mode) && (mode & TypeMask) == SocketType ? owner : null;

    private static (uint? Owner, int Mode) Stat(string path, bool follow)
    {
        var result = stackalloc byte[Size];
        try
        {
            if (StatX(WorkingDirectory, path, follow ? 0 : NoFollow, TypeModeAndOwner, result) != 0
                || (*(uint*)result & TypeModeAndOwner) != TypeModeAndOwner)
            {
                return (null, 0);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return (null, 0);
        }

        return (*(uint*)(result + OwnerOffset), *(ushort*)(result + ModeOffset));
    }

    /// <summary>
    /// Ob am Ende des Pfads (Verweise verfolgt) eine gewöhnliche Datei liegt – keine FIFO, kein Gerät, kein Ordner. <c>null</c>, wenn es
    /// sich nicht feststellen lässt.
    /// </summary>
    public static bool? IsRegularFile(string path) => IsRegularFile(WorkingDirectory, path, 0);

    // Wie fstat: Mit AT_EMPTY_PATH prüft statx den geöffneten Deskriptor mit prozessorunabhängigem Ergebnis.
    internal static bool? IsRegularFile(SafeFileHandle file) => IsRegularFile(file.DangerousGetHandle().ToInt32(), string.Empty, EmptyPath);

    // O_NONBLOCK lässt open bei einer FIFO ohne Schreiber sofort zurückkehren.
    internal static SafeFileHandle OpenReadNonBlocking(string path)
    {
        var descriptor = Open(path, ReadOnly | NonBlocking | CloseOnExec);
        if (descriptor < 0)
        {
            throw new IOException(Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError()));
        }

        return new SafeFileHandle((nint)descriptor, ownsHandle: true);
    }

    // Wie FileStream mit FileShare.ReadWrite: eine gemeinsame Sperre, die nur bei einer konkurrierenden Sperre scheitert.
    internal static void LockForRead(SafeFileHandle file)
    {
        if (!DisableFileLocking && Flock(file.DangerousGetHandle().ToInt32(), SharedLock | NonBlockingLock) != 0
            && Marshal.GetLastPInvokeError() == WouldBlock)
        {
            throw new IOException(Marshal.GetPInvokeErrorMessage(WouldBlock));
        }
    }

    /// <summary>
    /// Öffnet oder erzeugt eine Sperrdatei mit <c>O_NOFOLLOW</c> und <c>lstat</c>/<c>fstat</c>-Vergleich, zieht ihre Rechte auf
    /// 0600 und sperrt sie exklusiv ohne zu warten (<c>flock</c>). Verweise und fremde Dateien werden abgewiesen.
    /// </summary>
    internal static SafeFileHandle OpenLockFile(string path)
    {
        if (User() is not { } own)
        {
            throw new UnauthorizedAccessException("Current user could not be determined.");
        }

        // Vor dem Öffnen prüfen: Ein Verweis oder eine fremde Datei wird gar nicht erst angefasst.
        if (StatIdentity(WorkingDirectory, path, NoFollow) is { } before)
        {
            if ((before.Mode & TypeMask) != RegularType || before.Owner != own)
            {
                throw new UnauthorizedAccessException("Lock file is not a regular file owned by the current user.");
            }
        }

        var descriptor = OpenCreate(path, ReadWrite | Create | NoFollowOpen | CloseOnExec, PrivateFileMode);
        if (descriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            var message = Marshal.GetPInvokeErrorMessage(error);
            throw error == Loop ? new UnauthorizedAccessException(message) : new IOException(message);
        }

        var handle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
        try
        {
            var opened = StatIdentity(descriptor, string.Empty, EmptyPath);
            var after = StatIdentity(WorkingDirectory, path, NoFollow);
            if (opened is not { } fd
                || after is not { } entry
                || (fd.Mode & TypeMask) != RegularType
                || (entry.Mode & TypeMask) != RegularType
                || fd.Owner != own
                || entry.Owner != own
                || fd.Inode != entry.Inode
                || fd.DevMajor != entry.DevMajor
                || fd.DevMinor != entry.DevMinor)
            {
                throw new UnauthorizedAccessException("Lock file changed while opening.");
            }

            if ((fd.Mode & 0xFFF) != PrivateFileMode && FChmod(descriptor, PrivateFileMode) != 0)
            {
                throw new IOException(Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError()));
            }

            if (!DisableFileLocking && Flock(descriptor, ExclusiveLock | NonBlockingLock) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                var message = Marshal.GetPInvokeErrorMessage(error);
                throw error == WouldBlock ? new IOException(message, WouldBlockHResult) : new IOException(message);
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Zieht die Rechte einer eigenen Datei oder eines eigenen Ordners ohne Verweisverfolgung von <paramref name="expectedOld"/>
    /// auf <paramref name="replacement"/> (über den geöffneten Deskriptor, <c>O_NOFOLLOW</c> und <c>fchmod</c>). Verweise,
    /// fremde Einträge und abweichende Rechte bleiben unberührt.
    /// </summary>
    internal static bool TightenOwnEntry(string path, bool directory, uint expectedOld, uint replacement)
    {
        if (User() is not { } own)
        {
            return false;
        }

        var wantedType = directory ? DirectoryType : RegularType;
        var before = StatIdentity(WorkingDirectory, path, NoFollow);
        if (before is not { } entry
            || (entry.Mode & TypeMask) != wantedType
            || entry.Owner != own
            || (entry.Mode & 0xFFF) != expectedOld)
        {
            return false;
        }

        var descriptor = Open(path, ReadOnly | NonBlocking | NoFollowOpen | CloseOnExec);
        if (descriptor < 0)
        {
            return false;
        }

        using var handle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
        var opened = StatIdentity(descriptor, string.Empty, EmptyPath);
        if (opened is not { } fd
            || (fd.Mode & TypeMask) != wantedType
            || fd.Owner != own
            || (fd.Mode & 0xFFF) != expectedOld
            || fd.Inode != entry.Inode
            || fd.DevMajor != entry.DevMajor
            || fd.DevMinor != entry.DevMinor)
        {
            return false;
        }

        return FChmod(descriptor, replacement) == 0;
    }

    /// <summary>
    /// Versucht unter Linux eine Copy-on-Write-Kopie (<c>FICLONE</c>) von <paramref name="source"/> nach
    /// <paramref name="target"/>. Scheitert sie daran, dass Reflinks dort nicht gehen (<c>EOPNOTSUPP</c>, <c>EXDEV</c>,
    /// <c>EINVAL</c>), gibt sie <c>false</c> zurück, und der Aufrufer kopiert in Stücken; echte I/O-Fehler wirft sie.
    /// </summary>
    internal static bool TryCloneFile(SafeFileHandle source, SafeFileHandle target)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        var sourceHeld = false;
        var targetHeld = false;
        try
        {
            source.DangerousAddRef(ref sourceHeld);
            target.DangerousAddRef(ref targetHeld);
            if (Ioctl(target.DangerousGetHandle().ToInt32(), FiClone, source.DangerousGetHandle().ToInt32()) == 0)
            {
                return true;
            }

            var error = Marshal.GetLastPInvokeError();
            if (IsCloneUnsupported(error))
            {
                return false;
            }

            throw new IOException(Marshal.GetPInvokeErrorMessage(error));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
        finally
        {
            if (targetHeld)
            {
                target.DangerousRelease();
            }

            if (sourceHeld)
            {
                source.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// Ob ein Fehlercode von <c>FICLONE</c> heißt, dass das Dateisystem oder die Kombination keine Reflinks kann –
    /// dann greift der Rückfall auf das Kopieren in Stücken. Echte Fehler (Platte voll, Lesefehler) bleiben Fehler.
    /// </summary>
    internal static bool IsCloneUnsupported(int error)
        => error is OperationNotSupported or CrossDevice or InvalidArgument or NotATypewriter or NotImplemented;

    private static (uint Owner, int Mode, ulong Inode, uint DevMajor, uint DevMinor)? StatIdentity(int directory, string path, int flags)
    {
        var result = stackalloc byte[Size];
        try
        {
            if (StatX(directory, path, flags, TypeModeOwnerAndInode, result) != 0
                || (*(uint*)result & TypeModeOwnerAndInode) != TypeModeOwnerAndInode)
            {
                return null;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }

        return (
            *(uint*)(result + OwnerOffset),
            *(ushort*)(result + ModeOffset),
            *(ulong*)(result + InodeOffset),
            *(uint*)(result + DevMajorOffset),
            *(uint*)(result + DevMinorOffset));
    }

    private static bool? IsRegularFile(int directory, string path, int flags)
    {
        var result = stackalloc byte[Size];
        try
        {
            if (StatX(directory, path, flags, TypeOnly, result) != 0 || (*(uint*)result & TypeOnly) == 0)
            {
                return null;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }

        return (*(ushort*)(result + ModeOffset) & TypeMask) == RegularType;
    }

    /// <summary>Der Benutzer, als der die App läuft; <c>null</c>, wenn er sich nicht feststellen lässt.</summary>
    public static uint? User()
    {
        try
        {
            return GetEUid();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatX(int directory, string path, int flags, uint mask, byte* result);

    [LibraryImport(Library, EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);

    [LibraryImport(Library, EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenCreate(string path, int flags, uint mode);

    [LibraryImport(Library, EntryPoint = "fchmod", SetLastError = true)]
    private static partial int FChmod(int descriptor, uint mode);

    [LibraryImport(Library, EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(int descriptor, int operation);

    [LibraryImport(Library, EntryPoint = "ioctl", SetLastError = true)]
    private static partial int Ioctl(int descriptor, nuint request, int argument);

    [LibraryImport(Library, EntryPoint = "geteuid")]
    private static partial uint GetEUid();
}
