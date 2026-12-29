using Avalonia;
using Avalonia.Threading;
using NexusSSH.Core.Services;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Wayland.Remember();
        var places = AppPlaces.Default;

        // Legt beim ersten Eintrag selbst den Datenordner an, nur für den Benutzer – auch, wenn vorher nichts lief.
        var log = new AppLog(places.LogFile);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception)
            {
                log.Write(exception);
            }
        };
        Gtk.Failed += log.Write;
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.Write(e.Exception);
            e.SetObserved();
        };

        if (StartOptions.Parse(args) is not { } options)
        {
            return 0;
        }

        // Ein Selbsttest legt Profile an und merkt sich Host-Schlüssel: nie in den Daten des Benutzers. Er endet, bevor er etwas anlegt.
        // Auch sein Arbeitsordner liegt in seinem Datenordner, nicht im Cache des Benutzers.
        if (options.MissingFolder(Environment.GetEnvironmentVariable) is { } missing)
        {
            // Für den, der ihn von Hand startet; ein Schalter für Prüfläufe, deshalb ohne Übersetzung.
            Console.Error.WriteLine($"nexusssh: the self test needs {missing} (a folder of its own)");
            return SelfTest.Failed;
        }

        if (options.Unattended)
        {
            places = places with { WorkRoot = Path.Combine(places.Root, "self-test", "work") };
        }

        var start = new AppStart(places, options, log) { StartupToken = StartupNotice.Take() };
        start.Prepare();

        // Je Datenordner eine App. Nach der Sprache (eine Meldung spricht sie schon) und vor Oberfläche und Kern: Läuft schon eine, bekommt
        // sie die Argumente dieses Starts, und er endet hier – sonst liefe der Kern ein zweites Mal, und zwei Apps verwürfen sich gegenseitig
        // Einstellungen, Profile und die Spuren der Transfers.
        if (start.HandOver(args))
        {
            return 0;
        }

        // Vor Avalonia und GTK: Beide lesen Schriften, und dabei kann das HarfBuzz des Systems dazukommen.
        OwnHarfBuzz.Load(AppContext.BaseDirectory);

        // Bis die Plattform eingerichtet ist, bekommt Xlib eine leere Compose-Tabelle, wenn Avalonia ibus fragen wird (AvaloniaIme).
        using var compose = AvaloniaIme.QuietCompose(Environment.GetEnvironmentVariable);
        try
        {
            UseUiContext();
            return AppBuilder.Configure(() => new App(start))
                .UsePlatformDetect()
                .With(PlatformOptions())
                .AfterPlatformServicesSetup(_ => compose.Dispose())
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception exception)
        {
            // Schon der Aufbau des Fensters scheiterte (kein Bildschirm, keine Schrift): Das Terminal, aus dem die App
            // gestartet wurde, soll es auch sagen.
            log.Write(exception);
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    /// <summary>
    /// Vor dem Aufbau der Oberfläche, damit eine Sprachausgabe sie findet: Avalonia 12.1 verbindet sich beim Einrichten von
    /// X11 nebenher mit dem Bus für Barrierefreiheit (AT-SPI) und meldet danach die Fenster, die es schon gibt. Ohne einen
    /// Kontext an diesem Thread läuft das auf einem anderen weiter, darf dort die Fenster nicht anfassen und lässt sie still
    /// aus – wenn das Fenster vor der Verbindung da ist, und das ist es in der ausgelieferten Fassung immer.
    /// <c>tools/start-test-linux.sh</c> sieht am laufenden Programm nach.
    /// </summary>
    internal static void UseUiContext() => AvaloniaSynchronizationContext.InstallIfNeeded();

    /// <summary>
    /// X11: die Eingabemethode über D-Bus (ibus, fcitx) für alle Sprachen – tote Tasten gehen dabei nicht verloren
    /// (<see cref="AvaloniaIme"/>). Dateien wählt Avalonia nur über GTK – das Portal fragt <c>FilePicks</c> selbst, mit Frist, und
    /// weicht dann hierauf aus.
    /// </summary>
    internal static X11PlatformOptions PlatformOptions() => new()
    {
        EnableIme = true,
        UseDBusFilePicker = false,
    };
}
