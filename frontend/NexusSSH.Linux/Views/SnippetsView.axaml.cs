using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Der Editor der gespeicherten Befehle. Jede Änderung gilt sofort (<see cref="ShellViewModel.SetSnippets"/>); halbfertige Zeilen (ohne
/// Namen oder Text) lässt der Editor beim Speichern aus. Die Auswahl der Liste ist <c>object</c>, die im Editor typisiert – deshalb wird
/// sie von Hand abgeglichen, in beide Richtungen.
/// </summary>
public sealed partial class SnippetsView : UserControl
{
    // Steht im Formular, solange nichts gewählt ist: Es ist dann nicht zu sehen, und keine Bindung klagt über einen leeren Pfad.
    private static readonly SnippetRow Nothing = new(string.Empty, string.Empty, run: true);

    private readonly ShellViewModel _shell;

    // Die Seite speichert selbst – die Meldung der Shell darüber soll das Formular nicht neu aufbauen.
    private bool _saving;

    // Solange der Editor Zeilen umstellt: Die Liste meldet dabei eine leere Auswahl, die nicht gemeint ist.
    private bool _arranging;

    // Die Zeile, deren Ordner das Feld gerade zeigt – beim Verlassen des Feldes kann schon eine andere gewählt sein.
    private SnippetRow? _folderRow;

    internal SnippetsView(ShellViewModel shell)
    {
        InitializeComponent();
        _shell = shell;
        Editor = NewEditor();
        Show();

        SnippetList.SelectionChanged += (_, _) => OnSelectionChanged();
        SnippetList.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        SnippetList.ContainerPrepared += (_, e) => NameRow(e.Container);
        SnippetList.ContainerClearing += (_, e) =>
        {
            // Umstellen nimmt Zeilen heraus und setzt sie wieder ein: Der Fokus bleibt in der Liste.
            if (e.Container.IsKeyboardFocusWithin)
            {
                SnippetList.Focus();
            }
        };
        SnippetAddButton.Click += (_, _) => Add();
        SnippetRemoveButton.Click += (_, _) => Remove();
        SnippetMoveUpButton.Click += (_, _) => Arrange(() => Editor.MoveSelected(-1));
        SnippetMoveDownButton.Click += (_, _) => Arrange(() => Editor.MoveSelected(1));
        SnippetFolderBox.AddHandler(KeyDownEvent, OnFolderKey, RoutingStrategies.Tunnel);
        SnippetFolderBox.LostFocus += (_, _) => CommitFolder();
        ManagePages.KeepFocus(this, SnippetList, () => FocusFirst());

        // Ändert jemand anderes die Befehle (Import), zeigt die Seite den neuen Stand.
        shell.PropertyChanged += OnShellChanged;

        // Aus der Spalte neben dem Terminal (Stift oder „+“): diesen Befehl wählen bzw. einen neuen anlegen.
        shell.SnippetEditRequested += OnEditRequested;
        EditRequested(shell.TakeSnippetToEdit());
    }

    /// <summary>Das Formular der Seite; ersetzt, wenn ein anderer die Befehle ändert.</summary>
    internal SnippetsEditorViewModel Editor { get; private set; }

    /// <summary>Die Liste, sonst „Snippet hinzufügen“.</summary>
    internal bool FocusFirst() => ManagePages.FocusFirst(this, Editor.Rows.Count > 0 ? SnippetList : null, SnippetAddButton);

    internal void Release()
    {
        _shell.PropertyChanged -= OnShellChanged;
        _shell.SnippetEditRequested -= OnEditRequested;
    }

    private SnippetsEditorViewModel NewEditor()
    {
        var editor = new SnippetsEditorViewModel(_shell.Snippets);
        editor.Changed += () =>
        {
            _saving = true;
            try
            {
                _shell.SetSnippets(editor.ToSnippets());
            }
            finally
            {
                _saving = false;
            }

            // Der Name einer Zeile folgt dem, was im Feld steht.
            foreach (var container in SnippetList.GetRealizedContainers())
            {
                NameRow(container);
            }
        };
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SnippetsEditorViewModel.Selected) && ReferenceEquals(editor, Editor))
            {
                ShowSelected();
            }
        };
        return editor;
    }

    // Ein neues Formular (am Anfang oder nach einer Änderung von außen): Liste, Auswahl und Ordner zeigen seinen Stand.
    private void Show()
    {
        // Erst das Formular: Sonst erbte es kurz das Formular der Seite, und seine Bindungen klagten über den falschen Typ.
        SnippetForm.DataContext = Editor.Selected ?? Nothing;
        DataContext = Editor;
        ShowSelected();
    }

    private void ShowSelected()
    {
        if (!ReferenceEquals(SnippetList.SelectedItem, Editor.Selected))
        {
            SnippetList.SelectedItem = Editor.Selected;
        }

        SnippetForm.DataContext = Editor.Selected ?? Nothing;
        ShowFolder();
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.Snippets) && !_saving)
        {
            Editor = NewEditor();
            Show();
        }
    }

    private void OnEditRequested() => EditRequested(_shell.TakeSnippetToEdit());

    private void EditRequested(int? index)
    {
        if (index is not { } wanted)
        {
            return;
        }

        if (wanted < 0)
        {
            Add();
        }
        else if (wanted < _shell.Snippets.Count
            && Editor.Rows.FirstOrDefault(row => row.Name == _shell.Snippets[wanted].Name && row.Text == _shell.Snippets[wanted].Text) is { } row)
        {
            // Die Zeilen stehen nach Ordnern, die Liste der Shell so, wie sie gespeichert ist – gesucht wird der Befehl.
            CommitFolder();
            Editor.Selected = row;
            // Unter einem Dialog nicht: Was für ihn getippt wird, stünde sonst im Namen des Befehls.
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (!WindowLock.IsLocked(this))
                    {
                        SnippetNameBox.Focus();
                    }
                },
                DispatcherPriority.Background);
        }
    }

    private void OnSelectionChanged()
    {
        if (!_arranging && !ReferenceEquals(SnippetList.SelectedItem, Editor.Selected))
        {
            CommitFolder();
            Editor.Selected = SnippetList.SelectedItem as SnippetRow;
        }
    }

    // Umstellen nimmt Zeilen aus der Liste und setzt sie wieder ein; danach ist dieselbe Zeile gewählt wie vorher.
    private void Arrange(Action change)
    {
        var keep = Editor.Selected;
        _arranging = true;
        try
        {
            change();
        }
        finally
        {
            _arranging = false;
        }

        Editor.Selected = keep;
        ShowSelected();
        if (keep is not null)
        {
            SnippetList.ScrollIntoView(keep);
        }
    }

    private void Add()
    {
        CommitFolder();
        SnippetRow? added = null;
        Arrange(() => added = Editor.Add());
        Editor.Selected = added;
        Dispatcher.UIThread.Post(
            () =>
            {
                SnippetNameBox.Focus();
                SnippetNameBox.SelectAll();
            },
            DispatcherPriority.Background);
    }

    private void Remove()
    {
        Editor.RemoveSelected();
        if (!FocusFirst())
        {
            SnippetAddButton.Focus();
        }
    }

    // Alt+↑/↓ in der Liste verschiebt wie die Knöpfe; die Pfeile allein wählen weiter.
    private void OnListKey(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down && e.KeyModifiers == KeyModifiers.Alt)
        {
            Arrange(() => Editor.MoveSelected(e.Key == Key.Up ? -1 : 1));
            if (SnippetList.ContainerFromItem(Editor.Selected!) is { } container)
            {
                container.Focus(NavigationMethod.Directional);
            }

            e.Handled = true;
        }
    }

    // Das Feld zeigt den Ordner der gewählten Zeile; vorgeschlagen werden die, die es gibt.
    private void ShowFolder()
    {
        _folderRow = Editor.Selected;
        SnippetFolderBox.ItemsSource = Editor.FolderSuggestions(string.Empty);
        SnippetFolderBox.Text = _folderRow?.Folder ?? string.Empty;
    }

    // Enter im Feld übernimmt den Ordner – außer, die Vorschläge sind offen: Dann wählt Enter einen davon.
    private void OnFolderKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !SnippetFolderBox.IsDropDownOpen)
        {
            CommitFolder();
            e.Handled = true;
        }
    }

    private void CommitFolder()
    {
        if (_folderRow is { } row && (SnippetFolderBox.Text ?? string.Empty).Trim() != row.Folder)
        {
            Arrange(() => Editor.SetFolder(row, SnippetFolderBox.Text ?? string.Empty));
        }
    }

    // Eine Zeile heißt für eine Sprachausgabe wie ihr Befehl; der Name kann aus einem Import stammen.
    private static void NameRow(Control container)
    {
        if (container.DataContext is SnippetRow row)
        {
            AutomationProperties.SetName(container, Format.Visible(row.Name));
        }
    }
}
