using NexusSSH.Core.Mcp;
using NexusSSH.Core.Settings;

namespace NexusSSH.Core.Tests;

/// <summary>Die Zeile, mit der Claude Code den MCP-Server der App einträgt, und die Maße der kompakten Darstellung.</summary>
public sealed class McpSetupTests
{
    [Fact]
    public void Claude_code_starts_the_program_beside_the_app_quoted_as_the_shell_of_the_system_reads_it()
    {
        Assert.Equal(
            "claude mcp add --scope user nexusssh -- '/opt/NexusSSH/nexusssh-mcp'",
            McpSetup.ClaudeCommand("/opt/NexusSSH/", SystemKind.Linux));
        Assert.Equal(
            "claude mcp add --scope user nexusssh -- '/home/o'\\''brien/My Apps/$HOME/nexusssh-mcp'",
            McpSetup.ClaudeCommand("/home/o'brien/My Apps/$HOME", SystemKind.Linux));
        Assert.Equal(
            "claude mcp add --scope user nexusssh -- \"C:\\Program Files\\NexusSSH\\nexusssh-mcp.exe\"",
            McpSetup.ClaudeCommand("C:\\Program Files\\NexusSSH\\", SystemKind.Windows));
        Assert.Equal("/nexusssh-mcp", McpSetup.ProgramIn("/", SystemKind.Linux));
    }

    [Fact]
    public void The_compact_layout_has_the_measures_of_the_windows_app_and_is_denser_in_each()
    {
        Assert.Same(UiDensity.Compact, UiDensity.Of(compact: true));
        Assert.Same(UiDensity.Regular, UiDensity.Of(compact: false));
        Assert.Equal(new UiDensity(4, 6, 24, 2), UiDensity.Compact);
        Assert.Equal(new UiDensity(8, 10, null, null), UiDensity.Regular);
    }
}
