using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NexusSSH.Core.Services;

/// <summary>
/// Welcher Eintrag des Dateisystems ein Pfad ist – nicht, wie er heißt: Gerät und Inode unter Linux (<c>statx</c>), Datenträger und
/// die 128-Bit-Kennung unter Windows (die 64-Bit-Nummer, wo es sie nicht gibt). Zwei Wege zum selben Ordner (ein Verweis, ein Bind-Mount, eine Junction) sind so derselbe Eintrag; ein
/// Vergleich der Pfade sähe zwei.
/// </summary>
public static partial class FileIdentity
{
    /// <summary>Der Eintrag am Pfad; <c>null</c>, wenn es ihn nicht gibt oder es sich nicht feststellen lässt.</summary>
    /// <param name="follow">Ob ein Verweis als das zählt, worauf er zeigt – sonst ist er ein eigener Eintrag.</param>
    public static (ulong Volume, UInt128 Node)? Of(string path, bool follow)
    {
        try
        {
            return OperatingSystem.IsWindows() ? OfWindows(path, follow) : OfUnix(path, follow);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Ob beide Pfade derselbe Eintrag sind (Verweise nicht verfolgt); <c>false</c>, wenn einer fehlt.</summary>
    public static bool Same(string first, string second) => Of(first, follow: false) is { } one && Of(second, follow: false) == one;

    /// <summary>
    /// Ob <paramref name="folder"/> der Ordner <paramref name="ancestor"/> ist oder darin liegt – über jeden Weg dorthin: Jeder Ordner
    /// darüber wird als Eintrag verglichen, Verweise verfolgt.
    /// </summary>
    public static bool IsWithin(string folder, string ancestor)
    {
        // Lässt sich der Eintrag nicht feststellen (statx verweigert), bleibt der Vergleich der Namen – lieber das als gar keiner.
        var (inner, outer) = (Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(ancestor)));
        if (inner == outer || inner.StartsWith(outer + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return true;
        }

        if (Of(ancestor, follow: true) is not { } wanted)
        {
            return false;
        }

        for (var current = inner; current is not null; current = Path.GetDirectoryName(current))
        {
            if (Of(current, follow: true) == wanted)
            {
                return true;
            }
        }

        return false;
    }

    // --- Linux ---

    private const int WorkingDirectory = -100;
    private const int NoFollow = 0x100;
    private const uint InodeMask = 0x100;
    private const int StatSize = 256;
    private const int InodeOffset = 32;
    private const int DeviceMajorOffset = 136;
    private const int DeviceMinorOffset = 140;

    private static unsafe (ulong, UInt128)? OfUnix(string path, bool follow)
    {
        var result = stackalloc byte[StatSize];
        if (StatX(WorkingDirectory, path, follow ? 0 : NoFollow, InodeMask, result) != 0 || (*(uint*)result & InodeMask) == 0)
        {
            return null;
        }

        return (((ulong)*(uint*)(result + DeviceMajorOffset) << 32) | *(uint*)(result + DeviceMinorOffset), *(ulong*)(result + InodeOffset));
    }

    [LibraryImport("libc.so.6", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int StatX(int directory, string path, int flags, uint mask, byte* result);

    // --- Windows ---

    private const uint ShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;

    private const int FileIdInfo = 18;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static (ulong, UInt128)? OfWindows(string path, bool follow)
    {
        using var handle = Open(path, follow);
        return handle.IsInvalid ? null : ById(handle) ?? ByIndex(handle);
    }

    /// <summary>Ein Handle nur zum Nachsehen (ohne Rechte am Inhalt), auch für Ordner; ungültig, wenn es den Pfad nicht gibt.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static SafeFileHandle Open(string path, bool follow)
        => CreateFile(path, 0, ShareAll, 0, OpenExisting, BackupSemantics | (follow ? 0 : OpenReparsePoint), 0);

    /// <summary>
    /// Die 128-Bit-Kennung (<c>FileIdInfo</c>): ReFS vergibt Nummern, die nicht in 64 Bit passen – gekürzt wären zwei Dateien eine.
    /// Vom Datenträger zählen die unteren 32 Bit, wie bei <see cref="ByIndex"/>: Fällt ein Pfad auf den Rückfall, bleibt er so derselbe
    /// Eintrag (auf NTFS ist die breite Kennung die schmale Nummer, nur breiter).
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static unsafe (ulong, UInt128)? ById(SafeFileHandle handle)
    {
        FileIdInformation information;
        if (!GetFileInformationByHandleEx(handle, FileIdInfo, &information, (uint)sizeof(FileIdInformation)))
        {
            return null;
        }

        return Node(new ReadOnlySpan<byte>(information.FileId, 16)) is { } node ? ((uint)information.VolumeSerialNumber, node) : null;
    }

    /// <summary>Die 64-Bit-Nummer, wo es die breite Kennung nicht gibt.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static (ulong, UInt128)? ByIndex(SafeFileHandle handle)
        => GetFileInformationByHandle(handle, out var information) && Index(information.FileIndexHigh, information.FileIndexLow) is { } node
            ? (information.VolumeSerialNumber, node)
            : null;

    /// <summary>Die Kennung aus 16 Bytes (Little Endian); <c>null</c>, wenn sie keine ist.</summary>
    internal static UInt128? Node(ReadOnlySpan<byte> id)
    {
        var node = new UInt128(BitConverter.ToUInt64(id[8..]), BitConverter.ToUInt64(id));
        return node == UInt128.Zero || node == UInt128.MaxValue ? null : node;
    }

    /// <summary>Die Nummer aus ihren beiden Hälften; <c>null</c>, wenn sie keine ist (0 nennen Freigaben ohne Nummer, ~0 ist ungültig).</summary>
    internal static UInt128? Index(uint high, uint low)
    {
        var index = ((ulong)high << 32) | low;
        return index is 0 or ulong.MaxValue ? null : index;
    }

    private unsafe struct FileIdInformation
    {
        public ulong VolumeSerialNumber;
        public fixed byte FileId[16];
    }

    // FILETIME besteht aus zwei DWORD: Ohne Pack = 4 rückte long die Felder dahinter um vier Bytes.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, void* information, uint size);
}
