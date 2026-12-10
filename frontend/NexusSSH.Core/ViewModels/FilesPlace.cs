using NexusSSH.Core.Models;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.ViewModels;

/// <summary>
/// Ein Ordner eines Servers auf einer bestimmten Verbindung, wie der Dateibrowser ihn gerade zeigt. Wer vor einer Aktion fragt
/// oder auf etwas wartet, merkt ihn sich vorher und handelt danach auf ihm (die Aktionen des Browsers nehmen ihn als
/// <c>at</c>): Unterdessen darf der Benutzer weiterklicken, und folgt der Browser der Shell, wechselt er den Ordner von selbst –
/// die Namen, um die es ging, meinten dort andere Dateien. Nur eines muss bleiben: die Verbindung. Endet sie, kommt sie im
/// Startverzeichnis zurück, vielleicht auf einem anderen Rechner. Nur auf dem Thread der Oberfläche.
/// </summary>
public sealed class FilesPlace
{
    private readonly IRemoteFileSystem? _system;
    private readonly IReadOnlyList<RemoteEntry> _listed;
    private readonly bool _root;

    internal FilesPlace(SftpBrowserViewModel files, IReadOnlyList<RemoteEntry> listed)
    {
        Files = files;
        (_system, Path, _listed, _root) = (files.FileSystem, files.CurrentPath, listed, files.IsRoot);
    }

    public SftpBrowserViewModel Files { get; }

    /// <summary>Der Ordner, absolut.</summary>
    public string Path { get; }

    /// <summary>
    /// Ob die Verbindung noch dieselbe ist, mit denselben Rechten (was als Benutzer geplant war, läuft nicht als root). Sonst geschieht, wonach gefragt wurde, nicht (<see cref="ShellViewModel.IsStill"/>).</summary>
    public bool IsConnected => _system is not null && ReferenceEquals(Files.FileSystem, _system) && Files.IsRoot == _root;

    /// <summary>Der volle Pfad eines Eintrags dieses Ordners.</summary>
    public string PathOf(RemoteEntry entry) => RemotePath.Combine(Path, entry.Name);

    // Was dort liegt: der neueste Stand, solange der Browser den Ordner noch zeigt, sonst der von damals.
    internal IReadOnlyList<RemoteEntry> Listed(IReadOnlyList<RemoteEntry> shown) => IsConnected && Files.CurrentPath == Path ? shown : _listed;
}
