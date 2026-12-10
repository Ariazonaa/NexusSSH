using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32.SafeHandles;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;

namespace NexusSSH.Core.ViewModels;

/// <summary>Ein Eintrag im lokalen Ordner – oder ein Laufwerk, ganz oben.</summary>
public sealed record LocalEntry(string Name, string FullPath, bool IsDirectory, long Size, DateTimeOffset? Modified, bool IsDrive = false)
{
    public string SizeText => IsDirectory ? string.Empty : Format.FileSize(Size, isDirectory: false);

    public string ModifiedText => Modified is { } time ? Format.DateAndTime(time) : string.Empty;

    /// <summary>Die Art für die Spalte „Typ“ (<see cref="Format.EntryType(LocalEntry)"/>).</summary>
    public string TypeText => Format.EntryType(this);

    /// <summary>
    /// Der Name, wie er angezeigt wird (<see cref="Format.Visible"/>): Eine Datei kann von einem Server stammen oder
    /// aus einem Archiv – Zeichen, die die Schreibrichtung umkehren, sollen sie nicht als etwas anderes ausgeben.
    /// </summary>
    public string DisplayName => Format.Visible(Name);

    /// <summary>Der Name – die Liste liest ihn Screenreadern als Bezeichnung der Zeile vor.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>
/// Eine laufende lokale Kopie in die linke Spalte (<see cref="LocalBrowserViewModel.Copies"/>): was kopiert wird, wie weit sie ist,
/// und ihr eigenes Abbrechen – weitere gleichzeitige Kopien laufen davon unberührt weiter.
/// </summary>
public sealed partial class LocalCopy : ObservableObject
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly SynchronizationContext? _context;
    private readonly Lock _gate = new();
    private bool _cancelled;
    private bool _disposed;

    internal LocalCopy(string name, SynchronizationContext? context)
    {
        Name = Format.Visible(name);
        _context = context;
        UpdateLabels(named: false);
    }

    /// <summary>Was kopiert wird, zum Anzeigen gesäubert: der Name des Eintrags oder „3 Einträge“.</summary>
    public string Name { get; }

    /// <summary>Wie weit diese Kopie ist, nach Bytes, in Prozent.</summary>
    [ObservableProperty]
    public partial int Percent { get; internal set; }

    /// <summary>Ob diese Kopie noch nicht abgebrochen wurde – danach tut ein weiterer Klick nichts.</summary>
    [ObservableProperty]
    public partial bool CanCancel { get; private set; } = true;

    /// <summary>Name des Balkens für eine Sprachausgabe; ab zwei Kopien mit dem Namen dieser Kopie.</summary>
    [ObservableProperty]
    public partial string ProgressName { get; private set; } = string.Empty;

    /// <summary>Name des Abbrechen-Knopfs für eine Sprachausgabe; ab zwei Kopien mit dem Namen dieser Kopie.</summary>
    [ObservableProperty]
    public partial string CancelName { get; private set; } = string.Empty;

    internal CancellationToken Token => _cancel.Token;

    /// <summary>
    /// Bricht nur diese Kopie ab: Was ganz kopiert ist, bleibt; von der Datei, die gerade entsteht, bleibt nichts (ihre Teil-Datei
    /// <see cref="LocalBrowserViewModel.CopyPrefix"/>… geht), und was am Ziel lag, bleibt, wie es war.
    /// </summary>
    public void Cancel()
    {
        lock (_gate)
        {
            if (_cancelled || _disposed)
            {
                return;
            }

            _cancelled = true;
            _cancel.Cancel();
        }

        if (_context is null || SynchronizationContext.Current == _context)
        {
            CanCancel = false;
        }
        else
        {
            _context.Post(_ => CanCancel = false, null);
        }
    }

    internal void UpdateLabels(bool named)
    {
        ProgressName = named ? $"{L.Get("LocalCopyProgressName")}: {Name}" : L.Get("LocalCopyProgressName");
        CancelName = named ? $"{L.Get("LocalCopyCancel")}: {Name}" : L.Get("LocalCopyCancel");
    }

    internal void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cancel.Dispose();
        }
    }

    public override string ToString() => $"{Name}, {Percent} %";
}

