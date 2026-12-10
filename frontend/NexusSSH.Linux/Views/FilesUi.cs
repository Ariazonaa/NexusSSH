using Avalonia.Controls;
using Avalonia.Input;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Was die Ansichten der Dateien vom Fenster brauchen: Fragen, Dateiwahl, das Protokoll und die Fragen, die jeder Transfer stellt
/// (überschreiben? Ausschlüsse?). Wer gefragt hat, handelt danach auf dem gemerkten Ort (<see cref="FilesPlace"/>) – und gibt es den nicht
/// mehr, sagt es ein Dialog, statt still nichts zu tun.
/// </summary>
internal sealed class FilesUi(ShellViewModel shell, DialogService dialogs, AppLog log, Func<Window> window)
{
    public ShellViewModel Shell => shell;

    public DialogService Dialogs => dialogs;

    /// <summary>Das Fenster, über dem gefragt wird.</summary>
    public Window Window => window();

    /// <summary>Dateien wählen (Titel, mehrere); leer bei Abbruch. Die Tests antworten selbst.</summary>
    public Func<string, bool, Task<IReadOnlyList<string>>> PickFiles { get; set; } = (title, many) => FilePicks.OpenAsync(window(), title, many);

    /// <summary>Einen Ordner wählen (Titel, wo begonnen wird); <c>null</c> bei Abbruch. Die Tests antworten selbst.</summary>
    public Func<string, string?, Task<string?>> PickFolder { get; set; } = (title, start) => FilePicks.FolderAsync(window(), title, start);

    /// <summary>Text in die Zwischenablage (mit Frist); die Tests lesen mit.</summary>
    public Func<string, Task> SetClipboard { get; set; } = text => CopyAsync(window(), text);

    /// <summary>Legt Text mit Frist in die Zwischenablage; <c>false</c>, wenn sie nicht rechtzeitig antwortet.</summary>
    internal static Task<bool> CopyAsync(Window owner, string text, TimeSpan? patience = null, Func<DataTransfer, Task>? write = null)
    {
        var limit = patience ?? ManagePages.ClipboardPatience;
        return write is not null
            ? ManagePages.CopyWithPatienceAsync(write, text, limit)
            : ManagePages.CopyAsync(owner, text, limit);
    }

    /// <summary>Gibt dem aktiven Reiter den Fokus: Was ihn hatte, verschwindet gleich.</summary>
    public Action FocusTabs { get; set; } = () => { };

