using System.Text;
using System.Text.Json;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Die Nachrichten auf dem Weg zur Seite, der Reihe nach: Der nächste Aufruf geht hinaus, wenn der vorige ausgeführt ist, und
/// nimmt alles mit, was bis dahin kam. Scheitert einer, weiß niemand, was davon ankam – dann geht nichts mehr hinaus, und es
/// wird gesagt. Alles auf dem Thread der Oberfläche.
/// </summary>
/// <param name="run">Führt etwas in der Seite aus; fertig, wenn es dort geschehen ist.</param>
/// <param name="failed">Das ging schief. Höchstens einmal, bis zum nächsten <see cref="Forget"/>.</param>
internal sealed class PageOutbox(Func<string, Task> run, Action<Exception> failed)
{
    /// <summary>So viel geht in einem Aufruf zur Seite; was mehr wartet, kommt mit dem nächsten.</summary>
    internal const int MaxBatch = 1024 * 1024;

    private readonly Queue<string> _waiting = new();
    private bool _sending;
    private bool _failed;
    private int _generation;

    public void Post(string json)
    {
        if (_failed)
        {
            return;
        }

        // Als Text: Der Aufruf enthält ihn, aber er ist kein Teil des Programms.
        _waiting.Enqueue("\"" + JsonEncodedText.Encode(json) + "\"");
        if (!_sending)
        {
            _ = SendAsync(_generation);
        }
    }

    /// <summary>Was wartet oder unterwegs ist, gehört zu einer Seite, die es nicht mehr gibt.</summary>
    public void Forget()
    {
        _generation++;
        (_sending, _failed) = (false, false);
        _waiting.Clear();
    }

    private async Task SendAsync(int generation)
    {
        _sending = true;
        try
        {
            while (generation == _generation && _waiting.Count > 0)
            {
                var script = new StringBuilder();
                while (_waiting.TryPeek(out var next) && (script.Length == 0 || script.Length + next.Length < MaxBatch))
                {
                    _waiting.Dequeue();
                    script.Append("nexusReceive(").Append(next).Append(");");
                }

                await run(script.Append('0').ToString());
            }
        }
        catch (Exception exception)
        {
            if (generation == _generation)
            {
                _failed = true;
                _waiting.Clear();
                failed(exception);
            }
        }
        finally
        {
            if (generation == _generation)
            {
                _sending = false;
            }
        }
    }
}
