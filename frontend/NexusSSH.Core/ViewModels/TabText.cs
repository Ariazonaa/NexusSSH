using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.ViewModels;

/// <summary>Wie der Punkt am Reiter aussieht.</summary>
public enum TabDot
{
    Offline,
    Busy,
    Online,
}

/// <summary>
/// Was ein Reiter sagt, als Text: Punkt, Glocke und Farbe am Reiter sieht nur, wer sie sieht. Der Titel kann vom Server
/// stammen und ist von der Sitzung schon gesäubert.
/// </summary>
public static class TabText
{
    /// <summary>
    /// Für eine Sprachausgabe: Titel, Zustand und alles, was am Reiter nur ein Zeichen ist. Von einem selbsttätigen Versuch nur die
    /// Nummer: Die Sekunden bis dahin wären jede Sekunde ein neuer Name.
    /// </summary>
    public static string Name(SessionViewModel session)
        => string.Join(", ", (IEnumerable<string>)[session.Title, .. Facts(session, session.RetryText.Length > 0 ? L.Get("TabRetryNow", session.Attempt) : string.Empty)]);

    /// <summary>Der Hinweis unter der Maus: Adresse, Zustand, Zeichen.</summary>
    public static string Tip(SessionViewModel session) => string.Join(" · ", (IEnumerable<string>)[session.Profile.Address, .. Facts(session, session.RetryText)]);

    public static TabDot Dot(SessionViewModel session)
        => session.State == ConnectionState.Connected ? TabDot.Online
            : session.IsBusy || session.RetryText.Length > 0 ? TabDot.Busy
            : TabDot.Offline;

    /// <summary>Was davon sich ändert, wenn sich diese Eigenschaft der Sitzung ändert.</summary>
    public static bool DependsOn(string? property) => property is
        nameof(SessionViewModel.Title) or nameof(SessionViewModel.State) or nameof(SessionViewModel.StateLabel) or nameof(SessionViewModel.RetryText)
        or nameof(SessionViewModel.IsPinned) or nameof(SessionViewModel.IsSplit) or nameof(SessionViewModel.IsDetached)
        or nameof(SessionViewModel.HasBell) or nameof(SessionViewModel.HasActivity) or nameof(SessionViewModel.ShowsActivity)
        or nameof(SessionViewModel.HasSilence) or nameof(SessionViewModel.WatchesSilence) or nameof(SessionViewModel.IsLogging)
        or nameof(SessionViewModel.IsMcpActive) or nameof(SessionViewModel.IsMosh);

    // Ein selbsttätiger Versuch steht vor dem Zustand: „getrennt“ sagte weniger.
    private static IEnumerable<string> Facts(SessionViewModel session, string retry)
    {
        string?[] facts =
        [
            retry.Length > 0 ? retry : session.StateLabel,
            session.IsPinned ? L.Get("TabPinned") : null,
            session.Profile.IsLocal ? L.Get("TabLocal") : null,
            session.IsSplit ? L.Get("TabSplit") : null,
            session.IsDetached ? L.Get("TabDetached") : null,
            session.HasBell ? L.Get("TabBell") : null,
            session.ShowsActivity ? L.Get("TabActivity") : null,
            session.HasSilence ? L.Get("TabSilence") : null,
            session.WatchesSilence ? L.Get("TabWatchesSilence") : null,
            session.IsLogging ? L.Get("TabLogging") : null,
            session.IsMcpActive ? L.Get("McpTabTip") : null,
            session.IsMosh ? L.Get("TabMosh") : null,
        ];
        return facts.OfType<string>().Where(fact => fact.Length > 0);
    }
}
