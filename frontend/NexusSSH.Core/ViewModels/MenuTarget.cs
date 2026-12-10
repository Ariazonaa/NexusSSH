using NexusSSH.Core.Localization;

namespace NexusSSH.Core.ViewModels;

/// <summary>
/// Wofür ein Menü aufging: für die Sitzung, die dabei aktiv war. Bis jemand einen Eintrag wählt, kann ein Server sie beendet
/// haben (<c>exit</c>) und eine andere aktiv sein – die hat niemand gemeint. Nur auf dem Thread der Oberfläche.
/// </summary>
public sealed class MenuTarget(ShellViewModel shell)
{
    // Nur schwach: Wer ein Ziel behält (eine Ansicht bis zum nächsten Menü), hält damit keine Sitzung fest, die geschlossen ist.
    private readonly WeakReference<SessionViewModel>? _session = shell.ActiveSession is { } active ? new(active) : null;

    private SessionViewModel? Session => _session is not null && _session.TryGetTarget(out var session) ? session : null;

    /// <summary>
    /// Ob die Sitzung noch die ist, deren Inhalt zu sehen ist – für Menüs, deren Einträge mit dem arbeiten, was gerade
    /// dasteht (die gewählten Dateien, der angezeigte Ordner).
    /// </summary>
    public bool IsShown => _session is null ? shell.ActiveSession is null : shell.ActiveSession is { } active && ReferenceEquals(active, Session);

    /// <summary>
    /// Ob ein Eintrag zu spät kommt: Die Sitzung ist nicht mehr die, deren Inhalt zu sehen ist (<see cref="IsShown"/>). Dann
    /// steht es im Protokoll – geschehen ist nichts.
    /// </summary>
    public bool IsTooLate()
    {
        if (IsShown)
        {
            return false;
        }

        shell.Log(L.Get("MenuTooLate", Name), LogSeverity.Warning);
        return true;
    }

    /// <summary>Wie der Tab hieß, für den es aufging – gesäubert, sein Titel kann vom Server stammen.</summary>
    internal string Name => Format.Visible(Session?.Title ?? string.Empty);

    /// <summary>
    /// Macht die Sitzung wieder aktiv und führt es aus. <c>false</c>, wenn es sie nicht mehr gibt: Dann geschieht nichts. Gab
    /// es beim Öffnen keine, betrifft es auch keine.
    /// </summary>
    public bool Run(Action action)
    {
        if (_session is not null)
        {
            if (Session is not { } session || !shell.Sessions.Contains(session))
            {
                return false;
            }

            shell.ActiveSession = session;
        }

        action();
        return true;
    }

    /// <summary>Führt einen Befehl für sie aus. <c>false</c>, wenn es sie nicht mehr gibt oder er für sie nicht geht.</summary>
    public bool RunCommand(string id)
    {
        var done = false;
        Run(() => done = shell.RunCommand(id));
        return done;
    }
}
