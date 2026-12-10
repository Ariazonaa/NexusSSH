using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Die Reiter der Sitzungen, für eine Sprachausgabe eine Reiterliste. Welcher der aktive ist, sagt die Shell
/// (<see cref="Active"/>); was der Benutzer mit einem Reiter vorhat, sagt diese Liste weiter und ändert selbst nichts. Die
/// Pfeiltasten gehen von Reiter zu Reiter, ohne ihn zu wählen: Sonst verbände sich unterwegs jede Sitzung.
/// </summary>
public sealed class SessionTabs : ItemsControl
{
    // So weit muss die Maus ziehen, bis es kein Klick mehr ist.
    private const double DragDistance = 6;

    private SessionViewModel? _active;
    private SessionTab? _pressed;
    private Point _pressedAt;
    private SessionTab? _dragged;
    private int _dropAt = -1;
    private SessionViewModel? _refocus;
    private bool _numbering;

    /// <summary>Der Benutzer wählt diesen Reiter (Klick, Eingabetaste, Sprachausgabe).</summary>
    public event Action<SessionViewModel>? Chosen;

    /// <summary>
    /// Er will ihn schließen (× oder mittlere Taste). Mit der Tastatur geht es nur über die Befehle der App, wie unter Windows:
    /// Eine Taste auf dem Reiter träfe, endet er von selbst, den nächsten.
    /// </summary>
    public event Action<SessionViewModel>? CloseRequested;

    /// <summary>F2.</summary>
    public event Action<SessionViewModel>? RenameRequested;

    /// <summary>Er hat ihn an diese Stelle gezogen.</summary>
    public event Action<SessionViewModel, int>? Moved;

    /// <summary>Er will sein Menü: Rechtsklick oder die Taste dafür.</summary>
    public event Action<SessionViewModel, SessionTab, ContextRequestedEventArgs>? MenuRequested;

    /// <summary>Wo die Marke steht, während gezogen wird, in den Maßen dieser Liste; <c>null</c>: nirgends.</summary>
    public event Action<double?>? MarkMoved;

    /// <summary>
    /// Er hat ihn weit weg von der Leiste losgelassen (<see cref="TabMoves.IsFarFromStrip"/>) – sein Terminal will ein eigenes Fenster,
    /// dort, wo der Zeiger steht (Pixel des Bildschirms).
    /// </summary>
    public event Action<SessionViewModel, PixelPoint>? DroppedOutside;

    public SessionTabs()
    {
        Focusable = false;
        AddHandler(KeyDownEvent, OnKey);
        AddHandler(ContextRequestedEvent, OnMenu);
        AddHandler(PointerPressedEvent, OnPressed);
        AddHandler(PointerMovedEvent, OnMoved);
        AddHandler(PointerReleasedEvent, OnReleased);
        AddHandler(PointerCaptureLostEvent, (_, _) => EndDrag(), RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>Die Sitzung, deren Reiter gewählt ist.</summary>
    public SessionViewModel? Active
    {
        get => _active;
        set
        {
            if (!ReferenceEquals(_active, value))
            {
                _active = value;
                ShowActive();
                (ControlAutomationPeer.FromElement(this) as SessionTabsPeer)?.RaiseSelectionChanged();
            }
        }
    }

    /// <summary>Der Reiter einer Sitzung, sobald es ihn gibt.</summary>
    internal SessionTab? TabOf(SessionViewModel? session)
        => session is null ? null : Tabs.FirstOrDefault(tab => ReferenceEquals(tab.Session, session));

    internal IEnumerable<SessionTab> Tabs => ItemsPanelRoot?.Children.OfType<SessionTab>().Where(tab => tab.Session is not null) ?? [];

    /// <summary>Gibt dem aktiven Reiter den Fokus, sonst dem ersten. <c>false</c>, wenn es keinen gibt.</summary>
    internal bool FocusTabs() => (TabOf(_active) ?? Tabs.FirstOrDefault())?.Focus(NavigationMethod.Tab) == true;

    internal void Choose(SessionTab tab) => Tell(Chosen, tab);

    /// <summary>Schließt ihn. Einen angehefteten nicht, wie unter Windows: Dafür gibt es sein Menü.</summary>
    internal void Close(SessionTab tab)
    {
        if (tab.Session is { IsPinned: false })
        {
            Tell(CloseRequested, tab);
        }
    }

    protected override Type StyleKeyOverride => typeof(ItemsControl);

    protected override AutomationPeer OnCreateAutomationPeer() => new SessionTabsPeer(this);

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => new SessionTab { Owner = this };

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey) => NeedsContainer<SessionTab>(item, out recycleKey);

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        base.PrepareContainerForItemOverride(container, item, index);
        if (container is SessionTab tab)
        {
            tab.Show(item as SessionViewModel);
            tab.IsSelected = ReferenceEquals(item, _active);
            if (tab.IsSelected)
            {
                BringActiveIntoViewSoon();
            }
        }
    }

