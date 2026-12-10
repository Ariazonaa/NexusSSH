using System.Collections.Frozen;
using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Die Dateien der Terminal-Seite. Sie stecken im Programm und kommen unter einem eigenen Adressschema in den Browser: kein
/// Pfad, kein <c>file://</c>, nichts, was jemand auf der Platte ändern könnte. Es gibt genau diese Adressen, verglichen als
/// Ganzes – hier wird nichts aufgelöst.
/// </summary>
internal sealed class TerminalFiles
{
    public const string Scheme = "nexusssh-terminal";

    private const string Origin = Scheme + "://page/";

    public const string Page = Origin + "index.html";

    private static readonly (string Name, string Type)[] Names =
    [
        ("index.html", "text/html"),
        ("terminal.css", "text/css"),
        ("terminal.js", "text/javascript"),
        ("vendor/xterm.css", "text/css"),
        ("vendor/xterm.js", "text/javascript"),
        ("vendor/addon-fit.js", "text/javascript"),
        ("vendor/addon-search.js", "text/javascript"),
        ("vendor/addon-serialize.js", "text/javascript"),
        ("vendor/addon-image.js", "text/javascript"),
    ];

    private static TerminalFiles? _shared;

    private readonly FrozenDictionary<string, File> _files;

    private TerminalFiles() => _files = Names.ToFrozenDictionary(file => Origin + file.Name, Load, StringComparer.Ordinal);

    /// <summary>Einmal geladen, bis das Programm endet: Der Browser liest aus diesem Speicher.</summary>
    public static TerminalFiles Shared => _shared ??= new TerminalFiles();

    /// <summary>Die Adressen, die es gibt.</summary>
    public IEnumerable<string> Addresses => _files.Keys;

    /// <summary><c>null</c> für jede andere Adresse – auch mit Frage, Anker oder einem anderen Weg zu derselben Datei.</summary>
    public File? Find(string? address) => address is not null ? _files.GetValueOrDefault(address) : null;

    private static unsafe File Load((string Name, string Type) file)
    {
        using var source = AssetLoader.Open(new Uri("avares://nexusssh/Assets/terminal/" + file.Name));
        using var read = new MemoryStream();
        source.CopyTo(read);
        var bytes = read.ToArray();
        var memory = (nint)NativeMemory.Alloc((nuint)bytes.Length);
        Marshal.Copy(bytes, 0, memory, bytes.Length);
        return new File(memory, bytes.Length, file.Type);
    }

    public sealed record File(nint Memory, int Length, string Type);
}