/// <summary>
/// Der lokale Ordner neben dem Dateibrowser des Servers (Ansicht „Zwei Spalten“): eine Liste, hinein und hinaus –
/// was hier gewählt ist, lädt die Ansicht zum Server hoch, und was vom Server kommt, landet im angezeigten Ordner.
/// Dazu das Nötigste zum Aufräumen: neuer Ordner, umbenennen, löschen (über <see cref="Recycle"/> in den
/// Papierkorb, wo es einen gibt).
/// </summary>
public sealed partial class LocalBrowserViewModel : ObservableObject
{
    /// <summary>Ganz oben: die Laufwerke dieses Rechners, unter Linux seine Orte (<see cref="LocalPlaces"/>).</summary>
    public const string Computer = "";

    private readonly LocalSystem _system;

    /// <param name="system">Was vom Rechner zu wissen ist; sonst wird er gefragt.</param>
    public LocalBrowserViewModel(string? start = null, LocalSystem? system = null)
    {
        _system = system ?? LocalSystem.Detect();
        Show(start is { Length: > 0 } && Directory.Exists(start) ? start : _system.Home);
    }

    /// <summary>Was die Liste zeigt – bei jedem Wechsel eine neue Liste, wie bei der des Servers (<see cref="SftpBrowserViewModel.Entries"/>).</summary>
    public ObservableCollection<LocalEntry> Entries
    {
        get;
        private set
        {
            field = value;
            OnPropertyChanged();
        }
    }

    = [];

    public ObservableCollection<PathSegment> Segments { get; } = [];

    /// <summary>Der angezeigte Ordner; leer für die Liste der Laufwerke.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoUp), nameof(IsFolder))]
    public partial string CurrentPath { get; private set; } = Computer;

    /// <summary>Warum der letzte Wechsel nicht ging; <c>null</c>, wenn er ging.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    public partial string CountText { get; private set; } = string.Empty;

    /// <summary>Ob Verstecktes und Systemdateien gezeigt werden.</summary>
    [ObservableProperty]
    public partial bool ShowHidden { get; set; }

    /// <summary>Wonach die Liste sortiert ist – wie die des Servers; Ordner stehen vor den Dateien, nur nach der Art stehen Ordner-Verweise bei den Verweisen.</summary>
    [ObservableProperty]
    public partial FileSort Sort { get; set; }

    [ObservableProperty]
    public partial bool SortDescending { get; set; }

    /// <summary>
    /// Legt Dateien und Ordner in den Papierkorb und sagt, ob das ging. Setzt die Oberfläche, wo es einen
    /// Papierkorb gibt; ohne sie löscht <see cref="Delete"/> endgültig.
    /// </summary>
    public Func<IReadOnlyList<string>, bool>? Recycle { get; set; }

    public bool HasError => Error is not null;

    public bool CanGoUp => CurrentPath != Computer;

    /// <summary>Ein Ordner ist zu sehen (nicht die Laufwerke) – dorthin lässt sich etwas herunterladen.</summary>
    public bool IsFolder => CurrentPath != Computer;

    private readonly Stack<string> _back = new();
    private readonly Stack<string> _forward = new();

    /// <summary>Ob es einen Ordner davor gibt (Alt+←) – wie im Dateibrowser des Servers.</summary>
    public bool CanGoBack => _back.Count > 0;

    public bool CanGoForward => _forward.Count > 0;

    /// <summary>Wechselt in einen Ordner. Scheitert das, bleibt die Ansicht, wo sie war, und <see cref="Error"/> sagt, warum. Ein neuer Weg verwirft das „vor“; derselbe Ordner noch einmal ist kein Schritt.</summary>
    public bool NavigateTo(string path)
    {
        var previous = CurrentPath;
        if (!Show(path))
        {
            return false;
        }

        if (CurrentPath != previous)
        {
            _back.Push(previous);
            _forward.Clear();
            HistoryChanged();
        }

        return true;
    }

    /// <summary>Zum Ordner davor.</summary>
    public void GoBack()
    {
        if (CanGoBack)
        {
            var previous = CurrentPath;
            if (Show(_back.Peek()))
            {
                _back.Pop();
                _forward.Push(previous);
                HistoryChanged();
            }
        }
    }

