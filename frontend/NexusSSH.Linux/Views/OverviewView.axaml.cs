using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>Die Übersicht aller offenen Sitzungen. Wer eine öffnet, tippt danach in ihrem Terminal weiter.</summary>
public sealed partial class OverviewView : UserControl
{
    private readonly ShellViewModel _shell;

    internal OverviewView(ShellViewModel shell)
    {
        InitializeComponent();
        _shell = shell;
        DataContext = shell;
        AddHandler(Button.ClickEvent, OnClicked);
        ManagePages.KeepFocus(this, SessionsList, () => FocusFirst());
        shell.Sessions.CollectionChanged += OnSessionsChanged;
        ShowSessions();
    }

    /// <summary>Die erste Sitzung; ohne offene gibt es auf der Seite nichts zu bedienen.</summary>
    internal bool FocusFirst() => ManagePages.FocusFirst(this, SessionsList.ContainerFromIndex(0)?.GetVisualDescendants().OfType<Button>().FirstOrDefault());

    internal void Release() => _shell.Sessions.CollectionChanged -= OnSessionsChanged;

    private void OnSessionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ShowSessions();

    private void ShowSessions()
    {
        var any = _shell.Sessions.Count > 0;
        OverviewEmptyText.IsVisible = !any;
        SessionsList.IsVisible = any;
    }

    // Die Sitzung kann unterdessen zu sein: Dann geschieht nichts.
    private void OnClicked(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { Name: "OverviewSession", Tag: SessionViewModel session } && _shell.Sessions.Contains(session))
        {
            e.Handled = true;
            _shell.ActiveSession = session;
            _shell.FocusTerminal();
        }
    }
}
