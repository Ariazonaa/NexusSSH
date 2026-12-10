using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>Was mit einem Reiter geht, ohne dass es seine Oberfläche braucht.</summary>
[Collection(LanguageCollection.Name)]
public sealed class TabCommandTests
{
    private static ShellViewModel Open()
    {
        var backend = new ScriptedBackend([new ServerProfile("p0", "server0", "host0.example", 22, "anna", string.Empty, [])]);
        L.Init(AppLanguage.English);
        var shell = new ShellViewModel(backend, new ImmediateDispatcher(), new AppSettings(), new FakePrompts());
        shell.OpenSession(shell.Profiles[0]).Start();
        backend.Last.Set(new ConnectionStatus(ConnectionState.Connected));
        return shell;
    }

    [Fact]
    public void Without_windows_of_their_own_no_terminal_comes_loose()
    {
        var shell = Open();
        var session = shell.Sessions[0];
        Assert.True(shell.CanDetach(session));

        shell.HasTerminalWindows = false;

        Assert.False(shell.CanDetach(session));
        Assert.False(shell.Detach(session));
        Assert.False(shell.RunCommand("session.detach"));
        Assert.False(session.IsDetached);
        Assert.Same(session, shell.Layout.Active);
    }

    [Fact]
    public void Every_entry_of_the_menu_of_a_tab_is_a_command_and_no_line_stands_at_the_edge()
    {
        var shell = Open();
        var ids = ShellViewModel.TabMenuIds;

        Assert.All(ids.OfType<string>(), id => Assert.Contains(shell.Commands, command => command.Id == id));
        Assert.Equal(ids.OfType<string>().Count(), ids.OfType<string>().Distinct().Count());
        Assert.NotNull(ids[0]);
        Assert.NotNull(ids[^1]);
    }

    [Fact]
    public void The_search_says_every_time_that_it_was_asked_for()
    {
        var shell = Open();
        var opened = 0;
        shell.Search.Opened += () => opened++;

        shell.RunCommand("terminal.find");
        shell.RunCommand("terminal.find");

        Assert.Equal(2, opened);
        Assert.True(shell.Search.IsOpen);
    }
}
