using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Threading;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux;

/// <summary>
/// Die eigenen Fenster abgelöster Terminals: öffnet eines, sobald die Shell eine Sitzung löst
/// (<see cref="ShellViewModel.DetachedChanged"/>), schließt es mit seiner Sitzung und nennt den Dialogen das Fenster einer Sitzung –
/// ihre Rückfragen gehen dort auf. Vor das Hauptfenster kommt keines: Was beim Start wieder in einem eigenen Fenster steht, geht erst
/// nach ihm auf und nimmt sich nicht den Vordergrund; nach vorn kommt nur, was der Benutzer gerade selbst gelöst hat.
/// </summary>
internal sealed class TerminalWindows
{
    private readonly ShellViewModel _shell;
    private readonly DialogService _dialogs;
    private readonly Dictionary<string, TerminalWindow> _open = new(StringComparer.Ordinal);
    private readonly List<SessionViewModel> _waiting = [];
    private bool _started;
    private bool _ended;

    /// <param name="main">Das Hauptfenster: Erst wenn es steht, gehen eigene Fenster auf.</param>
    /// <param name="createHost">Die Terminal-Seite eines Fensters für genau diese Sitzung.</param>
    public TerminalWindows(ShellViewModel shell, DialogService dialogs, Window main, Func<SessionViewModel, TerminalHost> createHost)
    {
        (_shell, _dialogs, CreateHost) = (shell, dialogs, createHost);
        shell.DetachedChanged += OnDetachedChanged;
        shell.Sessions.CollectionChanged += OnSessionsChanged;
        main.Opened += (_, _) => Start();

        // Wo das Terminal einer Sitzung steht: im eigenen Fenster, sonst im Hauptfenster. Dort sperrt ihre Anmeldung die Tasten.
        dialogs.SessionWindow = id => shell.Sessions.FirstOrDefault(session => session.Id == id) is not { } session ? null
            : session.IsDetached ? _open.GetValueOrDefault(id)
            : main;
    }

    /// <summary>Die Terminal-Seite eines neuen Fensters; die Tests nehmen eine eigene.</summary>
    internal Func<SessionViewModel, TerminalHost> CreateHost { get; set; }

    /// <summary>Neue Fenster nehmen den Fokus nicht, auch wenn der Benutzer sie löst (<c>--no-activate</c>, Selbsttest).</summary>
    public bool Quiet { get; set; }

    /// <summary>Ob sich eine Sitzung merkt, wo ihr Fenster steht; im Selbsttest nicht.</summary>
    public bool Remember { get; set; } = true;

    /// <summary>Alle offenen Fenster.</summary>
    public IReadOnlyCollection<TerminalWindow> All => _open.Values;

    /// <summary>Das Fenster der Sitzung; <c>null</c>, wenn sie keines hat.</summary>
    public TerminalWindow? Of(SessionViewModel session) => _open.GetValueOrDefault(session.Id);

    /// <summary>Holt das Fenster der Sitzung nach vorn – der Benutzer hat es verlangt.</summary>
    public void Show(SessionViewModel session)
    {
        if (session.IsDetached && _started && Ensure(session, activate: false) is { } window)
        {
            window.Activate();
        }
    }

    /// <summary>Die App endet: alle Fenster zu, ohne dass ihre Sitzungen zurückkehren. Von der Shell hört es danach nichts mehr.</summary>
    public void CloseAll()
    {
        _ended = true;
        _shell.DetachedChanged -= OnDetachedChanged;
        _shell.Sessions.CollectionChanged -= OnSessionsChanged;
        _waiting.Clear();
        foreach (var window in _open.Values.ToList())
        {
            window.CloseForExit();
        }
    }

    // Was vor dem Hauptfenster gelöst wurde (die Tabs vom letzten Mal), wartet auf es.
    private void Start()
    {
        _started = true;
        foreach (var session in _waiting.ToList())
        {
            if (session.IsDetached && _shell.Sessions.Contains(session))
            {
                Ensure(session, activate: false);
            }
        }

        _waiting.Clear();
    }

    private void OnDetachedChanged(SessionViewModel session)
    {
        if (_ended)
        {
            return;
        }

        // Zurück im Hauptfenster: Eine laufende Anmeldung sperrt es jetzt; das eigene Fenster gibt sie frei, sobald es zugeht.
        if (!session.IsDetached)
        {
            _dialogs.Follow(session.Id);
            return;
        }

        if (_started)
        {
            Ensure(session, activate: !Quiet);
        }
        else if (!_waiting.Contains(session))
        {
            _waiting.Add(session);
        }
    }

    private void OnSessionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => CloseGone();

    // Eine Sitzung, die schließt, nimmt ihr Fenster mit.
    private void CloseGone()
    {
        _waiting.RemoveAll(session => !_shell.Sessions.Contains(session));
        foreach (var window in _open.Values.Where(window => !_shell.Sessions.Contains(window.Session)).ToList())
        {
            window.CloseForExit();
        }
    }

    private TerminalWindow? Ensure(SessionViewModel session, bool activate)
    {
        if (_open.TryGetValue(session.Id, out var open))
        {
            return open;
        }

        if (_ended || !_shell.Sessions.Contains(session))
        {
            return null;
        }

        var window = new TerminalWindow(_shell, session, _dialogs, CreateHost(session), Remember, activate);
        _open[session.Id] = window;
        window.Closed += (_, _) =>
        {
            if (_open.TryGetValue(session.Id, out var known) && ReferenceEquals(known, window))
            {
                _open.Remove(session.Id);
            }
        };

        // Wer es gelöst hat, tippt darin weiter – sobald es steht.
        if (activate)
        {
            window.Opened += (_, _) => Dispatcher.UIThread.Post(window.WantTerminal, DispatcherPriority.Background);
        }

        window.Show();

        // Läuft gerade eine Anmeldung dieser Sitzung (zwischen zwei Fragen), sperrt sie von jetzt an auch dieses Fenster.
        _dialogs.Follow(window.Session.Id);
        return window;
    }
}