    protected override void ContainerForItemPreparedOverride(Control container, object? item, int index)
    {
        base.ContainerForItemPreparedOverride(container, item, index);
        NumberTabsSoon();
        if (_refocus is { } moved && ReferenceEquals(item, moved))
        {
            _refocus = null;
            container.Focus(NavigationMethod.Directional);
        }
    }

    protected override void ClearContainerForItemOverride(Control container)
    {
        if (container is SessionTab tab)
        {
            // Wer auf einem Reiter steht, der geht oder verschoben wird, steht danach auf seinem Nachbarn bzw. wieder auf ihm:
            // Läge der Fokus nirgends, nähme ihn bei der nächsten Anordnung das Terminal.
            if (tab.IsKeyboardFocusWithin)
            {
                var tabs = Tabs.ToList();
                var index = tabs.IndexOf(tab);
                _refocus = tab.Session;
                tabs.ElementAtOrDefault(index + 1 < tabs.Count ? index + 1 : index - 1)?.Focus(NavigationMethod.Directional);
            }

            tab.Show(null);
            NumberTabsSoon();
            if (ReferenceEquals(tab, _dragged) || ReferenceEquals(tab, _pressed))
            {
                EndDrag();
            }
        }

        base.ClearContainerForItemOverride(container);
    }

    private static void Tell(Action<SessionViewModel>? to, SessionTab tab)
    {
        if (tab.Session is { } session)
        {
            to?.Invoke(session);
        }
    }

    private void ShowActive()
    {
        foreach (var tab in Tabs)
        {
            tab.IsSelected = ReferenceEquals(tab.Session, _active);
        }

        BringActiveIntoViewSoon();
    }

    // Erst nach dem Layout steht fest, wo ein neuer Reiter liegt.
    private void BringActiveIntoViewSoon() => Dispatcher.UIThread.Post(() => TabOf(_active)?.BringIntoView(), DispatcherPriority.Loaded);

    private void NumberTabsSoon()
    {
        if (!_numbering)
        {
            _numbering = true;
            Dispatcher.UIThread.Post(NumberTabs);
        }
    }

    // „Reiter 3 von 7“.
    private void NumberTabs()
    {
        _numbering = false;
        _refocus = null;
        var number = 0;
        foreach (var tab in Tabs)
        {
            AutomationProperties.SetPositionInSet(tab, ++number);
            AutomationProperties.SetSizeOfSet(tab, ItemCount);
        }

        // Die Reiter sind Kinder des Panels, nicht dieser Liste: Dass welche kamen oder gingen, merkt Avalonia nicht selbst.
        (ControlAutomationPeer.FromElement(this) as SessionTabsPeer)?.RaiseTabsChanged();
    }

    private static SessionTab? TabAt(object? source) => (source as Visual)?.FindAncestorOfType<SessionTab>(includeSelf: true);

    private static bool IsButton(object? source) => (source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null;

    // --- Tastatur ---

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || TabAt(e.Source) is not { IsFocused: true } tab || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        var tabs = Tabs.ToList();
        var index = tabs.IndexOf(tab);
        var to = e.Key switch
        {
            Key.Left => index - 1,
            Key.Right => index + 1,
            Key.Home => 0,
            Key.End => tabs.Count - 1,
            _ => -2,
        };
        if (to != -2)
        {
            // Am Ende bleibt der Fokus stehen; hinaus führt Tab.
            tabs[Math.Clamp(to, 0, tabs.Count - 1)].Focus(NavigationMethod.Directional);
            e.Handled = true;
            return;
        }

        e.Handled = true;
        switch (e.Key)
        {
            case Key.Enter or Key.Space:
                Choose(tab);
                break;
            case Key.F2:
                Tell(RenameRequested, tab);
                break;
            default:
                e.Handled = false;
                break;
        }
    }

    private void OnMenu(object? sender, ContextRequestedEventArgs e)
    {
        if (TabAt(e.Source) is { Session: { } session } tab)
        {
            e.Handled = true;
            MenuRequested?.Invoke(session, tab, e);
        }
    }

    // --- Maus ---

