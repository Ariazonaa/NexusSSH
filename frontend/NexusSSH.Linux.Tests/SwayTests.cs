using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>Was sway dazu sagt, wer vorn ist. Ohne Antwort gilt, was X sagt.</summary>
public sealed class SwayTests
{
    private const int Mine = 80;

    // sway gibt es nur unter Linux. Unter Windows verbindet ein Socket ohne Blockieren anders, und gefragt wird dort nie.
    private const string OnlyLinux = "sway und seinen Socket gibt es nur unter Linux";

    private static string Tree(string focused) => $$"""
        {"type":"root","focused":false,"nodes":[{"type":"output","focused":false,"nodes":[
          {"type":"workspace","focused":false,"nodes":[{"type":"con","focused":false,"pid":7,"nodes":[],"floating_nodes":[]}],
           "floating_nodes":[{{focused}}]}]}]}
        """;

    [Theory]
    [InlineData("""{"type":"floating_con","focused":true,"pid":80,"window":4194319,"nodes":[]}""", false)]
    [InlineData("""{"type":"con","focused":true,"pid":81,"window":null,"nodes":[]}""", true)]
    [InlineData("""{"type":"workspace","focused":true,"nodes":[]}""", true)]
    [InlineData("""{"type":"con","focused":false,"pid":80,"nodes":[]}""", true)]
    [InlineData("""{"type":"con","focused":false,"nodes":[{"type":"con","focused":true,"pid":80}]}""", false)]
    public void The_focused_window_decides(string focused, bool elsewhere)
        => Assert.Equal(elsewhere, Sway.IsElsewhereIn(Encoding.UTF8.GetBytes(Tree(focused)), Mine));

    [Theory]
    [InlineData("i3-ipc", true)]
    [InlineData("foobar", false)]
    public void It_is_asked_over_its_socket(string magic, bool elsewhere)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var body = Encoding.UTF8.GetBytes(Tree("""{"type":"con","focused":true,"pid":81}"""));
        Assert.Equal(elsewhere, Ask(Answer(magic, body.Length, body), out var request));
        Assert.Equal("i3-ipc"u8.ToArray(), request[..6]);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(6)));
        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(10)));
    }

    [Fact]
    public void An_answer_that_is_none_says_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        Assert.False(Ask([], out _));
        Assert.False(Ask(Answer("i3-ipc", 100, "{}"u8.ToArray()), out _));
        Assert.False(Ask(Answer("i3-ipc", 2, "xx"u8.ToArray()), out _));
        Assert.False(Ask(Answer("i3-ipc", 2, "[]"u8.ToArray()), out _));
        Assert.False(Ask(Answer("i3-ipc", int.MaxValue, "{}"u8.ToArray()), out _));
        Assert.False(Ask(Answer("i3-ipc", -1, "{}"u8.ToArray()), out _));
    }

    [Fact]
    public void Without_sway_nothing_is_asked()
    {
        var sway = new Sway();
        Assert.False(sway.IsElsewhere(null, Mine));
        Assert.False(sway.IsElsewhere("", Mine));
        Assert.False(sway.IsElsewhere(Path.Combine(Path.GetTempPath(), "nexusssh-no-sway"), Mine));
        Assert.False(sway.IsElsewhere(new string('x', 400), Mine));
    }

    // Ein sway, das hängt oder tröpfelt, hält die Oberfläche einmal kurz auf und dann eine Weile gar nicht.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_compositor_that_does_not_answer_is_asked_once_in_a_while(bool drips, bool coarse)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        var path = Path.Combine(Path.GetTempPath(), "nx-" + Guid.NewGuid().ToString("N")[..8]);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(8);
        var asked = 0;
        using var end = new CancellationTokenSource();
        var server = new TaskCompletionSource();
        new Thread(() =>
        {
            Serve();
            server.SetResult();
        }).Start();
        void Serve()
        {
            while (!end.IsCancellationRequested)
            {
                if (!listener.Poll(20_000, SelectMode.SelectRead))
                {
                    continue;
                }

                asked++;
                using var client = listener.Accept();
                var answer = Answer("i3-ipc", 4000, new byte[4000]);
                for (var i = 0; i < 40 && !end.IsCancellationRequested; i++)
                {
                    Thread.Sleep(50);
                    if (drips)
                    {
                        try
                        {
                            client.Send(answer.AsSpan(i, 1));
                        }
                        catch (SocketException)
                        {
                            break;
                        }
                    }
                }
            }
        }

        try
        {
            var time = new Clock();
            // Eine Uhr, die nachgeht (wie die grobe von TickCount64): Ist die Geduld abgelaufen, zeigt sie weniger an – die Frage ruht trotzdem.
            var origin = Environment.TickCount64;
            var sway = new Sway(time, coarse ? () => origin + ((Environment.TickCount64 - origin) * 9 / 10) : null);
            var started = Environment.TickCount64;
            Assert.False(sway.IsElsewhere(path, Mine));
            Assert.InRange(Environment.TickCount64 - started, 0, 900);

            started = Environment.TickCount64;
            for (var i = 0; i < 50; i++)
            {
                Assert.False(sway.IsElsewhere(path, Mine));
            }

            // In der Ruhepause fragt niemand: Der Server zählt keine weitere Verbindung. Die Uhr misst nur noch, dass nichts hängt –
            // eine knappe Grenze (150 ms) riss auf einem ausgelasteten Rechner, ohne dass gefragt worden wäre.
            Assert.InRange(Environment.TickCount64 - started, 0, 5000);
            Assert.False(SpinWait.SpinUntil(() => Volatile.Read(ref asked) > 1, 300), $"{asked} Verbindungen");
            time.Now += TimeSpan.FromSeconds(30);
            Assert.False(sway.IsElsewhere(path, Mine));
            SpinWait.SpinUntil(() => asked == 2, 5000);
            Assert.Equal(2, asked);
        }
        finally
        {
            end.Cancel();
            await server.Task;
            File.Delete(path);
        }
    }

    private static byte[] Answer(string magic, int length, byte[] body)
    {
        var header = new byte[14];
        Encoding.ASCII.GetBytes(magic).CopyTo(header, 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(6), length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(10), 4);
        return [.. header, .. body];
    }

    private static bool Ask(byte[] answer, out byte[] request)
    {
        var path = Path.Combine(Path.GetTempPath(), "nx-" + Guid.NewGuid().ToString("N")[..8]);
        var got = new byte[14];
        try
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            var server = Task.Run(() =>
            {
                using var client = listener.Accept();
                for (var have = 0; have < got.Length;)
                {
                    have += client.Receive(got.AsSpan(have));
                }

                client.Send(answer);
            });
            var elsewhere = new Sway().IsElsewhere(path, Mine);
            Assert.True(server.Wait(TimeSpan.FromSeconds(10)));
            request = got;
            return elsewhere;
        }
        finally
        {
            File.Delete(path);
        }
    }
}