    /// <summary>Führt es aus und schreibt ins Protokoll, was dabei schiefging – niemand sonst wartet darauf.</summary>
    public async void Run(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception exception)
        {
            log.Write(exception);
        }
    }

    /// <summary>
    /// Ob sich ein abgelegter Pfad übertragen lässt (<see cref="DroppedFiles.IsPlain"/>). Sieht auf der Platte nach, deshalb nie auf dem
    /// Thread der Oberfläche (<see cref="UsableAsync"/>). Die Tests stellen es.
    /// </summary>
    public Func<string, bool> IsPlain { get; set; } = DroppedFiles.IsPlain;

    /// <summary>
    /// Was aus einem anderen Programm abgelegt wurde: die Pfade, wenn es nur Dateien dieses Rechners sind (<see cref="DroppedFiles.Paths"/>,
    /// ohne auf die Platte zu sehen); sonst <c>null</c>, und das Protokoll sagt, dass nichts genommen wurde. Danach
    /// <see cref="UsableAsync"/>.
    /// </summary>
    public IReadOnlyList<string>? Dropped(DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File))
        {
            return null;
        }

        if (DroppedFiles.Paths(e.DataTransfer.TryGetFiles()?.Select(item => item.Path) ?? []) is { } paths)
        {
            return paths;
        }

        shell.Log(L.Get("DropRejected"), LogSeverity.Warning);
        return null;
    }

    /// <summary>
    /// Die abgelegten Pfade, wenn jeder ein Ordner oder eine gewöhnliche Datei ist – nachgesehen abseits der Oberfläche: Ein hängendes
    /// Netzlaufwerk hält so nur diesen Transfer auf, nicht das Fenster. Sonst <c>null</c>, und das Protokoll sagt es.
    /// </summary>
    public async Task<IReadOnlyList<string>?> UsableAsync(IReadOnlyList<string> paths)
    {
        var plain = IsPlain;
        if (await Task.Run(() => paths.All(plain)))
        {
            return paths;
        }

        shell.Log(L.Get("DropRejected"), LogSeverity.Warning);
        return null;
    }

    /// <summary>Ob auf dem gemerkten Ordner noch gehandelt werden darf (<see cref="ShellViewModel.IsStill"/>); wenn nicht, sagt es ein Dialog.</summary>
    public async Task<bool> IsStillAsync(FilesPlace place)
    {
        if (shell.IsStill(place))
        {
            return true;
        }

        await dialogs.TellInAsync(Window, ShellViewModel.NameOf(place), ShellViewModel.GoneText(place));
        return false;
    }

    /// <summary>
    /// Lädt Dateien und Ordner dieses Rechners in den gemerkten Ordner – nach den Fragen nach Vorhandenem und nach den Ausschlüssen.
    /// <c>false</c>, wenn nichts geladen wird.
    /// </summary>
    public async Task<bool> UploadAsync(FilesPlace place, IReadOnlyList<string> paths)
    {
        var files = place.Files;
        if (paths.Count == 0 || !await IsStillAsync(place))
        {
            return false;
        }

        var rule = ExistingRule.Overwrite;
        var existing = files.ExistingNames(paths.Select(path => Path.GetFileName(Path.TrimEndingDirectorySeparator(path))), place);
        if (existing.Count > 0)
        {
            if (await dialogs.AskExistingAsync(Window, L.Get("OverwriteRemoteText", string.Join(", ", existing.Select(Format.Visible))), shell.Settings) is not { } chosen)
            {
                return false;
            }

            rule = chosen;
        }

        if (!await IsStillAsync(place)
            || await dialogs.AskExcludesAsync(Window, shell.ExcludeRules, rules => ShellViewModel.FindExcludedLocallyAsync(rules, paths)) is not { } exclude
            || !await IsStillAsync(place))
        {
            return false;
        }

        files.Upload(paths, rule, exclude, place);
        return true;
    }

    /// <summary>
    /// Lädt Einträge des Servers in einen Ordner dieses Rechners – nach denselben Fragen. <paramref name="start"/> startet ihn; ohne
    /// Angabe der Dateibrowser selbst. <c>false</c>, wenn nichts geladen wird.
    /// </summary>
    public async Task<bool> DownloadAsync(FilesPlace place, IReadOnlyList<RemoteEntry> entries, string folder, Func<ExistingRule, IReadOnlyList<string>?, bool>? start = null)
    {
        var files = place.Files;
        var wanted = entries.Where(entry => entry.IsTransferable).ToList();
        if (wanted.Count == 0 || !await IsStillAsync(place))
        {
            return false;
        }

        var rule = ExistingRule.Overwrite;
        var existing = files.ExistingLocally(wanted, folder, place);
        if (existing.Count > 0)
        {
            if (await dialogs.AskExistingAsync(Window, L.Get("OverwriteLocalText", string.Join(", ", existing.Select(Format.Visible))), shell.Settings) is not { } chosen)
            {
                return false;
            }

            rule = chosen;
        }

        if (!await IsStillAsync(place)
            || await dialogs.AskExcludesAsync(Window, shell.ExcludeRules, rules => files.FindExcludedAsync(rules, wanted, place)) is not { } exclude
            || !await IsStillAsync(place))
        {
            return false;
        }

        if (start is not null)
        {
            return start(rule, exclude);
        }

        files.Download(wanted, folder, rule, exclude, place);
        return true;
    }
}
