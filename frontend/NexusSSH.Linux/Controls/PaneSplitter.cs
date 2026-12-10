using Avalonia.Controls;
using Avalonia.Input;
using NexusSSH.Core.Settings;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Der Trenner zwischen einem Bereich (Dateien, unterer Bereich) und der Mitte. Mit der Maus zieht er wie jeder
/// <see cref="GridSplitter"/>; mit der Tastatur wie unter Windows (<c>PaneSplitter</c> der App): per Tab erreichbar, die Pfeiltasten
/// verschieben ihn um <see cref="KeyStep"/>, Pos1 und ein Doppelklick stellen die Vorgabe wieder her. Ein Klick nimmt niemandem den
/// Fokus: Wer am Trenner zieht, tippt danach weiter, wo er war.
/// </summary>
internal sealed class PaneSplitter : GridSplitter
{
    /// <summary>So weit verschiebt ein Druck auf eine Pfeiltaste, wie unter Windows.</summary>
    internal const double KeyStep = 16;

    /// <summary>So viel bleibt der Mitte (Terminal, Startseite) mindestens, gleich wie groß der Bereich sein soll.</summary>
    internal const double MinMiddle = 200;

    public PaneSplitter()
    {
        (Focusable, IsTabStop) = (true, true);
        GettingFocus += (_, e) =>
        {
            if (e.NavigationMethod == NavigationMethod.Pointer)
            {
                e.TryCancel();
            }
        };
        DoubleTapped += (_, e) =>
        {
            e.Handled = true;
            ResetRequested?.Invoke();
        };
    }

    /// <summary>Eine Pfeiltaste: um so viel nach rechts bzw. unten (negativ: links bzw. oben).</summary>
    public event Action<double>? Stepped;

    /// <summary>Pos1 oder ein Doppelklick: zurück zur Vorgabe.</summary>
    public event Action? ResetRequested;

    protected override Type StyleKeyOverride => typeof(GridSplitter);

    /// <summary>
    /// Wie groß ein Bereich sein darf: zwischen <see cref="AppSettings.MinPaneSize"/> und <see cref="AppSettings.MaxPaneSize"/> wie
    /// unter Windows, und nie so groß, dass der Mitte in <paramref name="available"/> (samt Trenner) weniger als
    /// <see cref="MinMiddle"/> bliebe – sonst sprengte er das Fenster.
    /// </summary>
    internal static double Largest(double available, double splitter)
        => Math.Clamp(available - splitter - MinMiddle, AppSettings.MinPaneSize, AppSettings.MaxPaneSize);

    // Avalonia verschöbe selbst um 10, ohne zu sagen, dass sich etwas geändert hat; gemerkt würde dann nichts.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        var columns = ResizeDirection == GridResizeDirection.Columns;
        double? step = (e.KeyModifiers, e.Key) switch
        {
            (KeyModifiers.None, Key.Left) when columns => -KeyStep,
            (KeyModifiers.None, Key.Right) when columns => KeyStep,
            (KeyModifiers.None, Key.Up) when !columns => -KeyStep,
            (KeyModifiers.None, Key.Down) when !columns => KeyStep,
            _ => null,
        };

        if (step is { } delta)
        {
            Stepped?.Invoke(delta);
            e.Handled = true;
        }
        else if (e is { KeyModifiers: KeyModifiers.None, Key: Key.Home })
        {
            ResetRequested?.Invoke();
            e.Handled = true;
        }
        else if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down))
        {
            base.OnKeyDown(e);
        }
    }
}
