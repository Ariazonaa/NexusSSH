using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;
using NexusSSH.Linux.Interop;
using NexusSSH.Linux.Themes;

namespace NexusSSH.Linux;

/// <summary>Verdrahtung der Oberfläche: Aussehen, Kern, Hauptfenster. Den Start selbst ordnet <see cref="AppStart"/>.</summary>
public sealed partial class App : Application
{
    private readonly AppStart? _start;

    /// <summary>Ohne Start: für die Tests, die ihre Fenster selbst aufmachen.</summary>
    public App()
    {
    }

    internal App(AppStart start) => _start = start;

    /// <summary>Zustand des Hauptfensters.</summary>
    public static ShellViewModel Shell { get; private set; } = null!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && _start is { } start)
        {
            // Wie unter Windows: eine unerwartete Ausnahme steht im Protokoll und beendet die App nicht.
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                start.Log.Write(e.Exception);
                e.Handled = true;
            };
            AppThemes.Follow(this, start.Settings);

            // Vor dem ersten Fenster, wie unter Windows: Ein Wechsel wirkt ab dem nächsten Start.
            Density.Apply(this, start.Settings.Compact);
            Open(desktop, start);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Das Fenster ist zu. Gleich was dabei schiefgeht, danach endet die App: Ohne Fenster sähe niemand, dass sie noch lebt.</summary>
    internal static async Task EndAsync(Action close, Func<Task> settle, Action<Exception> log, Action shutdown)
    {
        // Bewusst jede Ausnahme, und das eine hängt nicht am anderen: Die App endet hier.
        try
        {
            try
            {
                close();
            }
            catch (Exception exception)
            {
                log(exception);
            }

            await settle();
        }
        catch (Exception exception)
        {
            log(exception);
        }
        finally
        {
            shutdown();
        }
    }

    /// <summary>
    /// Die Startanzeige des Desktops (Sanduhr, Eintrag in der Leiste) endet, sobald <paramref name="window"/> steht – das Hauptfenster
    /// oder die Meldung, die an seiner Stelle kommt (läuft schon, Kern fehlt).
    /// </summary>
    internal static void EndsStartup(Window window, string? token, Action<Window, string> ended)
    {
        if (token is not null)
        {
            window.Opened += (_, _) => ended(window, token);
        }
    }

    private static void Open(IClassicDesktopStyleApplicationLifetime desktop, AppStart start)
    {
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var x11 = X11Windows.Connect();
        Action<Window, string> ended = (window, token) => x11?.Started(window, token, show: false);
        if (start.AlreadyRunning)
        {
            // Eine andere App hat den Datenordner, antwortet aber nicht und gibt ihn nicht frei: Das sagen, statt eine zweite daneben
            // zu öffnen.
            desktop.MainWindow = new MessageDialog("NexusSSH", L.Get("AlreadyRunning"), confirm: null);
            desktop.MainWindow.Closed += (_, _) => desktop.Shutdown(1);
            EndsStartup(desktop.MainWindow, start.StartupToken, ended);
            return;
        }

        // Im Selbsttest ist schon eine Klage über eine Bindung ein Fund; zugehört wird, bevor die erste Ansicht entsteht.
        var unattended = start.Options.Unattended;
        var bindings = new BindingErrors();
        if (unattended)
        {
            Avalonia.Logging.Logger.Sink = bindings;
        }

        var dispatcher = new UiDispatcher();
        var front = new DesktopFront(x11 is not null ? x11 : new PlainWindows());
        var dialogs = new DialogService(front);
        try
        {
            // Im Selbsttest mit Verbindung antwortet niemand auf Dialoge: Vertraut wird allein dem Testserver, wie unter Windows.
            Shell = start.Open(dispatcher, start.Options.LivePort is { } port ? new SelfTestPrompts(port) : dialogs);
        }
        catch (Exception exception) when (exception is InvalidOperationException or DllNotFoundException)
        {
            // Ohne Kern gibt es nichts zu tun; Beispieldaten unterzuschieben wäre irreführend.
            start.Log.Write(exception);
            desktop.MainWindow = new MessageDialog("NexusSSH", L.Get("CoreStartFailed", exception.Message), confirm: null);
            desktop.MainWindow.Closed += (_, _) => desktop.Shutdown(1);
            EndsStartup(desktop.MainWindow, start.StartupToken, ended);
            return;
        }

        dialogs.NotKept = Shell.SecretsNotKept;
        Shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.SecretsNotKept))
            {
                dialogs.NotKept = Shell.SecretsNotKept;
            }
        };
        var window = new MainWindow(Shell, start.Notices, start.Log, dialogs)
        {
            ShowActivated = !start.Options.NoActivate,
            DesktopDrawsBar = Sway.IsDesktop(Environment.GetEnvironmentVariable),
            IsDemo = start.Options.Demo,
            GoesFullScreen = !start.Options.NoActivate,
        };

        // Eigene Fenster der Terminals: Mit --no-activate und im Selbsttest nimmt keines den Fokus, und im Selbsttest merkt sich keine
        // Sitzung, wo ihres stand.
        (window.Windows.Quiet, window.Windows.Remember) = (start.Options.NoActivate || unattended, !unattended);

        // Mit dem Fenster endet die App (ShutdownMode oben), aber erst, wenn von der Terminal-Seite nichts mehr kommt. Der Selbsttest
        // endet mit seinem Ergebnis – mit 3, wenn beim Beenden noch etwas ins Protokoll kam oder er vorher endete (SelfTest.EndCode).
        int? result = null;
        window.Closed += (_, _) => _ = EndAsync(
            () =>
            {
                // Was noch fragt, bekommt die sichere Antwort, bevor die Sitzungen enden.
                dialogs.End();
                start.Close();
            },
            LastMessages.WaitAsync,
            start.Log.Write,
            () =>
            {
                var code = SelfTest.EndCode(unattended, result, start.Log.Count);
                if (unattended)
                {
                    SelfTest.TellTrail(start.Log, code);
                }

                desktop.Shutdown(code);
            });
        if (!start.Options.NoActivate)
        {
            window.Opened += (_, _) => window.RestoreMaximized();
        }

        desktop.MainWindow = window;

        // Verbunden wird, sobald ein Terminal zu sehen ist; die übrigen Tabs des Bildes, sobald das Fenster steht. Ebenso erst dann das
        // Ziel dieses Starts – nach der Rückfrage.
        var started = start.OpenTabs();

        // Nach einem Update einmal, was neu ist; und ob es eine neuere Version gibt.
        _ = start.GreetAsync();

        // Von jetzt an steht in den Einstellungen, was sich ändert – auch wenn die App nicht über ihr Ende kommt.
        start.KeepSaving(dispatcher);

        // KI-Programme erreichen die App über ihren Socket – nur, solange die Einstellung an ist.
        if (OperatingSystem.IsLinux())
        {
            start.WatchMcp();
        }

        // Was die App startet (Browser, Editor), bekommt WAYLAND_DISPLAY zurück, sobald GTK läuft – vor jedem Dateidialog.
        if (x11 is not null)
        {
            _ = Wayland.SettleAsync();
        }

        window.Opened += (_, _) =>
        {
            foreach (var session in started)
            {
                session.Start();
            }

            if (start.Launch is { } launch)
            {
                _ = OpenLaunchAsync(launch, start.Log);
            }
        };
        EndsStartup(window, start.StartupToken, ended);

        // Hinweise, Töne und die Glocke. Mit Beispieldaten und im Selbsttest nur die Glocke, wie unter Windows: Deren Transfers laufen von
        // selbst und meldeten sich.
        var notifications = new Notifications(new DesktopNotifications(), text => Shell.Log(text));
        var sounds = new Sounds(new Canberra());
        window.Attend(new DesktopAttention(front, window, notifications.ShowAsync, sounds.Play), notifyAndSound: !start.Options.Demo && !unattended);

        if (OperatingSystem.IsLinux())
        {
            Listen(window, front, x11, start);
        }

        _ = start.CheckDataFolderAsync(dispatcher);
        if (unattended)
        {
            SelfTest.Begin(window, Shell, dialogs, start, bindings, code => result = code);
        }
    }

    // Solange die App läuft: Ginge eine an die Speicherbereinigung, gälte das Signal wieder wie ohne sie.
    private static readonly List<PosixSignalRegistration> Signals = [];

    [SupportedOSPlatform("linux")]
    private static void Listen(MainWindow window, DesktopFront front, X11Windows? x11, AppStart start)
    {
        // Ein zweiter Start mit diesem Datenordner: Nach vorn nur so weit, wie das System es erlaubt – den Fokus nimmt sich die App nicht,
        // sie bittet um Aufmerksamkeit wie bei einer Rückfrage. Ein Ziel verbindet erst nach der Rückfrage.
        window.Activated += (_, _) => front.Attention(window, false);
        start.Socket?.Listen(
            request =>
            {
                if (!window.IsActive)
                {
                    front.Attention(window, true);
                }

                if (request is not null)
                {
                    _ = OpenLaunchAsync(request, start.Log);
                }
            },
            action => Dispatcher.UIThread.Post(action),

            // Seine Startanzeige endet hier; nach vorn nur, wenn der Fenstermanager es mit der Zeit des Klicks erlaubt.
            token => x11?.Started(window, token, show: true));

        // Beenden von außen – SIGTERM (Abmelden, kill), SIGINT (Strg+C im Terminal), SIGHUP (das Terminal geht zu): ohne Frage, die
        // niemand mehr sähe, und wie nach dem X mit gespeicherten Einstellungen. Ohne das endete der Prozess sofort. Nur das erste: Ein
        // zweites beendet ihn sofort (EndSignals).
        var signals = new EndSignals();
        foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
        {
            Signals.Add(PosixSignalRegistration.Create(signal, context =>
            {
                if (signals.Catch())
                {
                    context.Cancel = true;
                    Dispatcher.UIThread.Post(window.EndNow);
                }
            }));
        }
    }

    private static async Task OpenLaunchAsync(LaunchRequest request, AppLog log)
    {
        try
        {
            await Shell.OpenLaunchAsync(request);
        }
        catch (Exception exception)
        {
            // Bewusst jede Ausnahme: Ein Start von außen soll die App nicht beenden.
            log.Write(exception);
        }
    }

    private sealed class UiDispatcher : IUiDispatcher
    {
        public void Post(Action action)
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
    }
}
