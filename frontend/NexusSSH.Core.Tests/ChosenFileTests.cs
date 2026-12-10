using System.Diagnostics;
using System.Text;
using NexusSSH.Core.Exchange;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Dateien, die der Benutzer wählt oder deren Pfad in den Einstellungen steht: Gelesen wird nur eine gewöhnliche Datei und nur bis zur
/// Grenze. Eine FIFO hielte das Lesen für immer an, ein Gerät wie <c>/dev/zero</c> nähme kein Ende.
/// </summary>
public sealed class ChosenFileTests : IDisposable
{
    private const string OnlyLinux = "FIFOs und Geräte gibt es so nur unter Linux";

    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    // Was nicht in fünf Sekunden fertig ist, hing.
    private static T Quick<T>(Func<T> read)
    {
        var task = Task.Run(read);
        Assert.True(task.Wait(TimeSpan.FromSeconds(5)), "hängt");
        return task.Result;
    }

    private string Fifo()
    {
        var path = Path.Combine(_temp.Path, "pipe");
        using var make = Process.Start(new ProcessStartInfo("mkfifo", [path]) { UseShellExecute = false })!;
        make.WaitForExit();
        Assert.Equal(0, make.ExitCode);
        return path;
    }

    [Fact]
    public void A_plain_file_is_read_whole_and_one_over_the_limit_or_a_folder_not()
    {
        var file = _temp.File("theme", "abcd");

        Assert.Equal("abcd", Encoding.UTF8.GetString(ChosenFile.Read(file, 4, out var none)!));
        Assert.Null(none);
        Assert.Null(ChosenFile.Read(file, 3, out var tooLarge));
        Assert.False(string.IsNullOrEmpty(tooLarge));
        Assert.Null(ChosenFile.Read(_temp.Path, 100, out var folder));
        Assert.False(string.IsNullOrEmpty(folder));
        Assert.Null(ChosenFile.Read(Path.Combine(_temp.Path, "missing"), 100, out var missing));
        Assert.False(string.IsNullOrEmpty(missing));
    }

    // Was fehlt, ist nicht „keine gewöhnliche Datei“: Der Satz dazu muss stimmen, sonst sucht der Benutzer an der falschen Stelle.
    [Fact]
    public void A_missing_file_is_not_called_irregular_and_a_folder_is()
    {
        Assert.Null(ChosenFile.Read(Path.Combine(_temp.Path, "missing"), 100, out var missing));
        Assert.Equal(ChosenFile.Unknown, missing);
        Assert.Null(ChosenFile.Read(_temp.Path, 100, out var folder));
        Assert.Equal(ChosenFile.NotPlain, folder);
    }

    // Unter Windows führen \\.\ und \\?\GLOBALROOT ins Geräte-Reich; ein langer Pfad auf ein Laufwerk oder eine Freigabe nicht.
    [Theory]
    [InlineData(@"\\?\C:\Users\me\theme.json", false)]
    [InlineData(@"\\?\UNC\server\share\theme.json", false)]
    [InlineData(@"\\?\unc\server\share\theme.json", false)]
    [InlineData(@"C:\Users\me\theme.json", false)]
    [InlineData(@"\\server\share\theme.json", false)]
    [InlineData(@"\\.\pipe\nexus", true)]
    [InlineData(@"\\.\C:\theme.json", true)]
    [InlineData(@"\\?\GLOBALROOT\Device\Null", true)]
    [InlineData(@"\\?\Volume{0123}\theme.json", true)]
    [InlineData(@"\\?\C:", true)]
    [InlineData("//./pipe/nexus", true)]
    [InlineData("//?/GLOBALROOT/Device/Null", true)]
    [InlineData(@"\??\GLOBALROOT\Device\Null", true)]
    [InlineData("//?/C:/Users/me/theme.json", false)]
    [InlineData(@"\??\C:\Users\me\theme.json", false)]
    [InlineData("/home/me/theme.json", false)]
    public void Long_windows_paths_to_a_drive_or_share_are_files_like_any_other(string path, bool device)
        => Assert.Equal(device, ChosenFile.IsDevicePath(path));

    [Fact]
    public void A_fifo_or_a_link_to_a_device_is_refused_without_waiting()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var fifo = Fifo();
        var zero = Path.Combine(_temp.Path, "zero");
        File.CreateSymbolicLink(zero, "/dev/zero");

        foreach (var path in (string[])[fifo, zero])
        {
            Assert.Null(Quick(() => ChosenFile.Read(path, 1024, out _)));
            Assert.Null(Quick(() => ForeignFiles.ReadFile(path, "me", out _)));
            Assert.IsType<ExchangeException>(Quick(() => Record.Exception(() => DataExchange.Read(path))));
        }

        // Ein Verweis auf eine gewöhnliche Datei ist eine.
        var link = Path.Combine(_temp.Path, "link");
        File.CreateSymbolicLink(link, _temp.File("real", "x"));
        Assert.Equal("x", Encoding.UTF8.GetString(ChosenFile.Read(link, 10, out _)!));
    }

    // Ein Plugin liest der Kern selbst: Vorher sagt die App, ob dort eine gewöhnliche Datei liegt – eine FIFO hielte ihn an.
    [Fact]
    public async Task A_plain_file_swapped_for_a_fifo_before_opening_is_refused_without_waiting()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var fifo = Fifo();
        var file = _temp.File("theme", "plain");

        var read = Task.Run(() =>
        {
            var bytes = ChosenFile.Read(file, 1024, out var error, SystemKind.Linux, beforeOpen: () => File.Move(fifo, file, overwrite: true));
            return (bytes, error);
        });

        var (bytes, error) = await read.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Null(bytes);
        Assert.Equal(ChosenFile.NotPlain, error);
    }

    [Fact]
    public void Before_someone_else_reads_a_file_the_app_says_what_speaks_against_it()
    {
        Assert.Null(ChosenFile.Problem(_temp.File("plugin.nxplugin", "x")));
        Assert.Equal(ChosenFile.NotPlain, ChosenFile.Problem(_temp.Path));
        Assert.Equal(ChosenFile.Unknown, ChosenFile.Problem(Path.Combine(_temp.Path, "missing")));
        Assert.Equal(ChosenFile.NotPlain, ChosenFile.Problem(_temp.File("a", "x") + "\0b"));

        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        Assert.Equal(ChosenFile.NotPlain, Quick(() => ChosenFile.Problem(Fifo())));
    }
}
