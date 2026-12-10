using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Services;

/// <summary>Der Titel des Fensters, wie ihn Taskleiste und Fensterumschalter zeigen: was offen ist und der Name der App.</summary>
public static class WindowTitle
{
    /// <summary>
    /// Der Name, den der Benutzer dem Tab gab, sonst der des Profils. Text des Servers kommt nicht in Taskleiste,
    /// Fensterumschalter oder Bildschirmfreigabe, auch wenn er am Reiter steht: weder der Titel, den ein Programm setzt
    /// (<see cref="SessionViewModel.ServerTitle"/>), noch der Name eines Fensters von tmux
    /// (<see cref="SessionViewModel.IsTitleFromServer"/>).
    /// </summary>
    public static string Of(ShellViewModel shell)
        => shell.ActiveSession is { } session ? Of(session) : $"{L.Get("CmdHome")} – NexusSSH";

    /// <summary>Der Titel des eigenen Fensters einer Sitzung, nach derselben Regel: nie Text des Servers.</summary>
    public static string Of(SessionViewModel session)
        => $"{Format.Visible((session.IsTitleFromServer ? null : session.CustomTitle) ?? session.Profile.Name)} – NexusSSH";
}
