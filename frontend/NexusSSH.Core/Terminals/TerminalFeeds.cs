using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Terminals;

/// <summary>
/// Je Sitzung der eine Hörer ihrer Ausgabe. Er bleibt, wenn ihr Terminal zwischen dem Hauptfenster und einem eigenen
/// Fenster umzieht – dort läuft eine zweite Seite, und unterwegs darf nichts verloren gehen. Deshalb gehört die
/// Sammlung nicht einem der <see cref="TerminalHostCore"/>, sondern der Shell, deren Sitzungen es sind: Jeder Wirt
/// dieser Shell benutzt dieselbe. Nur auf dem Thread der Oberfläche.
/// </summary>
public sealed class TerminalFeeds
{
    private readonly Dictionary<string, TerminalFeed> _feeds = new(StringComparer.Ordinal);

    // Die Shell legt die Sammlung an, bevor ein Wirt sie kennt – vor allen Wirten: Ein Umzug beginnt, bevor der eine die
    // Sitzung abgibt und der andere sie annimmt, gleich in welcher Reihenfolge die beiden davon hören.
    internal TerminalFeeds(ShellViewModel shell)
    {
        shell.DetachedChanged += session =>
        {
            if (_feeds.TryGetValue(session.Id, out var feed))
            {
                // Das ist der echte Umzug (der Benutzer löst den Tab oder holt ihn zurück); Absturz der Seite und geschlossene
                // Fenster beginnen ihr Aufheben im Wirt und halten die Sitzung nicht an.
                feed.BeginMove(pauseWhenHeld: true);
            }
        };
    }

    /// <summary>Der Hörer der Sitzung; beim ersten Mal entsteht er.</summary>
    internal TerminalFeed Of(SessionViewModel session)
    {
        if (!_feeds.TryGetValue(session.Id, out var feed))
        {
            _feeds[session.Id] = feed = new TerminalFeed(session.Terminal);
        }

        return feed;
    }

    /// <summary>Die Sitzung ist zu. <c>false</c>, wenn schon ein anderer Wirt sie vergessen hat.</summary>
    internal bool Remove(string id) => _feeds.Remove(id);
}
