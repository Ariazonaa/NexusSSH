using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Bearbeiten, Vergleichen und Abgleichen im Dateibrowser, Ablegen aus dem Dateimanager und der Papierkorb der lokalen Spalte – über den
/// Beispieldaten, mit einem Editor, der nichts startet.
/// </summary>
public sealed class FileActionsTests
{
    private static WindowStage Connected(out SessionViewModel session)
    {
        var stage = new WindowStage(tabs: 1);
        session = stage.Connect(stage.Shell.Sessions[0]);
        stage.Run();
        _ = session.Files.NavigateToAsync(session.Profile.User == "root" ? "/root" : $"/home/{session.Profile.User}");
        stage.Run();
        return stage;
    }

    private static ListBox List(WindowStage stage, string pane = "SftpPane") => stage.Find<ListBox>("EntryList", pane);

    private static T In<T>(Control inside, string name) where T : Control
        => inside.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static void Press(WindowStage stage, Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
    }

    private static AppDialog? Dialog(WindowStage stage)
    {
        stage.Run();
        return stage.Test.Dialogs.Current;
    }

    private static void Pick(WindowStage stage, ListBox list, params string[] names)
    {
        list.Selection.Clear();
        foreach (var name in names)
        {
            var index = list.Items.OfType<object>().ToList().FindIndex(item => item is RemoteEntry entry && entry.Name == name || item is LocalEntry local && local.Name == name);
            list.Selection.Select(index);
        }

        stage.Run();
        list.ContainerFromIndex(list.Selection.SelectedIndex)!.Focus();
        stage.Run();
    }

    private static bool Until(WindowStage stage, Func<bool> done)
    {
        for (var tries = 0; tries < 500 && !done(); tries++)
        {
            stage.Run();
            Thread.Sleep(10);
        }

        return done();
    }

    // Was schiefging, wenn eine Wartezeit abläuft: der Dialog, das Protokoll der Shell und das der App.
    private static string Diag(WindowStage stage)
    {
        var log = Path.Combine(stage.Test.Folder.Path, "logs", "app.log");
        return $"dialog={stage.Test.Dialogs.Current?.GetType().Name ?? "-"} deletions={string.Join(',', stage.Shell.Transfers.Deletions.Select(row => row.State))} local={stage.Shell.Local.Error} files={stage.Shell.ActiveSession?.Files.Error} output={string.Join(" | ", stage.Shell.Output.TakeLast(5).Select(line => line.Text))} log={(File.Exists(log) ? File.ReadAllText(log) : "-")}";
    }

    // Ein Eintrag eines Menüs (auch in einem Untermenü) nach seiner Kennung.
    private static MenuItem Entry(IEnumerable<object?> items, string tag)
        => items.OfType<MenuItem>().SelectMany(item => (IEnumerable<MenuItem>)[item, .. item.Items.OfType<MenuItem>().SelectMany(child => (IEnumerable<MenuItem>)[child, .. child.Items.OfType<MenuItem>()])])
            .First(item => item.Tag as string == tag);

    private static void Choose(WindowStage stage, MenuItem item)
    {
        Assert.True(item.IsEnabled, AutomationProperties.GetName(item));
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        stage.Run();
    }

    private static MockTransferQueue Queue(WindowStage stage) => (MockTransferQueue)stage.Test.Backend.Transfers;

    // Lässt fertig werden, was gerade geholt wird – die Beispieldaten selbst rücken nicht vor.
    private static void FinishDownloads(WindowStage stage)
    {
        foreach (var item in Queue(stage).Items.Where(item => item is { Direction: TransferDirection.Download, IsFinished: false }).ToList())
        {
            Queue(stage).Complete(item.Id);
        }

        stage.Run();
    }

    // --- Bearbeiten ---

