using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Dateien wählen: erst das Portal, mit Frist, dann GTK – und immer nur ein Dialog. Das Portal ist nachgespielt (gesehen 2026-12-03 in
/// GNOME ohne seinen Teil fürs Portal: 45 s nichts, dann eine Ausnahme, und ein zweiter Klick öffnete später einen zweiten Dialog).
/// </summary>
public sealed class FilePicksTests
{
    // Pfade wie /tmp/a sind nur unter Linux welche dieses Rechners; unter Windows weist LocalPath sie zu Recht ab.
    private const string OnlyLinux = "Pfade wie /tmp/a gibt es nur unter Linux";

    private const string Expected = "/org/freedesktop/portal/desktop/request/1_7/nexusssh1";
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(50);

    private sealed class Request : IPortalRequest
    {
        public TaskCompletionSource<string> Accept { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<(uint Code, IReadOnlyList<string> Uris)> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Leave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Closed { get; } = [];

        public Task<string> Accepted => Accept.Task;

        public Task<(uint Code, IReadOnlyList<string> Uris)> Answered => Answer.Task;

        public Task Gone => Leave.Task;

        public void Close(string handle)
        {
            lock (Closed)
            {
                Closed.Add(handle);
            }
        }
    }

    [Fact]
    public async Task A_portal_that_does_not_take_the_request_in_time_gives_way_and_its_late_dialog_is_closed()
    {
        var request = new Request();

        var answer = await PortalFiles.AwaitAsync(request, Expected, Short, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.IsType<PortalAnswer.Failed>(answer);
        request.Accept.SetResult(Expected);
        await WaitAsync(() => request.Closed.Count == 1);
        Assert.Equal([Expected], request.Closed);
    }

    [Fact]
    public async Task A_portal_that_goes_while_it_is_asked_gives_way()
    {
        var request = new Request();
        request.Accept.SetResult(Expected);
        var waiting = PortalFiles.AwaitAsync(request, Expected, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        request.Leave.SetResult();

        Assert.IsType<PortalAnswer.Failed>(await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_portal_that_refuses_gives_way()
    {
        var request = new Request();
        request.Accept.SetException(new InvalidOperationException("org.freedesktop.DBus.Error.ServiceUnknown"));

        Assert.IsType<PortalAnswer.Failed>(await PortalFiles.AwaitAsync(request, Expected, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Empty(request.Closed);
    }

    [Theory]
    [InlineData(0u, "chosen")]
    [InlineData(1u, "cancelled")]
    [InlineData(2u, "failed")]
    public async Task What_the_portal_answers_counts_as_long_as_the_user_likes(uint code, string expected)
    {
        var request = new Request();
        request.Accept.SetResult(Expected);
        var waiting = PortalFiles.AwaitAsync(request, Expected, Short, TestContext.Current.CancellationToken);
        await Task.Delay(Short * 4, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted, "choosing takes as long as it takes");

        request.Answer.SetResult((code, ["file:///home/nx/a.txt"]));

        var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(expected, answer switch
        {
            PortalAnswer.Chosen { Uris: ["file:///home/nx/a.txt"] } => "chosen",
            PortalAnswer.Cancelled => "cancelled",
            _ => "failed",
        });
    }

    [Fact]
    public async Task An_old_portal_answering_elsewhere_gives_way_and_is_closed()
    {
        var request = new Request();
        request.Accept.SetResult("/org/freedesktop/portal/desktop/request/1_7/t42");

        Assert.IsType<PortalAnswer.Failed>(await PortalFiles.AwaitAsync(request, Expected, Short, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal(["/org/freedesktop/portal/desktop/request/1_7/t42"], request.Closed);
    }

    [Fact]
    public void The_request_names_what_is_wanted()
    {
        var open = PortalFiles.Options(new PickAsk(PickKind.Open, "Upload", Many: true, Filter: "Data", Patterns: ["*.json"], Folder: "/home/nx"), "t1");
        Assert.Equal("t1", open["handle_token"].GetString());
        Assert.True(open["multiple"].GetBool());
        Assert.False(open.ContainsKey("directory"));
        Assert.Equal("/home/nx\0"u8.ToArray(), open["current_folder"].GetArray<byte>());
        var filter = Assert.Single(open["filters"].GetArray<Tmds.DBus.Protocol.VariantValue>());
        Assert.Equal("Data", filter.GetItem(0).GetString());
        var pattern = Assert.Single(filter.GetItem(1).GetArray<Tmds.DBus.Protocol.VariantValue>());
        Assert.Equal((0u, "*.json"), (pattern.GetItem(0).GetUInt32(), pattern.GetItem(1).GetString()));

        var folder = PortalFiles.Options(new PickAsk(PickKind.Folder, "Folder"), "t2");
        Assert.True(folder["directory"].GetBool());

        var save = PortalFiles.Options(new PickAsk(PickKind.Save, "Export", Name: "nexusssh.json"), "t3");
        Assert.Equal("nexusssh.json", save["current_name"].GetString());
        Assert.False(save.ContainsKey("multiple"));
    }

    private sealed class Picks
    {
        public int Portal { get; set; }

        public int Gtk { get; set; }

        public TaskCompletionSource<PortalAnswer> PortalAnswers { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<IReadOnlyList<string?>> GtkAnswers { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FilePicks.Chooser Chooser { get; }

        public bool GivenUp { get; private set; }

        // Wie das Portal: Wer aufgibt, bekommt „versagt“ (die Anfrage ist dann geschlossen).
        public Picks() => Chooser = new FilePicks.Chooser((_, _, giveUp) =>
        {
            Portal++;
            _ = giveUp.Register(() =>
            {
                GivenUp = true;
                PortalAnswers.TrySetResult(new PortalAnswer.Failed());
            });
            return PortalAnswers.Task;
        });

        public Task<IReadOnlyList<string>> PickAsync(PickKind kind = PickKind.Open) => Chooser.PickAsync(new PickAsk(kind, "Upload"), "x11:1", () =>
        {
            Gtk++;
            return GtkAnswers.Task;
        });
    }

    // Ein Portal, das die Anfrage annimmt und nie einen Dialog zeigt (sein Teil für den Desktop hängt, der Name bleibt): Ein weiterer Klick
    // schließt die Anfrage und wählt über GTK – sonst ließe sich in diesem Lauf keine Datei mehr wählen.
    [Fact]
    public async Task A_second_click_while_the_portal_keeps_the_request_gives_it_up_and_GTK_chooses()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var picks = new Picks();
        var first = picks.PickAsync();
        await WaitAsync(() => picks.Portal == 1);

        var second = picks.PickAsync();

        Assert.Empty(await first.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.True(picks.GivenUp);
        await WaitAsync(() => picks.Gtk == 1);
        Assert.Empty(await picks.PickAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        picks.GtkAnswers.SetResult(["/tmp/a"]);
        Assert.Equal(["/tmp/a"], await second.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal((1, 1), (picks.Portal, picks.Gtk));
    }

    [Fact]
    public async Task Given_up_after_it_was_taken_the_request_is_closed()
    {
        var request = new Request();
        request.Accept.SetResult(Expected);
        using var giveUp = new CancellationTokenSource();
        var waiting = PortalFiles.AwaitAsync(request, Expected, TimeSpan.FromMinutes(5), giveUp.Token);
        await Task.Delay(Short, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);

        await giveUp.CancelAsync();

        Assert.IsType<PortalAnswer.Failed>(await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal([Expected], request.Closed);
    }

    [Fact]
    public async Task A_second_click_while_the_dialog_of_GTK_is_open_opens_nothing_and_afterwards_one_can_choose_again()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var picks = new Picks();
        picks.PortalAnswers.SetResult(new PortalAnswer.Failed());
        var first = picks.PickAsync();
        await WaitAsync(() => picks.Gtk == 1);

        Assert.Empty(await picks.PickAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal(1, picks.Gtk);

        picks.GtkAnswers.SetResult(["/tmp/b"]);
        Assert.Equal(["/tmp/b"], await first.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal(["/tmp/b"], await picks.PickAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal((1, 2), (picks.Portal, picks.Gtk));
    }

    [Fact]
    public async Task Cancelled_in_the_portal_is_not_asked_again_in_GTK()
    {
        var picks = new Picks();
        picks.PortalAnswers.SetResult(new PortalAnswer.Cancelled());

        Assert.Empty(await picks.PickAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal((1, 0), (picks.Portal, picks.Gtk));
    }

    [Fact]
    public async Task Only_paths_of_this_computer_come_back()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var picks = new Picks();
        picks.PortalAnswers.SetResult(new PortalAnswer.Chosen(["file:///tmp/a", "sftp://host/etc/passwd", "file:///tmp/b%0Ac", "file://server/share/x", "relative"]));

        Assert.Equal(["/tmp/a"], await picks.PickAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void The_dialog_of_GTK_is_what_Avalonia_offers_itself() => Assert.False(Program.PlatformOptions().UseDBusFilePicker);

    [Fact]
    public void A_saved_name_without_extension_gets_one_but_never_overwrites_a_file_nobody_asked_about()
    {
        var folder = Directory.CreateTempSubdirectory("nexusssh-save-").FullName;
        try
        {
            var export = Path.Combine(folder, "export");
            Assert.Equal(export + ".json", FilePicks.WithExtension(export, ".json"));
            Assert.Equal(export + ".txt", FilePicks.WithExtension(export + ".txt", ".json"));

            File.WriteAllText(export + ".json", "{}");
            Assert.Equal(export, FilePicks.WithExtension(export, ".json"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task WaitAsync(Func<bool> holds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!holds())
        {
            Assert.True(DateTime.UtcNow < until, "did not happen");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
}
