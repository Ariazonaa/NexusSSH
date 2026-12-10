using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using NexusSSH.Core.Terminals;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Die Terminal-Seite in WebKitGTK, als Fenster von GTK im Fenster der App (<see cref="NativeWebView"/>). Nachrichten an die
/// Seite gehen als ein Aufruf von <c>nexusReceive</c> mit einem Text, den die Seite selbst als JSON liest: Was ein Server
/// ausgab, steht darin nie als Programm. Wann sie Tasten bekommt, regelt <see cref="PageFocus"/>.
/// </summary>
internal sealed class WebKitPage : ITerminalView
{
    private readonly Action<Exception> _log;
    private readonly NativeWebView _web;
    private readonly PageOutbox _outbox;
    private readonly PageFocus _focus;
    private GtkBridge? _bridge;
    private X11Focus? _mover;
    private int _adapter;
    private int _load;
    private int? _lostLoad;
    private bool _released;

    // Ihr Fenster ist fort. Laden hülfe nicht, sie käme ohne wieder; was sie noch meldet, gilt nicht mehr.
    private bool _vanished;

    public WebKitPage(Action<Exception> log)
    {
        _log = log;
        _web = new NativeWebView { AdapterPreference = [WebViewAdapterType.WebKitGtk], Background = Brushes.Transparent };
        _web.EnvironmentRequested += (_, e) =>
        {
            e.EnableDevTools = false;
            if (e is GtkWebViewEnvironmentRequestedEventArgs gtk)
            {
                // Ein Kontext nur für diese Seite, der nichts auf die Platte schreibt.
                gtk.EphemeralDataManager = true;
                gtk.DisableCache = true;
            }
        };
        _outbox = new PageOutbox(script => _web.InvokeScript(script), OnSendFailed);
        _focus = new PageFocus(_web, CreateMover, log);
        _focus.TitleChanged += title => _bridge?.SetTitle(title);
        _web.AdapterCreated += (_, _) => _ = AttachAsync(++_adapter);
        _web.AdapterDestroyed += (_, _) =>
        {
            _adapter++;
            Detach();
        };
        _web.WebMessageReceived += (_, e) => Receive(e.Body);
    }

    public Control Control => _web;

    public event Action<string>? Message;

    public event Action<PageFailure>? Failed;

    public bool IsOpen { get; private set; }

    public bool CanTakeFocus => _focus.CanTakeFocus;

    public bool ExpectsFocus => _focus.ExpectsFocus;

    /// <summary>Für einen Prüflauf: jeder Wechsel des Fokus und ob eine Taste durchkam – nie, welche.</summary>
    public static Action<string>? Trace { get; set; }

    public void Focus(FocusRequest request) => _focus.Focus(request);

    public void Reload()
    {
        Forget();
        Load();
    }

    public void Stop() => _bridge?.Terminate();

    public void Post(string json)
    {
        if (_released || !IsOpen)
        {
            IsOpen = false;
            return;
        }

        _outbox.Post(json);
    }

    public Task<string?> ReadSelectionAsync() => _bridge?.ReadSelectionAsync() ?? Task.FromResult<string?>(null);

    public async Task<string?> RunAsync(string script) => await _web.InvokeScript(script);

    public void Release()
    {
        if (!_released)
        {
            _released = true;
            Forget();
            _focus.Release();
            Detach();
        }
    }

    private void Load() => _bridge?.Load(++_load);

    // Ihr Prozess ist fort, oder sie nimmt nichts mehr an. Protokolliert wird nur die Art: In der Meldung kann stehen, was ein
    // Server ausgab. Gesagt wird es danach – wer gerade etwas schickt, ist noch mittendrin.
    private void OnSendFailed(Exception exception)
    {
        IsOpen = false;
        var name = exception.GetType().Name;
        Trace?.Invoke("send failed " + name);
        _log(new IOException("The terminal page takes no messages any more: " + name));
        var (bridge, load) = (_bridge, _load);
        Dispatcher.UIThread.Post(() => Fail(bridge, PageFailure.Crashed, load));
    }

