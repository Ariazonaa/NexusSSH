using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Avalonia nimmt beim Start von GTK <c>WAYLAND_DISPLAY</c> weg (GTK soll X11 nehmen). Was die App danach startet – Browser, Editor –,
/// bekommt es zurück, sobald GTK läuft: nicht erst mit der ersten Terminal-Seite, vor der ein Dateidialog von GTK schon gelaufen sein
/// kann. Was ein Test an der Variable setzt, steht danach wieder so da.
/// </summary>
public sealed class WaylandTests : IDisposable
{
    private const string Name = "WAYLAND_DISPLAY";
    private const string Fake = "/proc/fake-display-to-prevent-wayland-initialization-by-gtk3";

    private readonly string? _before = Environment.GetEnvironmentVariable(Name);

    public void Dispose() => Environment.SetEnvironmentVariable(Name, _before);

    private static string? Display => Environment.GetEnvironmentVariable(Name);

    // So startet Avalonia GTK: erst die Variable verbiegen, dann GTK einrichten.
    private static Func<Task> Gtk(Task running) => () =>
    {
        Environment.SetEnvironmentVariable(Name, Fake);
        return running;
    };

    [Fact]
    public async Task Once_gtk_runs_the_display_is_back_for_the_programs_the_app_starts()
    {
        var gtk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var settled = Wayland.SettleAsync(Gtk(gtk.Task), "wayland-1");

        // Solange GTK sich einrichtet, braucht es den verbogenen Wert noch.
        Assert.Equal(Fake, Display);
        gtk.SetResult();
        await settled.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal("wayland-1", Display);
    }

    [Fact]
    public async Task Without_gtk_the_display_is_back_too()
    {
        await Wayland.SettleAsync(Gtk(Task.FromException(new InvalidOperationException("Unable to initialize GTK"))), "wayland-1")
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal("wayland-1", Display);
    }

    // Unter X11 ohne Wayland gab es keine Variable, und es gibt danach keine.
    [Fact]
    public async Task Where_there_was_none_there_is_none()
    {
        await Wayland.SettleAsync(Gtk(Task.CompletedTask), null).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Null(Display);
    }
}
