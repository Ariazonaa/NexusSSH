using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mcp;
using NexusSSH.Core.Settings;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Themes;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Der KI-Zugriff auf der Seite der Einstellungen, die kompakte Darstellung und das weiche Einblenden – wie unter Windows.
/// </summary>
public sealed class AiAccessTests
{
    private static void Press(WindowStage stage, Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stage.Run();
    }

    private static WindowStage Page()
    {
        var stage = new WindowStage(tabs: 0);
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        var nav = stage.Find<ListBox>("NavList");
        nav.SelectedItem = nav.Items.OfType<ListBoxItem>().Single(item => item.Tag as string == "Mcp");
        stage.Run();
        return stage;
    }

    // Wie ShellViewModel.McpTarget: Profil und Ziel – so steht eine Freigabe in den Einstellungen.
    private static string Target(Core.Models.ServerProfile profile)
        => string.Join('\n', profile.Id, profile.Protocol ?? string.Empty, profile.User, profile.Host, profile.Port.ToString(CultureInfo.InvariantCulture));

    [AvaloniaFact]
    public void The_page_is_off_by_default_and_names_the_line_for_claude_code()
    {
        using var stage = Page();
        Assert.True(stage.Shows("PageMcp"));
        Assert.False(stage.Shell.McpEnabled);

        // Die Zeile für Claude Code nennt das Programm neben der App, in einfachen Anführungszeichen; „Kopieren“ legt genau sie ab.
        var line = stage.Find<SelectableTextBlock>("McpSetupText").Text;
        Assert.Equal(McpSetup.ClaudeCommand(AppContext.BaseDirectory, SystemKind.Linux), line);
        Assert.EndsWith("/nexusssh-mcp'", line, StringComparison.Ordinal);
        string? copied = null;
        stage.Window.Settings.SetClipboard = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };
        Press(stage, stage.Find<Button>("McpSetupCopyButton"));
        Assert.Equal(line, copied);

