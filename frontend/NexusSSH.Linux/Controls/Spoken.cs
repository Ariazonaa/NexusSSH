using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace NexusSSH.Linux.Controls;

/// <summary>Sagt einer Sprachausgabe, dass ein Text ein anderer ist: Avalonia 12.1 meldet das unter AT-SPI nicht von selbst.</summary>
internal static class Spoken
{
    /// <param name="before">Wie das Bedienelement bisher hieß.</param>
    public static void NameChanged(Control control, string? before)
    {
        if (ControlAutomationPeer.FromElement(control) is { } peer && peer.GetName() is var now && now != before)
        {
            peer.RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, before, now);
        }
    }

    /// <summary>Meldet von jetzt an jeden neuen Text.</summary>
    public static void Follow(TextBlock text) => text.PropertyChanged += (_, e) =>
    {
        if (e.Property == TextBlock.TextProperty)
        {
            NameChanged(text, e.OldValue as string);
        }
    };
}
