using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.App.Views;

/// <summary>
/// Einträge des Servers in einen Ordner dieses Rechners laden – nach den Fragen, die jeder Download stellt: ob
/// dort etwas überschrieben würde und welche Ausschlüsse gelten. Für die lokale Spalte der Ansicht „Zwei Spalten“
/// und für das Ablegen im Explorer.
/// </summary>
internal static class FolderDownload
{
    /// <summary>Liefert, ob geladen wird (und nicht abgebrochen wurde oder nichts zu laden war).</summary>
    /// <param name="place">Woher: Gibt es den Ort nach den Fragen nicht mehr, geschieht nichts.</param>
    public static async Task<bool> AskAndStartAsync(FilesPlace place, IReadOnlyList<RemoteEntry> entries, string folder, Func<ExistingRule, IReadOnlyList<string>?, bool> start)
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
            if (await App.Dialogs.AskExistingAsync(L.Get("OverwriteLocalText", string.Join(", ", existing.Select(Format.Visible))), App.Shell.Settings) is not { } chosen)
            {
                return false;
            }

            rule = chosen;
        }

        if (!await IsStillAsync(place)
            || await App.Dialogs.AskExcludesAsync(App.Shell.ExcludeRules, rules => files.FindExcludedAsync(rules, wanted, place)) is not { } exclude
            || !await IsStillAsync(place))
        {
            return false;
        }

        return start(rule, exclude);
    }

    /// <summary>
    /// Ob auf dem gemerkten Ordner noch gehandelt werden darf (<see cref="ShellViewModel.IsStill"/>). Wenn nicht, sagt es ein
    /// Dialog: Wer etwas bestätigt oder angestoßen hat, soll nicht glauben, es sei geschehen.
    /// </summary>
    public static async Task<bool> IsStillAsync(FilesPlace place)
    {
        if (App.Shell.IsStill(place))
        {
            return true;
        }

        await App.Dialogs.ShowMessageAsync(ShellViewModel.NameOf(place), ShellViewModel.GoneText(place));
        return false;
    }

    /// <summary>Wie <see cref="AskAndStartAsync"/>, geladen wird in <paramref name="folder"/>.</summary>
    public static Task<bool> AskAndStartAsync(FilesPlace place, IReadOnlyList<RemoteEntry> entries, string folder)
        => AskAndStartAsync(place, entries, folder, (rule, exclude) =>
        {
            place.Files.Download([.. entries.Where(entry => entry.IsTransferable)], folder, rule, exclude, place);
            return true;
        });
}
