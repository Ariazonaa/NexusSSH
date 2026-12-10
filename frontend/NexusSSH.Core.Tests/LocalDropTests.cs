using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>Was ein Dateimanager in die App zieht: nur Dateien dieses Rechners; in die lokale Spalte wird kopiert, nie überschrieben ohne Frage.</summary>
[Collection(LanguageCollection.Name)]
public sealed class LocalDropTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public LocalDropTests() => L.Init(AppLanguage.English);

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Only_files_of_this_computer_are_taken_and_one_stranger_refuses_all()
    {
        Assert.Equal(["/home/u/a b.txt", "/tmp/x"], DroppedFiles.Paths([new Uri("file:///home/u/a%20b.txt"), new Uri("file://localhost/tmp/x")]));

        Assert.Null(DroppedFiles.Paths([new Uri("file:///home/u/a"), new Uri("file://nas.example/share/b")]));
        Assert.Null(DroppedFiles.Paths([new Uri("file:///home/u/a"), new Uri("https://example.com/a")]));
        Assert.Null(DroppedFiles.Paths([new Uri("file:///home/u/a%00b")]));
        Assert.Null(DroppedFiles.Paths([new Uri("file:///")]));
        Assert.Null(DroppedFiles.Paths([new Uri("relative/x", UriKind.Relative)]));
        Assert.Null(DroppedFiles.Paths([null]));
        Assert.Null(DroppedFiles.Paths([]));
    }

    private LocalBrowserViewModel Local() => new(_temp.Path);

    [Fact]
    public async Task Copying_in_keeps_what_is_there_unless_replaced_and_never_touches_what_is_already_here()
    {
        var (source, target) = (Path.Combine(_temp.Path, "source"), Path.Combine(_temp.Path, "target"));
        Directory.CreateDirectory(Path.Combine(source, "folder", "deeper"));
        File.WriteAllText(Path.Combine(source, "folder", "deeper", "inner.txt"), "inner");
        File.WriteAllText(Path.Combine(source, "a.txt"), "new");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.txt"), "old");
        File.WriteAllText(Path.Combine(target, "here.txt"), "here");
        var local = Local();
        List<string> dropped = [Path.Combine(source, "folder"), Path.Combine(source, "a.txt"), Path.Combine(target, "here.txt")];

        Assert.Equal(["a.txt"], LocalBrowserViewModel.ExistingIn(dropped, target));

        Assert.True(await local.CopyInAsync(dropped, target, replace: false));
        Assert.Equal("inner", File.ReadAllText(Path.Combine(target, "folder", "deeper", "inner.txt")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "a.txt")));
        Assert.Equal("here", File.ReadAllText(Path.Combine(target, "here.txt")));

        Assert.True(await local.CopyInAsync(dropped, target, replace: true));
        Assert.Equal("new", File.ReadAllText(Path.Combine(target, "a.txt")));
        Assert.Equal("here", File.ReadAllText(Path.Combine(target, "here.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(source, "a.txt")));
    }

    [Fact]
    public async Task A_folder_is_never_copied_into_itself()
    {
        var folder = Path.Combine(_temp.Path, "folder");
        Directory.CreateDirectory(Path.Combine(folder, "inside"));
        var local = Local();

        Assert.False(await local.CopyInAsync([folder], Path.Combine(folder, "inside"), replace: true));

        Assert.Equal(L.Get("LocalCopyIntoItself", "folder"), local.Error);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(folder, "inside")));
    }

    // Derselbe Ordner über einen zweiten Weg (ein Verweis; ein Bind-Mount sieht genauso aus): „Überschreiben“ hieße, die Quelle selbst
    // zu löschen. Verglichen wird der Eintrag, nicht der Name – auch für „in sich selbst“.
    [Fact]
    public async Task The_same_folder_by_another_way_is_never_copied_onto_itself()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Verweise ohne Rechte des Verwalters gibt es so nur unter Linux.");
        var real = Path.Combine(_temp.Path, "real");
        Directory.CreateDirectory(Path.Combine(real, "inner"));
        File.WriteAllText(Path.Combine(real, "a.txt"), "data");
        File.WriteAllText(Path.Combine(real, "inner", "b.txt"), "more");
        var alias = Path.Combine(_temp.Path, "alias");
        Directory.CreateSymbolicLink(alias, real);
        var local = Local();
        List<string> dropped = [Path.Combine(real, "a.txt"), Path.Combine(real, "inner")];

        Assert.Empty(LocalBrowserViewModel.ExistingIn(dropped, alias));
        var before = FileIdentity.Of(Path.Combine(real, "a.txt"), follow: false);
        Assert.True(await local.CopyInAsync(dropped, alias, replace: true), local.Error);

        // Nicht angefasst – nicht einmal durch eine gleiche Kopie ersetzt.
        Assert.Equal(before, FileIdentity.Of(Path.Combine(real, "a.txt"), follow: false));
        Assert.Equal("data", File.ReadAllText(Path.Combine(real, "a.txt")));
        Assert.Equal("more", File.ReadAllText(Path.Combine(real, "inner", "b.txt")));

        Assert.False(await local.CopyInAsync([real], Path.Combine(alias, "inner"), replace: true));
        Assert.Equal(L.Get("LocalCopyIntoItself", "real"), local.Error);
        Assert.Equal(["b.txt"], Directory.GetFileSystemEntries(Path.Combine(real, "inner")).Select(Path.GetFileName));
    }

    // Eine Datei entsteht als Teil-Datei und ersetzt das Ziel erst ganz: Scheitert das Lesen mittendrin (/proc/self/mem meldet beim
    // ersten Lesen einen Fehler), bleibt das Alte, und keine Teil-Datei bleibt liegen.
    [Fact]
    public async Task A_copy_that_fails_midway_leaves_the_old_file_and_no_partial_one()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "/proc gibt es nur unter Linux.");
        var target = Path.Combine(_temp.Path, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "mem"), "old");

        Assert.False(await Local().CopyInAsync(["/proc/self/mem"], target, replace: true));

        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "mem")));
        Assert.Equal(["mem"], Directory.GetFileSystemEntries(target).Select(Path.GetFileName));
    }

    // Die Kopie in die lokale Spalte zeigt, wie weit sie ist, und lässt sich abbrechen: Was fertig ist, bleibt; von der Datei, die gerade
    // entsteht, bleibt nichts (auch keine .nexus-copy-…), und was am Ziel schon lag, bleibt, wie es war.
    [Fact]
    public async Task A_copy_in_tells_how_far_it_is_and_cancelling_leaves_only_what_was_done()
    {
        var (source, target) = (Path.Combine(_temp.Path, "source"), Path.Combine(_temp.Path, "target"));
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        File.WriteAllBytes(Path.Combine(source, "a.bin"), new byte[300_000]);
        File.WriteAllBytes(Path.Combine(source, "b.bin"), new byte[3_000_000]);
        File.WriteAllBytes(Path.Combine(source, "c.bin"), new byte[300_000]);
        File.WriteAllText(Path.Combine(target, "b.bin"), "old");
        var local = Local();
        List<long> seen = [];
        local.CopyStepped = copied =>
        {
            seen.Add(copied);
            if (copied > 1_000_000)
            {
                local.CancelCopy();
            }
        };

        var copying = local.CopyInAsync([Path.Combine(source, "a.bin"), Path.Combine(source, "b.bin"), Path.Combine(source, "c.bin")], target, replace: true);
        Assert.True(local.IsCopying);
        Assert.False(await copying);

        Assert.False(local.IsCopying);
        Assert.Null(local.Error);
        Assert.EndsWith(" · " + L.Get("LocalCopyCancelled"), local.CountText, StringComparison.Ordinal);
        Assert.Equal(300_000, new FileInfo(Path.Combine(target, "a.bin")).Length);
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "b.bin")));
        Assert.False(File.Exists(Path.Combine(target, "c.bin")));
        Assert.Equal(["a.bin", "b.bin"], Directory.GetFileSystemEntries(target).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(seen.Count > 2, $"steps: {seen.Count}");
        Assert.Equal(seen.Order(), seen);

        // Ohne Abbruch bis zum Ende, und die Kopie hat die Rechte und die Zeit der Quelle.
        local.CopyStepped = null;
        var file = Path.Combine(source, "c.bin");
        var when = new DateTime(2020, 5, 17, 8, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, when);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }

        Assert.True(await local.CopyInAsync([file], target, replace: false));
        Assert.Equal(100, local.CopyPercent);
        Assert.DoesNotContain(L.Get("LocalCopyCancelled"), local.CountText, StringComparison.Ordinal);
        Assert.Equal(when, File.GetLastWriteTimeUtc(Path.Combine(target, "c.bin")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(Path.Combine(target, "c.bin")));
        }
    }

    // Rechte und Zeiten gehen an die offene Teil-Datei, nie an das, was ihr Pfad danach nennt: Tauscht jemand mit Schreibrecht im
    // Zielordner sie gegen einen Verweis auf eine Datei des Benutzers, bleibt diese, wie sie war (chmod und utimensat folgten ihm).
    [Fact]
    public async Task Mode_and_times_go_to_the_open_copy_not_to_what_its_path_names_later()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Verweise ohne Rechte des Verwalters gibt es so nur unter Linux.");
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var (source, target) = (Path.Combine(_temp.Path, "source"), Path.Combine(_temp.Path, "target"));
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        var file = Path.Combine(source, "c.bin");
        File.WriteAllBytes(file, new byte[1000]);
        var (when, untouched) = (new DateTime(2020, 5, 17, 8, 30, 0, DateTimeKind.Utc), new DateTime(2021, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        var shared = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.SetUnixFileMode(file, shared);
        File.SetLastWriteTimeUtc(file, when);
        var victim = Path.Combine(_temp.Path, "bashrc");
        File.WriteAllText(victim, "mine");
        File.SetUnixFileMode(victim, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.SetLastWriteTimeUtc(victim, untouched);
        var moved = Path.Combine(_temp.Path, "moved");
        var local = Local();
        local.CopyWritten = part =>
        {
            File.Move(part, moved);
            File.CreateSymbolicLink(part, victim);
        };

        Assert.True(await local.CopyInAsync([file], target, replace: false), local.Error);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(victim));
        Assert.Equal(untouched, File.GetLastWriteTimeUtc(victim));
        Assert.Equal(shared, File.GetUnixFileMode(moved));
        Assert.Equal(when, File.GetLastWriteTimeUtc(moved));
    }

    // Die Kopie entsteht unter einem eigenen Namen, nie als X.nexus-part: Das ist die Teil-Datei eines Downloads des Kerns, die ein
    // angehaltener Download zum Fortsetzen braucht. Sie bleibt, wie sie ist; und von der Kopie bleibt nichts liegen.
    [Fact]
    public async Task A_copy_never_touches_the_partial_file_of_a_download_of_the_same_name()
    {
        var (source, target) = (Path.Combine(_temp.Path, "source"), Path.Combine(_temp.Path, "target"));
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(source, "x.iso"), "new");
        File.WriteAllText(Path.Combine(target, "x.iso"), "old");
        File.WriteAllText(Path.Combine(target, "x.iso.nexus-part"), "downloaded so far");

        Assert.True(await Local().CopyInAsync([Path.Combine(source, "x.iso")], target, replace: true));

        Assert.Equal("new", File.ReadAllText(Path.Combine(target, "x.iso")));
        Assert.Equal("downloaded so far", File.ReadAllText(Path.Combine(target, "x.iso.nexus-part")));
        Assert.Equal(["x.iso", "x.iso.nexus-part"], Directory.GetFileSystemEntries(target).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // Ein Name, der gerade noch passt, bekommt keine Endung angehängt, die ihn zu lang machte.
        if (OperatingSystem.IsLinux())
        {
            var longName = new string('n', 250) + ".txt";
            File.WriteAllText(Path.Combine(source, longName), "long");
            Assert.True(await Local().CopyInAsync([Path.Combine(source, longName)], target, replace: true));
            Assert.Equal("long", File.ReadAllText(Path.Combine(target, longName)));
        }
    }

    // Ein Unterordner der Quelle ist das Ziel – über einen Verweis, dessen Name nichts davon verrät: Was dieser Lauf angelegt hat, wird
    // nicht noch einmal kopiert; die Kopie läuft nicht in sich selbst, bis der Name zu lang wird.
    [Fact]
    public async Task A_copy_into_a_subfolder_reached_by_another_name_does_not_run_into_itself()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Verweise ohne Rechte des Verwalters gibt es so nur unter Linux.");
        var source = Path.Combine(_temp.Path, "source");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        var elsewhere = Path.Combine(_temp.Path, "elsewhere");
        Directory.CreateSymbolicLink(elsewhere, Path.Combine(source, "sub"));
        var local = Local();

        Assert.True(await local.CopyInAsync([source], elsewhere, replace: false), local.Error);

        Assert.Equal("a", File.ReadAllText(Path.Combine(source, "sub", "source", "a.txt")));
        Assert.True(Directory.Exists(Path.Combine(source, "sub", "source", "sub")));
        Assert.False(Directory.Exists(Path.Combine(source, "sub", "source", "sub", "source")));
    }

    // Nur Ordner und gewöhnliche Dateien lassen sich ablegen: eine Pipe hielte den Upload für immer an, /dev/zero liefe ohne Ende.
    [Fact]
    public void Folders_and_plain_files_can_be_dropped()
    {
        var file = Path.Combine(_temp.Path, "plain.txt");
        File.WriteAllText(file, "x");
        Assert.True(DroppedFiles.IsPlain(file));
        Assert.True(DroppedFiles.IsPlain(_temp.Path));
        Assert.False(DroppedFiles.IsPlain(Path.Combine(_temp.Path, "missing")));
    }

    // Unter Windows genügt, dass es eine Datei ist – auf jedem Rechner nachzusehen.
    [Fact]
    public void Under_windows_a_file_is_regular_and_a_folder_is_not()
    {
        var file = Path.Combine(_temp.Path, "plain.txt");
        File.WriteAllText(file, "x");
        Assert.True(DroppedFiles.IsRegularFile(file, SystemKind.Windows));
        Assert.False(DroppedFiles.IsRegularFile(_temp.Path, SystemKind.Windows));
        Assert.False(DroppedFiles.IsRegularFile(Path.Combine(_temp.Path, "missing"), SystemKind.Windows));
    }

    [Fact]
    public async Task Pipes_devices_and_links_to_folders_cannot_be_dropped()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Pipes und Verweise ohne Rechte des Verwalters gibt es so nur unter Linux.");
        var file = Path.Combine(_temp.Path, "plain.txt");
        File.WriteAllText(file, "x");
        var pipe = Path.Combine(_temp.Path, "pipe");
        using (var make = System.Diagnostics.Process.Start("mkfifo", [pipe])!)
        {
            await make.WaitForExitAsync(TestContext.Current.CancellationToken);
        }

        Assert.False(DroppedFiles.IsPlain(pipe));
        Assert.False(DroppedFiles.IsPlain("/dev/zero"));

        // Einem Verweis auf einen Ordner folgt der Kern nicht; einem auf eine Datei schon.
        var folderLink = Path.Combine(_temp.Path, "folder-link");
        Directory.CreateSymbolicLink(folderLink, _temp.Path);
        var fileLink = Path.Combine(_temp.Path, "file-link");
        File.CreateSymbolicLink(fileLink, file);
        Assert.False(DroppedFiles.IsPlain(folderLink));
        Assert.True(DroppedFiles.IsPlain(fileLink));
    }

    // Ein Verweis kommt als Verweis an; einer am Ziel wird ersetzt, nicht durch ihn hindurch beschrieben. Eine Pipe wird nie gelesen.
    [Fact]
    public async Task Links_stay_links_a_link_at_the_target_is_not_written_through_and_pipes_are_left_alone()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Verweise und Pipes ohne Rechte des Verwalters gibt es so nur unter Linux.");
        var (source, target) = (Path.Combine(_temp.Path, "source"), Path.Combine(_temp.Path, "target"));
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(source, "real.txt"), "real");
        File.CreateSymbolicLink(Path.Combine(source, "link"), "real.txt");
        File.WriteAllText(Path.Combine(source, "victim.txt"), "dropped");
        var secret = Path.Combine(_temp.Path, "secret.txt");
        File.WriteAllText(secret, "secret");
        File.CreateSymbolicLink(Path.Combine(target, "victim.txt"), secret);
        var pipe = Path.Combine(source, "pipe");
        using (var make = System.Diagnostics.Process.Start("mkfifo", [pipe])!)
        {
            await make.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, make.ExitCode);
        }

        Assert.True(await Local().CopyInAsync([Path.Combine(source, "link"), Path.Combine(source, "victim.txt"), pipe], target, replace: true));

        Assert.Equal("real.txt", new FileInfo(Path.Combine(target, "link")).LinkTarget);
        Assert.Null(new FileInfo(Path.Combine(target, "victim.txt")).LinkTarget);
        Assert.Equal("dropped", File.ReadAllText(Path.Combine(target, "victim.txt")));
        Assert.Equal("secret", File.ReadAllText(secret));
        Assert.False(Path.Exists(Path.Combine(target, "pipe")));
    }

    // Zwei gleichzeitige lokale Kopien stehen einzeln in Copies: Eine abzubrechen lässt die andere unberührt bis zum Ende laufen.
    [Fact]
    public async Task Cancelling_one_local_copy_leaves_a_second_running_copy_untouched()
    {
        var (source, target) = (Path.Combine(_temp.Path, "source"), Path.Combine(_temp.Path, "target"));
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        File.WriteAllBytes(Path.Combine(source, "first.bin"), new byte[1_000_000]);
        File.WriteAllBytes(Path.Combine(source, "second.bin"), new byte[1_000_000]);
        var local = Local();
        var ct = TestContext.Current.CancellationToken;
        using var enteredFirst = new ManualResetEventSlim();
        using var holdFirst = new ManualResetEventSlim();
        using var enteredSecond = new ManualResetEventSlim();
        using var holdSecond = new ManualResetEventSlim();

        Task<bool>? copyFirst = null;
        Task<bool>? copySecond = null;
        try
        {
            local.CopyStepped = _ =>
            {
                enteredFirst.Set();
                holdFirst.Wait(TimeSpan.FromSeconds(10), ct);
            };
            copyFirst = local.CopyInAsync([Path.Combine(source, "first.bin")], target, replace: false);
            Assert.True(enteredFirst.Wait(TimeSpan.FromSeconds(10), ct));

            var first = Assert.Single(local.Copies);
            Assert.Equal("first.bin", first.Name);
            Assert.True(first.CanCancel);
            Assert.Equal(L.Get("LocalCopyCancel"), first.CancelName);
            Assert.Equal(L.Get("LocalCopyProgressName"), first.ProgressName);

            local.CopyStepped = _ =>
            {
                enteredSecond.Set();
                holdSecond.Wait(TimeSpan.FromSeconds(10), ct);
            };
            copySecond = local.CopyInAsync([Path.Combine(source, "second.bin")], target, replace: false);
            Assert.True(enteredSecond.Wait(TimeSpan.FromSeconds(10), ct));

            Assert.Equal(2, local.Copies.Count);
            var second = local.Copies[1];
            Assert.Equal($"{L.Get("LocalCopyCancel")}: first.bin", first.CancelName);
            Assert.Equal($"{L.Get("LocalCopyCancel")}: second.bin", second.CancelName);
            Assert.Equal($"{L.Get("LocalCopyProgressName")}: first.bin", first.ProgressName);
            Assert.Equal($"{L.Get("LocalCopyProgressName")}: second.bin", second.ProgressName);

            local.CancelCopy(first);
            Assert.False(first.CanCancel);
            Assert.True(second.CanCancel);
            holdFirst.Set();

            Assert.False(await copyFirst.WaitAsync(TimeSpan.FromSeconds(10), ct));
            Assert.True(local.IsCopying);
            Assert.Same(second, Assert.Single(local.Copies));
            Assert.Equal(L.Get("LocalCopyCancel"), second.CancelName);
            Assert.False(File.Exists(Path.Combine(target, "first.bin")));

            holdSecond.Set();
            Assert.True(await copySecond.WaitAsync(TimeSpan.FromSeconds(10), ct));
        }
        finally
        {
            holdFirst.Set();
            holdSecond.Set();
            if (copyFirst is not null)
            {
                await copyFirst;
            }

            if (copySecond is not null)
            {
                await copySecond;
            }
        }

        Assert.False(local.IsCopying);
        Assert.Empty(local.Copies);
        Assert.Equal(100, local.CopyPercent);
        Assert.Null(local.Error);
        Assert.Equal(["second.bin"], Directory.GetFileSystemEntries(target).Select(Path.GetFileName));
        Assert.Equal(1_000_000, new FileInfo(Path.Combine(target, "second.bin")).Length);
    }

    // Zuerst Reflink (FICLONE): Gelingt er, wird nicht in Stücken gelesen und Rechte samt Zeiten bleiben erhalten; scheitert er mit
    // nicht unterstützt/EXDEV/EINVAL, greift der Rückfall auf Stücke; echte Fehler lassen das Alte stehen und räumen die Teil-Datei weg.
    [Fact]
    public async Task Copy_tries_reflink_first_and_preserves_mode_and_times_or_falls_back_to_chunks()
    {
        var (source, target) = (Path.Combine(_temp.Path, "source"), Path.Combine(_temp.Path, "target"));
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        var payload = new byte[600_000];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        var clonedSource = Path.Combine(source, "cloned.bin");
        var fallbackSource = Path.Combine(source, "fallback.bin");
        File.WriteAllBytes(clonedSource, payload);
        File.WriteAllBytes(fallbackSource, payload);
        var when = new DateTime(2020, 5, 17, 8, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(clonedSource, when);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(clonedSource, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }

        var local = Local();
        var cloneCalls = 0;
        var wrote = false;
        List<long> steps = [];
        local.CopyStepped = steps.Add;
        local.CopyWritten = _ => wrote = true;
        local.TryClone = (src, dst) =>
        {
            cloneCalls++;
            var data = new byte[RandomAccess.GetLength(src)];
            for (var offset = 0; offset < data.Length;)
            {
                var read = RandomAccess.Read(src, data.AsSpan(offset), offset);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            RandomAccess.Write(dst, data, 0);
            return true;
        };

        Assert.True(await local.CopyInAsync([clonedSource], target, replace: false), local.Error);
        Assert.Equal(1, cloneCalls);
        Assert.True(wrote);
        Assert.Equal([600_000L], steps);
        Assert.Equal(100, local.CopyPercent);
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(target, "cloned.bin")));
        Assert.Equal(when, File.GetLastWriteTimeUtc(Path.Combine(target, "cloned.bin")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(Path.Combine(target, "cloned.bin")));
        }

        // Rückfall auf Stücke, wenn Reflinks nicht unterstützt werden.
        steps.Clear();
        local.TryClone = (_, _) =>
        {
            cloneCalls++;
            return false;
        };
        Assert.True(await local.CopyInAsync([fallbackSource], target, replace: false), local.Error);
        Assert.Equal(2, cloneCalls);
        Assert.True(steps.Count > 2, $"steps: {steps.Count}");
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(target, "fallback.bin")));

        // Echter Fehler aus FICLONE: Das Alte bleibt, keine Teil-Datei bleibt liegen.
        var errSource = Path.Combine(source, "err.bin");
        var errTarget = Path.Combine(target, "err.bin");
        File.WriteAllText(errSource, "new");
        File.WriteAllText(errTarget, "keep");
        local.TryClone = (_, _) => throw new IOException("No space left on device");
        Assert.False(await local.CopyInAsync([errSource], target, replace: true));
        Assert.Equal("No space left on device", local.Error);
        Assert.Equal("keep", File.ReadAllText(errTarget));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(target), path => Path.GetFileName(path).StartsWith(LocalBrowserViewModel.CopyPrefix, StringComparison.Ordinal));

        // EOPNOTSUPP (95), EXDEV (18), EINVAL (22) führen zum Rückfall; ENOSPC (28) und EIO (5) bleiben Fehler.
        Assert.True(PosixFolders.IsCloneUnsupported(95));
        Assert.True(PosixFolders.IsCloneUnsupported(18));
        Assert.True(PosixFolders.IsCloneUnsupported(22));
        Assert.False(PosixFolders.IsCloneUnsupported(28));
        Assert.False(PosixFolders.IsCloneUnsupported(5));
    }

    // Echter Systemaufruf unter Linux: FICLONE klont auf einem Reflink-Dateisystem oder fällt auf EXDEV/EOPNOTSUPP sauber zurück.
    [Fact]
    public async Task On_linux_ficlone_either_clones_or_falls_back_cleanly()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "FICLONE gibt es nur unter Linux.");
        var (source, target) = (Path.Combine(_temp.Path, "source"), Path.Combine(_temp.Path, "target"));
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        var payload = new byte[500_000];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 31) & 0xFF);
        }

        var from = Path.Combine(source, "real.bin");
        File.WriteAllBytes(from, payload);
        var local = Local();

        Assert.True(await local.CopyInAsync([from], target, replace: false), local.Error);
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(target, "real.bin")));
        Assert.Equal(["real.bin"], Directory.GetFileSystemEntries(target).Select(Path.GetFileName));

        // Über zwei Dateisysteme hinweg liefert FICLONE EXDEV – TryCloneFile fällt ohne Ausnahme auf false zurück.
        if (Directory.Exists("/dev/shm") && FileIdentity.Of("/dev/shm", follow: true)?.Volume != FileIdentity.Of(_temp.Path, follow: true)?.Volume)
        {
            var other = Path.Combine("/dev/shm", "nexus-clone-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                using var src = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var dst = new FileStream(other, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                Assert.False(PosixFolders.TryCloneFile(src.SafeFileHandle, dst.SafeFileHandle));
            }
            finally
            {
                if (File.Exists(other))
                {
                    File.Delete(other);
                }
            }
        }
    }
}
