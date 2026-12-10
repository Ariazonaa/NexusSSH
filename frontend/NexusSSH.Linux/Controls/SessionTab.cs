using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Ein Reiter in <see cref="SessionTabs"/>. Was er sagt, ist Text aus <see cref="TabText"/> – der Titel kann vom Server stammen
/// und steht hier nur als Text. Wie er aussieht, steht in <c>Themes/Tabs.axaml</c>.
/// </summary>
[PseudoClasses(":selected", ":pinned", ":online", ":busy", ":dragged")]
[TemplatePart("PART_Close", typeof(Button))]
public sealed class SessionTab : ContentControl
{
    /// <summary>Ob dieser Reiter der aktive ist.</summary>
    public static readonly StyledProperty<bool> IsSelectedProperty = AvaloniaProperty.Register<SessionTab, bool>(nameof(IsSelected));

    private Button? _close;

    static SessionTab()
    {
        FocusableProperty.OverrideDefaultValue<SessionTab>(true);

        // Zwischen den Reitern führen die Pfeiltasten; mit Tab geht es auf den aktiven und wieder hinaus (SessionTabs).
        InputElement.IsTabStopProperty.OverrideDefaultValue<SessionTab>(false);
        AutomationProperties.IsOffscreenBehaviorProperty.OverrideDefaultValue<SessionTab>(IsOffscreenBehavior.FromClip);
    }

    public bool IsSelected
    {
        get => GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }

    public SessionViewModel? Session { get; private set; }

    internal SessionTabs? Owner { get; set; }

    /// <summary>Zeigt diese Sitzung; <c>null</c>: Der Reiter ist fort.</summary>
    internal void Show(SessionViewModel? session)
    {
        Session?.PropertyChanged -= OnSessionChanged;
        Session = session;
        if (session is not null)
        {
            session.PropertyChanged += OnSessionChanged;
            Refresh();
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SessionTabPeer(this);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _close?.Click -= OnClose;
        _close = e.NameScope.Find<Button>("PART_Close");
        _close?.Click += OnClose;
        Refresh();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsSelectedProperty)
        {
            PseudoClasses.Set(":selected", IsSelected);
            IsTabStop = IsSelected;
        }
    }

    internal bool IsDragged
    {
        set => PseudoClasses.Set(":dragged", value);
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (TabText.DependsOn(e.PropertyName))
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        if (Session is not { } session)
        {
            return;
        }

        var dot = TabText.Dot(session);
        PseudoClasses.Set(":online", dot == TabDot.Online);
        PseudoClasses.Set(":busy", dot == TabDot.Busy);
        PseudoClasses.Set(":pinned", session.IsPinned);
        var before = AutomationProperties.GetName(this);
        AutomationProperties.SetName(this, TabText.Name(session));
        Spoken.NameChanged(this, before);
        ToolTip.SetTip(this, TabText.Tip(session));
        if (_close is { } close)
        {
            AutomationProperties.SetName(close, $"{L.Get("CmdCloseTab")}: {session.Title}");
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Owner?.Close(this);

    // Nur der Knopf zum Schließen ist ein Teil für sich; Punkt und Zeichen stehen im Namen.
    private sealed class SessionTabPeer(SessionTab owner) : ContentControlAutomationPeer(owner), ISelectionItemProvider
    {
        private SessionTab Tab => (SessionTab)Owner;

        public bool IsSelected => Tab.IsSelected;

        public ISelectionProvider? SelectionContainer => Tab.Owner is { } tabs ? GetOrCreate(tabs).GetProvider<ISelectionProvider>() : null;

        public void Select() => Tab.Owner?.Choose(Tab);

        public void AddToSelection() => Select();

        // Einer ist immer der aktive.
        public void RemoveFromSelection()
        {
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TabItem;

        protected override IReadOnlyList<AutomationPeer>? GetChildrenCore()
            => Tab._close is { IsEffectivelyVisible: true } close ? [GetOrCreate(close)] : null;

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;
    }
}
