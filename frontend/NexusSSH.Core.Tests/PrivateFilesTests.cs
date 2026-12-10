using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusSSH.Core.Backend;
using NexusSSH.Core.Extensions;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Plugins;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Was die App in ihren Datenordner schreibt, gehört unter Linux dem Benutzer allein – auch mit der umask 002 von Debian, bei der die
/// Gruppe sonst schreiben dürfte (und der Warnbalken der App recht hätte). Die <c>umask</c> gilt für den ganzen Prozess, deshalb
/// läuft das in der Collection, neben der nichts anderes läuft.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class PrivateFilesTests : IDisposable
{
    private const string OnlyLinux = "Rechte und umask gibt es nur unter Unix";

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateFolder = PrivateFile | UnixFileMode.UserExecute;
    private const UnixFileMode Shared = PrivateFile | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead;

    private readonly TempFolder _temp = new();
    private readonly uint? _umask;

    public PrivateFilesTests()
    {
        L.Init(AppLanguage.English);
        _umask = OperatingSystem.IsLinux() ? SetUmask(0x2) : null; // 002: die Gruppe darf schreiben
    }

    public void Dispose()
    {
        if (_umask is { } mask)
        {
            SetUmask(mask);
        }

        _temp.Dispose();
    }

    [DllImport("libc.so.6", EntryPoint = "umask")]
    private static extern uint SetUmask(uint mask);

    private string Data => Path.Combine(_temp.Path, "data");

    private static UnixFileMode Mode(string path) => new FileInfo(path).UnixFileMode;

    [Fact]
    public void Everything_the_app_writes_into_its_data_folder_is_for_the_user_alone()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);

        new SettingsStore(Path.Combine(Data, "settings.json")).Save(new AppSettings());
        SavedTransfers.Write(Path.Combine(Data, "transfers.json"), []);
        new ExtensionStore(Path.Combine(Data, "extensions")).SetDisabled("example.pack", true);
        var source = _temp.File("plugin.wasm", "\0asm");
        var plugins = new PluginStore(Path.Combine(Data, "plugins"));
        plugins.Install("example.disks", source, Convert.ToHexStringLower(SHA256.HashData("\0asm"u8)), []);
        plugins.WriteData("example.disks", "{}");
        new AppLog(Path.Combine(Data, "logs", "app.log")).Write(new InvalidOperationException("test"));
        using (var queue = new MockTransferQueue())
        using (new TransferJournal(queue, Path.Combine(Data, "logs", "transfers.csv"), () => true, separator: ','))
        {
            queue.Complete(queue.Add("report.pdf", "web01", TransferDirection.Upload, 10));
        }

        string[] files =
        [
            "settings.json", "transfers.json", Path.Combine("extensions", "state.json"), Path.Combine("plugins", "example.disks.nxplugin"),
            Path.Combine("plugins", "state.json"), Path.Combine("plugins", "data", "example.disks.json"), Path.Combine("logs", "app.log"),
            Path.Combine("logs", "transfers.csv"),
        ];
        Assert.All(files, file => Assert.Equal((file, PrivateFile), (file, Mode(Path.Combine(Data, file)))));
        Assert.All(
            ["extensions", "plugins", Path.Combine("plugins", "data"), "logs"],
            folder => Assert.Equal((folder, PrivateFolder), (folder, Mode(Path.Combine(Data, folder)))));
    }

    // Eine Datei, die vorher offener war, und eine Nachbardatei von einem Absturz: Was danach dasteht, ist neu angelegt.
    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_file_that_is_replaced_is_for_the_user_alone_afterwards()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        Directory.CreateDirectory(Data);
        var settings = Path.Combine(Data, "settings.json");
        foreach (var file in new[] { settings, settings + ".tmp" })
        {
            File.WriteAllText(file, "{}");
            File.SetUnixFileMode(file, Shared);
        }

        new SettingsStore(settings).Save(new AppSettings());

        Assert.Equal(PrivateFile, Mode(settings));
        Assert.Contains("\"WindowWidth\"", File.ReadAllText(settings), StringComparison.Ordinal);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void Old_shared_permissions_on_own_data_files_are_tightened_while_foreign_files_links_and_custom_modes_stay()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), OnlyLinux);
        const UnixFileMode oldFolder = PrivateFolder | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        const UnixFileMode customFile = PrivateFile | UnixFileMode.GroupRead;
        const UnixFileMode customRoot = PrivateFolder | UnixFileMode.GroupRead;

        Directory.CreateDirectory(Data);
        File.SetUnixFileMode(Data, customRoot);

        string[] ownFolders = ["logs", "extensions", "plugins", Path.Combine("plugins", "data")];
        foreach (var sub in ownFolders)
        {
            var full = Path.Combine(Data, sub);
            Directory.CreateDirectory(full);
            File.SetUnixFileMode(full, oldFolder);
        }

        string[] ownFiles =
        [
            "settings.json",
            "settings.json.unreadable-1",
            "profiles.json",
            "known_hosts",
            "keyring-test.lock",
            Path.Combine("logs", "app.log"),
            Path.Combine("logs", "transfers.csv"),
            Path.Combine("extensions", "state.json"),
            Path.Combine("plugins", "state.json"),
            Path.Combine("plugins", "data", "example.json"),
        ];
        foreach (var file in ownFiles)
        {
            var full = Path.Combine(Data, file);
            File.WriteAllText(full, "{}");
            File.SetUnixFileMode(full, Shared);
        }

        // Bewusst andere Rechte, fremde Einträge und Verweise bleiben unberührt.
        var custom = Path.Combine(Data, "transfers.json");
        File.WriteAllText(custom, "[]");
        File.SetUnixFileMode(custom, customFile);

        var foreignFile = Path.Combine(Data, "user-notes.txt");
        File.WriteAllText(foreignFile, "mine");
        File.SetUnixFileMode(foreignFile, Shared);

        var foreignFolder = Path.Combine(Data, "custom");
        Directory.CreateDirectory(foreignFolder);
        File.SetUnixFileMode(foreignFolder, oldFolder);

        var outside = _temp.File("outside.json", "{}");
        File.SetUnixFileMode(outside, Shared);
        File.CreateSymbolicLink(Path.Combine(Data, "trails.json"), outside);

        DataFolder.TightenOldPermissions(Data);

        Assert.All(ownFiles, file => Assert.Equal((file, PrivateFile), (file, Mode(Path.Combine(Data, file)))));
        Assert.All(ownFolders, sub => Assert.Equal((sub, PrivateFolder), (sub, Mode(Path.Combine(Data, sub)))));
        Assert.Equal(customRoot, Mode(Data));
        Assert.Equal(customFile, Mode(custom));
        Assert.Equal(Shared, Mode(foreignFile));
        Assert.Equal(oldFolder, Mode(foreignFolder));
        Assert.Equal(Shared, Mode(outside));
    }
}
