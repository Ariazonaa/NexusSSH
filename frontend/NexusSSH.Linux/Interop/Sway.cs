using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Fragt sway, wer vorn ist. Über X ist das dort nicht zu sehen, sobald das Terminal den Fokus hatte: wlroots (0.18) hält dann dessen
/// Fenster für das mit dem Fokus, und geht der Benutzer in ein Programm ohne X oder auf eine andere Arbeitsfläche, nimmt es ihn dem
/// Fenster der App nicht weg – für X ist sie weiter vorn.
/// </summary>
internal sealed class Sway(TimeProvider time, Func<long>? ticks = null)
{
    private const string Magic = "i3-ipc";
    private const int HeaderLength = 14;
    private const int GetTree = 4;
    private const int MaxReply = 8 * 1024 * 1024;

    // Die ganze Antwort, nicht jedes Stück davon: Antwortet sway nicht, steht ohnehin alles, und die Oberfläche wartet nicht lange.
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(200);

    // Danach wird eine Weile nicht mehr gefragt, sonst hielte jede Taste die Oberfläche so lange auf.
    private static readonly TimeSpan Rest = TimeSpan.FromSeconds(5);

    // Die Uhr für die Geduld (Millisekunden); die Tests geben eine, die nachgeht.
    private readonly Func<long> _ticks = ticks ?? (() => Environment.TickCount64);

    private long? _silent;

    public Sway()
        : this(TimeProvider.System)
    {
    }

    /// <summary>
    /// Ob der Desktop sway ist. sway zeichnet über jedes gekachelte Fenster seine Leiste, auch über eines, das keine will
    /// (<c>_MOTIF_WM_HINTS</c> gilt dort nur für schwebende).
    /// </summary>
    public static bool IsDesktop(Func<string, string?> environment)
        => !string.IsNullOrEmpty(environment("SWAYSOCK"))
            || (environment("XDG_CURRENT_DESKTOP") ?? string.Empty).Split(':').Contains("sway", StringComparer.OrdinalIgnoreCase);

    /// <summary>Ob etwas anderes vorn ist als dieses Programm; <c>false</c>, wenn es nicht zu erfahren ist.</summary>
    /// <param name="socket">Der Socket von sway (<c>SWAYSOCK</c>).</param>
    public bool IsElsewhere(string? socket, int pid)
    {
        if (string.IsNullOrEmpty(socket) || (_silent is { } since && time.GetElapsedTime(since) < Rest))
        {
            return false;
        }

        _silent = null;
        var began = _ticks();
        try
        {
            using var connection = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { Blocking = false };
            connection.Connect(new UnixDomainSocketEndPoint(socket));
            connection.Send(Request());
            var header = Receive(connection, HeaderLength, began);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(Magic.Length));
            return header.AsSpan().StartsWith("i3-ipc"u8) && length is > 0 and <= MaxReply && IsElsewhereIn(Receive(connection, length, began), pid);
        }
        catch (Exception e) when (e is SocketException or IOException or ArgumentException or JsonException or InvalidOperationException or TimeoutException)
        {
            // Lief die Geduld ab, ruht die Frage – gleich, was die Uhr danach sagt: TickCount64 geht unter Linux grob (einige ms), und
            // gleich nach einem abgelaufenen Poll las sie manchmal noch weniger als die Geduld; dann wurde sofort wieder gefragt.
            if (e is TimeoutException || _ticks() - began >= Patience.TotalMilliseconds)
            {
                _silent = time.GetTimestamp();
            }

            return false;
        }
    }

    /// <summary>Ob im Baum von sway ein anderer den Fokus hat. Hat ihn niemand (gesperrt, leere Arbeitsfläche), ist es auch nicht dieses Programm.</summary>
    public static bool IsElsewhereIn(ReadOnlyMemory<byte> tree, int pid)
    {
        using var document = JsonDocument.Parse(tree, new JsonDocumentOptions { MaxDepth = 512 });
        var open = new Stack<JsonElement>([document.RootElement]);
        while (open.TryPop(out var node))
        {
            if (node.TryGetProperty("focused", out var focused) && focused.ValueKind == JsonValueKind.True)
            {
                return !(node.TryGetProperty("pid", out var owner) && owner.TryGetInt32(out var id) && id == pid);
            }

            foreach (var name in (ReadOnlySpan<string>)["nodes", "floating_nodes"])
            {
                if (node.TryGetProperty(name, out var children))
                {
                    foreach (var child in children.EnumerateArray())
                    {
                        open.Push(child);
                    }
                }
            }
        }

        return true;
    }

    private static byte[] Request()
    {
        var request = new byte[HeaderLength];
        "i3-ipc"u8.CopyTo(request);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(Magic.Length + sizeof(int)), GetTree);
        return request;
    }

    private byte[] Receive(Socket connection, int length, long began)
    {
        var bytes = new byte[length];
        for (var have = 0; have < length;)
        {
            var left = Patience - TimeSpan.FromMilliseconds(_ticks() - began);
            if (left <= TimeSpan.Zero || !connection.Poll(left, SelectMode.SelectRead))
            {
                throw new TimeoutException();
            }

            var got = connection.Receive(bytes.AsSpan(have));
            have += got > 0 ? got : throw new IOException();
        }

        return bytes;
    }
}
