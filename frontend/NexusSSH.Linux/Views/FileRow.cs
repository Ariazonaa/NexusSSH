using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>Wer Zeilen mit Spalten hat: Er sagt jeder neuen Zeile, wie breit ihre Spalten sind.</summary>
internal interface IFileColumnsHost
{
    FileColumns Columns { get; }

    /// <summary>Ob in diesem Eintrag das Terminal steht (<see cref="SessionViewModel.IsTerminalFolder"/>); nur die Liste des Servers weiß das.</summary>
    bool IsTerminalFolder(object? entry) => false;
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

        Mark();
    }

    // Die Liste verwendet Zeilen wieder: Ein anderer Eintrag ist ein anderer Ordner.
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Mark();
    }

    // Der Ordner, in dem das Terminal steht: fett, in der Akzentfarbe, mit Hinweis – auch für eine Sprachausgabe.
    private void Mark()
    {
        if (this.GetVisualAncestors().OfType<IFileColumnsHost>().FirstOrDefault() is not { } host
            || Children.OfType<TextBlock>().FirstOrDefault(text => GetColumn(text) == 1) is not { } name)
        {
            return;
        }

        var here = host.IsTerminalFolder(DataContext);
        name.Classes.Set("here", here);
        var tip = here ? L.Get("SftpTerminalHere") : null;
        ToolTip.SetTip(name, tip);
        if (this.FindAncestorOfType<ListBoxItem>() is { } row)
        {
            AutomationProperties.SetHelpText(row, tip);
        }
    }

    /// <summary>Alle Zeilen, die gerade in der Liste stehen: Die Shell oder die Liste hat den Ordner gewechselt.</summary>
    public static void MarkAll(Control list)
    {
        foreach (var row in list.GetVisualDescendants().OfType<FileRow>())
        {
            row.Mark();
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
