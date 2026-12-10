using System.Text;
using NexusSSH.Core.Terminals;

namespace NexusSSH.Core.Tests;

/// <summary>Flusskontrolle zwischen Sitzung und Terminal (<c>docs/architecture.md</c> §10).</summary>
public sealed class TerminalOutputPumpTests
{
    private readonly List<(string Id, byte[] Data)> _posted = [];
    private readonly List<(string Id, bool Paused)> _flow = [];
    private readonly Queue<Action> _scheduled = new();
    private readonly TerminalOutputPump _pump;

    public TerminalOutputPumpTests()
    {
        _pump = new TerminalOutputPump(
            (id, data) => _posted.Add((id, data.ToArray())),
            _scheduled.Enqueue,
            (id, paused) => _flow.Add((id, paused)));
    }

    // Der „UI-Thread“ des Tests: alles ausführen, was sich angesammelt hat.
    private void RunUi()
    {
        while (_scheduled.TryDequeue(out var action))
        {
            action();
        }
    }

    private void Add(string id, string text) => _pump.Add(id, Encoding.UTF8.GetBytes(text));

    private string TakeBack(string id) => Encoding.UTF8.GetString(_pump.TakeBack(id));

    private void Send(string text)
    {
        Add("a", text);
        RunUi();
    }

