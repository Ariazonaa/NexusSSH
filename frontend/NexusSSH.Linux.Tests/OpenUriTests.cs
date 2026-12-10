using System.Diagnostics;
using System.Text;
using Avalonia.Headless.XUnit;
using NexusSSH.Linux.Interop;
using NexusSSH.Linux.Views;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Adressen öffnet das Portal des Desktops, sonst <c>xdg-open</c> – nie eine Shell, nur das Web. Und was der Desktop für einen zweiten
/// Start mitgibt, geht als Nachricht an den X-Server.
/// </summary>
public sealed class OpenUriTests
{
    private sealed class Opening
    {
        public List<string> Asked { get; } = [];

        public List<ProcessStartInfo> Started { get; } = [];

        public bool PortalTakes { get; set; } = true;

        public Task OpenAsync(string link)
            => OpenUri.OpenAsync(
                new Uri(link, UriKind.RelativeOrAbsolute),
                _ => { },
                uri =>
                {
                    Asked.Add(uri);
                    return Task.FromResult(PortalTakes);
                },
                Started.Add);
    }

    [Fact]
    public async Task The_portal_opens_a_web_address()
    {
        var opening = new Opening();

        await opening.OpenAsync("https://example.org/a b");

        Assert.Equal(["https://example.org/a%20b"], opening.Asked);
        Assert.Empty(opening.Started);
    }

    [Fact]
    public async Task Without_the_portal_xdg_open_gets_the_address_as_one_argument()
    {
        var opening = new Opening { PortalTakes = false };

        await opening.OpenAsync("https://example.org/$(id)");

        var start = Assert.Single(opening.Started);
        Assert.Equal("xdg-open", start.FileName);
        Assert.False(start.UseShellExecute);
        Assert.Equal(["https://example.org/$(id)"], start.ArgumentList);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("mailto:a@example.org")]
    [InlineData("ssh://example.org")]
    [InlineData("https://user:secret@example.org/")] // secretguard:allow – erfundener Link, den die App abweisen muss
    [InlineData("--help")]
    public async Task Nothing_but_the_web_reaches_the_portal_or_xdg_open(string link)
    {
        var opening = new Opening { PortalTakes = false };

        await opening.OpenAsync(link);

        Assert.Empty(opening.Asked);
        Assert.Empty(opening.Started);
    }

    // --- Was aus einer Anfrage an das Portal wird (nachgespielt) ---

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

    private static Task<bool> Await(Request request, TimeSpan patience)
        => OpenUri.AwaitAsync(request, Expected, patience).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

