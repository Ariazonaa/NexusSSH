using Avalonia.Controls;
using Avalonia.Platform.Storage;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Dialogs;

/// <summary>
/// Dateien wählen: über das Portal des Desktops, wo es eins gibt und es rechtzeitig antwortet (<see cref="PortalFiles"/>), sonst über den
/// Dialog von GTK (Avalonia, <c>UseDBusFilePicker</c> ist aus). Immer nur ein Dialog: Solange einer offen ist oder auf das Portal gewartet
/// wird, öffnet ein zweiter Klick keinen weiteren. Zurück kommt nur ein Pfad auf diesem Rechner, absolut und ohne Steuerzeichen – was das
/// Portal sonst liefert (eine Adresse im Netz), taugt nicht als Datei.
/// </summary>
internal static class FilePicks
{
    /// <summary>Der Weg, den die App nimmt; die Tests bauen sich eigene.</summary>
    internal static Chooser Default { get; } = new(PortalFiles.PickAsync);

    /// <summary>Der Pfad, wenn er absolut ist und kein Steuerzeichen enthält; sonst <c>null</c>.</summary>
    internal static string? LocalPath(string? path)
        => path is { Length: > 0 } && Path.IsPathFullyQualified(path) && !path.Any(char.IsControl) ? path : null;

    /// <summary>Was das Portal als Adresse nennt, als Pfad dieses Rechners; <c>null</c>, wenn es keiner ist.</summary>
    internal static string? LocalPath(Uri? uri)
        => uri is { IsAbsoluteUri: true, IsFile: true, IsUnc: false } && (uri.Host.Length == 0 || uri.IsLoopback) ? LocalPath(uri.LocalPath) : null;

    /// <summary>Die gewählten Dateien, die als Pfad taugen; leer bei Abbruch.</summary>
    /// <param name="patterns">Muster wie <c>*.json</c>; ohne Angabe jede Datei.</param>
    public static async Task<IReadOnlyList<string>> OpenAsync(TopLevel? top, string title, bool many = false, IReadOnlyList<string>? patterns = null)
    {
        if (top is null)
        {
            return [];
        }

        return await Default.PickAsync(new PickAsk(PickKind.Open, title, many, title, patterns), Parent(top), async () =>
        {
            var options = new FilePickerOpenOptions { Title = title, AllowMultiple = many };
            if (patterns is { Count: > 0 })
            {
                options.FileTypeFilter = [new FilePickerFileType(title) { Patterns = [.. patterns] }];
            }

            var files = await top.StorageProvider.OpenFilePickerAsync(options);
            return [.. files.Select(file => file.TryGetLocalPath())];
        });
    }

    /// <summary>Ein Ordner dieses Rechners; <c>null</c> bei Abbruch oder wenn er kein Pfad auf diesem Rechner ist.</summary>
    /// <param name="start">Wo der Dialog beginnt, solange es den Ordner gibt.</param>
    public static async Task<string?> FolderAsync(TopLevel? top, string title, string? start = null)
    {
        if (top is null)
        {
            return null;
        }

        start = start is { Length: > 0 } && Directory.Exists(start) ? start : null;
        var folders = await Default.PickAsync(new PickAsk(PickKind.Folder, title, Folder: start), Parent(top), async () =>
        {
            var options = new FolderPickerOpenOptions { Title = title };
            if (start is not null)
            {
                options.SuggestedStartLocation = await top.StorageProvider.TryGetFolderFromPathAsync(start);
            }

            var chosen = await top.StorageProvider.OpenFolderPickerAsync(options);
            return [.. chosen.Select(folder => folder.TryGetLocalPath())];
        });
        return folders is [var folder, ..] ? folder : null;
    }

    /// <summary>Wohin gespeichert wird; <c>null</c> bei Abbruch oder wenn der Ort kein Pfad auf diesem Rechner ist.</summary>
    public static Task<string?> SaveAsync(TopLevel? top, string title, string name, string extension)
        => SaveAsync(top, title, name + extension, title, [extension]);

