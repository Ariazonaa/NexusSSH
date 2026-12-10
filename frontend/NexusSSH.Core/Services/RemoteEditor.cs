using System.Diagnostics;
using System.Security.Cryptography;
using NexusSSH.Core.Models;

namespace NexusSSH.Core.Services;

/// <summary>Was <see cref="RemoteEditor"/> vom Rechner braucht: einen Editor starten und eine Datei beobachten.</summary>
public interface IEditorHost
{
    /// <summary>Öffnet die lokale Datei im Editor. <c>false</c>, wenn er sich nicht starten ließ.</summary>
    bool Launch(string localPath);

    /// <summary>Ob es einen Editor gibt: einen eingestellten oder den des Systems. Ohne ihn wird nichts geholt.</summary>
    bool HasEditor => true;

    /// <summary>Meldet jedes Speichern der Datei, bis das Ergebnis fallen gelassen wird. Beliebiger Thread.</summary>
    IDisposable Watch(string localPath, Action saved);

    /// <summary>Öffnet zwei lokale Dateien im eingestellten Vergleichsprogramm.</summary>
    CompareOutcome Compare(string left, string right) => CompareOutcome.NoProgram;
}

public enum CompareOutcome
{
    Started,

    /// <summary>Es ist kein Vergleichsprogramm eingestellt.</summary>
    NoProgram,

    /// <summary>Eingestellt ist kein Programm, sondern ein Skript (<c>.cmd</c>, <c>.bat</c>) – das wird nicht gestartet.</summary>
    NotAProgram,

    /// <summary>Das Programm ließ sich nicht starten.</summary>
    Failed,
}

public enum EditOutcome
{
    /// <summary>Die Datei wird geholt und dann geöffnet.</summary>
    Started,

    /// <summary>Sie ist schon offen; der Editor wurde noch einmal gestartet.</summary>
    AlreadyOpen,

    /// <summary>Zu groß, um sie zum Bearbeiten zu holen.</summary>
    TooLarge,

    /// <summary>Aus dem Namen lässt sich auf diesem Rechner kein Dateiname machen.</summary>
    BadName,

    /// <summary>Es ist kein Editor eingestellt, und auf diesem Rechner fand sich keiner.</summary>
    NoEditor,

    /// <summary>Der Arbeitsordner ist nicht privat zu bekommen; es wurde nichts geholt.</summary>
    NoFolder,
}

/// <summary>
/// Dateien des Servers im lokalen Editor bearbeiten (wie bei MobaXterm): Die Datei wird in einen eigenen
/// Arbeitsordner geholt, im Editor geöffnet und nach jedem Speichern wieder hochgeladen.
/// <para>
/// Geöffnet wird immer der eingestellte Editor mit der Datei als Argument – nie die Datei selbst. Was der Server
/// liefert, wird so nie ausgeführt, auch wenn es <c>.bat</c> oder <c>.lnk</c> heißt.
/// </para>
/// </summary>
public sealed class RemoteEditor : IDisposable
{
    /// <summary>Größere Dateien werden nicht zum Bearbeiten geholt; dafür gibt es den Download.</summary>
    public const long MaxSize = 32L * 1024 * 1024;

    private const string FolderPrefix = "edit-";

    private readonly Lock _gate = new();
    private readonly List<Edit> _edits = [];
    private readonly ITransferQueue _queue;
    private readonly IEditorHost _host;
    private readonly string _workDirectory;

    public RemoteEditor(ITransferQueue queue, IEditorHost host, string workDirectory)
    {
        _queue = queue;
        _host = host;
        _workDirectory = workDirectory;
        queue.Changed += OnTransfersChanged;
    }

    /// <summary>Wohin geholt wird.</summary>
    public string WorkFolder => _workDirectory;

    /// <summary>Die Datei ist geholt und im Editor offen: Name und Server.</summary>
    public event Action<string, string>? Opened;

    /// <summary>Die Datei wurde gespeichert und geht zurück zum Server: Name und Server.</summary>
    public event Action<string, string>? Uploading;

    /// <summary>Etwas ging schief: Name, Server und was (englisch).</summary>
    public event Action<string, string, string>? Failed;

