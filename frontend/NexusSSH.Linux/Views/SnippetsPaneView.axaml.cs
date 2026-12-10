using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Die Snippets neben dem Terminal. Ausgeführt wird im aktiven Terminal; danach gehört der Fokus wieder ihm, dort steht der Befehl. Die
/// Liste wird bei jedem Buchstaben im Suchfeld neu gebaut: Wer in einer Zeile stand, steht danach im Suchfeld (oder wieder auf der
/// Überschrift, die er eben auf- oder zugeklappt hat).
/// </summary>
public sealed partial class SnippetsPaneView : UserControl
{
    private readonly ShellViewModel _shell;

    internal SnippetsPaneView(ShellViewModel shell)
    {
        InitializeComponent();
        _shell = shell;
        DataContext = shell;
        AddSnippetButton.Click += (_, _) => shell.EditSnippet(null);
        SnippetSearchBox.AddHandler(KeyDownEvent, OnSearchKey, RoutingStrategies.Tunnel);
        SnippetPaneList.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        SnippetPaneList.AddHandler(TappedEvent, OnTapped, handledEventsToo: true);
        SnippetPaneList.AddHandler(Button.ClickEvent, OnPenClicked);
        SnippetPaneList.AddHandler(ContextRequestedEvent, OnContextRequested);
        SnippetPaneList.ContainerPrepared += (_, e) => AutomationProperties.SetName(e.Container, Format.Visible(e.Container.DataContext?.ToString() ?? string.Empty));
        SnippetPaneList.ContainerClearing += (_, e) =>
        {
            if (e.Container.IsKeyboardFocusWithin)
            {
                SnippetSearchBox.Focus();
            }
        };
        FocusRescue.Watch(this, () => SnippetSearchBox.Focus());
    }

    /// <summary>Für den Wechsel von Bereich zu Bereich (F6): der Fokus kommt ins Suchfeld.</summary>
    internal bool FocusSearch() => SnippetSearchBox.Focus(NavigationMethod.Tab);

    /// <summary>Das Menü einer Zeile; der Selbsttest baut es auch.</summary>
    internal MenuFlyout Menu(SnippetItem item)
    {
        var menu = new MenuFlyout();
        if (item.Snippet is { } snippet)
        {
            menu.Items.Add(CommandMenus.Item(L.Get("SnippetEdit", Format.Visible(item.Name)), string.Empty, () => _shell.EditSnippet(snippet)));
        }

        return menu;
    }

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                if (_shell.RunFirstSnippet())
                {
                    _shell.FocusTerminal();
                }

                e.Handled = true;
                break;

            case Key.Escape when _shell.HasActiveSession:
                _shell.FocusTerminal();
                e.Handled = true;
                break;

            // In die Liste: Die Pfeile im Feld bewegten sonst nur den Cursor.
            case Key.Down when SnippetPaneList.ItemCount > 0:
                SnippetPaneList.SelectedIndex = Math.Max(0, SnippetPaneList.SelectedIndex);
                SnippetPaneList.ContainerFromIndex(SnippetPaneList.SelectedIndex)?.Focus(NavigationMethod.Directional);
                e.Handled = true;
                break;
        }
    }

    // Die Liste nimmt Enter selbst (zum Wählen): Hier führt es aus, wie ein Klick. F2 und Umschalt+F10 öffnen den Befehl im Editor bzw.
    // das Menü der Zeile.
    private void OnListKey(object? sender, KeyEventArgs e)
    {
        if (SnippetPaneList.SelectedItem is not SnippetItem item)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter or Key.Space when e.KeyModifiers == KeyModifiers.None:
                Use(item, keyboard: true);
                e.Handled = true;
                break;

            case Key.F2 when item.Snippet is { } snippet:
                _shell.EditSnippet(snippet);
                e.Handled = true;
                break;

            case Key.Escape when _shell.HasActiveSession:
                _shell.FocusTerminal();
                e.Handled = true;
                break;
        }
    }

    private void OnTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is null
            && source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is SnippetItem item)
        {
            Use(item, keyboard: false);
        }
    }

    private void OnPenClicked(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { Name: "SnippetPen", Tag: SnippetItem { Snippet: { } snippet } })
        {
            e.Handled = true;
            _shell.EditSnippet(snippet);
        }
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var at = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (at?.DataContext is SnippetItem { Snippet: not null } item)
        {
            e.Handled = true;
            CommandMenus.Show(Menu(item), at, () => SnippetSearchBox.Focus(), atPointer: e.TryGetPosition(at, out _));
        }
    }

    // Eine Überschrift klappt ihren Ordner ein oder aus; ein Befehl wird ausgeführt, und danach gehört der Fokus dem Terminal. Die
    // Liste wird beim Klappen ersetzt: Wer mit der Tastatur kam, bleibt auf der Überschrift.
    private void Use(SnippetItem item, bool keyboard)
    {
        if (item.IsHeading)
        {
            _shell.ToggleSnippetFolder(item.Folder);
            if (keyboard)
            {
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        var index = _shell.SnippetItems.ToList().FindIndex(other => other.IsHeading && other.Folder == item.Folder);
                        if (index >= 0)
                        {
                            SnippetPaneList.SelectedIndex = index;
                            SnippetPaneList.ContainerFromIndex(index)?.Focus(NavigationMethod.Directional);
                        }
                    },
                    DispatcherPriority.Background);
            }
        }
        else if (item.Snippet is { } snippet && _shell.RunSnippet(snippet))
        {
            _shell.FocusTerminal();
        }
    }
}