        // Die Frist: gewählt in der Liste, steht sie in den Einstellungen; die Marke führt zurück.
        var prompt = stage.Find<ComboBox>("McpPromptBox");
        Assert.Equal(AppSettings.McpPromptChoices.ToList().IndexOf(AppSettings.DefaultMcpPromptSeconds), prompt.SelectedIndex);
        prompt.SelectedIndex = 0;
        stage.Run();
        Assert.Equal(30, stage.Shell.McpPromptSeconds);
        var mark = stage.Window.Settings.Marks.Single(entry => entry.Key == "McpPromptSeconds").Reset;
        Assert.True(mark.IsVisible);
        Press(stage, mark);
        Assert.Equal(AppSettings.DefaultMcpPromptSeconds, stage.Shell.McpPromptSeconds);
        Assert.Equal(AppSettings.McpPromptChoices.ToList().IndexOf(AppSettings.DefaultMcpPromptSeconds), prompt.SelectedIndex);
    }

    [AvaloniaFact]
    public void A_server_is_released_by_its_box_and_a_command_allowed_without_asking_goes_with_its_button()
    {
        using var stage = Page();
        var list = stage.Find<StackPanel>("McpServerList");
        var profile = stage.Shell.McpCandidates[0];
        var box = list.Children.OfType<CheckBox>().Single(candidate => AutomationProperties.GetName(candidate) == Format.Visible(profile.Name));
        Assert.Equal(stage.Shell.McpCandidates.Count, list.Children.Count);
        Assert.False(stage.Find<TextBlock>("McpServersNone").IsVisible);

        box.IsChecked = true;
        stage.Run();
        Assert.True(stage.Shell.IsMcpServer(profile));

        // Zwei erlaubte Befehle: je Zeile Server und Text, und ein Knopf, der genau diesen entfernt.
        stage.Shell.Settings.McpAllowedCommands.Add(new McpAllowedCommand(Target(profile), "uptime"));
        stage.Shell.Settings.McpAllowedCommands.Add(new McpAllowedCommand(Target(profile), "df -h"));
        stage.Shell.IsSettingsOpen = false;
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        var allowed = stage.Find<StackPanel>("McpAllowedList");
        Assert.Equal(2, allowed.Children.Count);
        Assert.False(stage.Find<TextBlock>("McpAllowedNone").IsVisible);
        var remove = allowed.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == L.Get("McpAllowedRemove", "uptime"));
        Press(stage, remove);
        Assert.Equal([new McpAllowedCommand(Target(profile), "df -h")], stage.Shell.Settings.McpAllowedCommands);
        Assert.True(allowed.GetVisualDescendants().OfType<Button>().Single().IsFocused);

        // Endet die Freigabe, gehen ihre Befehle mit.
        box = list.Children.OfType<CheckBox>().Single(candidate => AutomationProperties.GetName(candidate) == Format.Visible(profile.Name));
        box.IsChecked = false;
        stage.Run();
        Assert.False(stage.Shell.IsMcpServer(profile));
        Assert.Empty(stage.Shell.Settings.McpAllowedCommands);
        Assert.Empty(allowed.Children);
        Assert.True(stage.Find<TextBlock>("McpAllowedNone").IsVisible);
        Assert.False(stage.Find<Button>("McpAllowedClearButton").IsVisible);
    }

    [AvaloniaFact]
    public void Switching_to_ai_access_or_refilling_updates_the_server_list_and_retargeted_profiles()
    {
        using var stage = new WindowStage(tabs: 0);
        var original = stage.Shell.McpCandidates[0];
        stage.Shell.SetMcpServer(original.Id, true);
        stage.Shell.IsSettingsOpen = true;
        stage.Run();

        // Während die Einstellungen auf einer anderen Seite stehen: ein neues Profil dazu, und das freigegebene zeigt auf einen anderen Host.
        var added = original with { Id = "added-mcp", Name = "db02", Host = "db02.example" };
        stage.Shell.SaveProfile(added);
        var retargeted = original with { Host = "moved.example" };
        stage.Shell.SaveProfile(retargeted);

        var nav = stage.Find<ListBox>("NavList");
        nav.SelectedItem = nav.Items.OfType<ListBoxItem>().Single(item => item.Tag as string == "Mcp");
        stage.Run();

        var list = stage.Find<StackPanel>("McpServerList");
        Assert.Contains(list.Children.OfType<CheckBox>(), box => AutomationProperties.GetName(box) == "db02");
        var movedBox = list.Children.OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == Format.Visible(original.Name));
        Assert.False(movedBox.IsChecked);

        // Ein Import (Refill) aktualisiert die Liste auch, wenn die Seite schon offen steht.
        stage.Shell.SaveProfile(original with { Id = "imported-mcp", Name = "app03", Host = "app03.example" });
        stage.Window.Settings.Refill();
        stage.Run();
        Assert.Contains(list.Children.OfType<CheckBox>(), box => AutomationProperties.GetName(box) == "app03");
    }

    [AvaloniaFact]
    public void Changes_to_profiles_update_the_visible_ai_access_page()
    {
        using var stage = Page();
        var list = stage.Find<StackPanel>("McpServerList");
        var profile = stage.Shell.McpCandidates[0] with { Id = "live-mcp", Name = "db04", Host = "db04.example" };

        stage.Shell.SaveProfile(profile);
        stage.Run();
        var added = Assert.Single(list.Children.OfType<CheckBox>(), box => AutomationProperties.GetName(box) == profile.Name);
        added.IsChecked = true;
        stage.Run();
        Assert.True(stage.Shell.IsMcpServer(profile));

        var changed = profile with { Name = "db05", Host = "db05.example" };
        stage.Shell.SaveProfile(changed);
        stage.Run();
        Assert.DoesNotContain(list.Children.OfType<CheckBox>(), box => AutomationProperties.GetName(box) == profile.Name);
        var moved = Assert.Single(list.Children.OfType<CheckBox>(), box => AutomationProperties.GetName(box) == changed.Name);
        Assert.False(moved.IsChecked);

        stage.Shell.DeleteProfile(changed);
        stage.Run();
        Assert.DoesNotContain(list.Children.OfType<CheckBox>(), box => AutomationProperties.GetName(box) == changed.Name);
    }

    [AvaloniaFact]
    public void Revealing_ai_access_through_search_updates_the_server_list()
    {
        using var stage = new WindowStage(tabs: 0);
        var original = stage.Shell.McpCandidates[0];
        stage.Shell.SetMcpServer(original.Id, true);
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        Assert.False(stage.Shows("PageMcp"));

        // Während eine andere Seite offen steht, kommt ein Server dazu und der freigegebene wechselt sein Ziel.
        stage.Shell.SaveProfile(original with { Id = "search-mcp", Name = "db-search", Host = "db-search.example" });
        stage.Shell.SaveProfile(original with { Host = "retargeted.example" });

        stage.Find<TextBox>("SearchBox").Text = "MCP";
        stage.Run();

        Assert.True(stage.Shows("PageMcp"));
        var list = stage.Find<StackPanel>("McpServerList");
        Assert.Contains(list.Children.OfType<CheckBox>(), box => AutomationProperties.GetName(box) == "db-search");
        var retargeted = list.Children.OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == Format.Visible(original.Name));
        Assert.False(retargeted.IsChecked);
    }

    [AvaloniaFact]
    public void Releasing_settings_stops_listening_to_ai_access_changes()
    {
        using var stage = Page();
        var profile = stage.Shell.McpCandidates[0];
        stage.Shell.SetMcpServer(profile.Id, true);
        stage.Shell.Settings.McpAllowedCommands.Add(new McpAllowedCommand(Target(profile), "uptime"));
        stage.Window.Settings.Refill();
        stage.Run();

        var servers = stage.Find<StackPanel>("McpServerList");
        var prompt = stage.Find<ComboBox>("McpPromptBox");
        var allowed = stage.Find<StackPanel>("McpAllowedList");
        var promptBefore = prompt.SelectedIndex;
        var allowedBefore = allowed.Children.Count;

        stage.Window.Settings.Release();

        stage.Shell.McpPromptSeconds = 30;
        stage.Shell.SaveProfile(profile with { Id = "after-release", Name = "ghost01", Host = "ghost01.example" });
        stage.Shell.ForgetMcpCommands();
        stage.Run();

        Assert.Equal(promptBefore, prompt.SelectedIndex);
        Assert.DoesNotContain(servers.Children.OfType<CheckBox>(), box => AutomationProperties.GetName(box) == "ghost01");
        Assert.Equal(allowedBefore, allowed.Children.Count);
    }

    [AvaloniaFact]
    public void The_compact_layout_has_smaller_corners_and_gaps_and_denser_rows_and_goes_back()
    {
        var app = Application.Current!;
        try
        {
            Density.Apply(app, compact: true);
            Assert.Equal(new CornerRadius(6), app.Resources["CardCornerRadius"]);
            Assert.Equal(new Thickness(4, 0, 4, 4), app.Resources["CardMargin"]);
            using (var stage = new WindowStage(tabs: 0))
            {
                Assert.Equal(new Thickness(4, 0, 4, 4), stage.Find<Border>("CardFrame").Margin);
            }

            Assert.Equal(24, RowHeight());

            Density.Apply(app, compact: false);
            Assert.Equal(new CornerRadius(10), app.Resources["CardCornerRadius"]);
            Assert.Equal(new Thickness(8, 0, 8, 8), app.Resources["CardMargin"]);
            using (var stage = new WindowStage(tabs: 0))
            {
                Assert.Equal(new Thickness(8, 0, 8, 8), stage.Find<Border>("CardFrame").Margin);
            }

            Assert.NotEqual(24, RowHeight());
        }
        finally
        {
            Density.Apply(app, compact: false);
        }

        // Wie hoch eine Zeile einer gewöhnlichen Liste mindestens ist, solange sie zu sehen ist.
        static double RowHeight()
        {
            var window = new Window { Content = new ListBox { ItemsSource = new List<string> { "a" } } };
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var height = window.GetVisualDescendants().OfType<ListBoxItem>().First().MinHeight;
            window.Close();
            return height;
        }
    }

    [AvaloniaFact]
    public void A_pane_fades_in_when_it_appears_and_not_when_animations_are_off()
    {
        using var stage = new WindowStage(tabs: 0);
        var settings = stage.Window.Settings;

        // Abgeschaltet zuerst: Eine laufende Animation hielte die Deckkraft sonst noch fest.
        stage.Shell.Animations = false;
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        Assert.Equal(1, settings.Opacity);

        stage.Shell.IsSettingsOpen = false;
        stage.Shell.Animations = true;
        stage.Run();
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        Assert.True(settings.Opacity < 1, settings.Opacity.ToString(CultureInfo.InvariantCulture));
        // Das Ende der Animation prüft dieser Test nicht: Die Uhr der Animationen rückt unter Avalonia Headless nicht verlässlich vor
        // (mal ist sie nach 320 ms durch, mal steht sie nach Sekunden noch am Anfang). Dass der Bereich danach deckend ist, zeigen
        // die Gäste mit echtem Desktop.
    }

    [AvaloniaFact]
    public async Task A_pane_reaches_full_opacity_when_the_fade_finishes()
    {
        using var stage = new WindowStage(tabs: 0);
        var settings = stage.Window.Settings;
        stage.Shell.Animations = true;
        stage.Shell.IsSettingsOpen = true;
        stage.Run();
        Assert.Equal(0, settings.Opacity);

        // Unterwegs: nach halber Zeit sichtbar, aber noch nicht ganz deckend.
        stage.Test.Time.Now += Fades.Duration / 2;
        await WaitUntilAsync(stage, () => settings.Opacity > 0);
        Assert.True(settings.Opacity < 1, settings.Opacity.ToString(CultureInfo.InvariantCulture));

        // Nach Ablauf: sicher ganz deckend, und die Deckkraft gehört wieder dem Bereich selbst.
        stage.Test.Time.Now += Fades.Duration;
        await WaitUntilAsync(stage, () => !settings.IsSet(Visual.OpacityProperty));
        Assert.Equal(1, settings.Opacity);
    }

    [AvaloniaFact]
    public void Hiding_or_reopening_a_pane_mid_fade_resets_cleanly_and_missed_ticks_still_finish()
    {
        var clock = new ManualClock();
        var animations = true;
        var pane = new Border { IsVisible = false };
        using var watch = Fades.Watch(() => animations, clock, pane);

        // Vorher wieder unsichtbar: Deckkraft sofort frei, kein Zeitgeber bleibt übrig; ohne Animation sofort deckend.
        pane.IsVisible = true;
        Assert.Equal(0, pane.Opacity);
        Assert.Equal(1, clock.ActiveTimers);

        pane.IsVisible = false;
        Assert.False(pane.IsSet(Visual.OpacityProperty));
        Assert.Equal(1, pane.Opacity);
        Assert.Equal(0, clock.ActiveTimers);

        animations = false;
        pane.IsVisible = true;
        Assert.False(pane.IsSet(Visual.OpacityProperty));
        Assert.Equal(1, pane.Opacity);
        Assert.Equal(0, clock.ActiveTimers);

        // Erneut sichtbar mitten im Einblenden: altes Einblenden sauber beendet, neues beginnt bei 0 und endet selbst ohne Ticks nach dem Puffer.
        pane.IsVisible = false;
        animations = true;
        pane.IsVisible = true;
        clock.Advance(TimeSpan.FromMilliseconds(120));
        pane.IsVisible = false;
        pane.IsVisible = true;
        Assert.Equal(0, pane.Opacity);
        Assert.Equal(1, clock.ActiveTimers);

        // Zum Ablaufzeitpunkt des ersten Einblendens läuft das zweite noch.
        clock.Advance(TimeSpan.FromMilliseconds(120));
        Assert.Equal(1, clock.ActiveTimers);
        Assert.True(pane.IsSet(Visual.OpacityProperty));
        Assert.True(pane.Opacity < 1, pane.Opacity.ToString(CultureInfo.InvariantCulture));

        // Spätestens nach Duration + Puffer ganz deckend, auch wenn kein DispatcherTimer-Tick ankam.
        clock.Advance(Fades.Fallback - TimeSpan.FromMilliseconds(120));
        Assert.False(pane.IsSet(Visual.OpacityProperty));
        Assert.Equal(1, pane.Opacity);
        Assert.Equal(0, clock.ActiveTimers);

        // Aus dem visuellen Baum entfernt: laufendes Einblenden endet sauber.
        var host = new Panel { Children = { pane } };
        var window = new Window { Content = host };
        try
        {
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            pane.IsVisible = false;
            pane.IsVisible = true;
            Assert.Equal(0, pane.Opacity);
            Assert.Equal(1, clock.ActiveTimers);

            host.Children.Remove(pane);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(pane.IsSet(Visual.OpacityProperty));
            Assert.Equal(1, pane.Opacity);
            Assert.Equal(0, clock.ActiveTimers);
        }
        finally
        {
            window.Close();
        }

        // Nach Dispose kein Handler und kein Zeitgeber mehr.
        pane.IsVisible = false;
        pane.IsVisible = true;
        Assert.Equal(0, pane.Opacity);
        Assert.Equal(1, clock.ActiveTimers);

        watch.Dispose();
        Assert.False(pane.IsSet(Visual.OpacityProperty));
        Assert.Equal(1, pane.Opacity);
        Assert.Equal(0, clock.ActiveTimers);

        pane.IsVisible = false;
        pane.IsVisible = true;
        Assert.False(pane.IsSet(Visual.OpacityProperty));
        Assert.Equal(1, pane.Opacity);
        Assert.Equal(0, clock.ActiveTimers);
    }

    private static async Task WaitUntilAsync(WindowStage stage, Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            stage.Run();
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        stage.Run();
        Assert.True(done());
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];

        public TimeSpan Now { get; private set; }

        public int ActiveTimers => _timers.Count;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, Now + dueTime);
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            Now += delta;
            foreach (var timer in _timers.Where(candidate => candidate.Due <= Now).ToArray())
            {
                _timers.Remove(timer);
                timer.Fire();
            }
        }

        private sealed class ManualTimer(ManualClock owner, TimerCallback callback, object? state, TimeSpan due) : ITimer
        {
            private bool _disposed;

            public TimeSpan Due { get; private set; } = due;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed)
                {
                    return false;
                }

                owner._timers.Remove(this);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    Due = owner.Now + dueTime;
                    owner._timers.Add(this);
                }

                return true;
            }

            public void Fire()
            {
                if (!_disposed)
                {
                    callback(state);
                }
            }

            public void Dispose()
            {
                _disposed = true;
                owner._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