    private void Forget()
    {
        IsOpen = false;
        _outbox.Forget();
    }

    private void Receive(string? body)
    {
        if (!_released && !_vanished && body is not null)
        {
            IsOpen = true;
            Message?.Invoke(body);
        }
    }

    private async Task AttachAsync(int adapter)
    {
        try
        {
            // Das Programm startet auch andere (Browser, Editor). Avalonia hat ihnen beim Start von GTK die Anzeige genommen.
            Wayland.Restore();
            if (_web.TryGetPlatformHandle() is not IGtkWebViewPlatformHandle { WebKitWebView: not 0 and var view })
            {
                return;
            }

            LastMessages.Expect();
            _ = InputMethodGuard.StartAsync();
            _ = TerminalFiles.Shared;
            var bridge = await GtkBridge.AttachAsync(view);
            if (_released || adapter != _adapter)
            {
                bridge.Dispose();
                return;
            }

            _bridge = bridge;
            bridge.Failed += (failure, load) => Dispatcher.UIThread.Post(() => Fail(bridge, failure, load));
            bridge.Vanished += () => Dispatcher.UIThread.Post(() => Vanish(bridge));
            bridge.Clicked += () =>
            {
                _focus.NoteClick();
                _mover?.Click();
            };
            if (Trace is { } trace)
            {
                bridge.KeySeen += passed => trace(passed ? "key passed" : "key dropped");
                bridge.GateMoved += open => trace(open ? "gate open" : "gate shut");
            }

            if (_focus.Title is { } title)
            {
                bridge.SetTitle(title);
            }

            _focus.SetGate(bridge);
            Load();
        }
        catch (Exception exception)
        {
            _log(exception);
        }
    }

    private void Detach()
    {
        if (_bridge is { } bridge)
        {
            // Was noch wartet, gehört zu dieser Seite; die nächste bekommt alles neu, und in der Schlange hielte es sie auf.
            (_bridge, _vanished) = (null, false);
            Forget();
            _focus.SetGate(null);
            bridge.Dispose();
        }
    }

    // Dass ihr Prozess fort ist, melden WebKit und der Aufruf, der gerade lief; unterdessen kann sie schon neu laden.
    private void Fail(GtkBridge? bridge, PageFailure failure, int load)
    {
        if (!ReferenceEquals(bridge, _bridge) || _released || load != _load || _lostLoad == load)
        {
            return;
        }

        // Eine, die nur nicht antwortet, gibt es noch; was sie bekommen soll, wartet.
        if (failure != PageFailure.Hangs)
        {
            _lostLoad = load;
            Forget();
        }

        Trace?.Invoke("page " + failure);
        Failed?.Invoke(failure);
    }

    // Ihr Fenster ist fort, ohne dass jemand die Seite abgebaut hätte: Dort darf niemand mehr einen Fokus hinlegen. Ihr Prozess
    // lebt noch; ohne Fenster und ohne Tasten wäre das ein Terminal, das tot ist, ohne es zu sagen.
    private void Vanish(GtkBridge bridge)
    {
        if (ReferenceEquals(bridge, _bridge) && !_released)
        {
            _log(new InvalidOperationException("The window of the terminal page is gone."));
            _focus.SetGate(null);
            _vanished = true;
            Fail(bridge, PageFailure.Gone, _load);
        }
    }

    private X11Focus? CreateMover(Window window)
    {
        _mover = window.TryGetPlatformHandle() is { HandleDescriptor: "XID" } handle ? X11Focus.Start((uint)handle.Handle, _log) : null;
        if (_mover is null)
        {
            _log(new IOException("The keyboard focus of the terminal page is not watched: there is no connection to the X server."));
        }

        if (_mover is { } mover && Trace is { } trace)
        {
            mover.Trace += trace;
        }

        return _mover;
    }
}
