using Avalonia.Controls;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Die Seiten über den Bereichen außer den Einstellungen: der Betrachter (<see cref="ShellViewModel.Viewer"/>), die Protokolle
/// (<see cref="ShellViewModel.Logs"/>), die Server-Details (<see cref="ShellViewModel.Details"/>) und die Hilfe
/// (<see cref="ShellViewModel.IsHelpOpen"/>). Sie liegen in der Karte wie die Einstellungen; was darunter liegt, blendet das Fenster aus
/// (<c>MainWindow.ShowTerminal</c>). Höchstens eine ist zu sehen – die Einstellungen liegen über ihnen, und dann ist keine zu sehen.
/// </summary>
internal sealed class ServerPages
{
    private readonly ShellViewModel _shell;

    public ServerPages(ShellViewModel shell)
    {
        _shell = shell;
        Viewer = new FileViewerView(shell) { Name = "ViewerPage", IsVisible = false };
        Logs = new ServerLogsView(shell) { Name = "LogsPage", IsVisible = false };
        Details = new ServerDetailsView(shell) { Name = "DetailsPage", IsVisible = false };
        Help = new HelpView(shell) { Name = "HelpPage", IsVisible = false };
    }

    public FileViewerView Viewer { get; }

    public ServerLogsView Logs { get; }

    public ServerDetailsView Details { get; }

    public HelpView Help { get; }

    /// <summary>Ob eine der Seiten offen ist (auch unter den Einstellungen): Dann ist, was darunter liegt, ausgeblendet.</summary>
    public bool IsOpen => _shell.Viewer is not null || _shell.HasServerPage || _shell.IsHelpOpen;

    /// <summary>Die Seite, die zu sehen ist; <c>null</c>, wenn keine.</summary>
    public Control? Shown => Help.IsVisible ? Help : Logs.IsVisible ? Logs : Details.IsVisible ? Details : Viewer.IsVisible ? Viewer : null;

    /// <summary>Ob der Fokus auf einer der Seiten liegt.</summary>
    public bool HasFocus => Viewer.IsKeyboardFocusWithin || Logs.IsKeyboardFocusWithin || Details.IsKeyboardFocusWithin || Help.IsKeyboardFocusWithin;

    /// <summary>Legt die Seiten in die Karte, unter die Einstellungen.</summary>
    public void AddTo(Panel card, int below)
    {
        card.Children.Insert(below, Help);
        card.Children.Insert(below, Details);
        card.Children.Insert(below, Logs);
        card.Children.Insert(below, Viewer);
    }

    /// <summary>
    /// Blendet die Seite ein, die offen ist. Die Seiten eines Servers liegen über dem Betrachter – so wie unter Windows, wo sie nach ihm in
    /// der Karte stehen; Protokolle und Details gibt es nie zugleich. Die Hilfe liegt wie die Einstellungen über allen: Wer sie verlangt,
    /// will sie sehen, auch wenn darunter eine Datei offen ist (Protokolle und Details schließt sie, Core).
    /// </summary>
    public void Apply()
    {
        var free = !_shell.IsSettingsOpen;
        Help.IsVisible = free && _shell.IsHelpOpen;
        free &= !Help.IsVisible;
        Logs.IsVisible = free && _shell.Logs is not null;
        Details.IsVisible = free && !Logs.IsVisible && _shell.Details is not null;
        Viewer.IsVisible = free && !Logs.IsVisible && !Details.IsVisible && _shell.Viewer is not null;
    }

    /// <summary>Gibt der Seite, die zu sehen ist, den Fokus; <c>false</c>, wenn keine zu sehen ist.</summary>
    public bool FocusShown()
    {
        switch (Shown)
        {
            case HelpView help:
                help.FocusFirst();
                return true;

            case FileViewerView viewer:
                viewer.FocusFirst();
                return true;

            case ServerLogsView logs:
                logs.FocusFirst();
                return true;

            case ServerDetailsView details:
                details.FocusFirst();
                return true;

            default:
                return false;
        }
    }

    public void Release()
    {
        Viewer.Release();
        Logs.Release();
        Details.Release();
        Help.Release();
    }
}
