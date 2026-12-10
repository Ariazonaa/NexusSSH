using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using NexusSSH.Core.Services;

namespace NexusSSH.Linux.Dialogs;

/// <summary>
/// Ein Dialog der App. Sein Titel ist immer ein fester Satz der App, nie Text eines Servers: Der Titel eines Fensters steht auch
/// in der Leiste des Desktops und steuert Fensterregeln. Geht er ohne Antwort zu, gilt die sichere.
/// </summary>
public abstract class AppDialog : Window
{
    // Höher wird keiner. Auf einem Bildschirm von 1080 Punkten bei 150 % ist das, was neben Leiste und Titel bleibt.
    private const double Tallest = 640;

    private readonly HashSet<Key> _down = [];
    private InputPause? _pause;

    protected AppDialog()
    {
        (CanResize, CanMaximize, CanMinimize) = (false, false, false);
        SizeToContent = SizeToContent.WidthAndHeight;
        MaxHeight = Tallest;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Activated += (_, _) => _pause?.Restart();
        Deactivated += (_, _) => _down.Clear();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, Swallow, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, Swallow, RoutingStrategies.Tunnel);
    }

    private object? _answer;

    /// <summary>Nicht er ging zu, sondern das Fenster unter ihm.</summary>
    internal bool LostOwner { get; private set; }

    /// <summary>
    /// Er geht gleich zu, sein Fenster gibt es noch. Kommt auch, wenn das Fenster darunter schließen soll und es dann doch nicht tut.
    /// </summary>
    internal event Action? Leaving;

    protected override Type StyleKeyOverride => typeof(Window);

    /// <summary>Er ging von selbst auf: Die ersten Tasten und Klicks gelten nicht ihm (<see cref="InputPause"/>).</summary>
    internal void Pause(TimeProvider time) => _pause = new InputPause(time);

    /// <summary>Höher wird er nicht, auch nicht auf einem kleinen Bildschirm: Dann rollt sein Inhalt.</summary>
    internal void FitTo(double height) => MaxHeight = Math.Min(Tallest, height);

    /// <summary>Wohin der Fokus gehört, wenn er aufgeht. Nie auf einen Knopf, der etwas Gefährliches tut.</summary>
    protected abstract InputElement? First { get; }

    /// <summary>Was eingegeben wurde, wird hier nicht länger gebraucht.</summary>
    protected virtual void Forget()
    {
    }

    protected void Finish(object? answer)
    {
        _answer = answer;
        Close();
    }

    /// <summary>Die Antwort, einmal: Danach hält der Dialog sie nicht mehr fest. <c>null</c>, wenn keine gegeben wurde.</summary>
    internal object? TakeAnswer()
    {
        var answer = _answer;
        _answer = null;
        return answer;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        First?.Focus();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // Kommt auch, wenn das Fenster darunter dann doch offen bleibt; beim nächsten Mal gilt, was dann gesagt wird.
        LostOwner = e.CloseReason == WindowCloseReason.OwnerWindowClosing;
        if (!e.Cancel)
        {
            Leaving?.Invoke();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Forget();
        base.OnClosed(e);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        Swallow(sender, e);
        if (!e.Handled)
        {
            _down.Add(e.Key);
        }
    }

    // Ein Knopf gilt als gedrückt, wenn die Leertaste losgelassen wird – auch eine, die vor dem Dialog gedrückt wurde.
    private void OnKeyUp(object? sender, KeyEventArgs e) => e.Handled |= !_down.Remove(e.Key);

    private void Swallow(object? sender, RoutedEventArgs e) => e.Handled |= _pause?.Swallows(e is KeyEventArgs key && key.RoutedEvent == KeyDownEvent ? (int)key.Key : null) == true;
}
