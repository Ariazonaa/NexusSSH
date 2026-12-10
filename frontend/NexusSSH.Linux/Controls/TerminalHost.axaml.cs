using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Die Terminal-Seite (<c>Assets/terminal</c>) in WebKitGTK und was sonst nur die Oberfläche kann: Zwischenablage,
/// Speichern-Dialog, Fokus, und was zu sehen ist, wenn die Seite fehlt, hängt oder abstürzt. Was mit ihren Nachrichten
/// geschieht, welche Sitzungen sie zeigt und wie ein Terminal umzieht, regelt <see cref="TerminalHostCore"/>.
/// </summary>
public sealed partial class TerminalHost : UserControl, ITerminalHostUi
{
    /// <summary>So lange hat die Seite, bis sie sich meldet.</summary>
    internal static readonly TimeSpan LoadWait = TimeSpan.FromSeconds(20);

    // Wer die Zwischenablage anbietet, muss den Text auch liefern; ein Programm, das hängt, hielte sonst das Einfügen auf.
    private static readonly TimeSpan ClipboardWait = TimeSpan.FromSeconds(3);

    private static readonly DataFormat<byte[]> Html = DataFormat.CreateBytesPlatformFormat("text/html");
    private static readonly DataFormat<byte[]> Rtf = DataFormat.CreateBytesPlatformFormat("text/rtf");

    private readonly AppLog _log;
    private readonly ITerminalView? _view;
    private readonly TerminalHostCore _core;
    private readonly DispatcherTimer _loading;
    private bool _lost;
    private bool _reloadWhenGone;
    private bool _hadFocus;
    private bool _hangs;
    private bool _released;
    private readonly bool _own;
    private readonly HashSet<DispatcherTimer> _timers = [];

    /// <summary>Die Sitzung hat diese Seite verlassen (ihr Inhalt ist übergeben) – ein eigenes Fenster schließt dann.</summary>
    internal event Action<SessionViewModel>? Left
    {
        add => _core.Left += value;
        remove => _core.Left -= value;
    }

    /// <param name="only">
    /// Die eine Sitzung, deren Terminal dieser Host in einem eigenen Fenster zeigt; <c>null</c> für das Hauptfenster,
    /// das alle übrigen zeigt.
    /// </param>
    public TerminalHost(ShellViewModel shell, AppLog log, SessionViewModel? only = null)
        : this(shell, log, only, DefaultView)
    {
    }

    /// <param name="createView">Die Seite; <c>null</c>, wenn es auf diesem Rechner keine gibt.</param>
    internal TerminalHost(ShellViewModel shell, AppLog log, SessionViewModel? only, Func<AppLog, ITerminalView?> createView)
    {
        _log = log;
        InitializeComponent();
        ReloadButton.Click += (_, _) => Reload();
        Problem.KeyDown += OnProblemKey;
        _loading = new DispatcherTimer { Interval = LoadWait };
        _loading.Tick += (_, _) => GiveUpLoading();
        _view = createView(log);
        if (_view is { } view)
        {
            view.Message += Receive;
            view.Failed += OnFailed;
            Page.Content = view.Control;
        }

        _own = only is not null;
        _core = new TerminalHostCore(shell, (ITerminalPage?)_view ?? new NoPage(), this, only, SystemKind.Linux);
        if (_view is null)
        {
            ShowProblem(L.Get("TerminalUnavailable"), L.Get("TerminalNeedsWebKit"), reload: false, button: false);
        }
    }

    /// <summary>
    /// Das Fenster dieses Hosts schließt (<see cref="TerminalHostCore.Release"/>). Wirft nie: Es muss zu Ende schließen können,
    /// sonst lebte die App ohne Fenster weiter.
    /// </summary>
    internal void Release()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        _loading.Stop();
        foreach (var timer in _timers)
        {
            timer.Stop();
        }

