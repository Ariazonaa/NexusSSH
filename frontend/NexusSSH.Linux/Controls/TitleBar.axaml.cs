using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using NexusSSH.Core.Localization;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Die eigene Titelleiste eines Fensters. Sie bedient das Fenster, in dem sie liegt, und kennt sonst nichts von der App:
/// Wer die Leiste des Systems will, erfährt das Fenster über <see cref="SystemToggled"/>.
/// </summary>
public sealed partial class TitleBar : UserControl
{
    /// <summary>„Start“ und die Reiter.</summary>
    public static readonly StyledProperty<object?> TabsProperty = AvaloniaProperty.Register<TitleBar, object?>(nameof(Tabs));

    /// <summary>Die Knöpfe der Bereiche, links von denen des Fensters.</summary>
    public static readonly StyledProperty<object?> ActionsProperty = AvaloniaProperty.Register<TitleBar, object?>(nameof(Actions));

    /// <summary>Die Befehlspalette, zwischen den Reitern und den Knöpfen.</summary>
    public static readonly StyledProperty<object?> PaletteProperty = AvaloniaProperty.Register<TitleBar, object?>(nameof(Palette));

    // So weit muss die Maus gezogen werden, bis das Fenster folgt: Schon mit dem Drücken übernähme der Fenstermanager die
    // Maus, und der zweite Klick eines Doppelklicks käme nie an.
    private const double DragDistance = 4;

    private PointerPressedEventArgs? _pressed;
    private Window? _window;

    public TitleBar()
    {
        InitializeComponent();
        MinimizeButton.Click += (_, _) => Minimize();
        MaximizeButton.Click += (_, _) => MaximizeToggled?.Invoke();
        CloseButton.Click += (_, _) => _window?.Close();
        MinimizeItem.Click += (_, _) => Minimize();
        MaximizeItem.Click += (_, _) => MaximizeToggled?.Invoke();
        CloseItem.Click += (_, _) => _window?.Close();
        SystemItem.Click += (_, _) => SystemToggled?.Invoke();
        Bar.PointerPressed += OnPressed;
        Bar.PointerMoved += OnMoved;
        Bar.PointerReleased += (_, _) => _pressed = null;
        Bar.PointerCaptureLost += (_, _) => _pressed = null;
    }

    public object? Tabs
    {
        get => GetValue(TabsProperty);
        set => SetValue(TabsProperty, value);
    }

    public object? Actions
    {
        get => GetValue(ActionsProperty);
        set => SetValue(ActionsProperty, value);
    }

    public object? Palette
    {
        get => GetValue(PaletteProperty);
        set => SetValue(PaletteProperty, value);
    }

    /// <summary>Zeichnet der Fenstermanager die Leiste, hat diese hier keine Knöpfe und zieht das Fenster nicht.</summary>
    public bool IsSystem
    {
        get => !Buttons.IsVisible;
        set
        {
            Buttons.IsVisible = !value;
            SystemItem.IsChecked = value;
        }
    }

    /// <summary>Ob sich die Leiste des Systems im Menü wählen lässt; sonst zeichnet sie der Desktop ohnehin.</summary>
    public bool CanChooseSystem
    {
        get => SystemItem.IsEnabled;
        set => SystemItem.IsEnabled = value;
    }

    /// <summary>
    /// Ob das Fenster maximiert ist. Das sagt das Fenster: Ob es geschah, sieht die Leiste nicht, und was verlangt wurde,
    /// zählt nicht.
    /// </summary>
    public bool IsMaximized
    {
        get => RestoreIcon.IsVisible;
        set
        {
            var name = value ? L.Get("WindowRestore") : L.Get("WindowMaximize");
            AutomationProperties.SetName(MaximizeButton, name);
            ToolTip.SetTip(MaximizeButton, name);
            MaximizeItem.Header = name;
            MaximizeIcon.IsVisible = !value;
            RestoreIcon.IsVisible = value;
        }
    }

    /// <summary>„Titelleiste des Systems“ im Menü der Leiste wurde umgelegt.</summary>
    public event Action? SystemToggled;

    /// <summary>Knopf, Menü oder Doppelklick: maximieren, oder zurück.</summary>
    public event Action? MaximizeToggled;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _window = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void Minimize()
    {
        if (_window is { } window)
        {
            window.WindowState = WindowState.Minimized;
        }
    }

    // Reiter und Knöpfe melden einen Druck als erledigt; was hier ankommt, traf die leere Leiste.
    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = null;
        if (IsSystem || !e.GetCurrentPoint(Bar).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            MaximizeToggled?.Invoke();
        }
        else
        {
            _pressed = e;
        }
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed is not { } pressed)
        {
            return;
        }

        var way = e.GetPosition(Bar) - pressed.GetPosition(Bar);
        if (Math.Abs(way.X) >= DragDistance || Math.Abs(way.Y) >= DragDistance)
        {
            _pressed = null;
            _window?.BeginMoveDrag(pressed);
        }
    }
}
