using Avalonia;
using Avalonia.Controls;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Legt seine Teile von links nach rechts; passen sie nicht, gibt der eine nach, der rollen kann (<see cref="ScrollViewer"/>).
/// Am rechten Ende bleibt immer ein Stück frei, an dem sich das Fenster ziehen lässt.
/// </summary>
public sealed class TabRow : Panel
{
    /// <summary>So viel bleibt frei.</summary>
    internal const double DragRoom = 48;

    protected override Size MeasureOverride(Size availableSize)
    {
        double used = 0, height = 0;
        Control? flexible = null;
        foreach (var child in Children)
        {
            if (child is ScrollViewer)
            {
                flexible = child;
                continue;
            }

            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            used += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }

        if (flexible is not null)
        {
            flexible.Measure(new Size(Math.Max(0, availableSize.Width - used - DragRoom), availableSize.Height));
            used += flexible.DesiredSize.Width;
            height = Math.Max(height, flexible.DesiredSize.Height);
        }

        return new Size(Math.Min(used, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0.0;
        foreach (var child in Children)
        {
            child.Arrange(new Rect(x, 0, child.DesiredSize.Width, finalSize.Height));
            x += child.DesiredSize.Width;
        }

        return finalSize;
    }
}
