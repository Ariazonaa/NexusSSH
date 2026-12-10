using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using NexusSSH.Core.Settings;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Maximiert ein Fenster und sieht nach, ob es geschah. Avalonia hält ein Fenster für maximiert, sobald die App es verlangt;
/// der Fenstermanager kann es aber übergehen (sway bei einem schwebenden Fenster). Als maximiert gilt hier erst, was der
/// Fenstermanager bald danach wirklich getan hat (<see cref="WindowPlacement.WasMaximized"/>) – und was er von sich aus
/// meldet, solange es den Schirm füllt (<see cref="WindowPlacement.FillsMost"/>). Verlangt wird es erst, wenn das Fenster steht: Was danach kommt, soll die Antwort sein und nicht das Hinstellen.
/// </summary>
internal sealed class MaximizeWatch
{
    // So viel Zeit hat der Fenstermanager. Reichlich: Ein zu frühes Aufgeben nähme zurück, was gerade noch kommt.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);

    /// <summary>
    /// So lange kann die Antwort des Fenstermanagers kommen. Was später kommt, ist etwas anderes: Der Benutzer schiebt oder
    /// kachelt. Kürzer als die Geduld, reichlich für einen Rechner unter Last.
    /// </summary>
    internal static readonly TimeSpan Answer = TimeSpan.FromMilliseconds(700);

    private readonly Window _window;
    private readonly Action _changed;
    private readonly DispatcherTimer _timer;

    // Platz und Größe, als die App das Maximieren verlangte; null, solange nichts aussteht. Bis die Zeit um ist, zählt auch eine
    // Meldung des Fenstermanagers nicht als Beweis: sway meldet „maximiert“ und tut nichts.
    private WindowBounds? _asked;
    private TimeSpan _askedAt;

    // Was davon bis zum Ende der Antwortzeit zu sehen war.
    private WindowBounds? _seen;

    /// <param name="changed">Läuft, wenn sich <see cref="IsMaximized"/> geändert haben kann.</param>
    public MaximizeWatch(Window window, Action changed)
    {
        (_window, _changed) = (window, changed);
        _timer = new DispatcherTimer { Interval = Patience };
        _timer.Tick += (_, _) => Check();
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty)
            {
                Observe();
            }
        };
        window.Resized += (_, _) => Observe();
        window.PositionChanged += (_, _) => Observe();
        window.Closed += (_, _) => Forget();
    }

    /// <summary>Ob das Fenster wirklich maximiert ist.</summary>
    public bool IsMaximized => _window.WindowState == WindowState.Maximized && (_asked is null ? WindowPlacement.FillsMost(Bounds(), Screens()) : Happened(_asked));

    /// <summary>Die Uhr; die Tests stellen ihre eigene.</summary>
    internal Func<TimeSpan> Clock { get; set; } = () => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>Wie lange gewartet wird; <c>null</c>, wenn nichts aussteht.</summary>
    internal TimeSpan? Remaining => _timer.IsEnabled ? _timer.Interval : null;

    public void Toggle()
    {
        if (_window.WindowState == WindowState.Maximized)
        {
            Forget();
            _window.WindowState = WindowState.Normal;
        }
        else
        {
            Maximize();
        }
    }

    public void Maximize()
    {
        _asked = _seen = Bounds();
        _askedAt = Clock();
        _timer.Stop();
        _timer.Start();
        _window.WindowState = WindowState.Maximized;
    }

    /// <summary>Die Zeit ist um: Geschah nichts, ist das Fenster ein gewöhnliches. Sonst steht nichts mehr aus.</summary>
    internal void Check()
    {
        if (_asked is not { } asked)
        {
            _timer.Stop();
            return;
        }

        // Bildschirmfüllend oder minimiert ist nichts zu sehen: beim nächsten Mal wieder.
        if (_window.WindowState is WindowState.FullScreen or WindowState.Minimized)
        {
            return;
        }

        var happened = Happened(asked);
        Forget();
        if (_window.WindowState == WindowState.Maximized && !happened)
        {
            _window.WindowState = WindowState.Normal;
        }

        _changed();
    }

    private void Observe()
    {
        See();
        _changed();
    }

    // Bildschirmfüllend oder minimiert ist keine Antwort aufs Maximieren.
    private void See()
    {
        if (_asked is not null && Clock() - _askedAt <= Answer && _window.WindowState is (WindowState.Normal or WindowState.Maximized))
        {
            _seen = Bounds();
        }
    }

    private void Forget()
    {
        _asked = _seen = null;
        _timer.Stop();
    }

    private bool Happened(WindowBounds asked) => WindowPlacement.WasMaximized(asked, _seen ?? asked, Screens());

    private List<WindowBounds> Screens()
        => [.. _window.Screens.All.Select(screen => new WindowBounds(screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height))];

    /// <summary>Platz und Größe in Pixeln des Bildschirms.</summary>
    internal WindowBounds Bounds() => new(
        _window.Position.X,
        _window.Position.Y,
        (int)Math.Round(_window.ClientSize.Width * _window.RenderScaling),
        (int)Math.Round(_window.ClientSize.Height * _window.RenderScaling));
}