    /// <summary>
    /// Die Datei hat sich am Server geändert, seit sie geholt wurde, und der Benutzer wollte sie nicht
    /// überschreiben: Name und Server. Die lokale Kopie bleibt, wie sie gespeichert wurde.
    /// </summary>
    public event Action<string, string>? Kept;

    /// <summary>
    /// Fragt, ob eine Datei überschrieben werden soll, die sich am Server inzwischen geändert hat (Name, Server).
    /// Ohne diese Frage wird immer hochgeladen. „Nicht gefragt“ heißt hier wie überall nicht „zugestimmt“: Wer
    /// fragt und keine Antwort bekommt, antwortet mit <c>false</c>.
    /// </summary>
    public Func<string, string, Task<bool>>? OverwriteChanged { get; set; }

    /// <summary>
    /// Der Arbeitsordner dieses Prozesses unter <paramref name="root"/>. Jeder Prozess hat seinen eigenen, damit
    /// zwei Fenster der App sich beim Aufräumen nicht die Dateien nehmen.
    /// </summary>
    public static string WorkDirectory(string root) => WorkFolders.Of(root, FolderPrefix);

    /// <summary>
    /// Entfernt Arbeitsordner von Prozessen, die es nicht mehr gibt – nach einem Absturz blieben die geholten
    /// Dateien sonst liegen. <paramref name="isRunning"/> sagt, ob ein Prozess mit dieser Nummer läuft.
    /// </summary>
    public static void RemoveStale(string root, Func<int, bool> isRunning) => WorkFolders.RemoveStale(root, FolderPrefix, isRunning);

    /// <summary>Holt die Datei und öffnet sie im Editor.</summary>
    /// <param name="modified">
    /// Wann die Datei am Server zuletzt geändert wurde, wie die Liste es nennt – daran (und an der Größe) ist vor
    /// dem Hochladen zu sehen, ob sie inzwischen jemand anders geändert hat. Ohne Angabe wird nicht verglichen.
    /// </param>
    public EditOutcome Open(IRemoteFileSystem files, string server, string remotePath, long size, DateTimeOffset? modified = null)
    {
        if (size > MaxSize)
        {
            return EditOutcome.TooLarge;
        }

        if (!_host.HasEditor)
        {
            return EditOutcome.NoEditor;
        }

        Edit? existing;
        lock (_gate)
        {
            existing = _edits.FirstOrDefault(edit => edit.Server == server && edit.RemotePath == remotePath);
        }

        if (existing is not null)
        {
            // Schon geholt: den Editor noch einmal nach vorn holen. Noch unterwegs: einfach abwarten.
            if (existing.Watch is not null)
            {
                _host.Launch(existing.LocalPath);
            }

            return EditOutcome.AlreadyOpen;
        }

        // Jede Datei bekommt ihren eigenen Ordner: Zwei Dateien gleichen Namens aus verschiedenen Verzeichnissen
        // kommen sich so nicht in die Quere.
        var folder = Path.Combine(_workDirectory, Guid.NewGuid().ToString("N"));

        // Der Name kommt vom Server. Wie die Datei hier heißt, legt das Backend fest – ein Name mit Doppelpunkt
        // etwa bekommt unter Windows einen anderen. Sie muss in ihrem Ordner liegen, nirgends sonst.
        if (files.LocalTarget(remotePath, folder) is not { } local || Path.GetDirectoryName(local) != folder)
        {
            return EditOutcome.BadName;
        }

        try
        {
            WorkFolders.Create(_workDirectory, folder);
        }
        catch (WorkFolderException)
        {
            return EditOutcome.NoFolder;
        }

        var edit = new Edit(files, server, remotePath, local) { Stamp = modified is { } time ? (size, time) : null };

        // Vor dem Start eintragen: Das Ende des Downloads kann schneller gemeldet werden, als Download() zurückkehrt.
        lock (_gate)
        {
            _edits.Add(edit);
        }

        // Mit der Grenze, die eben an der Liste geprüft wurde: Die nennt nur, was der Server behauptet.
        edit.Download = files.Download(remotePath, folder, MaxSize);
        OnTransfersChanged();
        return EditOutcome.Started;
    }

