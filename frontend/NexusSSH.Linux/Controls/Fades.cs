using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Bereiche und Startseite erscheinen weich statt hart, wenn es eingestellt ist (<see cref="Core.ViewModels.ShellViewModel.Animations"/>) –
/// wie <c>Ui.FadeIn</c> unter Windows: Bei jedem Wechsel von unsichtbar nach sichtbar 160 ms von durchsichtig zu deckend. Die Deckkraft
/// gehört danach wieder dem Bereich; abgeschaltet gilt es ab dem nächsten Einblenden. Das Terminal blendet nicht: Seine Seite zeichnet
/// WebKit, und jede Taste, die in der Zeit käme, sähe man sonst nicht.
/// </summary>
internal static class Fades
{
    /// <summary>So lange dauert das Einblenden.</summary>
    internal static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(160);

    /// <summary>In diesem Takt rückt die Deckkraft vor.</summary>
    internal static readonly TimeSpan Step = TimeSpan.FromMilliseconds(16);

    /// <summary>Spätestens nach dieser Zeit ist der Bereich wieder ganz deckend, auch wenn Ticks ausfallen.</summary>
    internal static readonly TimeSpan Fallback = Duration + TimeSpan.FromMilliseconds(80);

    /// <summary>Blendet <paramref name="panes"/> künftig ein, sobald sie sichtbar werden und <paramref name="enabled"/> es erlaubt.</summary>
    public static IDisposable Watch(Func<bool> enabled, params Control[] panes)
        => Watch(enabled, TimeProvider.System, panes);

    /// <summary>Blendet <paramref name="panes"/> künftig ein und misst die verstrichene Zeit mit <paramref name="time"/>.</summary>
    public static IDisposable Watch(Func<bool> enabled, TimeProvider time, params Control[] panes)
    {
        var watches = new PaneFade[panes.Length];
        for (var i = 0; i < panes.Length; i++)
        {
            watches[i] = new PaneFade(panes[i], enabled, time);
        }

        return new WatchGroup(watches);
    }

    private sealed class WatchGroup(PaneFade[] watches) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var watch in watches)
            {
                watch.Dispose();
            }
        }
    }

    // Eigener Zeitgeber statt Avalonia-Animationsuhr: Deren Uhr rückt unter Headless nicht verlässlich vor und ließ Bereiche auch auf
    // echten Desktops unter Last nach dem Öffnen unsichtbar stehen.
    private sealed class PaneFade : IDisposable
    {
        private readonly Control _pane;
        private readonly Func<bool> _enabled;
        private readonly TimeProvider _time;
        private DispatcherTimer? _timer;
        private ITimer? _deadline;
        private long _startedAt;
        private int _generation;
        private bool _active;
        private bool _disposed;

        public PaneFade(Control pane, Func<bool> enabled, TimeProvider time)
        {
            (_pane, _enabled, _time) = (pane, enabled, time);
            // Der Bereich hält seine Handler selbst: Nichts Statisches hält ihn fest.
            _pane.PropertyChanged += OnPropertyChanged;
            _pane.DetachedFromVisualTree += OnDetached;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pane.PropertyChanged -= OnPropertyChanged;
            _pane.DetachedFromVisualTree -= OnDetached;
            Stop(clearOpacity: true);
        }

        private void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != Visual.IsVisibleProperty)
            {
                return;
            }

            if (e.NewValue is true && _enabled())
            {
                Start();
            }
            else
            {
                Stop(clearOpacity: true);
            }
        }

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Stop(clearOpacity: true);

        private void Start()
        {
            Stop(clearOpacity: false);
            var generation = ++_generation;
            _startedAt = _time.GetTimestamp();
            _active = true;
            _pane.Opacity = 0;

            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = Step };
            _timer.Tick += OnTick;
            _timer.Start();

            _deadline = _time.CreateTimer(OnDeadline, generation, Fallback, Timeout.InfiniteTimeSpan);
        }

        private void OnTick(object? sender, EventArgs e)
        {
            if (!_active)
            {
                return;
            }

            var elapsed = _time.GetElapsedTime(_startedAt);
            if (elapsed >= Duration)
            {
                Stop(clearOpacity: true);
                return;
            }

            var opacity = elapsed <= TimeSpan.Zero ? 0d : Math.Clamp(elapsed.TotalMilliseconds / Duration.TotalMilliseconds, 0d, 1d);
            if (_pane.Opacity != opacity)
            {
                _pane.Opacity = opacity;
            }
        }

        private void OnDeadline(object? state)
        {
            if (state is not int generation)
            {
                return;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                FinishIfDue(generation);
                return;
            }

            try
            {
                Dispatcher.UIThread.Post(() => FinishIfDue(generation), DispatcherPriority.Send);
            }
            catch (Exception exception) when (exception is NullReferenceException or ObjectDisposedException or InvalidOperationException)
            {
                // Nach dem Ende der App (oder einer Headless-Sitzung im Test) gibt es keinen Dispatcher mehr.
            }
        }

        private void FinishIfDue(int generation)
        {
            if (!_active || generation != _generation)
            {
                return;
            }

            if (_time.GetElapsedTime(_startedAt) >= Duration)
            {
                Stop(clearOpacity: true);
            }
        }

        private void Stop(bool clearOpacity)
        {
            var wasActive = _active;
            _active = false;
            _generation++;

            if (_timer is not null)
            {
                _timer.Stop();
                _timer.Tick -= OnTick;
                _timer = null;
            }

            if (_deadline is not null)
            {
                _deadline.Dispose();
                _deadline = null;
            }

            if (clearOpacity && wasActive)
            {
                _pane.ClearValue(Visual.OpacityProperty);
            }
        }
    }
}
