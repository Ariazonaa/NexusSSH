using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Windows.Storage.Pickers;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;
using Windows.System;

namespace NexusSSH.App.Controls;

/// <summary>
/// Die Terminal-Seite (<c>Assets/terminal</c>) in einem WebView2 und was sonst nur Windows kann: Zwischenablage,
/// Speichern-Dialog, Fokus, und die Karte „Neu laden“, wenn der Prozess der Seite abstürzt oder hängt. Was mit den
/// Nachrichten der Seite geschieht, welche Sitzungen sie zeigt und wie ein Terminal umzieht, regelt
/// <see cref="TerminalHostCore"/> – diese Logik teilen sich alle Oberflächen.
/// </summary>
public sealed partial class TerminalHost : UserControl, ITerminalPage, ITerminalHostUi
{
    // .example ist reserviert (RFC 2606): Der Name kann nie auf einen echten Server zeigen.
    private const string HostName = "terminal.nexusssh.example";
    private const string Origin = "https://" + HostName;

    // HRESULT_FROM_WIN32(ERROR_INVALID_STATE): So antwortet WebView2, wenn die Seite schon abgebaut ist.
    private const int PageClosed = unchecked((int)0x8007139F);

    private readonly TerminalHostCore _core;
    private readonly TerminalPageRecovery _recovery;
    private CoreWebView2? _coreWebView;
    private bool _initializing;

    // Ob die Seite noch steht: wahr, sobald sie sich meldet, falsch, sobald WebView2 sagt, dass sie abgebaut ist.
    private bool _pageOpen;

    /// <summary>Das Terminal des Hauptfensters – für den Selbsttest, der daran das Tempo misst.</summary>
    internal static TerminalHost? Current { get; private set; }

    /// <summary>Die Sitzung hat diese Seite verlassen (ihr Inhalt ist übergeben) – ein eigenes Fenster schließt dann.</summary>
    internal event Action<SessionViewModel>? Left
    {
        add => _core.Left += value;
        remove => _core.Left -= value;
    }

    /// <summary>Was die Seite von der Ausgabe dieser Sitzung noch nicht bestätigt hat, in Bytes.</summary>
    internal long Backlog(string id) => _core.Backlog(id);

    /// <summary>Wertet in der Seite dieses Terminals etwas aus – nur für den Selbsttest.</summary>
    internal Task<string> EvaluateAsync(string script) => _core.EvaluateAsync(script);

    public TerminalHost()
        : this(null)
    {
    }

    /// <param name="only">
    /// Die eine Sitzung, deren Terminal dieser Host in einem eigenen Fenster zeigt; <c>null</c> für das Hauptfenster,
    /// das alle übrigen zeigt.
    /// </param>
    public TerminalHost(SessionViewModel? only)
    {
        if (only is null)
        {
            Current = this;
        }

        InitializeComponent();
        Loaded += OnLoaded;
        _core = new TerminalHostCore(App.Shell, this, this, only);
        _recovery = new TerminalPageRecovery(_core.PageLost);
    }

    /// <summary>Das Fenster dieses Hosts schließt (<see cref="TerminalHostCore.Release"/>).</summary>
    internal void Release()
    {
        _recovery.Release();
        if (_coreWebView is { } core)
        {
            _coreWebView = null;
            try
            {
                core.WebMessageReceived -= OnWebMessageReceived;
                core.ProcessFailed -= OnProcessFailed;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Beim Schließen ist der WebView2-Kern womöglich schon abgebaut.
            }
        }

        _core.Release();
    }

    /// <summary>Setzt den Fokus in das Terminal dieser Seite.</summary>
    internal void FocusTerminal() => _core.FocusTerminal();