    /// <summary>Wieder vor, nach einem Schritt zurück.</summary>
    public void GoForward()
    {
        if (CanGoForward)
        {
            var previous = CurrentPath;
            if (Show(_forward.Peek()))
            {
                _forward.Pop();
                _back.Push(previous);
                HistoryChanged();
            }
        }
    }

    private void HistoryChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    private bool Show(string path)
    {
        try
        {
            var (target, entries) = path == Computer ? (Computer, LocalPlaces.For(_system)) : List(Path.GetFullPath(path));
            Entries = new ObservableCollection<LocalEntry>(entries);

            CurrentPath = target;
            Error = null;
            CountText = Entries.Count == 1 ? L.Get("EntryCountOne") : L.Get("EntryCount", Entries.Count);
            Segments.Clear();
            foreach (var segment in SegmentsOf(target))
            {
                Segments.Add(segment);
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            Error = e.Message;
            return false;
        }
    }

    /// <summary>Eine Ebene höher; über dem obersten Ordner eines Laufwerks stehen die Laufwerke.</summary>
    public void GoUp()
    {
        if (CanGoUp)
        {
            NavigateTo(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(CurrentPath)) ?? Computer);
        }
    }

    /// <summary>Liest den angezeigten Ordner neu – etwa nachdem ein Download dort angekommen ist.</summary>
    public void Refresh() => NavigateTo(CurrentPath);

    /// <summary>Öffnet einen Ordner oder ein Laufwerk; eine Datei bleibt, wo sie ist.</summary>
    public void Open(LocalEntry? entry)
    {
        if (entry is { IsDirectory: true })
        {
            NavigateTo(entry.FullPath);
        }
    }

    /// <summary>
    /// Ob sich der Text als Name einer Datei oder eines Ordners auf diesem Rechner eignet: nicht leer, kein Pfad,
    /// nicht <c>.</c> oder <c>..</c>, nichts, was das Dateisystem hier nicht als Name kennt.
    /// </summary>
    public static bool IsValidName(string name)
        => name.Trim() is { Length: > 0 } trimmed
            && trimmed is not ("." or "..")
            && trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && !trimmed.Contains(Path.DirectorySeparatorChar)
            && !trimmed.Contains(Path.AltDirectorySeparatorChar)
            // Auch unter Linux kein `\`: Dort wäre es ein Name, unter Windows (und nach einem Transfer dorthin) ein Pfad.
            && !trimmed.Contains('\\');

    /// <summary>Legt im angezeigten Ordner einen Ordner an. Scheitert das, sagt <see cref="Error"/>, warum.</summary>
    public bool CreateFolder(string name)
        => IsFolder && IsValidName(name) && Change(() =>
        {
            var path = Path.Combine(CurrentPath, name.Trim());
            if (Directory.Exists(path) || File.Exists(path))
            {
                throw new IOException(L.Get("LocalNameTaken", name.Trim()));
            }

            Directory.CreateDirectory(path);
        });

    /// <summary>Benennt einen Eintrag um – im selben Ordner; nie über etwas hinweg, das schon so heißt.</summary>
    public bool Rename(LocalEntry entry, string name)
        => !entry.IsDrive && IsValidName(name) && Change(() =>
        {
            var target = Path.Combine(Path.GetDirectoryName(entry.FullPath) ?? CurrentPath, name.Trim());

            // Nur die Schreibweise ändern (a.txt → A.txt) ist unter Windows erlaubt, obwohl es „das Ziel“ dann schon gibt.
            var sameEntry = LocalPlaces.IsSame(_system.Kind, Path.GetFullPath(target), Path.GetFullPath(entry.FullPath));
            if (!sameEntry && (Directory.Exists(target) || File.Exists(target)))
            {
                throw new IOException(L.Get("LocalNameTaken", name.Trim()));
            }

            if (entry.IsDirectory)
            {
                Directory.Move(entry.FullPath, target);
            }
            else
            {
                File.Move(entry.FullPath, target);
            }
        });

