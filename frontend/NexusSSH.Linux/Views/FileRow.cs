using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>Wer Zeilen mit Spalten hat: Er sagt jeder neuen Zeile, wie breit ihre Spalten sind.</summary>
internal interface IFileColumnsHost
{
    FileColumns Columns { get; }
}

/// <summary>
/// Eine Zeile einer Dateiliste: Symbol, dann je <see cref="FileColumn"/> eine Spalte in dieser Reihenfolge. Breite und Sichtbarkeit setzt
/// sie selbst, sobald sie in der Liste steht – und neu, wenn sich die Spalten ändern (<see cref="Apply(Grid, FileColumns)"/>). Die
/// Liste selbst bleibt dabei unberührt, Auswahl und Rollstand bleiben.
/// </summary>
internal sealed class FileRow : Grid
{
    protected override Type StyleKeyOverride => typeof(Grid);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (this.GetVisualAncestors().OfType<IFileColumnsHost>().FirstOrDefault() is { } host)
        {
            Apply(this, host.Columns);
        }
    }

    /// <summary>Setzt die Spalten eines Gitters wie die einer Zeile: Symbol, Name (der Rest), dann die übrigen nach den Einstellungen.</summary>
    public static void Apply(Grid grid, FileColumns columns, double lead = 18)
    {
        var all = Enum.GetValues<FileColumn>();
        while (grid.ColumnDefinitions.Count < all.Length + 1)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
        }

        grid.ColumnDefinitions[0].Width = new GridLength(lead);
        foreach (var column in all)
        {
            grid.ColumnDefinitions[(int)column + 1].Width = column == FileColumn.Name ? new GridLength(1, GridUnitType.Star)
                : columns.Available.Contains(column) && columns.IsVisible(column) ? new GridLength(columns.WidthOf(column)) : new GridLength(0);
        }

        foreach (var child in grid.Children)
        {
            var at = GetColumn(child);
            child.IsVisible = at <= 1 || grid.ColumnDefinitions[at].Width.Value > 0;
        }
    }

    /// <summary>Alle Zeilen, die gerade in der Liste stehen, nach den Spalten.</summary>
    public static void ApplyAll(Control list, FileColumns columns)
    {
        foreach (var row in list.GetVisualDescendants().OfType<FileRow>())
        {
            Apply(row, columns);
        }
    }
}
