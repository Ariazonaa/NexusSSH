using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core.Backend.Native;
using NexusSSH.Core.Exchange;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Interop;
using NexusSSH.Linux.Views;

namespace NexusSSH.Linux;

/// <summary>Das Hauptfenster: sein Rahmen, sein Platz auf dem Bildschirm und die Frage beim Schließen.</summary>
public sealed partial class MainWindow : Window
{
    // So lange muss Ruhe sein, bis ein Platz als der des normalen Fensters gilt: Beim Maximieren meldet X11 erst die neue
    // Größe und danach, dass es maximiert ist.
    private static readonly TimeSpan PlaceSettles = TimeSpan.FromMilliseconds(300);

    // Erst dann steht da, warum keine Taste ankommt: Meist kommt die nächste Frage vorher, oder die Anmeldung ist fertig.
    internal static readonly TimeSpan HoldShows = TimeSpan.FromSeconds(1.5);

    // So breit ist die Palette, und so schmal wird sie höchstens.
    private const double PaletteWidth = 360;
    private const double MinPaletteWidth = 180;
    private static readonly Size PreferredMinimum = new(900, 560);

    private readonly ShellViewModel _shell;
    private readonly AppLog _log;
    private readonly DispatcherTimer _settle;
    private readonly TerminalWorkspaceView _workspace;
    private readonly HomeView _home;
    private readonly SessionTabsView _tabs;
    private readonly TitleButtonsView _buttons;
    private readonly SettingsView _settings;
    private readonly PaletteView _palette;
    private readonly StatusRowView _status;
    private readonly FilesUi _files;
    private readonly SftpBrowserView _sftp;
    private readonly BottomPanelView _bottom;
    private readonly SnippetsPaneView _snippets;
    private readonly ServerPages _pages;
    private readonly Grid _layout;
    private readonly Panel _center;
    private readonly PaneSplitter _sftpSplitter;
    private readonly PaneSplitter _bottomSplitter;
    private readonly PaneSplitter _snippetsSplitter;
    private DualFilesView? _dual;
    private readonly DialogService _dialogs;
    private readonly IDisposable _fades;
    private readonly DispatcherTimer _holdDelay;
    private string? _holding;
    private bool _wasLocked;
    private SessionViewModel? _titled;
    private WindowBounds? _normal;
    private bool _restoreAtRest;

    // Ob das Fenster beim letzten Mal maximiert war – wie es beim Öffnen gelesen wurde. Was das Fenster bis zum Maximieren merkt,
    // ändert daran nichts.
    private bool _wasMaximized;
    private bool _closeConfirmed;
    private bool _asking;
    private bool _closed;

    /// <summary>Das Maximieren; die Tests lassen die Zeit selbst ablaufen.</summary>
    internal MaximizeWatch Maximizing { get; }

    /// <summary>Verfügbare Fläche auf dem Bildschirm in DIPs; die Tests liefern eine eigene, etwa für einen kleineren Bildschirm.</summary>
    internal Func<Size?>? AvailableArea { get; set; }

    /// <summary>Die Terminal-Seite; die Tests nehmen eine eigene.</summary>
    internal Func<TerminalHost> CreateTerminal { get; set; }

    /// <summary>Das Terminal; es entsteht mit der ersten Sitzung.</summary>
    internal TerminalHost? Terminal => _workspace.Terminal;

    /// <summary>Die eigenen Fenster abgelöster Terminals.</summary>
    internal TerminalWindows Windows { get; }

    // Was in diesem Fenster gedrückt und noch nicht losgelassen wurde.
    private readonly HashSet<Key> _down = [];

    /// <summary>Fragt beim Schließen; die Tests antworten selbst.</summary>
    internal Func<string, string, string, Task<bool>> Confirm { get; set; }

    /// <summary>Fragt nach einem Text; die Tests antworten selbst.</summary>
    internal Func<string, string, string, Task<string?>> AskText { get; set; }

    /// <summary>Wählt Dateien; die Tests antworten selbst. Leer: nichts gewählt.</summary>
    internal Func<string, bool, IReadOnlyList<string>?, Task<IReadOnlyList<string>>> PickFiles { get; set; }

    /// <summary>Wohin gespeichert wird; die Tests antworten selbst. <c>null</c>: abgebrochen.</summary>
    internal Func<string, string, string, Task<string?>> PickSave { get; set; }

    /// <summary>Zeigt einen Ordner der App im Dateimanager; die Tests merken ihn sich nur.</summary>
    internal Action<string> OpenFolder { get; set; }

    /// <summary>Öffnet eine Seite im Browser (die eines Updates); die Tests merken sie sich nur.</summary>
    internal Action<Uri> OpenLink { get; set; }

    /// <summary>Ob die App mit Beispieldaten läuft – das Diagnosepaket sagt es.</summary>
    internal bool IsDemo { get; init; }

    /// <summary>
    /// Ob „nur das Terminal“ das Fenster bildschirmfüllend macht. Nicht im Selbsttest und ohne Aktivierung: Ein Prüflauf soll den Bildschirm
    /// nicht belegen (wie unter Windows).
    /// </summary>
    internal bool GoesFullScreen { get; init; } = true;

    /// <summary>Die Seite der Einstellungen; die Tests sehen hinein.</summary>
    internal SettingsView Settings => _settings;

    /// <summary>Die Befehlspalette in der Titelleiste.</summary>
    internal PaletteView Palette => _palette;

    /// <summary>Was die Ansichten der Dateien vom Fenster brauchen; die Tests wählen dort Dateien selbst.</summary>
    internal FilesUi Files => _files;

    /// <summary>Der Dateibrowser neben dem Terminal.</summary>
    internal SftpBrowserView Sftp => _sftp;

    /// <summary>Der untere Bereich.</summary>
    internal BottomPanelView Bottom => _bottom;

    /// <summary>Die Snippets neben dem Terminal.</summary>
    internal SnippetsPaneView SnippetsPane => _snippets;

    /// <summary>Die Startseite mit ihrer Seitenleiste.</summary>
    internal HomeView Home => _home;
    /// <summary>Betrachter, Protokolle und Server-Details: Seiten über den Bereichen.</summary>
    internal ServerPages Pages => _pages;

    /// <summary>„Zwei Spalten“; es entsteht, wenn es das erste Mal zu sehen ist.</summary>
    internal DualFilesView? Dual => _dual;

    // Wohin Strg+F6 der Reihe nach führt. Die übrigen Bereiche des Fensters kommen dazu, sobald es sie gibt.
    private enum Zone
    {
        Tabs,
        Update,
        Find,
        Terminal,
        Home,
        Settings,
        Page,
        Files,
        Snippets,
        Bottom,
    }