    /// <summary>
    /// Löscht Einträge: in den Papierkorb, wenn die Oberfläche einen kennt (<see cref="Recycle"/>), sonst endgültig –
    /// Ordner samt Inhalt (<paramref name="forever"/>: auch dort endgültig, Umschalt+Entf). Laufwerke nie.
    /// </summary>
    public bool Delete(IEnumerable<LocalEntry> entries, bool forever = false)
    {
        var wanted = entries.Where(entry => !entry.IsDrive).ToList();
        return wanted.Count > 0 && Change(() =>
        {
            if (!forever && Recycle is { } recycle)
            {
                if (!recycle([.. wanted.Select(entry => entry.FullPath)]))
                {
                    throw new IOException(L.Get("LocalDeleteFailed"));
                }

                return;
            }

            foreach (var entry in wanted)
            {
                if (entry.IsDirectory)
                {
                    Directory.Delete(entry.FullPath, recursive: true);
                }
                else
                {
                    File.Delete(entry.FullPath);
                }
            }
        });
    }

    /// <summary>Wo Löschvorgänge zu sehen sind (die Transfers, gesetzt von der Shell).</summary>
    public TransferCenterViewModel? Transfers { get; set; }

    /// <summary>
    /// Löscht Einträge endgültig, ohne Papierkorb (Umschalt+Entf), als Löschvorgang neben der Oberfläche: mit Zähler in
    /// der Zeile unten und „Abbrechen“ (<see cref="Transfers"/>). Laufwerke nie. Danach liest der Ordner neu; was
    /// scheiterte, steht in <see cref="Error"/>. <c>true</c>, wenn alles weg ist.
    /// </summary>
    public async Task<bool> DeleteForeverAsync(IEnumerable<LocalEntry> entries)
    {
        var wanted = entries.Where(entry => !entry.IsDrive).ToList();
        if (wanted.Count == 0)
        {
            return false;
        }

        List<string> paths = [.. wanted.Select(entry => entry.FullPath)];
        var name = wanted is [var single] ? single.DisplayName : L.Get("DeletionEntries", wanted.Count.ToString(L.Culture));
        var status = Transfers is { } center
            ? await center.StartDeletion(name, L.Get("LocalComputer"), changed => Deletions.Local(paths, changed)).Finished
            : await Task.Run(() => Deletions.DeleteLocally(paths, () => false, _ => { }));

        Refresh();
        if (status.State == DeletionState.Failed)
        {
            Error = status.Message is { Length: > 0 } message ? message : L.Get("LocalDeleteFailed");
        }

        return status.State == DeletionState.Done;
    }

    /// <summary>
    /// Die Namen der Quellen, die es in <paramref name="folder"/> schon gibt – für die Frage vor dem Kopieren hierher. Was schon dort liegt
    /// (derselbe Eintrag, auch über einen anderen Weg zum Ordner), zählt nicht: Es wird nicht kopiert.
    /// </summary>
    public static IReadOnlyList<string> ExistingIn(IReadOnlyList<string> sources, string folder)
        => [.. sources.Select(source => Path.GetFullPath(Path.TrimEndingDirectorySeparator(source)))
            .Where(source => Path.GetFullPath(Path.Combine(folder, Path.GetFileName(source))) is var target && !FileIdentity.Same(source, target) && Occupied(target))
            .Select(source => Path.GetFileName(source))];

    private readonly Lock _copiesLock = new();
    private readonly Lock _refreshLock = new();

    /// <summary>Die laufenden Kopien in diese Spalte – jede mit eigenem Fortschritt und eigenem Abbrechen.</summary>
    public ObservableCollection<LocalCopy> Copies { get; } = [];

    /// <summary>Ob gerade etwas hierher kopiert wird (<see cref="CopyInAsync"/>).</summary>
    [ObservableProperty]
    public partial bool IsCopying { get; private set; }

    /// <summary>Wie weit die laufenden Kopien sind, nach Bytes, in Prozent.</summary>
    [ObservableProperty]
    public partial int CopyPercent { get; private set; }

    /// <summary>Nur für Tests: nach jedem Stück, mit den bis dahin kopierten Bytes – auf dem Thread der Kopie.</summary>
    internal Action<long>? CopyStepped { get; set; }

    /// <summary>Nur für Tests: wenn der Inhalt einer Datei ganz in ihrer Teil-Datei steht, mit deren Pfad – vor Rechten und Zeiten.</summary>
    internal Action<string>? CopyWritten { get; set; }

    /// <summary>Nur für Tests: eigener Weg für <c>FICLONE</c>; sonst fragt die Kopie unter Linux das System (<see cref="PosixFolders.TryCloneFile"/>).</summary>
    internal Func<SafeFileHandle, SafeFileHandle, bool>? TryClone { get; set; }

