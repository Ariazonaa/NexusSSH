using NexusSSH.Core.Backend.Native;

namespace NexusSSH.Core.Services;

/// <summary>
/// Liest eine Datei dieses Rechners, die der Benutzer gewählt hat oder deren Pfad in den Einstellungen steht (Farbschema, Export,
/// Sitzungen anderer Programme, Bild hinter dem Terminal). Nur eine gewöhnliche Datei – auch über einen Verweis –, nie eine FIFO, ein
/// Gerät oder ein Ordner: Eine FIFO hielte das Lesen an, bis jemand schreibt, ein Gerät wie <c>/dev/zero</c> nähme kein Ende. Und nie
/// mehr als die Grenze, gleich was die Datei über ihre Länge sagt.
/// </summary>
public static class ChosenFile
{
    /// <summary>Der Grund, wenn die Datei größer ist als erlaubt.</summary>
    public const string TooLarge = "file too large";

    /// <summary>Der Grund, wenn am Ende des Pfads etwas anderes liegt als eine gewöhnliche Datei.</summary>
    public const string NotPlain = "not a regular file";

    /// <summary>Der Grund, wenn sich nicht feststellen lässt, was dort liegt (es fehlt, keine Rechte, ein Laufwerk antwortet nicht).</summary>
    public const string Unknown = "file not found or not accessible";

    /// <summary>
    /// Der Inhalt, höchstens <paramref name="most"/> Bytes; <c>null</c>, wenn es keine gewöhnliche Datei ist, sie größer ist oder sich
    /// nicht lesen lässt – <paramref name="error"/> sagt dann, warum. Ein Pfad mit einem Nullzeichen ist ein Fehler dessen, der ihn
    /// gibt (<see cref="ArgumentException"/>): statx sähe nur den Teil davor.
    /// </summary>
    public static byte[]? Read(string path, long most, out string? error, SystemKind? system = null)
        => Read(path, most, out error, system, beforeOpen: null);

    internal static byte[]? Read(string path, long most, out string? error, SystemKind? system, Action? beforeOpen)
    {
        if (path.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("path contains a null character", nameof(path));
        }

        error = null;
        var host = system ?? HostSystem.Current;
        try
        {
            if (IsPlainFile(path, host) is not true and var plain)
            {
                error = plain is null ? Unknown : NotPlain;
                return null;
            }

            beforeOpen?.Invoke();
            // Unter Linux könnte inzwischen eine FIFO am Pfad stehen. Erst ohne Warten öffnen, dann den Deskriptor prüfen.
            using var handle = host == SystemKind.Linux ? PosixFolders.OpenReadNonBlocking(path) : null;
            if (handle is not null)
            {
                if (PosixFolders.IsRegularFile(handle) is not true and var openedPlain)
                {
                    error = openedPlain is null ? Unknown : NotPlain;
                    return null;
                }

                PosixFolders.LockForRead(handle);
            }

            using var stream = handle is null ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : new FileStream(handle, FileAccess.Read);
            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            while (stream.Read(chunk, 0, (int)Math.Min(chunk.Length, most + 1 - buffer.Length)) is > 0 and var read)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > most)
                {
                    error = TooLarge;
                    return null;
                }
            }

            return buffer.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = e.Message;
            return null;
        }
    }

    /// <summary>
    /// Was gegen die Datei spricht, bevor jemand anderes sie liest (der Kern ein Plugin): <c>null</c> bei einer gewöhnlichen Datei, sonst
    /// <see cref="NotPlain"/> oder <see cref="Unknown"/>. Eine FIFO hielte den Leser an, bis jemand schreibt.
    /// </summary>
    public static string? Problem(string path, SystemKind? system = null)
    {
        if (path.Contains('\0', StringComparison.Ordinal))
        {
            return NotPlain;
        }

        try
        {
            return IsPlainFile(path, system ?? HostSystem.Current) switch
            {
                true => null,
                false => NotPlain,
                null => Unknown,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Unknown;
        }
    }

    /// <summary>
    /// Ob ein Windows-Pfad ins Geräte-Reich führt (<c>\\.\…</c>, <c>\\?\GLOBALROOT\…</c>) – das ist nie eine gewählte Datei. Ein langer Pfad mit
    /// Fragezeichen-Vorsatz auf ein Laufwerk (<c>\\?\C:\…</c>) oder eine Freigabe (<c>\\?\UNC\…</c>) ist einer wie jeder andere.
    /// </summary>
    public static bool IsDevicePath(string path)
    {
        // Windows liest / wie \, und \??\ (der Vorsatz des Kernels) wie \\?\.
        path = path.Replace('/', '\\');
        if (path.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            path = @"\\?\" + path[4..];
        }

        if (path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return true;
        }

        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return false;
        }

        var rest = path[4..];
        var drive = rest.Length >= 3 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && rest[2] == '\\';
        return !drive && !rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase);
    }

    // Unter Linux fragt statx, was am Ende des Pfads liegt; null, wenn es sich nicht feststellen lässt. Unter Windows sagen es die
    // Attribute; Pfade ins Geräte-Reich sind nie eine gewählte Datei.
    private static bool? IsPlainFile(string path, SystemKind system)
    {
        if (system == SystemKind.Linux)
        {
            return PosixFolders.IsRegularFile(path);
        }

        if (IsDevicePath(path))
        {
            return false;
        }

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return Directory.Exists(path) ? false : null;
        }

        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0)
        {
            return false;
        }

        return info.LinkTarget is null || (info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo { Exists: true } target
            && (target.Attributes & (FileAttributes.Directory | FileAttributes.Device)) == 0);
    }
}
