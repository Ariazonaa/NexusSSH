using System.Runtime.InteropServices;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Bindet das mitgelieferte HarfBuzz an sich selbst, bevor irgendjemand das des Systems lädt. Muss fontconfig eine Schrift neu
/// einlesen (eine wurde installiert, der Zwischenspeicher fehlt), lädt FreeType ab 2.14 dafür <c>libharfbuzz.so.0</c> mit
/// <c>RTLD_GLOBAL</c>. <c>libHarfBuzzSharp.so</c> ist ohne <c>-Bsymbolic</c> gebaut: Ihre eigenen Aufrufe von <c>hb_…</c> landeten
/// dann dort, zwei Fassungen teilten sich einen Speicherblock, und die App stürzte beim Start ab („free(): invalid pointer“).
/// HarfBuzzSharp 15 ist dort in Ordnung (dotnet/SkiaSharp#3038); Avalonia 12.2 bringt noch 8.3 mit.
/// </summary>
internal static partial class OwnHarfBuzz
{
    private const int Now = 0x2;
    private const int DeepBind = 0x8;

    /// <summary>Vor allem anderen, das Schriften anfasst. Ob sie da ist und geladen wurde; ohne sie sucht .NET sie später wie immer.</summary>
    public static bool Load(string folder)
    {
        var path = Path.Combine(folder, "libHarfBuzzSharp.so");
        try
        {
            // Bleibt geladen, bis der Prozess endet: Für denselben Pfad bekommt .NET danach dieselbe Bibliothek.
            return File.Exists(path) && Open(path, Now | DeepBind) != 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // Kein glibc (die Tests unter Windows).
            return false;
        }
    }

    [LibraryImport("libc.so.6", EntryPoint = "dlopen", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Open(string path, int flags);
}