    /// <summary>Wer die Kürzel dieser Seite selbst führt (ein eigenes Fenster); ohne gehen sie an die Shell.</summary>
    internal Func<string, bool>? Shortcuts
    {
        get => _core.Shortcuts;
        set => _core.Shortcuts = value;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        _initializing = true;
        try
        {
            await WebView.EnsureCoreWebView2Async();

            // Ohne die Laufzeit scheitert das nicht – es gibt dann nur keinen Kern (gesehen 2026-10-12 auf einem
            // Windows ohne WebView2: „Object reference not set …“ statt eines Hinweises).
            if (WebView.CoreWebView2 is not { } core)
            {
                ShowUnavailable(L.Get("TerminalNeedsWebView"), missingRuntime: true);
                return;
            }

            var settings = core.Settings;
            settings.AreHostObjectsAllowed = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsPinchZoomEnabled = false;
            settings.IsSwipeNavigationEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;

            // Die Seite zeigt keine eigenen Dialoge (alert, confirm): Ihr Text käme vom Server, und solange einer
            // offen ist, stehen alle Terminals.
            settings.AreDefaultScriptDialogsEnabled = false;
#if DEBUG
            settings.AreDevToolsEnabled = true;
            settings.AreDefaultContextMenusEnabled = true;
#else
            settings.AreDevToolsEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
#endif

            // Die Seite bleibt, wo sie ist: keine Navigation woandershin, keine neuen Fenster. Ein Link in der
            // Ausgabe eines Servers darf den WebView nicht aus der Terminal-Seite herausführen.
            core.NavigationStarting += (_, args) => args.Cancel = !args.Uri.StartsWith(Origin + "/", StringComparison.Ordinal);
            core.NewWindowRequested += (_, args) => args.Handled = true;

            // Die Seite bekommt nichts, wonach sie fragen könnte – keine Zwischenablage, keine Kamera, keinen Ort –,
            // und sie lädt nichts herunter. Beides braucht sie nicht; ohne diese Zeilen fragte WebView2 den Benutzer.
            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, args) => args.Cancel = true;
            core.WebMessageReceived += OnWebMessageReceived;
            core.ProcessFailed += OnProcessFailed;
            _coreWebView = core;

            core.SetVirtualHostNameToFolderMapping(
                HostName,
                Path.Combine(AppContext.BaseDirectory, "Assets", "terminal"),
                CoreWebView2HostResourceAccessKind.Deny);
            core.Navigate(Origin + "/index.html");
        }
        catch (Exception exception)
        {
            // Typisch: WebView2-Runtime fehlt oder der Datenordner ist nicht beschreibbar.
            var missing = RuntimeMissing();
            ShowUnavailable(missing ? L.Get("TerminalNeedsWebView") : exception.Message, missing);
        }
    }

    private void OnProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        var failure = args.ProcessFailedKind switch
        {
            CoreWebView2ProcessFailedKind.RenderProcessExited => TerminalPageFailure.Crashed,
            CoreWebView2ProcessFailedKind.BrowserProcessExited => TerminalPageFailure.BrowserExited,
            CoreWebView2ProcessFailedKind.RenderProcessUnresponsive => TerminalPageFailure.Hangs,
            _ => (TerminalPageFailure?)null,
        };
        if (failure is TerminalPageFailure.Crashed or TerminalPageFailure.BrowserExited)
        {
            _pageOpen = false;
        }

        if (_recovery.OnProcessFailed(failure) == PageRecoveryAction.ShowProblem)
        {
            ShowProblem();
        }
    }

    private void OnReloadClicked(object sender, RoutedEventArgs e) => Reload();

    private void Reload()
    {
        if (_recovery.Reload() == PageRecoveryAction.None)
        {
            return;
        }

        _pageOpen = false;
        var giveBack = TakeFocusBack();
        try
        {
            if (WebView.CoreWebView2 is { } core)
            {
                core.Navigate(Origin + "/index.html");
                if (giveBack && IsWindowInFront())
                {
                    WebView.Focus(FocusState.Programmatic);
                }

                return;
            }
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Nach BrowserProcessExited ist der alte Kern abgebaut und lässt sich nicht mehr neu laden.
        }

        if (_recovery.OnReloadFailed() == PageRecoveryAction.ShowProblem)
        {
            ShowProblem(problemFocused: giveBack);
        }
    }

    private void ShowProblem(bool problemFocused = false)
    {
        var hadTerminalFocus = HasFocusWithin(WebView);
        problemFocused |= HasFocusWithin(Problem);
        var title = _recovery.ProblemTitle;
        ProblemTitle.Text = title;
        ProblemText.Text = _recovery.ProblemText;
        ReloadButton.Visibility = Ui.VisibleIf(_recovery.CanReload);
        AutomationProperties.SetName(Problem, title);
        Problem.IsTabStop = !_recovery.FocusReloadButton;
        ErrorPanel.Visibility = Visibility.Collapsed;
        Problem.Visibility = Visibility.Visible;
        Problem.UpdateLayout();
        var focus = _recovery.FocusForProblem(hadTerminalFocus, problemFocused);
        if (focus != ProblemFocusTarget.None && IsWindowInFront())
        {
            (focus == ProblemFocusTarget.ReloadButton ? (Control)ReloadButton : Problem).Focus(FocusState.Programmatic);
        }

        FrameworkElementAutomationPeer.FromElement(ProblemTitle)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        WebView.Visibility = Visibility.Collapsed;
    }

    private void HideProblem()
    {
        if (TakeFocusBack() && IsWindowInFront())
        {
            WebView.Focus(FocusState.Programmatic);
        }
    }

    private bool TakeFocusBack()
    {
        var giveBack = _recovery.ShouldReturnFocus(
            HasFocusWithin(Problem),
            XamlRoot is { } root && FocusManager.GetFocusedElement(root) is null);
        Problem.IsTabStop = false;
        Problem.Visibility = Visibility.Collapsed;
        WebView.Visibility = Visibility.Visible;
        return giveBack;
    }

    // Wer blind weitertippt, ergänzt auch: Solange die Seite hängt, bleibt Tab auf der Karte, sonst läge der Fokus
    // gleich auf „Neu laden“ oder anderswo im Fenster. Hinaus führt Strg+F6, wie aus dem Terminal.
    private void OnProblemPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Tab)
        {
            return;
        }

        if (!Ui.IsDown(VirtualKey.Control)
            && !Ui.IsDown(VirtualKey.Menu)
            && _recovery.BlocksTab(XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), Problem)))
        {
            e.Handled = true;
        }
    }

    private bool HasFocusWithin(DependencyObject container)
    {
        if (XamlRoot is not { } root)
        {
            return false;
        }

        for (var element = FocusManager.GetFocusedElement(root) as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (ReferenceEquals(element, container))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsWindowInFront()
        => XamlRoot?.ContentIslandEnvironment is not { } island
            || Interop.Attention.IsInFront(Microsoft.UI.Win32Interop.GetWindowFromWindowId(island.AppWindowId));

    private void ShowUnavailable(string detail, bool missingRuntime)
    {
        WebView.Visibility = Visibility.Collapsed;
        Problem.Visibility = Visibility.Collapsed;
        ErrorDetail.Text = detail;
        GetWebViewLink.Visibility = missingRuntime ? Visibility.Visible : Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    // Nennt Windows keine Version der Laufzeit (oder scheitert schon die Frage), ist sie nicht installiert.
    private static bool RuntimeMissing()
    {
        try
        {
            return string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString());
        }
        catch (Exception)
        {
            return true;
        }
    }

    private void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        _pageOpen = true;
        if (_recovery.OnMessage() == PageRecoveryAction.HideProblem)
        {
            HideProblem();
        }

        _core.Receive(args.WebMessageAsJson);
    }

    bool ITerminalPage.IsOpen => _pageOpen;

    // Ist die Seite abgebaut (das Fenster schloss, Release kam noch nicht), meldet WebView2 ERROR_INVALID_STATE: Dann ist
    // sie fort, und es gibt niemanden mehr, dem etwas zu sagen wäre.
    void ITerminalPage.Post(string json)
    {
        try
        {
            WebView.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch (System.Runtime.InteropServices.COMException exception) when (exception.HResult == PageClosed)
        {
            _pageOpen = false;
        }
    }

    async Task<string?> ITerminalPage.RunAsync(string script) => await WebView.CoreWebView2.ExecuteScriptAsync(script);

    void ITerminalHostUi.Enqueue(Action action) => DispatcherQueue.TryEnqueue(() => action());

    void ITerminalHostUi.After(TimeSpan delay, Action action)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = delay;
        timer.IsRepeating = false;
        timer.Tick += (_, _) => action();
        timer.Start();
    }

    // Den Fokus nur setzen, wenn das Fenster dieser Seite schon vorn ist: Fokus in einem anderen Fenster derselben
    // App holt Windows nach vorn. So nahm sich das Hauptfenster den Vordergrund, während ein abgelöstes Terminal
    // vorn war und seine Verbindung neu aufbaute – und eine Rückfrage ging dann im falschen Fenster auf (gefunden
    // 2026-10-14).
    void ITerminalHostUi.FocusPage()
    {
        if (!IsWindowInFront())
        {
            return;
        }

        if (Problem.Visibility == Visibility.Visible)
        {
            (ReloadButton.Visibility == Visibility.Visible ? (Control)ReloadButton : Problem).Focus(FocusState.Programmatic);
            return;
        }

        WebView.Focus(FocusState.Programmatic);
    }

    void ITerminalHostUi.OfferFocus()
    {
        if (Problem.Visibility != Visibility.Visible && IsWindowInFront())
        {
            WebView.Focus(FocusState.Programmatic);
        }
    }

    void ITerminalHostUi.ShowBackground(string color, bool around)
    {
        if (around)
        {
            Ui.ApplyTerminalBackground(color);
        }

        WebView.DefaultBackgroundColor = Ui.ParseColor(color);
    }

    async Task<string?> ITerminalHostUi.ReadClipboardAsync()
    {
        var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
        return content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text) ? await content.GetTextAsync() : null;
    }

    // Unter Windows gibt es nur eine Zwischenablage; die mittlere Taste fügt nichts ein.
    Task<string?> ITerminalHostUi.ReadSelectionAsync() => Task.FromResult<string?>(null);

    // Nicht über die Zwischenablage von WinUI: Deren RTF überlebte das Ende der App nicht (TextClipboard).
    Task<bool> ITerminalHostUi.WriteClipboardAsync(string text, byte[]? html, string? rtf)
    {
        var window = Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);
        return Task.FromResult(Interop.TextClipboard.Set(window, text, html, rtf));
    }

    Task<bool> ITerminalHostUi.ConfirmPasteAsync(string title, string text, string confirm) => App.Dialogs.ConfirmDirectAsync(title, text, confirm);

    async Task<string?> ITerminalHostUi.PickSaveFileAsync(string name, string kind, IReadOnlyList<string> extensions)
    {
        var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = name,
            DefaultFileExtension = extensions[0],
        };
        picker.FileTypeChoices.Add(kind, [.. extensions]);
        return await picker.PickSaveFileAsync() is { } file ? file.Path : null;
    }

    void ITerminalHostUi.OpenLink(Uri link) => _ = Windows.System.Launcher.LaunchUriAsync(link);

    void ITerminalHostUi.LogError(Exception exception) => App.WriteCrashLog(exception);
}