    /// <summary>
    /// Wie oben; <paramref name="name"/> samt Endung, <paramref name="kind"/> benennt die Endungen, ohne <paramref name="title"/> nennt der
    /// Dialog seinen eigenen. Fehlt dem gewählten Namen eine Endung, bekommt er die erste (<see cref="WithExtension"/>).
    /// </summary>
    public static async Task<string?> SaveAsync(TopLevel? top, string? title, string name, string kind, IReadOnlyList<string> extensions)
    {
        if (top is null)
        {
            return null;
        }

        var patterns = extensions.Select(extension => "*" + extension).ToList();
        var files = await Default.PickAsync(new PickAsk(PickKind.Save, title ?? string.Empty, Filter: kind, Patterns: patterns, Name: name), Parent(top), async () =>
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = name,
                // Keine Endung von Avalonia: Es hängte sie nach der Frage nach dem Überschreiben an (siehe WithExtension).
                FileTypeChoices = [new FilePickerFileType(kind) { Patterns = patterns }],
                ShowOverwritePrompt = true,
            });
            return [file?.TryGetLocalPath()];
        });
        return files is [var path, ..] ? WithExtension(path, extensions[0]) : null;
    }

    /// <summary>
    /// Ein Name ohne Endung bekommt <paramref name="extension"/> – außer es gibt die Datei mit der Endung schon: Nach ihr hat der Dialog
    /// nicht gefragt, sie würde ungefragt überschrieben. Dann bleibt der Name, wie er gewählt wurde.
    /// </summary>
    internal static string WithExtension(string path, string extension)
        => Path.HasExtension(path) || File.Exists(path + extension) ? path : path + extension;

    // Das Fenster, über dem das Portal seinen Dialog zeigt; ohne Kennung zeigt es ihn ohne.
    private static string Parent(TopLevel top)
        => top.TryGetPlatformHandle() is { HandleDescriptor: "XID" } handle ? $"x11:{handle.Handle:x}" : string.Empty;

    /// <summary>Erst das Portal, dann GTK; immer nur ein Dialog.</summary>
    internal sealed class Chooser(Func<PickAsk, string, CancellationToken, Task<PortalAnswer>> portal)
    {
        private readonly Lock _gate = new();

        // Die Wahl, die gerade läuft, und solange sie auf das Portal wartet, wie man sie aufgibt.
        private Task _running = Task.CompletedTask;
        private CancellationTokenSource? _waiting;

        // Hat das Portal einmal versagt, wählt in diesem Lauf GTK: Sonst wartete jede Wahl erst die Frist ab.
        private volatile bool _portalFailed;

        /// <summary>
        /// Die gewählten Pfade dieses Rechners. Ist schon ein Dialog von GTK offen, gleich leer und ohne Dialog. Wartet eine Wahl noch auf
        /// das Portal – auch auf eines, das sie angenommen hat und nie einen Dialog zeigt –, gibt ein weiterer Klick sie auf: Die Anfrage
        /// wird geschlossen, und GTK wählt. <paramref name="gtk"/> wählt über GTK und nennt Pfade, wie Avalonia sie hat (geprüft wird hier).
        /// </summary>
        public async Task<IReadOnlyList<string>> PickAsync(PickAsk ask, string parent, Func<Task<IReadOnlyList<string?>>> gtk)
        {
            var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task before;
            lock (_gate)
            {
                if (!_running.IsCompleted)
                {
                    if (_waiting is not { } waiting)
                    {
                        return [];
                    }

                    // Wer danach noch klickt, findet einen Dialog von GTK vor (oder gleich einen).
                    _waiting = null;
                    _portalFailed = true;
                    waiting.Cancel();
                }

                before = _running;
                _running = mine.Task;
            }

            try
            {
                await before;
                if (!_portalFailed)
                {
                    using var giveUp = new CancellationTokenSource();
                    lock (_gate)
                    {
                        _waiting = giveUp;
                    }

                    var answer = await portal(ask, parent, giveUp.Token);
                    lock (_gate)
                    {
                        _waiting = null;
                    }

                    switch (answer)
                    {
                        // Aufgegeben: Der nächste Klick wählt.
                        case PortalAnswer when giveUp.IsCancellationRequested:
                            return [];
                        case PortalAnswer.Chosen chosen:
                            return Checked(ask, chosen.Uris.Select(uri => LocalPath(Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ? parsed : null)));
                        case PortalAnswer.Cancelled:
                            return [];
                        default:
                            _portalFailed = true;
                            break;
                    }
                }

                return Checked(ask, await gtk());
            }
            finally
            {
                mine.SetResult();
            }
        }

        private static List<string> Checked(PickAsk ask, IEnumerable<string?> paths)
            => [.. paths.Select(LocalPath).OfType<string>().Where(path => ask.Kind != PickKind.Folder || Directory.Exists(path))];
    }
}
