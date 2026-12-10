using System.Runtime.InteropServices;

namespace NexusSSH.App.Interop;

/// <summary>
/// Eine angefangene tote Taste (<c>^</c>, <c>´</c>, <c>`</c>) merkt sich Windows je Thread, bis das nächste Zeichen kommt. Verwirft
/// eine Rückfrage in ihrer Pause die Taste, hat Windows sie schon übersetzt: Das Zeichen kommt nicht an, die tote Taste aber bleibt
/// anhängig und verbindet sich mit dem ersten Zeichen nach der Pause (im Windows-Gast wurde aus dem Passwort <c>demo</c>
/// <c>^demo</c>). <see cref="Forget"/> übersetzt im Thread der Oberfläche eine Leertaste ohne Umschalt- und andere Tasten – das
/// verbraucht, was anhängig ist, und erzeugt keine Eingabe.
/// </summary>
internal static unsafe partial class DeadKey
{
    private const uint Space = 0x20;
    private const uint VirtualToScan = 0;

    /// <summary>Vergisst eine anhängige tote Taste dieses Threads. Ohne eine ändert es nichts.</summary>
    public static void Forget()
    {
        var state = stackalloc byte[256];
        new Span<byte>(state, 256).Clear();
        var text = stackalloc char[8];
        var layout = GetKeyboardLayout(0);
        _ = ToUnicodeEx(Space, MapVirtualKeyExW(Space, VirtualToScan, layout), state, text, 8, 0, layout);
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetKeyboardLayout(uint thread);

    [LibraryImport("user32.dll")]
    private static partial uint MapVirtualKeyExW(uint code, uint type, nint layout);

    [LibraryImport("user32.dll")]
    private static partial int ToUnicodeEx(uint key, uint scan, byte* state, char* buffer, int size, uint flags, nint layout);
}
