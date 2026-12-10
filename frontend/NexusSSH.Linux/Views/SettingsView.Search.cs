using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Styling;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.Linux.Views;

// Suche und Vorgaben, wie unter Windows: Das Suchfeld oben zeigt aus allen Bereichen nur die Zeilen, die zum Getippten passen (verglichen
// wird in Core, SettingsSearch). Und jede Zeile, deren Einstellung nicht mehr auf der Vorgabe steht, bekommt rechts einen Knopf „Zurück
// zur Vorgabe“ – der Knopf ist zugleich die Marke. Zu welcher Einstellung eine Zeile gehört, steht im XAML an ihr (Tag="set:<Schlüssel>").
public sealed partial class SettingsView
{
    private const string SettingTag = "set:";

    private readonly List<(string Key, Button Reset)> _marks = [];

    private (string Name, StackPanel Page, ListBoxItem Nav)[] Pages
    {
        get
        {
            var pages = new Dictionary<string, StackPanel>(StringComparer.Ordinal)
            {
                ["General"] = PageGeneral,
                ["Look"] = PageLook,
                ["Connections"] = PageConnections,
                ["Alerts"] = PageAlerts,
                ["Terminal"] = PageTerminal,
                ["Files"] = PageFiles,
                ["Shortcuts"] = PageShortcuts,
                ["Data"] = PageData,
                ["Extensions"] = PageExtensions,
                ["Mcp"] = PageMcp,
                ["About"] = PageAbout,
            };
            return [.. NavList.Items.OfType<ListBoxItem>().Select(nav => ((string)nav.Tag!, pages[(string)nav.Tag!], nav))];
        }
    }

    private bool IsSearching => (SearchBox.Text ?? string.Empty).Trim().Length > 0;

    /// <summary>Die Knöpfe „Zurück zur Vorgabe“, nach dem Schlüssel ihrer Zeile; die Tests sehen so hinein.</summary>
    internal IReadOnlyList<(string Key, Button Reset)> Marks => _marks;

    // Zeilen, auf die in dieser Fassung noch niemand hört (NotBuilt.LacksSetting), gibt es nicht: weder zu sehen noch für die Suche.
    // Bleibt ein Abschnitt leer, fällt er mit seiner Überschrift weg. Einmal, beim Aufbau, vor den Knöpfen.
    private void RemoveUnbuilt()
    {
        foreach (var (parent, row) in Pages.SelectMany(page => Placed(page.Page)).ToList())
        {
            if (row is Control { Tag: string tag } && tag.StartsWith(SettingTag, StringComparison.Ordinal) && NotBuilt.LacksSetting(tag[SettingTag.Length..]))
            {
                parent.Children.Remove(row);
            }
        }

        foreach (var (_, page, _) in Pages)
        {
            foreach (var card in page.Children.OfType<Border>().Where(card => card.Child is StackPanel { Children.Count: 0 }).ToList())
            {
                var index = page.Children.IndexOf(card);
                if (index > 0 && page.Children[index - 1] is TextBlock title)
                {
                    page.Children.Remove(title);
                }

                page.Children.Remove(card);
            }
        }
    }

    // Jede Zeile mit einem Schlüssel wandert in ein Raster mit einer zweiten Spalte für den Knopf. Einmal, beim Aufbau.
    private void AddResetButtons()
    {
        var tagged = Pages.SelectMany(page => Placed(page.Page))
            .Where(placed => placed.Child is Control { Tag: string tag } && tag.StartsWith(SettingTag, StringComparison.Ordinal))
            .ToList();
        foreach (var (parent, row) in tagged)
        {
            var key = ((string)row.Tag!)[SettingTag.Length..];
            var name = $"{L.Get("SettingReset")}: {Label(row)}";
            var reset = new Button
            {
                Theme = Application.Current?.FindResource("TitleButtonStyle") as ControlTheme,
                VerticalAlignment = VerticalAlignment.Top,
                IsVisible = false,

                // Ein Zeichen statt einer Linie: Es nimmt die Farbe des Knopfs auch unter der Maus an.
                Content = new TextBlock { Text = "↺", FontSize = 15 },
            };
            AutomationProperties.SetName(reset, name);
            ToolTip.SetTip(reset, name);
            reset.Click += (_, _) => _shell.ResetSetting(key);

            var index = parent.Children.IndexOf(row);
            parent.Children.RemoveAt(index);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            grid.Children.Add(row);
            Grid.SetColumn(reset, 1);
            grid.Children.Add(reset);
            parent.Children.Insert(index, grid);
            _marks.Add((key, reset));
        }
    }

