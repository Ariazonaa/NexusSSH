using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Das Terminal, darüber die Suche, darunter, warum eine Verbindung zu Ende ist. Geteilt, gezogen und vergrößert wird in der
/// einen Terminal-Seite; welche Terminals sie wie zeigt, schickt ihr der Wirt aus <see cref="ShellViewModel.Layout"/>.
/// </summary>
public sealed partial class TerminalWorkspaceView : UserControl
{
    // Die Liste über alle Terminals sucht erst, wenn der Benutzer kurz innehält.
    internal static readonly TimeSpan ListDelay = TimeSpan.FromMilliseconds(250);

    private readonly ShellViewModel _shell;
    private readonly DispatcherTimer _listDelay;
    private SessionViewModel? _watched;

    public TerminalWorkspaceView(ShellViewModel shell)
    {
        _shell = shell;
        InitializeComponent();
        _listDelay = new DispatcherTimer { Interval = ListDelay };
        _listDelay.Tick += (_, _) => SearchAll();
        FindBox.KeyDown += OnFindKey;

        // Vor der Liste: Sie nähme die Eingabetaste zum Wählen.
        HitsList.AddHandler(KeyDownEvent, OnHitsKey, RoutingStrategies.Tunnel);
        HitsList.Tapped += (_, e) => Reveal((e.Source as Control)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as SearchHit);
        PreviousButton.Click += (_, _) => Search.FindPrevious();
        NextButton.Click += (_, _) => Search.FindNext();
        CloseButton.Click += (_, _) => Search.Close();

        // Was ein Server ausgab, liest auch eine Sprachausgabe nur gesäubert.
        HitsList.ContainerPrepared += (_, e) =>
        {
            if (e.Container.DataContext is SearchHit hit)
            {
                AutomationProperties.SetName(e.Container, Format.Visible(hit.ToString()));
            }
        };

        // Neue Fundstellen ersetzen alle: Wer in der Liste steht, steht danach im Feld.
        HitsList.ContainerClearing += (_, e) =>
        {
            if (e.Container.IsKeyboardFocusWithin)
            {
                FindBox.Focus();
            }
        };
        ListButton.IsCheckedChanged += (_, _) => ShowHits();
        ReconnectButton.Click += (_, _) => Reconnect();
        DetachedShowButton.Click += (_, _) =>
        {
            if (_shell.ActiveSession is { IsDetached: true } session)
            {
                ShowWindow(session);
            }
        };
        DetachedReattachButton.Click += (_, _) =>
        {
            // Wer es zurückholt, tippt danach darin.
            if (_shell.ActiveSession is { } session && _shell.Reattach(session))
            {
                _shell.FocusTerminal();
            }
        };
        Search.Opened += OnSearchOpened;
        Search.PropertyChanged += OnSearchChanged;
        shell.PropertyChanged += OnShellChanged;
        shell.DetachedChanged += OnDetachedChanged;
        Spoken.Follow(FindSummary);
        Spoken.Follow(HitsSummary);
        Spoken.Follow(ClosedText);
        ShowSearch();
        Watch();
    }

    public TerminalSearchViewModel Search => _shell.Search;

    /// <summary>Gibt dem aktiven Reiter den Fokus: Was ihn hier hatte, verschwindet gleich von selbst.</summary>
    internal Action FocusTabs { get; set; } = () => { };

    /// <summary>Holt das eigene Fenster einer Sitzung nach vorn („Fenster zeigen“).</summary>
    internal Action<SessionViewModel> ShowWindow { get; set; } = _ => { };

    /// <summary>Ob der Fokus auf dem Hinweis liegt, dass das Terminal in einem eigenen Fenster steht.</summary>
    internal bool HasNoteFocus => DetachedNote.IsKeyboardFocusWithin;

    /// <summary>Setzt den Fokus auf „Fenster zeigen“, wenn statt des Terminals der Hinweis dasteht. <c>false</c>, wenn nicht.</summary>
    internal bool FocusNote() => DetachedNote.IsVisible && DetachedShowButton.Focus(NavigationMethod.Tab);

    /// <summary>Das Terminal; es entsteht mit der ersten Sitzung.</summary>
    internal TerminalHost? Terminal { get; private set; }

    /// <summary>Ob der Fokus in der Suche liegt.</summary>
    internal bool HasSearchFocus => FindBar.IsKeyboardFocusWithin || HitsPane.IsKeyboardFocusWithin;

    internal void Show(TerminalHost terminal)
    {
        Terminal = terminal;
        terminal.BackgroundChanged += (IBrush brush) => TerminalCard.Background = brush;
        terminal.Left += _ => ShowNote();
        TerminalCard.Child = terminal;
    }

    internal void FocusSearch()
    {
        FindBox.Focus();
        FindBox.SelectAll();
    }

    internal void Release()
    {
        _listDelay.Stop();
        Search.Opened -= OnSearchOpened;
        Search.PropertyChanged -= OnSearchChanged;
        _shell.PropertyChanged -= OnShellChanged;
        _shell.DetachedChanged -= OnDetachedChanged;
        _watched?.PropertyChanged -= OnSessionChanged;
        Terminal?.Release();
    }

