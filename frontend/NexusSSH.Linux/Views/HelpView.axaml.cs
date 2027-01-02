using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Die Hilfe-Seite (<see cref="ShellViewModel.IsHelpOpen"/>): Neues, Handgriffe, Tastenkürzel. Der Inhalt kommt aus <see cref="HelpContent"/>;
/// die Kürzel darin sind die, die gelten – ändert der Benutzer eines, entsteht beides neu.
/// </summary>
public sealed partial class HelpView : UserControl
{
    private readonly ShellViewModel _shell;

    // Wer die Tastenkürzel verlangt hat (ShowShortcuts), steht danach in ihrer Liste – bis die Seite zugeht.
    private bool _atShortcuts;

    internal HelpView(ShellViewModel shell)
    {
        _shell = shell;
        InitializeComponent();
        NewsTitle.Text = L.Get("HelpNewsTitle", typeof(HelpView).Assembly.GetName().Version?.ToString(2) ?? "?");
        AutomationProperties.SetName(NewsList, NewsTitle.Text);
        var news = HelpContent.WhatsNew();
        NewsList.ItemsSource = news;
        NewsTitle.IsVisible = NewsSection.IsVisible = news.Count > 0;
        // Mit Frist: Eine Zwischenablage, die nicht antwortet, hielte sonst ewig fest, was Strg+C angestoßen hat.
        SetClipboard = text => ManagePages.CopyAsync(this, text);
        PickSave = name => FilePicks.SaveAsync(TopLevel.GetTopLevel(this), L.Get("HelpShortcutsSave").TrimEnd('…', ' '), name, L.Get("HelpShortcutsPage"), [".html"]);

        foreach (var list in Lists)
        {
            // Eine Sprachausgabe liest die ganze Zeile; wird die Liste neu gefüllt, bleibt der Fokus in ihr.
            list.ContainerPrepared += (_, e) => AutomationProperties.SetName(e.Container, e.Container.DataContext?.ToString() ?? string.Empty);
            list.ContainerClearing += (_, e) =>
            {
                if (e.Container.IsKeyboardFocusWithin)
                {
                    list.Focus();
                }
            };
        }

        Fill();
        HelpCloseButton.Click += (_, _) => _shell.IsHelpOpen = false;
        SaveShortcutsButton.Click += (_, _) => _ = SaveShortcutsAsync();
        TopicList.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button { Tag: string line } button)
            {
                _ = CopyLineAsync(button, line);
            }
        });
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Bubble);
        _shell.PropertyChanged += OnShellChanged;
    }

    /// <summary>Legt die Zeilen in die Zwischenablage; die Tests merken sie sich.</summary>
    internal Func<string, Task<bool>> SetClipboard { get; set; }

    /// <summary>Wohin die Kürzel zum Drucken gespeichert werden; die Tests antworten selbst. <c>null</c>: abgebrochen.</summary>
    internal Func<string, Task<string?>> PickSave { get; set; }

    private ListBox[] Lists => [NewsList, TopicList, ShortcutList];

    /// <summary>
    /// Beim Öffnen: in die Handgriffe, wie man eine Seite liest – nicht auf das ×, das sie gleich wieder schlösse. Wer die Tastenkürzel
    /// verlangt hat, in deren Liste.
    /// </summary>
    internal void FocusFirst() => FocusList(_atShortcuts ? ShortcutList : TopicList);

    internal void Release() => _shell.PropertyChanged -= OnShellChanged;

    private static void FocusList(ListBox list)
    {
        if (list.ItemCount == 0)
        {
            list.Focus();
            return;
        }

        list.SelectedIndex = Math.Max(list.SelectedIndex, 0);
        list.ScrollIntoView(list.SelectedIndex);
        (list.ContainerFromIndex(list.SelectedIndex) ?? (Control)list).Focus(NavigationMethod.Directional);
    }

    private void Fill()
    {
        TopicList.ItemsSource = HelpContent.Topics(_shell.Commands);
        ShortcutList.ItemsSource = HelpContent.Shortcuts(_shell.Commands);
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.Commands):
                Fill();
                break;

            case nameof(ShellViewModel.IsHelpOpen) when !_shell.IsHelpOpen:
                _atShortcuts = false;
                break;

            // Die Hilfe ist schon aufgegangen (IsHelpOpen kommt vorher); gerollt wird, wenn sie steht.
            case nameof(ShellViewModel.ShortcutsWanted):
                _atShortcuts = true;
                Dispatcher.UIThread.Post(ShowShortcuts, DispatcherPriority.Loaded);
                break;
        }
    }

    private void ShowShortcuts()
    {
        if (!_shell.IsHelpOpen || !IsEffectivelyVisible)
        {
            return;
        }

        ShortcutsTitle.BringIntoView();
        if (TopLevel.GetTopLevel(this) is Window window && !WindowLock.IsLocked(window))
        {
            FocusList(ShortcutList);
        }
    }

    // Der Knopf sagt selbst, dass es geschah – auch einer Sprachausgabe, denn er hat den Fokus.
    private async Task CopyLineAsync(Button button, string line)
    {
        try
        {
            if (await SetClipboard(line))
            {
                button.Content = L.Get("HelpLineCopied");
            }
        }
        catch (Exception error)
        {
            // Bewusst jede Ausnahme: Niemand wartet auf die Aufgabe, und eine Zwischenablage, die scheitert, soll die App nicht beenden.
            _shell.Log(error.Message, LogSeverity.Warning);
        }
    }

    // Die Kürzel als Seite zum Drucken: schlichtes HTML (HelpContent.ShortcutsHtml), wohin, fragt der Dialog.
    private async Task SaveShortcutsAsync()
    {
        try
        {
            if (await PickSave("NexusSSH-" + L.Get("HelpShortcutsFile")) is not { } path)
            {
                return;
            }

            try
            {
                await File.WriteAllTextAsync(path, HelpContent.ShortcutsHtml(_shell.Commands, "NexusSSH – " + L.Get("HelpShortcutsTitle")));
                _shell.Log(L.Get("HelpShortcutsSaved", Core.Format.Visible(path)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _shell.Log(L.Get("HelpShortcutsNotSaved", error.Message), LogSeverity.Warning);
            }
        }
        catch (Exception error)
        {
            // Bewusst jede Ausnahme: Niemand wartet auf die Aufgabe, und ein Fehler beim Wählen soll die App nicht beenden.
            _shell.Log(L.Get("HelpShortcutsNotSaved", error.Message), LogSeverity.Warning);
        }
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            _shell.IsHelpOpen = false;
            e.Handled = true;
        }
        else if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control && Lists.FirstOrDefault(list => list.IsKeyboardFocusWithin) is { SelectedItem: { } item })
        {
            // Was in der Zeile steht, wie eine Sprachausgabe es liest – bei den Handgriffen samt den Zeilen für die Shell.
            _ = SetClipboard(item is HelpTopic topic ? $"{topic.Title}\n{topic.Text}" : item.ToString() ?? string.Empty);
            e.Handled = true;
        }
    }
}
