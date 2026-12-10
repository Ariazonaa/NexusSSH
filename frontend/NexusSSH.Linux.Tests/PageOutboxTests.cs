using System.Text.Json;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Tests;

/// <summary>Die Nachrichten auf dem Weg zur Seite, ohne eine Seite.</summary>
public sealed class PageOutboxTests
{
    private readonly List<string> _scripts = [];
    private readonly List<Exception> _failed = [];
    private readonly Queue<TaskCompletionSource> _runs = new();
    private readonly PageOutbox _outbox;

    public PageOutboxTests() => _outbox = new PageOutbox(
        script =>
        {
            _scripts.Add(script);
            var run = new TaskCompletionSource();
            _runs.Enqueue(run);
            return run.Task;
        },
        _failed.Add);

    private static string Call(string json) => $"nexusReceive(\"{JsonEncodedText.Encode(json)}\");";

    // Was die Seite liest, ist wieder das, was hinausging; ein Anführungszeichen beendet den Text nicht.
    [Theory]
    [InlineData("""{"a":"b"}""")]
    [InlineData("\");alert(1);//")]
    [InlineData("\\\");alert(1);//\u2028\u2029\n</script>")]
    public void A_message_is_a_text_and_never_part_of_the_program(string json)
    {
        _outbox.Post(json);

        var script = Assert.Single(_scripts);
        Assert.StartsWith("nexusReceive(\"", script, StringComparison.Ordinal);
        Assert.EndsWith("\");0", script, StringComparison.Ordinal);
        var text = script["nexusReceive(".Length..^");0".Length];
        Assert.Equal(json, JsonSerializer.Deserialize<string>(text));
        Assert.DoesNotContain('"', text[1..^1]);
        Assert.DoesNotContain('<', text);
    }

    [Fact]
    public void The_next_call_waits_for_the_one_before_and_takes_everything_along()
    {
        foreach (var message in (string[])["1", "2", "3"])
        {
            _outbox.Post(message);
        }

        Assert.Equal([Call("1") + "0"], _scripts);
        _runs.Dequeue().SetResult();
        Assert.Equal([Call("1") + "0", Call("2") + Call("3") + "0"], _scripts);

        _runs.Dequeue().SetResult();
        _outbox.Post("4");
        Assert.Equal(Call("4") + "0", _scripts[^1]);
        Assert.Empty(_failed);
    }

    [Fact]
    public void What_is_too_much_for_one_call_comes_with_the_next()
    {
        var big = new string('x', PageOutbox.MaxBatch);
        _outbox.Post("first");
        _outbox.Post("small");
        _outbox.Post(big);
        _outbox.Post("last");

        _runs.Dequeue().SetResult();
        Assert.Equal(Call("small") + "0", _scripts[^1]);
        _runs.Dequeue().SetResult();
        Assert.Equal(Call(big) + "0", _scripts[^1]);
        _runs.Dequeue().SetResult();
        Assert.Equal(Call("last") + "0", _scripts[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_call_that_fails_is_said_once_and_nothing_goes_out_any_more(bool first)
    {
        _outbox.Post("1");
        _outbox.Post("2");
        if (!first)
        {
            _runs.Dequeue().SetResult();
        }

        var sent = _scripts.Count;
        var exception = new InvalidOperationException();
        _runs.Dequeue().SetException(exception);
        _outbox.Post("3");

        Assert.Equal([exception], _failed);
        Assert.Equal(sent, _scripts.Count);
    }

    [Fact]
    public void A_call_that_fails_at_once_is_said_too()
    {
        List<Exception> failed = [];
        var outbox = new PageOutbox(_ => throw new InvalidOperationException(), failed.Add);
        outbox.Post("1");
        Assert.Single(failed);
    }

    // Die Seite lädt neu: Was mit der alten noch schiefgeht, geht die neue nichts an.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_is_still_underway_to_the_page_before_does_not_matter(bool fails)
    {
        _outbox.Post("old 1");
        _outbox.Post("old 2");
        _outbox.Forget();
        _outbox.Post("new 1");
        _outbox.Post("new 2");
        Assert.Equal([Call("old 1") + "0", Call("new 1") + "0"], _scripts);

        var old = _runs.Dequeue();
        if (fails)
        {
            old.SetException(new InvalidOperationException());
        }
        else
        {
            old.SetResult();
        }

        Assert.Empty(_failed);
        Assert.Equal(2, _scripts.Count);
        _runs.Dequeue().SetResult();
        Assert.Equal(Call("new 2") + "0", _scripts[^1]);
    }

    [Fact]
    public void After_a_failure_the_next_page_gets_its_messages()
    {
        _outbox.Post("1");
        _runs.Dequeue().SetException(new InvalidOperationException());
        _outbox.Forget();
        _outbox.Post("2");

        Assert.Equal(Call("2") + "0", _scripts[^1]);
        _runs.Dequeue().SetException(new InvalidOperationException());
        Assert.Equal(2, _failed.Count);
    }
}
