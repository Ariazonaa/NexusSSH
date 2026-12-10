using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Zeigt, was <see cref="ShellViewModel.Viewer"/> gerade hält. Die Ansicht weiß nur, wie Text und Bild gezeichnet werden; was geladen,
/// geblättert und gespeichert wird, entscheidet <see cref="FileViewerViewModel"/>. Ein PDF zeichnet sie Seite für Seite über Poppler
/// (<see cref="PdfFile"/>); fehlt Poppler, steht der Hinweis aus Core da, und geholt wird nichts.
/// </summary>
public sealed partial class FileViewerView : UserControl
{
    private readonly ShellViewModel _shell;
    private FileViewerViewModel? _viewer;
    private Bitmap? _image;
    private PdfFile? _pdf;
    private int _page;
    private int _loads;
    private string? _imageProblem;
    private bool _filling;

    internal FileViewerView(ShellViewModel shell)
    {
        _shell = shell;
        InitializeComponent();
        ViewerHexButton.Content = "Hex";

        // Mit Frist: Eine Zwischenablage, die nicht antwortet, hielte sonst ewig fest, was Strg+C angestoßen hat.
        SetClipboard = text => ManagePages.CopyAsync(this, text);

        ViewerBackButton.Click += (_, _) => _ = _viewer?.GoBackAsync();
        ViewerOnButton.Click += (_, _) => _ = _viewer?.GoOnAsync();
        ViewerHexButton.Click += (_, _) => _ = _viewer?.ToggleHexAsync();
        ViewerEditButton.Click += (_, _) => _ = _viewer?.EditAsync();
        ViewerSaveButton.Click += (_, _) => _ = _viewer?.SaveAsync();
        ViewerLeaveButton.Click += (_, _) => _ = _shell.LeaveEditorAsync();
        ViewerCloseButton.Click += (_, _) => _ = _shell.CloseViewerAsync();
        ViewerPreviousPageButton.Click += (_, _) => Turn(-1);
        ViewerNextPageButton.Click += (_, _) => Turn(1);
        ViewerEditor.TextChanged += (_, _) =>
        {
            if (!_filling && _viewer is { IsEditing: true } viewer)
            {
                viewer.EditText = ViewerEditor.Text ?? string.Empty;
            }
        };

        // Eine Sprachausgabe liest die Zeile als Text; die Farben sagen ihr nichts.
        ViewerLines.ContainerPrepared += (_, e) =>
        {
            if (e.Container.DataContext is ViewerLine line)
            {
                AutomationProperties.SetName(e.Container, line.Text);
            }
        };

        // Eine neue Seite ersetzt alle Zeilen: Wer in einer stand, bleibt in der Liste.
        ViewerLines.ContainerClearing += (_, e) =>
        {
            if (e.Container.IsKeyboardFocusWithin)
            {
                ViewerLines.Focus();
            }
        };
        AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Bubble);

