using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NexusSSH.Core;
using NexusSSH.Core.Extensions;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Plugins;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Dialogs;

// Was von außen kommt oder hinausgeht: die Vorschau eines Erweiterungspakets und eines Plugins vor dem Installieren, „Als Paket
// speichern“, und die Fragen nach einem Befehl – eines KI-Programms, eines Plugins, eines Pakets. Dieselben Felder und Regeln wie unter
// Windows (DialogService dort): Vorgabe ist immer „Abbrechen“ bzw. „Ablehnen“, und was von außen kommt, steht nur gesäubert da.
internal sealed partial class DialogService
{
    // So oft wird die Zeit nachgeführt, die einer Frage nach einem Befehl bleibt.
    private static readonly TimeSpan TickEvery = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Die Vorschau eines Erweiterungspakets vor dem Installieren: wer es gemacht hat, was drin ist – die Befehle mit ihrem ganzen Text –,
    /// und ob es ein installiertes ersetzt. <c>true</c>: installieren.
    /// </summary>
    public async Task<bool> ConfirmExtensionAsync(Window window, ExtensionPackage package, ExtensionPackage? installed)
        => await ShowAsync(() => ExtensionDialog(package, installed), window, null, CancellationToken.None) is true;

    internal static FormDialog ExtensionDialog(ExtensionPackage package, ExtensionPackage? installed)
    {
        var content = new StackPanel { Spacing = 8, MaxWidth = 500 };
        content.Children.Add(Strong(Byline(package.Name, package.Version, package.Author)));
        if (package.Description.Length > 0)
        {
            content.Children.Add(Message(package.Description));
        }

        content.Children.Add(Hint(package.Summary));
        if (installed is not null)
        {
            content.Children.Add(Message(L.Get("ExtensionReplaces", Format.Visible(installed.Version))));
        }

        var details = new StackPanel { Spacing = 4 };
        if (package.Themes.Count > 0)
        {
            details.Children.Add(Uncut($"{L.Get("ExtensionThemes")}: {string.Join(", ", package.Themes.Select(theme => Format.Visible(theme.Name)))}"));
        }

        // Jeder Befehl mit seinem ganzen Text, jedes Zeichen sichtbar: So kommt er später ins Terminal.
        foreach (var snippet in package.Snippets)
        {
            details.Children.Add(new TextBlock { Text = Format.Visible(snippet.Name) + (snippet.Run ? " ⏎" : string.Empty), Margin = new(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
            details.Children.Add(Command(snippet.Text));
        }

        if (package.Highlights.Count > 0)
        {
            details.Children.Add(Uncut($"{L.Get("ExtensionHighlights")}: {string.Join(", ", package.Highlights.Select(rule => $"{rule.Color} {rule.Pattern}"))}"));
        }

        if (package.Completions.Count > 0)
        {
            details.Children.Add(Uncut($"{L.Get("ExtensionCompletions")}: {string.Join(", ", package.Completions.Select(table => table.Command))}"));
        }

        content.Children.Add(new ScrollViewer { Content = details, MaxHeight = 280 });
        content.Children.Add(Hint(L.Get("ExtensionFromOutside")));

        // Wie unter Windows: Den Fokus hat „Abbrechen“, und Enter installiert nichts.
        return new FormDialog(L.Get("ExtensionPreviewTitle"), content, (installed is null ? L.Get("ExtensionInstall") : L.Get("ExtensionReplace"), () => true))
        {
            ConfirmsOnEnter = false,
        };
    }

    /// <summary>
    /// Die Vorschau eines Plugins vor dem Installieren: wer es gemacht hat, was es tut, seine Prüfsumme und die Rechte, die es erbittet –
    /// jedes zum Anhaken, von Haus aus keines. Liefert die gewährten Rechte, <c>null</c> bei Abbruch.
    /// </summary>
    public async Task<IReadOnlyList<string>?> ConfirmPluginAsync(Window window, PluginManifest manifest, PluginInspection inspection, InstalledPlugin? installed)
        => await ShowAsync(() => PluginDialog(manifest, inspection, installed), window, null, CancellationToken.None) as IReadOnlyList<string>;

    internal static FormDialog PluginDialog(PluginManifest manifest, PluginInspection inspection, InstalledPlugin? installed)
    {
        var content = new StackPanel { Spacing = 8, MaxWidth = 500 };
        content.Children.Add(Strong(Byline(manifest.Name, manifest.Version, manifest.Author)));
        if (manifest.Description.Length > 0)
        {
            content.Children.Add(Message(manifest.Description));
        }

        foreach (var line in ShellViewModel.PluginLines(manifest))
        {
            content.Children.Add(Uncut(line));
        }

        if (installed is not null)
        {
            content.Children.Add(Message(L.Get("ExtensionReplaces", Format.Visible(installed.Manifest.Version))));
        }

        content.Children.Add(Hint(L.Get("PluginBase")));
        content.Children.Add(Message(manifest.Permissions.Count > 0 ? L.Get("PluginPermissionsAsked") : L.Get("PluginNoPermissionsAsked")));
        var boxes = new List<(string Permission, CheckBox Box)>();
        foreach (var permission in manifest.Permissions)
        {
            // Von Haus aus nichts gewährt – auch nicht beim Ersetzen: Neue Rechte gibt es nur angehakt.
            var name = ShellViewModel.PermissionName(permission);
            var box = new CheckBox { Content = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap }, IsChecked = installed?.Has(permission) == true };
            AutomationProperties.SetName(box, name);
            boxes.Add((permission, box));
            content.Children.Add(box);
        }

        content.Children.Add(Hint(L.Get("PluginCode")));
        var sha = new SelectableTextBlock { Text = L.Get("PluginSha", inspection.Sha256), TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        Mono(sha);
        content.Children.Add(sha);
        return new FormDialog(
            L.Get("PluginPreviewTitle"),
            content,
            (installed is null ? L.Get("ExtensionInstall") : L.Get("ExtensionReplace"), () => (IReadOnlyList<string>)[.. boxes.Where(entry => entry.Box.IsChecked == true).Select(entry => entry.Permission)]))
        {
            ConfirmsOnEnter = false,
        };
    }

    /// <summary>Was ein Plugin zeigen will: Text und Tabelle, gesäubert und erst gezeigt, wenn die App vorn ist.</summary>
    public async Task ShowPluginViewAsync(string plugin, PluginView view)
        => await ShowAsync(() => PluginViewDialog(plugin, view), null, null, CancellationToken.None);

    internal static FormDialog PluginViewDialog(string plugin, PluginView view)
    {
        var content = new StackPanel { Spacing = 10, MaxWidth = 500 };
        if (view.Text.Length > 0)
        {
            content.Children.Add(new SelectableTextBlock { Text = Format.VisibleText(view.Text), TextWrapping = TextWrapping.Wrap });
        }

        if (view.Rows.Count > 0)
        {
            var table = new Grid { ColumnSpacing = 16, RowSpacing = 4 };
            var columns = Math.Max(view.Columns.Count, view.Rows.Max(row => row.Count));
            for (var column = 0; column < columns; column++)
            {
                table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            }

            var line = 0;
            void Add(IReadOnlyList<string> cells, bool head)
            {
                table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (var column = 0; column < cells.Count && column < columns; column++)
                {
                    var cell = new SelectableTextBlock { Text = Format.VisibleText(cells[column]) };
                    if (head)
                    {
                        cell.FontWeight = FontWeight.SemiBold;
                    }

                    Grid.SetRow(cell, line);
                    Grid.SetColumn(cell, column);
                    table.Children.Add(cell);
                }

                line++;
            }

            if (view.Columns.Count > 0)
            {
                Add(view.Columns, head: true);
            }

            foreach (var row in view.Rows)
            {
                Add(row, head: false);
            }

            content.Children.Add(new ScrollViewer { Content = table, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto });
        }

        var shownPlugin = Format.VisibleText(plugin);
        var shownTitle = Format.VisibleText(view.Title);
        var heading = shownTitle.Length > 0 ? L.Get("PluginViewTitle", shownPlugin, shownTitle) : shownPlugin;
        return new FormDialog(heading, content, first: null)
        {
            ConfirmsOnEnter = false,
        };
    }

    /// <summary>
    /// Was in ein eigenes Paket kommt: Name, Autor und welche Teile – nur, wovon es etwas gibt. <c>null</c> bei Abbruch.
    /// </summary>
    public async Task<(string Name, string Author, bool Themes, bool Snippets, bool Highlights)?> AskOwnPackageAsync(Window window, AppSettings settings, int highlights)
        => await ShowAsync(() => OwnPackageDialog(settings, highlights), window, null, CancellationToken.None) is ValueTuple<string, string, bool, bool, bool> chosen ? chosen : null;

    internal static FormDialog OwnPackageDialog(AppSettings settings, int highlights)
    {
        var name = new TextBox { Text = L.Get("ExtensionNameSuggestion"), MaxLength = 80, Name = "PackageNameBox" };
        var author = new TextBox { MaxLength = 80, Name = "PackageAuthorBox" };
        AutomationProperties.SetName(name, L.Get("ExtensionName"));
        AutomationProperties.SetName(author, L.Get("ExtensionAuthor"));
        var themes = Part(L.Get("ExtensionThemes"), settings.CustomThemes.Count > 0);
        var snippets = Part(L.Get("ExtensionSnippets"), settings.Snippets.Count > 0);
        var rules = Part(L.Get("ExtensionHighlights"), highlights > 0);
        var content = new StackPanel { Spacing = 8, MinWidth = 400, MaxWidth = 500 };
        content.Children.Add(new TextBlock { Text = L.Get("ExtensionName") });
        content.Children.Add(name);
        content.Children.Add(new TextBlock { Text = L.Get("ExtensionAuthor") });
        content.Children.Add(author);
        content.Children.Add(themes);
        content.Children.Add(snippets);
        content.Children.Add(rules);
        content.Children.Add(Hint(L.Get("ExtensionSaveHint")));

        var dialog = new FormDialog(
            L.Get("ExtensionSaveOwn"),
            content,
            (L.Get("ExtensionSaveAction"), () => ((name.Text ?? string.Empty).Trim(), (author.Text ?? string.Empty).Trim(), themes.IsChecked == true, snippets.IsChecked == true, rules.IsChecked == true)),
            focus: name);
        void Check() => dialog.CanConfirm = (name.Text ?? string.Empty).Trim().Length > 0 && (themes.IsChecked == true || snippets.IsChecked == true || rules.IsChecked == true);
        name.TextChanged += (_, _) => Check();
        foreach (var box in (CheckBox[])[themes, snippets, rules])
        {
            box.IsCheckedChanged += (_, _) => Check();
        }

        Check();
        return dialog;

        static CheckBox Part(string text, bool any)
        {
            var box = new CheckBox { Content = text, IsChecked = any, IsEnabled = any };
            AutomationProperties.SetName(box, text);
            return box;
        }
    }

    /// <summary>
    /// Fragt, ob ein Befehl eines KI-Programms oder eines Plugins laufen darf. Der Befehl steht ganz da, jedes Zeichen sichtbar. Vorgabe ist
    /// „Ablehnen“, und die Frage ging von selbst auf (die ersten Tasten gelten ihr nicht); schließt sie ohne Antwort oder fällt
    /// <paramref name="cancellation"/>, heißt das „nein“. Was von der Frist bleibt, steht am Knopf und als Balken – die Frist selbst hält
    /// der Aufrufer. „Immer erlauben“ gibt genau diesen Text frei, nie für ein Plugin.
    /// </summary>
    public async Task<CommandAnswer> ConfirmCommandAsync(CommandQuestion question, CancellationToken cancellation)
    {
        try
        {
            return await ShowAsync(() => Paused(CommandDialog(question)), null, null, cancellation) as CommandAnswer? ?? CommandAnswer.Decline;
        }
        catch (OperationCanceledException)
        {
            return CommandAnswer.Decline;
        }
    }

    internal FormDialog CommandDialog(CommandQuestion question)
    {
        var total = Math.Max(1, (question.Until - _time.GetUtcNow()).TotalSeconds);
        var left = new ProgressBar { Maximum = total, Value = total, MinWidth = 0, Name = "CommandTimeLeft" };
        AutomationProperties.SetName(left, L.Get("McpCommandTimeLeft"));
        var content = new StackPanel { Spacing = 8, MaxWidth = 500 };
        content.Children.Add(Message(question.Plugin is { } plugin
            ? L.Get("PluginCommandHint", Format.Visible(plugin))
            : question.InTerminal ? L.Get("McpCommandHintTerminal") : L.Get("McpCommandHint")));
        content.Children.Add(Command(question.Command));
        content.Children.Add(Hint(question.Plugin is null ? L.Get("McpCommandAlwaysHint") : L.Get("PluginCommandOnce")));
        content.Children.Add(left);

        // Ein Plugin bekommt keine dauerhafte Freigabe: Jeder seiner Befehle wird gefragt.
        var dialog = new FormDialog(
            L.Get("McpCommandTitle", question.Server),
            content,
            (L.Get("McpCommandRun"), () => CommandAnswer.Run),
            question.Plugin is null ? (L.Get("McpCommandAlways"), () => CommandAnswer.Always) : null)
        {
            ConfirmsOnEnter = false,
        };

        void Tick()
        {
            var remaining = question.Until - _time.GetUtcNow();
            remaining = remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
            dialog.CancelText = L.Get("McpCommandDeclineIn", remaining.ToString(@"m\:ss", CultureInfo.InvariantCulture));
            left.Value = Math.Min(total, remaining.TotalSeconds);
        }

        Tick();
        var timer = new DispatcherTimer { Interval = TickEvery };
        timer.Tick += (_, _) => Tick();
        dialog.Opened += (_, _) => timer.Start();
        dialog.Closed += (_, _) => timer.Stop();
        return dialog;
    }

    /// <summary>
    /// Ein gespeicherter Befehl aus einem Erweiterungspaket soll ins Terminal: erst fragen, mit dem ganzen Text, jedes Zeichen sichtbar.
    /// Vorgabe ist „Abbrechen“; „Immer erlauben“ gibt genau diesen Text aus diesem Paket frei.
    /// </summary>
    public async Task<CommandAnswer> ConfirmPackCommandAsync(string package, string name, string command)
        => await ShowAsync(() => PackCommandDialog(package, name, command), null, null, CancellationToken.None) as CommandAnswer? ?? CommandAnswer.Decline;

    internal static FormDialog PackCommandDialog(string package, string name, string command)
    {
        var content = new StackPanel { Spacing = 8, MaxWidth = 500 };
        content.Children.Add(Message(L.Get("ExtensionCommandText", Format.Visible(name))));
        content.Children.Add(Command(command));
        return new FormDialog(
            L.Get("ExtensionCommandTitle", package),
            content,
            (L.Get("ExtensionCommandRun"), () => CommandAnswer.Run),
            (L.Get("ExtensionCommandAlways"), () => CommandAnswer.Always))
        {
            ConfirmsOnEnter = false,
        };
    }

    private static string Byline(string name, string version, string author)
    {
        var (shown, by) = (Format.Visible(name), Format.Visible(author));
        return by.Length > 0 ? L.Get("ExtensionTitleBy", shown, Format.Visible(version), by) : L.Get("ExtensionTitle", shown, Format.Visible(version));
    }

    private static TextBlock Strong(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = 500 };

    // Listen in der Vorschau: gesäubert, aber nicht nach 600 Zeichen abgeschnitten – vor der Freigabe muss alles sichtbar sein.
    private static TextBlock Uncut(string text) => new() { Text = Format.VisibleText(text), TextWrapping = TextWrapping.Wrap, MaxWidth = 500 };

    // Ein Befehl, wie er laufen würde: Zeile für Zeile, jedes Zeichen sichtbar, zum Markieren und Kopieren.
    private static SelectableTextBlock Command(string text)
    {
        var block = new SelectableTextBlock
        {
            Text = string.Join('\n', text.Split('\n').Select(Format.Visible)),
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        Mono(block);
        return block;
    }

    private static void Mono(TextBlock block) => block.Bind(TextBlock.FontFamilyProperty, block.GetResourceObservable("MonoFont"));
}
