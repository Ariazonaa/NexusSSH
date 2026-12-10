using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Tests;

/// <summary>Wohin der Fokus geht, wenn etwas darin verschwindet – und dass eine Ansicht, die es nicht mehr gibt, dafür nicht bleibt.</summary>
public sealed class FocusRescueTests
{
    // Die Rettung einer Ansicht greift auf sie zurück; hielte die Liste sie fest, bliebe jede Ansicht samt ihrem Fenster für immer
    // (gefunden an den Tests: 81 Hauptfenster lebten noch, 4 GB).
    [AvaloniaFact]
    public void A_view_that_is_gone_is_not_kept_by_its_rescue()
    {
        var gone = Watched();
        for (var round = 0; round < 3 && gone.IsAlive; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(gone.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Watched()
    {
        var view = new Border();
        FocusRescue.Watch(view, () => view.Tag = "rescued");
        return new WeakReference(view);
    }
}
