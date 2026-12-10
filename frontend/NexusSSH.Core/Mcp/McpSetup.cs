namespace NexusSSH.Core.Mcp;

/// <summary>
/// Wie ein MCP-Programm den Server der App einträgt: Es startet <c>nexusssh-mcp</c> aus dem Ordner der App und spricht über stdin und
/// stdout mit ihm. Die Einstellungen zeigen die Zeile für Claude Code zum Kopieren.
/// </summary>
public static class McpSetup
{
    /// <summary>Der Name des Programms auf diesem System.</summary>
    public static string ProgramFile(SystemKind system) => system == SystemKind.Windows ? "nexusssh-mcp.exe" : "nexusssh-mcp";

    /// <summary>Das Programm im Ordner der App (<c>AppContext.BaseDirectory</c>).</summary>
    public static string ProgramIn(string folder, SystemKind system)
    {
        var separator = system == SystemKind.Windows ? '\\' : '/';
        var trimmed = folder.TrimEnd(separator, '/');
        return (trimmed.Length == 0 && folder.Length > 0 ? folder[..1] : trimmed + separator) + ProgramFile(system);
    }

    /// <summary>
    /// Die Zeile, mit der Claude Code den Server für alle Projekte des Benutzers einträgt. Der Pfad steht so in Anführungszeichen, wie
    /// die Shell des Systems sie liest: unter Windows in doppelten, unter Linux in einfachen – darin ist kein Zeichen besonders, nur das
    /// einfache selbst, und das steht als <c>'\''</c> da.
    /// </summary>
    public static string ClaudeCommand(string folder, SystemKind system)
    {
        var program = ProgramIn(folder, system);
        var quoted = system == SystemKind.Windows ? $"\"{program}\"" : $"'{program.Replace("'", @"'\''", StringComparison.Ordinal)}'";
        return $"claude mcp add --scope user nexusssh -- {quoted}";
    }
}
