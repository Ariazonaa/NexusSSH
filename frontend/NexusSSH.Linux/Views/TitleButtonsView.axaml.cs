using Avalonia.Controls;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>Die Knöpfe rechts in der Titelleiste. Ihre Menüs entstehen bei jedem Öffnen neu aus den Befehlen.</summary>
public sealed partial class TitleButtonsView : UserControl
{
    private readonly ShellViewModel _shell;

    public TitleButtonsView(ShellViewModel shell)
    {
        InitializeComponent();
        _shell = shell;
        SplitButton.Click += (_, _) => Show(SplitButton, SplitMenu());
        LookButton.Click += (_, _) => Show(LookButton, Menu((menu, _) => CommandMenus.FillLook(menu.Items, shell, Run)));
        FindButton.Click += (_, _) => Run("terminal.find");
        FilesButton.Click += (_, _) => Run("view.sftp");
        SnippetsButton.Click += (_, _) => Run("view.snippets");
    }

    /// <summary>Führt einen Befehl aus, den der Benutzer hier gewählt hat.</summary>
    internal Action<string> Run { get; set; } = _ => { };

    /// <summary>Gibt dem aktiven Reiter den Fokus.</summary>
    internal Action FocusTabs { get; set; } = () => { };

    /// <summary>Das Menü „Teilen“, wie es gerade aussähe; der Selbsttest baut es auch.</summary>
    internal MenuFlyout SplitMenu() => Menu((menu, forSession) => CommandMenus.FillSplit(menu.Items, _shell, id => forSession(() => Run(id)), forSession));

    private void Show(Button button, MenuFlyout menu)
    {
        var session = _shell.ActiveSession;
        CommandMenus.Show(menu, button, FocusTabs, isOver: () => session is not null && !_shell.Sessions.Contains(session));
    }

    // Geteilt wird das Terminal, das beim Öffnen vorn war. Bis zum Wählen kann ein Server es beendet oder einen anderen Reiter nach
    // vorn geholt haben, und dann träfe der Befehl einen, den niemand gemeint hat.
    private MenuFlyout Menu(Action<MenuFlyout, Action<Action>> fill)
    {
        var session = _shell.ActiveSession;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        fill(menu, ForSession);
        return menu;

        void ForSession(Action action)
        {
            if (session is not null && _shell.Sessions.Contains(session))
            {
                _shell.ActiveSession = session;
                action();
            }
        }
    }
}
