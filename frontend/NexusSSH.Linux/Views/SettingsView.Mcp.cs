using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mcp;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

// KI-Zugriff über MCP, wie unter Windows: an und aus (von Haus aus aus), die Zeile für Claude Code, die freigegebenen Server, die Frist der
// Rückfrage und die Befehle, die ohne Rückfrage laufen dürfen. Die Regeln selbst stehen in Core (ShellViewModel.Mcp.cs).
public sealed partial class SettingsView
{
    private bool _fillingMcp;

    /// <summary>Legt Text in die Zwischenablage; die Tests merken ihn sich nur.</summary>
    internal Func<string, Task> SetClipboard { get; set; } = _ => Task.CompletedTask;

    private void PrepareMcp()
    {
        McpSetupText.Text = McpSetup.ClaudeCommand(AppContext.BaseDirectory, SystemKind.Linux);
        SetClipboard = text => ManagePages.CopyAsync(this, text);
        McpSetupCopyButton.Click += (_, _) => _ = Logged(SetClipboard(McpSetupText.Text ?? string.Empty));
        Choose(McpPromptBox, [.. AppSettings.McpPromptChoices.Select(PromptName)], index => _shell.McpPromptSeconds = AppSettings.McpPromptChoices[index]);
        McpAllowedClearButton.Click += (_, _) =>
        {
            _shell.ForgetMcpCommands();
            ShowMcpAllowed();

            // Der Knopf verschwindet mit der Liste; der Fokus bleibt auf der Seite.
            McpPromptBox.Focus();
        };
        ShowMcp();
        _shell.PropertyChanged += OnMcpChanged;
    }

    private void ReleaseMcp() => _shell.PropertyChanged -= OnMcpChanged;

    private static string PromptName(int seconds) => seconds switch
    {
        30 => L.Get("McpPrompt30"),
        60 => L.Get("McpPrompt60"),
        120 => L.Get("McpPrompt120"),
        _ => L.Get("McpPrompt300"),
    };

    private void OnMcpChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.IsSettingsOpen) when _shell.IsSettingsOpen:
            case nameof(ShellViewModel.ProfileGroups) when PageMcp.IsEffectivelyVisible:
                ShowMcpServers();
                break;

            case nameof(ShellViewModel.McpPromptSeconds) or nameof(ShellViewModel.ResettableSettings):
                ShowMcpPrompt();
                break;

            case nameof(ShellViewModel.McpAllowedCommandList):
                ShowMcpAllowed();
                break;
        }
    }

    private void ShowMcp()
    {
        ShowMcpPrompt();
        ShowMcpServers();
    }

    private void ShowMcpPrompt() => Fill(() => McpPromptBox.SelectedIndex = Math.Max(0, AppSettings.McpPromptChoices.ToList().IndexOf(_shell.McpPromptSeconds)));

    // Je Server ein Kästchen; sein Name kommt aus dem Profil und steht gesäubert da.
    private void ShowMcpServers()
    {
        _fillingMcp = true;
        try
        {
            McpServerList.Children.Clear();
            foreach (var profile in _shell.McpCandidates)
            {
                var name = Format.Visible(profile.Name);
                var box = new CheckBox { Content = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap }, IsChecked = _shell.IsMcpServer(profile) };
                AutomationProperties.SetName(box, name);
                var id = profile.Id;
                box.IsCheckedChanged += (_, _) =>
                {
                    if (!_fillingMcp)
                    {
                        _shell.SetMcpServer(id, box.IsChecked == true);
                        ShowMcpAllowed();
                    }
                };
                McpServerList.Children.Add(box);
            }

            McpServersNone.IsVisible = McpServerList.Children.Count == 0;
        }
        finally
        {
            _fillingMcp = false;
        }

        ShowMcpAllowed();
    }

    // Je erlaubtem Befehl eine Zeile: Server, der Text genau so, wie er läuft, und ein Knopf zum Entfernen.
    private void ShowMcpAllowed()
    {
        McpAllowedList.Children.Clear();
        foreach (var (server, entry) in _shell.McpAllowedCommandList)
        {
            var command = string.Join(" ⏎ ", entry.Command.Split('\n').Select(Format.Visible));
            var text = new SelectableTextBlock { Text = $"{Format.Visible(server.Name)}: {command}", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            text.Bind(TextBlock.FontFamilyProperty, text.GetResourceObservable("MonoFont"));
            var label = L.Get("McpAllowedRemove", command);
            var remove = new Button { Content = "✕", VerticalAlignment = VerticalAlignment.Top };
            AutomationProperties.SetName(remove, label);
            ToolTip.SetTip(remove, label);
            remove.Click += (_, _) =>
            {
                // Der Knopf verschwindet mit seiner Zeile; der Fokus geht zur nächsten, sonst zur Frist darüber.
                _shell.ForgetMcpCommand(entry);
                ShowMcpAllowed();
                Control next = McpAllowedList.Children is [Grid { Children: [_, Button first] }, ..] ? first : McpPromptBox;
                next.Focus();
            };

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            row.Children.Add(text);
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            McpAllowedList.Children.Add(row);
        }

        McpAllowedNone.IsVisible = McpAllowedList.Children.Count == 0;
        McpAllowedClearButton.IsVisible = McpAllowedList.Children.Count > 0;
    }
}