    /// <param name="dialogs">Wer Dialoge zeigt; ohne Angabe ein eigener, der vom Desktop nur weiß, was Avalonia weiß.</param>
    internal MainWindow(ShellViewModel shell, Notices notices, AppLog log, DialogService? dialogs = null)
    {
        (_shell, _log) = (shell, log);
        _dialogs = dialogs ?? new DialogService(new DesktopFront(new PlainWindows()));
        CreateTerminal = () => new TerminalHost(shell, log);
        OpenFolder = folder => OpenUri.OpenFolder(folder, log.Write);
        OpenLink = link => OpenUri.Open(link, log.Write);
        Confirm = (title, text, confirm) => _dialogs.ConfirmNowAsync(this, title, text, confirm);
        AskText = (title, label, text) => _dialogs.AskTextAsync(this, title, label, text, L.Get("Rename"));
        DataContext = notices;
        InitializeComponent();
        _cardMargin = CardFrame.Margin;
        _dialogs.Attach(this);
        _dialogs.Waiting += OnWaiting;
        HoldButton.Click += (_, _) => _dialogs.LetGo(this);
        _holdDelay = new DispatcherTimer { Interval = HoldShows };
        _holdDelay.Tick += (_, _) => ShowHold();
        WindowLock.Changed += OnLockChanged;

        // Was zwischen zwei Dialogen getippt wird, gilt dem nächsten und nichts in diesem Fenster.
        AddHandler(KeyDownEvent, OnHeldKey, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel);

        // Was gedrückt war, als ein anderes Fenster die Tasten bekam, wird dort losgelassen.
        Deactivated += (_, _) => _down.Clear();
        AddHandler(TextInputEvent, OnHeldText, RoutingStrategies.Tunnel);
        _home = new HomeView(shell, _dialogs) { Name = "Home" };
        _workspace = new TerminalWorkspaceView(shell) { IsVisible = false };
        _settings = new SettingsView(shell, _dialogs) { Name = "Settings", IsVisible = false };
        _files = new FilesUi(shell, _dialogs, log, () => this);
        _sftp = new SftpBrowserView(_files) { Name = "SftpPane" };
        _bottom = new BottomPanelView(shell) { Name = "BottomPane" };
        _snippets = new SnippetsPaneView(shell) { Name = "SnippetsPane", IsVisible = false };
        _center = new Panel { Children = { _home, _workspace } };
        _layout = Layout(out _sftpSplitter, out _bottomSplitter, out _snippetsSplitter);
        Card.Children.Add(_layout);
        Card.Children.Add(_settings);
        _pages = new ServerPages(shell);
        _pages.AddTo(Card, Card.Children.IndexOf(_settings));

        // Was eingeblendet wird, erscheint weich statt hart – wenn es eingestellt ist (wie unter Windows; das Terminal nicht).
        _fades = Fades.Watch(() => shell.Animations, _dialogs.Time, _home, _settings, _sftp, _bottom, _snippets, _pages.Viewer, _pages.Logs, _pages.Details, _pages.Help);
        TitleBar.Tabs = _tabs = new SessionTabsView(shell) { Run = Run };
        _workspace.FocusTabs = FocusFallback;

        // Terminals in eigenen Fenstern; die Fenster entstehen, sobald die Shell eine Sitzung löst – auch beim Start, vor OpenTabs.
        Windows = new TerminalWindows(shell, _dialogs, this, session => new TerminalHost(shell, log, session));
        _workspace.ShowWindow = Windows.Show;
        _files.FocusTabs = _bottom.FocusTabs = FocusFallback;
        TitleBar.Actions = _buttons = new TitleButtonsView(shell) { Run = Run, FocusTabs = FocusFallback };
        TitleBar.Palette = _palette = new PaletteView(shell, _dialogs.Time) { FocusBack = LeavePalette, Ran = FocusHomePage, Width = PaletteWidth };

        // Bei vielen Reitern oder einem schmalen Fenster wird die Palette schmaler, bis sie den Reitern Platz lässt.
        TitleBar.SizeChanged += (_, e) => _palette.Width = Math.Clamp(e.NewSize.Width - 680, MinPaletteWidth, PaletteWidth);
        StatusSlot.Content = _status = new StatusRowView(shell);
        PickFiles = (title, many, patterns) => FilePicks.OpenAsync(this, title, many, patterns);
        PickSave = (title, name, extension) => FilePicks.SaveAsync(this, title, name, extension);

        // Auf der leeren Fläche liegt der Fokus nie; nur wo es sonst nichts gibt, nimmt ihn das Fenster selbst.
        (Focusable, IsTabStop) = (true, false);
        AddHandler(GettingFocusEvent, OnGettingFocus);
        Maximizing = new MaximizeWatch(this, ApplyFrame);

        ShowTitle();
        ApplyFrame();
        shell.PropertyChanged += OnShellChanged;
        shell.UiRequested += OnUiRequested;

        // Ein gemerkter Abgleich (Startseite) zeigt vorher, was er übertrüge – über diesem Fenster.
        shell.ConfirmSync = plan => _dialogs.ConfirmSyncAsync(this, plan);

        // Laufende Sitzungen von tmux und screen: Der Benutzer wählt, woran er anhängt und was künftig gilt.
        shell.MuxOffered += OnMuxOffered;

        // Ein Plugin will ein Ergebnis zeigen (geprüft in Core, im Dialog nur gesäubert).
        shell.PluginViewRequested += OnPluginViewRequested;

        // Eine neuere Version: ihre Seite bei GitHub, oder der Hinweis geht weg.
        UpdateOpenButton.Click += (_, _) => OpenUpdate();
        UpdateCloseButton.Click += (_, _) => _shell.DismissUpdate();
        ShowUpdate();

        // Beendet der Fenstermanager den Vollbildmodus („nur das Terminal“), endet auch der Modus: sonst stünde ein gewöhnliches Fenster ohne
        // Titelleiste da.
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && _maximizedBeforeOnly is not null && _shell.IsTerminalOnly
                && WindowState is WindowState.Normal or WindowState.Maximized)
            {
                _maximizedBeforeOnly = null;
                _shell.IsTerminalOnly = false;
            }
        };
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        Opened += (_, _) => ShowTerminal();
        TitleBar.SystemToggled += () => shell.SystemTitleBar = !shell.SystemTitleBar;
        TitleBar.MaximizeToggled += Maximizing.Toggle;

        RestorePlace();
        _settle = new DispatcherTimer { Interval = PlaceSettles };
        _settle.Tick += (_, _) => Rest();
        PositionChanged += (_, _) =>
        {
            UpdateMinimum();
            PlaceMoved();
        };
        Resized += (_, _) => PlaceMoved();
        ScalingChanged += OnMinimumAreaChanged;
        Screens.Changed += OnMinimumAreaChanged;
    }

    /// <summary>
    /// Maximiert das Fenster, wenn es zuletzt so war. Nach dem Zeigen (davor übergeht GNOME es unter X11) und erst, wenn es
    /// zur Ruhe gekommen ist: sway und i3 stellen ein neues Fenster erst danach hin, und das sähe sonst aus wie maximiert.
    /// </summary>
    public void RestoreMaximized()
    {
        _restoreAtRest = _wasMaximized;
        PlaceMoved();
    }

    /// <summary>
    /// Ein Signal zum Beenden (SIGTERM, etwa beim Abmelden oder von <c>kill</c>): Das Fenster geht ohne Frage zu, und die App
    /// endet wie nach dem X – mit gespeicherten Einstellungen.
    /// </summary>
    public void EndNow()
    {
        if (_closed)
        {
            return;
        }

        _closeConfirmed = true;
        Close();
    }

    /// <summary>
    /// Hinweise, Töne und die Glocke, worum die Shell bittet (sie fragt nur, wenn es eingeschaltet ist). Ohne
    /// <paramref name="notifyAndSound"/> nur die Glocke – wie unter Windows mit Beispieldaten: Deren Transfers laufen von selbst und
    /// meldeten sich.
    /// </summary>
    internal void Attend(DesktopAttention attention, bool notifyAndSound)
    {
        if (notifyAndSound)
        {
            _shell.AttentionRequested += (title, text) => OnUi(() => attention.Notify(title, text));
            _shell.SoundRequested += (sound, onlyInBackground) => OnUi(() => attention.Sound(sound, onlyInBackground));
        }

        _shell.BellRang += (sound, flash) => OnUi(() => attention.Bell(sound, flash));
    }

    private static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    // Das X, Alt+F4 oder der Fenstermanager: Sind Sitzungen verbunden oder laufen Transfers, wird erst gefragt (abstellbar).
    // Beendet sich der Desktop, wird nicht gefragt: Die Frage hielte das Abmelden auf.
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closed)
        {
            return;
        }

        RememberPlace();
        if (e.Cancel)
        {
            return;
        }

        if (_closeConfirmed || e.CloseReason == WindowCloseReason.OSShutdown || _shell.CloseQuestion() is not { } question)
        {
            // Solange es sein Fenster noch gibt: Der Fokus geht zurück, und von jetzt an erreicht das Terminal keine Taste.
            Terminal?.Release();
            return;
        }

        e.Cancel = true;
        if (_asking)
        {
            return;
        }

        _asking = true;
        try
        {
            if (await Confirm(L.Get("CloseAskTitle"), question, L.Get("CloseAskConfirm")))
            {
                _closeConfirmed = true;
                Close();
            }
        }
        catch (Exception exception)
        {
            _log.Write(exception);
        }
        finally
        {
            _asking = false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        try
        {
            _settle.Stop();
            Screens.Changed -= OnMinimumAreaChanged;
            _shell.PropertyChanged -= OnShellChanged;
            _shell.UiRequested -= OnUiRequested;
            _shell.MuxOffered -= OnMuxOffered;
            _shell.PluginViewRequested -= OnPluginViewRequested;
            _titled?.PropertyChanged -= OnSessionChanged;
            _holdDelay.Stop();
            _fades.Dispose();
            _dialogs.Waiting -= OnWaiting;
            WindowLock.Changed -= OnLockChanged;
            // Mit dem Hauptfenster endet die App: Die eigenen Fenster gehen zu, ohne dass ihre Sitzungen zurückkehren.
            Windows.CloseAll();
            _home.Release();
            _settings.Release();
            _status.Release();
            _workspace.Release();
            _sftp.Release();
            _bottom.Release();
            _pages.Release();
            _dual?.Release();
        }
        finally
        {
            // Mit `Closed` endet die App: Es kommt, gleich was hier schiefging.
            base.OnClosed(e);
        }
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.ActiveSession):
                ShowTitle();
                ShowTerminal();
                break;

            case nameof(ShellViewModel.SystemTitleBar):
                ApplyFrame();
                break;

            case nameof(ShellViewModel.IsSettingsOpen):
                ShowSettings();
                break;

            case nameof(ShellViewModel.Viewer) or nameof(ShellViewModel.Logs) or nameof(ShellViewModel.Details) or nameof(ShellViewModel.IsHelpOpen):
                ShowPages();
                break;

            case nameof(ShellViewModel.IsSftpVisible) or nameof(ShellViewModel.IsBottomPanelVisible) or nameof(ShellViewModel.IsDualFiles)
                or nameof(ShellViewModel.IsSnippetsVisible):
                ShowTerminal();
                break;

            case nameof(ShellViewModel.IsTerminalOnly):
                ApplyTerminalOnly();
                ShowTerminal();
                break;

            case nameof(ShellViewModel.AvailableUpdate):
                ShowUpdate();
                break;
        }
    }

    // --- Nur das Terminal ---

    // Wie das Fenster war, bevor „nur das Terminal“ es bildschirmfüllend machte; null, wenn es das nicht tat.
    private bool? _maximizedBeforeOnly;

    // Der Rand um die Karte, wie ihn das Aussehen setzt; „nur mit dem Terminal“ keiner.
    private readonly Thickness _cardMargin;

    // „Nur das Terminal“: Titelleiste mit den Reitern, der Hinweis auf ein Update und die Zeile unten weichen (die Bereiche daneben blendet
    // ShowTerminal aus, Core), die Karte reicht bis an den Rand, und das Fenster füllt den Bildschirm. Zurück geht es in den Zustand von
    // vorher: Ein maximiertes Fenster wird wieder maximiert, sobald es als gewöhnliches zur Ruhe kam – wie beim Start (Rest), und über
    // MaximizeWatch, das nachsieht, ob der Fenstermanager es tat. Der Modus endet von selbst, sobald etwas anderes als das Terminal an der
    // Reihe ist (Core, CanBeTerminalOnly), und die Palette beendet ihn, bevor sie aufgeht: Sie steht in der Titelleiste.
    private void ApplyTerminalOnly()
    {
        var only = _shell.IsTerminalOnly;
        TitleBar.IsVisible = StatusSlot.IsVisible = !only;
        CardFrame.Margin = only ? default : _cardMargin;
        ShowUpdate();
        if (!GoesFullScreen)
        {
            return;
        }

        if (only && WindowState is WindowState.Normal or WindowState.Maximized)
        {
            _maximizedBeforeOnly = Maximizing.IsMaximized;
            WindowState = WindowState.FullScreen;
        }
        else if (!only && _maximizedBeforeOnly is { } maximized)
        {
            _maximizedBeforeOnly = null;
            if (WindowState == WindowState.FullScreen)
            {
                WindowState = WindowState.Normal;
                _restoreAtRest = maximized;
                PlaceMoved();
            }
        }
    }

    // --- Update ---

    // Der Hinweis steht da, solange eine neuere Version bekannt ist – nicht „nur mit dem Terminal“.
    private void ShowUpdate()
    {
        UpdateText.Text = _shell.UpdateMessage;
        AutomationProperties.SetName(UpdateCloseButton, $"{L.Get("Close")}: {_shell.UpdateMessage}");
        var shown = _shell.HasUpdate && !_shell.IsTerminalOnly;

        // Wer darin stand, steht danach bei den Reitern – läge der Fokus auch nur kurz nirgends, nähme ihn das Terminal.
        if (!shown && UpdateBar.IsKeyboardFocusWithin)
        {
            FocusFallback();
        }

        UpdateBar.IsVisible = shown;
    }

    // Die Adresse kommt aus einer Antwort aus dem Netz: geöffnet wird nur eine Seite bei GitHub (Core). Danach geht der Hinweis weg, wie
    // unter Windows. Ein Update installiert die Linux-Fassung nicht selbst – das tut die Paketverwaltung bzw. das Archiv.
    private void OpenUpdate()
    {
        if (UpdateCheck.ReleasePage(_shell.AvailableUpdate, UpdateCheck.Repository) is { } page)
        {
            OpenLink(page);
        }

        _shell.DismissUpdate();
    }

    // --- tmux und screen ---

    private void OnMuxOffered(SessionViewModel session, IReadOnlyList<Core.Models.MuxSession> running)
        => OnUi(() => _ = Logged(OfferMuxAsync(session, running)));

    private void OnPluginViewRequested(string plugin, Core.Plugins.PluginView view)
        => OnUi(() => _ = Logged(_dialogs.ShowPluginViewAsync(plugin, view)));

    // Geht von selbst auf (nach dem Verbinden) oder auf Befehl; was gewählt wird, tippt Core in die Shell und merkt es sich.
    private async Task OfferMuxAsync(SessionViewModel session, IReadOnlyList<Core.Models.MuxSession> running)
    {
        if (await _dialogs.ChooseMuxAsync(this, session, running, _shell.MuxStepOf(session.Profile), _shell.MuxControlOf(session.Profile)) is var (chosen, step, control))
        {
            _shell.ChooseMux(session, chosen, step, control);
            if (chosen is not null && ReferenceEquals(_shell.ActiveSession, session))
            {
                _shell.FocusTerminal();
            }
        }
    }

    // --- Diagnosepaket ---

    // Für einen Fehlerbericht: Wohin, fragt der Dialog; was hineinkommt (ohne Servernamen, ohne Geheimnisse), bestimmt Core.
    private async Task SaveDiagnosticsAsync()
    {
        if (await PickSave(L.Get("CmdSaveDiagnostics").TrimEnd('…', ' '), DiagnosticBundle.FileName(DateTimeOffset.Now), ".zip") is { } path)
        {
            var core = NativeCore.Probe() is var (version, abi) ? $"{version} (ABI {abi}, expected {NativeCore.ExpectedAbi})" : "not loaded";
            _shell.SaveDiagnostics(path, core, IsDemo);
        }
    }

    // Die Einstellungen liegen über Startseite und Terminal; beide sind darunter nicht nur verdeckt, sondern ausgeblendet. Wer sie
    // öffnet, steht im Suchfeld; wer sie aus ihnen heraus schließt, wieder im Terminal oder auf der Startseite.
    private void ShowSettings()
    {
        var had = _settings.IsKeyboardFocusWithin;
        ShowTerminal();
        if (_shell.IsSettingsOpen)
        {
            UpdateLayout();
            if (!WindowLock.IsLocked(this))
            {
                _settings.FocusFirst();
            }
        }
        else if (had && !_closed)
        {
            UpdateLayout();
            LeavePage();
        }
    }

    // Betrachter, Protokolle und Server-Details liegen wie die Einstellungen über den Bereichen. Geht eine auf, bekommt sie den Fokus; geht
    // die letzte zu, kommt er zurück ins Terminal oder auf die Startseite. Aus den Protokollen in die Details geht die eine zu, bevor die
    // andere aufgeht: Dann nimmt die zweite ihn gleich danach.
    private void ShowPages()
    {
        var had = _pages.HasFocus;
        ShowTerminal();
        if (_closed)
        {
            return;
        }

        UpdateLayout();
        if (_pages.Shown is not null)
        {
            if (!WindowLock.IsLocked(this))
            {
                _pages.FocusShown();
            }
        }
        else if (had && !_shell.IsSettingsOpen)
        {
            LeavePage();
        }
    }

    // Wer eine Seite verlässt, steht danach auf der nächsten, die offen ist, sonst im Terminal oder auf der Startseite.
    private void LeavePage()
    {
        if (_pages.FocusShown())
        {
            return;
        }

        if (_shell.ActiveSession is not null)
        {
            FocusTerminalHere();
        }
        else
        {
            _home.FocusFirst();
        }
    }

    // Ins Terminal des aktiven Tabs. Steht es in einem eigenen Fenster, nimmt es den Fokus von hier aus nicht (das Fenster ist nicht vorn):
    // Dann auf den Hinweis, wo es steht – wie F6 –, nicht auf das, was eben verschwand.
    private void FocusTerminalHere()
    {
        if (_shell.ActiveSession is { IsDetached: true } && _workspace.FocusNote())
        {
            return;
        }

        _shell.FocusTerminal();
    }

    // Wohin der Fokus fällt, wenn, was ihn hatte, verschwindet: zum aktiven Reiter. „Nur mit dem Terminal“ gibt es keine Reiter (die
    // Titelleiste ist weg) – dann ins Terminal, sonst läge er auf etwas Ausgeblendetem, und keine Taste täte etwas.
    private void FocusFallback()
    {
        if (_shell.IsTerminalOnly && Terminal is { } terminal)
        {
            terminal.FocusTerminal();
        }
        else
        {
            _tabs.FocusTabs();
        }
    }

    // Ist ein Tab aktiv, steht dort das Terminal (oder „Zwei Spalten“), daneben die Dateien, darunter der untere Bereich; sonst die
    // Startseite. Die Einstellungen und die Seiten über den Bereichen (ServerPages) liegen über allem, was darunter ist, ist ausgeblendet.
    // Der eingebettete Browser kostet Zeit und Speicher: Er entsteht erst mit der ersten Sitzung, und dann bleibt er. Was den Fokus hat und
    // verschwindet, gibt ihn vorher weiter – läge er auch nur kurz nirgends, nähme ihn das Terminal.
    private void ShowTerminal()
    {
        var covered = _shell.IsSettingsOpen || _pages.IsOpen;
        _settings.IsVisible = _shell.IsSettingsOpen;
        _pages.Apply();
        var active = _shell.ActiveSession is not null && !covered;
        var shown = active && _shell.ShowsTerminal;
        var dual = active && _shell.ShowsDualFiles;
        var files = active && _shell.ShowsFiles;
        var bottom = _shell.ShowsBottom && !covered;
        var snippets = active && _shell.ShowsSnippets;
        if (shown && Terminal is null && IsVisible && !_closed)
        {
            var terminal = CreateTerminal();
            terminal.Confirm = _dialogs.ConfirmInAsync;

            // Ein Kürzel aus dem Terminal gilt wie eines im übrigen Fenster (TryRun): samt dem Fokus danach (eine Seite der Startseite,
            // „Zwei Spalten“) und ohne, was diese Fassung noch nicht kann. Weiter an die Shell geht es nie.
            terminal.Shortcuts = id =>
            {
                TryRun(id);
                return true;
            };
            _workspace.Show(terminal);
        }

        if (dual && _dual is null)
        {
            _dual = new DualFilesView(_files) { Name = "DualPane", IsVisible = false };
            _center.Children.Add(_dual);
        }

        // Mit der letzten Sitzung verschwinden Suche, Terminal und die Knöpfe dazu; wer darin stand, steht danach bei den Reitern.
        if (!active && (_workspace.IsKeyboardFocusWithin || _buttons.IsKeyboardFocusWithin))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_shell.Sessions.Count == 0)
                {
                    RescueFocus();
                }
            });
        }

        // Die zwei Spalten kommen über das Terminal: Wer darin stand, steht danach in der Liste des Servers.
        var toDual = dual && _dual is { IsVisible: false } && _workspace.IsKeyboardFocusWithin;
        if ((!files && _sftp.IsKeyboardFocusWithin) || (!bottom && _bottom.IsKeyboardFocusWithin) || (!dual && _dual is { IsKeyboardFocusWithin: true })
            || (!snippets && _snippets.IsKeyboardFocusWithin))
        {
            FocusFallback();
        }

        _home.IsVisible = !active && !covered;
        _buttons.IsVisible = active;
        _sftp.IsVisible = _sftpSplitter.IsVisible = files;
        _bottom.IsVisible = _bottomSplitter.IsVisible = bottom;
        _snippets.IsVisible = _snippetsSplitter.IsVisible = snippets;
        ShowPanes();
        _layout.IsVisible = !covered;
        if (_dual is not null)
        {
            _dual.IsVisible = dual;
            if (toDual)
            {
                UpdateLayout();
                if (!_dual.FocusList())
                {
                    FocusFallback();
                }
            }
        }

        if (_workspace.IsVisible != shown)
        {
            if (!shown && _workspace.IsKeyboardFocusWithin && !toDual && active)
            {
                FocusFallback();
            }

            _workspace.IsVisible = shown;

            // Die Anordnung kam, als noch nichts zu sehen war; da konnte die Seite den Fokus nicht nehmen.
            UpdateLayout();
            if (shown)
            {
                Terminal?.OfferFocus();
            }
        }
    }

    // Breite der Dateien und der Snippets und Höhe des unteren Bereichs, wie eingestellt – aber nie mehr, als das Fenster der Mitte lässt
    // (PaneSplitter.Largest): Die Grenze gilt auch für das Ziehen, und sie folgt dem Fenster, wenn es kleiner wird. Stehen Dateien und
    // Snippets beide da, zählt die andere Spalte mit.
    private void ShowPanes()
    {
        // Ein Trenner ist so dick wie verlangt, aber nie dünner, als Fluent ihn macht (MinWidth bzw. MinHeight).
        var (files, snippets, bottom) = (_sftp.IsVisible, _snippets.IsVisible, _bottom.IsVisible);
        var (column, side, row) = (_layout.ColumnDefinitions[0], _layout.ColumnDefinitions[4], _layout.RowDefinitions[2]);
        // Die Dateien gehen vor und lassen den Snippets wenigstens deren kleinste Breite; die Snippets bekommen höchstens, was dann bleibt.
        var (left, right) = (Math.Max(_sftpSplitter.Width, _sftpSplitter.MinWidth), Math.Max(_snippetsSplitter.Width, _snippetsSplitter.MinWidth));
        var filesLargest = PaneSplitter.Largest(_layout.Bounds.Width - (snippets ? AppSettings.MinPaneSize + right : 0), left);
        var filesShown = files ? Math.Clamp(_shell.Settings.SftpWidth, AppSettings.MinPaneSize, filesLargest) : 0;
        column.MinWidth = files ? AppSettings.MinPaneSize : 0;
        column.MaxWidth = filesLargest;
        column.Width = new GridLength(files ? _shell.Settings.SftpWidth : 0);
        side.MinWidth = snippets ? AppSettings.MinPaneSize : 0;
        side.MaxWidth = PaneSplitter.Largest(_layout.Bounds.Width - (files ? filesShown + left : 0), right);
        side.Width = new GridLength(snippets ? _shell.Settings.InspectorWidth : 0);
        row.MinHeight = bottom ? AppSettings.MinPaneSize : 0;
        row.MaxHeight = PaneSplitter.Largest(_layout.Bounds.Height, Math.Max(_bottomSplitter.Height, _bottomSplitter.MinHeight));
        row.Height = new GridLength(bottom ? _shell.Settings.BottomHeight : 0);
    }

    // Ein Druck auf eine Pfeiltaste geht von dem aus, was zu sehen ist, und bleibt in den Grenzen; gemerkt wird, was danach zu sehen ist.
    private void StepPane(Pane pane, double grow)
    {
        var (shown, largest) = pane switch
        {
            Pane.Files => (_layout.ColumnDefinitions[0].ActualWidth, _layout.ColumnDefinitions[0].MaxWidth),
            Pane.Snippets => (_layout.ColumnDefinitions[4].ActualWidth, _layout.ColumnDefinitions[4].MaxWidth),
            _ => (_layout.RowDefinitions[2].ActualHeight, _layout.RowDefinitions[2].MaxHeight),
        };
        SetPane(pane, Math.Clamp(Math.Round(shown + grow), AppSettings.MinPaneSize, Math.Max(AppSettings.MinPaneSize, largest)));
    }

    private void SetPane(Pane pane, double size)
    {
        switch (pane)
        {
            case Pane.Files:
                _shell.Settings.SftpWidth = size;
                break;

            case Pane.Snippets:
                _shell.Settings.InspectorWidth = size;
                break;

            default:
                _shell.Settings.BottomHeight = size;
                break;
        }

        ShowPanes();
    }

    // Was ein Trenner größer und kleiner macht.
    private enum Pane
    {
        Files,
        Snippets,
        Bottom,
    }

    // Die Bereiche: links die Dateien, in der Mitte Startseite, Terminal und „Zwei Spalten“, rechts die Snippets, darunter der untere
    // Bereich. Die Trenner merken sich beim Loslassen, wie breit bzw. hoch es ist; mit den Pfeiltasten bei jedem Schritt.
    private Grid Layout(out PaneSplitter side, out PaneSplitter below, out PaneSplitter right)
    {
        var grid = new Grid { RowDefinitions = new("*,Auto,0"), ColumnDefinitions = new("0,Auto,*,Auto,0") };
        side = new PaneSplitter { Name = "SftpSplitter", Width = 4, ResizeDirection = GridResizeDirection.Columns, Background = Avalonia.Media.Brushes.Transparent };
        below = new PaneSplitter { Name = "BottomSplitter", Height = 4, ResizeDirection = GridResizeDirection.Rows, Background = Avalonia.Media.Brushes.Transparent };
        right = new PaneSplitter { Name = "SnippetsSplitter", Width = 4, ResizeDirection = GridResizeDirection.Columns, Background = Avalonia.Media.Brushes.Transparent };
        AutomationProperties.SetName(side, L.Get("ResizeSftp"));
        AutomationProperties.SetName(below, L.Get("ResizeBottom"));
        AutomationProperties.SetName(right, L.Get("ResizeSnippets"));
        side.Stepped += step => StepPane(Pane.Files, step);
        below.Stepped += step => StepPane(Pane.Bottom, -step);
        right.Stepped += step => StepPane(Pane.Snippets, -step);
        side.ResetRequested += () => SetPane(Pane.Files, AppSettings.DefaultSftpWidth);
        below.ResetRequested += () => SetPane(Pane.Bottom, AppSettings.DefaultBottomHeight);
        right.ResetRequested += () => SetPane(Pane.Snippets, AppSettings.DefaultSnippetsWidth);
        grid.SizeChanged += (_, _) => ShowPanes();
        Grid.SetColumn(side, 1);
        Grid.SetColumn(_center, 2);
        Grid.SetColumn(right, 3);
        Grid.SetColumn(_snippets, 4);
        Grid.SetRow(below, 1);
        Grid.SetColumnSpan(below, 5);
        Grid.SetRow(_bottom, 2);
        Grid.SetColumnSpan(_bottom, 5);
        grid.Children.Add(_sftp);
        grid.Children.Add(side);
        grid.Children.Add(_center);
        grid.Children.Add(right);
        grid.Children.Add(_snippets);
        grid.Children.Add(below);
        grid.Children.Add(_bottom);
        side.DragCompleted += (_, _) => _shell.Settings.SftpWidth = Math.Round(grid.ColumnDefinitions[0].ActualWidth);
        right.DragCompleted += (_, _) => _shell.Settings.InspectorWidth = Math.Round(grid.ColumnDefinitions[4].ActualWidth);
        below.DragCompleted += (_, _) => _shell.Settings.BottomHeight = Math.Round(grid.RowDefinitions[2].ActualHeight);
        return grid;
    }

    private void OnUiRequested(UiRequest request)
    {
        switch (request)
        {
            case UiRequest.FocusNextPane:
                MovePaneFocus(+1);
                break;

            case UiRequest.FocusPreviousPane:
                MovePaneFocus(-1);
                break;

            case UiRequest.RenameTab:
                _ = RenameTabAsync();
                break;

            case UiRequest.AddServer:
                _ = Logged(_home.Servers.EditAsync(null));
                break;

            case UiRequest.ImportSshConfig:
                _ = Logged(ImportSshConfigAsync());
                break;

            // Die Palette steht in der Titelleiste – die gibt es „nur mit dem Terminal“ nicht, der Modus endet. Unter einem Dialog nimmt sie
            // den Fokus nicht.
            case UiRequest.FocusCommandBar when !WindowLock.IsLocked(this):
                _shell.IsTerminalOnly = false;
                UpdateLayout();
                _palette.Open();
                break;

            case UiRequest.ExportData:
                _ = Logged(ExportDataAsync());
                break;

            case UiRequest.ImportData:
                _ = Logged(ImportDataAsync());
                break;

            case UiRequest.ImportSessionFile:
                _ = Logged(ImportSessionFileAsync());
                break;

            // Der Verlauf der Auslastung: ein Dialog, wie unter Windows.
            case UiRequest.ShowLoadHistory when _shell.ActiveSession is { } measured:
                _ = Logged(_dialogs.ShowLoadHistoryAsync(this, _shell, measured, PickSave));
                break;

            // Das Protokoll der Transfers: sein Ordner im Dateimanager, wie unter Windows im Explorer.
            case UiRequest.ShowTransferLog when _shell.TransferLogFolder() is { } folder:
                OpenFolder(folder);
                break;

            // Schlüssel erzeugen und hinterlegen: Gefragt wird hier nach Name und Passphrase; anlegen, hinterlegen und das Profil
            // umstellen tut Core.
            case UiRequest.CreateKey:
                _ = Logged(CreateKeyAsync());
                break;

            case UiRequest.AuthorizedKeys when _shell.ActiveSession is { } session && _shell.AuthorizedKeysFor(session) is { } keys:
                _ = Logged(_dialogs.ShowAuthorizedKeysAsync(this, keys));
                break;

            case UiRequest.SaveDiagnostics:
                _ = Logged(SaveDiagnosticsAsync());
                break;
        }
    }

    // Wer die Palette verlässt, steht wieder, wo er tippen kann: auf den offenen Einstellungen oder der offenen Seite, im Terminal oder bei
    // den Reitern.
    private void LeavePalette()
    {
        if (_shell.IsSettingsOpen)
        {
            _settings.FocusFirst();
        }
        else if (_pages.FocusShown())
        {
        }
        else if (_shell.HasActiveSession)
        {
            FocusTerminalHere();
        }
        else
        {
            _tabs.FocusTabs();
        }
    }

    // --- Daten ---

    private async Task ExportDataAsync()
    {
        if (await PickSave(L.Get("ExportFiles"), ShellViewModel.ExportFileName(DateTimeOffset.Now), ExportFile.Extension) is { } path)
        {
            _shell.ExportData(path);
        }
    }

    // Erst zeigen, was die Datei enthält und was sich ändern würde – übernommen wird nur nach Zustimmung. Die Datei ist fremd.
    private async Task ImportDataAsync()
    {
        if (await PickFiles(L.Get("DataImport"), false, ["*" + ExportFile.Extension]) is not [var path, ..])
        {
            return;
        }

        if (_shell.PrepareImport(path, out var error) is not { } plan)
        {
            await _dialogs.TellInAsync(this, L.Get("DataImportFailedTitle"), error ?? string.Empty);
            return;
        }

        if (await _dialogs.ChooseImportAsync(this, plan) is { } choice)
        {
            _shell.ImportData(plan, choice);

            // Sprache, Akzent und was die Seite der Einstellungen sonst selbst füllt, steht dort jetzt, wie es gilt.
            _settings.Refill();
        }
    }

    // Dateien anderer Programme: eine exportierte Liste oder mehrere Dateien mit je einer Sitzung. Was es ist, sagt der Inhalt (Core).
    private async Task ImportSessionFileAsync()
    {
        var paths = await PickFiles(L.Get("CmdImportSessionFile"), true, null);
        if (paths.Count == 0)
        {
            return;
        }

        var sessions = new List<ForeignSession>();
        string? failure = null;
        foreach (var path in paths.Take(500))
        {
            if (ForeignFiles.ReadFile(path, Environment.UserName, out var problem) is { } found)
            {
                sessions.AddRange(found);
            }
            else
            {
                failure ??= problem ?? string.Empty;
            }
        }

        if (sessions.Count == 0)
        {
            await _dialogs.TellInAsync(
                this,
                L.Get("SessionsImportTitle"),
                failure is null ? L.Get("SessionFileEmpty") : L.Get("SessionFileUnreadable", Core.Format.Visible(failure)));
            return;
        }

        var import = new SshConfigImportViewModel(sessions, _shell.Profiles);
        if (await _dialogs.ChooseSshConfigHostsAsync(this, import) && import.SelectedSessions is { Count: > 0 } chosen)
        {
            _shell.ImportSessions(chosen);
        }
    }

    // Was hier schiefgeht, fiele sonst lautlos weg: Niemand wartet auf die Aufgabe.
    private async Task Logged(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception exception)
        {
            _log.Write(exception);
        }
    }

    // Die Datei wird nur gelesen; übernommen wird, was der Benutzer ankreuzt.
    private async Task ImportSshConfigAsync()
    {
        var import = new SshConfigImportViewModel(_shell.ReadSshConfig());
        if (await _dialogs.ChooseSshConfigHostsAsync(this, import) && import.SelectedAliases is { Count: > 0 } aliases)
        {
            _shell.ImportSshConfig(aliases, import.Linked);
        }
    }

    // Fragt nach Name und Passphrase; anlegen, hinterlegen und das Profil umstellen tut Core. Hat das Profil eine Identität, steht zur
    // Wahl, wem der neue Schlüssel gilt.
    private async Task CreateKeyAsync()
    {
        if (_shell.ActiveSession is not { } session)
        {
            return;
        }

        var stored = _shell.Profiles.FirstOrDefault(candidate => candidate.Id == session.Profile.Id) ?? session.Profile;
        var identity = _shell.IdentityOf(stored);
        if (await _dialogs.AskKeyAsync(this, session.Profile, identity, identity is null ? 0 : _shell.ProfilesUsing(identity)) is { } request)
        {
            await _shell.CreateKeyAsync(session, request);
        }
    }

    // --- Befehle ---

    // Was der Benutzer mit Maus oder Taste verlangt. Hat er damit ein Terminal geholt, will er dort weitertippen.
    private void Run(string id) => TryRun(id);

    private bool TryRun(string id)
    {
        // Was diese Fassung noch nicht kann, tut auch sein Kürzel nicht: Es geschähe nichts Sichtbares.
        if (NotBuilt.Lacks(id) || !_shell.RunCommand(id))
        {
            return false;
        }

        if (FocusRules.LeadsIntoTerminal(id))
        {
            _shell.FocusTerminal();
        }

        FocusHomePage(id);

        // „Zwei Spalten“ eingeschaltet: Wer es verlangt hat, will in den Dateien weiter.
        if (id == "view.dualFiles" && _shell.ShowsDualFiles)
        {
            UpdateLayout();
            _dual?.FocusList();
        }

        return true;
    }

    // Die Befehle, die eine Seite der Startseite zeigen.
    private static readonly HashSet<string> HomePages = new(StringComparer.Ordinal)
    {
        "snippets.manage", "home.syncs", "home.identities", "home.keys", "home.knownHosts", "home.tunnels", "home.overview",
    };

    // Eine Seite der Startseite aufgerufen (Palette, Kürzel, Menü): Wer sie verlangt hat, will auf ihr weiter – nicht bei den Reitern, wo
    // der Fokus sonst landete, weil das Terminal wich. Liegt darüber noch eine Seite eines Servers (Betrachter, Protokolle, Details), geht
    // sie zu – sonst bliebe die Startseite verdeckt. Der Betrachter fragt dabei, wenn im Editor etwas ungespeichert ist; wer ihn behält,
    // bleibt dort.
    private void FocusHomePage(string id)
    {
        if (!HomePages.Contains(id))
        {
            return;
        }

        if (_pages.IsOpen)
        {
            _ = Logged(UncoverHomeAsync());
            return;
        }

        FocusHome();
    }

    private async Task UncoverHomeAsync()
    {
        _shell.CloseLogs();
        _shell.CloseDetails();
        if (_shell.Viewer is null || await _shell.CloseViewerAsync())
        {
            FocusHome();
        }
    }

    private void FocusHome()
    {
        if (_home.IsVisible && !WindowLock.IsLocked(this))
        {
            UpdateLayout();
            _home.FocusFirst();
        }
    }

    // Die Kürzel gelten im ganzen Fenster. Im Terminal kommen Tasten hier nicht an, dort meldet die Seite sie.
    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        // Avalonia ruft den zuletzt angemeldeten zuerst.
        if (WindowLock.IsHeld(this))
        {
            return;
        }

        var field = (FocusManager?.GetFocusedElement() as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) is not null;
        if (Shortcuts.Find(_shell.Commands, e.Key, e.KeyModifiers, field) is { } id)
        {
            e.Handled = TryRun(id);
        }
    }

    private async Task RenameTabAsync()
    {
        try
        {
            if (_shell.ActiveSession is { } session
                && await AskText(L.Get("RenameTabTitle"), L.Get("RenameTabLabel"), session.CustomTitle ?? string.Empty) is { } name)
            {
                _shell.RenameTab(session, name);
            }
        }
        catch (Exception exception)
        {
            _log.Write(exception);
        }
    }

    // --- Dialoge ---

    // Eine Anmeldung läuft, und die nächste Frage kann gleich kommen: Keine Taste gilt etwas in diesem Fenster. Hinaus führt Esc –
    // wer ein Passwort vortippt, drückt es nicht.
    private void OnHeldKey(object? sender, KeyEventArgs e)
    {
        if (WindowLock.IsHeld(this))
        {
            if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
            {
                _dialogs.LetGo(this);
            }

            e.Handled = true;
        }

        if (e.Handled)
        {
            _down.Remove(e.Key);
        }
        else
        {
            _down.Add(e.Key);
        }
    }

    // Ein Knopf gilt als gedrückt, wenn die Leertaste losgelassen wird – auch eine, die einem Dialog, dem Terminal oder der Zeit
    // zwischen zwei Dialogen galt. Es zählt nur, was auch hier gedrückt wurde.
    private void OnKeyUp(object? sender, KeyEventArgs e) => e.Handled |= !_down.Remove(e.Key) || WindowLock.IsHeld(this);

    private void OnHeldText(object? sender, TextInputEventArgs e) => e.Handled |= WindowLock.IsHeld(this);

    private void OnWaiting(Window window, string? target)
    {
        if (ReferenceEquals(window, this) && _holding != target)
        {
            _holding = target;
            _holdDelay.Stop();
            if (target is null)
            {
                ShowHold();
            }
            else
            {
                _holdDelay.Start();
            }
        }
    }

    internal void ShowHold()
    {
        _holdDelay.Stop();
        HoldText.Text = _holding is { } target ? L.Get("PromptHolding", target) : string.Empty;
        HoldBar.IsVisible = _holding is not null;
    }

    // Was den Fokus hatte, kann unter dem Dialog verschwunden oder ausgeblendet worden sein. Hat ihn danach niemand, steht der Benutzer
    // auf den Einstellungen oder der Seite, die offen ist; sonst – bekommt ihn auch das Terminal nicht zurück – bei den Reitern. Nicht
    // nirgends: Sonst nähme ihn bei der nächsten Anordnung das Terminal.
    private void OnLockChanged(Window window)
    {
        if (!ReferenceEquals(window, this))
        {
            return;
        }

        var locked = WindowLock.IsLocked(this);
        if (locked)
        {
            // Was jetzt noch gedrückt ist, wird im Dialog losgelassen.
            _down.Clear();
        }

        if (_wasLocked && !locked && !_closed)
        {
            Dispatcher.UIThread.Post(RescueFocus, DispatcherPriority.Background);
        }

        _wasLocked = locked;
    }

    private void RescueFocus()
    {
        if (_closed || WindowLock.IsLocked(this) || !IsStranded(FocusManager?.GetFocusedElement()))
        {
            return;
        }

        // Darunter ist das Terminal ausgeblendet: Ob es den Fokus zurückerwartet, zählt dann nicht.
        if (_shell.IsSettingsOpen)
        {
            _settings.FocusFirst();
        }
        else if (!_pages.FocusShown() && Terminal is not { ExpectsFocus: true })
        {
            FocusFallback();
        }
    }

    // Der Fokus liegt bei niemandem – oder auf etwas, das nicht (mehr) zu sehen ist; dort tut keine Taste etwas.
    private static bool IsStranded(object? focused)
        => PageFocus.IsNobody(focused) || focused is Visual { IsEffectivelyVisible: false } || (focused is Visual visual && TopLevel.GetTopLevel(visual) is null);

    // --- Fokus ---

    private Zone? FocusedZone
        => Terminal is { HasTerminalFocus: true } || _workspace.HasNoteFocus ? Zone.Terminal
            : _workspace.HasSearchFocus ? Zone.Find
            : _sftp.IsKeyboardFocusWithin || _dual?.IsKeyboardFocusWithin == true ? Zone.Files
            : _snippets.IsKeyboardFocusWithin ? Zone.Snippets
            : _bottom.IsKeyboardFocusWithin ? Zone.Bottom
            : TitleBar.IsKeyboardFocusWithin ? Zone.Tabs
            : _home.IsKeyboardFocusWithin ? Zone.Home
            : _settings.IsKeyboardFocusWithin ? Zone.Settings
            : _pages.HasFocus ? Zone.Page
            : UpdateBar.IsKeyboardFocusWithin ? Zone.Update
            : null;

    /// <summary>Für den Selbsttest: die Bereiche, die F6 der Reihe nach erreicht.</summary>
    internal IReadOnlyList<string> PaneNames => [.. Zones().Select(zone => zone.ToString())];

    /// <summary>Für den Selbsttest: der Bereich, in dem der Fokus liegt; <c>null</c>, wenn in keinem.</summary>
    internal string? FocusedPane => FocusedZone?.ToString();

    private void MovePaneFocus(int delta)
    {
        switch (TabMoves.Next(Zones(), FocusedZone, delta, Zone.Terminal))
        {
            // Steht das Terminal in einem eigenen Fenster, steht hier, wo – mit den Knöpfen dorthin und zurück.
            case Zone.Terminal:
                if (!_workspace.FocusNote())
                {
                    Terminal?.FocusTerminal();
                }

                break;

            case Zone.Find:
                _workspace.FocusSearch();
                break;

            case Zone.Home:
                _home.FocusFirst();
                break;

            case Zone.Settings:
                _settings.FocusFirst();
                break;

            case Zone.Update:
                UpdateOpenButton.Focus(NavigationMethod.Directional);
                break;

            case Zone.Page:
                _pages.FocusShown();
                break;

            case Zone.Files:
                _ = _dual?.IsVisible == true ? _dual.FocusList() : _sftp.FocusList();
                break;

            case Zone.Snippets:
                _snippets.FocusSearch();
                break;

            case Zone.Bottom:
                _bottom.FocusTab();
                break;

            default:
                _tabs.FocusTabs();
                break;
        }
    }

    private List<Zone> Zones()
    {
        // „Nur mit dem Terminal“ gibt es keine Reiter, zu denen F6 führen könnte.
        List<Zone> zones = TitleBar.IsVisible ? [Zone.Tabs] : [];

        // Der Hinweis auf ein Update: sonst erreichte ihn die Tastatur nur über Umwege.
        if (UpdateBar.IsVisible)
        {
            zones.Add(Zone.Update);
        }

        if (_settings.IsVisible)
        {
            zones.Add(Zone.Settings);
        }
        else if (_pages.Shown is not null)
        {
            zones.Add(Zone.Page);
        }
        else
        {
            // Die Dateien nur, wenn es dort etwas gibt, das den Fokus nehmen kann.
            if ((_sftp.IsVisible && _shell.ActiveSession?.Files.IsAvailable == true) || _dual?.IsVisible == true)
            {
                zones.Add(Zone.Files);
            }

            if (_workspace.IsVisible)
            {
                zones.AddRange(_shell.Search.IsOpen ? [Zone.Find, Zone.Terminal] : [Zone.Terminal]);
            }
            else if (_home.IsVisible)
            {
                zones.Add(Zone.Home);
            }

            if (_snippets.IsVisible)
            {
                zones.Add(Zone.Snippets);
            }

            if (_bottom.IsVisible)
            {
                zones.Add(Zone.Bottom);
            }
        }

        return zones.Count > 0 ? zones : [Zone.Tabs];
    }

    // Ein Klick in die Titelleiste oder auf eine leere Fläche nimmt niemandem den Fokus: Wer einen Reiter oder ein Menü anklickt,
    // tippt danach weiter, wo er war – oder im Terminal, das er damit geholt hat. Ein Feld dort nimmt ihn.
    private void OnGettingFocus(object? sender, FocusChangingEventArgs e)
    {
        if (e.NavigationMethod == NavigationMethod.Pointer && e.NewFocusedElement is Visual visual
            && (ReferenceEquals(visual, this)
                || (TitleBar.IsVisualAncestorOf(visual) && visual.FindAncestorOfType<TextBox>(includeSelf: true) is null)))
        {
            e.TryCancel();
        }
    }

    // Der Titel folgt dem aktiven Tab und dem Namen, den der Benutzer ihm gibt.
    private void ShowTitle()
    {
        if (!ReferenceEquals(_titled, _shell.ActiveSession))
        {
            _titled?.PropertyChanged -= OnSessionChanged;
            _titled = _shell.ActiveSession;
            _titled?.PropertyChanged += OnSessionChanged;
        }

        Title = WindowTitle.Of(_shell);
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionViewModel.CustomTitle) or nameof(SessionViewModel.IsTitleFromServer))
        {
            Title = WindowTitle.Of(_shell);
        }
    }

    /// <summary>
    /// Der Desktop zeichnet seine Leiste über das Fenster, gleich was es wünscht (sway, <see cref="Interop.Sway.IsDesktop"/>): Dann gilt
    /// die Leiste des Systems, ohne dass es in den Einstellungen steht – sonst stünden die Knöpfe zweimal da.
    /// </summary>
    internal bool DesktopDrawsBar
    {
        get;
        set
        {
            field = value;
            _settings.DesktopDrawsBar = value;
            ApplyFrame();
        }
    }

    // Ohne Leiste und Rahmen des Systems zeichnet die App beides selbst. Ein maximiertes Fenster hat weder Rand noch Griffe:
    // Maximiert lägen sie am Rand des Bildschirms unter der Maus, die dort hin will.
    private void ApplyFrame()
    {
        var system = _shell.SystemTitleBar || DesktopDrawsBar;
        TitleBar.CanChooseSystem = !DesktopDrawsBar;
        var maximized = Maximizing.IsMaximized;
        var framed = !system && !maximized && WindowState != WindowState.FullScreen;
        WindowDecorations = system ? WindowDecorations.Full : WindowDecorations.None;
        TitleBar.IsSystem = system;
        TitleBar.IsMaximized = maximized;
        Grips.IsVisible = framed;
        Edge.BorderThickness = new Thickness(framed ? 1 : 0);
    }

    // Gemerkt wird in Pixeln des Bildschirms, wie unter Windows; Avalonia rechnet Größen in seinen Einheiten.
    private void RestorePlace()
    {
        var settings = _shell.Settings;
        _wasMaximized = settings.WindowMaximized;
        var screen = settings is { WindowX: { } x, WindowY: { } y }
            ? Nearest(new PixelPoint(x + (settings.WindowWidth / 2), y + (settings.WindowHeight / 2)))
            : Screens.Primary ?? Screens.All.FirstOrDefault();
        var work = screen?.WorkingArea;
        var place = InitialPlace(settings, work is { } area ? new WindowBounds(area.X, area.Y, area.Width, area.Height) : null);
        if (work is not null && settings is { WindowX: not null, WindowY: not null })
        {
            Position = new PixelPoint(place.X, place.Y);
        }

        var scaling = screen?.Scaling is > 0 and var factor ? factor : RenderScaling;
        SetMinimum(work is not { } size ? PreferredMinimum : size.Size.ToSize(scaling));
        Width = place.Width / scaling;
        Height = place.Height / scaling;
    }

    /// <summary>
    /// Startgröße und -platz aus den Einstellungen. Ohne gemerkten Platz wird die Vorgabe auf die Arbeitsfläche begrenzt –
    /// sonst ließe <see cref="WindowPlacement.Fit"/> sie bei <c>work.Y == 0</c> ungekürzt, weil (0, 0) in der Arbeitsfläche liegt.
    /// </summary>
    internal static WindowBounds InitialPlace(AppSettings settings, WindowBounds? work)
    {
        if (settings is { WindowX: { } x, WindowY: { } y })
        {
            var saved = new WindowBounds(x, y, settings.WindowWidth, settings.WindowHeight);
            return work is { } area ? WindowPlacement.Fit(saved, area) : saved;
        }

        if (work is { } areaWithoutPlace)
        {
            return new WindowBounds(
                areaWithoutPlace.X,
                areaWithoutPlace.Y,
                Math.Min(settings.WindowWidth, areaWithoutPlace.Width),
                Math.Min(settings.WindowHeight, areaWithoutPlace.Height));
        }

        return new WindowBounds(0, 0, settings.WindowWidth, settings.WindowHeight);
    }

    private Screen? Nearest(PixelPoint point) => Screens.ScreenFromPoint(point) ?? Screens.Primary ?? Screens.All.FirstOrDefault();

    private Size? AvailableClientSize()
    {
        if (AvailableArea is { } measure)
        {
            return measure();
        }

        if (PlatformImpl is null || (Screens.ScreenFromWindow(this) ?? Nearest(Position)) is not { } screen)
        {
            return null;
        }

        var scaling = RenderScaling > 0 ? RenderScaling : 1;
        var work = screen.WorkingArea.Size.ToSize(scaling);
        var frame = (FrameSize ?? ClientSize) - ClientSize;
        return new Size(Math.Max(1, work.Width - Math.Max(0, frame.Width)), Math.Max(1, work.Height - Math.Max(0, frame.Height)));
    }

    private void OnMinimumAreaChanged(object? sender, EventArgs e) => UpdateMinimum();

    private void UpdateMinimum() => SetMinimum(AvailableClientSize() ?? PreferredMinimum);

    private void SetMinimum(Size available)
    {
        // Nur so weit verkleinern, wie die verfügbare Fläche es verlangt (abgerundet auf ganze DIPs, damit Pixel-Rundung
        // sie nicht überschreitet); wächst die Fläche wieder, gilt wieder das volle Maß.
        MinWidth = Math.Min(PreferredMinimum.Width, Math.Max(1, Math.Floor(available.Width)));
        MinHeight = Math.Min(PreferredMinimum.Height, Math.Max(1, Math.Floor(available.Height)));
    }

    /// <summary>Ob noch gewartet wird, bis das Fenster zur Ruhe kommt.</summary>
    internal bool IsSettling => _settle.IsEnabled;

    /// <summary>Das Fenster ist zur Ruhe gekommen.</summary>
    internal void Rest()
    {
        _settle.Stop();
        if (!_restoreAtRest)
        {
            // In die Einstellungen, nicht erst beim Schließen: Gespeichert werden sie, sobald sie sich ändern (SettingsSaver). Was
            // ein unsichtbares Fenster meldet, ist kein Platz.
            if (IsVisible)
            {
                RememberPlace();
            }

            return;
        }

        // Der Platz wird hier nicht gemerkt: Beim Öffnen meldet Avalonia unter X11 manchmal 0/0, und der gemerkte ist besser.
        // Wer schneller war (minimiert, bildschirmfüllend, selbst maximiert), behält es.
        _restoreAtRest = false;
        if (WindowState == WindowState.Normal)
        {
            Maximizing.Maximize();
        }
    }

    private void PlaceMoved()
    {
        _settle.Stop();
        _settle.Start();
    }

    private void NotePlace()
    {
        if (Shape == WindowShape.Normal && IsVisible)
        {
            _normal = Maximizing.Bounds();
        }
    }

    // Was das Fenster ist, nicht was verlangt wurde.
    private WindowShape Shape => WindowState switch
    {
        WindowState.Minimized => WindowShape.Minimized,
        WindowState.FullScreen => WindowShape.FullScreen,
        WindowState.Maximized when Maximizing.IsMaximized => WindowShape.Maximized,
        _ => WindowShape.Normal,
    };

    private void RememberPlace()
    {
        // Noch nicht wieder maximiert: Dann gilt weiter, was gemerkt ist.
        if (_restoreAtRest)
        {
            return;
        }

        NotePlace();
        WindowPlacement.Remember(_shell.Settings, _normal, Shape);
    }
}