        // Knöpfe, die mit dem Zustand verschwinden („Bearbeiten“, „Speichern“, Blättern): Der Fokus geht an „Schließen“.
        FocusRescue.Watch(this, () => ViewerCloseButton.Focus());
        _shell.PropertyChanged += OnShellChanged;
        Attach(_shell.Viewer);
    }

    /// <summary>Text in die Zwischenablage; die Tests lesen mit.</summary>
    internal Func<string, Task> SetClipboard { get; set; }

    /// <summary>Geht die Seite auf, steht der Fokus auf „Schließen“ – von dort führt Tab zu den Knöpfen und zum Inhalt.</summary>
    internal void FocusFirst() => ViewerCloseButton.Focus();

    internal void Release()
    {
        _shell.PropertyChanged -= OnShellChanged;
        Attach(null);
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.Viewer))
        {
            Attach(_shell.Viewer);
        }
    }

    private void Attach(FileViewerViewModel? viewer)
    {
        _viewer?.PropertyChanged -= OnViewerChanged;
        _viewer = viewer;
        _viewer?.PropertyChanged += OnViewerChanged;
        Show();
    }

    private void OnViewerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, _viewer))
        {
            Show(e.PropertyName);
        }
    }

    private void Show(string? changed = null)
    {
        if (_viewer is not { } viewer)
        {
            ViewerLines.ItemsSource = null;
            ClosePdf();
            ShowImage(null, null);
            _filling = true;
            ViewerEditor.Text = string.Empty;
            _filling = false;
            return;
        }

        ViewerTitleText.Text = viewer.Title;
        // Warum es nichts zu sehen gibt, steht einmal, groß im Inhalt – nicht auch noch oben.
        var problem = viewer.Mode == ViewerMode.Problem ? viewer.Status : viewer.Mode is ViewerMode.Image or ViewerMode.Pdf ? _imageProblem : null;
        ViewerStatusText.Text = viewer.Mode == ViewerMode.Problem ? string.Empty
            : viewer.IsDirty ? $"{viewer.Status}  ·  {L.Get("ViewerUnsaved")}"
            : viewer.Status;
        ViewerBusyBar.IsVisible = viewer.IsBusy;
        ViewerBackButton.IsVisible = ViewerOnButton.IsVisible = viewer.ShowsPages && (viewer.CanGoBack || viewer.CanGoOn);
        ViewerBackButton.IsEnabled = viewer.CanGoBack && !viewer.IsBusy;
        ViewerOnButton.IsEnabled = viewer.CanGoOn && !viewer.IsBusy;
        ViewerHexButton.IsVisible = viewer.CanToggleHex;
        ViewerHexButton.IsChecked = viewer.IsHex;
        ViewerEditButton.IsVisible = viewer.IsText;
        ViewerEditButton.IsEnabled = viewer.CanEdit && !viewer.IsBusy;
        ToolTip.SetTip(ViewerEditButton, viewer.EditObstacle.Length > 0 ? viewer.EditObstacle : null);
        AutomationProperties.SetHelpText(ViewerEditButton, viewer.EditObstacle);
        ViewerSaveButton.IsVisible = ViewerLeaveButton.IsVisible = viewer.IsEditing;
        ViewerSaveButton.IsEnabled = viewer.IsDirty && !viewer.IsBusy;

        ViewerLines.IsVisible = viewer.Mode is ViewerMode.Text or ViewerMode.Hex;
        ViewerProblemText.IsVisible = problem is not null;
        ViewerProblemText.Text = problem ?? string.Empty;
        ViewerImageArea.IsVisible = viewer.Mode is ViewerMode.Image or ViewerMode.Pdf && problem is null;
        ViewerPagePanel.IsVisible = viewer.Mode == ViewerMode.Pdf && problem is null && _pdf is not null;
        ViewerEditor.IsVisible = viewer.IsEditing;

        switch (changed)
        {
            case null or nameof(FileViewerViewModel.Mode):
            case nameof(FileViewerViewModel.Lines) when viewer.IsText:
            case nameof(FileViewerViewModel.HexText) when viewer.IsHex:
            case nameof(FileViewerViewModel.LocalPath) when viewer.Mode is ViewerMode.Image or ViewerMode.Pdf:
                ShowContent(viewer);
                break;
        }
    }

    private void ShowContent(FileViewerViewModel viewer)
    {
        switch (viewer.Mode)
        {
            case ViewerMode.Text:
                ShowLines(viewer.Lines);
                break;

            // Eine Zeile je 16 Bytes, ohne Farben.
            case ViewerMode.Hex:
                ShowLines([.. viewer.HexText.Split('\n').Select(line => new ViewerLine(line, []))]);
                break;

            case ViewerMode.Edit:
                _filling = true;
                ViewerEditor.Text = viewer.EditText;
                _filling = false;

                // Die Datei kam erst eben an. Steht unterdessen ein Dialog davor (die Passwortfrage einer Sitzung), bleibt der Fokus,
                // wo er ist – was für den Dialog getippt wird, stünde sonst in der Datei des Servers.
                if (!WindowLock.IsLocked(this))
                {
                    ViewerEditor.Focus();
                }

                break;

            case ViewerMode.Image:
                ClosePdf();
                _ = ShowImageAsync(viewer.LocalPath);
                break;

            case ViewerMode.Pdf:
                _ = ShowPdfAsync(viewer.LocalPath);
                break;

            default:
                ViewerLines.ItemsSource = null;
                break;
        }
    }

    private void ShowLines(IReadOnlyList<ViewerLine> lines)
    {
        ViewerLines.ItemsSource = lines.Count == 0 ? null : lines.ToList();
        if (lines.Count > 0)
        {
            ViewerLines.ScrollIntoView(0);
        }
    }

    // Das Bild ist die Kopie im Arbeitsordner der App. Gelesen wird abseits der Oberfläche und nur, was in die Grenzen passt
    // (ViewerImages); was sich nicht zeigen lässt, steht statt des Bilds da.
    private async Task ShowImageAsync(string? path)
    {
        var load = ++_loads;
        ShowImage(null, null);
        if (path is null)
        {
            return;
        }

        var (image, problem) = await Task.Run(() => ViewerImages.Load(path));
        if (load != _loads || _viewer is not { Mode: ViewerMode.Image })
        {
            image?.Dispose();
            return;
        }

        ShowImage(image, problem);
    }

    // Das PDF ist die Kopie im Arbeitsordner der App. Geöffnet und gerendert wird abseits der Oberfläche, eine Seite nach der anderen
    // (PdfFile); was sich nicht lesen lässt, steht statt der Seite da.
    private async Task ShowPdfAsync(string? path)
    {
        var load = ++_loads;
        ClosePdf();
        ShowImage(null, null);
        if (path is null)
        {
            return;
        }

        var pdf = await Task.Run(() => PdfFile.Open(path));
        if (load != _loads || _viewer is not { Mode: ViewerMode.Pdf })
        {
            pdf?.Dispose();
            return;
        }

        if (pdf is null)
        {
            ShowImage(null, L.Get("ViewerPdfUnreadable"));
            return;
        }

        (_pdf, _page) = (pdf, 0);
        await ShowPageAsync(load);
    }

    private async Task ShowPageAsync(int load)
    {
        if (_pdf is not { } pdf)
        {
            return;
        }

        var index = _page;
        var page = await Task.Run(() => pdf.Render(index));
        if (load != _loads || !ReferenceEquals(pdf, _pdf) || index != _page)
        {
            page?.Dispose();
            return;
        }

        ViewerPageText.Text = L.Get("ViewerPage", index + 1, pdf.PageCount);
        ViewerPreviousPageButton.IsEnabled = index > 0;
        ViewerNextPageButton.IsEnabled = index + 1 < pdf.PageCount;
        ShowImage(page, page is null ? L.Get("ViewerPdfUnreadable") : null);
    }

    // Blättert im PDF; an den Enden bleibt es stehen.
    private void Turn(int by)
    {
        if (_pdf is not { } pdf || _page + by < 0 || _page + by >= pdf.PageCount)
        {
            return;
        }

        _page += by;
        _ = ShowPageAsync(_loads);
    }

    private void ClosePdf()
    {
        var before = _pdf;
        (_pdf, _page) = (null, 0);
        before?.Dispose();
    }

    private void ShowImage(Bitmap? image, string? problem)
    {
        var before = _image;
        (_image, ViewerImage.Source, _imageProblem) = (image, image, problem);
        before?.Dispose();
        if (_viewer is not null)
        {
            Show(nameof(_imageProblem));
        }
    }

    /// <summary>Die gewählten Zeilen als Text, sonst alle der Seite.</summary>
    internal async Task CopyAsync()
    {
        if (ViewerLines.ItemsSource is not IReadOnlyList<ViewerLine> { Count: > 0 } lines)
        {
            return;
        }

        var chosen = ViewerLines.Selection.SelectedItems.OfType<ViewerLine>().ToHashSet(ReferenceEqualityComparer.Instance);
        await SetClipboard(string.Join(Environment.NewLine, lines.Where(line => chosen.Count == 0 || chosen.Contains(line)).Select(line => line.Text)));
    }

    // Esc schließt (mit Rückfrage, wenn etwas ungespeichert ist), Strg+S speichert, Strg+C kopiert aus der Liste.
    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape when e.KeyModifiers == KeyModifiers.None:
                _ = _shell.CloseViewerAsync();
                e.Handled = true;
                break;

            case Key.S when e.KeyModifiers == KeyModifiers.Control:
                _ = _viewer?.SaveAsync();
                e.Handled = true;
                break;

            // Bild ab und Bild auf blättern im PDF.
            case Key.PageDown or Key.PageUp when e.KeyModifiers == KeyModifiers.None && _pdf is not null && _viewer is { Mode: ViewerMode.Pdf }:
                Turn(e.Key == Key.PageDown ? 1 : -1);
                e.Handled = true;
                break;

            case Key.C when e.KeyModifiers == KeyModifiers.Control && ViewerLines.IsKeyboardFocusWithin:
                _ = CopyAsync();
                e.Handled = true;
                break;
        }
    }
}
