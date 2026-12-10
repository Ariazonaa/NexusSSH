using System.ComponentModel;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Zeigt, was <see cref="ShellViewModel.Logs"/> hält. Gelesen, gefiltert und gezählt wird in Core (<see cref="ServerLogsViewModel"/>); die
/// Ansicht füllt nur ihre Felder und reicht die Auswahl weiter.
/// </summary>
public sealed partial class ServerLogsView : UserControl
{
    private readonly ShellViewModel _shell;
    private ServerLogsViewModel? _logs;

    // Solange die Seite ihre Felder selbst füllt, ist eine geänderte Auswahl kein Wunsch des Benutzers.
    private bool _filling;

    internal ServerLogsView(ShellViewModel shell)
    {
        _shell = shell;
        InitializeComponent();
        // Mit Frist: Eine Zwischenablage, die nicht antwortet, hielte sonst ewig fest, was Strg+C angestoßen hat.
        SetClipboard = text => ManagePages.CopyAsync(this, text);

        foreach (var text in (string[])[L.Get("LogsSinceAll"), L.Get("LogsSince15m"), L.Get("LogsSince1h"), L.Get("LogsSince6h"), L.Get("LogsSince1d"), L.Get("LogsSince7d")])
        {
            LogsSinceBox.Items.Add(new ComboBoxItem { Content = text });
        }

        foreach (var text in (string[])[L.Get("LogsPriorityAll"), L.Get("LogsFromError"), L.Get("LogsFromWarning"), L.Get("LogsFromNotice"), L.Get("LogsFromInfo")])
        {
            LogsPriorityBox.Items.Add(new ComboBoxItem { Content = text });
        }

        foreach (var count in LogQuery.LineChoices)
        {
            LogsLinesBox.Items.Add(new ComboBoxItem { Content = count.ToString(CultureInfo.CurrentCulture), Tag = count });
        }

        LogsSourceBox.SelectionChanged += (_, _) => OnSourceChanged();
        LogsSinceBox.SelectionChanged += (_, _) => OnChoiceChanged();
        LogsPriorityBox.SelectionChanged += (_, _) => OnChoiceChanged();
        LogsLinesBox.SelectionChanged += (_, _) => OnChoiceChanged();
        LogsUnitBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ApplyUnit();
                e.Handled = true;
            }
        };
        LogsUnitBox.LostFocus += (_, _) => ApplyUnit();
        LogsFilterBox.TextChanged += (_, _) =>
        {
            if (!_filling && _logs is { } logs)
            {
                logs.Filter = LogsFilterBox.Text ?? string.Empty;
            }
        };
        LogsRefreshButton.Click += (_, _) => Refresh();
        LogsCopyButton.Click += (_, _) => _ = CopyAsync();
        LogsCloseButton.Click += (_, _) => _shell.CloseLogs();

        // Eine Sprachausgabe liest die Zeile samt ihrer Schwere, die sonst nur die Farbe zeigt.
        LogsList.ContainerPrepared += (_, e) =>
        {
            if (e.Container.DataContext is ServerLogLine line)
            {
                AutomationProperties.SetName(e.Container, Format.Visible(line.ToString()));
            }
        };

        // Neu gelesene Zeilen ersetzen alle: Wer in einer stand, bleibt in der Liste.
        LogsList.ContainerClearing += (_, e) =>
        {
            if (e.Container.IsKeyboardFocusWithin)
            {
                LogsList.Focus();
            }
        };
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Bubble);
        _shell.PropertyChanged += OnShellChanged;
        Attach(_shell.Logs);
    }

    /// <summary>Text in die Zwischenablage; <c>false</c>, wenn sie ihn nicht nahm. Die Tests lesen mit.</summary>
    internal Func<string, Task<bool>> SetClipboard { get; set; }

    /// <summary>Geht die Seite auf, steht der Fokus auf der Wahl der Quelle.</summary>
    internal void FocusFirst() => LogsSourceBox.Focus();

    internal void Release()
    {
        _shell.PropertyChanged -= OnShellChanged;
        Attach(null);
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.Logs))
        {
            Attach(_shell.Logs);
        }
    }

    private void Attach(ServerLogsViewModel? logs)
    {
        _logs?.PropertyChanged -= OnLogsChanged;
        _logs = logs;
        if (logs is null)
        {
            LogsList.ItemsSource = null;
            return;
        }

        logs.PropertyChanged += OnLogsChanged;
        _filling = true;
        try
        {
            LogsTitleText.Text = Format.Visible(logs.Title);
            LogsSinceBox.SelectedIndex = (int)logs.Since;
            LogsPriorityBox.SelectedIndex = logs.PriorityChoice;
            LogsLinesBox.SelectedIndex = Math.Max(0, LogQuery.LineChoices.ToList().IndexOf(logs.Lines));
            LogsUnitBox.Text = logs.Unit;
            LogsFilterBox.Text = logs.Filter;
        }
        finally
        {
            _filling = false;
        }

        ShowSources();
        ShowLines();
    }

    private void OnLogsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, _logs))
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(ServerLogsViewModel.Sources):
                ShowSources();
                break;

            case nameof(ServerLogsViewModel.Shown) or nameof(ServerLogsViewModel.Error) or nameof(ServerLogsViewModel.Status)
                or nameof(ServerLogsViewModel.IsLoading) or nameof(ServerLogsViewModel.IsLimited) or nameof(ServerLogsViewModel.IsJournal):
                ShowLines();
                break;
        }
    }

    // Die Namen der Dateien kommen vom Server und stehen gesäubert als Text da (LogSource.Name).
    private void ShowSources()
    {
        if (_logs is not { } logs)
        {
            return;
        }

        _filling = true;
        try
        {
            var had = LogsSourceBox.IsKeyboardFocusWithin;
            LogsSourceBox.Items.Clear();
            foreach (var source in logs.Sources)
            {
                LogsSourceBox.Items.Add(new ComboBoxItem { Content = source.Name, Tag = source });
            }

            LogsSourceBox.SelectedIndex = Math.Max(0, logs.Sources.ToList().IndexOf(logs.Source));
            if (had && !LogsSourceBox.IsKeyboardFocusWithin)
            {
                LogsSourceBox.Focus();
            }
        }
        finally
        {
            _filling = false;
        }
    }

    private void ShowLines()
    {
        if (_logs is not { } logs)
        {
            return;
        }

        if (!ReferenceEquals(LogsList.ItemsSource, logs.Shown))
        {
            LogsList.ItemsSource = logs.Shown;

            // Das Neueste steht unten – dorthin, wie in einem Terminal.
            if (logs.Shown.Count > 0)
            {
                LogsList.ScrollIntoView(logs.Shown.Count - 1);
            }
        }

        LogsStatusText.Text = logs.Status;
        LogsBusyBar.IsVisible = logs.IsLoading;
        LogsErrorText.Text = Format.Visible(logs.Error);
        LogsErrorText.IsVisible = logs.HasError;
        LogsLimitedText.IsVisible = logs.IsLimited && logs.IsJournal;
        LogsEmptyText.IsVisible = logs.Shown.Count == 0 && !logs.HasError && !logs.IsLoading;

        // Was verschwindet, gibt den Fokus vorher an die Quelle, die immer bleibt.
        var journal = logs.IsJournal;
        if (!journal && (LogsSinceBox.IsKeyboardFocusWithin || LogsPriorityBox.IsKeyboardFocusWithin || LogsUnitBox.IsKeyboardFocusWithin))
        {
            LogsSourceBox.Focus();
        }

        LogsSinceBox.IsVisible = LogsPriorityBox.IsVisible = LogsUnitBox.IsVisible = journal;
    }

    private void OnSourceChanged()
    {
        if (!_filling && _logs is { } logs && (LogsSourceBox.SelectedItem as ComboBoxItem)?.Tag is LogSource source && source != logs.Source)
        {
            logs.Source = source;
            _ = logs.LoadAsync();
        }
    }

    private void OnChoiceChanged()
    {
        if (_filling || _logs is not { } logs)
        {
            return;
        }

        logs.Since = (LogSince)Math.Max(0, LogsSinceBox.SelectedIndex);
        logs.PriorityChoice = Math.Max(0, LogsPriorityBox.SelectedIndex);
        logs.Lines = (LogsLinesBox.SelectedItem as ComboBoxItem)?.Tag is int lines ? lines : LogQuery.DefaultLines;
        _ = logs.LoadAsync();
    }

    private void ApplyUnit()
    {
        if (_logs is { } logs && logs.Unit != (LogsUnitBox.Text ?? string.Empty))
        {
            logs.Unit = LogsUnitBox.Text ?? string.Empty;
            _ = logs.LoadAsync();
        }
    }

    private void Refresh()
    {
        if (_logs is { } logs)
        {
            logs.Unit = LogsUnitBox.Text ?? string.Empty;
            _ = logs.LoadAsync();
        }
    }

    // In die Zwischenablage kommt reiner Text: die gewählten Zeilen, sonst alle, die zu sehen sind.
    internal async Task CopyAsync()
    {
        if (_logs is not { Shown.Count: > 0 } logs)
        {
            return;
        }

        var chosen = LogsList.Selection.SelectedItems.OfType<ServerLogLine>().ToHashSet(ReferenceEqualityComparer.Instance);
        var text = string.Join(Environment.NewLine, logs.Shown.Where(line => chosen.Count == 0 || chosen.Contains(line)).Select(line => Format.Visible(line.Text)));
        if (await SetClipboard(text))
        {
            _shell.Log(L.Get("LogsCopied", chosen.Count > 0 ? chosen.Count : logs.Shown.Count));
        }
    }

    // Esc schließt, F5 liest neu, Strg+C kopiert aus der Liste.
    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape when e.KeyModifiers == KeyModifiers.None:
                _shell.CloseLogs();
                e.Handled = true;
                break;

            case Key.F5 when e.KeyModifiers == KeyModifiers.None:
                Refresh();
                e.Handled = true;
                break;

            case Key.C when e.KeyModifiers == KeyModifiers.Control && LogsList.IsKeyboardFocusWithin:
                _ = CopyAsync();
                e.Handled = true;
                break;
        }
    }
}
