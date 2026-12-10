using System.ComponentModel;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Terminals;

/// <summary>
/// Hängt die Sitzungen aus <see cref="ShellViewModel.Sessions"/> an eine Terminal-Seite (<c>Assets/terminal</c>) – alles,
/// was daran nicht Oberfläche ist. Die Seite selbst (<see cref="ITerminalPage"/>) und was nur die Oberfläche kann
/// (<see cref="ITerminalHostUi"/>) stellt das jeweilige Programm. Ablauf je Sitzung: <c>open</c> → <c>layout</c> → die
/// Seite meldet ihre Größe → erst dann startet die Sitzung, damit die Shell von Anfang an die richtige Zeilenbreite kennt.
/// <para>
/// Was die Seite zeigt (ein Terminal oder mehrere geteilt), bestimmt <see cref="ShellViewModel.Layout"/>; Suche,
/// Farbschema und Schriftgröße kommen ebenfalls aus dem ViewModel und werden hier nur weitergereicht.
/// </para>
/// <para>
/// Ausgabe läuft über <see cref="TerminalOutputPump"/>: Sie fasst Blöcke zusammen und hält eine Sitzung an, wenn
/// die Seite mit dem Zeichnen nicht nachkommt.
/// </para>
/// <para>
/// Was die Seite meldet, gilt als ungeprüft: <see cref="TerminalMessages.Parse"/> verwirft, was keine Nachricht ist, und
/// hier zählt nur, was zu einer Sitzung dieser Seite gehört und – wo die App gefragt haben muss – worum sie bat.
/// </para>
/// <para>Nur auf dem Thread der Oberfläche; allein Ausgabe der Sitzungen kommt von beliebigen Threads. An ihm muss ein
/// <see cref="SynchronizationContext"/> stehen (<see cref="ITerminalHostUi"/>).</para>
/// </summary>
public sealed class TerminalHostCore
{
    /// <summary>So oft steht im Protokoll, dass die Seite eine Nachricht nicht verarbeiten konnte.</summary>
    internal const int MaxLoggedFailures = 20;

    private readonly Dictionary<string, Attachment> _attached = new(StringComparer.Ordinal);
    private readonly TerminalOutputPump _pump;
    private bool _ready;
    private int _loggedFailures;

    // Sitzungen, die diese Seite verlassen: Sie nennt noch ihren Inhalt, dann erst schließt ihr Terminal hier. Jeder Umzug hat
    // seine Nummer: Was zu einem früheren gehört (eine Antwort der Seite, die Frist), gilt für einen späteren nicht.
    private readonly Dictionary<string, (int Number, TerminalFeed Feed)> _leaving = new(StringComparer.Ordinal);
    private int _moves;
    // Fertig, sobald die Seite steht; nach einem Absturz ist es ein neues, und was auf das alte wartete, gilt nicht mehr.
    private TaskCompletionSource _pageReady = new();
    private readonly SessionViewModel? _only;
    private readonly ITerminalPage _page;
    private readonly ITerminalHostUi _ui;
    private readonly SystemKind _system;
    private bool _released;

    /// <summary>Wie lange eine Seite Zeit hat, den Inhalt eines Terminals zu nennen, das umzieht.</summary>
    private static readonly TimeSpan SnapshotWait = TimeSpan.FromSeconds(3);

    /// <summary>Die Sitzung hat diese Seite verlassen (ihr Inhalt ist übergeben) – ein eigenes Fenster schließt dann.</summary>
    public event Action<SessionViewModel>? Left;

    /// <summary>
    /// Wer die Kürzel dieser Seite selbst führt, statt sie der Shell zu geben – ein eigenes Fenster, das nur manche gelten lässt
    /// (<see cref="ShellViewModel.RunsInOwnWindow"/>). <c>true</c>: erledigt. Ohne gehen alle an die Shell.
    /// </summary>
    public Func<string, bool>? Shortcuts { get; set; }

    /// <summary>Was die Seite von der Ausgabe dieser Sitzung noch nicht bestätigt hat, in Bytes.</summary>
    public long Backlog(string id) => _pump.Backlog(id);

    /// <summary>
    /// Ob die Seite das Terminal der Sitzung hat – auch, solange es auszieht und sie seinen Inhalt noch nicht nannte. Bis dahin muss sie zu
    /// sehen bleiben: Eine verdeckte Seite kann gedrosselt werden.
    /// </summary>
    public bool HasSession(string id) => _attached.ContainsKey(id) || _leaving.ContainsKey(id);

    /// <summary>Wertet in der Seite dieses Terminals etwas aus – nur für den Selbsttest.</summary>
    public async Task<string> EvaluateAsync(string script) => _ready ? await _page.RunAsync(script) ?? string.Empty : string.Empty;

