using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NexusSSH.Core.Exchange;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Dialogs;

/// <summary>
/// Zeigt alle Dialoge der App, einen nach dem anderen: Fragen zwei Sitzungen zugleich nach einem Passwort, kommt der zweite
/// nach dem ersten. Regeln, nie gelockert:
/// <list type="bullet">
/// <item>Nicht gefragt, abgebrochen, das Fenster zu, die App zu Ende: Das ist immer die sichere Antwort, nie „ja“.</item>
/// <item>Solange ein anderes Programm vorn ist, geht keiner auf. Das Fenster macht auf sich aufmerksam, und die Frage wartet,
/// bis der Benutzer kommt (<see cref="IDesktopFront"/>).</item>
/// <item>Vom Augenblick, in dem eine Verbindung fragt, bis sie nichts mehr fragen kann, bekommt das Terminal dieses Fensters
/// keine Taste, auch nicht zwischen zwei Dialogen (<see cref="WindowLock.Hold"/>). Vorher frei wird es nur, wenn der Benutzer es
/// ausdrücklich verlangt (<see cref="LetGo"/>).</item>
/// </list>
/// Alles auf dem Thread der Oberfläche.
/// </summary>
internal sealed partial class DialogService : IUserPrompts
{
    // So oft wird nachgesehen, ob die App wieder vorn ist, solange eine Frage wartet. Was der Fenstermanager dazu meldet, kommt
    // nicht unter jedem (unter sway gilt das Fenster nie als aktiv, sobald das Terminal den Fokus hat).
    private static readonly TimeSpan LookEvery = TimeSpan.FromMilliseconds(150);

    // Was der Fenstermanager um einen Dialog herum noch braucht.
    private const double Frame = 60;

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly IDesktopFront _front;
    private readonly TimeProvider _time;
    private readonly PromptLimit _limit;
    private readonly List<Window> _windows = [];
    private readonly List<AppDialog> _open = [];
    private readonly List<Holding> _holds = [];
    private readonly CancellationTokenSource _ended = new();
    private readonly DispatcherTimer _looking;
    private TaskCompletionSource _look = new();
    private bool _touched;

    public DialogService(IDesktopFront front, TimeProvider? time = null)
    {
        (_front, _time) = (front, time ?? TimeProvider.System);
        _limit = new PromptLimit(_time);
        _looking = new DispatcherTimer { Interval = LookEvery };
        _looking.Tick += (_, _) => Look();
    }

    /// <summary>Warum sich gerade nichts speichern lässt; <c>null</c>, solange es das tut. Setzt die App, auch während ein Dialog offen ist.</summary>
    public string? NotKept
    {
        get;
        set
        {
            field = value;
            foreach (var dialog in _open.OfType<SecretDialog>())
            {
                dialog.ShowNotKept(value);
            }
        }
    }

    /// <summary>Ob ein Fenster gehalten wird, obwohl kein Dialog offen ist, und für wen: Die nächste Frage kann gleich kommen.</summary>
    public event Action<Window, string?>? Waiting;

    /// <summary>Der oberste Dialog; für Tests und den Selbsttest.</summary>
    internal AppDialog? Current => _open.LastOrDefault();

    /// <summary>Im Selbsttest: Kein Dialog nimmt beim Aufgehen den Fokus, wie das Fenster darunter (<c>--no-activate</c>).</summary>
    internal bool Quiet { get; set; }

    /// <summary>
    /// Für den Selbsttest: zeigt diesen Dialog über dem Fenster, auch einen, der sonst nur für eine Verbindung aufgeht und erst, wenn
    /// die App vorn ist. Seine Antwort, <c>null</c>, wenn er ohne zuging.
    /// </summary>
    internal Task<object?> ShowInAsync(Window window, AppDialog dialog) => ShowAsync(() => dialog, window, null, CancellationToken.None);

    /// <summary>Die Uhr der Pausen vor der ersten Taste; die Palette zählt ihre mit derselben.</summary>
    internal TimeProvider Time => _time;

