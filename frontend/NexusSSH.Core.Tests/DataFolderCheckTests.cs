using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Tests;

[Collection(LanguageCollection.Name)]
public class DataFolderCheckTests
{
    public DataFolderCheckTests() => L.Init(AppLanguage.English);

    private const string Me = "S-1-5-21-1-2-3-1001";
    private const int FullControl = 0x1F01FF;
    private const int Modify = 0x1301BF;
    private const int ReadAndExecute = 0x1200A9;

    [Fact]
    public void A_folder_only_the_user_and_the_machine_can_write_has_no_others()
        => Assert.Empty(DataFolderCheck.OthersWhoCanWrite(
            [
                new("S-1-5-18", @"NT-AUTORITÄT\SYSTEM", FullControl),
                new("S-1-5-32-544", @"VORDEFINIERT\Administratoren", FullControl),
                new(Me, @"PC\me", FullControl),
                new("S-1-3-0", "ERSTELLER-BESITZER", unchecked((int)0x10000000)),
                new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", @"NT SERVICE\TrustedInstaller", FullControl),
                new("S-1-5-32-545", @"VORDEFINIERT\Benutzer", ReadAndExecute),
            ],
            Me));

    [Fact]
    public void Everyone_who_may_write_besides_them_is_named_once()
        => Assert.Equal(
            [@"VORDEFINIERT\Benutzer", "Jeder", "S-1-5-21-9-9-9-1002"],
            DataFolderCheck.OthersWhoCanWrite(
                [
                    new(Me, @"PC\me", FullControl),
                    new("S-1-5-32-545", @"VORDEFINIERT\Benutzer", Modify),
                    new("S-1-5-32-545", @"VORDEFINIERT\Benutzer", 0x4),
                    new("S-1-1-0", "Jeder", 0x40000000),
                    new("S-1-5-21-9-9-9-1002", string.Empty, 0x2),
                    new("S-1-5-11", "Authentifizierte Benutzer", ReadAndExecute),
                ],
                Me));

    [Fact]
    public void A_name_from_the_directory_is_shown_without_control_characters()
        => Assert.DoesNotContain('‮', Assert.Single(DataFolderCheck.OthersWhoCanWrite([new("S-1-1-0", "Je‮der", 0x2)], Me)));

    // Linux: Besitzer und Rechte
    private const uint Uid = 1000;
    private const string Folder = "/home/ann/.local/share/NexusSSH";
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Readable = Private | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private static string Others(params string[] names) => L.Get("LogDataFolderShared", Folder, string.Join(", ", names));

    [Theory]
    [InlineData(Private)]
    [InlineData(Readable)]
    [InlineData(Readable | UnixFileMode.StickyBit | UnixFileMode.SetGroup)]
    [InlineData(UnixFileMode.None)]
    public void A_folder_the_user_owns_and_nobody_else_writes_gives_no_warning(UnixFileMode mode)
    {
        Assert.Empty(DataFolderCheck.OthersWhoCanWrite(new FolderOwnership(Uid, mode), Uid));
        Assert.Null(DataFolderCheck.Warning(Folder, Uid, _ => new FolderOwnership(Uid, mode)));
    }

    [Theory]
    [InlineData(UnixFileMode.GroupWrite, new[] { "the group of the folder" })]
    [InlineData(UnixFileMode.OtherWrite, new[] { "every user of this computer" })]
    [InlineData(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite, new[] { "the group of the folder", "every user of this computer" })]
    // Das „klebrige“ Bit (wie an /tmp) hält niemanden davon ab, dort etwas anzulegen.
    [InlineData(UnixFileMode.OtherWrite | UnixFileMode.StickyBit, new[] { "every user of this computer" })]
    public void Whoever_else_may_write_is_named(UnixFileMode more, string[] others)
        => Assert.Equal(Others(others), DataFolderCheck.Warning(Folder, Uid, _ => new FolderOwnership(Uid, Readable | more)));

    [Fact]
    public void Another_owner_is_named_even_when_nobody_may_write()
    {
        Assert.Equal(Others("another owner (UID 33)"), DataFolderCheck.Warning(Folder, Uid, _ => new FolderOwnership(33, UnixFileMode.None)));
        Assert.Equal(Others("another owner (UID 0)"), DataFolderCheck.Warning(Folder, Uid, _ => new FolderOwnership(0, Private)));
        Assert.Equal(Others("another owner (UID 1000)"), DataFolderCheck.Warning(Folder, 0, _ => new FolderOwnership(Uid, Private)));
        Assert.Equal(
            Others("another owner (UID 33)", "the group of the folder"),
            DataFolderCheck.Warning(Folder, Uid, _ => new FolderOwnership(33, Private | UnixFileMode.GroupWrite)));
    }

    [Fact]
    public void What_cannot_be_determined_is_said_and_never_taken_for_safe()
    {
        var unknown = L.Get("LogDataFolderUnknown", Folder);
        Assert.StartsWith("Who may write to the data folder " + Folder + " could not be determined.", unknown, StringComparison.Ordinal);

        Assert.Equal(unknown, DataFolderCheck.Warning(Folder, Uid, _ => null));
        Assert.Equal(unknown, DataFolderCheck.Warning(Folder, Uid, _ => throw new IOException("gone")));
        Assert.Equal(unknown, DataFolderCheck.Warning(Folder, Uid, _ => throw new EntryPointNotFoundException("stat")));
    }

    [Fact]
    public void The_folder_that_is_asked_about_is_the_one_that_is_named()
    {
        string? asked = null;
        Assert.Contains("/a?b", DataFolderCheck.Warning("/a?b", Uid, folder =>
        {
            asked = folder;
            return null;
        }));
        Assert.Equal("/a?b", asked);
    }
}
