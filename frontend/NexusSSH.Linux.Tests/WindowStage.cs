using System.Text.Json;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Views;

namespace NexusSSH.Linux.Tests;

/// <summary>Das Hauptfenster mit Reitern und einer Seite aus dem Test, bedient mit Maus und Tasten.</summary>
internal sealed class WindowStage : IDisposable
{
    public WindowStage(int tabs = 1, AppSettings? settings = null, AppLanguage language = AppLanguage.English, IUpdateService? updates = null)
    {
        Test = new TestWindow(settings, language, updates);
        Test.Window.CreateTerminal = () =>
        {
            Created++;
            return new TerminalHost(Test.Shell, Test.Log, null, _ => View);
        };

        // Jedes eigene Fenster eines Terminals bekommt eine eigene Seite aus dem Test.
        Test.Window.Windows.CreateHost = session =>
        {
            var view = OwnViews[session.Id] = new FakeView();
            return new TerminalHost(Test.Shell, Test.Log, session, _ => view);
        };
        CommandMenus.Shown += Keep;
        Test.Show();
        for (var index = 0; index < tabs; index++)
        {
            Open();
        }

        if (tabs > 0)
        {
            View.Ready();
            View.Take();
            View.Calls.Clear();
        }
    }

    public TestWindow Test { get; }

    public FakeView View { get; } = new();

    /// <summary>Die Seiten der eigenen Fenster, je Sitzung die zuletzt angelegte.</summary>
    public Dictionary<string, FakeView> OwnViews { get; } = [];

    public int Created { get; private set; }

    public ShellViewModel Shell => Test.Shell;

    public MainWindow Window => Test.Window;

    public SessionTabs Strip => Find<SessionTabs>("Tabs");

    public List<SessionTab> Tabs => [.. Strip.Tabs];

    public SessionTab Tab(int index) => Tabs[index];

    public TextBox Field => Find<TextBox>("FindBox");

    public bool TerminalFocused => View.Control.IsFocused;

    public object? Focused => Window.FocusManager!.GetFocusedElement();

    public T Find<T>(string name) where T : Control => Window.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    public T Find<T>(string name, string inside) where T : Control
        => Find<Control>(inside).GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    public bool Shows(string name)
        => Window.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name) is { IsEffectivelyVisible: true };

    /// <summary>Öffnet einen Tab; jeder heißt anders (t0, t1 …).</summary>
    public SessionViewModel Open()
    {
        var session = Shell.OpenSession(Shell.Profiles.First(profile => !profile.IsLocal));
        session.Rename($"t{_opened++}");
        Run();
        return session;
    }

    /// <summary>Verbindet, wie wenn die Seite die Größe meldet.</summary>
    public SessionViewModel Connect(SessionViewModel session)
    {
        session.Resize(80, 24);
        session.Start();
        Run();
        return session;
    }

    public string Order => string.Join(' ', Shell.Sessions.Select(session => session.Title));

    /// <summary>Alles abarbeiten und einmal zeichnen – davor trifft die Maus nichts.</summary>
    public void Run()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    public Point At(Control control, double x = 0.5)
        => control.TranslatePoint(new Point(control.Bounds.Width * x, control.Bounds.Height / 2), Window)!.Value;

    public void Press(Point at, MouseButton button = MouseButton.Left)
    {
        Window.MouseMove(at);
        Window.MouseDown(at, button);
        Run();
    }

    /// <summary>Bewegt die Maus mit gedrückter linker Taste.</summary>
    public void Pull(Point to)
    {
        Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        Run();
    }

    public void Release(Point at, MouseButton button = MouseButton.Left)
    {
        Window.MouseUp(at, button);
        Run();
    }

    public void Click(Control control, MouseButton button = MouseButton.Left)
    {
        var at = At(control);
        Press(at, button);
        Release(at, button);
    }

    public void Drag(Control from, Point to)
    {
        Press(At(from));
        Pull(At(from) + new Point(3, 0));
        Pull(new Point((At(from).X + to.X) / 2, to.Y));
        Pull(to);
        Release(to);
    }

    /// <summary>Eine Taste, wie sie Avalonia erreicht.</summary>
    public void Key(Key key, RawInputModifiers modifiers = RawInputModifiers.None, PhysicalKey physical = PhysicalKey.None)
    {
        Window.KeyPress(key, modifiers, physical, null);
        Window.KeyRelease(key, modifiers, physical, null);
        Run();
    }

    public void Type(string text)
    {
        Window.KeyTextInput(text);
        Run();
    }

    /// <summary>Die Seite meldet ein Kürzel.</summary>
    public void Shortcut(string id) => View.Say($$"""{"type":"shortcut","key":"{{id}}"}""");

    /// <summary>Was die Seite seit dem letzten Mal von einer Art bekam.</summary>
    public List<JsonElement> Posted(string type)
    {
        List<JsonElement> found = [.. View.Posted.Select(json => JsonDocument.Parse(json).RootElement).Where(message => message.GetProperty("type").GetString() == type)];
        View.Posted.Clear();
        return found;
    }

    public static AutomationPeer Peer(Control control) => ControlAutomationPeer.CreatePeerForElement(control);

    /// <summary>Die Einträge eines Menüs, das zuletzt aufging, mit den Namen für eine Sprachausgabe; eine Linie ist „-“.</summary>
    public static List<string> Names(MenuFlyout menu)
        => [.. menu.Items.Select(item => item is MenuItem entry ? Avalonia.Automation.AutomationProperties.GetName(entry) ?? "?" : "-")];

    /// <summary>Das Menü, das zuletzt aufging.</summary>
    public MenuFlyout? Menu { get; private set; }

    public void Dispose()
    {
        CommandMenus.Shown -= Keep;
        Menu?.Hide();
        Test.Dispose();
    }

    private void Keep(MenuFlyout menu) => Menu = menu;

    private int _opened;
}