    public void Dispose()
    {
        _queue.Changed -= OnTransfersChanged;
        lock (_gate)
        {
            foreach (var edit in _edits)
            {
                edit.Watch?.Dispose();
            }

            _edits.Clear();
        }

        // Die geholten Kopien sollen nicht liegen bleiben; ein gesperrter Rest stört nicht.
        try
        {
            if (Directory.Exists(_workDirectory))
            {
                Directory.Delete(_workDirectory, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Beliebiger Thread: ein fertiger Download wird geöffnet, ein gescheiterter vergessen.
    private void OnTransfersChanged()
    {
        var items = _queue.Items;
        List<Edit> ready = [];
        List<(Edit Edit, string Detail)> failed = [];
        lock (_gate)
        {
            // Ein Upload ist durch: Wie die Datei am Server jetzt aussieht, ist der neue Stand zum Vergleichen.
            foreach (var edit in _edits.Where(edit => edit.Upload is not null))
            {
                if (items.FirstOrDefault(item => item.Id == edit.Upload) is { State: TransferState.Completed or TransferState.Failed or TransferState.Cancelled } done)
                {
                    edit.Upload = null;
                    var before = edit.Before;
                    edit.Before = null;
                    if (done.State == TransferState.Completed)
                    {
                        _ = RefreshAsync(edit);
                    }
                    else if (before is { } stand)
                    {
                        // Wie weit er kam, weiß hier niemand (oder ein anderer Transfer brachte die Datei): Was dort jetzt
                        // anders steht, hat nicht dieser Editor geschrieben. Es gilt der Stand von davor – das nächste
                        // Speichern fragt, statt still zu überschreiben.
                        (edit.Stamp, edit.Content) = stand;
                    }
                }
            }

            foreach (var edit in _edits.Where(edit => edit is { Download: not null, Watch: null, Launching: false }).ToList())
            {
                switch (items.FirstOrDefault(item => item.Id == edit.Download))
                {
                    case { State: TransferState.Completed }:
                        edit.Launching = true;
                        ready.Add(edit);
                        break;

                    case { State: TransferState.Failed or TransferState.Cancelled } item:
                        _edits.Remove(edit);
                        failed.Add((edit, item.Detail is { Length: > 0 } detail ? FailureText.OfTransfer(detail) : item.State.ToString()));
                        break;
                }
            }
        }

        foreach (var (edit, detail) in failed)
        {
            Failed?.Invoke(edit.Name, edit.Server, detail);
        }

        foreach (var edit in ready)
        {
            // Bevor der Editor sie anfasst: Das ist, was am Server steht.
            var content = HashOf(edit.LocalPath);
            lock (_gate)
            {
                edit.Content = content;
            }

            if (!_host.Launch(edit.LocalPath))
            {
                lock (_gate)
                {
                    _edits.Remove(edit);
                }

                Failed?.Invoke(edit.Name, edit.Server, "the editor could not be started");
                continue;
            }

            var watch = _host.Watch(edit.LocalPath, () => _ = UploadAsync(edit));
            lock (_gate)
            {
                edit.Watch = watch;
            }

            Opened?.Invoke(edit.Name, edit.Server);
        }
    }

    private async Task UploadAsync(Edit edit)
    {
        // Hat jemand die Datei am Server geändert, seit sie geholt (oder zuletzt hochgeladen) wurde? Dann entscheidet
        // der Benutzer. Verglichen wird nur, wenn der Stand bekannt ist: Während ein eigener Upload läuft, ist er es
        // nicht – der ändert die Datei ja gerade selbst.
        (long Size, DateTimeOffset Modified)? known;
        byte[]? content;
        lock (_gate)
        {
            if (edit.Asking)
            {
                return;
            }

            (known, content) = (edit.Stamp, edit.Content);
            edit.Asking = OverwriteChanged is not null && known is not null;
        }

        if (OverwriteChanged is { } ask && known is { } stamp)
        {
            try
            {
                if (await ChangedAsync(edit, stamp, content).ConfigureAwait(false) && !await ask(edit.Name, edit.Server).ConfigureAwait(false))
                {
                    Kept?.Invoke(edit.Name, edit.Server);
                    return;
                }
            }
            catch (RemoteFileException)
            {
                // Nachsehen ging nicht (Verbindung weg, Verzeichnis nicht lesbar): Dann scheitert auch der Upload
                // und sagt, warum.
            }
            finally
            {
                lock (_gate)
                {
                    edit.Asking = false;
                }
            }
        }

        Uploading?.Invoke(edit.Name, edit.Server);
        content = HashOf(edit.LocalPath);
        (string? Upload, (long Size, DateTimeOffset Modified)? Stamp, byte[]? Content) previous;
        lock (_gate)
        {
            // Beginnt dieser nicht, gilt wieder, was davor galt – auch ein Upload, der noch läuft.
            previous = (edit.Upload, edit.Stamp, edit.Content);

            // Läuft schon einer, bleibt der Stand von vor dem ersten: Was der brachte, ist nicht sicher dort.
            if (edit.Upload is null)
            {
                edit.Before = (edit.Stamp, edit.Content);
            }

            // Ab hier läuft einer, auch wenn seine Kennung erst gleich kommt: Bis dahin kann der vorige fertig werden. Dessen Ende
            // zählt dann nicht mehr (er legte sonst seinen Stand über den des neuen), und ein Nachsehen nach ihm setzt keinen Stand.
            (edit.Stamp, edit.Content, edit.Upload) = (null, content, string.Empty);
        }

        // Zurück unter dem Namen, den die Datei auf dem Server hat – hier kann sie anders heißen. Nur der Inhalt: Die Rechte der
        // Arbeitskopie sind die dieses Rechners (umask), mit „Zeit und Rechte erhalten“ würde aus 0600 am Server sonst 0644.
        string upload;
        try
        {
            upload = edit.Files.Upload(edit.LocalPath, RemotePath.Parent(edit.RemotePath) ?? RemotePath.Root, RemotePath.Name(edit.RemotePath), preserve: false);
        }
        catch
        {
            // Begonnen hat keiner: Ohne Kennung bliebe der Platzhalter für immer, und kein Ende gäbe den Stand von davor zurück. Lief
            // schon einer, behält er seine Kennung – sein Ende setzt den Stand –, und der Stand von vor ihm bleibt für den Fall, dass er
            // nicht fertig wird. Lief keiner, gilt wieder der Stand von davor.
            lock (_gate)
            {
                if (edit.Upload == string.Empty)
                {
                    (edit.Upload, edit.Stamp, edit.Content) = previous.Upload is null ? (null, edit.Before?.Stamp, edit.Before?.Content) : previous;
                    if (previous.Upload is null)
                    {
                        edit.Before = null;
                    }
                }
            }

            // Wurde der laufende fertig, solange er keine Kennung hatte, sieht das erst ein neuer Blick.
            if (previous.Upload is not null)
            {
                OnTransfersChanged();
            }

            throw;
        }

        lock (_gate)
        {
            edit.Upload = upload;
        }

        OnTransfersChanged();
    }

    // Ob die Datei am Server eine andere ist als die mit diesem Stand und diesem Inhalt. Nennt die Liste die Zeit nur grob
    // oder gar nicht, entscheidet der Inhalt; ist einer der beiden nicht bekannt, gilt sie nicht als unverändert.
    private static async Task<bool> ChangedAsync(Edit edit, (long Size, DateTimeOffset Modified) known, byte[]? content)
    {
        if (await EntryAsync(edit).ConfigureAwait(false) is not { } entry || (entry.Size, entry.Modified) != known)
        {
            return true;
        }

        if (entry.TimeTells)
        {
            return false;
        }

        try
        {
            return content is null
                || await RemoteContent.HashAsync(edit.Files, edit.RemotePath, entry.Size).ConfigureAwait(false) is not { } there
                || !there.AsSpan().SequenceEqual(content);
        }
        catch (RemoteFileException)
        {
            return true;
        }
    }

    // Die Datei am Server, wie die Liste ihres Verzeichnisses sie nennt; `null`, wenn es sie dort nicht mehr gibt.
    private static async Task<RemoteEntry?> EntryAsync(Edit edit)
    {
        var name = RemotePath.Name(edit.RemotePath);
        var entries = await edit.Files.ListAsync(RemotePath.Parent(edit.RemotePath) ?? RemotePath.Root).ConfigureAwait(false);
        return entries.FirstOrDefault(entry => entry.Name == name);
    }

    private static async Task<(long Size, DateTimeOffset Modified)?> StampAsync(Edit edit)
        => await EntryAsync(edit).ConfigureAwait(false) is { } entry ? (entry.Size, entry.Modified) : null;

    // Was in der lokalen Datei steht; `null`, wenn sie sich gerade nicht lesen lässt.
    private static byte[]? HashOf(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return SHA256.HashData(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task RefreshAsync(Edit edit)
    {
        try
        {
            var stamp = await StampAsync(edit).ConfigureAwait(false);
            lock (_gate)
            {
                // Nur wenn inzwischen kein weiterer Upload läuft – sonst wäre der Stand schon wieder überholt.
                if (edit.Upload is null)
                {
                    edit.Stamp = stamp;
                }
            }
        }
        catch (RemoteFileException)
        {
            // Ohne Stand wird beim nächsten Speichern nicht verglichen – wie vor dieser Prüfung.
        }
    }

    private sealed class Edit(IRemoteFileSystem files, string server, string remotePath, string localPath)
    {
        public IRemoteFileSystem Files { get; } = files;

        public string Server { get; } = server;

        public string RemotePath { get; } = remotePath;

        public string LocalPath { get; } = localPath;

        /// <summary>Der Name auf dem Server, wie er angezeigt wird.</summary>
        public string Name => Format.Visible(Core.RemotePath.Name(RemotePath));

        /// <summary>Kennung des Downloads, der die Datei holt.</summary>
        public string? Download { get; set; }

        public bool Launching { get; set; }

        /// <summary>Kennung des Uploads, der gerade läuft.</summary>
        public string? Upload { get; set; }

        /// <summary>Größe und Änderungszeit am Server, wie zuletzt gesehen; <c>null</c>: unbekannt, es wird nicht verglichen.</summary>
        public (long Size, DateTimeOffset Modified)? Stamp { get; set; }

        /// <summary>
        /// Was nach allem, was hier bekannt ist, in der Datei am Server steht (SHA-256): das Geholte oder zuletzt
        /// Hochgeladene; <c>null</c>: unbekannt.
        /// </summary>
        public byte[]? Content { get; set; }

        /// <summary>
        /// <see cref="Stamp"/> und <see cref="Content"/> von vor dem laufenden Upload; gelten wieder, wenn er nicht fertig wird.
        /// </summary>
        public ((long Size, DateTimeOffset Modified)? Stamp, byte[]? Content)? Before { get; set; }

        /// <summary>Der Benutzer wird gerade gefragt; ein weiteres Speichern wartet auf seine Antwort.</summary>
        public bool Asking { get; set; }

        /// <summary>Gesetzt, sobald die Datei im Editor offen ist.</summary>
        public IDisposable? Watch { get; set; }
    }
}

/// <summary>
/// Welches Programm gestartet wird – je System. Nie wird die Datei dem System zum Öffnen gegeben (<c>xdg-open</c>):
/// Dann bestimmte ihr Typ, also der Server, das Programm.
/// </summary>
public static class EditorChoice
{
    /// <summary>Die Editoren, nach denen unter Linux gesucht wird, wenn keiner eingestellt ist – in dieser Reihenfolge.</summary>
    public static IReadOnlyList<string> LinuxEditors { get; } = ["gnome-text-editor", "kate", "kwrite", "mousepad", "xed", "gedit"];

    /// <summary>Der eingestellte Editor, sonst der des Systems; <c>null</c>, wenn es keinen gibt.</summary>
    /// <param name="find">Findet unter Linux ein Programm nach seinem Namen (<see cref="ProgramFinder.Find"/>).</param>
    public static string? Editor(string? configured, SystemKind system, Func<string, string?> find)
        => !string.IsNullOrWhiteSpace(configured) ? Program(configured, system, find)
            : system == SystemKind.Windows ? ProcessEditorHost.DefaultEditor
            : LinuxEditors.Select(find).FirstOrDefault(path => path is not null);

    /// <summary>
    /// Was der Benutzer eingetragen hat, zum Starten. Unter Windows genau das; unter Linux ein absoluter Pfad oder ein
    /// Name, der im <c>PATH</c> gesucht wird – ein relativer Pfad hinge am aktuellen Ordner und gilt nicht.
    /// </summary>
    public static string? Program(string configured, SystemKind system, Func<string, string?> find)
        => system == SystemKind.Windows ? configured
            : configured.Trim() is var name && name.StartsWith('/') ? name
            : find(name);
}

/// <summary>
/// Der echte Rechner: startet den eingestellten Editor als Prozess und beobachtet die Datei mit dem Dateisystem.
/// </summary>
/// <param name="editorPath">Der eingestellte Editor; leer = der des Systems (<see cref="EditorChoice"/>).</param>
/// <param name="comparePath">Das eingestellte Vergleichsprogramm.</param>
/// <param name="system">Das System, nach dem sich die Auswahl richtet; sonst das laufende.</param>
/// <param name="find">Findet ein Programm nach seinem Namen; sonst <see cref="ProgramFinder.Find"/>.</param>
/// <param name="start">Startet einen Prozess und sagt, ob es ging; sonst wirklich.</param>
public sealed class ProcessEditorHost(
    Func<string> editorPath,
    Func<string>? comparePath = null,
    SystemKind? system = null,
    Func<string, string?>? find = null,
    Func<ProcessStartInfo, bool>? start = null) : IEditorHost
{
    private readonly SystemKind _system = system ?? HostSystem.Current;
    private readonly Func<string, string?> _find = find ?? ProgramFinder.Find;
    private readonly Func<ProcessStartInfo, bool> _start = start ?? Run;

    public bool HasEditor => !string.IsNullOrWhiteSpace(editorPath()) || EditorChoice.Editor(null, _system, _find) is not null;

    private static bool Run(ProcessStartInfo info)
    {
        using var process = Process.Start(info);
        return process is not null;
    }

    // Das Programm mit Argumenten als Liste, nie als Befehlszeile – die Namen der Dateien kommen vom Server.
    // UseShellExecute bleibt aus: Gestartet wird das Programm, nie das, was der Server geliefert hat.
    private bool TryStart(string program, IEnumerable<string> arguments)
    {
        try
        {
            var info = new ProcessStartInfo(program) { UseShellExecute = false };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            return _start(info);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Die Argumente für das Vergleichsprogramm: die beiden Dateien – bei VS Code mit <c>--diff</c> davor, sonst
    /// öffnete es sie nur nebeneinander. WinMerge, Beyond Compare, Meld und KDiff3 nehmen zwei Pfade.
    /// </summary>
    public static IReadOnlyList<string> CompareArguments(string program, string left, string right)
        => Path.GetFileNameWithoutExtension(program).ToLowerInvariant() is "code" or "code - insiders" or "codium" or "vscodium"
            ? ["--diff", left, right]
            : [left, right];

    /// <summary>
    /// Ein Skript für die Eingabeaufforderung. Das startet Windows über <c>cmd.exe</c>, und dort sind Zeichen wie
    /// <c>&amp;</c> und <c>%</c> in einem Dateinamen Befehle – die Namen kommen aber vom Server.
    /// </summary>
    public static bool IsScript(string program)
        => Path.GetExtension(program).ToLowerInvariant() is ".cmd" or ".bat" or ".ps1" or ".vbs" or ".js" or ".lnk";

    public CompareOutcome Compare(string left, string right)
    {
        var program = comparePath?.Invoke();
        if (string.IsNullOrWhiteSpace(program))
        {
            return CompareOutcome.NoProgram;
        }

        if (IsScript(program))
        {
            return CompareOutcome.NotAProgram;
        }

        return EditorChoice.Program(program, _system, _find) is { } found && TryStart(found, CompareArguments(found, left, right))
            ? CompareOutcome.Started
            : CompareOutcome.Failed;
    }

    /// <summary>Der Editor von Windows, wenn nichts eingestellt ist – dort überall vorhanden.</summary>
    public const string DefaultEditor = "notepad.exe";

    /// <summary>
    /// Ob sich ein Pfad einem Skript (<c>code.cmd</c>) als Argument geben lässt: nur Buchstaben, Ziffern, Leerzeichen
    /// und <c>. _ - \ / :</c>. Ein Skript startet Windows über <c>cmd.exe</c>, und dort sind <c>&amp;</c>,
    /// <c>%</c>, <c>^</c> oder Klammern im Namen Befehle – der Name aber kommt vom Server.
    /// </summary>
    public static bool IsPlainPath(string path)
        => path.All(character => char.IsLetterOrDigit(character) || character is ' ' or '.' or '_' or '-' or '\\' or '/' or ':');

    public bool Launch(string localPath)
    {
        // Ein Skript als Editor nur mit einem Namen ohne Sonderzeichen; und nur eine Datei – hat der Server statt
        // ihrer ein Verzeichnis geliefert, bekommt der Editor es nicht als Ordner zu öffnen.
        return EditorChoice.Editor(editorPath(), _system, _find) is { } editor
            && (!IsScript(editor) || IsPlainPath(localPath))
            && File.Exists(localPath)
            && TryStart(editor, [localPath]);
    }

    public IDisposable Watch(string localPath, Action saved) => new SaveWatcher(localPath, saved);
}

/// <summary>
/// Meldet ein Speichern erst, wenn die Datei kurz zur Ruhe gekommen ist: Editoren schreiben in mehreren
/// Schritten (leeren, schreiben, umbenennen), und jeder davon löst ein Ereignis aus.
/// <para>
/// Geht das Beobachten nicht (unter Linux sind die Beobachter je Benutzer knapp: „user limit … inotify instances“) oder läuft
/// es über, schaut er jede Sekunde selbst nach Größe und Zeit der Datei – still nichts mehr hochzuladen wäre schlimmer.
/// </para>
/// </summary>
internal sealed class SaveWatcher : IDisposable
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(1);

    private readonly TimeSpan _every;

    private readonly string _path;
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _timer;
    private readonly Lock _gate = new();
    private Timer? _poll;
    private (long Size, DateTime Written)? _seen;

    // Ein neuer Stand, den erst ein Blick sah; gemeldet wird er, wenn der nächste ihn wieder sieht.
    private (long Size, DateTime Written)? _moving;

    /// <param name="path">Die Datei.</param>
    /// <param name="saved">Wird nach jedem Speichern gerufen, beliebiger Thread.</param>
    /// <param name="enable">Schaltet die Ereignisse des Beobachters an; die Tests lassen das scheitern.</param>
    /// <param name="every">Wie oft er ohne Beobachter nachsieht; die Tests sehen selbst nach (<see cref="Look"/>).</param>
    public SaveWatcher(string path, Action saved, Action<FileSystemWatcher>? enable = null, TimeSpan? every = null)
    {
        _path = path;
        _every = every ?? Every;
        _timer = new Timer(_ => saved());
        _watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
        };
        _watcher.Changed += (_, _) => Touch();
        _watcher.Created += (_, _) => Touch();
        _watcher.Renamed += (_, _) => Touch();

        // Was dabei verloren ging, kann ein Speichern gewesen sein.
        _watcher.Error += (_, _) =>
        {
            Touch();
            Poll();
        };
        try
        {
            (enable ?? (watcher => watcher.EnableRaisingEvents = true))(_watcher);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Poll();
        }
    }

    public void Dispose()
    {
        _watcher.Dispose();
        lock (_gate)
        {
            _poll?.Dispose();
            _poll = null;
        }

        _timer.Dispose();
    }

    // Von jetzt an selbst nachsehen; was die Datei gerade ist, gilt als gesehen.
    private void Poll()
    {
        lock (_gate)
        {
            if (_poll is not null)
            {
                return;
            }

            _seen = Stamp();
            _poll = new Timer(_ => Look(), null, _every, _every);
        }
    }

    /// <summary>
    /// Einmal nachsehen (sonst der Timer). Gemeldet wird erst, wenn zwei Blicke nacheinander denselben neuen Stand sehen: Schreibt der
    /// Editor gerade noch, sähe der erste Blick eine halbe Datei, und die ginge hoch.
    /// </summary>
    internal void Look()
    {
        var now = Stamp();
        lock (_gate)
        {
            // Fehlt die Datei gerade (ein Editor schreibt sie neu), ist das kein Stand: Zwei Blicke ins Leere sind kein Speichern.
            if (_poll is null || now is null || now == _seen)
            {
                _moving = null;
                return;
            }

            if (_moving != now)
            {
                _moving = now;
                return;
            }

            (_seen, _moving) = (now, null);
        }

        Touch();
    }

    // Größe und Zeit der Datei; `null`, solange sie fehlt (ein Editor schreibt sie gerade neu).
    private (long Size, DateTime Written)? Stamp()
    {
        try
        {
            var file = new FileInfo(_path);
            return file.Exists ? (file.Length, file.LastWriteTimeUtc) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Touch()
    {
        try
        {
            _timer.Change(Quiet, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Das Ereignis kam, während aufgeräumt wurde.
        }
    }
}