    [AvaloniaFact]
    public void Enter_on_a_file_fetches_it_for_the_editor_and_the_menu_calls_it_edit()
    {
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        Pick(stage, List(stage), "notes.txt");

        var open = Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.Open));
        Assert.StartsWith(L.Get("EditFile"), AutomationProperties.GetName(open), StringComparison.Ordinal);
        Assert.True(open.IsEnabled);

        stage.Key(Key.Enter);
        var (remote, folder) = Assert.Single(system.Downloads);
        Assert.EndsWith("/notes.txt", remote, StringComparison.Ordinal);
        Assert.StartsWith(Path.Combine(stage.Test.Folder.Path, "edit"), folder, StringComparison.Ordinal);

        // Ist sie da, bekommt sie der Editor – als Datei im eigenen Ordner, nie die Datei selbst dem System.
        FinishDownloads(stage);
        Assert.True(Until(stage, () => stage.Test.Editor.Launched.Count == 1));
        Assert.Equal(Path.Combine(folder, "notes.txt"), stage.Test.Editor.Launched[0]);

        // Ein Ordner wird weiter geöffnet.
        Pick(stage, List(stage), "scripts");
        Assert.StartsWith(L.Get("SftpOpen"), AutomationProperties.GetName(Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.Open))), StringComparison.Ordinal);
        stage.Key(Key.Enter);
        Assert.EndsWith("/scripts", session.Files.CurrentPath, StringComparison.Ordinal);
    }

    // --- Vergleichen ---

    [AvaloniaFact]
    public void Compare_without_a_program_says_what_is_missing_and_fetches_nothing()
    {
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        Pick(stage, List(stage), "notes.txt", ".bashrc");

        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, "CompareBoth"));

        var told = Assert.IsType<MessageDialog>(Dialog(stage));
        Assert.Contains(told.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == L.Get("LogCompareNoProgram"));
        Press(stage, In<Button>(told, "CancelButton"));
        Assert.Empty(system.Downloads);
        Assert.Empty(stage.Test.Editor.Compared);
    }

    [AvaloniaFact]
    public void Compare_fetches_both_files_and_hands_them_to_the_program()
    {
        using var stage = Connected(out _);
        stage.Shell.Settings.ComparePath = "meld";
        Pick(stage, List(stage), "notes.txt", ".bashrc");

        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, "CompareBoth"));
        Assert.True(Until(stage, () =>
        {
            FinishDownloads(stage);
            return stage.Test.Editor.Compared.Count == 1;
        }));

        var (left, right) = stage.Test.Editor.Compared[0];
        Assert.Equal(new[] { ".bashrc", "notes.txt" }, new[] { Path.GetFileName(left), Path.GetFileName(right) }.Order(StringComparer.Ordinal));
        Assert.StartsWith(Path.Combine(stage.Test.Folder.Path, "drops"), left, StringComparison.Ordinal);

        // Vormerken, dann mit der vorgemerkten vergleichen.
        Pick(stage, List(stage), "notes.txt");
        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, "CompareMark"));
        Assert.NotNull(stage.Shell.CompareMarked);
        Pick(stage, List(stage), ".bashrc");
        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, "CompareMarked"));
        Assert.True(Until(stage, () =>
        {
            FinishDownloads(stage);
            return stage.Test.Editor.Compared.Count == 2;
        }));
    }

    // --- Abgleich ---

    // Richtung, Vorschau, Bestätigung: Das Kästchen „löschen“ ist nie vorgewählt, und ohne es bleibt am Ziel alles stehen.
    [AvaloniaFact]
    public void Sync_asks_for_the_direction_shows_the_plan_and_deletes_nothing_unless_ticked()
    {
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        var local = Path.Combine(stage.Test.Folder.Path, "sync");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "fresh.txt"), "x");
        stage.Window.Files.PickFolder = (_, _) => Task.FromResult<string?>(local);
        // Ein Ordner ohne Verweise: Den Baum eines Verweises kennen die Beispieldaten nicht.
        _ = session.Files.NavigateToAsync(session.Files.CurrentPath + "/scripts");
        stage.Run();
        var home = session.Files.CurrentPath;
        Assert.EndsWith("/scripts", home, StringComparison.Ordinal);

        Choose(stage, Entry(stage.Window.Sftp.ContextMenuForTests().Items, nameof(FileAction.Sync)));
        var direction = Assert.IsType<FormDialog>(Dialog(stage));
        Assert.Equal("NexusSSH", direction.Title);
        Press(stage, In<Button>(direction, "FirstButton"));

        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is FormDialog plan && !ReferenceEquals(plan, direction)), Diag(stage));
        var preview = (FormDialog)stage.Test.Dialogs.Current!;
        var delete = In<CheckBox>(preview, "DeleteExtraBox");
        Assert.False(delete.IsChecked);
        Press(stage, In<Button>(preview, "FirstButton"));

        Assert.True(Until(stage, () => system.Uploads.Any(upload => upload.LocalPath == Path.Combine(local, "fresh.txt"))), Diag(stage));
        Assert.Contains(system.List(home), entry => entry.Name == "deploy.sh");
    }

    // --- Ablegen aus dem Dateimanager ---

    // Wie Avalonia unter X11 die Einträge aus text/uri-list baut (StorageProviderHelpers.TryCreateBclStorageItem aus Uri.LocalPath):
    // IStorageItem lässt sich nicht selbst bauen.
    private static IStorageItem Item(string path)
        => (IStorageItem)typeof(DataFormat).Assembly.GetType("Avalonia.Platform.Storage.FileIO.StorageProviderHelpers")!
            .GetMethod("TryCreateBclStorageItem")!.Invoke(null, [path])!;

    private static DragEventArgs Drag(WindowStage stage, Control target, RoutedEvent<DragEventArgs> kind, params string[] items)
    {
        var data = new DataTransfer();
        foreach (var item in items)
        {
            data.Add(DataTransferItem.CreateFile(Item(item)));
        }

        var e = new DragEventArgs(kind, data, target, new Point(10, 10), KeyModifiers.None) { DragEffects = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link };
        target.RaiseEvent(e);
        stage.Run();
        return e;
    }

    [AvaloniaFact]
    public void Files_dropped_from_a_file_manager_are_uploaded_into_the_shown_folder_after_the_questions()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Pfade dieses Rechners in text/uri-list gibt es so nur unter Linux.");
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        var file = Path.Combine(stage.Test.Folder.Path, "dropped file.txt");
        File.WriteAllText(file, "x");
        var list = List(stage);

        Assert.Equal(DragDropEffects.Copy, Drag(stage, list, DragDrop.DragOverEvent, file).DragEffects);
        Assert.Equal(DragDropEffects.Copy, Drag(stage, list, DragDrop.DropEvent, file).DragEffects);
        Assert.True(Until(stage, () => system.Uploads.Contains((file, session.Files.CurrentPath))));

        // Gibt es den Namen dort schon, wird gefragt; abgebrochen geht nichts los.
        var same = Path.Combine(stage.Test.Folder.Path, "notes.txt");
        File.WriteAllText(same, "y");
        Drag(stage, list, DragDrop.DropEvent, same);
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is not null));
        var asked = Assert.IsType<FormDialog>(Dialog(stage));
        Press(stage, In<Button>(asked, "CancelButton"));
        Assert.DoesNotContain(system.Uploads, upload => upload.LocalPath == same);
    }

    // Nur Dateien dieses Rechners: Steht auch nur ein anderer Eintrag dabei, wird nichts genommen, und das Protokoll sagt es.
    [AvaloniaFact]
    public void A_drop_with_anything_but_files_of_this_computer_takes_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Pfade dieses Rechners in text/uri-list gibt es so nur unter Linux.");
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        var file = Path.Combine(stage.Test.Folder.Path, "mine.txt");
        File.WriteAllText(file, "x");
        var uploads = system.Uploads.Count;

        var e = Drag(stage, List(stage), DragDrop.DropEvent, file, "/");

        Assert.Equal(DragDropEffects.None, e.DragEffects);
        stage.Run();
        Assert.Null(stage.Test.Dialogs.Current);
        Assert.Equal(uploads, system.Uploads.Count);
        Assert.Contains(stage.Shell.Output, entry => entry.Text == L.Get("DropRejected") && entry.Severity == LogSeverity.Warning);
    }

    // Eine Pipe aus dem Dateimanager: Avalonia macht aus ihr einen Eintrag wie aus einer Datei; genommen wird sie nicht – der Upload
    // bliebe beim Lesen für immer stehen –, und die Datei daneben auch nicht. Das zeigt sich erst nach dem Loslassen: Nachgesehen wird
    // abseits der Oberfläche.
    [AvaloniaFact]
    public void A_dropped_pipe_is_refused()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Pipes im Dateisystem gibt es so nur unter Linux.");
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        var pipe = Path.Combine(stage.Test.Folder.Path, "queue");
        using (var make = System.Diagnostics.Process.Start("mkfifo", [pipe])!)
        {
            make.WaitForExit();
        }

        var file = Path.Combine(stage.Test.Folder.Path, "beside.txt");
        File.WriteAllText(file, "x");
        var uploads = system.Uploads.Count;
        Drag(stage, List(stage), DragDrop.DropEvent, file, pipe);
        Assert.True(Until(stage, () => stage.Shell.Output.Any(entry => entry.Text == L.Get("DropRejected"))));
        stage.Run();
        Assert.Equal(uploads, system.Uploads.Count);
        Assert.Null(stage.Test.Dialogs.Current);
    }

    // Ob sich ein abgelegter Pfad übertragen lässt, sieht die App abseits der Oberfläche nach: Ein hängendes Netzlaufwerk hielte sonst
    // das Fenster an.
    [AvaloniaFact]
    public void Whether_dropped_files_can_be_sent_is_looked_up_away_from_the_window()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Pfade dieses Rechners in text/uri-list gibt es so nur unter Linux.");
        using var stage = Connected(out var session);
        var system = (MockRemoteFileSystem)session.Files.FileSystem!;
        var file = Path.Combine(stage.Test.Folder.Path, "slow.txt");
        File.WriteAllText(file, "x");
        using var hanging = new ManualResetEventSlim();
        bool? onWindow = null;
        stage.Window.Files.IsPlain = path =>
        {
            onWindow = Avalonia.Threading.Dispatcher.UIThread.CheckAccess();
            hanging.Wait(TimeSpan.FromSeconds(3));
            return NexusSSH.Core.Services.DroppedFiles.IsPlain(path);
        };

        Assert.Equal(DragDropEffects.Copy, Drag(stage, List(stage), DragDrop.DropEvent, file).DragEffects);
        Assert.True(Until(stage, () => onWindow is not null));
        Assert.False(onWindow);
        hanging.Set();
        Assert.True(Until(stage, () => system.Uploads.Contains((file, session.Files.CurrentPath))));
    }

    // Ein Eintrag mit fremdem Rechner (file://nas/…): Avalonia baut die Einträge aus Uri.LocalPath und nur für Pfade, die es hier gibt
    // – der Rechner geht dabei verloren, und ein Pfad, den es hier nicht gibt, kommt gar nicht erst an. Was dann noch geprüft wird
    // (DroppedFiles), ist die zweite Linie.
    [Fact]
    public void A_path_of_another_computer_does_not_arrive_from_avalonia()
    {
        // Unter Windows wäre \\nas\share ein Netzpfad, nach dem gesucht würde.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "text/uri-list aus dem Dateimanager gibt es so nur unter Linux.");
        var local = new Uri("file://nas/share/secret.txt").LocalPath;
        var item = typeof(DataFormat).Assembly.GetType("Avalonia.Platform.Storage.FileIO.StorageProviderHelpers")!
            .GetMethod("TryCreateBclStorageItem")!.Invoke(null, [local]);

        Assert.Null(item);
        Assert.Null(NexusSSH.Core.Services.DroppedFiles.Paths([new Uri("file://nas/share/secret.txt")]));
    }

    [AvaloniaFact]
    public void Files_dropped_on_the_local_column_are_copied_into_its_folder_and_existing_ones_ask_first()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Pfade dieses Rechners in text/uri-list gibt es so nur unter Linux.");
        using var stage = Connected(out _);
        var (source, target) = (Path.Combine(stage.Test.Folder.Path, "source"), Path.Combine(stage.Test.Folder.Path, "target"));
        Directory.CreateDirectory(Path.Combine(source, "folder"));
        File.WriteAllText(Path.Combine(source, "folder", "inner.txt"), "inner");
        File.WriteAllText(Path.Combine(source, "a.txt"), "new");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.txt"), "old");
        stage.Shell.Local.NavigateTo(target);
        stage.Shell.IsDualFiles = true;
        stage.Run();
        var list = List(stage, "LocalPane");

        Drag(stage, list, DragDrop.DropEvent, Path.Combine(source, "folder"), Path.Combine(source, "a.txt"));
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is not null));
        var asked = Assert.IsType<FormDialog>(Dialog(stage));
        Press(stage, In<Button>(asked, "SecondButton"));

        Assert.True(Until(stage, () => File.Exists(Path.Combine(target, "folder", "inner.txt"))));
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "a.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(source, "a.txt")));
    }

    // Solange die Kopie läuft, steht unten in der Spalte, wie weit sie ist, und „Abbrechen“; danach verschwindet beides, und wer auf dem
    // Knopf stand, steht in der Liste – nicht im Terminal.
    [AvaloniaFact]
    public void A_copy_into_the_local_column_shows_its_progress_and_can_be_cancelled()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Pfade dieses Rechners in text/uri-list gibt es so nur unter Linux.");
        using var stage = Connected(out _);
        var (source, target) = (Path.Combine(stage.Test.Folder.Path, "source"), Path.Combine(stage.Test.Folder.Path, "target"));
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        File.WriteAllBytes(Path.Combine(source, "big.bin"), new byte[4_000_000]);
        stage.Shell.Local.NavigateTo(target);
        stage.Shell.IsDualFiles = true;
        stage.Run();
        var local = stage.Window.Dual!.Local;
        using var hold = new ManualResetEventSlim();
        stage.Shell.Local.CopyStepped = _ => hold.Wait(TimeSpan.FromSeconds(10));
        Assert.False(In<Control>(local, "CopyBar").IsVisible);

        Drag(stage, List(stage, "LocalPane"), DragDrop.DropEvent, Path.Combine(source, "big.bin"));
        Assert.True(Until(stage, () => In<Control>(local, "CopyBar").IsEffectivelyVisible));
        var cancel = In<Button>(local, "CancelCopyButton");
        Assert.Equal(L.Get("LocalCopyCancel"), AutomationProperties.GetName(cancel));
        Assert.Equal(L.Get("LocalCopyProgressName"), AutomationProperties.GetName(In<ProgressBar>(local, "CopyProgress")));
        cancel.Focus();
        stage.Key(Key.Space);
        hold.Set();

        Assert.True(Until(stage, () => !stage.Shell.Local.IsCopying));
        stage.Run();
        Assert.False(In<Control>(local, "CopyBar").IsVisible);
        Assert.Empty(Directory.GetFileSystemEntries(target));
        Assert.True(List(stage, "LocalPane").IsKeyboardFocusWithin, $"focus: {stage.Focused}");
        Assert.False(stage.TerminalFocused);
    }

    // Zwei gleichzeitige lokale Kopien haben je ein eigenes „Abbrechen“: Eine abzubrechen lässt die andere weiterlaufen,
    // und der Fokus landet sowohl beim Abbrechen per Tastatur als auch beim normalen Ende einer Kopie wieder in der Liste.
    [AvaloniaFact]
    public void Two_copies_into_the_local_column_cancel_independently_and_keep_focus_in_the_list()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Pfade dieses Rechners in text/uri-list gibt es so nur unter Linux.");
        using var stage = Connected(out _);
        var (source, target) = (Path.Combine(stage.Test.Folder.Path, "source"), Path.Combine(stage.Test.Folder.Path, "target"));
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        File.WriteAllBytes(Path.Combine(source, "first.bin"), new byte[1_000_000]);
        File.WriteAllBytes(Path.Combine(source, "second.bin"), new byte[1_000_000]);
        stage.Shell.Local.NavigateTo(target);
        stage.Shell.IsDualFiles = true;
        stage.Run();
        var local = stage.Window.Dual!.Local;
        var ct = TestContext.Current.CancellationToken;
        using var enteredFirst = new ManualResetEventSlim();
        using var holdFirst = new ManualResetEventSlim();
        using var enteredSecond = new ManualResetEventSlim();
        using var holdSecond = new ManualResetEventSlim();

        try
        {
            stage.Shell.Local.CopyStepped = _ =>
            {
                enteredFirst.Set();
                holdFirst.Wait(TimeSpan.FromSeconds(10), ct);
            };
            Drag(stage, List(stage, "LocalPane"), DragDrop.DropEvent, Path.Combine(source, "first.bin"));
            Assert.True(Until(stage, () => enteredFirst.IsSet && stage.Shell.Local.Copies.Count == 1));

            stage.Shell.Local.CopyStepped = _ =>
            {
                enteredSecond.Set();
                holdSecond.Wait(TimeSpan.FromSeconds(10), ct);
            };
            Drag(stage, List(stage, "LocalPane"), DragDrop.DropEvent, Path.Combine(source, "second.bin"));
            Assert.True(Until(stage, () => enteredSecond.IsSet && stage.Shell.Local.Copies.Count == 2));
            stage.Run();

            var buttons = local.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "CancelCopyButton").ToList();
            Assert.Equal(2, buttons.Count);
            Assert.Equal($"{L.Get("LocalCopyCancel")}: first.bin", AutomationProperties.GetName(buttons[0]));
            Assert.Equal($"{L.Get("LocalCopyCancel")}: second.bin", AutomationProperties.GetName(buttons[1]));

            // Nur die erste Kopie per Tastatur abbrechen: Der Knopf wird sofort gesperrt, der Fokus geht in die Liste, und die zweite läuft weiter.
            buttons[0].Focus();
            stage.Key(Key.Space);
            Assert.False(buttons[0].IsEnabled);
            Assert.True(List(stage, "LocalPane").IsKeyboardFocusWithin, $"focus after cancel: {stage.Focused}");
            Assert.False(stage.TerminalFocused);

            holdFirst.Set();
            Assert.True(Until(stage, () => stage.Shell.Local.Copies.Count == 1));
            stage.Run();
            Assert.True(In<Control>(local, "CopyBar").IsEffectivelyVisible);
            Assert.False(File.Exists(Path.Combine(target, "first.bin")));
            Assert.True(List(stage, "LocalPane").IsKeyboardFocusWithin, $"focus after first removed: {stage.Focused}");

            // Auch wenn die zweite Kopie von selbst endet, während der Fokus auf ihrem „Abbrechen“ steht, geht er in die Liste zurück.
            var remaining = In<Button>(local, "CancelCopyButton");
            Assert.Equal(L.Get("LocalCopyCancel"), AutomationProperties.GetName(remaining));
            remaining.Focus();
            stage.Run();
            holdSecond.Set();

            Assert.True(Until(stage, () => !stage.Shell.Local.IsCopying));
            stage.Run();
            Assert.False(In<Control>(local, "CopyBar").IsVisible);
            Assert.Equal(["second.bin"], Directory.GetFileSystemEntries(target).Select(Path.GetFileName));
            Assert.Equal(1_000_000, new FileInfo(Path.Combine(target, "second.bin")).Length);
            Assert.True(List(stage, "LocalPane").IsKeyboardFocusWithin, $"focus after second done: {stage.Focused}");
            Assert.False(stage.TerminalFocused);
        }
        finally
        {
            holdFirst.Set();
            holdSecond.Set();
            Until(stage, () => !stage.Shell.Local.IsCopying);
        }
    }

    // --- Papierkorb ---

    private static (WindowStage Stage, string Folder, string Home) Local(Func<string, bool, ulong?>? device = null)
    {
        var stage = Connected(out _);
        var folder = Path.Combine(stage.Test.Folder.Path, "here");
        Directory.CreateDirectory(folder);
        var home = Path.Combine(stage.Test.Folder.Path, "data", "Trash");
        stage.Shell.Local.NavigateTo(folder);
        stage.Shell.IsDualFiles = true;
        stage.Run();
        stage.Window.Dual!.Local.Trash = new Trash(home, PosixFolders.User()!.Value, () => new DateTime(2026, 12, 2, 23, 5, 9), device);
        return (stage, folder, home);
    }

    [AvaloniaFact]
    public void Delete_moves_to_the_trash_after_asking_and_shift_delete_deletes_for_good()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Der Papierkorb nach freedesktop.org gibt es nur unter Linux.");
        var made = Local();
        using var stage = made.Stage;
        var (folder, home) = (made.Folder, made.Home);
        File.WriteAllText(Path.Combine(folder, "old notes.txt"), "keep me");
        File.WriteAllText(Path.Combine(folder, "gone.txt"), "x");
        stage.Shell.Local.Refresh();
        stage.Run();
        var list = List(stage, "LocalPane");

        Pick(stage, list, "old notes.txt");
        stage.Key(Key.Delete);
        var asked = Assert.IsType<MessageDialog>(Dialog(stage));
        Assert.Contains(asked.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == L.Get("LocalDeleteText"));
        Press(stage, In<Button>(asked, "ConfirmButton"));

        Assert.True(Until(stage, () => File.Exists(Path.Combine(home, "files", "old notes.txt"))));
        Assert.False(File.Exists(Path.Combine(folder, "old notes.txt")));
        Assert.Equal($"[Trash Info]\nPath={Trash.Encode(Path.Combine(folder, "old notes.txt"))}\nDeletionDate=2026-12-02T23:05:09\n", File.ReadAllText(Path.Combine(home, "info", "old notes.txt.trashinfo")));
        Assert.Contains("%20", File.ReadAllText(Path.Combine(home, "info", "old notes.txt.trashinfo")), StringComparison.Ordinal);

        Pick(stage, list, "gone.txt");
        stage.Key(Key.Delete, RawInputModifiers.Shift);
        asked = Assert.IsType<MessageDialog>(Dialog(stage));
        Assert.Contains(asked.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == L.Get("LocalDeleteForeverText"));
        Press(stage, In<Button>(asked, "ConfirmButton"));
        Assert.True(Until(stage, () => !File.Exists(Path.Combine(folder, "gone.txt"))), Diag(stage));
        Assert.False(File.Exists(Path.Combine(home, "files", "gone.txt")));
    }

    [Fact]
    public void The_trash_info_names_the_path_percent_encoded_and_the_local_time()
    {
        Assert.Equal("/home/a%20b/%C3%A4%25%0A.txt", Trash.Encode("/home/a b/ä%\n.txt"));
        Assert.Equal("[Trash Info]\nPath=x/y%3Bz\nDeletionDate=2026-01-02T03:04:05\n", Trash.InfoText("x/y;z", new DateTime(2026, 1, 2, 3, 4, 5)));
        Assert.Equal(Path.Combine("/data", "Trash"), Trash.HomeTrash("/data", "/home/u"));
        Assert.Equal(Path.Combine("/home/u", ".local", "share", "Trash"), Trash.HomeTrash("relative", "/home/u"));
    }

    // Auf einem anderen Dateisystem: der Ordner des Verwalters nur mit Sticky-Bit (darin einer je Benutzer), sonst .Trash-<uid> oben auf
    // dem Dateisystem; der Pfad steht relativ zu dessen oberstem Ordner. Ein vergebener Name bekommt eine Nummer, ein Verweis bleibt einer.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void On_another_drive_the_trash_is_at_its_top_and_a_name_that_is_taken_gets_a_number()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Der Papierkorb nach freedesktop.org gibt es nur unter Linux.");
        using var temp = new TempFolder();
        var (shared, own) = (Path.Combine(temp.Path, "shared"), Path.Combine(temp.Path, "own"));
        var user = PosixFolders.User()!.Value;
        ulong? On(string path, bool _)
            => path.StartsWith(shared, StringComparison.Ordinal) ? 2UL : path.StartsWith(own, StringComparison.Ordinal) ? 3UL : 1UL;
        var trash = new Trash(Path.Combine(temp.Path, "home", "Trash"), user, () => new DateTime(2026, 12, 2, 8, 0, 0), On);

        Directory.CreateDirectory(Path.Combine(shared, "sub"));
        Directory.CreateDirectory(Path.Combine(shared, ".Trash"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute | UnixFileMode.OtherRead | UnixFileMode.StickyBit);
        File.WriteAllText(Path.Combine(shared, "sub", "a.txt"), "1");
        File.WriteAllText(Path.Combine(shared, "a.txt"), "2");
        Directory.CreateDirectory(Path.Combine(own, ".Trash"));
        File.WriteAllText(Path.Combine(own, "target.txt"), "stays");
        File.CreateSymbolicLink(Path.Combine(own, "link"), Path.Combine(own, "target.txt"));

        var results = trash.Send([Path.Combine(shared, "sub", "a.txt"), Path.Combine(shared, "a.txt"), Path.Combine(own, "link")]);

        Assert.All(results, result => Assert.Equal(TrashResult.Trashed, result.Result));
        var mine = Path.Combine(shared, ".Trash", user.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("1", File.ReadAllText(Path.Combine(mine, "files", "a.txt")));
        Assert.Equal("2", File.ReadAllText(Path.Combine(mine, "files", "a.txt.2")));
        Assert.Contains("\nPath=sub/a.txt\n", File.ReadAllText(Path.Combine(mine, "info", "a.txt.trashinfo")), StringComparison.Ordinal);
        Assert.Contains("\nPath=a.txt\n", File.ReadAllText(Path.Combine(mine, "info", "a.txt.2.trashinfo")), StringComparison.Ordinal);

        // Ohne Sticky-Bit zählt der Ordner des Verwalters nicht.
        var ownTrash = Path.Combine(own, ".Trash-" + user);
        Assert.Equal(Path.Combine(own, "target.txt"), new FileInfo(Path.Combine(ownTrash, "files", "link")).LinkTarget);
        Assert.Equal("stays", File.ReadAllText(Path.Combine(own, "target.txt")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(own, ".Trash")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(ownTrash));
    }

    // Ist der Papierkorb ein Verweis (oder gehört er einem anderen), wird darin nichts angelegt – auch nicht files und info.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void A_trash_that_is_a_link_gets_nothing_created_inside()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Der Papierkorb nach freedesktop.org gibt es nur unter Linux.");
        using var temp = new TempFolder();
        var elsewhere = Path.Combine(temp.Path, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        var home = Path.Combine(temp.Path, "Trash");
        Directory.CreateSymbolicLink(home, elsewhere);
        var file = Path.Combine(temp.Path, "a.txt");
        File.WriteAllText(file, "x");

        var result = Assert.Single(new Trash(home, PosixFolders.User()!.Value, () => DateTime.Now, (_, _) => 1UL).Send([file]));

        Assert.Equal(TrashResult.NoTrash, result.Result);
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
        Assert.True(File.Exists(file));
    }

    // Ein Ordner, in dem der Papierkorb selbst liegt (wie ~/.local), kann nicht hinein: Das ist ein Fehler mit einem wahren Satz, kein
    // fehlender Papierkorb – sonst folgte die Frage nach endgültigem Löschen des ganzen Ordners.
    [Fact]
    public void A_folder_that_holds_the_trash_does_not_go_into_it()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Der Papierkorb nach freedesktop.org gibt es nur unter Linux.");
        using var temp = new TempFolder();
        var outer = Path.Combine(temp.Path, "local");
        var home = Path.Combine(outer, "share", "Trash");
        Directory.CreateDirectory(Path.Combine(outer, "share"));

        var result = Assert.Single(new Trash(home, PosixFolders.User()!.Value, () => DateTime.Now, (_, _) => 1UL).Send([outer]));

        Assert.Equal((TrashResult.Failed, L.Get("TrashInsideItself")), (result.Result, result.Problem));
        Assert.True(Directory.Exists(Path.Combine(outer, "share")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(home, "info")));
    }

    // Verrät die Geräte-Nummer ein anderes Dateisystem nicht (ein Bind-Mount), scheitert das Verschieben mit EXDEV: Das heißt „kein
    // Papierkorb“ (die zweite Frage), nicht „Fehler“ – und es bleibt keine .trashinfo liegen.
    [Fact]
    public void A_move_across_file_systems_means_no_trash()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Der Papierkorb nach freedesktop.org gibt es nur unter Linux.");
        Assert.SkipUnless(Directory.Exists("/dev/shm"), "Ohne /dev/shm gibt es hier kein zweites Dateisystem.");
        using var temp = new TempFolder();
        var other = Path.Combine("/dev/shm", "nexusssh-trash-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(other);
        try
        {
            Assert.SkipWhen(NexusSSH.Core.Services.FileIdentity.Of(other, true)?.Volume == NexusSSH.Core.Services.FileIdentity.Of(temp.Path, true)?.Volume, "/dev/shm liegt hier auf demselben Dateisystem.");
            var home = Path.Combine(other, "Trash");
            var file = Path.Combine(temp.Path, "a.txt");
            File.WriteAllText(file, "x");

            var result = Assert.Single(new Trash(home, PosixFolders.User()!.Value, () => DateTime.Now, (_, _) => 1UL).Send([file]));

            Assert.Equal(TrashResult.NoTrash, result.Result);
            Assert.True(File.Exists(file));
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(home, "info")));
        }
        finally
        {
            Directory.Delete(other, recursive: true);
        }
    }

    // Auf einem anderen Dateisystem ohne Papierkorb (und ohne die Möglichkeit, einen anzulegen): Es wird gesagt, und endgültig gelöscht
    // wird erst nach einer zweiten Frage.
    [AvaloniaFact]
    public void Without_a_trash_on_that_drive_it_says_so_and_deletes_only_when_asked_again()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Der Papierkorb nach freedesktop.org gibt es nur unter Linux.");
        string? mount = null;
        var made = Local((path, _) => mount is not null && (path == mount || path.StartsWith(mount + "/", StringComparison.Ordinal)) ? 2UL : 1UL);
        using var stage = made.Stage;
        var folder = mount = made.Folder;

        // Ein Ordner .Trash-<uid> lässt sich dort nicht anlegen: An seiner Stelle liegt eine Datei.
        File.WriteAllText(Path.Combine(folder, ".Trash-" + PosixFolders.User()), "in the way");
        File.WriteAllText(Path.Combine(folder, "stick.txt"), "x");
        stage.Shell.Local.Refresh();
        stage.Run();
        var list = List(stage, "LocalPane");
        Pick(stage, list, "stick.txt");

        stage.Key(Key.Delete);
        Press(stage, In<Button>(Assert.IsType<MessageDialog>(Dialog(stage)), "ConfirmButton"));
        Assert.True(Until(stage, () => stage.Test.Dialogs.Current is MessageDialog second && second.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == L.Get("LocalNoTrashText", "stick.txt"))));
        Assert.True(File.Exists(Path.Combine(folder, "stick.txt")));

        Press(stage, In<Button>(stage.Test.Dialogs.Current!, "ConfirmButton"));
        Assert.True(Until(stage, () => !File.Exists(Path.Combine(folder, "stick.txt"))), Diag(stage));
    }
}