    /// <param name="only">
    /// Die eine Sitzung, deren Terminal dieser Wirt in einem eigenen Fenster zeigt; <c>null</c> für das Hauptfenster,
    /// das alle übrigen zeigt.
    /// </param>
    /// <param name="system">Das System, dessen Zwischenablage gefüllt wird; ohne Angabe das, auf dem das Programm läuft.</param>
    public TerminalHostCore(ShellViewModel shell, ITerminalPage page, ITerminalHostUi ui, SessionViewModel? only = null, SystemKind? system = null)
    {
        Shell = shell;
        _page = page;
        _ui = ui;
        _only = only;
        _system = system ?? HostSystem.Current;
        _pump = new TerminalOutputPump(
            (id, data) => Post(TerminalMessages.Write(id, data.Span)),
            ui.Enqueue,
            (id, paused) =>
            {
                // Eine Sitzung, die gerade geht, bleibt angehalten: Weiter lässt sie das Terminal, das sie nimmt
                // (TerminalFeed.Attach) – bis dahin müsste jemand aufheben, was sie ausgibt.
                if (_attached.TryGetValue(id, out var attachment))
                {
                    attachment.Feed.SetPaused(paused);
                }
            });
        Shell.Sessions.CollectionChanged += OnSessionsChanged;
        Shell.DetachedChanged += OnDetachedChanged;
        Shell.PropertyChanged += OnShellPropertyChanged;
        Shell.UiRequested += OnUiRequested;

        var search = Shell.Search;
        search.FindRequested += OnFindRequested;
        search.ClearRequested += OnFindCleared;

        // Die Liste aller Fundstellen gilt den Terminals des Hauptfensters: Zwei Seiten antworteten sonst
        // nacheinander, und die zweite Antwort ersetzte die erste.
        if (_only is null)
        {
            search.ListRequested += (query, matchCase) => Post(TerminalMessages.Grep(query, matchCase));
            search.RevealRequested += OnRevealRequested;
        }

        SyncSessions();
    }

    /// <summary>
    /// Das Fenster dieses Hosts schließt: Er hört auf nichts mehr und schickt nichts mehr an seine Seite – die ist mit
    /// dem Fenster abgebaut. Was er noch zeigt, gibt er ohne Inhalt ab.
    /// </summary>
    public void Release()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        _ready = false;
        Shell.Sessions.CollectionChanged -= OnSessionsChanged;
        Shell.DetachedChanged -= OnDetachedChanged;
        Shell.PropertyChanged -= OnShellPropertyChanged;
        Shell.UiRequested -= OnUiRequested;
        Shell.Search.FindRequested -= OnFindRequested;
        Shell.Search.ClearRequested -= OnFindCleared;
        foreach (var (id, move) in _leaving.ToList())
        {
            _leaving.Remove(id);
            move.Feed.CompleteMove(_pump.TakeBack(id));
            _pump.Remove(id);
        }

