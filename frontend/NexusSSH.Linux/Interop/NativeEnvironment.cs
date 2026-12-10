using System.Runtime.InteropServices;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Die Umgebung des Prozesses, wie libc sie hält. .NET liest sie beim Start in eine eigene Kopie und ändert danach nur die: Was
/// <c>Environment.SetEnvironmentVariable</c> löscht, sehen GDK und die Programme, die GLib startet (WebKitWebProcess), weiter.
/// </summary>
internal static partial class NativeEnvironment
{
    private const string Library = "libc.so.6";

    /// <summary>Löscht die Variable in beiden Kopien. Vor dem Start weiterer Threads rufen: <c>unsetenv</c> ist nicht threadsicher.</summary>
    public static void Remove(string name)
    {
        Environment.SetEnvironmentVariable(name, null);
        try
        {
            _ = Unset(name);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // Kein libc (Windows, die Tests dort): Es gibt nur die Kopie von .NET.
        }
    }

    /// <summary>Was libc zu der Variable hat; <c>null</c>, wenn sie fehlt.</summary>
    public static string? Get(string name) => Marshal.PtrToStringUTF8(Read(name));

    /// <summary>Setzt die Variable nur bei libc (für die Tests: so, wie sie ein Starter mitgibt).</summary>
    public static void Set(string name, string value) => _ = Write(name, value, 1);

    /// <summary>Löscht die Variable nur bei libc – die Kopie von .NET bleibt, wie sie ist.</summary>
    public static void Clear(string name) => _ = Unset(name);

    [LibraryImport(Library, EntryPoint = "unsetenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Unset(string name);

    [LibraryImport(Library, EntryPoint = "getenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Read(string name);

    [LibraryImport(Library, EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Write(string name, string value, int overwrite);
}