    // --- Suche ---

    private void OnSearchOpened()
    {
        ShowSearch();
        FocusSearch();
    }

    private void OnSearchChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(TerminalSearchViewModel.IsOpen):
                ShowSearch();
                break;

            case nameof(TerminalSearchViewModel.Query) when HitsPane.IsVisible:
                _listDelay.Stop();
                _listDelay.Start();
                break;
        }
    }

    // Der Fokus geht ins Terminal zurück, wenn er in der Leiste lag, die gerade verschwindet; wer woanders ist, bleibt dort.
    private void ShowSearch()
    {
        var had = HasSearchFocus;
        FindBar.IsVisible = Search.IsOpen;
        ShowHits();
        if (!Search.IsOpen && had)
        {
            _shell.FocusTerminal();
        }
    }

    private void ShowHits()
    {
        var had = HitsPane.IsKeyboardFocusWithin;
        HitsPane.IsVisible = Search.IsOpen && ListButton.IsChecked == true;
        if (HitsPane.IsVisible)
        {
            SearchAll();
        }
        else if (had && Search.IsOpen)
        {
            FocusSearch();
        }
    }

    /// <summary>Ob gewartet wird, bis der Benutzer innehält.</summary>
    internal bool IsListWaiting => _listDelay.IsEnabled;

    internal void SearchAll()
    {
        _listDelay.Stop();
        Search.ListQuery = Search.Query;
        Search.SearchAll();
    }

    private void Reveal(SearchHit? hit)
    {
        if (hit is not null)
        {
            Search.Reveal(hit);
        }
    }

    private void OnFindKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when e.KeyModifiers is KeyModifiers.None:
                Search.FindNext();
                break;
            case Key.Enter when e.KeyModifiers is KeyModifiers.Shift:
                Search.FindPrevious();
                break;
            case Key.Escape:
                Search.Close();
                break;
            case Key.Down when HitsPane.IsVisible && Search.Hits.Count > 0:
                HitsList.SelectedIndex = Math.Max(HitsList.SelectedIndex, 0);
                (HitsList.ContainerFromIndex(HitsList.SelectedIndex) ?? (Control)HitsList).Focus(NavigationMethod.Directional);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnHitsKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter or Key.Space:
                Reveal(HitsList.SelectedItem as SearchHit);
                break;
            case Key.Escape:
                Search.Close();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    // --- Verbindung zu Ende ---

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.ActiveSession):
                Watch();
                break;

            case nameof(ShellViewModel.ShowsDetachedNote):
                ShowNote();
                break;
        }
    }

    // Erst nachdem die Seite davon hörte: Sie hat das Terminal dann abgegeben oder gibt es gerade ab.
    private void OnDetachedChanged(SessionViewModel session) => Dispatcher.UIThread.Post(ShowNote);

    private void Watch()
    {
        _watched?.PropertyChanged -= OnSessionChanged;
        _watched = _shell.ActiveSession;
        _watched?.PropertyChanged += OnSessionChanged;
        ShowClosed();
        ShowNote();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionViewModel.State) or nameof(SessionViewModel.IsClosed) or nameof(SessionViewModel.StatusText))
        {
            ShowClosed();
        }
        else if (e.PropertyName == nameof(SessionViewModel.Title))
        {
            ShowNote();
        }
    }

    // Statt des Terminals der Hinweis, wo es steht. Was den Fokus hat und dabei verschwindet, gibt ihn vorher dem aktiven Reiter. Die Seite
    // weicht erst, wenn sie den Inhalt des Terminals genannt hat (Left): Verdeckt drosselt WebKit sie vielleicht, und die Frist ist kurz.
    private void ShowNote()
    {
        var note = _shell.ShowsDetachedNote && !(_shell.ActiveSession is { } active && Terminal?.HasSession(active.Id) == true);
        if ((note && TerminalCard.IsKeyboardFocusWithin) || (!note && DetachedNote.IsKeyboardFocusWithin))
        {
            FocusTabs();
        }

        DetachedText.Text = note && _shell.ActiveSession is { } session ? L.Get("DetachedNote", Format.Visible(session.Title)) : string.Empty;
        DetachedNote.IsVisible = note;
        TerminalCard.IsVisible = !note;
    }

    private void ShowClosed()
    {
        var closed = _watched is { IsClosed: true };
        ClosedText.Text = closed ? Format.Visible(_watched!.StatusText) : string.Empty;
        AutomationProperties.SetName(ReconnectButton, closed ? $"{ReconnectButton.Content}: {ClosedText.Text}" : null);

        // Sie verschwindet auch von selbst: ein selbsttätiger Versuch, ein anderer Tab, den ein Server nach vorn holt. Verlangt wird
        // der Fokus deshalb nicht, und nirgends darf er auch nicht liegen. Wer den Knopf drückt, will ins Terminal (Reconnect).
        if (!closed && ClosedBar.IsKeyboardFocusWithin)
        {
            FocusTabs();
        }

        ClosedBar.IsVisible = closed;
    }

    private void Reconnect()
    {
        _watched?.Reconnect();
        _shell.FocusTerminal();
    }
}
