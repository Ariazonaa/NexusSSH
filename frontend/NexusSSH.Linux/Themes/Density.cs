using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Styling;
using NexusSSH.Core.Settings;

namespace NexusSSH.Linux.Themes;

/// <summary>
/// Die kompakte Darstellung (<see cref="AppSettings.Compact"/>), wie unter Windows (<c>Ui.ApplyDensity</c>): kleinere Rundung und schmalere
/// Lücken der Karten, dichtere Zeilen in den Listen; die Maße stehen in Core (<see cref="UiDensity"/>). Gesetzt vor dem ersten Fenster –
/// ein Wechsel wirkt wie unter Windows ab dem nächsten Start: Der Abstand der Karte steht im Fenster fest. Listen mit eigenen Zeilen
/// (Seitenleiste, Hilfe, Palette, Betrachter) behalten ihre: Ihre Stile stehen näher an der Liste.
/// </summary>
internal static class Density
{
    // Die Zeilen der Listen in der kompakten Darstellung; da, solange sie gilt.
    private static Style? _rows;

    public static void Apply(Application app, bool compact)
    {
        var density = UiDensity.Of(compact);
        app.Resources["CardCornerRadius"] = new CornerRadius(density.CardRadius);
        app.Resources["CardMargin"] = new Thickness(density.Gap, 0, density.Gap, density.Gap);
        if (_rows is { } rows)
        {
            app.Styles.Remove(rows);
            _rows = null;
        }

        if (density.RowHeight is { } height && density.RowPadding is { } padding)
        {
            _rows = new Style(selector => selector.OfType<ListBoxItem>())
            {
                Setters =
                {
                    new Setter(Layoutable.MinHeightProperty, height),
                    new Setter(TemplatedControl.PaddingProperty, new Thickness(12, padding)),
                },
            };
            app.Styles.Add(_rows);
        }
    }
}
