using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusSSH.Core;
using NexusSSH.Core.Extensions;
using NexusSSH.Core.Mcp;
using NexusSSH.Core.Plugins;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux;

// Vorschau von Paket und Plugin, „Als Paket speichern“, Ergebnis eines Plugins, die Fragen nach einem Befehl – und der Weg eines
// KI-Programms zur App, einmal ganz: ein Aufruf von „servers“ über den Socket, in der ausgelieferten Fassung durch nexusssh-mcp.
internal sealed partial class SelfTest
{
    // So lange hat das Programm für MCP-Programme für seine Antwort.
    private static readonly TimeSpan McpAnswer = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Wo der Selbsttest den Weg der KI prüft: der Socket und, wenn es neben der App liegt, das Programm, das ein MCP-Programm startet.
    /// Ohne Angabe ein Socket im eigenen Ordner, direkt angesprochen (die Tests).
    /// </summary>
    internal (string Socket, string? Program)? Mcp { get; init; }

    /// <summary>Der Weg der ausgelieferten Fassung: der Socket für diesen Datenordner und das Programm neben der App, wenn es da ist.</summary>
    internal static (string Socket, string? Program)? McpRoute(string dataFolder)
        => OperatingSystem.IsLinux() ? LinuxRoute(dataFolder) : null;

    [SupportedOSPlatform("linux")]
    private static (string Socket, string? Program)? LinuxRoute(string dataFolder)
    {
        if (McpSocket.PathFor(dataFolder) is not { } socket)
        {
            return null;
        }

        var program = McpSetup.ProgramIn(AppContext.BaseDirectory, SystemKind.Linux);
        return (socket, File.Exists(program) ? program : null);
    }

    // Einmal „servers“ über den Socket – wie ein KI-Programm es täte –, dann ist der KI-Zugriff wieder aus.
    private async Task<string?> McpAsync() => OperatingSystem.IsLinux() ? await McpOnLinuxAsync() : null;

    [SupportedOSPlatform("linux")]
    private async Task<string?> McpOnLinuxAsync()
    {
        var (socket, program) = Mcp ?? (Path.Combine(scratch, "mcp.sock"), null);
        var enabled = shell.McpEnabled;
        shell.WatchMcp((call, stop) => McpSocket.ListenAsync(socket, call, stop));
        shell.McpEnabled = true;
        try
        {
            var answer = program is not null
                ? await ThroughProgramAsync(program)
                : await McpSocket.CallAsync(socket, new McpCall(McpTools.Servers, "{}"), CancellationToken.None).WaitAsync(McpAnswer) is { } result
                    ? (result.IsError ? $"error: {result.Text}" : null)
                    : "nobody answered on the socket";
            return answer is null ? null : $"mcp: {answer}";
        }
        catch (TimeoutException)
        {
            return "mcp: no answer in time";
        }
        finally
        {
            shell.McpEnabled = enabled;
            shell.StopMcp();
        }
    }

    // Wie Claude Code: das Programm starten, eine Zeile JSON-RPC hinein, eine heraus. null, wenn die Antwort ein Ergebnis ohne Fehler ist.
    private static async Task<string?> ThroughProgramAsync(string program)
    {
        using var process = Process.Start(new ProcessStartInfo(program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        });
        if (process is null)
        {
            return "nexusssh-mcp did not start";
        }

        try
        {
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"servers","arguments":{}}}""");
            await process.StandardInput.FlushAsync();
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(McpAnswer);
            using var answer = JsonDocument.Parse(line ?? "null");
            return answer.RootElement is { ValueKind: JsonValueKind.Object } root
                && root.TryGetProperty("result", out var result)
                && !(result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True)
                    ? null
                    : $"nexusssh-mcp answered {line}";
        }
        catch (JsonException)
        {
            return "nexusssh-mcp answered no JSON";
        }
        finally
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(2000))
            {
                process.Kill();
            }
        }
    }

    // Die Dialoge von Paket, Plugin und Befehl; die Fragen nach einem Befehl gehen sonst erst auf, wenn die App vorn ist.
    private List<(string Name, Func<Task> Open)> PackageDialogs()
    {
        var package = new ExtensionPackage(
            "self.test", "self-test", "1.0.0", "self-test", "self-test", [], [new Snippet("self-test", "echo self-test", false)], [new HighlightRule("error", false, true, "red")], []);
        var manifest = PluginManifest.Parse("""{"format":1,"id":"self.test","name":"self-test","version":"1.0","permissions":["notify"],"commands":[{"id":"check","title":"self-test"}]}""", out _)!;
        var until = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(2);
        return
        [
            ("extension", () => dialogs.ConfirmExtensionAsync(window, package, null)),
            ("plugin", () => dialogs.ConfirmPluginAsync(window, manifest, new PluginInspection("{}", new string('0', 64)), null)),
            ("plugin view", () => dialogs.ShowInAsync(window, DialogService.PluginViewDialog("self-test", new PluginView("Result", "all fine", ["Mount", "Use"], [["/", "42%"]])))),
            ("own package", () => dialogs.AskOwnPackageAsync(window, new AppSettings(), 0)),
            ("command", () => dialogs.ShowInAsync(window, dialogs.CommandDialog(new CommandQuestion("self-test", "echo self-test", InTerminal: true, until)))),
            ("plugin command", () => dialogs.ShowInAsync(window, dialogs.CommandDialog(new CommandQuestion("self-test", "echo self-test", InTerminal: false, until, "self-test")))),
            ("pack command", () => dialogs.ShowInAsync(window, DialogService.PackCommandDialog("self-test", "self-test", "echo self-test"))),
        ];
    }
}