    // Der Druck gilt immer dem Reiter: Was hier nicht erledigt ist, zöge das Fenster (TitleBar).
    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (TabAt(e.Source) is not { } tab || IsButton(e.Source))
        {
            return;
        }

        e.Handled = true;
        var point = e.GetCurrentPoint(this);
        EndDrag();
        if (point.Properties.IsMiddleButtonPressed)
        {
            _pressed = tab;
            return;
        }

        if (point.Properties.IsLeftButtonPressed)
        {
            Choose(tab);
            (_pressed, _pressedAt) = (tab, point.Position);
            e.Pointer.Capture(tab);
        }
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed is not { } tab || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var at = e.GetPosition(this);
        if (_dragged is null)
        {
            // Seitwärts stellt er um, nach oben oder unten aus dem Fenster löst er sein Terminal – das geht auch beim einzigen Reiter.
            if (Math.Abs(at.X - _pressedAt.X) < DragDistance && Math.Abs(at.Y - _pressedAt.Y) < DragDistance)
            {
                return;
            }

            _dragged = tab;
            tab.IsDragged = true;
        }

        // Weit weg von der Leiste fällt er nirgends hin.
        if (ItemCount < 2 || IsFar(e) is not false)
        {
            _dropAt = -1;
            MarkMoved?.Invoke(null);
            return;
        }

        // Am Rand rollt die Leiste weiter.
        this.BringIntoView(new Rect(at.X - 24, 0, 48, 1));
        var places = Places();
        var from = IndexFromContainer(tab);
        _dropAt = TabMoves.Target(places, from, at.X);
        MarkMoved?.Invoke(_dropAt >= 0 && _dropAt != from ? TabMoves.Mark(places, from, _dropAt) : null);
    }

    // Ob der Zeiger weit weg von der Leiste ist, in den Maßen des Fensters; null, wenn sich das nicht sagen lässt.
    private bool? IsFar(PointerEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } top || this.TranslatePoint(default, top) is not { } strip)
        {
            return null;
        }

        var at = e.GetPosition(top);
        return TabMoves.IsFarFromStrip(at.X, at.Y, top.Bounds.Width, strip.Y, strip.Y + Bounds.Height);
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        var (pressed, dragged, to) = (_pressed, _dragged, _dropAt);
        var middle = e.InitialPressMouseButton == MouseButton.Middle;
        EndDrag();

        // Weit weg losgelassen: Der Reiter bleibt, sein Terminal bekommt ein eigenes Fenster.
        if (!middle && dragged?.Session is { } loose && IsFar(e) == true && TopLevel.GetTopLevel(this) is { } top)
        {
            e.Handled = true;
            DroppedOutside?.Invoke(loose, top.PointToScreen(e.GetPosition(top)));
            return;
        }
        if (middle)
        {
            // Nur, wenn sie über demselben Reiter wieder hochkam.
            if (pressed is not null && this.GetVisualAt(e.GetPosition(this)) is { } under && ReferenceEquals(TabAt(under), pressed))
            {
                e.Handled = true;
                Close(pressed);
            }

            return;
        }

        if (dragged?.Session is { } session && to >= 0 && to != IndexFromContainer(dragged))
        {
            Moved?.Invoke(session, to);
        }
    }

    private void EndDrag()
    {
        var dragged = _dragged;
        (_pressed, _dragged, _dropAt) = (null, null, -1);
        if (dragged is not null)
        {
            dragged.IsDragged = false;
            MarkMoved?.Invoke(null);
        }
    }

    private List<(double Left, double Width)> Places()
        => [.. Tabs.Select(tab => (tab.TranslatePoint(default, this)?.X ?? 0, tab.Bounds.Width))];

    private sealed class SessionTabsPeer(SessionTabs owner) : ControlAutomationPeer(owner), ISelectionProvider
    {
        private SessionTabs Tabs => (SessionTabs)Owner;

        public bool CanSelectMultiple => false;

        // Auf der Startseite ist keiner gewählt.
        public bool IsSelectionRequired => false;

        public IReadOnlyList<AutomationPeer> GetSelection() => Tabs.TabOf(Tabs._active) is { } tab ? [GetOrCreate(tab)] : [];

        public void RaiseSelectionChanged() => RaisePropertyChangedEvent(SelectionPatternIdentifiers.SelectionProperty, null, null);

        public void RaiseTabsChanged() => InvalidateChildren();

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tab;

        protected override IReadOnlyList<AutomationPeer>? GetChildrenCore() => [.. Tabs.Tabs.Select(GetOrCreate)];

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;
    }
}
