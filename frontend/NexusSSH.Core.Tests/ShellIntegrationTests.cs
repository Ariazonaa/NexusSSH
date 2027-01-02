using System.Text.Json;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Shell-Integration (OSC 133): Die Marken führt die Terminal-Seite; die App hat die Befehle dafür, die Nachrichten an
/// die Seite, die Prüfung ihrer Antworten und die Hilfe, die sagt, wie bash und zsh ihre Befehle markieren.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class ShellIntegrationTests : IDisposable
{
    public ShellIntegrationTests() => L.Init(AppLanguage.English);

    public void Dispose() => L.Init(AppLanguage.English);

    [Fact]
    public void Ctrl_page_up_and_down_jump_between_commands_and_copying_the_output_is_in_the_palette()
    {
        var shell = TestShell.Create(out _);
        var previous = shell.Commands.Single(command => command.Id == "terminal.previousCommand");
        var next = shell.Commands.Single(command => command.Id == "terminal.nextCommand");
        var copy = shell.Commands.Single(command => command.Id == "terminal.copyLastOutput");

        // Ohne Umschalt: Mit Umschalt verschieben dieselben Tasten den Tab.
        Assert.Equal(new KeyChord("PageUp", Shift: false), previous.Shortcut);
        Assert.Equal(new KeyChord("PageDown", Shift: false), next.Shortcut);
        Assert.True(previous.Shortcut!.IsAllowed);
        Assert.True(next.Shortcut!.IsAllowed);
        Assert.Null(copy.Shortcut);
        Assert.Single(shell.Commands, command => command.Shortcut == previous.Shortcut);
        Assert.Single(shell.Commands, command => command.Shortcut == next.Shortcut);

        // Ohne Sitzung gibt es keinen Verlauf.
        Assert.False(previous.IsAvailable);
        Assert.False(copy.IsAvailable);
    }

    [Fact]
    public void Each_command_asks_the_terminal_page_through_its_own_request()
    {
        var shell = TestShell.Create(out _);
        shell.OpenSession(shell.Profiles[0]);
        List<UiRequest> asked = [];
        shell.UiRequested += asked.Add;

        shell.RunCommand("terminal.previousCommand");
        shell.RunCommand("terminal.nextCommand");
        shell.RunCommand("terminal.copyLastOutput");

        Assert.Equal([UiRequest.PreviousCommand, UiRequest.NextCommand, UiRequest.CopyLastOutput], asked);
    }

    [Fact]
    public void The_page_is_told_where_to_jump_and_asked_for_the_output_under_the_names_it_reads()
    {
        var back = JsonDocument.Parse(TerminalMessages.JumpToCommand("s1", previous: true)).RootElement;
        Assert.Equal(("jump", "s1", "previous"), (back.GetProperty("type").GetString(), back.GetProperty("id").GetString(), back.GetProperty("data").GetString()));
        Assert.Equal("next", JsonDocument.Parse(TerminalMessages.JumpToCommand("s1", previous: false)).RootElement.GetProperty("data").GetString());

        var output = JsonDocument.Parse(TerminalMessages.CopyOutput("s1")).RootElement;
        Assert.Equal(("copyOutput", "s1"), (output.GetProperty("type").GetString(), output.GetProperty("id").GetString()));
    }

    [Fact]
    public void The_output_from_the_page_is_server_text_and_arrives_without_control_characters()
    {
        var copied = Assert.IsType<WebMessage.CommandOutput>(TerminalMessages.Parse("""{"type":"output","id":"s1","data":"line 1\n\u001b[31mred\u0007‮tail","found":true}"""));
        Assert.Equal("line 1\n[31mredtail", copied.Content);
        Assert.True(copied.Finished);

        // Ohne fertigen Befehl: leer und nicht gefunden.
        var none = Assert.IsType<WebMessage.CommandOutput>(TerminalMessages.Parse("""{"type":"output","id":"s1","data":""}"""));
        Assert.Equal((string.Empty, false), (none.Content, none.Finished));

        // Zu lang, ohne Kennung oder ohne Text: nichts.
        Assert.Null(TerminalMessages.Parse(JsonSerializer.Serialize(new { type = "output", id = "s1", data = new string('x', RichCopy.MaxLength + 1) })));
        Assert.Null(TerminalMessages.Parse("""{"type":"output","data":"x"}"""));
        Assert.Null(TerminalMessages.Parse("""{"type":"output","id":"s1"}"""));

        Assert.Equal(new WebMessage.NoCommandMarks("s1"), TerminalMessages.Parse("""{"type":"noMarks","id":"s1"}"""));
        Assert.Null(TerminalMessages.Parse("""{"type":"noMarks"}"""));
    }

    [Theory]
    [InlineData(AppLanguage.German)]
    [InlineData(AppLanguage.English)]
    [InlineData(AppLanguage.French)]
    [InlineData(AppLanguage.Spanish)]
    public void The_help_names_both_shortcuts_and_shows_the_lines_for_bash_and_zsh_in_every_language(AppLanguage language)
    {
        L.Init(language);
        var shell = TestShell.Create(out _);
        L.Init(language);

        var topic = Assert.Single(HelpContent.Topics(shell.Commands), topic => topic.Title == L.Get("HelpShellIntegrationTitle"));

        var previous = shell.Commands.Single(command => command.Id == "terminal.previousCommand").Shortcut!.Display;
        var next = shell.Commands.Single(command => command.Id == "terminal.nextCommand").Shortcut!.Display;
        Assert.Contains(previous, topic.Text, StringComparison.Ordinal);
        Assert.Contains(next, topic.Text, StringComparison.Ordinal);
        Assert.EndsWith(HelpContent.ShellIntegrationLines, topic.Text, StringComparison.Ordinal);
        Assert.Contains("OSC 133", topic.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_lines_for_bash_and_zsh_send_the_marks_the_page_reads()
    {
        var lines = HelpContent.ShellIntegrationLines;

        // bash: D mit dem Wert und A vor jeder Eingabeaufforderung, C vor der Ausgabe – und was vorher in
        // PROMPT_COMMAND stand, bleibt.
        Assert.Contains("""PROMPT_COMMAND='printf "\033]133;D;%s\007\033]133;A\007" "$?"'"${PROMPT_COMMAND:+;$PROMPT_COMMAND}" """.TrimEnd(), lines, StringComparison.Ordinal);
        Assert.Contains("""PS0=$'\033]133;C\007'""", lines, StringComparison.Ordinal);

        // zsh: der eigene Haken zuerst, sonst nennte $? den Wert eines anderen Hakens.
        Assert.Contains("precmd_functions=(_nx_precmd $precmd_functions)", lines, StringComparison.Ordinal);
        Assert.Contains("""print -n "\e]133;C\a" """.TrimEnd(), lines, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', lines);
    }

    [Fact]
    public void Each_new_text_of_the_shell_integration_is_there_in_every_language()
    {
        string[] keys = ["CmdPreviousCommand", "CmdNextCommand", "CmdCopyLastOutput", "CopiedOutput", "CommandOutputEmpty", "NoFinishedCommand", "CommandMarksMissing", "HelpShellIntegrationTitle", "HelpShellIntegrationText"];
        foreach (var key in keys)
        {
            List<string> texts = [];
            foreach (var language in new[] { AppLanguage.German, AppLanguage.English, AppLanguage.French, AppLanguage.Spanish })
            {
                L.Init(language);
                var text = L.Get(key);
                Assert.NotEqual(key, text);
                texts.Add(text);
            }

            Assert.Equal(4, texts.Distinct().Count());
        }
    }

    /// <summary>
    /// Die Zeile für „Terminal-Ordner folgen“ ergänzt PROMPT_COMMAND: Ersetzte sie es, verlöre Oh My Bash seine Eingabeaufforderung.
    /// </summary>
    [Fact]
    public void The_line_that_reports_the_folder_keeps_what_the_prompt_command_was()
    {
        Assert.EndsWith("""PROMPT_COMMAND="_nx_cwd${PROMPT_COMMAND:+;$PROMPT_COMMAND}" """.TrimEnd(), HelpContent.FollowLines, StringComparison.Ordinal);
        Assert.Contains("local s=$?;", HelpContent.FollowLines, StringComparison.Ordinal);
        Assert.Contains("${PWD//%/%25}", HelpContent.FollowLines, StringComparison.Ordinal);

        var topic = Assert.Single(HelpContent.Topics([]), topic => topic.Title == L.Get("SftpFollowShell"));
        Assert.EndsWith(HelpContent.FollowLines, topic.Text, StringComparison.Ordinal);
    }
}
