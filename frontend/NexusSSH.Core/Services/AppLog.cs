namespace NexusSSH.Core.Services;

/// <summary>
/// Das Protokoll unerwarteter Ausnahmen (<c>logs/app.log</c>): Zeitpunkt und Ausnahme, sonst nichts – nie, was getippt
/// wurde, und kein Geheimnis. Von jedem Thread aus aufrufbar. Dieselbe steht dort höchstens einmal in der Sekunde: Was bei
/// jeder Meldung einer Seite wirft, füllte sonst die Platte.
/// </summary>
public sealed class AppLog(string file, TimeProvider? time = null)
{
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    // So viele verschiedene merkt es sich.
    private const int MaxRemembered = 100;

    private readonly Lock _gate = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, (long Written, int Left)> _last = [];

    /// <summary>Wie viele Ausnahmen bisher kamen – auch die, die sich nicht schreiben ließen.</summary>
    public int Count { get; private set; }

    internal int Remembered => _last.Count;

    public void Write(Exception exception)
    {
        lock (_gate)
        {
            Count++;
            if (!IsDue(exception, out var left))
            {
                return;
            }

            try
            {
                // Kommt der Eintrag vor allem anderen, entsteht hier auch der Datenordner.
                if (Path.GetDirectoryName(file) is { Length: > 0 } folder)
                {
                    DataFolder.Create(folder);
                }

                using var stream = DataFolder.Append(file);
                using var writer = new StreamWriter(stream);
                writer.Write($"{DateTimeOffset.Now:O} {exception}{(left > 0 ? $" (and {left} times before)" : string.Empty)}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Wenn nicht einmal das Protokoll schreibbar ist, bleibt nichts zu tun.
            }
        }
    }

    // Dieselbe ist, was an derselben Stelle wirft, auch mit einem anderen Text (eine Zahl, eine Zeile darin); ohne Stelle zählt er.
    private bool IsDue(Exception exception, out int left)
    {
        var key = $"{exception.GetType()} {exception.StackTrace ?? exception.Message}";
        var now = _time.GetTimestamp();
        if (_last.TryGetValue(key, out var last) && _time.GetElapsedTime(last.Written, now) < Pause)
        {
            _last[key] = (last.Written, last.Left + 1);
            left = 0;
            return false;
        }

        if (last.Written == 0 && _last.Count >= MaxRemembered)
        {
            _last.Clear();
        }

        left = last.Left;
        _last[key] = (now, 0);
        return true;
    }
}
