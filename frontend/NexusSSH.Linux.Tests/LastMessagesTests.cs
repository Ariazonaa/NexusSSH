using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>Das Ende der App wartet, bis von der Terminal-Seite nichts mehr kommt – aber nicht auf ewig.</summary>
public sealed class LastMessagesTests
{
    [AvaloniaFact]
    public void Without_a_page_nothing_is_waited_for() => Assert.True(LastMessages.WaitAsync().IsCompletedSuccessfully);

    [AvaloniaFact]
    public async Task What_the_page_still_said_is_handled_before_it_is_over()
    {
        List<string> order = [];
        var settled = new TaskCompletionSource();
        Dispatcher.UIThread.Post(() => order.Add("closing"));
        var waiting = LastMessages.WaitAsync(() =>
        {
            order.Add("asked");
            return settled.Task;
        });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["closing", "asked"], order);
        Assert.False(waiting.IsCompleted);

        // GTK war gerade fertig; davor gab es diese Meldung noch weiter.
        Dispatcher.UIThread.Post(() => order.Add("message"));
        settled.SetResult();
        await waiting;

        Assert.Equal(["closing", "asked", "message"], order);
    }

    // Was dabei auch schiefgeht: Das Fenster ist zu, und der Prozess endet.
    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task The_app_ends_whatever_goes_wrong(bool closing, bool waiting)
    {
        List<string> order = [];
        List<Exception> errors = [];

        await App.EndAsync(() => Do("close", closing), () => Do("wait", waiting), errors.Add, () => order.Add("end"));

        Assert.Equal(["close", "wait", "end"], order);
        Assert.Equal((closing ? 1 : 0) + (waiting ? 1 : 0), errors.Count);

        Task Do(string what, bool fails)
        {
            order.Add(what);
            return fails ? throw new InvalidOperationException(what) : Task.CompletedTask;
        }
    }

    [AvaloniaFact]
    public async Task A_gtk_that_hangs_or_is_missing_holds_nothing_up()
    {
        await LastMessages.WaitAsync(() => throw new DllNotFoundException());
        await LastMessages.WaitAsync(() => Task.FromException(new TimeoutException()));

        Assert.InRange(LastMessages.Longest, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(3));
    }
}