        _timers.Clear();
        Try(_core.Release);
        Try(() => _view?.Release());
    }

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            _log.Write(exception);
        }
    }

    /// <summary>Ob das Terminal den Fokus hat.</summary>
    internal bool HasTerminalFocus => _view?.Control.IsKeyboardFocusWithin == true;

    /// <summary>Ob es ihn vor einem Dialog hatte und danach zurückbekommt.</summary>
    internal bool ExpectsFocus => _view?.ExpectsFocus == true;

    /// <summary>Wer die Kürzel dieser Seite selbst führt (ein eigenes Fenster); ohne gehen sie an die Shell.</summary>
    internal Func<string, bool>? Shortcuts
    {
        get => _core.Shortcuts;
        set => _core.Shortcuts = value;
    }

    /// <summary>Fragt, bevor etwas eingefügt wird, das Zeilen hat; die App setzt ihre Dialoge ein.</summary>
    internal Func<Window, string, string, string, Task<bool>> Confirm { get; set; } = (_, _, _, _) => Task.FromResult(false);

    /// <summary>
    /// Setzt den Fokus in das Terminal dieser Seite – oder, steht sie nicht da, auf „Neu laden“: Der Benutzer hat es verlangt
    /// (Strg+F6), und von der Karte führt Tab nicht dorthin.
    /// </summary>
    internal void FocusTerminal()
    {
        if (Problem.IsVisible)
        {
            (ReloadButton.IsVisible ? (InputElement)ReloadButton : Problem).Focus();
        }
        else
        {
            _core.FocusTerminal();
        }
    }

    /// <summary>Das Terminal ist jetzt zu sehen: Es bekommt den Fokus, wenn ihn sonst niemand hat.</summary>
    internal void OfferFocus() => Focus(FocusRequest.Offered);

    /// <summary>Was die Seite von der Ausgabe dieser Sitzung noch nicht bestätigt hat, in Bytes.</summary>
    internal long Backlog(string id) => _core.Backlog(id);

    /// <summary>Ob die Seite das Terminal der Sitzung noch hat – auch, solange es auszieht und sie seinen Inhalt noch nicht nannte.</summary>
    internal bool HasSession(string id) => _core.HasSession(id);

    /// <summary>Wertet in der Seite dieses Terminals etwas aus – nur für den Selbsttest.</summary>
    internal Task<string> EvaluateAsync(string script) => _core.EvaluateAsync(script);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_view is { IsOpen: false } && !_released && !Problem.IsVisible)
        {
            _loading.Start();
        }
    }

    // Avalonia sagt es diesem Control vor dem, was darin steckt: Noch gibt es das Fenster der Seite.
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Release();
        base.OnDetachedFromVisualTree(e);
    }

    private static ITerminalView? DefaultView(AppLog log) => WebKitInstall.IsComplete ? new WebKitPage(log.Write) : null;

    // Das WebView-Control ruft in einer Methode, auf die niemand wartet: Was hier wirft, beendete den Prozess samt allen
    // Sitzungen, bevor es im Protokoll steht. Bewusst jede Ausnahme, wie die des Threads der Oberfläche.
    private void Receive(string json) => Try(() => ReceiveCore(json));

    private void ReceiveCore(string json)
    {
        // Sie lebt: Was über sie dastand, stimmt nicht mehr.
        _loading.Stop();
        if (Problem.IsVisible && !_lost)
        {
            HideProblem();
        }

        _core.Receive(json);
    }

    private void OnFailed(PageFailure failure)
    {
        _loading.Stop();
        _hangs = failure == PageFailure.Hangs;
        if (_hangs)
        {
            // Vielleicht fängt sie sich noch; dann meldet sie sich, und der Hinweis verschwindet. Auf dem Knopf liegt der Fokus
            // nicht: Der Benutzer tippt vielleicht gerade, und die Eingabetaste beendete die Seite.
            ShowProblem(L.Get("TerminalPageHangs"), L.Get("TerminalPageHangsText"), reload: true, button: false);
            return;
        }

        _lost = true;
        _core.PageLost();
        if (failure == PageFailure.Gone)
        {
            ShowProblem(L.Get("TerminalPageGone"), L.Get("TerminalPageGoneText"), reload: false, button: false);
            return;
        }

        if (_reloadWhenGone)
        {
            Reload();
            return;
        }

        ShowProblem(L.Get("TerminalPageCrashed"), L.Get("TerminalPageCrashedText"), reload: true, button: true);
    }

    // Wer blind weitertippt, ergänzt auch: Tab bleibt auf der Karte, sonst läge der Fokus gleich auf dem Knopf, der die Seite
    // beendet, oder auf einem anderen des Fensters. Hinaus führt Strg+F6, wie aus dem Terminal.
    private void OnProblemKey(object? sender, KeyEventArgs e)
    {
        if (_hangs && Problem.IsFocused && e.Key == Key.Tab && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            e.Handled = true;
        }
    }

    private void GiveUpLoading()
    {
        _loading.Stop();
        ShowProblem(L.Get("TerminalUnavailable"), L.Get("TerminalNotLoaded"), reload: true, button: true);
    }

    private void Reload()
    {
        if (_view is not { } view)
        {
            return;
        }

        // Solange der alte Prozess noch lebt (er hängt), endet erst er; dann geht es hier weiter.
        if (!_lost && view.IsOpen)
        {
            _reloadWhenGone = true;
            view.Stop();
            return;
        }

        _core.PageLost();
        (_lost, _reloadWhenGone) = (false, false);
        HideProblem();
        _loading.Start();
        view.Reload();
    }

    private void ShowProblem(string title, string text, bool reload, bool button)
    {
        var focused = HasTerminalFocus;
        _hadFocus |= focused;
        (ProblemTitle.Text, ProblemText.Text, ReloadButton.IsVisible) = (title, text, reload);
        AutomationProperties.SetName(Problem, title);
        Problem.IsVisible = true;
        if (focused || Problem.IsFocused)
        {
            // Ohne Knopf liegt er auf der Karte: Nirgends darf er nicht liegen, und dort liest eine Sprachausgabe, was geschah.
            (reload && button ? (InputElement)ReloadButton : Problem).Focus();
        }

        Page.IsVisible = false;
    }

    private void HideProblem()
    {
        // Wer unterdessen woanders ist, bleibt dort.
        var giveBack = _hadFocus
            && (Problem.IsKeyboardFocusWithin || PageFocus.IsNobody(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement()));
        _hadFocus = false;
        Problem.IsVisible = false;
        Page.IsVisible = true;
        if (giveBack)
        {
            Focus(FocusRequest.Asked);
        }
    }

    // --- ITerminalHostUi ---

    void ITerminalHostUi.Enqueue(Action action) => Dispatcher.UIThread.Post(action);

    // Was nach dem Schließen des Fensters noch fällig würde (die Frist eines Umzugs), gilt niemandem mehr – und hielte das Fenster so lange fest.
    void ITerminalHostUi.After(TimeSpan delay, Action action)
    {
        if (_released)
        {
            return;
        }

        var timer = new DispatcherTimer { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _timers.Remove(timer);
            action();
        };
        _timers.Add(timer);
        timer.Start();
    }

    // Im eigenen Fenster, und nur, wenn kein anderes Fenster der App vorn ist: Der Fokus ist in Avalonia einer für alle, und
    // ein Dialog bekäme seine Tasten nicht mehr. Dem Fenstermanager nimmt das nichts weg.
    void ITerminalHostUi.FocusPage() => Focus(FocusRequest.Asked);

    void ITerminalHostUi.OfferFocus() => Focus(FocusRequest.Offered);

    bool ITerminalHostUi.HoldsFocus => HasTerminalFocus;

    private void Focus(FocusRequest request)
    {
        if (IsEffectivelyVisible && Page.IsVisible && _view is { CanTakeFocus: true } view)
        {
            view.Focus(request);
        }
    }

    void ITerminalHostUi.ShowBackground(string color, bool around)
    {
        var brush = new SolidColorBrush(ParseColor(color));
        Background = brush;

        // Das eigene Fenster eines Terminals hat um es herum die Farbe seines Schemas; das Hauptfenster die des aktiven Tabs.
        if (around || _own)
        {
            BackgroundChanged?.Invoke(brush);
        }
    }

    /// <summary>Die Flächen um das Terminal im Hauptfenster bekommen diese Farbe.</summary>
    internal event Action<IBrush>? BackgroundChanged;

    Task<string?> ITerminalHostUi.ReadClipboardAsync() => Read(() => TopLevel.GetTopLevel(this)?.Clipboard?.TryGetTextAsync());

    Task<string?> ITerminalHostUi.ReadSelectionAsync() => Read(() => _view?.ReadSelectionAsync());

    private static async Task<string?> Read(Func<Task<string?>?> read)
    {
        try
        {
            return read() is { } reading ? await reading.WaitAsync(ClipboardWait) : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Wer sie besitzt, antwortet nicht oder falsch; oder das Fenster schloss. Dann wird nichts eingefügt.
            return null;
        }
    }

    async Task<bool> ITerminalHostUi.WriteClipboardAsync(string text, byte[]? html, string? rtf)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return false;
        }

        var item = new DataTransferItem();
        item.SetText(text);
        if (html is not null)
        {
            item.Set(Html, html);
        }

        if (rtf is not null)
        {
            item.Set(Rtf, Encoding.ASCII.GetBytes(rtf));
        }

        var data = new DataTransfer();
        data.Add(item);
        try
        {
            await clipboard.SetDataAsync(data).WaitAsync(ClipboardWait);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    Task<bool> ITerminalHostUi.ConfirmPasteAsync(string title, string text, string confirm)
        => TopLevel.GetTopLevel(this) is Window window ? Confirm(window, title, text, confirm) : Task.FromResult(false);

    // Wie jede Wahl im Dialog des Systems: nur ein Pfad dieses Rechners, absolut und ohne Steuerzeichen.
    Task<string?> ITerminalHostUi.PickSaveFileAsync(string name, string kind, IReadOnlyList<string> extensions)
        => FilePicks.SaveAsync(TopLevel.GetTopLevel(this), null, name, kind, extensions);

    void ITerminalHostUi.OpenLink(Uri link) => OpenUri.Open(link, _log.Write);

    void ITerminalHostUi.LogError(Exception exception) => _log.Write(exception);

    private static Color ParseColor(string hex)
        => hex.Length == 7 && hex[0] == '#' && uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)
            ? Color.FromUInt32(0xFF000000 | rgb)
            : Colors.Black;

    // Ohne WebKitGTK gibt es keine Seite, und ohne sie beginnt keine Verbindung: Sie wartet auf die Größe des Terminals.
    private sealed class NoPage : ITerminalPage
    {
        public bool IsOpen => false;

        public void Post(string json)
        {
        }

        public Task<string?> RunAsync(string script) => Task.FromResult<string?>(null);
    }
}
