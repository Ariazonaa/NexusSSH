namespace NexusSSH.Core.ViewModels;

/// <summary>Eine Zeile des Baums als Liste: ein Knoten, der zu sehen ist, und wie tief er steht.</summary>
public sealed record DirectoryTreeRow(DirectoryNode Node, int Depth)
{
    /// <summary>Ein Pfeil, solange darunter etwas liegen kann – auch was noch nicht geladen ist.</summary>
    public bool HasArrow => Node.HasUnrealizedChildren || Node.Children.Count > 0;

    /// <summary>Der Name – eine Sprachausgabe liest ihn als Bezeichnung der Zeile.</summary>
    public override string ToString() => Node.DisplayName;
}

/// <summary>Was eine Pfeiltaste auf einer Zeile des Baums tut.</summary>
public enum TreeStep
{
    None,
    Expand,
    Collapse,

    /// <summary>In die erste Zeile darunter.</summary>
    Child,

    /// <summary>In die Zeile des Elternknotens.</summary>
    Parent,
}

/// <summary>
/// Der Baum der Verzeichnisse als flache Liste (Linux): jede Zeile ein Knoten, über dem alles aufgeklappt ist, in der Reihenfolge des
/// Baums. So lädt ein Knoten erst beim Aufklappen nach und trägt trotzdem seinen Pfeil – ein Baum der Oberfläche zeigte ihn nur mit Kindern.
/// </summary>
public static class DirectoryTreeRows
{
    /// <summary>Die Zeilen, die zu sehen sind – eine echte Liste, sie geht als <c>ItemsSource</c> an die Oberfläche.</summary>
    public static List<DirectoryTreeRow> Of(IEnumerable<DirectoryNode> roots)
    {
        var rows = new List<DirectoryTreeRow>();
        Add(roots, 0);
        return rows;

        void Add(IEnumerable<DirectoryNode> nodes, int depth)
        {
            foreach (var node in nodes)
            {
                rows.Add(new DirectoryTreeRow(node, depth));
                if (node.IsExpanded)
                {
                    Add(node.Children, depth + 1);
                }
            }
        }
    }

    /// <summary>Was rechts (<paramref name="right"/>) bzw. links auf der Zeile <paramref name="index"/> tut.</summary>
    public static TreeStep Step(IReadOnlyList<DirectoryTreeRow> rows, int index, bool right)
    {
        if (index < 0 || index >= rows.Count)
        {
            return TreeStep.None;
        }

        var row = rows[index];
        if (right)
        {
            return !row.HasArrow ? TreeStep.None
                : !row.Node.IsExpanded ? TreeStep.Expand
                : index + 1 < rows.Count && rows[index + 1].Depth > row.Depth ? TreeStep.Child
                : TreeStep.None;
        }

        return row.Node.IsExpanded && row.HasArrow ? TreeStep.Collapse
            : Parent(rows, index) is not null ? TreeStep.Parent
            : TreeStep.None;
    }

    /// <summary>Die Zeile des Elternknotens; <c>null</c> bei der Wurzel.</summary>
    public static int? Parent(IReadOnlyList<DirectoryTreeRow> rows, int index)
    {
        for (var above = index - 1; above >= 0 && index < rows.Count; above--)
        {
            if (rows[above].Depth < rows[index].Depth)
            {
                return above;
            }
        }

        return null;
    }
}