    /// <summary>In diesem Fenster dürfen Dialoge aufgehen. Das zuletzt benutzte zuerst.</summary>
    /// <param name="last">Es ist noch nicht benutzt (ein Fenster, das ohne den Benutzer aufging): ans Ende der Reihe.</param>
    public void Attach(Window window, bool last = false)
    {
        _windows.Insert(last ? _windows.Count : 0, window);
        window.Activated += (_, _) =>
        {
            if (_windows.Remove(window))
            {
                _windows.Insert(0, window);
            }

            Look();
        };
        window.AddHandler(InputElement.PointerPressedEvent, OnTouched, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(InputElement.KeyDownEvent, OnTouched, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.Closed += (_, _) =>
        {
            _windows.Remove(window);

            // Was eine Anmeldung hier sperrte, sperrt sie jetzt dort, wo ihre nächste Frage aufginge und wo ihr Terminal steht: Zwischen
            // zwei Fragen ginge ein Passwort, das der Benutzer schon tippt, sonst in die Shell.
            foreach (var hold in _holds.Where(hold => hold.Holds(window)).ToList())
            {
                hold.Leave(window);
                Take(hold, hold.Window ?? Owner(hold.Session));
            }

            Look();
        };
    }

    /// <summary>
    /// Das Terminal der Sitzung steht jetzt in einem anderen Fenster (gelöst oder zurückgeholt): Die Sperre ihrer Anmeldung zieht mit –
    /// sonst stünde es zwischen zwei Fragen frei, und das alte Fenster bliebe gesperrt.
    /// </summary>
    public void Follow(string session)
    {
        foreach (var hold in _holds.Where(hold => hold.Session == session).ToList())
        {
            // Steht die Frage schon, bleibt sie, wo sie ist; sonst gilt die nächste dem Fenster, in dem das Terminal jetzt steht.
            Take(hold, hold.Asking && hold.Window is { } asking ? asking : TerminalOf(session) ?? Owner(session));
        }
    }

    /// <summary>Die App endet: Was offen ist oder wartet, bekommt die sichere Antwort, und gefragt wird nichts mehr.</summary>
    public void End()
    {
        _ended.Cancel();
        _looking.Stop();
        foreach (var dialog in _open.ToArray())
        {
            dialog.Close();
        }

        Release(_ => true);
    }

    /// <summary>
    /// Der Benutzer will das Fenster wiederhaben, obwohl eine Anmeldung noch läuft. Solange eine Frage offen ist oder wartet, gilt das nicht.
    /// </summary>
    public bool LetGo(Window window) => Release(hold => hold.Holds(window) && !hold.Asking);

    // --- Rückfragen ---

    public async Task<bool> ConfirmHostKeyAsync(ConnectionPrompt.HostKey prompt, CancellationToken cancellation)
        => await AskAsync(prompt, HostKeyWording.Server(prompt), () => new HostKeyDialog(prompt), cancellation) is true;

    public async Task<SecretAnswer?> AskSecretAsync(ConnectionPrompt.Secret prompt, CancellationToken cancellation)
    {
        SecretWording.Check(prompt);
        return await AskAsync(prompt, SecretWording.Account(prompt), () => new SecretDialog(prompt, prompt.CanSave ? NotKept ?? prompt.NotKept : null), cancellation) as SecretAnswer;
    }

    // Geht von selbst auf (eine Datei gibt es schon, ein Transfer fragt): Was der Benutzer gerade tippt, gilt nicht ihr.
    public async Task<bool> ConfirmAsync(string title, string text, string confirm)
        => await ShowAsync(() => Paused(new MessageDialog(title, text, confirm)), null, null, CancellationToken.None) is true;

    // Vom Benutzer selbst ausgelöst (Änderungen verwerfen): nimmt schon die erste Taste an.
    public async Task<bool> ConfirmDirectAsync(string title, string text, string confirm)
        => await ShowAsync(() => new MessageDialog(title, text, confirm), null, null, CancellationToken.None) is true;

    /// <summary>Fragt über diesem Fenster, vor allem, was sonst wartet – und über einem Dialog, der darin offen ist.</summary>
    public async Task<bool> ConfirmNowAsync(Window window, string title, string text, string confirm)
        => await ShowOnceAsync(new MessageDialog(title, text, confirm), _open.LastOrDefault(dialog => IsOver(dialog, window)) ?? window, CancellationToken.None) is true;

    /// <param name="valid">Was sich übernehmen lässt; ohne Angabe jeder Text.</param>
    public async Task<string?> AskTextAsync(Window window, string title, string label, string text, string confirm, Func<string, bool>? valid = null)
        => await ShowAsync(() => new TextDialog(title, label, text, confirm, valid), window, null, CancellationToken.None) as string;

    public async Task<bool> ConfirmInAsync(Window window, string title, string text, string confirm)
        => await ShowAsync(() => new MessageDialog(title, text, confirm), window, null, CancellationToken.None) is true;

    /// <summary>Eine Meldung über diesem Fenster, die der Benutzer schließt.</summary>
    public async Task TellInAsync(Window window, string title, string text)
        => await ShowAsync(() => new MessageDialog(title, text, null), window, null, CancellationToken.None);

    // --- Server ---

    /// <summary>
    /// Profil anlegen oder ändern; <c>true</c>, wenn gespeichert werden soll (<see cref="ProfileEditorViewModel.ToProfile"/>). Ein
    /// Dialog mit Eingaben zieht nicht in ein anderes Fenster um: Geht seines zu, ist er abgebrochen.
    /// </summary>
    /// <param name="probe">Testet, was gerade im Dialog steht; liefert den Satz dazu.</param>
    public async Task<bool> EditProfileAsync(Window window, ProfileEditorViewModel editor, IReadOnlyList<string> groups, Func<ServerProfile, Task<string>> probe)
        => await ShowAsync(() => new ProfileEditorDialog(editor, groups, probe), window, null, CancellationToken.None) is true;

    /// <summary>Welche Server aus <c>~/.ssh/config</c> übernommen werden; <c>false</c> bei Abbruch.</summary>
    public async Task<bool> ChooseSshConfigHostsAsync(Window window, SshConfigImportViewModel import)
        => await ShowAsync(() => new SshConfigImportDialog(import), window, null, CancellationToken.None) is true;

    /// <summary>Welche Teile einer Export-Datei übernommen werden; <c>null</c> bei Abbruch.</summary>
    public async Task<ImportChoice?> ChooseImportAsync(Window window, ImportPlan plan)
        => await ShowAsync(() => new ImportDataDialog(plan), window, null, CancellationToken.None) as ImportChoice;

    /// <summary>Das neue Kürzel eines Befehls: <c>Chosen</c> heißt gewählt, <c>Chord</c> <c>null</c> heißt keines.</summary>
    public async Task<(bool Chosen, KeyChord? Chord)> AskShortcutAsync(Window window, ShortcutRow row, Func<KeyChord?, string?> problem)
        => await ShowAsync(() => new ShortcutDialog(row, problem), window, null, CancellationToken.None) is ShortcutAnswer answer ? (true, answer.Chord) : (false, null);

    /// <summary>Welche Schlagworte dazukommen und welche wegfallen; <c>null</c> bei Abbruch.</summary>
    public async Task<(string Add, string Remove)?> AskTagsAsync(Window window, int count)
        => await ShowAsync(() => new TagsDialog(count), window, null, CancellationToken.None) is ValueTuple<string, string> tags ? tags : null;

    // Eine Verbindung fragt. Ab hier gilt die Sperre, auch solange die Frage noch wartet.
    private async Task<object?> AskAsync(ConnectionPrompt prompt, string target, Func<AppDialog> create, CancellationToken cancellation)
    {
        if (_limit.Refuses(target))
        {
            throw new PromptRefusedException(L.Get("PromptsWithdrawn"));
        }

        var hold = new Holding { Target = target, Asking = true, Session = prompt.SessionId };
        _holds.Add(hold);
        var answered = false;
        try
        {
            Take(hold, Owner(hold.Session));
            var answer = await ShowAsync(() => Paused(create()), null, hold, cancellation);
            answered = true;
            _limit.Answered(target);
            return answer;
        }
        finally
        {
            if (!answered && prompt.Withdrawn.IsCancellationRequested)
            {
                _limit.Withdrawn(target);
            }

            hold.Asking = false;
            _ = LetGoWhenSettledAsync(hold, prompt.Settled);
            foreach (var window in hold.Windows)
            {
                TellWaiting(window);
            }
        }
    }

    // Sperrt für diese Anmeldung das Fenster, über dem ihre Frage aufgeht, und das, in dem das Terminal ihrer Sitzung steht.
    private void Take(Holding hold, Window? owner)
    {
        foreach (var window in hold.Take(owner, TerminalOf(hold.Session)))
        {
            TellWaiting(window);
        }
    }

    private AppDialog Paused(AppDialog dialog)
    {
        dialog.Pause(_time);
        return dialog;
    }

    private async Task LetGoWhenSettledAsync(Holding hold, Task settled)
    {
        // Steht es schon fest, kam die Frage zu spät; sonst kann noch eine kommen.
        await settled;
        Release(other => ReferenceEquals(other, hold));
    }

    private bool Release(Func<Holding, bool> which)
    {
        var holds = _holds.Where(which).ToArray();
        foreach (var hold in holds)
        {
            _holds.Remove(hold);
            var windows = hold.Windows.ToList();
            hold.Dispose();
            foreach (var window in windows)
            {
                TellWaiting(window);
            }
        }

        return holds.Length > 0;
    }

    // Gehalten, und hier fragt niemand: Wer jetzt tippt, soll sehen, warum nichts ankommt – auch im Fenster des Terminals, wenn die Frage
    // über einem anderen steht.
    private void TellWaiting(Window window)
    {
        var mine = _holds.Where(hold => hold.Holds(window)).ToArray();
        Waiting?.Invoke(window, mine.Any(hold => hold.Asking && ReferenceEquals(hold.Window, window)) ? null : mine.FirstOrDefault()?.Target);
    }

    // --- Warteschlange ---

    private async Task<object?> ShowAsync(Func<AppDialog> create, Window? over, Holding? hold, CancellationToken cancellation)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _ended.Token);
        try
        {
            await _oneAtATime.WaitAsync(either.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return null;
        }

        try
        {
            while (!_ended.IsCancellationRequested)
            {
                var owner = over is null ? await OwnerInFrontAsync(hold, either.Token) : over.IsVisible ? over : null;
                if (owner is null)
                {
                    return null;
                }

                // Je Fenster ein neuer: Derselbe ließe sich nicht noch einmal zeigen.
                var dialog = create();
                var answer = await ShowOnceAsync(dialog, owner, either.Token);
                cancellation.ThrowIfCancellationRequested();

                // Ging nicht er zu, sondern das Fenster unter ihm, zieht die Frage in das nächste um.
                if (!dialog.LostOwner || over is not null)
                {
                    return answer;
                }

                // Bis das Fenster wirklich fort ist.
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }

            return null;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    private async Task<object?> ShowOnceAsync(AppDialog dialog, Window owner, CancellationToken cancellation)
    {
        // Die Abmeldung kommt von überall; ein Fenster schließt nur der Thread der Oberfläche.
        using var registration = cancellation.Register(() => Dispatcher.UIThread.Post(dialog.Close));
        if (_ended.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            return null;
        }

        _open.Add(dialog);
        dialog.Leaving += () => _front.Leaving(dialog, owner);
        if ((owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary) is { } screen)
        {
            dialog.FitTo((screen.WorkingArea.Height / screen.Scaling) - Frame);
        }

        try
        {
            dialog.ShowActivated &= !Quiet;
            var shown = dialog.ShowDialog(owner);
            _front.Opened(dialog, owner);
            await shown;
            var answer = dialog.TakeAnswer();
            return cancellation.IsCancellationRequested ? null : answer;
        }
        finally
        {
            _open.Remove(dialog);
            if (dialog.IsVisible)
            {
                dialog.Close();
            }

            _front.Closed(dialog, owner);
        }
    }

    private static bool IsOver(Window dialog, Window window)
    {
        for (var below = dialog.Owner as Window; below is not null; below = below.Owner as Window)
        {
            if (ReferenceEquals(below, window))
            {
                return true;
            }
        }

        return false;
    }

    // --- Vorn ---

    /// <summary>
    /// Das eigene Fenster des Terminals einer Sitzung, wenn sie eines hat: Ihre Rückfragen gehen dort auf, wenn der Benutzer dort ist;
    /// gesperrt ist es, solange ihre Anmeldung läuft. Geht es zu, zieht die Frage in das nächste um.
    /// </summary>
    public Func<string, Window?> SessionWindow { get; set; } = _ => null;

    // Das eigene Fenster des Terminals der Sitzung, solange es offen ist.
    private Window? TerminalOf(string? session)
        => session is not null && SessionWindow(session) is { IsVisible: true } own && _windows.Contains(own) ? own : null;

    // Das Fenster der Sitzung, die fragt, wenn der Benutzer gerade dort ist; sonst das zuletzt benutzte. Minimiert, auf einer anderen
    // Arbeitsfläche oder im Hintergrund ginge die Frage über einem Fenster auf, das niemand sieht – und ein Dialog sperrt alle Fenster der
    // App: Sie sähe aus wie erstarrt.
    private Window? Owner(string? session = null)
        => TerminalOf(session) is { } own && own.WindowState != WindowState.Minimized && _front.HasFocus(own)
            ? own
            : _windows.FirstOrDefault(window => window.IsVisible && window.WindowState != WindowState.Minimized) ?? _windows.FirstOrDefault(window => window.IsVisible);

    // Wartet, bis es ein Fenster gibt und die App vorn ist.
    private async Task<Window?> OwnerInFrontAsync(Holding? hold, CancellationToken cancellation)
    {
        Window? asked = null;
        _touched = false;
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                var owner = Owner(hold?.Session);
                if (hold is not null)
                {
                    Take(hold, owner);
                }

                if (owner is not null && (_touched || _front.IsInFront(owner)))
                {
                    return owner;
                }

                if (!ReferenceEquals(owner, asked))
                {
                    if (asked is not null)
                    {
                        _front.Attention(asked, false);
                    }

                    asked = owner;
                    if (asked is not null)
                    {
                        _front.Attention(asked, true);
                    }
                }

                _looking.Start();
                var look = _look.Task;
                await look.WaitAsync(cancellation);
            }
        }
        finally
        {
            _looking.Stop();
            if (asked is not null)
            {
                _front.Attention(asked, false);
            }
        }
    }

    /// <summary>Es hat sich vielleicht geändert, ob die App vorn ist.</summary>
    internal void Look()
    {
        var look = _look;
        _look = new TaskCompletionSource();
        look.TrySetResult();
    }

    // Wer in das Fenster klickt oder tippt, ist da, gleich was der Fenstermanager dazu sagt.
    private void OnTouched(object? sender, RoutedEventArgs e)
    {
        _touched = true;
        Look();
    }

    // Die Sperre für eine Verbindung, die fragt: von der Frage an, bis sie nichts mehr fragen kann.
    private sealed class Holding : IDisposable
    {
        private readonly Dictionary<Window, IDisposable> _locks = [];
        private bool _let;

        /// <summary>Wo ihre Frage aufgeht oder aufginge.</summary>
        public Window? Window { get; private set; }

        /// <summary>Was sie sperrt: dieses Fenster und das des Terminals ihrer Sitzung.</summary>
        public IReadOnlyCollection<Window> Windows => _locks.Keys;

        public required string Target { get; init; }

        /// <summary>Die Sitzung, die fragt (<see cref="ConnectionPrompt.SessionId"/>).</summary>
        public string? Session { get; init; }

        /// <summary>Ihre Frage steht noch aus.</summary>
        public bool Asking { get; set; }

        public bool Holds(Window window) => _locks.ContainsKey(window);

        /// <summary>
        /// Sperrt <paramref name="owner"/> und <paramref name="terminal"/>, und nichts sonst mehr. Erst das Neue, dann gibt sie das Alte frei:
        /// Dazwischen wäre keines gesperrt. Ohne Fenster bleibt, was gesperrt ist.
        /// </summary>
        /// <returns>Die Fenster, deren Sperre sich damit vielleicht geändert hat.</returns>
        public IReadOnlyList<Window> Take(Window? owner, Window? terminal)
        {
            if (_let || owner is null)
            {
                return [];
            }

            var before = _locks.Keys.ToList();
            List<Window> wanted = terminal is null || ReferenceEquals(terminal, owner) ? [owner] : [owner, terminal];
            foreach (var window in wanted.Where(window => !_locks.ContainsKey(window)))
            {
                _locks[window] = WindowLock.Hold(window);
            }

            foreach (var window in before.Where(window => !wanted.Contains(window)))
            {
                _locks.Remove(window, out var released);
                released!.Dispose();
            }

            Window = owner;
            return [.. before.Union(wanted)];
        }

        /// <summary>Dieses Fenster gibt es nicht mehr.</summary>
        public void Leave(Window window)
        {
            if (_locks.Remove(window, out var released))
            {
                released.Dispose();
            }

            if (ReferenceEquals(window, Window))
            {
                Window = null;
            }
        }

        public void Dispose()
        {
            _let = true;
            foreach (var released in _locks.Values)
            {
                released.Dispose();
            }

            _locks.Clear();
        }
    }
}
