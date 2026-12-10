using NexusSSH.Core.Localization;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Während eine Frage offen ist („Überschreiben?“) oder auf den Server gewartet wird, darf der Benutzer weiterklicken und der
/// Browser der Shell in einen anderen Ordner folgen: Es geschieht in dem Ordner, um den es ging. Gibt es die Verbindung nicht
/// mehr, geschieht nichts, schon gar nicht mit einer anderen – und das steht da.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class FilesPlaceTests : IDisposable
{
    private const string Here = "/srv/here";
    private const string There = "/srv/there";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-place-" + Guid.NewGuid().ToString("N"));
    private readonly ShellViewModel _shell;
    private readonly SessionViewModel _first;
    private readonly SessionViewModel _second;
    private readonly MockRemoteFileSystem _mine;
    private readonly MockRemoteFileSystem _other;
    private readonly FilesPlace _place;
    private readonly RemoteEntry _file;
    private readonly RemoteEntry _folder;

    public FilesPlaceTests()
    {
        L.Init(AppLanguage.English);
        Directory.CreateDirectory(Path.Combine(_root, "asked"));
        Directory.CreateDirectory(Path.Combine(_root, "elsewhere"));
        File.WriteAllText(Path.Combine(_root, "asked", "notes.txt"), "hello");
        var backend = new MockBackend();
        _shell = new ShellViewModel(backend, new ImmediateDispatcher(), new AppSettings { LocalFolder = Path.Combine(_root, "asked"), DualFiles = true }, new FakePrompts(), dropDirectory: Path.Combine(_root, "drops"));
        (_first, _second) = (Open(0), Open(1));
        (_mine, _other) = (New(), New());
        _first.Files.Attach(_mine);
        _first.Files.LoadAsync().GetAwaiter().GetResult();
        _second.Files.Attach(_other);
        _second.Files.LoadAsync().GetAwaiter().GetResult();
        _shell.ActiveSession = _first;
        _shell.Output.Clear();
        _place = _first.Files.Place;
        _file = _first.Files.Entries.Single(entry => entry.Name == "notes.txt");
        _folder = _first.Files.Entries.Single(entry => entry.Name == "folder");

        SessionViewModel Open(int profile)
        {
            var session = _shell.OpenSession(_shell.Profiles[profile]);
            session.Start();
            return session;
        }

        // In beiden Ordnern steht dasselbe: Wer den falschen nimmt, fällt nicht durch „nicht gefunden“ auf.
        static MockRemoteFileSystem New() => new MockRemoteFileSystem(Here)
            .File($"{Here}/notes.txt", 5, hoursAgo: 1).File($"{Here}/more.txt", 5, hoursAgo: 1).File($"{Here}/folder/inner.log", 5, hoursAgo: 1)
            .File($"{There}/notes.txt", 5, hoursAgo: 1).File($"{There}/more.txt", 5, hoursAgo: 1).File($"{There}/folder/wrong.log", 5, hoursAgo: 1);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private List<LocalEntry> Local => [.. _shell.Local.Entries.Where(entry => entry.Name == "notes.txt")];

    private static string Names(MockRemoteFileSystem system, string folder)
        => string.Join(' ', system.List(folder).Select(entry => entry.Name).Order(StringComparer.Ordinal));

    private async Task ClickOnAsync()
    {
        await _first.Files.NavigateToAsync(There);
        Assert.Equal(There, _first.Files.CurrentPath);
    }

    // --- Woanders hingeklickt ---

    [Fact]
    public async Task Transfers_take_the_folder_they_were_meant_for()
    {
        await ClickOnAsync();
        _shell.ActiveSession = _second;

        Assert.True(_shell.IsStill(_place));
        Assert.True(_shell.UploadFromLocal(_place, Local));
        Assert.True(_shell.DownloadToLocal(_place, _root, [_file]));
        Assert.Equal(1, _shell.SendToServer(_place, [_file], _second.Files.Place));

        Assert.Equal([Here], _mine.Uploads.Select(upload => upload.RemoteDirectory));
        Assert.All(_mine.Downloads, download => Assert.Equal($"{Here}/notes.txt", download.RemotePath));
        Assert.Equal(_root, _mine.Downloads[0].LocalDirectory);
        Assert.Empty(_other.Downloads);
        Assert.Empty(_shell.Problems);
    }

    [Fact]
    public async Task What_is_sent_to_a_server_lands_in_the_folder_that_was_asked_about()
    {
        var target = _second.Files.Place;
        Assert.Equal(["notes.txt"], ShellViewModel.ExistingAt(target, [_file]));
        await _second.Files.NavigateToAsync(There);

        Assert.Equal(1, _shell.SendToServer(_place, [_file], target));

        Assert.Contains(_shell.Output, entry => entry.Text.Contains($":{Here} ", StringComparison.Ordinal));
    }

    [Fact]
    public void A_download_lands_in_the_local_folder_that_was_asked_about()
    {
        var folder = _shell.Local.CurrentPath;
        _shell.Local.NavigateTo(Path.Combine(_root, "elsewhere"));

        Assert.True(_shell.DownloadToLocal(_place, folder, [_file]));

        Assert.Equal([($"{Here}/notes.txt", folder)], _mine.Downloads);
        Assert.False(_shell.DownloadToLocal(_place, LocalBrowserViewModel.Computer, [_file]));
    }

    [Fact]
    public async Task The_questions_are_about_that_folder_too()
    {
        await _first.Files.CreateFileAsync("only here.txt");
        var place = _first.Files.Place;
        await ClickOnAsync();

        Assert.Equal(["only here.txt"], _first.Files.ExistingNames(["only here.txt"], place));
        Assert.Empty(_first.Files.ExistingNames(["only here.txt"]));
        var found = await _first.Files.FindExcludedAsync(new TransferExcludes(["*.log"]), [_folder], place);
        Assert.Equal("folder/inner.log", Assert.Single(found).Path);
    }

    [Fact]
    public async Task Renaming_at_the_upload_finds_a_free_name_in_that_folder()
    {
        await _first.Files.CreateFileAsync("notes (2).txt");
        var place = _first.Files.Place;
        await ClickOnAsync();

        Assert.True(_shell.UploadFromLocal(place, Local, ExistingRule.Rename));

        Assert.Equal("notes (3).txt", Assert.Single(_mine.Rules).Name);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("rename")]
    [InlineData("rename many")]
    [InlineData("new folder")]
    [InlineData("new file")]
    [InlineData("new link")]
    [InlineData("paste")]
    [InlineData("cut and paste")]
    [InlineData("pack")]
    [InlineData("permissions")]
    public async Task What_was_confirmed_happens_where_it_was_meant_and_nowhere_else(string what)
    {
        var files = _first.Files;
        if (what == "cut and paste")
        {
            files.Hold([_file], cut: true);
        }
        else if (what == "paste")
        {
            await files.NavigateToAsync($"{Here}/folder");
            files.Hold(files.Entries, cut: false);
            await files.NavigateToAsync(Here);
        }

        var place = files.Place;
        var (here, there) = (State(Here), State(There));
        await ClickOnAsync();
        Assert.True(_shell.IsStill(place));
        Assert.True(what switch
        {
            "delete" => await files.DeleteAsync([_file], place),
            "rename" => await files.RenameAsync(_file, "new.txt", place),
            "rename many" => await files.RenameManyAsync([("notes.txt", "more.txt"), ("more.txt", "notes.txt")], place) && await files.RenameManyAsync([("notes.txt", "new.txt")], place),
            "new folder" => await files.CreateFolderAsync("new", place),
            "new file" => await files.CreateFileAsync("new.txt", place),
            "new link" => await files.CreateLinkAsync(_file, "new.txt", place),
            "paste" => await files.PasteAsync(replace: false, place),
            "pack" => await files.PackAsync([_file], "new", place),
            "permissions" => await files.ApplyAsync(_file, new PropertyChange(Convert.ToInt32("600", 8), null, null, false), place),

            // Ausgeschnitten und in denselben Ordner eingefügt: nichts zu tun – auch wenn ein anderer zu sehen ist.
            _ => !await files.PasteAsync(replace: false, place),
        });

        Assert.Equal(there, State(There));
        Assert.Equal(what == "cut and paste", here == State(Here));
        Assert.Equal(There, files.CurrentPath);

        string State(string folder) => string.Join('\n', _mine.List(folder).Select(entry => $"{entry.Name} {entry.Permissions} {entry.LinkTarget}").Order(StringComparer.Ordinal));
    }

    // --- Die Verbindung ist fort ---

    [Theory]
    [InlineData("closed")]
    [InlineData("ended")]
    [InlineData("back")]
    public void Nothing_happens_once_the_connection_is_gone_and_the_log_says_so(string how)
    {
        switch (how)
        {
            case "closed":
                _shell.CloseSession(_first);
                Assert.Same(_second, _shell.ActiveSession);
                break;
            case "ended":
                _first.Files.Attach(null);
                break;
            default:
                _first.Files.Attach(new MockRemoteFileSystem(Here));
                Assert.Equal(Here, _first.Files.CurrentPath);
                break;
        }

        _shell.Output.Clear();
        Assert.False(_shell.IsStill(_place));
        var entry = Assert.Single(_shell.Problems);
        Assert.Equal((LogSeverity.Warning, $"Nothing was done: the connection to {_first.Profile.Name} this was meant for is gone (folder {Here})."), (entry.Severity, entry.Text));
        Assert.Equal(entry.Text, ShellViewModel.GoneText(_place));

        Assert.False(_shell.UploadFromLocal(_place, Local));
        Assert.False(_shell.DownloadToLocal(_place, _root, [_file]));
        Assert.Equal(0, _shell.SendToServer(_place, [_file], _second.Files.Place));
        Assert.Equal(0, _shell.SendToServer(_second.Files.Place, [_file], _place));
        Assert.Empty(_mine.Uploads);
        Assert.Empty(_mine.Downloads);
        Assert.Empty(_other.Uploads);
        Assert.Empty(_other.Downloads);
    }

    [Fact]
    public async Task What_was_meant_for_the_user_does_not_run_as_root_and_the_other_way_round()
    {
        await _first.Files.ElevateAsync();
        Assert.True(_first.Files.IsRoot);
        Assert.False(_shell.IsStill(_place));
        var root = _first.Files.Place;
        Assert.True(_shell.IsStill(root));

        await _first.Files.LeaveRootAsync();
        Assert.False(_shell.IsStill(root));
        Assert.True(_shell.IsStill(_place));
    }

    [Fact]
    public async Task A_folder_named_by_a_server_is_logged_without_its_control_characters()
    {
        var place = _first.Files.Place;
        _other.Folder($"{Here}/x\u001b]0;evil\u0007", hoursAgo: 1);
        await _second.Files.NavigateToAsync($"{Here}/x\u001b]0;evil\u0007");

        Assert.Equal(1, _shell.SendToServer(place, [_file], _second.Files.Place));

        Assert.DoesNotContain(_shell.Output, entry => entry.Text.Any(char.IsControl));
    }

    [Fact]
    public async Task A_place_of_a_browser_without_a_server_is_none()
    {
        Assert.False(new SftpBrowserViewModel().Place.IsConnected);
        Assert.False(await _shell.CompareWithLocalAsync(new SftpBrowserViewModel().Place, _file, "x"));
    }

    [Theory]
    [InlineData(AppLanguage.German, "Nichts geschehen")]
    [InlineData(AppLanguage.English, "Nothing was done")]
    [InlineData(AppLanguage.French, "Rien n’a été fait")]
    [InlineData(AppLanguage.Spanish, "No se ha hecho nada")]
    public void That_nothing_was_done_is_said_in_every_language(AppLanguage language, string start)
    {
        L.Init(language);
        try
        {
            var text = ShellViewModel.GoneText(_place);
            Assert.StartsWith(start, text, StringComparison.Ordinal);
            Assert.Contains(_first.Profile.Name, text, StringComparison.Ordinal);
            Assert.Contains(Here, text, StringComparison.Ordinal);
        }
        finally
        {
            L.Init(AppLanguage.English);
        }
    }
}
