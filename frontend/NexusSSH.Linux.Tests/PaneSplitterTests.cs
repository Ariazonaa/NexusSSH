using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Settings;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Tests;

/// <summary>Die Trenner zwischen den Bereichen: mit der Maus und mit den Pfeiltasten, und nie so weit, dass ein Bereich das Fenster sprengt.</summary>
public sealed class PaneSplitterTests
{
    private static WindowStage Stage(AppSettings? settings = null)
    {
        var stage = new WindowStage(tabs: 1, settings);
        stage.Connect(stage.Shell.Sessions[0]);
        stage.Shell.IsBottomPanelVisible = true;
        stage.Run();
        return stage;
    }

    private static PaneSplitter Side(WindowStage stage) => stage.Find<PaneSplitter>("SftpSplitter");

    private static PaneSplitter Below(WindowStage stage) => stage.Find<PaneSplitter>("BottomSplitter");

    private static void Press(WindowStage stage, PaneSplitter splitter, Key key, int times = 1)
    {
        splitter.Focus(NavigationMethod.Tab);
        stage.Run();
        for (var index = 0; index < times; index++)
        {
            stage.Key(key);
        }
    }

    [AvaloniaFact]
    public void The_arrow_keys_move_the_splitters_like_under_windows_and_home_goes_back()
    {
        using var stage = Stage();
        var settings = stage.Shell.Settings;
        var (width, height) = (settings.SftpWidth, settings.BottomHeight);

        Press(stage, Side(stage), Key.Right);
        Assert.Equal(width + PaneSplitter.KeyStep, settings.SftpWidth);
        Assert.Equal(settings.SftpWidth, stage.Find<Control>("SftpPane").Bounds.Width, 0.5);
        stage.Key(Key.Left);
        stage.Key(Key.Left);
        Assert.Equal(width - PaneSplitter.KeyStep, settings.SftpWidth);

        // Ein Trenner zwischen Spalten kennt nur links und rechts.
        stage.Key(Key.Up);
        Assert.Equal(width - PaneSplitter.KeyStep, settings.SftpWidth);
        stage.Key(Key.Home);
        Assert.Equal(AppSettings.DefaultSftpWidth, settings.SftpWidth);

        // Der untere Bereich wächst nach oben.
        Press(stage, Below(stage), Key.Up);
        Assert.Equal(height + PaneSplitter.KeyStep, settings.BottomHeight);
        Assert.Equal(settings.BottomHeight, stage.Find<Control>("BottomPane").Bounds.Height, 0.5);
        stage.Key(Key.Down);
        Assert.Equal(height, settings.BottomHeight);
        Assert.True(Below(stage).IsFocused);
    }

    // Ein Bereich wird höchstens so groß wie unter Windows (AppSettings.MaxPaneSize) und lässt der Mitte immer ihren Platz – auch in einem
    // kleinen Fenster und mit einer Größe, die aus einem großen stammt.
    [AvaloniaFact]
    public void No_pane_grows_beyond_its_limit_or_over_the_middle()
    {
        using var stage = Stage(new AppSettings { WindowWidth = 900, WindowHeight = 560, BottomHeight = AppSettings.MaxPaneSize, ShowSnippets = false });
        var settings = stage.Shell.Settings;
        var layout = stage.Find<Control>("SftpPane").Parent as Grid;
        Assert.NotNull(layout);
        void Fits()
        {
            var middle = layout.ColumnDefinitions[2].ActualWidth;
            var top = layout.RowDefinitions[0].ActualHeight;
            var bottom = stage.Find<Control>("BottomPane").Bounds;
            Assert.True(middle >= PaneSplitter.MinMiddle, $"middle {middle} of {layout.Bounds.Width}");
            Assert.True(top >= PaneSplitter.MinMiddle, $"top {top} of {layout.Bounds.Height}");
            Assert.True(bottom.Bottom <= layout.Bounds.Height + 0.5, $"bottom pane ends at {bottom.Bottom} of {layout.Bounds.Height}");
        }

        // Die Höhe stammt aus einem großen Fenster; in diesem kleinen passt sie nicht ganz.
        Fits();

        Press(stage, Side(stage), Key.Right, 60);
        Assert.Equal(AppSettings.MaxPaneSize, settings.SftpWidth);
        Fits();

        // Gemerkt wird, was zu sehen ist – wie beim Ziehen.
        Press(stage, Below(stage), Key.Up, 60);
        Assert.Equal(Math.Round(stage.Find<Control>("BottomPane").Bounds.Height), settings.BottomHeight);
        Assert.True(settings.BottomHeight < AppSettings.MaxPaneSize);
        Fits();

        // Kleiner wird es auch nicht als unter Windows.
        Press(stage, Side(stage), Key.Left, 60);
        Assert.Equal(AppSettings.MinPaneSize, settings.SftpWidth);
        Assert.Equal(AppSettings.MinPaneSize, stage.Find<Control>("SftpPane").Bounds.Width, 0.5);
    }

    // Wer an einem Trenner zieht, tippt danach weiter, wo er war: Die Maus gibt ihm den Fokus nicht.
    [AvaloniaFact]
    public void Dragging_a_splitter_leaves_the_focus_where_it_was_and_remembers_the_width()
    {
        using var stage = Stage();
        stage.Window.Terminal!.FocusTerminal();
        stage.Run();
        Assert.True(stage.TerminalFocused);
        var side = Side(stage);
        var from = stage.At(side);

        stage.Press(from);
        stage.Pull(from + new Point(20, 0));
        stage.Pull(from + new Point(40, 0));
        stage.Release(from + new Point(40, 0));

        Assert.False(side.IsFocused);
        Assert.True(stage.TerminalFocused, $"focus: {stage.Focused}");
        Assert.Equal(Math.Round(stage.Find<Control>("SftpPane").Bounds.Width), stage.Shell.Settings.SftpWidth);
        Assert.True(stage.Shell.Settings.SftpWidth > AppSettings.DefaultSftpWidth);
    }

    // Auch der Trenner in „Zwei Spalten“ lässt sich mit der Tastatur verschieben und mit Pos1 zurücksetzen.
    [AvaloniaFact]
    public void The_dual_files_splitter_can_be_moved_with_the_keyboard_and_reset_with_home()
    {
        using var stage = Stage();
        stage.Shell.IsDualFiles = true;
        stage.Run();
        var splitter = stage.Find<PaneSplitter>("DualSplitter");
        var local = stage.Find<Control>("LocalPane");
        var remote = stage.Find<Control>("DualRemotePane");
        var startWidth = local.Bounds.Width;

        Assert.True(splitter.Focusable);
        Assert.True(splitter.IsTabStop);
        Assert.Equal(L.Get("ResizeDualFiles"), AutomationProperties.GetName(splitter));

        Press(stage, splitter, Key.Right);
        Assert.Equal(startWidth + PaneSplitter.KeyStep, local.Bounds.Width, 1.0);

        stage.Key(Key.Left);
        stage.Key(Key.Left);
        Assert.Equal(startWidth - PaneSplitter.KeyStep, local.Bounds.Width, 1.0);

        stage.Key(Key.Home);
        Assert.Equal(startWidth, local.Bounds.Width, 1.0);

        // Keine der beiden Spalten schrumpft unter das Mindestmaß.
        Press(stage, splitter, Key.Right, 80);
        Assert.True(remote.Bounds.Width >= AppSettings.MinPaneSize - 0.5, $"remote width {remote.Bounds.Width}");
    }
}
