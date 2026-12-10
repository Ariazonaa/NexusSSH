using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Wohin geholt wird, kommt nur der Benutzer – geprüft an echten Ordnern unter Linux. Die <c>umask</c> gilt für den
/// ganzen Prozess, deshalb läuft das in der Collection, neben der nichts anderes läuft. Unter Windows gibt es diese
/// Rechte nicht; dort schützt der Temp-Ordner des Benutzers (<see cref="DropFetcherTests"/>).
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class WorkFoldersTests : IDisposable
{
    private const string OnlyUnix = "Rechte, Besitzer und umask eines Ordners gibt es nur unter Unix";

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Open = Private | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private readonly TempFolder _temp = new();
    private readonly string _root;
    private readonly string _process;
    private readonly uint? _umask;

    public WorkFoldersTests()
    {
        L.Init(AppLanguage.English);
        _root = Path.Combine(_temp.Path, "data", "work");
        _process = Path.Combine(_root, "edit-1");
        _umask = OperatingSystem.IsWindows() ? null : SetUmask(0x12);
    }

    public void Dispose()
    {
        if (_umask is { } mask)
        {
            SetUmask(mask);
        }

        _temp.Dispose();
    }

    [DllImport("libc.so.6", EntryPoint = "umask")]
    private static extern uint SetUmask(uint mask);

    private static FolderOwnership? Real(string path) => PosixFolders.Read(path, follow: false);

    private static UnixFileMode Mode(string folder) => new DirectoryInfo(folder).UnixFileMode;

    private (MockTransferQueue Queue, MockRemoteFileSystem Files, RemoteEditor Editor) Editor()
    {
        var queue = new MockTransferQueue();
        var files = new MockRemoteFileSystem("/etc", queue, "web01").File("/etc/shadow", 10, hoursAgo: 1);
        return (queue, files, new RemoteEditor(queue, new FakeEditorHost(), _process));
    }

    // Was an Ordnern entsteht, je Weg des Programms dorthin: der Editor, der Zwischenordner, die Vorschau.
    private string[] Fetch(string way)
    {
        switch (way)
        {
            case "editor":
                var (_, files, editor) = Editor();
                Assert.Equal(EditOutcome.Started, editor.Open(files, "web01", "/etc/shadow", 10));
                return [_root, _process, Assert.Single(files.Downloads).LocalDirectory];

            case "drop":
                return [_root, _process, new DropFetcher(_process).NewFolder()];

            default:
                Directory.CreateDirectory(_process);
                var queue = new MockTransferQueue();
                var folder = Path.Combine(_process, "x");
                _ = RemotePreview.FetchAsync(queue, new MockRemoteFileSystem("/etc", queue, "web01").File("/etc/shadow", 10, hoursAgo: 1), "/etc/shadow", folder);
                return [folder];
        }
    }

    [Theory]
    [InlineData("editor", 0x00)]
    [InlineData("editor", 0x12)] // 022
    [InlineData("drop", 0x00)]
    [InlineData("drop", 0x12)]
    [InlineData("preview", 0x00)]
    [InlineData("preview", 0x12)]
    public void New_folders_are_for_the_user_alone_whatever_the_umask(string way, uint umask)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        SetUmask(umask);
        Assert.All(Fetch(way), folder => Assert.Equal(Private, Mode(folder)));
    }

    [Theory]
    [InlineData("editor")]
    [InlineData("drop")]
    public void Folders_of_an_earlier_start_that_stand_open_are_closed_the_one_above_too(string way)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        Directory.CreateDirectory(_process);
        Assert.Equal((Open, Open), (Mode(_root), Mode(_process)));

        Assert.All(Fetch(way), folder => Assert.Equal(Private, Mode(folder)));

        // Der Datenordner darüber gehört nicht dazu: Den kann der Benutzer so gewollt haben.
        Assert.Equal(Open, Mode(Path.GetDirectoryName(_root)!));
    }

    [Theory]
    [InlineData("work")]
    [InlineData("edit-1")]
    public void A_link_in_place_of_a_folder_is_not_used_and_what_it_leads_to_stays_as_it_is(string name)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var elsewhere = Path.Combine(_temp.Path, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(name == "work" ? Path.GetDirectoryName(_root)! : _root);
        Directory.CreateSymbolicLink(name == "work" ? _root : _process, elsewhere);

        Assert.Throws<WorkFolderException>(() => new DropFetcher(_process).NewFolder());
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.Equal(Open, Mode(elsewhere));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_folder_for_everyone_is_left_alone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        // Wie /tmp: gehört (dem Verwalter) selbst, ist aber zum Teilen da.
        Directory.CreateDirectory(_root);
        var shared = Open | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite | UnixFileMode.StickyBit;
        File.SetUnixFileMode(_root, shared);

        Assert.Throws<WorkFolderException>(() => new DropFetcher(_process).NewFolder());
        Assert.Equal(shared, Mode(_root));
        Assert.False(Directory.Exists(_process));
    }

    [Fact]
    public void A_folder_of_somebody_else_is_neither_used_nor_changed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        Directory.CreateDirectory(_root);
        var foreign = PosixFolders.User()!.Value + 1;

        Assert.Throws<WorkFolderException>(() => WorkFolders.MakePrivate(_root, path => Real(path)! with { OwnerUid = foreign }));
        Assert.Throws<WorkFolderException>(() => WorkFolders.MakePrivate(_root, user: foreign));
        Assert.Equal(Open, Mode(_root));
    }

    [Fact]
    public void A_new_folder_is_never_open_not_even_until_it_is_closed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        SetUmask(0);
        var seen = new List<UnixFileMode>();
        WorkFolders.MakePrivate(_root, path =>
        {
            seen.Add(Mode(path));
            return Real(path);
        });

        Assert.Equal([Private, Private], seen);
    }

    [Fact]
    public void A_folder_that_changes_hands_while_it_is_closed_is_not_used()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var looks = 0;
        Assert.Throws<WorkFolderException>(() => WorkFolders.MakePrivate(_root, path => ++looks == 1 ? Real(path) : Real(path)! with { OwnerUid = uint.MaxValue }));
        Assert.Equal(2, looks);
    }

    [Fact]
    public void What_cannot_be_determined_or_closed_is_not_used()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        var mine = PosixFolders.User()!.Value;
        Assert.Throws<WorkFolderException>(() => WorkFolders.MakePrivate(_root, _ => null));

        // Ein Dateisystem ohne Rechte (FAT): Das Schließen „gelingt“ und ändert nichts.
        Assert.Throws<WorkFolderException>(() => WorkFolders.MakePrivate(_root, _ => new FolderOwnership(mine, Open)));

        // Eine Datei, wo der Ordner hingehört; ein Ort, an dem sich nichts anlegen lässt.
        var file = _temp.File("file");
        Assert.IsAssignableFrom<Exception>(Assert.Throws<WorkFolderException>(() => WorkFolders.MakePrivate(file)).InnerException);
        Assert.Throws<WorkFolderException>(() => WorkFolders.MakePrivate(Path.Combine(file, "x")));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void The_system_names_owner_and_rights_of_a_folder()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        Directory.CreateDirectory(_root);
        File.SetUnixFileMode(_root, Private | UnixFileMode.GroupRead | UnixFileMode.SetGroup);
        var link = Path.Combine(_temp.Path, "link ä");
        Directory.CreateSymbolicLink(link, _root);

        var expected = new FolderOwnership(PosixFolders.User()!.Value, Private | UnixFileMode.GroupRead | UnixFileMode.SetGroup);
        Assert.Equal(expected, PosixFolders.Read(_root, follow: false));
        Assert.Equal(expected, PosixFolders.Read(link, follow: true));
        Assert.Null(PosixFolders.Read(link, follow: false));
        Assert.Null(PosixFolders.Read(_temp.File("file"), follow: true));
        Assert.Null(PosixFolders.Read(Path.Combine(_temp.Path, "gone"), follow: true));

        // Den Verwalter gibt es auf jedem Rechner, und `/` gehört ihm (in einem Behälter womöglich einem anderen).
        Assert.NotNull(PosixFolders.Read("/", follow: false));
        Assert.Equal(0u, PosixFolders.Read("/proc/1", follow: false)!.OwnerUid);
    }

    [Fact]
    public async Task Where_the_folder_stays_open_nothing_is_fetched_and_the_user_is_told()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), OnlyUnix);

        // Eine Datei, wo der gemeinsame Ordner hingehört: Er ist nicht zu bekommen.
        Directory.CreateDirectory(Path.GetDirectoryName(_root)!);
        File.WriteAllText(_root, "x");
        var host = new FakeEditorHost();
        var backend = new MockBackend();
        using var shell = new ShellViewModel(backend, new ImmediateDispatcher(), new AppSettings(), new FakePrompts(), host, _process, Path.Combine(_root, "drag-1"));
        var session = shell.OpenSession(shell.Profiles[0]);
        var other = shell.OpenSession(shell.Profiles[1]);
        session.Start();
        other.Start();
        await session.Files.LoadAsync();
        await other.Files.LoadAsync();
        var file = session.Files.Entries.First(entry => !entry.IsDirectory && entry.IsTransferable);
        var before = backend.Transfers.Items.Count;
        string Told(string folder) => $"The work folder {folder} could not be set up so that only you can enter it – nothing was fetched from the server.";
        int Problems() => shell.Problems.Count(entry => entry.Text.Contains(Told(string.Empty)[^40..], StringComparison.Ordinal));

        shell.EditRemoteFile(session, file, session.Files.PathOf(file));
        Assert.Contains(shell.Problems, entry => entry.Text == Told(_process));
        Assert.Equal(1, Problems());

        Assert.Equal(Told(_root), (await shell.PreviewAsync(session, file with { Size = 10 })).Problem);

        Assert.False(await shell.CompareWithLocalAsync(session.Files.Place, file, _temp.File("local.txt")));
        Assert.Equal(2, Problems());

        Assert.Equal(0, shell.SendToServer(session.Files.Place, [file], other.Files.Place));
        Assert.Contains(shell.Problems, entry => entry.Text == Told(_root));
        Assert.Equal(3, Problems());

        var drop = shell.VirtualFilesForDrop(session, [file])!;
        Assert.Null(await drop.OpenAsync(0));
        Assert.Equal(4, Problems());

        Assert.Null(shell.NewDropLanding());

        Assert.Equal(before, backend.Transfers.Items.Count);
        Assert.Empty(host.Launched);
    }
}