    /// <summary>
    /// Bricht alle laufenden Kopien ab: Was ganz kopiert ist, bleibt; von den Dateien, die gerade entstehen, bleibt nichts
    /// (ihre Teil-Dateien <see cref="CopyPrefix"/>… gehen), und was am Ziel lag, bleibt, wie es war.
    /// </summary>
    public void CancelCopy()
    {
        LocalCopy[] active;
        lock (_copiesLock)
        {
            active = [.. Copies];
        }

        foreach (var copy in active)
        {
            copy.Cancel();
        }
    }

    /// <summary>Bricht genau diese Kopie ab; andere laufende Kopien bleiben unberührt.</summary>
    public void CancelCopy(LocalCopy copy) => copy.Cancel();

    /// <summary>
    /// Kopiert Dateien und Ordner dieses Rechners in <paramref name="folder"/> (aus einem Dateimanager gezogen) – neben der Oberfläche.
    /// Was es dort schon gibt, bleibt, außer bei <paramref name="replace"/>; was schon dort liegt (derselbe Eintrag, gleich über welchen
    /// Weg), wird nicht angefasst. Eine Datei entsteht als Teil-Datei daneben (unter Linux zuerst per Reflink <c>FICLONE</c>, sonst in
    /// Stücken) und ersetzt das Ziel erst ganz – scheitert es unterwegs, bleibt das Alte. Verweise bleiben Verweise, Geräte und Pipes
    /// werden nie gelesen, und ein Ordner kommt nicht in sich selbst. Jede Kopie steht mit eigenem Fortschritt und eigenem Abbrechen in
    /// <see cref="Copies"/>; <see cref="CancelCopy()"/> bricht alle ab. Danach liest der Ordner neu; was scheiterte, steht in
    /// <see cref="Error"/> (ein Abbruch scheitert nicht). <c>true</c>, wenn alles ging.
    /// </summary>
    public async Task<bool> CopyInAsync(IReadOnlyList<string> sources, string folder, bool replace)
    {
        var context = SynchronizationContext.Current;
        var run = new LocalCopy(CopyName(sources), context);
        lock (_copiesLock)
        {
            Copies.Add(run);
            UpdateCopyLabels();
            IsCopying = true;
            CopyPercent = OverallCopyPercent();
        }

        // Gemeldet wird auf dem Thread, der die Kopie verlangt hat (der Oberfläche), der Reihe nach und nur, solange sie läuft.
        void Show(int percent)
        {
            lock (_copiesLock)
            {
                if (!Copies.Contains(run))
                {
                    return;
                }

                run.Percent = percent;
                CopyPercent = OverallCopyPercent();
            }
        }

        Action<int> shown = context is null ? Show : percent => context.Post(_ => Show(percent), null);
        var (stepped, written, clone) = (CopyStepped, CopyWritten, TryClone ?? PosixFolders.TryCloneFile);
        var cancelled = false;
        string? failure;
        try
        {
            failure = await Task.Run(() =>
            {
                long total;
                try
                {
                    total = Total(sources, run.Token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    return null;
                }

                var copy = new Copying(total, shown, stepped, written, clone, run.Token);
                string? first = null;
                foreach (var source in sources)
                {
                    try
                    {
                        var from = Path.GetFullPath(Path.TrimEndingDirectorySeparator(source));

                        // In sich selbst: der Zielordner ist die Quelle oder liegt darin – über jeden Weg dorthin, nicht nur dem Namen nach.
                        if (Directory.Exists(from) && new FileInfo(from).LinkTarget is null && FileIdentity.IsWithin(folder, from))
                        {
                            throw new IOException(L.Get("LocalCopyIntoItself", Format.Visible(Path.GetFileName(from))));
                        }

                        CopyEntry(from, Path.GetFullPath(Path.Combine(folder, Path.GetFileName(from))), replace, [], copy);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                        break;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        first ??= e.Message;
                    }
                }

                return first;
            });
        }
        finally
        {
            lock (_copiesLock)
            {
                Copies.Remove(run);
                UpdateCopyLabels();
                IsCopying = Copies.Count > 0;
                if (IsCopying)
                {
                    CopyPercent = OverallCopyPercent();
                }
            }

            run.Dispose();
        }

        if (!cancelled && failure is null && !IsCopying)
        {
            CopyPercent = 100;
        }

        lock (_refreshLock)
        {
            Refresh();
            if (failure is not null)
            {
                Error = failure;
            }
            else if (cancelled)
            {
                // Bis der Ordner das nächste Mal gelesen wird: Was jetzt dasteht, ist nicht alles.
                CountText = $"{CountText} · {L.Get("LocalCopyCancelled")}";
            }
        }

        return failure is null && !cancelled;
    }

    private static string CopyName(IReadOnlyList<string> sources)
        => sources is [var single]
            ? Format.Visible(Path.GetFileName(Path.TrimEndingDirectorySeparator(single)))
            : L.Get("EntryCount", sources.Count);

    private void UpdateCopyLabels()
    {
        var named = Copies.Count > 1;
        foreach (var copy in Copies)
        {
            copy.UpdateLabels(named);
        }
    }

    private int OverallCopyPercent() => Copies.Count == 0 ? 0 : Copies.Sum(copy => copy.Percent) / Copies.Count;

    // Wie viele Bytes die gewöhnlichen Dateien unter den Quellen zusammen haben – Verweisen wird nicht gefolgt. Ist es nicht zu
    // erfahren (keine Rechte, ein Ordner, der sich selbst enthält), bleibt es bei dem, was bis dahin gezählt ist. Ein Abbruch gilt
    // schon beim Zählen.
    private static long Total(IReadOnlyList<string> sources, CancellationToken cancel)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 64 };
        long total = 0;
        foreach (var source in sources)
        {
            try
            {
                var from = new FileInfo(Path.TrimEndingDirectorySeparator(source));
                if (from.LinkTarget is not null)
                {
                    continue;
                }

                if (!Directory.Exists(from.FullName))
                {
                    total += from.Exists ? from.Length : 0;
                    continue;
                }

                foreach (var file in new DirectoryInfo(from.FullName).EnumerateFiles("*", options))
                {
                    cancel.ThrowIfCancellationRequested();
                    total += file.Length;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }

        return total;
    }

    // Was eine Kopie unterwegs braucht: wie weit sie ist, wem sie es sagt, wie sie klont, und ob sie abgebrochen ist.
    private sealed class Copying(long total, Action<int> shown, Action<long>? stepped, Action<string>? written, Func<SafeFileHandle, SafeFileHandle, bool> clone, CancellationToken cancel)
    {
        private long _copied;
        private int _percent = -1;

        public CancellationToken Cancel { get; } = cancel;

        public Action<string>? Written { get; } = written;

        public Func<SafeFileHandle, SafeFileHandle, bool> Clone { get; } = clone;

        public void Add(long bytes)
        {
            _copied += bytes;
            stepped?.Invoke(_copied);
            var percent = total > 0 ? (int)Math.Min(100, _copied * 100 / total) : 0;
            if (percent != _percent)
            {
                _percent = percent;
                shown(percent);
            }
        }
    }

    /// <summary>
    /// Wie die Kopie einer Datei heißt, solange sie entsteht: ein eigener, kurzer Name im Zielordner, nie aus dem der Datei gebildet –
    /// <c>X.nexus-part</c> ist die Teil-Datei eines Downloads des Kerns, die ein laufender oder angehaltener Download noch braucht.
    /// </summary>
    public const string CopyPrefix = ".nexus-copy-";

    private static bool Occupied(string path) => Path.Exists(path) || new FileInfo(path).LinkTarget is not null;

    // `made` sind die Ordner, die dieser Lauf angelegt hat (als Einträge): Kommt einer davon in der Quelle vor (ein Verweis oder
    // Bind-Mount eines Unterordners ins Ziel), wird er nicht noch einmal kopiert – sonst liefe die Kopie in sich selbst, bis der Name
    // zu lang wird.
    private static void CopyEntry(string from, string to, bool replace, HashSet<(ulong, UInt128)> made, Copying copy)
    {
        copy.Cancel.ThrowIfCancellationRequested();

        // Derselbe Eintrag über einen anderen Weg (Verweis, Bind-Mount): Ihn zu „ersetzen“ hieße, die Quelle selbst zu löschen.
        if (FileIdentity.Same(from, to))
        {
            return;
        }

        var occupied = Occupied(to);
        if (occupied && !replace)
        {
            return;
        }

        if (new FileInfo(from).LinkTarget is { } link)
        {
            Clear(to);
            File.CreateSymbolicLink(to, link);
            return;
        }

        if (Directory.Exists(from))
        {
            if (!Directory.Exists(to) || new FileInfo(to).LinkTarget is not null)
            {
                Clear(to);
                Directory.CreateDirectory(to);
                if (FileIdentity.Of(to, follow: true) is { } created)
                {
                    made.Add(created);
                }
            }

            foreach (var child in Directory.EnumerateFileSystemEntries(from))
            {
                if (FileIdentity.Of(child, follow: false) is { } entry && made.Contains(entry))
                {
                    continue;
                }

                CopyEntry(child, Path.Combine(to, Path.GetFileName(child)), replace, made, copy);
            }

            return;
        }

        // Eine Pipe oder ein Gerät zu lesen, bliebe hängen oder liefe ohne Ende.
        if (!DroppedFiles.IsRegularFile(from, HostSystem.Current))
        {
            return;
        }

        // Ein Ordner am Ziel bleibt.
        if (occupied && Directory.Exists(to) && new FileInfo(to).LinkTarget is null)
        {
            return;
        }

        // Erst ganz unter einem eigenen Namen daneben, dann in einem Schritt an ihren Platz (rename ersetzt auch einen Verweis dort, statt
        // durch ihn hindurch zu schreiben). Gelöscht wird nur, was dieser Lauf angelegt hat. Voller Datenträger, Lesefehler: Das Alte
        // bleibt, die halbe Kopie kommt weg. Endet die App mittendrin, bleibt die halbe Kopie als versteckte Datei .nexus-copy-… im Ordner
        // liegen – kein Start räumt sie weg (welcher Ordner, weiß dann niemand mehr); löschen kann sie der Benutzer, sie gehört zu nichts.
        var part = Path.Combine(Path.GetDirectoryName(to)!, CopyPrefix + Guid.NewGuid().ToString("N")[..12]);
        if (Occupied(part))
        {
            throw new IOException(part + ": exists");
        }

        try
        {
            CopyFile(from, part, copy);
            File.Move(part, to, overwrite: true);
        }
        catch
        {
            try
            {
                Clear(part);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Dann bleibt die halbe Kopie; der eigentliche Fehler zählt.
            }

            throw;
        }
    }

    // Unter Linux zuerst per Reflink (FICLONE, ohne Bytes umzukopieren und mit Erhalt von Lücken); sonst in Stücken, damit die Kopie
    // sagt, wie weit sie ist, und sich mitten in einer großen Datei abbrechen lässt.
    // Zeit und Rechte nimmt sie von der Quelle mit wie File.Copy; bis sie ganz ist, darf nur der Benutzer sie lesen.
    // Rechte und Zeiten gehen über die offenen Dateien (fchmod, futimens), nie über den Pfad: Wer in den Zielordner schreiben darf,
    // könnte die Teil-Datei sonst gegen einen Verweis tauschen, und chmod folgte ihm auf eine Datei des Benutzers.
    private static void CopyFile(string from, string to, Copying copy)
    {
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);

        // Vor dem Lesen: Das Lesen setzt die Zeit des Zugriffs.
        var (accessed, written) = (File.GetLastAccessTimeUtc(source.SafeFileHandle), File.GetLastWriteTimeUtc(source.SafeFileHandle));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0 };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var target = new FileStream(to, options);
        copy.Cancel.ThrowIfCancellationRequested();
        if (copy.Clone(source.SafeFileHandle, target.SafeFileHandle))
        {
            if (source.Length > 0)
            {
                copy.Add(source.Length);
            }
        }
        else
        {
            var buffer = new byte[CopyChunk];
            int read;
            while ((read = source.Read(buffer)) > 0)
            {
                copy.Cancel.ThrowIfCancellationRequested();
                target.Write(buffer, 0, read);
                copy.Add(read);
            }
        }