    // Ein Portal, das die Anfrage nicht annimmt (es hängt): Nach kurzer Zeit öffnet xdg-open. Nimmt es sie danach doch noch an, wird sie
    // geschlossen – sonst öffnete es die Adresse ein zweites Mal.
    [Fact]
    public async Task A_portal_that_does_not_take_the_request_in_time_gives_way_and_is_closed_when_it_takes_it_later()
    {
        var request = new Request();

        Assert.False(await Await(request, Short));

        request.Accept.SetResult(Expected);
        for (var tries = 0; tries < 200 && request.Closed.Count == 0; tries++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.Equal([Expected], request.Closed);
    }

    // Hat es sie angenommen, arbeitet es daran (oder der Benutzer wählt das Programm): Seine Antwort zählt, wann immer sie kommt, und
    // xdg-open öffnet die Adresse nicht noch einmal.
    [Theory]
    [InlineData(0u, true)]
    [InlineData(1u, true)]
    [InlineData(2u, false)]
    public async Task A_portal_that_took_the_request_is_waited_for_however_long_it_takes(uint code, bool handled)
    {
        var request = new Request();
        request.Accept.SetResult(Expected);
        var waiting = OpenUri.AwaitAsync(request, Expected, Short);
        await Task.Delay(Short * 4, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted, "the portal is still at it");

        request.Answer.SetResult((code, []));

        Assert.Equal(handled, await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Empty(request.Closed);
    }

    [Fact]
    public async Task A_portal_that_goes_while_it_is_at_it_gives_way()
    {
        var request = new Request();
        request.Accept.SetResult(Expected);
        var waiting = OpenUri.AwaitAsync(request, Expected, Short);

        request.Leave.SetResult();

        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    // Ein altes Portal kennt handle_token nicht: Es hat die Adresse genommen, seine Antwort kommt woanders an.
    [Fact]
    public async Task An_old_portal_that_answers_elsewhere_has_taken_the_address()
    {
        var request = new Request();
        request.Accept.SetResult("/org/freedesktop/portal/desktop/request/1_7/t42");

        Assert.True(await Await(request, Short));
        Assert.Empty(request.Closed);
    }

    [Fact]
    public async Task A_portal_that_refuses_gives_way()
    {
        var request = new Request();
        request.Accept.SetException(new InvalidOperationException("org.freedesktop.DBus.Error.ServiceUnknown"));

        Assert.False(await Await(request, TimeSpan.FromMinutes(5)));
        Assert.Empty(request.Closed);
    }

    // Antwortet das Portal nicht rechtzeitig auf das nebenwirkungsfreie Ping, wird OpenURI gar nicht erst gesendet –
    // so öffnet ein verspätet erwachendes Portal die Adresse nicht ein zweites Mal neben xdg-open.
    [Fact]
    public async Task A_slow_portal_is_never_sent_OpenURI_so_the_link_opens_only_once()
    {
        var slowPing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openCalled = false;
        var started = new List<ProcessStartInfo>();

        await OpenUri.OpenAsync(
            new Uri("https://example.org/once"),
            _ => { },
            _ => OpenUri.ProbeThenOpenAsync(
                () => slowPing.Task,
                () =>
                {
                    openCalled = true;
                    return Task.FromResult(true);
                },
                Short),
            started.Add);

        slowPing.SetResult();
        Assert.False(openCalled);
        Assert.Single(started);

        // Ein Fehler beim Ping sendet OpenURI ebenfalls nicht; antwortet es rechtzeitig, geht OpenURI durch.
        var failedPing = Task.FromException(new InvalidOperationException("org.freedesktop.DBus.Error.ServiceUnknown"));
        Assert.False(await OpenUri.ProbeThenOpenAsync(() => failedPing, () => { openCalled = true; return Task.FromResult(true); }, TimeSpan.FromMinutes(5)));
        Assert.False(openCalled);

        Assert.True(await OpenUri.ProbeThenOpenAsync(() => Task.CompletedTask, () => { openCalled = true; return Task.FromResult(true); }, Short));
        Assert.True(openCalled);
    }

    // Die Antwort des Portals (Request.Response): 0 geöffnet, 1 vom Benutzer abgebrochen – beides ist erledigt; 2 ein Fehler, dann xdg-open.
    [Theory]
    [InlineData(0u, true)]
    [InlineData(1u, true)]
    [InlineData(2u, false)]
    [InlineData(7u, false)]
    public void An_error_of_the_portal_falls_back(uint response, bool handled) => Assert.Equal(handled, OpenUri.Handled(response));

    [Fact]
    public void A_folder_of_the_app_opens_in_the_file_manager()
    {
        var start = OpenUri.FolderStart("/home/a/.local/share/NexusSSH/logs");

        Assert.Equal("xdg-open", start.FileName);
        Assert.Equal(["/home/a/.local/share/NexusSSH/logs"], start.ArgumentList);
        Assert.Empty(start.Arguments);
    }

    // „Protokoll der Transfers“ in der Palette: sein Ordner im Dateimanager, wie unter Windows im Explorer.
    [AvaloniaFact]
    public void The_transfer_log_shows_its_folder()
    {
        using var stage = new WindowStage(tabs: 0);
        var file = Path.Combine(stage.Test.Folder.Path, "logs", "transfers.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "time,server\n");
        stage.Shell.UseTransferLog(file);
        List<string> shown = [];
        stage.Window.OpenFolder = shown.Add;

        stage.Shell.RunCommand("transfers.log");

        Assert.Equal([Path.GetDirectoryName(file)!], shown);
        Assert.False(NotBuilt.Lacks("transfers.log"));
    }

    // --- Die Startanzeige des Desktops ---

    // GDK und die Programme, die GLib startet (WebKitWebProcess), lesen die Umgebung von libc, nicht die Kopie von .NET.
    [Fact]
    public void The_token_of_this_start_is_gone_for_native_code_too()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "libc gibt es nur unter Linux");
        try
        {
            NativeEnvironment.Set("DESKTOP_STARTUP_ID", "kwin-9_TIME5");
            NativeEnvironment.Set("XDG_ACTIVATION_TOKEN", "a1b2");
            Environment.SetEnvironmentVariable("DESKTOP_STARTUP_ID", "kwin-9_TIME5");
            Environment.SetEnvironmentVariable("XDG_ACTIVATION_TOKEN", "a1b2");

            Assert.Equal("kwin-9_TIME5", StartupNotice.Take());

            Assert.Null(NativeEnvironment.Get("DESKTOP_STARTUP_ID"));
            Assert.Null(NativeEnvironment.Get("XDG_ACTIVATION_TOKEN"));
            Assert.Null(Environment.GetEnvironmentVariable("DESKTOP_STARTUP_ID"));
        }
        finally
        {
            NativeEnvironment.Remove("DESKTOP_STARTUP_ID");
            NativeEnvironment.Remove("XDG_ACTIVATION_TOKEN");
        }
    }

    // Auch eine Meldung statt des Hauptfensters (läuft schon, Kern fehlt) beendet die Startanzeige, sobald sie steht.
    [AvaloniaFact]
    public void A_window_ends_the_startup_notice_once_it_is_open()
    {
        List<string> ended = [];
        var window = new Avalonia.Controls.Window();
        App.EndsStartup(window, "kwin-3", (_, token) => ended.Add(token));
        Assert.Empty(ended);

        window.Show();
        window.Close();
        Assert.Equal(["kwin-3"], ended);

        var without = new Avalonia.Controls.Window();
        App.EndsStartup(without, null, (_, token) => ended.Add(token));
        without.Show();
        without.Close();
        Assert.Single(ended);
    }

    [Fact]
    public void The_end_of_a_start_goes_out_in_pieces_of_twenty_bytes()
    {
        var pieces = StartupNotice.Pieces("remove: ID=gnome-shell/NexusSSH/2481-3-host_TIME123456");

        Assert.All(pieces, piece => Assert.Equal(20, piece.Length));
        var text = Encoding.ASCII.GetString([.. pieces.SelectMany(piece => piece)]);
        Assert.Equal("remove: ID=gnome-shell/NexusSSH/2481-3-host_TIME123456", text.TrimEnd('\0'));

        // Ein Nullbyte schließt die Nachricht ab – auch, wenn sie genau in die Stücke passt.
        Assert.EndsWith("\0", text, StringComparison.Ordinal);
        var exact = StartupNotice.Pieces(new string('x', 20));
        Assert.Equal(2, exact.Count);
        Assert.Equal(0, exact[1][0]);
    }

    [Theory]
    [InlineData("gnome-shell/NexusSSH/2481-3-host_TIME123456", 123456u)]
    [InlineData("kwin_TIME4294967295", 4294967295u)]
    [InlineData("a_TIME1_TIME77", 77u)]
    [InlineData("8f0c-1b2e-4c7a", null)]
    [InlineData("x_TIME", null)]
    [InlineData("x_TIME12a", null)]
    [InlineData("x_TIME4294967296", null)]
    [InlineData("x_TIME0", null)]
    public void The_time_of_the_click_comes_from_the_token(string token, uint? time) => Assert.Equal(time, StartupNotice.Time(token));
}
