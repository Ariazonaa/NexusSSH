using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

// Der Baum der Verzeichnisse über der Liste (files.tree), wie unter Windows: lädt beim Aufklappen nach, folgt der Liste, wechselt mit Enter
// oder Klick in das Verzeichnis. Hier eine Liste, deren Zeilen Core aus dem Baum macht (DirectoryTreeRows); sie entstehen neu, sobald sich im
// Baum etwas ändert – einmal, wenn es zur Ruhe kommt.
public sealed partial class SftpBrowserView
{
    private readonly HashSet<DirectoryNode> _treeNodes = [];
    private SftpBrowserViewModel? _tree;
    private bool _treePending;

    /// <summary>Die Zeilen des Baums, wie sie gerade zu sehen sind – für die Tests.</summary>
    internal IReadOnlyList<DirectoryTreeRow> TreeRows => TreeList.ItemsSource as IReadOnlyList<DirectoryTreeRow> ?? [];

    private void WireTree()
    {
        TreeList.AddHandler(KeyDownEvent, OnTreeKey, RoutingStrategies.Tunnel);
        TreeList.Tapped += OnTreeTapped;

        // Eine Sprachausgabe hört Name, Zustand und Ebene – was sonst nur Pfeil und Einrückung zeigen. Klappt etwas auf oder zu, entstehen
        // die Zeilen neu und mit ihnen die Namen.
        TreeList.ContainerPrepared += (_, e) =>
        {
            if (e.Container.DataContext is DirectoryTreeRow row)
            {
                AutomationProperties.SetName(e.Container, SpokenName(row));
            }
        };

        // Neue Zeilen ersetzen alle: Wer in einer stand, bleibt im Baum.
        TreeList.ContainerClearing += (_, e) =>
        {
            if (e.Container.IsKeyboardFocusWithin)
            {
                TreeList.Focus();
            }
        };

        // Die Höhe des Baums: mit der Maus gezogen, mit den Pfeiltasten in Schritten, Pos1 und Doppelklick zurück zur Vorgabe.
        TreeSplitter.Stepped += step => SetTreeHeight(TreeHeightShown + step);
        TreeSplitter.ResetRequested += () => SetTreeHeight(AppSettings.DefaultTreeHeight);
        TreeSplitter.DragCompleted += (_, _) => SetTreeHeight(TreeHeightShown);
        ApplyTree();
    }

    private double TreeHeightShown => ListArea.RowDefinitions[0].ActualHeight;

    /// <summary>Wie eine Sprachausgabe eine Zeile des Baums nennt: Name, auf- oder zugeklappt (nur mit Pfeil), Ebene ab 1.</summary>
    internal static string SpokenName(DirectoryTreeRow row)
        => !row.HasArrow ? L.Get("TreeRowLeaf", row.ToString(), row.Depth + 1)
            : row.Node.IsExpanded ? L.Get("TreeRowExpanded", row.ToString(), row.Depth + 1)
            : L.Get("TreeRowCollapsed", row.ToString(), row.Depth + 1);

    // Nie höher, als neben der Liste Platz ist – wie unter Windows.
    private void SetTreeHeight(double height)
    {
        var room = Math.Max(AppSettings.MinTreeHeight, Bounds.Height - 260);
        Shell.Settings.TreeHeight = Math.Round(Math.Clamp(height, AppSettings.MinTreeHeight, Math.Min(room, AppSettings.MaxTreeHeight)));
        ApplyTree();
    }

    // Ein- und ausgeblendet mit „Verzeichnisbaum anzeigen“; wer darin stand, steht danach in der Liste (FocusRescue der Ansicht).
    private void ApplyTree()
    {
        var show = Shell.ShowDirectoryTree;
        ListArea.RowDefinitions[0].Height = new GridLength(show ? Shell.Settings.TreeHeight : 0);
        TreeList.IsVisible = TreeSplitter.IsVisible = show;
        WatchTree();
    }

    // Der Baum gehört zum Dateibrowser der aktiven Sitzung; ausgeblendet kostet er nichts.
    private void WatchTree()
    {
        var files = Shell.ShowDirectoryTree ? _files : null;
        if (!ReferenceEquals(files, _tree))
        {
            if (_tree is not null)
            {
                _tree.TreeRoots.CollectionChanged -= OnTreeChanged;
                _tree.PropertyChanged -= OnTreeFilesChanged;
            }

            _tree = files;
            if (_tree is not null)
            {
                _tree.TreeRoots.CollectionChanged += OnTreeChanged;
                _tree.PropertyChanged += OnTreeFilesChanged;
            }
        }

        RebuildTree();
    }

    private void ReleaseTree()
    {
        _treePending = true;
        if (_tree is not null)
        {
            _tree.TreeRoots.CollectionChanged -= OnTreeChanged;
            _tree.PropertyChanged -= OnTreeFilesChanged;
            _tree = null;
        }

        Unwatch(_treeNodes);
    }

