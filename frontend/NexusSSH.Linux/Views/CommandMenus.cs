using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Threading;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Menüs aus den Befehlen der Shell. Ein Text – auch einer vom Server – steht immer in einem TextBlock: Als Überschrift eines
/// Eintrags läse ihn Avalonia als Text mit Zugriffstaste und verschluckte den ersten Unterstrich.
/// </summary>
internal static class CommandMenus
{
    /// <summary>Ein Menü ging auf; die Tests sehen so hinein.</summary>
    internal static event Action<MenuFlyout>? Shown;

    /// <param name="focusTabs">
    /// Gibt dem aktiven Reiter den Fokus: Ein Menü gibt ihn dem zurück, der ihn vorher hatte, und der kann unterdessen fort sein.
    /// </param>
    /// <param name="isOver">
    /// Ob es das, wofür das Menü aufging, nicht mehr gibt (ein Server beendete die Sitzung). Dann gibt es den Fokus auch dem
    /// Terminal nicht zurück: Dort steht jetzt ein anderes, und was der Benutzer noch für das Menü tippt, ginge in dessen Shell.
    /// </param>
    public static void Show(MenuFlyout menu, Control at, Action focusTabs, bool atPointer = false, Func<bool>? isOver = null)
    {
        var top = TopLevel.GetTopLevel(at);
        var before = top?.FocusManager?.GetFocusedElement() as Control;
        menu.Closed += (_, _) =>
        {
            var gone = before is not null && (TopLevel.GetTopLevel(before) is null || !before.IsEffectivelyVisible);

            // In ein Feld hat unterdessen vielleicht jemand geklickt; unter einem Dialog hat hier niemand etwas zu suchen.
            if ((gone || isOver?.Invoke() == true)
                && top?.FocusManager?.GetFocusedElement() is not TextBox
                && !(top is Window window && WindowLock.IsLocked(window)))
            {
                focusTabs();
            }
        };
        menu.ShowAt(at, atPointer);
        Shown?.Invoke(menu);
    }

    /// <summary>Die Befehle in dieser Reihenfolge; <c>null</c> ist eine Linie. Was gerade nicht geht, fehlt.</summary>
    public static void Fill(ItemCollection items, ShellViewModel shell, IEnumerable<string?> ids, Action<string> run)
    {
        var line = false;
        foreach (var id in ids)
        {
            if (id is null)
            {
                line = items.Count > 0;
                continue;
            }

            if (shell.Commands.FirstOrDefault(command => command.Id == id) is not { IsAvailable: true } command)
            {
                continue;
            }

            if (line)
            {
                items.Add(new Separator());
                line = false;
            }

            items.Add(Item(command.Title, command.Shortcut?.Display ?? string.Empty, () => run(id)));
        }
    }

    /// <summary>Das Menü „Teilen“: alle Befehle, was nicht geht, grau; die Schalter hinter einer Linie.</summary>
    /// <param name="forSession">Wer „Teilen mit …“ ausführt (<see cref="AddSplitWith"/>).</param>
    public static void FillSplit(ItemCollection items, ShellViewModel shell, Action<string> run, Action<Action>? forSession = null)
    {
        var toggles = false;
        foreach (var id in ShellViewModel.SplitMenuIds)
        {
            if (shell.Commands.FirstOrDefault(command => command.Id == id) is not { } command)
            {
                continue;
            }

            var state = shell.SplitMenuState(id);
            if (state is not null && !toggles)
            {
                items.Add(new Separator());
            }

            toggles |= state is not null;
            var item = Item(command.Title, command.Shortcut?.Display ?? string.Empty, () => run(id));
            item.IsEnabled = command.IsAvailable;
            if (state is { } on)
            {
                item.ToggleType = MenuItemToggleType.CheckBox;
                item.IsChecked = on;
            }

            items.Add(item);
        }

        AddSplitWith(items, shell, forSession);
    }

    /// <summary>Das aktive Terminal mit einer anderen offenen Sitzung teilen.</summary>
    /// <param name="run">Wer das Gewählte ausführt; ohne Angabe geschieht es für die Sitzung, die dann aktiv ist.</param>
    public static void AddSplitWith(ItemCollection items, ShellViewModel shell, Action<Action>? run = null)
    {
        var others = shell.CanSplit
            ? shell.Sessions.Where(other => !ReferenceEquals(other, shell.ActiveSession) && !other.IsVirtual).ToList()
            : [];
        if (others.Count == 0)
        {
            return;
        }

        var menu = Item(L.Get("TabsSplitWith"), string.Empty, null);
        menu.IsEnabled = true;
        foreach (var other in others)
        {
            menu.Items.Add(Item(other.Title, string.Empty, () => (run ?? (action => action()))(() =>
            {
                shell.SplitWith(other, sideBySide: true);
                shell.FocusTerminal();
            })));
        }

        items.Add(new Separator());
        items.Add(menu);
    }

    /// <summary>Farbschemata und Schriftgröße des Terminals, bis es die Einstellungen gibt.</summary>
    public static void FillLook(ItemCollection items, ShellViewModel shell, Action<string> run)
    {
        foreach (var theme in shell.Themes)
        {
            var item = Item(theme.Name, string.Empty, () => run($"theme.{theme.Id}"));
            item.ToggleType = MenuItemToggleType.Radio;
            item.IsChecked = shell.TerminalTheme.Id == theme.Id;
            items.Add(item);
        }

        Fill(items, shell, [null, "terminal.zoomIn", "terminal.zoomOut", "terminal.zoomReset"], run);
    }

    /// <param name="action"><c>null</c>: nur eine Überschrift.</param>
    /// <param name="name">Was eine Sprachausgabe liest; ohne Angabe der Text.</param>
    public static MenuItem Item(string text, string detail, Action? action, string? name = null)
    {
        var header = new DockPanel { LastChildFill = true };
        if (detail.Length > 0)
        {
            var right = new TextBlock { Text = detail, Margin = new(24, 0, 0, 0), Opacity = 0.7 };
            DockPanel.SetDock(right, Dock.Right);
            header.Children.Add(right);
        }

        header.Children.Add(new TextBlock { Text = text, MaxWidth = 420, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis });
        var item = new MenuItem { Header = header, IsEnabled = action is not null };
        AutomationProperties.SetName(item, name ?? (detail.Length > 0 ? $"{text}, {detail}" : text));
        if (action is not null)
        {
            // Erst, wenn das Menü zu ist und den Fokus zurückgegeben hat.
            item.Click += (_, _) => Dispatcher.UIThread.Post(action);
        }

        return item;
    }
}