        copy.Cancel.ThrowIfCancellationRequested();
        copy.Written?.Invoke(to);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(target.SafeFileHandle, File.GetUnixFileMode(source.SafeFileHandle) & PermissionBits);
        }

        File.SetLastWriteTimeUtc(target.SafeFileHandle, written);
        File.SetLastAccessTimeUtc(target.SafeFileHandle, accessed);
    }

    // So viel kopiert die Kopie in einem Stück: oft genug für den Fortschritt und das Abbrechen, groß genug für das Tempo.
    private const int CopyChunk = 256 * 1024;

    // Die Rechte, die eine Kopie mitnimmt – ohne setuid, setgid und sticky.
    private const UnixFileMode PermissionBits = (UnixFileMode)0b111_111_111;

    // Entfernt einen Verweis oder eine Datei an dieser Stelle; ein Ordner bleibt.
    private static void Clear(string path)
    {
        if (new FileInfo(path).LinkTarget is not null || File.Exists(path))
        {
            File.Delete(path);
        }
    }


    // Etwas am Ordner ändern und ihn danach neu lesen – auch wenn es scheiterte: Ein Teil kann geschehen sein.
    private bool Change(Action action)
    {
        string? failure = null;
        try
        {
            action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            failure = e.Message;
        }

        Refresh();
        if (failure is not null)
        {
            Error = failure;
        }

        return failure is null;
    }

    partial void OnShowHiddenChanged(bool value) => Refresh();

    partial void OnSortChanged(FileSort value) => Refresh();

    partial void OnSortDescendingChanged(bool value) => Refresh();

    private (string Path, List<LocalEntry> Entries) List(string path)
    {
        var directory = new DirectoryInfo(path);
        var byName = directory
            .EnumerateFileSystemInfos()
            // Verschwindet ein Eintrag zwischen dem Auflisten und dem Nachsehen, nennt .NET seine Attribute mit -1 – nach
            // seiner Größe zu fragen, brächte dann die ganze Liste zum Scheitern.
            .Where(info => info.Attributes != (FileAttributes)(-1) && (ShowHidden || !LocalPlaces.IsHidden(_system.Kind, info.Name, info.Attributes)))
            .Select(info => new LocalEntry(
                info.Name,
                info.FullName,
                info is DirectoryInfo,
                info is FileInfo file ? file.Length : 0,
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)))
            .OrderBy(entry => entry.Name, Format.NameOrder);
        return (directory.FullName, [.. Sorted(byName)]);
    }

    // Ordner stehen immer vor den Dateien; bei Gleichstand (Größe, Zeit, Art) entscheidet der Name. Rechte, Besitzer
    // und Gruppe gibt es hier nicht – eine solche Sortierung nimmt die Liste nicht an (FileColumns), und käme sie doch
    // an, bliebe es beim Namen.
    private IEnumerable<LocalEntry> Sorted(IEnumerable<LocalEntry> byName)
    {
        var foldersFirst = (SortDescending && Sort == FileSort.Name ? byName.Reverse() : byName).OrderByDescending(entry => entry.IsDirectory);
        return (Sort, SortDescending) switch
        {
            (FileSort.Size, false) => foldersFirst.ThenBy(entry => entry.Size),
            (FileSort.Size, true) => foldersFirst.ThenByDescending(entry => entry.Size),
            (FileSort.Modified, false) => foldersFirst.ThenBy(entry => entry.Modified),
            (FileSort.Modified, true) => foldersFirst.ThenByDescending(entry => entry.Modified),
            (FileSort.Type, false) => foldersFirst.ThenBy(Format.EntryType, Format.NameOrder),
            (FileSort.Type, true) => foldersFirst.ThenByDescending(Format.EntryType, Format.NameOrder),
            _ => foldersFirst,
        };
    }

    // Der Weg zum Ordner als Brotkrumen: vorn „Dieser Rechner“, dann das Laufwerk (oder „/“) und jeder Ordner.
    private static List<PathSegment> SegmentsOf(string path)
    {
        var segments = new List<PathSegment> { new(L.Get("LocalComputer"), Computer) };
        if (path == Computer)
        {
            return segments;
        }

        var parts = new List<string>();
        for (var current = Path.TrimEndingDirectorySeparator(path); current is { Length: > 0 }; current = Path.GetDirectoryName(current))
        {
            parts.Add(current);
        }

        parts.Reverse();
        segments.AddRange(parts.Select(part => new PathSegment(
            Path.GetFileName(part) is { Length: > 0 } name ? name : Path.GetPathRoot(part) ?? part,
            part)));
        return segments;
    }
}
