using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Unsichtbare Streifen an den vier Kanten und Ecken des Fensters: Ohne Rahmen des Fenstermanagers zieht die App das
/// Fenster selbst größer und kleiner. Liegt über allem und ist nur an den Kanten zu treffen.
/// </summary>
public sealed class ResizeGrips : Panel
{
    /// <summary>So breit sind die Streifen. Was selbst ein Fenster ist (das Terminal), hält diesen Abstand zum Rand.</summary>
    public const double Thickness = 5;

    private const double Corner = 8;

    public ResizeGrips()
    {
        Add(WindowEdge.North, StandardCursorType.TopSide, HorizontalAlignment.Stretch, VerticalAlignment.Top);
        Add(WindowEdge.South, StandardCursorType.BottomSide, HorizontalAlignment.Stretch, VerticalAlignment.Bottom);
        Add(WindowEdge.West, StandardCursorType.LeftSide, HorizontalAlignment.Left, VerticalAlignment.Stretch);
        Add(WindowEdge.East, StandardCursorType.RightSide, HorizontalAlignment.Right, VerticalAlignment.Stretch);

        // Nach den Kanten, damit sie an den Ecken darüber liegen.
        Add(WindowEdge.NorthWest, StandardCursorType.TopLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Top);
        Add(WindowEdge.NorthEast, StandardCursorType.TopRightCorner, HorizontalAlignment.Right, VerticalAlignment.Top);
        Add(WindowEdge.SouthWest, StandardCursorType.BottomLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Bottom);
        Add(WindowEdge.SouthEast, StandardCursorType.BottomRightCorner, HorizontalAlignment.Right, VerticalAlignment.Bottom);
    }

    private void Add(WindowEdge edge, StandardCursorType cursor, HorizontalAlignment horizontal, VerticalAlignment vertical)
    {
        var corner = horizontal != HorizontalAlignment.Stretch && vertical != VerticalAlignment.Stretch;
        var across = corner ? Corner : Thickness;
        var grip = new Border
        {
            Background = Brushes.Transparent,
            Cursor = new Cursor(cursor),
            HorizontalAlignment = horizontal,
            VerticalAlignment = vertical,
            Width = horizontal == HorizontalAlignment.Stretch ? double.NaN : across,
            Height = vertical == VerticalAlignment.Stretch ? double.NaN : across,
            Tag = edge,
        };
        grip.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed && TopLevel.GetTopLevel(grip) is Window window)
            {
                window.BeginResizeDrag(edge, e);
                e.Handled = true;
            }
        };
        Children.Add(grip);
    }
}
