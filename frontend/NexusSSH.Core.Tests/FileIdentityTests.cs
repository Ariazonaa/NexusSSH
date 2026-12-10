using System.Runtime.Versioning;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Welcher Eintrag ein Pfad ist. Unter Windows die 128-Bit-Kennung (ReFS kennt Dateien, deren Nummer nicht in 64 Bit passt), mit der
/// 64-Bit-Nummer als Rückfall; eine Kennung aus lauter 0 oder lauter 1 nennt kein Dateisystem für eine echte Datei (Freigaben ohne
/// Nummer melden 0).
/// </summary>
public sealed class FileIdentityTests : IDisposable
{
    private const string OnlyWindows = "Die Kennung über ein Handle gibt es nur unter Windows.";

    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void A_128_bit_id_counts_unless_it_is_all_zeros_or_all_ones()
    {
        var id = new byte[16];
        Assert.Null(FileIdentity.Node(id));
        Assert.Null(FileIdentity.Node(Enumerable.Repeat((byte)0xFF, 16).ToArray()));

        id[0] = 0x2A;
        id[15] = 0x01;
        Assert.Equal(((UInt128)1 << 120) | 0x2A, FileIdentity.Node(id));
    }

    [Fact]
    public void A_64_bit_index_counts_unless_it_is_zero_or_all_ones()
    {
        Assert.Null(FileIdentity.Index(0, 0));
        Assert.Null(FileIdentity.Index(uint.MaxValue, uint.MaxValue));
        Assert.Equal(((UInt128)7 << 32) | 9, FileIdentity.Index(7, 9));
    }

    [Fact]
    public void Two_files_are_two_entries_and_one_file_is_one()
    {
        var (one, other) = (_temp.File("one.txt", "1"), _temp.File("other.txt", "2"));

        Assert.NotNull(FileIdentity.Of(one, follow: false));
        Assert.Equal(FileIdentity.Of(one, follow: false), FileIdentity.Of(Path.Combine(_temp.Path, ".", "one.txt"), follow: true));
        Assert.NotEqual(FileIdentity.Of(one, follow: false), FileIdentity.Of(other, follow: false));
        Assert.Null(FileIdentity.Of(Path.Combine(_temp.Path, "missing"), follow: false));
    }

    // Auf NTFS ist die 128-Bit-Kennung die 64-Bit-Nummer, nur breiter: Fiele ein Pfad auf den Rückfall, wäre er trotzdem derselbe Eintrag.
    [Fact]
    [SupportedOSPlatform("windows")]
    public void On_ntfs_the_wide_id_is_the_index_made_wider()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);
        Assert.SkipUnless(new DriveInfo(Path.GetPathRoot(_temp.Path)!).DriveFormat == "NTFS", "Der Temp-Ordner liegt nicht auf NTFS.");
        var file = _temp.File("wide.txt", "x");

        using var handle = FileIdentity.Open(file, follow: false);
        var wide = FileIdentity.ById(handle);

        Assert.NotNull(wide);
        Assert.Equal(FileIdentity.ByIndex(handle), wide);
        Assert.Equal(wide, FileIdentity.Of(file, follow: false));
    }
}