    // Was die Seite nie bestätigte, kommt nach ihrem Ende zurück – und nur das.
    [Theory]
    [InlineData("acknowledged")]
    [InlineData("moved")]
    [InlineData("reloaded")]
    [InlineData("closed")]
    public void What_is_settled_is_not_taken_back(string how)
    {
        Send("settled");
        switch (how)
        {
            case "acknowledged":
                _pump.Acknowledge("a", 7);
                break;
            case "moved":
                Assert.Empty(_pump.Take("a"));
                _pump.Remove("a");
                break;
            case "reloaded":
                _pump.Reset();
                break;
            default:
                _pump.Remove("a");
                break;
        }

        Assert.Equal("", TakeBack("a"));

        // Und es zählt nicht als einmal zurückgenommen.
        Send("sent");
        Add("a", " waits");
        Assert.Equal("sent waits", TakeBack("a"));
        Assert.Equal("", TakeBack("a"));
        Assert.Equal(0, _pump.Backlog("a"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_session_that_moved_or_closed_starts_anew(bool closed)
    {
        Send("one");
        Assert.Equal("one", TakeBack("a"));
        if (closed)
        {
            _pump.Remove("a");
        }
        else
        {
            _pump.Take("a");
        }

        Send("two");
        Assert.Equal("two", TakeBack("a"));
    }

    [Fact]
    public void What_was_on_the_page_before_a_move_is_acknowledged_before_what_came_after()
    {
        Send("before");
        Add("a", " waits");
        Assert.Equal(" waits", Encoding.UTF8.GetString(_pump.Take("a")));
        Send("after");

        // Die Seite zeichnet noch, was sie vor dem Umzug bekam – samt dem, was dabei zurückkam.
        _pump.Acknowledge("a", 7);
        _pump.Acknowledge("a", 5);
        Assert.Equal(5, _pump.Backlog("a"));
        _pump.Acknowledge("a", 2);
        Assert.Equal("ter", TakeBack("a"));
    }

    [Fact]
    public void A_page_that_is_lost_after_the_move_back_gives_back_what_was_before_too()
    {
        Send("shown ");
        _pump.Acknowledge("a", 6);
        Send("before ");
        Add("a", "waits ");
        Assert.Equal("waits ", Encoding.UTF8.GetString(_pump.Take("a")));
        Send("after ");
        Add("a", "new ");
        _pump.Acknowledge("a", 3);

        Assert.Equal("ore waits after new ", TakeBack("a"));
        Assert.Equal(0, _pump.Backlog("a"));

        // Einmal: Was die nächste Seite davon auch nicht bestätigt, kommt kein drittes Mal – auch nicht über einen Umzug.
        Send("ore waits after new ");
        _pump.Take("a");
        Assert.Equal("", TakeBack("a"));
    }

    [Theory]
    [InlineData("reloaded")]
    [InlineData("closed")]
    [InlineData("lost")]
    public void A_page_that_forgot_what_was_before_acknowledges_only_what_came_after(string how)
    {
        Send("before");
        _pump.Take("a");
        switch (how)
        {
            case "reloaded":
                _pump.Reset();
                break;
            case "closed":
                _pump.Remove("a");
                break;
            default:
                TakeBack("a");
                break;
        }

        Send("after");
        _pump.Acknowledge("a", 5);
        Assert.Equal(0, _pump.Backlog("a"));
    }

    [Fact]
    public void Blocks_between_two_ui_turns_become_one_message_per_session()
    {
        Add("a", "one ");
        Add("b", "other");
        Add("a", "two");

        Assert.Empty(_posted);
        Assert.Single(_scheduled);

        RunUi();

        Assert.Equal(2, _posted.Count);
        Assert.Equal("one two", Encoding.UTF8.GetString(_posted.Single(block => block.Id == "a").Data));
        Assert.Equal("other", Encoding.UTF8.GetString(_posted.Single(block => block.Id == "b").Data));
        Assert.Empty(_flow);
    }

    [Fact]
    public void Output_after_a_flush_is_scheduled_again()
    {
        Add("a", "1");
        RunUi();
        Add("a", "2");
        RunUi();

        Assert.Equal(["1", "2"], _posted.Select(block => Encoding.UTF8.GetString(block.Data)));
    }

    [Fact]
    public void A_large_block_is_cut_into_chunks_without_losing_a_byte()
    {
        var data = new byte[(TerminalOutputPump.MaxChunk * 2) + 10];
        Random.Shared.NextBytes(data);

        _pump.Add("a", data);
        RunUi();

        Assert.Equal(3, _posted.Count);
        Assert.All(_posted, block => Assert.True(block.Data.Length <= TerminalOutputPump.MaxChunk));
        Assert.Equal(data, _posted.SelectMany(block => block.Data).ToArray());
    }

    [Fact]
    public void A_session_is_paused_when_the_terminal_falls_behind_and_resumed_when_it_caught_up()
    {
        _pump.Add("a", new byte[TerminalOutputPump.HighWater]);
        RunUi();
        Assert.Empty(_flow);

        _pump.Add("a", new byte[1]);
        RunUi();
        Assert.Equal([("a", true)], _flow);

        // Mehr Ausgabe hält nicht noch einmal an.
        _pump.Add("a", new byte[100]);
        RunUi();
        Assert.Single(_flow);

        // Erst unter der unteren Marke geht es weiter – nicht schon bei der ersten Bestätigung.
        _pump.Acknowledge("a", 101);
        Assert.Single(_flow);
        _pump.Acknowledge("a", TerminalOutputPump.HighWater - TerminalOutputPump.LowWater);
        Assert.Single(_flow);
        _pump.Acknowledge("a", 1);
        Assert.Equal([("a", true), ("a", false)], _flow);

        // … und nur einmal.
        _pump.Acknowledge("a", 1000);
        Assert.Equal(2, _flow.Count);
    }

    [Fact]
    public void One_flooding_session_does_not_pause_the_others()
    {
        _pump.Add("flood", new byte[TerminalOutputPump.HighWater + 1]);
        Add("quiet", "hello");
        RunUi();

        Assert.Equal([("flood", true)], _flow);
    }

    [Fact]
    public void Acknowledgements_nobody_asked_for_do_no_harm()
    {
        _pump.Acknowledge("unknown", 5000);
        _pump.Acknowledge("unknown", -3);

        Add("a", "x");
        RunUi();
        _pump.Acknowledge("a", int.MaxValue);
        _pump.Acknowledge("a", int.MaxValue);

        // Zu viel Bestätigtes wird nicht gutgeschrieben: Die Marke gilt danach wie am Anfang.
        _pump.Add("a", new byte[TerminalOutputPump.HighWater + 1]);
        RunUi();
        Assert.Equal([("a", true)], _flow);
    }

    [Fact]
    public void A_closed_session_drops_what_was_waiting()
    {
        Add("a", "lost");
        _pump.Remove("a");
        RunUi();

        Assert.Empty(_posted);
    }

    [Fact]
    public void A_reloaded_page_releases_every_paused_session()
    {
        _pump.Add("a", new byte[TerminalOutputPump.HighWater + 1]);
        _pump.Add("b", new byte[TerminalOutputPump.HighWater + 1]);
        RunUi();
        Assert.Equal(2, _flow.Count);

        _pump.Reset();

        Assert.Equal([("a", false), ("b", false)], _flow.Skip(2).OrderBy(entry => entry.Id));

        // Die Zählung beginnt neu: Bis zur oberen Marke läuft wieder alles durch.
        _pump.Add("a", new byte[TerminalOutputPump.HighWater]);
        RunUi();
        Assert.Equal(4, _flow.Count);
    }

    [Fact]
    public async Task Output_from_many_threads_arrives_complete()
    {
        const int Writers = 8;
        const int Blocks = 500;
        await Task.WhenAll(Enumerable.Range(0, Writers).Select(writer => Task.Run(() =>
        {
            for (var block = 0; block < Blocks; block++)
            {
                _pump.Add($"s{writer}", [(byte)writer]);
            }
        })));
        RunUi();

        for (var writer = 0; writer < Writers; writer++)
        {
            var bytes = _posted.Where(block => block.Id == $"s{writer}").SelectMany(block => block.Data).ToArray();
            Assert.Equal(Blocks, bytes.Length);
            Assert.All(bytes, value => Assert.Equal(writer, value));
        }
    }
}