        foreach (var attachment in _attached.Values.ToList())
        {
            var id = attachment.Session.Id;
            _attached.Remove(id);
            attachment.Session.PropertyChanged -= OnSessionChanged;
            if (!Shell.Sessions.Contains(attachment.Session))
            {
                // Die Sitzung ist zu (ihr Fenster schloss, bevor dieser Host davon hörte): Niemand hört mehr zu.
                _pump.Remove(id);
                if (Shell.TerminalFeeds.Remove(id))
                {
                    attachment.Feed.Dispose();
                }
            }
            else if (attachment.IsConnected)
            {
                // Das Fenster ging zu, ohne dass die Sitzung umzog: Ihre Ausgabe wird aufgehoben, bis wieder
                // ein Terminal sie nimmt – statt in eine Pumpe zu laufen, die niemand mehr leert. Dazu gehört, was die Seite
                // nie bestätigte und was dort noch wartete. Wer noch auf den Inhalt einer anderen Seite wartet, lässt ihn dem nächsten.
                attachment.Feed.BeginMove();
                attachment.Feed.CompleteMove(_pump.TakeBack(id));
                _pump.Remove(id);
            }
        }
    }

    private void OnSessionsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => SyncSessions();

    private void OnDetachedChanged(SessionViewModel session) => SyncSessions();

    private void OnFindRequested(FindRequest request)
        => PostToActive(id => TerminalMessages.Find(id, request.Query, request.MatchCase, request.Backwards, request.Incremental));

    private void OnFindCleared() => PostToActive(TerminalMessages.FindClear);

    private ShellViewModel Shell { get; }

    /// <summary>
    /// Die Seite ist fort (ihr Prozess abgestürzt) und lädt vielleicht neu. Die Sitzungen laufen weiter; was sie von jetzt an
    /// ausgeben, wird aufgehoben, bis die nächste Seite „bereit“ meldet – und davor, was die alte nie bestätigte. Was sie schon
    /// zeigte, ist mit ihr verloren.
    /// </summary>
    public void PageLost()
    {
        _ready = false;
        (_dumpAsked, _copyAsked, _outputAsked) = (false, false, false);
        if (_released)
        {
            return;
        }

        if (!_pageReady.Task.IsCompleted)
        {
            // Auch eine Seite, die vor dem ersten „bereit“ abstürzt, hält keinen laufenden Umzug mehr auf.
            foreach (var attachment in _attached.Values)
            {
                attachment.Feed.StopPausing();
            }

            return;
        }

        _pageReady = new TaskCompletionSource();
        foreach (var (id, move) in _leaving.ToList())
        {
            FinishLeaving(id, move.Number, null);
        }

        foreach (var attachment in _attached.Values)
        {
            // Wer noch auf den Inhalt einer anderen Seite wartet, wartet weiter; aufgehoben wird dort schon – aber
            // ohne diese Seite darf die Sitzung unterwegs nicht mehr angehalten bleiben.
            var feed = attachment.Feed;
            if (feed.IsAttached)
            {
                feed.BeginMove();
                feed.CompleteMove(_pump.TakeBack(attachment.Session.Id));
                attachment.IsConnected = false;
            }
            else
            {
                feed.StopPausing();
            }

            _ = ConnectAsync(attachment);
        }
    }

    /// <summary>Nimmt entgegen, was die Seite meldet, als JSON – ungeprüft.</summary>
    public void Receive(string json)
    {
        switch (TerminalMessages.Parse(json))
        {
            case WebMessage.Ready:
                // Kommt auch nach einem Neuladen der Seite: dann alles neu aufbauen. Was an die alte Seite
                // unterwegs war, bestätigt niemand mehr.
                _ready = true;
                _pump.Reset();
                PostOptions();
                PostBackdrop();
                foreach (var attachment in _attached.Values)
                {
                    Post(TerminalMessages.Open(attachment.Session.Id, MarkOf(attachment.Session), Shell.ThemeOverride(attachment.Session.Profile)));
                    PostLabel(attachment.Session);
                    PostNames(attachment.Session);
                }

                PostLayout();
                _pageReady.TrySetResult();
                break;

            // Nur als Antwort auf die Bitte beim Umzug, und nur für eine Sitzung, die gerade geht.
            case WebMessage.Snapshot snapshot:
                FinishLeaving(snapshot.Id, snapshot.Number, System.Text.Encoding.UTF8.GetBytes(snapshot.Data));
                break;

            case WebMessage.Resize resize when _attached.TryGetValue(resize.Id, out var attachment):
                attachment.Size = (resize.Columns, resize.Rows);
                ApplySize(attachment);
                break;

            // Über die Shell: Sie reicht die Eingabe an die ganze geteilte Ansicht, wenn das eingeschaltet ist.
            case WebMessage.Input input when _attached.TryGetValue(input.Id, out var attachment):
                Shell.Input(attachment.Session, input.Data);
                break;

            case WebMessage.Bell bell when _attached.TryGetValue(bell.Id, out var attachment):
                Shell.OnTerminalBell(attachment.Session);
                break;

            case WebMessage.Notice notice when _attached.TryGetValue(notice.Id, out var attachment):
                Shell.OnTerminalNotice(attachment.Session, notice.Title, notice.Body);
                break;

            // Der Titel, den ein Programm auf dem Server gesetzt hat – die Sitzung säubert ihn und entscheidet, ob er
            // am Reiter steht.
            case WebMessage.TitleChanged title when _attached.TryGetValue(title.Id, out var attachment):
                attachment.Session.SetServerTitle(title.Title);
                break;

            case WebMessage.DirectoryChanged directory when _attached.TryGetValue(directory.Id, out var attachment):
                Shell.OnTerminalDirectory(attachment.Session, directory.Path);
                break;

            // Mit Strg angeklickt. Die Adresse ist schon geprüft (nur http und https) und geht als Adresse an
            // Windows, nie als Befehlszeile – sie stand in der Ausgabe eines Servers.
            case WebMessage.LinkActivated link when _attached.TryGetValue(link.Id, out var attachment):
                Shell.OnTerminalLink(attachment.Session, link.Link);
                _ui.OpenLink(link.Link);
                break;

            case WebMessage.PathActivated path when _attached.TryGetValue(path.Id, out var attachment):
                _ = Shell.OnTerminalPath(attachment.Session, path.Path);
                break;

            // Die Seite meldet die Kennung eines Befehls; einen unbekannten führt die Shell nicht aus.
            // „Nur das Terminal“ gilt dem Hauptfenster; aus einem abgelösten Fenster heraus schaltete F11 dort etwas
            // um, das der Benutzer gerade nicht sieht.
            case WebMessage.Shortcut { Key: "view.terminalOnly" } when _only is not null:
                break;

            // Der Benutzer hat das Terminal unterdessen verlassen: Er meint nicht mehr den Wechsel von dort aus, und was den
            // Fokus am Ende dem Terminal gibt, holte ihn aus einem Feld.
            case WebMessage.Shortcut { Key: "view.nextPane" or "view.previousPane" or "view.terminalOnly" } when !_ui.HoldsFocus:
                break;

            case WebMessage.Shortcut shortcut when Shortcuts?.Invoke(shortcut.Key) == true:
                break;

            case WebMessage.Shortcut shortcut:
                Shell.RunCommand(shortcut.Key);
                break;

            // Ein Klick in einen Bereich. Auf der Startseite ist kein Terminal zu sehen: Dann kommt die Meldung nicht von einem Klick,
            // und das Feld, in das der Benutzer tippt, bleibt vorn. Ein eigenes Fenster zeigt seines immer.
            case WebMessage.Focused focused when _attached.TryGetValue(focused.Id, out var attachment) && (_only is not null || Shell.ActiveSession is not null):
                Shell.ActiveSession = attachment.Session;
                break;

            // Das × in der Kopfzeile eines geteilten Terminals. Die Sitzung bleibt offen – schließen kann die Seite nichts.
            case WebMessage.PaneClosed closed when _attached.TryGetValue(closed.Id, out var attachment):
                Shell.Unsplit(attachment.Session);
                break;

            // Eine Trennlinie wurde gezogen. Die Shell nimmt es nur für die Teilung, die zu sehen ist.
            case WebMessage.Shares shares when _attached.TryGetValue(shares.Id, out var attachment):
                Shell.SetShares(attachment.Session, shares.Path, shares.Values);
                break;

            // Ein Kopf wurde an die Kante eines anderen gezogen; unbekannte Kennungen gelten nicht.
            case WebMessage.Moved moved when _attached.TryGetValue(moved.Id, out var item) && _attached.TryGetValue(moved.Target, out var target):
                Shell.MovePane(item.Session, target.Session, moved.Side);
                break;

            // Nur wenn es eingestellt ist – die Seite fragt sonst nicht, und eine Bitte von ihr allein genügt nicht.
            case WebMessage.PasteRequested paste when Shell.MouseCopyPaste && _attached.ContainsKey(paste.Id):
                _ = PasteAsync(paste.Id, _ui.ReadClipboardAsync);
                break;

            // Ob es den Klick wirklich gab, prüft die Oberfläche: Von sich aus liest die Seite auch hier nichts.
            case WebMessage.SelectionRequested selection when _attached.ContainsKey(selection.Id):
                _ = PasteAsync(selection.Id, _ui.ReadSelectionAsync);
                break;

            case WebMessage.PasteNeedsConsent ask when _attached.ContainsKey(ask.Id):
                _ = ConfirmPasteAsync(ask.Id, ask.Content, ask.Bracketed);
                break;

            // Nur von einer Seite, die steht: Nach einem Aufruf, der scheiterte, lebt die alte noch, und was sie bekam, ist schon
            // zurückgenommen.
            case WebMessage.Acknowledged acknowledged when _ready:
                _pump.Acknowledge(acknowledged.Id, acknowledged.Count);
                break;

            // Wer bei jeder Ausgabe scheitert, füllt damit nicht die Platte.
            case WebMessage.Failed failed when _loggedFailures < MaxLoggedFailures:
                _loggedFailures++;
                _ui.LogError(new InvalidOperationException("The terminal page could not process a message: " + failed.Kind));
                break;

            // Nur als Antwort auf „Ausgabe speichern“: Von sich aus öffnet die Seite keinen Speichern-Dialog.
            case WebMessage.Text text when _dumpAsked && _attached.TryGetValue(text.Id, out var attachment):
                _dumpAsked = false;
                _ = SaveTextAsync(attachment.Session, text.Data);
                break;

            // Nur als Antwort auf einen der beiden Kopier-Befehle: Von sich aus füllt die Seite so die Zwischenablage nicht.
            case WebMessage.Copied copied when _copyAsked && _attached.ContainsKey(copied.Id):
                _copyAsked = false;
                Copy(copied);
                break;

            // Ebenso die Ausgabe des letzten Befehls: nur, wenn die App darum gebeten hat.
            case WebMessage.CommandOutput output when _outputAsked && _attached.ContainsKey(output.Id):
                _outputAsked = false;
                CopyOutput(output);
                break;

            case WebMessage.NoCommandMarks none when _attached.ContainsKey(none.Id):
                _outputAsked = false;
                Shell.Log(L.Get("CommandMarksMissing"), LogSeverity.Warning);
                break;

            case WebMessage.Found found when found.Id == Shell.ActiveSession?.Id:
                Shell.Search.ReportFound(found.Index, found.Count);
                break;

            case WebMessage.Hits hits:
                Shell.Search.ReportHits(
                    hits.Query,
                    [
                        .. hits.Items
                            .Where(item => _attached.ContainsKey(item.Id))
                            .Select(item => new SearchHit(item.Id, _attached[item.Id].Session.Title, item.Row, item.Text)),
                    ],
                    hits.More);
                break;
        }
    }

    // Gleicht mit der ganzen Liste ab statt mit dem einzelnen Ereignis: so stimmt es auch nach Reset oder Verschieben.
    private void SyncSessions()
    {
        if (_released)
        {
            return;
        }

        // Das Hauptfenster zeigt alle, deren Terminal nicht in einem eigenen Fenster steht; ein eigenes Fenster
        // genau seine eine Sitzung, solange sie dort steht.
        var current = Shell.Sessions
            .Where(session => _only is null ? !session.IsDetached : ReferenceEquals(session, _only) && session.IsDetached)
            .ToDictionary(session => session.Id, StringComparer.Ordinal);

        foreach (var id in _attached.Keys.Where(id => !current.ContainsKey(id)).ToList())
        {
            _attached.Remove(id, out var attachment);
            var session = attachment!.Session;
            session.PropertyChanged -= OnSessionChanged;
            if (Shell.Sessions.Contains(session))
            {
                Leave(attachment);
                continue;
            }

            // Die Sitzung ist zu: Niemand hört mehr zu.
            Shell.TerminalFeeds.Remove(id);
            attachment.Feed.Dispose();
            _pump.Remove(id);
            Post(TerminalMessages.Close(id));
        }

        var joined = false;
        foreach (var session in current.Values.Where(session => !_attached.ContainsKey(session.Id)))
        {
            joined = true;
            var attachment = new Attachment(session, Shell.TerminalFeeds.Of(session));
            _attached.Add(session.Id, attachment);
            session.PropertyChanged += OnSessionChanged;
            Post(TerminalMessages.Open(session.Id, MarkOf(session), Shell.ThemeOverride(session.Profile)));
            PostLabel(session);
            PostNames(session);
            if (_leaving.Remove(session.Id))
            {
                // Zurück, bevor die Seite geantwortet hat: Ihr Terminal steht noch da, mit allem, was sie bekam. Es fehlt nur,
                // was seither aufgehoben wurde. Ihre Antwort braucht niemand mehr, und die Frist auch nicht.
                Connect(attachment, []);
            }
            else
            {
                _ = ConnectAsync(attachment);
            }
        }

        // Was die Seite zeigen soll, stand womöglich schon fest, bevor sie das Terminal dazu kannte (ein Tab kehrt
        // aus seinem Fenster zurück: erst gilt die Anordnung, dann zieht das Terminal um).
        if (joined && (_only is not null || Shell.Layout.Panes.Any(session => current.ContainsKey(session.Id))))
        {
            PostLayout();
        }
    }

    // Schließt die Ausgabe der Sitzung an diese Seite an – erst, wenn die Seite steht und das vorige Terminal seinen
    // Inhalt genannt hat (ohne Umzug: sofort). Der Inhalt kommt zuerst, dann was unterdessen ausgegeben wurde.
    private async Task ConnectAsync(Attachment attachment)
    {
        var id = attachment.Session.Id;
        var ready = _pageReady;
        await ready.Task;
        var first = await attachment.Feed.Moved;
        if (_released || !ReferenceEquals(ready, _pageReady) || !_attached.TryGetValue(id, out var now) || !ReferenceEquals(now, attachment))
        {
            // Unterdessen ist die Sitzung zu, schon wieder weitergezogen, oder die Seite stürzte ab.
            return;
        }

        Connect(attachment, first);
    }

    private void Connect(Attachment attachment, byte[] first)
    {
        // Ausgabe kann von einem beliebigen Thread kommen und der Puffer gilt nur während des Aufrufs: Die Pumpe
        // kopiert ihn und bringt ihn auf den UI-Thread.
        var id = attachment.Session.Id;
        attachment.IsConnected = true;
        attachment.Feed.Attach(data => _pump.Add(id, data.Span), first);
        ApplySize(attachment);
    }

    // Dem Server sagt ihre Größe nur die Seite, die die Sitzung hat: Zöge sie zurück, bevor sie hier ankam, gälte sonst diese
    // dort. Wer wartet, wartet auch damit.
    private static void ApplySize(Attachment attachment)
    {
        if (attachment is { IsConnected: true, Size: var (columns, rows) })
        {
            attachment.Session.Terminal.Resize(columns, rows);
            attachment.Session.Terminal.Start();
        }
    }

    // Die Sitzung zieht in ein anderes Fenster: Die Seite schreibt erst zu Ende, was noch wartet, und nennt dann
    // den Inhalt ihres Terminals. Die Ausgabe hebt unterdessen der Hörer auf (TerminalFeed.BeginMove).
    private void Leave(Attachment attachment)
    {
        var (session, feed) = (attachment.Session, attachment.Feed);
        var id = session.Id;
        if (!attachment.IsConnected)
        {
            // Sie kam hier nie an: Ihr Inhalt steht noch auf einer anderen Seite, und nur die darf ihn nennen. Dieses Fenster
            // geht, wenn der Umzug zu Ende ist – es sei denn, sie kommt bis dahin wieder.
            _pump.Remove(id);
            Post(TerminalMessages.Close(id));
            _ui.Enqueue(() =>
            {
                if (!_released && !_attached.ContainsKey(id) && Shell.Sessions.Contains(session))
                {
                    Left?.Invoke(session);
                }
            });
            return;
        }

        feed.BeginMove(pauseWhenHeld: true);
        if (!_ready)
        {
            feed.CompleteMove(_pump.TakeBack(id));
            _pump.Remove(id);
            Left?.Invoke(session);
            return;
        }

        var waiting = _pump.Take(id);

        if (waiting.Length > 0)
        {
            Post(TerminalMessages.Write(id, waiting));
        }

        var number = ++_moves;
        _leaving[id] = (number, feed);
        Post(TerminalMessages.Snapshot(id, number));

        // Antwortet die Seite nicht, zieht die Sitzung ohne ihren Verlauf um – stehen bleibt sie nicht.
        _ui.After(SnapshotWait, () => FinishLeaving(id, number, null));
    }

    // Nennt die Seite ihren Inhalt nicht (`null`: sie hängt oder ist fort), bekommt das nächste Terminal, was sie nie bestätigte.
    private void FinishLeaving(string id, int number, byte[]? content)
    {
        if (!_leaving.TryGetValue(id, out var move) || move.Number != number)
        {
            return;
        }

        _leaving.Remove(id);
        content ??= _pump.TakeBack(id);
        _pump.Remove(id);
        Post(TerminalMessages.Close(id));
        move.Feed.CompleteMove(content);
        if (Shell.Sessions.FirstOrDefault(session => session.Id == id) is { } session)
        {
            Left?.Invoke(session);
        }
    }

    // Name und Zustand stehen in der Kopfzeile des Terminals, wenn die Fläche geteilt ist.
    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is SessionViewModel session
            && e.PropertyName is nameof(SessionViewModel.Title) or nameof(SessionViewModel.State) or nameof(SessionViewModel.PathNames) or nameof(SessionViewModel.CommandNames)
            && _attached.ContainsKey(session.Id))
        {
            // Zum Ergänzen beim Tippen bekommt die Seite Listen – nie eine Frage, und sie stellt auch keine.
            switch (e.PropertyName)
            {
                case nameof(SessionViewModel.PathNames):
                    Post(TerminalMessages.Names(session.Id, session.PathNames));
                    break;
                case nameof(SessionViewModel.CommandNames):
                    Post(TerminalMessages.Commands(session.Id, session.CommandNames));
                    break;
                default:
                    PostLabel(session);
                    break;
            }
        }
    }

    // Ein Terminal, das (neu) auf der Seite steht, bekommt die Listen, die seine Sitzung schon kennt.
    private void PostNames(SessionViewModel session)
    {
        if (session.PathNames.Count > 0)
        {
            Post(TerminalMessages.Names(session.Id, session.PathNames));
        }

        if (session.CommandNames.Count > 0)
        {
            Post(TerminalMessages.Commands(session.Id, session.CommandNames));
        }
    }

    // Die Bereiche eines Fensters von tmux ordnet tmux – sie bekommen kein ×.
    private void PostLabel(SessionViewModel session)
        => Post(TerminalMessages.Label(session.Id, session.Title, session.State, session.IsVirtual ? null : L.Get("PaneClose")));

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.Layout):
                PostLayout();
                break;

            case nameof(ShellViewModel.Themes):
                // Ein Schema wurde geändert oder entfernt: Terminals mit eigenem Schema bekommen es neu.
                foreach (var attachment in _attached.Values)
                {
                    Post(TerminalMessages.Theme(attachment.Session.Id, Shell.ThemeOverride(attachment.Session.Profile)));
                }

                ApplyCardBackground();
                break;

            case nameof(ShellViewModel.ActiveSession):
                ApplyCardBackground();
                break;

            case nameof(ShellViewModel.TerminalBackgroundImage) or nameof(ShellViewModel.TerminalBackgroundDim):
                PostBackdrop();
                break;

            case nameof(ShellViewModel.TerminalTheme) or nameof(ShellViewModel.TerminalFontSize) or nameof(ShellViewModel.TerminalFont) or nameof(ShellViewModel.MouseCopyPaste) or nameof(ShellViewModel.Highlights) or nameof(ShellViewModel.Snippets) or nameof(ShellViewModel.SnippetSuggestions) or nameof(ShellViewModel.OptionSuggestions) or nameof(ShellViewModel.PathSuggestions) or nameof(ShellViewModel.TerminalHosts) or nameof(ShellViewModel.TabCompletes) or nameof(ShellViewModel.TerminalShortcuts) or nameof(ShellViewModel.TerminalLook):
                PostOptions();
                break;
        }
    }

    private void OnUiRequested(UiRequest request)
    {
        switch (request)
        {
            case UiRequest.ClearTerminal:
                PostToActive(TerminalMessages.Clear);
                break;

            // Die Seite setzt den Fokus auf die Linie – das wirkt nur, wenn das WebView selbst ihn hat.
            case UiRequest.FocusDivider when Shell.ActiveSession is { } active && _attached.ContainsKey(active.Id):
                _ui.FocusPage();
                Post(TerminalMessages.FocusDivider(active.Id));
                break;

            // Die Seite antwortet mit dem Text; gespeichert wird in SaveTextAsync.
            case UiRequest.SaveTerminal:
                _dumpAsked = true;
                PostToActive(TerminalMessages.Dump);
                break;

            // Auch hier antwortet die Seite: mit der Auswahl, die dann die App in die Zwischenablage legt.
            case UiRequest.CopyFormatted:
                _copyAsked = true;
                PostToActive(TerminalMessages.CopyRich);
                break;

            case UiRequest.CopyOneLine:
                _copyAsked = true;
                PostToActive(TerminalMessages.CopyLine);
                break;

            // Shell-Integration: Die Marken der Befehle kennt nur die Seite.
            case UiRequest.PreviousCommand:
                PostToActive(id => TerminalMessages.JumpToCommand(id, previous: true));
                break;

            case UiRequest.NextCommand:
                PostToActive(id => TerminalMessages.JumpToCommand(id, previous: false));
                break;

            case UiRequest.CopyLastOutput:
                _outputAsked = true;
                PostToActive(TerminalMessages.CopyOutput);
                break;

            // Nur die Seite, die das Terminal des aktiven Tabs zeigt.
            case UiRequest.FocusTerminal when Shell.ActiveSession is { } active && _attached.ContainsKey(active.Id):
                _ui.FocusPage();
                break;

            case UiRequest.FocusTerminal when _only is null && Shell.ActiveSession is null:
                _ui.FocusPage();
                break;

            case UiRequest.ToggleLog when Shell.ActiveSession is { } session && _attached.ContainsKey(session.Id):
                _ = ToggleLogAsync(session);
                break;
        }
    }

    // Eine Fundstelle aus der Liste: erst ihre Sitzung nach vorn holen, dann dorthin rollen.
    private void OnRevealRequested(SearchHit hit, string query, bool matchCase)
    {
        if (_attached.TryGetValue(hit.SessionId, out var attachment))
        {
            Shell.ActiveSession = attachment.Session;
            Post(TerminalMessages.Reveal(hit.SessionId, hit.Row, query, matchCase));
            _ui.FocusPage();
        }
    }

    private void PostLayout()
    {
        if (_only is not null)
        {
            // Ein eigenes Fenster zeigt immer seine eine Sitzung; den Fokus holt es sich nicht von selbst.
            if (_attached.ContainsKey(_only.Id))
            {
                Post(TerminalMessages.Layout(new SplitLeaf<string>(_only.Id), _only.Id, null, @fixed: false));
            }

            return;
        }

        // Nur die Bereiche, die die Seite kennt: Was noch nicht angeschlossen ist, fällt aus dem Baum (der Rest
        // rückt zusammen), und kommt nach dem Anschließen mit der nächsten Anordnung.
        var layout = Shell.Layout;
        var tree = layout.Tree;
        foreach (var session in layout.Panes.Where(session => !_attached.ContainsKey(session.Id)))
        {
            tree = tree is null ? null : SplitTree.Remove(tree, session);
        }

        var shown = tree is null ? [] : SplitTree.Leaves(tree);
        var zoomed = layout.Zoomed is { } zoom && shown.Contains(zoom) ? zoom.Id : null;
        Post(TerminalMessages.Layout(
            tree is null ? null : SplitTree.Map(tree, session => session.Id),
            layout.Active?.Id,
            zoomed,
            layout.Fixed));
        if (_ready && shown.Count > 0)
        {
            // Nur angeboten: Was sich hier änderte, kann ein Server ausgelöst haben (ein Fenster von tmux, ein exit).
            _ui.OfferFocus();
        }
    }

    // Das Bild hinter den Terminals: Die Datei liest die App (die Seite hat keinen Zugriff auf die Platte), die Prüfung
    // und die Form für die Seite macht Core. Lässt sich die Datei nicht lesen oder ist sie kein Bild, gibt es keines.
    private void PostBackdrop()
    {
        if (!_ready)
        {
            return;
        }

        string? image = null;
        if (Shell.TerminalBackgroundImage is { Length: > 0 } path)
        {
            // Der Pfad steht in den Einstellungen und wird bei jedem Start gelesen: nur eine gewöhnliche Datei, nie über die Grenze.
            try
            {
                image = ChosenFile.Read(path, TerminalBackdrop.MaxBytes, out var error) is { } bytes ? TerminalBackdrop.DataUrl(bytes) : null;

                // Fehlt die Datei, ist sie zu groß oder keine gewöhnliche, gibt es still kein Bild; was sich nicht lesen ließ, steht im Protokoll.
                if (image is null && error is not (null or ChosenFile.TooLarge or ChosenFile.Unknown or ChosenFile.NotPlain))
                {
                    _ui.LogError(new IOException($"terminal background image: {error}"));
                }
            }
            catch (ArgumentException exception)
            {
                _ui.LogError(exception);
            }
        }

        Post(TerminalMessages.Backdrop(image, Shell.TerminalBackgroundDim));
    }

    // Die Kennfarbe des Servers (seine eigene oder die seiner Gruppe) für den Streifen am Rand des Terminals.
    private static string? MarkOf(SessionViewModel session) => ProfileColors.Find(session.Profile.ShownColor).Hex;

    // Rechtsklick oder mittlere Taste im Terminal: Text der Zwischenablage an die Seite, die ihn über xterm einfügt.
    private async Task PasteAsync(string id, Func<Task<string?>> read)
    {
        try
        {
            if (await read() is { } text)
            {
                Post(TerminalMessages.Paste(id, text));
            }
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            // Die Zwischenablage gehört gerade einem anderen Programm; dann wird eben nichts eingefügt.
        }
    }

    // Mehrere Zeilen in eine Shell, die jede sofort ausführt: erst fragen. Der Text geht danach mit dem Vermerk
    // zurück an die Seite, die ihn wie jedes Einfügen behandelt.
    // Mit eingeklammertem Einfügen fragt die App nur, weil der Benutzer es eingestellt hat (PasteAlwaysAsk) – dort führt
    // erst Enter aus, und das sagt die Rückfrage dann auch.
    private async Task ConfirmPasteAsync(string id, string text, bool bracketed)
    {
        var (lines, preview) = TerminalMessages.PastePreview(text);
        var why = bracketed ? L.Get("PasteLinesTextBracketed") : L.Get("PasteLinesText");
        if (await _ui.ConfirmPasteAsync(L.Get("PasteLinesTitle", lines), $"{why}\n\n{preview}", L.Get("PasteLinesConfirm"))
            && _attached.ContainsKey(id))
        {
            Post(TerminalMessages.Paste(id, text, confirmed: true));
        }
    }

    // Die App hat die Seite um den Text eines Terminals gebeten und wartet auf die Antwort.
    private bool _dumpAsked;
    private bool _copyAsked;
    private bool _outputAsked;

    // Die Ausgabe des letzten Befehls als schlichter Text in die Zwischenablage, mit den Zeilenenden des Systems.
    private void CopyOutput(WebMessage.CommandOutput output)
    {
        if (output.Content.Length == 0)
        {
            Shell.Log(L.Get(output.Finished ? "CommandOutputEmpty" : "NoFinishedCommand"), LogSeverity.Warning);
            return;
        }

        _ = WriteClipboardAsync(
            output.Content.ReplaceLineEndings(_system == SystemKind.Windows ? "\r\n" : "\n"),
            null,
            null,
            L.Get("CopiedOutput", output.Content.Length));
    }

    // Was in der Zwischenablage steht, wird erst gesagt, wenn es dort steht.
    private async Task WriteClipboardAsync(string text, byte[]? html, string? rtf, string done)
    {
        var written = false;
        try
        {
            written = await _ui.WriteClipboardAsync(text, html, rtf);
        }
        catch (Exception exception)
        {
            // Bewusst jede: Auf diese Aufgabe wartet niemand, der sie sonst sähe.
            _ui.LogError(exception);
        }

        if (written)
        {
            Shell.Log(done);
        }
        else
        {
            // Die Zwischenablage gehört gerade einem anderen Programm.
            Shell.Log(L.Get("CopyFailed", "clipboard in use"), LogSeverity.Warning);
        }
    }

    // Legt die Auswahl in die Zwischenablage: als Text, und mit Formatierung zusätzlich als HTML und RTF – beides
    // baut Core aus den geprüften Stücken (RichCopy), nie die Seite.
    private void Copy(WebMessage.Copied copied)
    {
        if (copied.Content.Length == 0)
        {
            Shell.Log(L.Get("CopyNothingSelected"), LogSeverity.Warning);
            return;
        }

        byte[]? html = null;
        string? rtf = null;
        if (copied is { OneLine: false, Runs: { } runs })
        {
            var theme = Shell.TerminalTheme;
            var (fore, back) = (copied.Foreground ?? theme.Foreground, copied.Background ?? theme.Background);
            html = RichCopy.ClipboardHtml(RichCopy.Html(runs, Shell.TerminalFont, Shell.TerminalFontSize, fore, back), _system);
            rtf = RichCopy.Rtf(runs, Shell.TerminalFont, Shell.TerminalFontSize, fore, back);
        }

        _ = WriteClipboardAsync(
            copied.Content,
            html,
            rtf,
            copied.OneLine ? L.Get("CopiedOneLine", copied.Content.Length) : L.Get("CopiedFormatted", copied.Content.Length));
    }

    private void PostOptions()
    {
        Post(TerminalMessages.Options(Shell.TerminalTheme, Shell.TerminalFontSize, Shell.TerminalShortcuts, Shell.TerminalFont, Shell.MouseCopyPaste, Shell.HighlightRules, Shell.TerminalSuggestions, L.Get("TerminalLinkHint"), Shell.TerminalLook, Shell.PasteClean, Shell.PasteTabs, Shell.TerminalImages, Shell.OptionSuggestions, Shell.PathSuggestions, Shell.TerminalHosts, Shell.TabCompletes, Shell.PasteAlwaysAsk, Shell.PackCompletions, Shell.TerminalScrollback));
        ApplyCardBackground();
    }

    // Die Karte um das Terminal hat die Farbe des Schemas, das gerade zu sehen ist – das des aktiven Tabs.
    private void ApplyCardBackground()
    {
        if (_only is not null)
        {
            // Die Karte des Hauptfensters gehört dem Hauptfenster; hier zählt das Schema dieser einen Sitzung.
            _ui.ShowBackground(Shell.ThemeFor(_only.Profile).Background, around: false);
            return;
        }

        _ui.ShowBackground(Shell.ShownTheme.Background, around: true);
    }

    /// <summary>Setzt den Fokus in das Terminal dieser Seite.</summary>
    public void FocusTerminal() => _ui.FocusPage();

    private void PostToActive(Func<string, string> message)
    {
        if (Shell.ActiveSession is { } session && _attached.ContainsKey(session.Id))
        {
            Post(message(session.Id));
        }
    }

    // Mitschrift der Ausgabe ein- oder ausschalten. Wohin, fragt der Speichern-Dialog – jedes Mal: Mitgeschrieben
    // wird nur auf ausdrücklichen Wunsch, nie von selbst.
    private async Task ToggleLogAsync(SessionViewModel session)
    {
        if (session.IsLogging)
        {
            session.StopLogging();
            return;
        }

        if (await _ui.PickSaveFileAsync(ShellViewModel.TerminalFileName(session, DateTimeOffset.Now), L.Get("TextFiles"), [".log", ".txt"]) is { } path)
        {
            session.StartLogging(path);
        }
    }

    // Der Verlauf eines Terminals als Textdatei. Wohin, fragt der Speichern-Dialog des Systems.
    private async Task SaveTextAsync(SessionViewModel session, string text)
    {
        if (await _ui.PickSaveFileAsync(ShellViewModel.TerminalFileName(session, DateTimeOffset.Now), L.Get("TextFiles"), [".txt", ".log"]) is { } path)
        {
            Shell.SaveTerminalText(session, path, text);
        }
    }

    // Nur an eine Seite, die steht. Ist sie abgebaut (das Fenster schloss, Release kam noch nicht), ist sie fort, und es
    // gibt niemanden mehr, dem etwas zu sagen wäre – das darf den, der gerade etwas ändert (etwa das Beenden einer
    // Sitzung), nicht abbrechen. Lädt sie neu, meldet sie sich wieder.
    private void Post(string json)
    {
        if (!_ready)
        {
            return;
        }

        _page.Post(json);
        if (!_page.IsOpen)
        {
            _ready = false;
        }
    }

    private sealed class Attachment(SessionViewModel session, TerminalFeed feed)
    {
        public SessionViewModel Session { get; } = session;

        public TerminalFeed Feed { get; } = feed;

        // Ob die Ausgabe hier ankommt: Dann steht ihr Inhalt auf dieser Seite. Vorher wartet sie noch auf die Seite oder auf
        // den Inhalt einer anderen.
        public bool IsConnected { get; set; }

        // Die Größe, die diese Seite zuletzt gemeldet hat.
        public (int Columns, int Rows)? Size { get; set; }
    }
}
