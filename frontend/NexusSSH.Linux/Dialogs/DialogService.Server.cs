using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;
using Shapes = Avalonia.Controls.Shapes;

namespace NexusSSH.Linux.Dialogs;

// Was zu einem Server und seinen Ordnern gefragt und gezeigt wird: der Verlauf der Auslastung, die Belegung eines Ordners, mehrere
// umbenennen. Wie unter Windows Dialoge; Namen und Pfade vom Server stehen nur gesäubert darin, nie im Titel des Fensters.
internal sealed partial class DialogService
{
    // Die Fläche einer Kurve des Verlaufs, wie unter Windows.
    internal const double ChartWidth = 480, ChartHeight = 96;

    /// <summary>Die Zeiträume des Verlaufs: fünf Minuten, eine Stunde, alles.</summary>
    internal static readonly TimeSpan?[] HistoryRanges = [TimeSpan.FromMinutes(5), TimeSpan.FromHours(1), null];

    /// <summary>
    /// Der Verlauf von CPU und Arbeitsspeicher einer Sitzung: zwei Kurven, ein wählbarer Zeitraum, Speichern als CSV. Solange der Dialog
    /// offen ist, wächst er mit jeder Messung.
    /// </summary>
    /// <param name="pickSave">Wohin gespeichert wird (Titel, Name, Endung); <c>null</c>: abgebrochen.</param>
    public async Task ShowLoadHistoryAsync(Window window, ShellViewModel shell, SessionViewModel session, Func<string, string, string, Task<string?>> pickSave)
    {
        var inspector = session.Inspector;
        LoadHistoryForm? shown = null;
        void OnMeasured(ServerStats stats)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                shown?.Draw();
            }
            else
            {
                Dispatcher.UIThread.Post(() => shown?.Draw());
            }
        }

        inspector.Measured += OnMeasured;
        try
        {
            await ShowAsync(
                () =>
                {
                    shown = new LoadHistoryForm(inspector.History, () => DateTimeOffset.Now);
                    shown.Save.Click += async (_, _) =>
                    {
                        if (await pickSave(L.Get("LoadHistorySaveCsv"), LoadHistoryFile.Name(session.Profile.Name, DateTimeOffset.Now), ".csv") is { } path)
                        {
                            shell.SaveLoadHistory(session, path);
                        }
                    };
                    return new FormDialog(L.Get("LoadHistoryTitle", Format.Visible(session.Title)), shown.Body, null, focus: shown.Range);
                },
                window,
                null,
                CancellationToken.None);
        }
        finally
        {
            inspector.Measured -= OnMeasured;
        }
    }

    /// <summary>
    /// Was unter einem Verzeichnis des Servers wie viel Platz belegt – das Größte zuerst, mit Balken. Ein Ordner in der Liste führt mit Enter
    /// oder Doppelklick hinein, „Eine Ebene höher“ (auch Rücktaste) hinaus. Namen vom Server sind gesäuberter Text (<see cref="UsageRow.Name"/>).
    /// </summary>
    public async Task ShowUsageAsync(Window window, FolderUsageViewModel usage)
        => await ShowAsync(() => UsageDialog(usage), window, null, CancellationToken.None);

    private static FormDialog UsageDialog(FolderUsageViewModel usage)
    {
        var up = new Button { Content = new Shapes.Path { Data = Geometry.Parse("M7,13 V2 M2,7 L7,2 L12,7"), StrokeThickness = 1.2, Width = 14, Height = 14 } };
        ((Shapes.Path)up.Content).Bind(Shapes.Shape.StrokeProperty, up.GetObservable(Button.ForegroundProperty));
        AutomationProperties.SetName(up, L.Get("UsageUp"));
        ToolTip.SetTip(up, L.Get("UsageUp"));
        var path = new SelectableTextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0) };
        var busy = new ProgressBar { IsIndeterminate = true, Width = 40, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        var head = new Grid { ColumnDefinitions = new("Auto,*,Auto") };
        Grid.SetColumn(path, 1);
        Grid.SetColumn(busy, 2);
        head.Children.Add(up);
        head.Children.Add(path);
        head.Children.Add(busy);

        var rows = new ListBox { Name = "UsageList", Height = 360, Width = 480, ItemTemplate = new FuncDataTemplate<UsageRow>((row, _) => row is null ? new Panel() : UsageLine(row)) };
        AutomationProperties.SetName(rows, L.Get("UsageTitle"));
        rows.ContainerPrepared += (_, e) =>
        {
            if (e.Container.DataContext is UsageRow row)
            {
                AutomationProperties.SetName(e.Container, row.ToString());
            }
        };
        rows.ContainerClearing += (_, e) =>
        {
            if (e.Container.IsKeyboardFocusWithin)
            {
                rows.Focus();
            }
        };

        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 480 };
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(head);
        content.Children.Add(rows);
        content.Children.Add(summary);

        void Show()
        {
            path.Text = usage.PathShown;
            up.IsEnabled = usage.CanGoUp && !usage.IsBusy;
            busy.IsVisible = usage.IsBusy;
            summary.Text = Format.Visible(usage.Summary);
            if (!ReferenceEquals(rows.ItemsSource, usage.Rows))
            {
                rows.ItemsSource = usage.Rows;
                if (usage.Rows.Count > 0 && rows.IsKeyboardFocusWithin)
                {
                    rows.SelectedIndex = 0;
                }
            }
        }

        void Open()
        {
            if (rows.SelectedItem is UsageRow { IsDirectory: true } row)
            {
                _ = usage.OpenAsync(row);
            }
        }

        up.Click += (_, _) => _ = usage.GoUpAsync();
        rows.DoubleTapped += (_, _) => Open();

        // Vor der Liste: Sie nähme die Eingabetaste sonst selbst.
        rows.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && rows.SelectedItem is UsageRow { IsDirectory: true })
            {
                Open();
                e.Handled = true;
            }
            else if (e.Key == Key.Back || (e.Key == Key.Up && e.KeyModifiers == KeyModifiers.Alt))
            {
                _ = usage.GoUpAsync();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        usage.PropertyChanged += (_, _) => Show();
        Show();
        var dialog = new FormDialog(L.Get("UsageTitle"), content, null, focus: rows);
        dialog.Opened += (_, _) => _ = usage.LoadAsync();
        return dialog;
    }

    // Eine Zeile der Belegung: Zeichen, Name, Balken, Größe.
    private static Control UsageLine(UsageRow row)
    {
        var line = new Grid { ColumnDefinitions = new("20,*,110,76"), Margin = new(0, 1) };
        var icon = new Shapes.Path
        {
            Data = Geometry.Parse(row.IsDirectory ? "M1,3 H6 L7.5,4.5 H15 V13 H1 Z" : "M3,1 H9.5 L13,4.5 V15 H3 Z M9.5,1 V4.5 H13"),
            StrokeThickness = 1,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.Bind(Shapes.Shape.StrokeProperty, icon.GetResourceObservable(row.IsDirectory ? "FolderIconBrush" : "TextFillColorSecondaryBrush"));
        var name = new TextBlock { Text = row.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) };
        var bar = new ProgressBar { Value = row.Percent, Maximum = 100, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        var size = new TextBlock { Text = row.SizeText, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(name, 1);
        Grid.SetColumn(bar, 2);
        Grid.SetColumn(size, 3);
        line.Children.Add(icon);
        line.Children.Add(name);
        line.Children.Add(bar);
        line.Children.Add(size);
        return line;
    }

    /// <summary>
    /// Mehrere Einträge nach einer Regel umbenennen: Suchen/Ersetzen, ein Muster mit <c>{name}</c>, <c>{ext}</c> und <c>{n}</c>. Die Vorschau
    /// rechnet Core bei jeder Änderung neu (<see cref="BatchRenameViewModel"/>). Was umzubenennen ist, <c>null</c> bei Abbruch.
    /// </summary>
    public async Task<IReadOnlyList<(string From, string To)>?> BatchRenameAsync(Window window, BatchRenameViewModel rename)
        => await ShowAsync(() => BatchRenameDialog(rename), window, null, CancellationToken.None) as IReadOnlyList<(string From, string To)>;

    private static FormDialog BatchRenameDialog(BatchRenameViewModel rename)
    {
        static (StackPanel Panel, TextBox Box) Field(string label, string placeholder = "")
        {
            var box = new TextBox { PlaceholderText = placeholder, MaxLength = 255 };
            AutomationProperties.SetName(box, label);
            var panel = new StackPanel { Spacing = 4 };
            panel.Children.Add(new TextBlock { Text = label });
            panel.Children.Add(box);
            return (panel, box);
        }

        static (StackPanel Panel, NumericUpDown Box) Number(string label, double value, double least, double most)
        {
            var box = new NumericUpDown { Value = (decimal)value, Minimum = (decimal)least, Maximum = (decimal)most, Increment = 1, FormatString = "0", Width = 130 };
            AutomationProperties.SetName(box, label);
            var panel = new StackPanel { Spacing = 4 };
            panel.Children.Add(new TextBlock { Text = label });
            panel.Children.Add(box);
            return (panel, box);
        }

        var (findPanel, find) = Field(L.Get("BatchRenameFind"));
        var (replacePanel, replace) = Field(L.Get("BatchRenameReplace"));
        var (patternPanel, pattern) = Field(L.Get("BatchRenamePattern"), "{name}{ext}");
        var ignoreCase = new CheckBox { Content = L.Get("BatchRenameIgnoreCase") };
        var (startPanel, start) = Number(L.Get("BatchRenameStart"), rename.Start, 0, 1_000_000);
        var (digitsPanel, digits) = Number(L.Get("BatchRenameDigits"), rename.Digits, 1, 9);

        // Die Vorschau ist reiner Text: Namen vom Server, ohne Steuerzeichen (RenamePreview), in fester Breite.
        var preview = new SelectableTextBlock { TextWrapping = TextWrapping.NoWrap, Name = "RenamePreview" };
        preview.Bind(TextBlock.FontFamilyProperty, preview.GetResourceObservable("MonoFont"));
        AutomationProperties.SetName(preview, L.Get("BatchRenamePreview"));
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);

        var words = new Grid { ColumnDefinitions = new("*,12,*") };
        Grid.SetColumn(replacePanel, 2);
        words.Children.Add(findPanel);
        words.Children.Add(replacePanel);
        var numbers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        numbers.Children.Add(startPanel);
        numbers.Children.Add(digitsPanel);

        var content = new StackPanel { Width = 480, Spacing = 10 };
        content.Children.Add(words);
        content.Children.Add(ignoreCase);
        content.Children.Add(patternPanel);
        content.Children.Add(numbers);
        content.Children.Add(Hint(L.Get("BatchRenameHint")));
        content.Children.Add(new ScrollViewer { Content = preview, MaxHeight = 220, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        content.Children.Add(summary);

        var dialog = new FormDialog(L.Get("BatchRenameTitle"), content, (L.Get("Rename"), () => rename.Changes), focus: find);
        void Show()
        {
            preview.Text = string.Join("\n", rename.Lines.Select(line => line.ToString()));
            summary.Text = rename.Summary;
            dialog.CanConfirm = rename.CanApply;
        }

        find.TextChanged += (_, _) => { rename.Find = find.Text ?? string.Empty; Show(); };
        replace.TextChanged += (_, _) => { rename.Replace = replace.Text ?? string.Empty; Show(); };
        pattern.TextChanged += (_, _) => { rename.Pattern = pattern.Text ?? string.Empty; Show(); };
        ignoreCase.IsCheckedChanged += (_, _) => { rename.IgnoreCase = ignoreCase.IsChecked == true; Show(); };
        start.ValueChanged += (_, _) => { rename.Start = start.Value is { } value ? (double)value : double.NaN; Show(); };
        digits.ValueChanged += (_, _) => { rename.Digits = digits.Value is { } value ? (double)value : double.NaN; Show(); };
        Show();
        return dialog;
    }

    /// <summary>Die Fläche und die Knöpfe des Verlaufs der Auslastung; <see cref="Draw"/> zeichnet ihn neu.</summary>
    internal sealed class LoadHistoryForm
    {
        private readonly LoadHistory _history;
        private readonly Func<DateTimeOffset> _now;
        private readonly Canvas _cpu, _memory;
        private readonly TextBlock _cpuPeak, _memoryPeak, _span;

        public LoadHistoryForm(LoadHistory history, Func<DateTimeOffset> now)
        {
            (_history, _now) = (history, now);
            Range = new ComboBox { Width = 200, ItemsSource = new List<string> { L.Get("LoadHistoryRange5"), L.Get("LoadHistoryRange60"), L.Get("LoadHistoryRangeAll") } };
            AutomationProperties.SetName(Range, L.Get("LoadHistoryRange"));
            Range.SelectedIndex = history.Count > 0 && now() - history.Samples[0].Time > TimeSpan.FromMinutes(5) ? 2 : 0;
            Range.SelectionChanged += (_, _) => Draw();
            (var cpu, _cpu, _cpuPeak) = Chart(L.Get("Cpu"));
            (var memory, _memory, _memoryPeak) = Chart(L.Get("Memory"));
            _span = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
            _span.Bind(TextBlock.ForegroundProperty, _span.GetResourceObservable("TextFillColorSecondaryBrush"));
            Save = new Button { Content = L.Get("LoadHistorySaveCsv") };
            var range = new StackPanel { Spacing = 4 };
            range.Children.Add(new TextBlock { Text = L.Get("LoadHistoryRange") });
            range.Children.Add(Range);
            Body = new StackPanel { Width = ChartWidth, Spacing = 10 };
            Body.Children.Add(range);
            Body.Children.Add(cpu);
            Body.Children.Add(memory);
            Body.Children.Add(_span);
            Body.Children.Add(Save);
            Draw();
        }

        public StackPanel Body { get; }

        public ComboBox Range { get; }

        public Button Save { get; }

        /// <summary>Die Linien der Kurven je Zeitraum – für die Tests.</summary>
        internal int Lines => _cpu.Children.Count + _memory.Children.Count;

        internal string SpanText => _span.Text ?? string.Empty;

        public void Draw()
        {
            var now = _now();
            var chosen = HistoryRanges[Math.Max(Range.SelectedIndex, 0)];
            Fill(_cpu, _history.Lines(chosen, now, sample => sample.Cpu, ChartWidth, ChartHeight));
            Fill(_memory, _history.Lines(chosen, now, sample => sample.Memory, ChartWidth, ChartHeight));
            var shown = _history.Within(chosen, now);
            Save.IsEnabled = _history.Count > 0;
            if (shown.Count == 0)
            {
                (_cpuPeak.Text, _memoryPeak.Text) = (string.Empty, string.Empty);
                _span.Text = L.Get("LoadHistoryEmpty");
                return;
            }

            // Rechts neben dem Namen: der höchste Wert des Zeitraums – danach sucht man in einem Verlauf zuerst.
            _cpuPeak.Text = L.Get("LoadHistoryPeak", Format.Percent(shown.Max(sample => sample.Cpu)));
            _memoryPeak.Text = L.Get("LoadHistoryPeak", Format.Percent(shown.Max(sample => sample.Memory)));
            _span.Text = L.Get("LoadHistorySpan", shown.Count, shown[0].Time.ToLocalTime().ToString("T", L.Culture), shown[^1].Time.ToLocalTime().ToString("T", L.Culture));
        }

        // Eine Fläche für eine Kurve mit ihrem Namen und dem höchsten Wert darüber; die Linien kommen mit Fill hinein.
        private static (StackPanel Panel, Canvas Canvas, TextBlock Peak) Chart(string name)
        {
            var peak = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, FontSize = 12 };
            var canvas = new Canvas { Width = ChartWidth, Height = ChartHeight };
            AutomationProperties.SetName(canvas, name);
            var frame = new Border { Child = canvas, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) };
            frame.Bind(Border.BorderBrushProperty, frame.GetResourceObservable("CardBorderBrush"));
            var header = new Grid();
            header.Children.Add(new TextBlock { Text = name, FontSize = 12 });
            header.Children.Add(peak);
            var panel = new StackPanel { Spacing = 4 };
            panel.Children.Add(header);
            panel.Children.Add(frame);
            return (panel, canvas, peak);
        }

        private static void Fill(Canvas canvas, IReadOnlyList<IReadOnlyList<(double X, double Y)>> lines)
        {
            canvas.Children.Clear();
            foreach (var line in lines)
            {
                // Am Rand bliebe von einer Linie nur die halbe Breite.
                var points = line.Select(point => new Point(point.X, Math.Clamp(point.Y, 1, ChartHeight - 1))).ToList();

                // Eine einzelne Messung ist kein Strich: ein kurzer waagerechter, damit sie zu sehen ist.
                if (points.Count == 1)
                {
                    points.Add(new Point(points[0].X + 2, points[0].Y));
                }

                var polyline = new Shapes.Polyline { Points = points, StrokeThickness = 1.5, StrokeJoin = PenLineJoin.Round };
                polyline.Bind(Shapes.Shape.StrokeProperty, canvas.GetResourceObservable("AccentFillColorDefaultBrush"));
                canvas.Children.Add(polyline);
            }
        }
    }
}
