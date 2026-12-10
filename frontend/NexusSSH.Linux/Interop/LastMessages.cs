using Avalonia.Threading;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Schließt das Fenster, während ein Server ausgibt, sind noch Meldungen der Terminal-Seite unterwegs. Das WebView-Control
/// (12.1.1) reicht sie vom Thread von GTK an den der Oberfläche, in einer Methode, auf die niemand wartet: Endet die Oberfläche
/// vorher, ist das abgebrochen, und der Prozess bricht daran ab (Code 134), statt zu enden. Deshalb endet sie erst, wenn GTK die
/// Seite abgebaut hat und hier abgearbeitet ist, was davor noch kam.
/// </summary>
internal static class LastMessages
{
    /// <summary>Länger wartet das Ende der App nicht: Hängt GTK, endet sie trotzdem.</summary>
    internal static readonly TimeSpan Longest = TimeSpan.FromSeconds(2);

    private static volatile bool _used;

    /// <summary>Es gibt eine Terminal-Seite; von jetzt an läuft GTK.</summary>
    public static void Expect() => _used = true;

    /// <summary>Fertig, wenn von der Seite nichts mehr kommt. Auf dem Thread der Oberfläche, nachdem das Fenster zu ist.</summary>
    public static Task WaitAsync() => _used ? WaitAsync(Gtk.SettleAsync) : Task.CompletedTask;

    internal static async Task WaitAsync(Func<Task> settle)
    {
        // Was das Schließen auf diesem Thread noch nach sich zieht, zuerst: Der Auftrag an GTK, die Seite abzubauen, kommt von hier.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        try
        {
            await settle().WaitAsync(Longest);
        }
        catch (Exception e) when (e is TimeoutException or DllNotFoundException)
        {
            // Die App endet, so oder so.
        }

        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
