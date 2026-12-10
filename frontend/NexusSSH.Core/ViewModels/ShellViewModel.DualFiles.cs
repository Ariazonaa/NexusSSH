using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.ViewModels;

// „Zwei Spalten“: links ein Ordner dieses Rechners, rechts der Dateibrowser des Servers – in voller Breite, an der
// Stelle des Terminals (das darunter weiterläuft). Eine Ansicht zum Ein- und Ausschalten, kein eigener Tab: Sie
// gilt für die aktive Sitzung, und die schmale Dateileiste links ist währenddessen weg.
public sealed partial class ShellViewModel
{
    private LocalBrowserViewModel? _local;

    /// <summary>Der lokale Ordner der Ansicht „Zwei Spalten“ – einer für alle Sitzungen; er entsteht beim ersten Gebrauch.</summary>
    public LocalBrowserViewModel Local => _local ??= NewLocal();

    /// <summary>Ob die Ansicht „Zwei Spalten“ eingeschaltet ist. Zu sehen ist sie nur mit einer aktiven Sitzung.</summary>
    public bool IsDualFiles
    {
        get => Settings.DualFiles;
        set
        {
            if (value != Settings.DualFiles)
            {
                Settings.DualFiles = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowsDualFiles));
                OnPropertyChanged(nameof(ShowsTerminal));
                OnPropertyChanged(nameof(ShowsDetachedNote));
                OnPropertyChanged(nameof(ShowsFiles));
            }
        }
    }

    /// <summary>
    /// Die Ansicht „Zwei Spalten“ ist zu sehen: eingeschaltet und mit einer aktiven Sitzung – die eines lokalen
    /// Terminals hat keinen Server für die rechte Spalte, dort bleibt das Terminal.
    /// </summary>
    public bool ShowsDualFiles => IsDualFiles && HasActiveSession && !IsLocalActive;

    /// <summary>Das Terminal ist zu sehen: Es gibt eine aktive Sitzung, und die zwei Spalten liegen nicht darüber.</summary>
    public bool ShowsTerminal => HasActiveSession && !ShowsDualFiles;

    /// <summary>
    /// Lädt lokale Dateien und Ordner in das Verzeichnis, das der Dateibrowser zeigte, als jemand es wollte. Ob dort
    /// etwas überschrieben würde, fragt die Oberfläche vorher (<see cref="SftpBrowserViewModel.ExistingNames"/>); gibt es
    /// die Verbindung danach nicht mehr, geschieht nichts – schon gar nicht mit der Sitzung, die dann aktiv ist.
    /// </summary>
    public bool UploadFromLocal(FilesPlace place, IEnumerable<LocalEntry> entries, ExistingRule rule = ExistingRule.Overwrite, IReadOnlyList<string>? exclude = null)
    {
        var paths = entries.Where(entry => !entry.IsDrive).Select(entry => entry.FullPath).ToList();
        if (paths.Count == 0 || !IsStill(place))
        {
            return false;
        }

        place.Files.Upload(paths, rule, exclude, place);
        return true;
    }

    /// <summary>
    /// Lädt Einträge des Servers in einen lokalen Ordner – den, nach dem gefragt wurde, auch wenn die linke Spalte unterdessen
    /// einen anderen zeigt. <paramref name="place"/> wie beim Hochladen.
    /// </summary>
    public bool DownloadToLocal(FilesPlace place, string folder, IEnumerable<RemoteEntry> entries, ExistingRule rule = ExistingRule.Overwrite, IReadOnlyList<string>? exclude = null)
    {
        var wanted = entries.Where(entry => entry.IsTransferable).ToList();
        if (wanted.Count == 0 || folder == LocalBrowserViewModel.Computer || !IsStill(place))
        {
            return false;
        }

        place.Files.Download(wanted, folder, rule, exclude, place);
        return true;
    }

    /// <summary>
    /// Ob auf dem gemerkten Ordner noch gehandelt werden darf: Seine Verbindung steht, und der Tab ist offen. Sonst steht es im
    /// Protokoll – wer danach gefragt wurde, erfährt so, dass nichts geschah (<see cref="GoneText"/>).
    /// </summary>
    public bool IsStill(FilesPlace place)
    {
        if (place.IsConnected && SessionOf(place) is not null)
        {
            return true;
        }

        Log(GoneText(place), LogSeverity.Warning);
        return false;
    }

    /// <summary>Der Satz, wenn es die Verbindung eines gemerkten Ordners nicht mehr gibt.</summary>
    public static string GoneText(FilesPlace place) => L.Get("FilesPlaceGone", NameOf(place), Format.Visible(place.Path));

    /// <summary>Wie der Server eines gemerkten Ordners heißt.</summary>
    public static string NameOf(FilesPlace place) => Format.Visible(place.Files.Profile?.Name ?? string.Empty);

    private SessionViewModel? SessionOf(FilesPlace place) => Sessions.FirstOrDefault(session => ReferenceEquals(session.Files, place.Files));

    /// <summary>
    /// Die Ausschlüsse als Text für die Einstellungen: ein Muster je Zeile. Was kein Muster sein kann, fällt beim
    /// Setzen weg (<see cref="ExcludePatternsRejected"/> nennt es vorher).
    /// </summary>
    public string ExcludePatternsText
    {
        get => string.Join('\n', Settings.ExcludePatterns);
        set
        {
            var patterns = TransferExcludes.Parse(value);
            if (!patterns.SequenceEqual(Settings.ExcludePatterns))
            {
                Settings.ExcludePatterns = patterns;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Die Ausschlüsse, wie sie für den nächsten Transfer gelten.</summary>
    public TransferExcludes ExcludeRules => new(Settings.ExcludePatterns);

    /// <summary>Welche Zeilen eines Textes keine Muster sind – ein Satz für unter dem Feld; leer, wenn alle gelten.</summary>
    public static string ExcludePatternsRejected(string? text)
        => TransferExcludes.Rejected(text) is { Count: > 0 } rejected ? L.Get("ExcludeInvalid", Format.Visible(string.Join(", ", rejected.Take(3)))) : string.Empty;

    /// <summary>
    /// Was die Ausschlüsse in Ordnern dieses Rechners auslassen würden – für die Rückfrage vor einem Upload. Läuft
    /// neben der Oberfläche: Ein großer Ordner braucht einen Augenblick.
    /// </summary>
    public static Task<IReadOnlyList<ExcludedItem>> FindExcludedLocallyAsync(TransferExcludes rules, IEnumerable<string> paths)
    {
        var folders = paths.Select(Path.TrimEndingDirectorySeparator).Where(Directory.Exists).ToList();
        return Task.Run<IReadOnlyList<ExcludedItem>>(() =>
        [
            .. folders.SelectMany(folder => rules.ScanLocal(folder).Select(item => item with { Path = $"{Path.GetFileName(folder)}/{item.Path}" })),
        ]);
    }

    private LocalBrowserViewModel NewLocal()
    {
        var local = new LocalBrowserViewModel(Settings.LocalFolder)
        {
            ShowHidden = ShowHiddenFiles,
            Sort = LocalColumns.Sort,
            SortDescending = LocalColumns.Descending,
            Transfers = Transfers,
        };
        local.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LocalBrowserViewModel.CurrentPath))
            {
                Settings.LocalFolder = local.CurrentPath;
            }
        };

        // Ein Download in den angezeigten Ordner soll dort auch erscheinen.
        Transfers.TransferCompleted += (_, _) => _dispatcher.Post(() =>
        {
            if (ShowsDualFiles)
            {
                local.Refresh();
            }
        });
        return local;
    }
}
