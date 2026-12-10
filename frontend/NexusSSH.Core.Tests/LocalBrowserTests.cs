using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Der lokale Ordner je System: was ganz oben steht, was versteckt ist, welche Namen gleich sind. Beide Systeme laufen
/// hier auf jedem Rechner – das System kommt als Wert (<see cref="LocalSystem"/>).
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class LocalBrowserTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-local-" + Guid.NewGuid().ToString("N"));

    public LocalBrowserTests()
    {
        L.Init(AppLanguage.English);
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "visible.txt"), "x");
        File.WriteAllText(Path.Combine(_root, ".dotfile"), "x");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static LocalSystem Linux(params string[] mounts) => Linux("/home/ann", mounts);

    private static LocalSystem Linux(string home, string[] mounts)
        => new(SystemKind.Linux, home, "ann", () => mounts, () => throw new InvalidOperationException("drives of windows"));

    private static LocalSystem Windows(params LocalEntry[] drives)
        => new(SystemKind.Windows, @"C:\Users\ann", "ann", () => throw new InvalidOperationException("mounts of linux"), () => drives);

    [Fact]
    public void Linux_lists_home_the_root_and_what_is_mounted_where_drives_are()
    {
        var places = LocalPlaces.For(Linux(
            "/", "/proc", "/boot/efi", "/snap/core22/1", "/run/media/ann/DISK", "/mnt/nas/share", "/media/cdrom", "/media/ann/USB STICK", "/media/cdrom"));

        Assert.Equal(
            [
                ("Home folder", "/home/ann"), ("File system", "/"),
                ("USB STICK", "/media/ann/USB STICK"), ("cdrom", "/media/cdrom"), ("nas/share", "/mnt/nas/share"), ("DISK", "/run/media/ann/DISK"),
            ],
            places.Select(place => (place.Name, place.FullPath)));
        Assert.All(places, place => Assert.True(place is { IsDirectory: true, IsDrive: true }));
        Assert.IsType<List<LocalEntry>>(places);
    }

    [Theory]
    [InlineData("/media/ann/USB", "ann", "USB")]
    [InlineData("/media/cdrom", "ann", "cdrom")]
    [InlineData("/run/media/ann/DISK", "ann", "DISK")]
    [InlineData("/mnt", "ann", "mnt")]
    [InlineData("/mnt/a/b", "ann", "a/b")]
    // Der Ordner eines Benutzers ist kein Laufwerk, und die Laufwerke der anderen sind nicht seine.
    [InlineData("/media/ann", "ann", null)]
    [InlineData("/media/bob/USB", "ann", null)]
    [InlineData("/run/media/bob/DISK", "ann", null)]
    [InlineData("/run/media/ann", "ann", null)]
    // Was in einem Laufwerk noch einmal eingehängt ist, steht nicht daneben.
    [InlineData("/media/ann/USB/inner", "ann", null)]
    [InlineData("/media/ann/.hidden", "ann", null)]
    [InlineData("/media/.hidden", "ann", null)]
    [InlineData("/mnt/.snapshots/1", "ann", null)]
    // Ähnlich heißt nicht darunter.
    [InlineData("/mnt2/x", "ann", null)]
    [InlineData("/mediafiles/x", "ann", null)]
    [InlineData("/media/anna/USB", "ann", null)]
    [InlineData("/proc", "ann", null)]
    [InlineData("/", "ann", null)]
    // Ohne Namen gibt es keinen Ordner des Benutzers.
    [InlineData("/run/media//DISK", "", null)]
    [InlineData("/media/cdrom", "", "cdrom")]
    [InlineData("/media/x/y", "", null)]
    public void A_mount_is_a_drive_only_below_the_folders_for_drives(string mount, string user, string? name)
        => Assert.Equal(name, LocalPlaces.DriveName(mount, user));

    [Fact]
    public void Without_a_home_folder_or_with_one_that_is_mounted_itself_nothing_appears_twice()
    {
        Assert.Equal(["/"], LocalPlaces.For(Linux("/", [])).Select(place => place.FullPath));
        Assert.Equal(["/"], LocalPlaces.For(Linux(string.Empty, [])).Select(place => place.FullPath));
        Assert.Equal(["/mnt/home", "/"], LocalPlaces.For(Linux("/mnt/home", ["/mnt/home"])).Select(place => place.FullPath));
    }

    [Fact]
    public void The_label_of_a_drive_is_shown_without_characters_that_turn_the_text_around()
    {
        var drive = LocalPlaces.For(Linux("/media/ann/a\u202Egpj.exe"))[^1];

        Assert.Equal("/media/ann/a\u202Egpj.exe", drive.FullPath);
        Assert.DoesNotContain('\u202E', drive.DisplayName);
    }

    [Fact]
    public void Windows_lists_the_drives_it_is_given()
    {
        LocalEntry[] drives = [new(@"C:\", @"C:\", true, 0, null, true), new(@"D:\", @"D:\", true, 0, null, true)];

        Assert.Equal(drives, LocalPlaces.For(Windows(drives)));
    }

    [Fact]
    public void The_top_of_the_browser_shows_the_places_of_the_system_and_they_stay_untouched()
    {
        var local = new LocalBrowserViewModel(_root, Linux("/mnt/data"));

        Assert.True(local.NavigateTo(LocalBrowserViewModel.Computer));

        Assert.Equal(["/home/ann", "/", "/mnt/data"], local.Entries.Select(entry => entry.FullPath));
        Assert.False(local.CanGoUp);
        Assert.False(local.IsFolder);
        Assert.All(local.Entries.ToList(), place => Assert.False(local.Rename(place, "x") || local.Delete([place])));
    }

    [Theory]
    [InlineData(SystemKind.Linux, ".git", FileAttributes.Normal, true)]
    [InlineData(SystemKind.Linux, "notes", FileAttributes.Hidden | FileAttributes.System, false)]
    [InlineData(SystemKind.Linux, "notes.txt", FileAttributes.Normal, false)]
    [InlineData(SystemKind.Windows, ".git", FileAttributes.Normal, false)]
    [InlineData(SystemKind.Windows, "notes", FileAttributes.Hidden, true)]
    [InlineData(SystemKind.Windows, "notes", FileAttributes.System, true)]
    [InlineData(SystemKind.Windows, "notes", FileAttributes.Normal, false)]
    public void Hidden_means_a_leading_dot_on_linux_and_the_attributes_on_windows(SystemKind system, string name, FileAttributes attributes, bool hidden)
        => Assert.Equal(hidden, LocalPlaces.IsHidden(system, name, attributes));

    [Fact]
    public void Dot_files_show_on_linux_only_when_hidden_ones_are_wanted()
    {
        var local = new LocalBrowserViewModel(_root, Linux());

        Assert.Equal(["visible.txt"], local.Entries.Select(entry => entry.Name));
        local.ShowHidden = true;
        Assert.Equal([".dotfile", "visible.txt"], local.Entries.Select(entry => entry.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_name_that_differs_only_in_case_is_the_same_entry_on_windows_and_another_one_on_linux()
    {
        Assert.True(LocalPlaces.IsSame(SystemKind.Windows, @"C:\a\x.txt", @"C:\a\X.txt"));
        Assert.False(LocalPlaces.IsSame(SystemKind.Linux, "/a/x.txt", "/a/X.txt"));
        Assert.True(LocalPlaces.IsSame(SystemKind.Linux, "/a/x.txt", "/a/x.txt"));
    }

    [Fact]
    public void Renaming_on_linux_never_replaces_the_folder_whose_name_differs_only_in_case()
    {
        Directory.CreateDirectory(Path.Combine(_root, "full"));
        File.WriteAllText(Path.Combine(_root, "full", "inside.txt"), "x");
        var local = new LocalBrowserViewModel(_root, Linux());
        var full = local.Entries.Single(entry => entry.Name == "full");

        // Wo Groß und klein dasselbe sind (Windows, die meisten Macs), ist FULL der Ordner selbst.
        var distinct = !Directory.Exists(Path.Combine(_root, "FULL"));
        Directory.CreateDirectory(Path.Combine(_root, "FULL"));

        Assert.False(local.Rename(full, "FULL"));
        Assert.Equal(L.Get("LocalNameTaken", "FULL"), local.Error);
        Assert.True(File.Exists(Path.Combine(_root, "full", "inside.txt")));
        if (distinct)
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "FULL")));
        }
    }

    [Fact]
    public void The_start_folder_is_the_home_of_the_system_when_the_remembered_one_is_gone()
    {
        Assert.Equal(_root, new LocalBrowserViewModel(null, Linux(_root, [])).CurrentPath);

        // Einstellungen von einem anderen Rechner: Den Ordner gibt es hier nicht.
        Assert.Equal(_root, new LocalBrowserViewModel(@"Q:\gone\away", Linux(_root, [])).CurrentPath);
    }
}