    // Alle Panels unter einem Bereich, mit dem, was darin steht; auch im Inhalt eines Abschnitts (Border).
    private static IEnumerable<(Panel Parent, Control Child)> Placed(Panel panel)
    {
        foreach (var child in panel.Children.ToList())
        {
            yield return (panel, child);
            var inner = child is Border { Child: Panel content } ? content : child as Panel;
            if (inner is not null)
            {
                foreach (var below in Placed(inner))
                {
                    yield return below;
                }
            }
        }
    }

    private void ShowMarks()
    {
        foreach (var (key, reset) in _marks)
        {
            reset.IsVisible = !_shell.IsDefaultSetting(key);
        }
    }

    private void OnSearchChanged()
    {
        var query = (SearchBox.Text ?? string.Empty).Trim();
        if (query.Length > 0)
        {
            // Profile können sich geändert haben, während die MCP-Seite verborgen war – vor dem Filtern nachziehen.
            ShowMcpServers();
        }

        var found = false;
        foreach (var (_, page, nav) in Pages)
        {
            if (query.Length == 0)
            {
                ShowAll(page);
                continue;
            }

            // Passt schon der Name des Bereichs, gehört alles darin zum Fund.
            var any = Filter(page, query, SettingsSearch.Matches(nav.Content as string, query));
            page.IsVisible = any;
            found |= any;
        }

        if (query.Length == 0)
        {
            ShowChosenPage();
        }

        SearchEmpty.IsVisible = query.Length > 0 && !found;
        PageScroll.Offset = default;
    }

    // Ein Bereich besteht aus Abschnitten (Border), manche mit einer Überschrift davor; ein Abschnitt aus Zeilen.
    private static bool Filter(StackPanel page, string query, bool whole)
    {
        var any = false;
        TextBlock? title = null;
        foreach (var child in page.Children)
        {
            if (child is TextBlock heading)
            {
                title = heading;
                heading.IsVisible = false;
                continue;
            }

            if (child is not Border card)
            {
                continue;
            }

            var all = whole || SettingsSearch.Matches(title?.Text, query);
            var shown = false;
            if (card.Child is StackPanel rows)
            {
                foreach (var row in rows.Children)
                {
                    var match = all || SettingsSearch.Matches(TextOf(row), query);
                    row.IsVisible = match;
                    shown |= match;
                }
            }
            else if (card.Child is { } single)
            {
                shown = all || SettingsSearch.Matches(TextOf(single), query);
            }

            card.IsVisible = shown;
            title?.IsVisible = shown;
            any |= shown;
            title = null;
        }

        return any;
    }

    private static void ShowAll(StackPanel page)
    {
        foreach (var child in page.Children)
        {
            child.IsVisible = true;
            if (child is Border { Child: StackPanel rows })
            {
                foreach (var row in rows.Children)
                {
                    row.IsVisible = true;
                }
            }
        }
    }

    // Der erste Text einer Zeile: ihr Name für den Knopf „Zurück zur Vorgabe“.
    private static string Label(Control row)
        => Texts(row).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text))?.Trim() ?? string.Empty;

    private static string TextOf(Control row) => string.Join(' ', Texts(row));

    // Alles Lesbare an einem Element und darunter: Texte und Beschriftungen.
    private static IEnumerable<string> Texts(Control element)
    {
        switch (element)
        {
            case TextBlock text:
                yield return text.Text ?? string.Empty;
                break;
            case ContentControl { Content: string content }:
                yield return content;
                break;
            case Border { Child: { } child }:
                foreach (var text in Texts(child))
                {
                    yield return text;
                }

                break;
            case Panel panel:
                foreach (var text in panel.Children.SelectMany(Texts))
                {
                    yield return text;
                }

                break;
        }
    }
}