    private void OnTreeFilesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SftpBrowserViewModel.CurrentNode))
        {
            OnTreeChanged(sender, e);
        }
    }

    private void OnTreeChanged(object? sender, EventArgs e)
    {
        if (_treePending)
        {
            return;
        }

        _treePending = true;
        Dispatcher.UIThread.Post(RebuildTree, DispatcherPriority.Background);
    }

    private void OnNodeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DirectoryNode.IsExpanded) or nameof(DirectoryNode.HasUnrealizedChildren))
        {
            OnTreeChanged(sender, e);
        }
    }

    private void Unwatch(HashSet<DirectoryNode> nodes)
    {
        foreach (var node in nodes)
        {
            node.Children.CollectionChanged -= OnTreeChanged;
            node.PropertyChanged -= OnNodeChanged;
        }

        nodes.Clear();
    }

    // Die Zeilen neu, der Knoten des angezeigten Verzeichnisses gewählt. Wer im Baum stand, steht danach auf derselben Zeile.
    private void RebuildTree()
    {
        _treePending = false;
        Unwatch(_treeNodes);
        if (_tree is not { } files)
        {
            TreeList.ItemsSource = null;
            return;
        }

        Watch(files.TreeRoots);
        var focused = (TopLevel.GetTopLevel(TreeList)?.FocusManager?.GetFocusedElement() as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as DirectoryTreeRow;
        var had = TreeList.IsKeyboardFocusWithin;
        var rows = DirectoryTreeRows.Of(files.TreeRoots);
        TreeList.ItemsSource = rows;
        var chosen = rows.FindIndex(row => ReferenceEquals(row.Node, focused?.Node ?? files.CurrentNode));
        TreeList.SelectedIndex = chosen < 0 ? rows.FindIndex(row => ReferenceEquals(row.Node, files.CurrentNode)) : chosen;
        if (TreeList.SelectedIndex >= 0)
        {
            TreeList.ScrollIntoView(TreeList.SelectedIndex);
        }

        if (had)
        {
            FocusTreeRow(TreeList.SelectedIndex);
        }

        void Watch(IEnumerable<DirectoryNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (_treeNodes.Add(node))
                {
                    node.Children.CollectionChanged += OnTreeChanged;
                    node.PropertyChanged += OnNodeChanged;
                    Watch(node.Children);
                }
            }
        }
    }

    private void FocusTreeRow(int index)
    {
        if (index < 0)
        {
            TreeList.Focus();
            return;
        }

        TreeList.SelectedIndex = index;
        TreeList.ScrollIntoView(index);
        TreeList.UpdateLayout();
        (TreeList.ContainerFromIndex(index) ?? (Control)TreeList).Focus(NavigationMethod.Directional);
    }

    // Rechts klappt auf und geht dann hinein, links klappt zu und geht dann hinauf; Enter und Leertaste wechseln in das Verzeichnis.
    private void OnTreeKey(object? sender, KeyEventArgs e)
    {
        if (_tree is not { } files || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        var rows = TreeRows;
        var index = TreeList.SelectedIndex;
        switch (e.Key)
        {
            case Key.Right or Key.Left:
                Step(files, rows, index, DirectoryTreeRows.Step(rows, index, e.Key == Key.Right));
                e.Handled = true;
                break;

            case Key.Enter or Key.Space when index >= 0 && index < rows.Count:
                _ = files.OpenNodeAsync(rows[index].Node);
                e.Handled = true;
                break;
        }
    }

    private void Step(SftpBrowserViewModel files, IReadOnlyList<DirectoryTreeRow> rows, int index, TreeStep step)
    {
        switch (step)
        {
            case TreeStep.Expand:
                Expand(files, rows[index].Node);
                break;

            case TreeStep.Collapse:
                rows[index].Node.IsExpanded = false;
                break;

            case TreeStep.Child:
                FocusTreeRow(index + 1);
                break;

            case TreeStep.Parent when DirectoryTreeRows.Parent(rows, index) is { } parent:
                FocusTreeRow(parent);
                break;
        }
    }

    private static void Expand(SftpBrowserViewModel files, DirectoryNode node)
    {
        node.IsExpanded = true;
        _ = files.ExpandAsync(node);
    }

    // Ein Klick auf den Pfeil klappt auf oder zu, einer auf den Namen wechselt dorthin.
    private void OnTreeTapped(object? sender, TappedEventArgs e)
    {
        if (_tree is not { } files || (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not DirectoryTreeRow row)
        {
            return;
        }

        if ((e.Source as Visual)?.FindAncestorOfType<Panel>(includeSelf: true) is { Tag: "arrow" })
        {
            if (row.Node.IsExpanded)
            {
                row.Node.IsExpanded = false;
            }
            else if (row.HasArrow)
            {
                Expand(files, row.Node);
            }
        }
        else
        {
            _ = files.OpenNodeAsync(row.Node);
        }
    }
}
