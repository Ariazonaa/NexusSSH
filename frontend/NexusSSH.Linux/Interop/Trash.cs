using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.Linux.Interop;

/// <summary>Wie ein Eintrag in den Papierkorb kam.</summary>
internal enum TrashResult
{
    Trashed,

    /// <summary>Auf seinem Dateisystem gibt es keinen Papierkorb, und es ließ sich keiner anlegen.</summary>
    NoTrash,

    /// <summary>Es gab einen, aber das Verschieben scheiterte (Rechte, der Eintrag ist weg …).</summary>
    Failed,
}

/// <summary>
/// Der Papierkorb nach freedesktop.org (Trash 1.0), wie ihn Nautilus, Dolphin und Thunar führen: Was auf dem Dateisystem des
/// Heimatordners liegt, kommt nach <c>$XDG_DATA_HOME/Trash</c> (sonst <c>~/.local/share/Trash</c>); was woanders liegt, nach
/// <c>$top/.Trash/$uid</c> (nur wenn <c>$top/.Trash</c> ein echter Ordner mit dem Sticky-Bit ist) oder <c>$top/.Trash-$uid</c> –
/// <c>$top</c> ist der oberste Ordner desselben Dateisystems. Neben jeder Datei in <c>files</c> steht in <c>info</c> eine
/// <c>.trashinfo</c> mit dem ursprünglichen Pfad (prozentkodiert) und der Zeit; der Name wird mit ihr reserviert (anlegen, nur wenn
/// es sie nicht gibt), verschoben wird mit <c>renameat2</c> ohne Ersetzen. Verschoben wird der Eintrag selbst, ein Verweis bleibt ein
/// Verweis. Kopiert wird nie: Was nicht auf demselben Dateisystem in einen Papierkorb kann, kommt gar nicht hinein.
/// </summary>
/// <param name="home">Der Papierkorb des Benutzers (<see cref="HomeTrash"/>).</param>
/// <param name="user">Die Nummer des Benutzers; ein fremder Papierkorb wird nie benutzt.</param>
/// <param name="now">Die Uhr für <c>DeletionDate</c> (Ortszeit, wie die Spezifikation es will).</param>
/// <param name="device">Das Dateisystem eines Pfads (folgen?); die Tests spielen zwei vor.</param>
internal sealed partial class Trash(string home, uint user, Func<DateTime> now, Func<string, bool, ulong?>? device = null)
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly Func<string, bool, ulong?> _device = device ?? Device;

    /// <summary>Der Papierkorb des Benutzers, der die App laufen lässt.</summary>
    public static Trash OfUser()
        => new(HomeTrash(Environment.GetEnvironmentVariable("XDG_DATA_HOME"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), PosixFolders.User() ?? uint.MaxValue, () => DateTime.Now);

    /// <summary>Wo der Papierkorb im Heimatordner liegt: ein relativer <c>XDG_DATA_HOME</c> gilt nicht (Basedir-Spezifikation).</summary>
    public static string HomeTrash(string? dataHome, string userHome)
        => Path.Combine(dataHome is { Length: > 0 } data && data.StartsWith('/') ? data : Path.Combine(userHome, ".local", "share"), "Trash");

    /// <summary>Legt einen Eintrag nach dem anderen in den Papierkorb und sagt je Pfad, wie es ausging (bei <c>Failed</c> mit dem Grund).</summary>
    public IReadOnlyList<(string Path, TrashResult Result, string? Problem)> Send(IReadOnlyList<string> paths) => [.. paths.Select(path => One(path))];

    private (string Path, TrashResult Result, string? Problem) One(string path)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (full == "/" || _device(full, false) is not { } on)
            {
                return (path, TrashResult.Failed, null);
            }

            if (Place(full, on) is not { } place)
            {
                return (path, TrashResult.NoTrash, null);
            }

            var (folder, top) = place;

            // Ein Ordner, in dem der Papierkorb selbst liegt (~/.local), kann nicht hinein – rename meldet das als EINVAL, das sonst „kein
            // Papierkorb“ hieße. Hier ist es kein fehlender Papierkorb, also auch keine Frage nach endgültigem Löschen.
            if (Directory.Exists(full) && new FileInfo(full).LinkTarget is null && FileIdentity.IsWithin(folder, full))
            {
                return (path, TrashResult.Failed, L.Get("TrashInsideItself"));
            }

            // Im Heimatordner steht der Pfad ganz da, auf einem anderen Dateisystem relativ zu dessen oberstem Ordner – so bleibt er gültig,
            // wenn es woanders eingehängt wird.
            var original = top is null ? full : Path.GetRelativePath(top, full);
            var name = Path.GetFileName(full);
            for (var attempt = 1; attempt < 10_000; attempt++)
            {
                var candidate = attempt == 1 ? name : $"{name}.{attempt}";
                var info = Path.Combine(folder, "info", candidate + ".trashinfo");
                if (!Reserve(info, InfoText(original, now())))
                {
                    continue;
                }

                if (RenameAt2(AtWorkingDirectory, full, AtWorkingDirectory, Path.Combine(folder, "files", candidate), NoReplace) == 0)
                {
                    return (path, TrashResult.Trashed, null);
                }

                var error = Marshal.GetLastPInvokeError();
                File.Delete(info);

                // Doch ein anderes Dateisystem (ein Bind-Mount, den die Geräte-Nummer nicht verrät) oder eines ohne „nicht ersetzen“: Dann
                // gibt es hier keinen Papierkorb – die zweite Frage, nicht ein Fehler.
                if (error is CrossDevice or Invalid)
                {
                    return (path, TrashResult.NoTrash, null);
                }

                if (error != AlreadyThere)
                {
                    return (path, TrashResult.Failed, Marshal.GetPInvokeErrorMessage(error));
                }
            }

            return (path, TrashResult.Failed, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or DllNotFoundException or EntryPointNotFoundException)
        {
            return (path, TrashResult.Failed, e.Message);
        }
    }

    // Der Papierkorb für einen Eintrag auf dem Dateisystem `on`: der im Heimatordner (top null) oder der des obersten Ordners; null: keiner.
    private (string Folder, string? Top)? Place(string full, ulong on)
    {
        if (_device(Existing(home), true) == on)
        {
            return Ensure(home, nested: true) ? (home, null) : null;
        }

        var top = Path.GetDirectoryName(full)!;
        while (Path.GetDirectoryName(top) is { } above && _device(above, true) == on)
        {
            top = above;
        }

        // Ein Ordner des Verwalters zählt nur als echter Ordner mit Sticky-Bit; darin bekommt jeder Benutzer seinen eigenen.
        var shared = Path.Combine(top, ".Trash");
        if (PosixFolders.Read(shared, follow: false) is { } admin && admin.Mode.HasFlag(UnixFileMode.StickyBit))
        {
            var mine = Path.Combine(shared, user.ToString(CultureInfo.InvariantCulture));
            if (Ensure(mine, nested: false))
            {
                return (mine, top);
            }
        }

        var own = Path.Combine(top, ".Trash-" + user.ToString(CultureInfo.InvariantCulture));
        return Ensure(own, nested: false) ? (own, top) : null;
    }

    // Der Ordner samt files und info – angelegt mit 0700, wenn es ihn nicht gibt. Gilt nur, wenn alle drei echte Ordner dieses Benutzers
    // sind: Ein Verweis oder ein fremder Ordner könnte die Dateien sonst dorthin lenken, wo andere sie lesen.
    private bool Ensure(string folder, bool nested)
    {
        bool Mine(string path) => PosixFolders.Read(path, follow: false)?.OwnerUid == user;
        try
        {
            // Erst der Ordner selbst: Ist er ein Verweis oder gehört er einem anderen, wird darin nichts angelegt.
            Create(folder, nested);
            if (!Mine(folder))
            {
                return false;
            }

            Create(Path.Combine(folder, "files"), nested: false);
            Create(Path.Combine(folder, "info"), nested: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return Mine(Path.Combine(folder, "files")) && Mine(Path.Combine(folder, "info"));

        static void Create(string path, bool nested)
        {
            if (Directory.Exists(path) || File.Exists(path))
            {
                return;
            }

            if (nested && Path.GetDirectoryName(path) is { } above && !Directory.Exists(above))
            {
                Create(above, nested);
            }

            if (OperatingSystem.IsWindows())
            {
                throw new IOException("no trash here");
            }

            Directory.CreateDirectory(path, Private);
        }
    }

    // Der nächste Ordner, den es gibt – der Papierkorb im Heimatordner kann noch fehlen; er entstünde auf dessen Dateisystem.
    private static string Existing(string path)
    {
        while (!Directory.Exists(path) && Path.GetDirectoryName(path) is { } above)
        {
            path = above;
        }

        return path;
    }

    // Legt die .trashinfo an, nur wenn es sie noch nicht gibt: Damit gehört der Name diesem Vorgang.
    private static bool Reserve(string info, string text)
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        FileStream stream;
        try
        {
            stream = new FileStream(info, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        }
        catch (IOException) when (File.Exists(info))
        {
            // Der Name ist vergeben: der nächste.
            return false;
        }

        // Angelegt, aber nicht ganz geschrieben (Datenträger voll): Die halbe .trashinfo kommt weg, und es geht nicht weiter – mit dem
        // nächsten Namen scheiterte es genauso und ließe jedes Mal eine liegen.
        try
        {
            using (stream)
            {
                stream.Write(Encoding.UTF8.GetBytes(text));
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            File.Delete(info);
            throw;
        }
    }

    /// <summary>Der Inhalt der <c>.trashinfo</c>: Pfad prozentkodiert (UTF-8), Zeit ohne Zone.</summary>
    internal static string InfoText(string path, DateTime when)
        => $"[Trash Info]\nPath={Encode(path)}\nDeletionDate={when.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)}\n";

    /// <summary>Ein Pfad wie in einer URI: Buchstaben, Ziffern, <c>- _ . ~ /</c> bleiben, jedes andere Byte wird <c>%XX</c>.</summary>
    internal static string Encode(string path)
    {
        var text = new StringBuilder();
        foreach (var value in Encoding.UTF8.GetBytes(path))
        {
            if (value is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9') or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~' or (byte)'/')
            {
                text.Append((char)value);
            }
            else
            {
                text.Append('%').Append(value.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return text.ToString();
    }

    // --- libc ---

    private const string Library = "libc.so.6";
    private const int AtWorkingDirectory = -100;
    private const int NoFollow = 0x100;
    private const uint NoReplace = 1;
    private const int AlreadyThere = 17;
    private const int CrossDevice = 18;
    private const int Invalid = 22;

    // Aufbau von `struct statx` (linux/stat.h): stx_dev_major und stx_dev_minor stehen immer drin, gleich was die Maske verlangt.
    private const int StatSize = 256;
    private const int DeviceMajorOffset = 136;
    private const int DeviceMinorOffset = 140;

    /// <summary>Auf welchem Dateisystem der Pfad liegt; <c>null</c>, wenn es sich nicht feststellen lässt.</summary>
    private static unsafe ulong? Device(string path, bool follow)
    {
        var result = stackalloc byte[StatSize];
        try
        {
            if (StatX(AtWorkingDirectory, path, follow ? 0 : NoFollow, 0, result) != 0)
            {
                return null;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }

        return ((ulong)*(uint*)(result + DeviceMajorOffset) << 32) | *(uint*)(result + DeviceMinorOffset);
    }

    [LibraryImport(Library, EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int StatX(int directory, string path, int flags, uint mask, byte* result);

    [LibraryImport(Library, EntryPoint = "renameat2", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameAt2(int fromDirectory, string from, int toDirectory, string to, uint flags);
}
