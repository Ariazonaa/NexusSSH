using Avalonia.Controls;
using NexusSSH.Core;
using NexusSSH.Core.Extensions;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Plugins;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Views;

// Erweiterungspakete und Plugins von außen, wie unter Windows: Die Datei wird gelesen und geprüft (Core bzw. der Kern), die Vorschau zeigt,
// was drin ist, und erst danach wird installiert. Eigene Schemata, Befehle und Regeln gehen als Paket hinaus. Was aus einer Datei kommt,
// steht nur gesäubert da.
public sealed partial class SettingsView
{
    /// <summary>Wählt, wohin gespeichert wird (Titel, Vorschlag, Endung); die Tests antworten selbst. <c>null</c>: nichts gewählt.</summary>
    internal Func<string, string, string, Task<string?>> PickSave { get; set; } = (_, _, _) => Task.FromResult<string?>(null);

    private void PreparePackages()
    {
        PickSave = (title, name, extension) => FilePicks.SaveAsync(TopLevel.GetTopLevel(this), title, name, extension);
        ExtensionAddButton.Click += (_, _) => _ = Logged(AddExtensionAsync());
        ExtensionSaveButton.Click += (_, _) => _ = Logged(SaveExtensionAsync());
        PluginAddButton.Click += (_, _) => _ = Logged(AddPluginAsync());
    }

    // Ein Paket von außen: lesen (nur eine gewöhnliche Datei, nie über die Grenze), prüfen, zeigen, was drin ist, erst dann installieren.
    private async Task AddExtensionAsync()
    {
        if (await PickFiles(Picker(L.Get("ExtensionAdd")), ["*" + ExtensionFormat.FileExtension]) is not [var path, ..] || TopLevel.GetTopLevel(this) is not Window window)
        {
            return;
        }

        string? text = null;
        if (ChosenFile.Read(path, ExtensionFormat.MaxLength, out var error) is { } bytes)
        {
            using var reader = new StreamReader(new MemoryStream(bytes));
            text = await reader.ReadToEndAsync();
        }

        var name = Format.Visible(Path.GetFileName(path));
        if (ShellViewModel.ReadExtension(text, out var problem) is not { } package)
        {
            ShowStatus(ExtensionStatus, L.Get("ExtensionUnreadable", name, Format.VisibleText(error ?? problem ?? string.Empty)));
            return;
        }

        if (await _dialogs.ConfirmExtensionAsync(window, package, _shell.InstalledExtension(package.Id)))
        {
            var shown = Format.Visible(package.Name);
            ShowStatus(ExtensionStatus, _shell.InstallExtension(package) ? L.Get("ExtensionInstalled", shown) : L.Get("ExtensionNotInstalled", shown));
        }
    }

    // Eigene Schemata, Befehle und Regeln als Paket, zum Weitergeben – keine Server, keine Passwörter.
    private async Task SaveExtensionAsync()
    {
        if (TopLevel.GetTopLevel(this) is not Window window
            || await _dialogs.AskOwnPackageAsync(window, Settings, _shell.HighlightRules.Count) is not { } choice)
        {
            return;
        }

        if (_shell.OwnPackage(choice.Name, choice.Author, choice.Themes, choice.Snippets, choice.Highlights) is not { } package)
        {
            ShowStatus(ExtensionStatus, L.Get("ExtensionNothingToSave"));
            return;
        }

        if (await PickSave(Picker(L.Get("ExtensionSaveOwn")), package.Id, ExtensionFormat.FileExtension) is not { } path)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(path, ExtensionFormat.Write(package));
            ShowStatus(ExtensionStatus, L.Get("ExtensionSaved", Format.Visible(Path.GetFileName(path)), package.Summary));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowStatus(ExtensionStatus, L.Get("ExtensionNotSaved", Format.VisibleText(exception.Message)));
        }
    }

    // Ein Plugin von außen: Der Kern liest und prüft es – vorher sagt die App, ob dort eine gewöhnliche Datei liegt (eine FIFO hielte den
    // Kern an). Die Vorschau zeigt seine Rechte zum Anhaken, von Haus aus keines.
    private async Task AddPluginAsync()
    {
        if (await PickFiles(Picker(L.Get("PluginAdd")), ["*" + PluginStore.FileExtension]) is not [var path, ..] || TopLevel.GetTopLevel(this) is not Window window)
        {
            return;
        }

        var name = Format.Visible(Path.GetFileName(path));
        string? problem = ChosenFile.Problem(path);
        if (problem is not null || _shell.InspectPlugin(path, out problem) is not { } found)
        {
            ShowStatus(PluginStatus, L.Get("PluginUnreadable", name, Format.VisibleText(problem ?? string.Empty)));
            return;
        }

        if (await _dialogs.ConfirmPluginAsync(window, found.Manifest, found.Inspection, _shell.InstalledPlugin(found.Manifest.Id)) is { } granted)
        {
            var shown = Format.Visible(found.Manifest.Name);
            ShowStatus(PluginStatus, _shell.InstallPlugin(path, found.Manifest, found.Inspection, granted) ? L.Get("PluginInstalled", shown) : L.Get("PluginNotInstalled", shown));
        }
    }

    // Der Titel des Dateidialogs: der Text des Knopfs ohne die Punkte am Ende.
    private static string Picker(string button) => button.TrimEnd('…', ' ');

    private static void ShowStatus(TextBlock status, string text)
    {
        status.Text = text;
        status.IsVisible = true;
    }
}
