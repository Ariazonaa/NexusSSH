using System.Text.RegularExpressions;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Die Pause der ersten Taste gilt nur Bestätigungen, die von selbst oder von außen aufgehen (Link, Konflikt beim
/// Speichern). Was der Benutzer selbst ausgelöst hat (Verwerfen, Update, Löschen, Schließen, Einfügen), nimmt schon
/// die erste Taste an – auch unter Windows.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed partial class ConfirmPauseTests
{
    private static readonly string AppSources = Path.Combine(AppContext.BaseDirectory, "Sources", "App");

    [GeneratedRegex(@"\bConfirmAsync\s*\(")]
    private static partial Regex PausedConfirmCall();

    [Fact]
    public async Task User_triggered_confirmations_in_core_do_not_pause()
    {
        var prompts = new FakePrompts { Confirm = false };
        var backend = new MockBackend();
        using var folder = new TempFolder();
        var repo = UpdateCheck.Repository;
        var sha = new string('a', 64);
        UpdateAsset Asset(string name) => new(name, 1024, sha, new Uri($"https://github.com/{repo}/releases/download/v0.7.0/{name}"));
        var update = new UpdateInfo("0.7.0", "NexusSSH 0.7.0", $"https://github.com/{repo}/releases/tag/v0.7.0")
        {
            Tag = "v0.7.0",
            Assets = [Asset("NexusSSH-Setup-0.7.0.exe"), Asset("NexusSSH-Setup-0.7.0-arm64.exe")],
        };

        L.Init(AppLanguage.English);
        using var shell = new ShellViewModel(backend, new ImmediateDispatcher(), new AppSettings(), prompts, updates: new FixedUpdate(update)) { DataRoot = folder.Path };
        await shell.CheckForUpdatesAsync(manual: true);
        using var http = new HttpClient();
        shell.ConfigureUpdates(new DummyInstaller(folder.Path), new UpdateDownloader(http), repo);

        // Benutzer klickt „Jetzt aktualisieren“.
        await shell.InstallUpdateAsync();

        // Benutzer verlässt oder schließt den Editor mit ungespeicherten Änderungen.
        var session = shell.OpenSession(backend.GetProfiles().Single(profile => profile.Id == "web01"));
        session.Start();
        await session.Files.LoadAsync();
        var files = (MockRemoteFileSystem)session.Files.FileSystem!;
        files.Content("/var/www/app.conf", "one\n");
        var entry = new RemoteEntry("app.conf", false, 4, DateTimeOffset.Now);
        shell.OpenViewer(session, entry);
        await shell.Viewer!.LoadAsync();
        await shell.Viewer.EditAsync();
        shell.Viewer.EditText = "two\n";

        Assert.False(await shell.LeaveEditorAsync());
        Assert.False(await shell.CloseViewerAsync());

        Assert.Equal(3, prompts.Confirmations.Count);
        Assert.All(prompts.Confirmations, asked => Assert.False(asked.Paused, asked.Title));
    }

    [Fact]
    public async Task Unexpected_confirmations_in_core_pause()
    {
        var prompts = new FakePrompts { Confirm = false };
        var backend = new MockBackend();
        var editor = new FakeEditorHost();
        using var folder = new TempFolder();
        L.Init(AppLanguage.English);
        using var shell = new ShellViewModel(backend, new ImmediateDispatcher(), new AppSettings(), prompts, editor, folder.Path) { DataRoot = folder.Path };

        // 1. Link von außen (ssh://).
        Assert.Null(await shell.OpenLaunchAsync(LaunchRequest.Parse("ssh://deploy@build.example")!));

        // 2. Konflikt beim Speichern im eingebauten Editor (Server änderte die Datei unterdessen).
        var files = new MockRemoteFileSystem("/etc");
        files.Content("/etc/app.conf", "one\n", hoursAgo: 5);
        var viewer = new FileViewerViewModel(files, prompts, "web01", "/etc/app.conf");
        await viewer.LoadAsync();
        await viewer.EditAsync();
        viewer.EditText = "mine\n";
        files.Content("/etc/app.conf", "theirs\n", hoursAgo: 0);
        Assert.False(await viewer.SaveAsync());

        // Der Konflikt im externen Editor fragt über denselben Weg (ConfirmAsync); er braucht hier einen Arbeitsordner, den
        // der Kern nur annimmt, wenn er dem Benutzer allein gehört – das prüft WorkFoldersTests, nicht dieser Test.
        Assert.Equal(2, prompts.Confirmations.Count);
        Assert.All(prompts.Confirmations, asked => Assert.True(asked.Paused, asked.Title));
    }

    // Die WinUI-App läuft hier nicht; am Quelltext wird festgehalten, dass DialogService zwischen pausierter
    // (IUserPrompts.ConfirmAsync) und direkter Bestätigung (ConfirmDirectAsync) trennt und kein Bedienelement der
    // Windows-App mehr die pausierte Variante ruft.
    [Fact]
    public void Windows_dialog_service_pauses_only_unexpected_confirmations()
    {
        var dialogService = File.ReadAllText(Path.Combine(AppSources, "Dialogs", "DialogService.cs"));

        Assert.Contains("ConfirmAsync(title, text, confirm, pause: true)", dialogService, StringComparison.Ordinal);
        Assert.Contains("ConfirmDirectAsync(string title, string text, string confirm)", dialogService, StringComparison.Ordinal);
        Assert.Contains("ConfirmAsync(title, text, confirm, pause: false)", dialogService, StringComparison.Ordinal);
        Assert.Contains("pause ? Paused(dialog) : dialog", dialogService, StringComparison.Ordinal);

        // In DialogService.cs darf ConfirmAsync nur in der eigenen Methode und deren Weiterleitung stehen – nicht in ConfirmDeleteAsync.
        var ownCalls = PausedConfirmCall().Matches(dialogService).Count;
        Assert.Equal(4, ownCalls);

        // Keine andere Datei der Windows-App ruft die pausierte ConfirmAsync-Methode.
        var wrong = Directory.EnumerateFiles(AppSources, "*.cs", SearchOption.AllDirectories)
            .Where(file => !string.Equals(Path.GetFileName(file), "DialogService.cs", StringComparison.Ordinal))
            .Where(file => PausedConfirmCall().IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(AppSources, file))
            .ToList();

        Assert.Empty(wrong);
    }

    private sealed class FixedUpdate(UpdateInfo update) : IUpdateService
    {
        public Task<UpdateInfo?> CheckAsync(Version current, CancellationToken cancellationToken = default) => Task.FromResult<UpdateInfo?>(update);
    }

    private sealed class DummyInstaller(string directory) : IUpdateInstaller
    {
        public bool CanInstall => true;

        public string DownloadDirectory => directory;

        public void Start(string setupPath)
        {
        }
    }
}
