using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Terminals;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Dialogs;

// Werkzeuge: der Editor für ein eigenes Farbschema und die Wahl unter den laufenden Sitzungen von tmux und screen – dieselben Felder und
// Regeln wie unter Windows (DialogService.Themes/Mux dort; die Regeln selbst stehen in Core).
internal sealed partial class DialogService
{
    /// <summary>
    /// Der Editor für ein eigenes Farbschema: Name, zwanzig Farbfelder, die Farbe des gewählten als <c>#rrggbb</c> und eine Vorschau. Liefert
    /// das Schema, wenn der Benutzer speichert, sonst <c>null</c>.
    /// </summary>
    public async Task<TerminalTheme?> EditThemeAsync(Window window, ThemeEditorViewModel editor)
        => await ShowAsync(() => ThemeDialog(editor), window, null, CancellationToken.None) as TerminalTheme;

    private static FormDialog ThemeDialog(ThemeEditorViewModel editor)
    {
        var name = new TextBox { Text = editor.Name, MaxLength = ThemeImport.MaxName, Name = "ThemeNameBox" };
        var nameError = Problem(editor.NameError);

        // Vorschau: ein paar Zeilen, wie sie im Terminal stünden.
        var previewText = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.NoWrap };
        previewText.Bind(TextBlock.FontFamilyProperty, previewText.GetResourceObservable("MonoFont"));
        var preview = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10), Child = previewText };
        AutomationProperties.SetName(preview, L.Get("ThemePreview"));

        // Die Farbe des gewählten Felds als Text: ein Farbfeld wie unter Windows gibt es in Avalonia nur als eigenes Paket, und das hat
        // keine Farben für hohen Kontrast. Übernommen wird, was die Form #rrggbb hat (Core).
        var selectedLabel = new TextBlock { Text = editor.Selected.Label, FontWeight = FontWeight.SemiBold };
        var hex = new TextBox { Text = editor.Selected.Hex, MaxLength = 7, Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Name = "ThemeHexBox", PlaceholderText = "#rrggbb" };
        AutomationProperties.SetName(hex, editor.Selected.Label);
        AutomationProperties.SetLabeledBy(hex, selectedLabel);

        // Was keine Farbe der Form #rrggbb ist, ändert nichts – und die Zeile darunter sagt es.
        var hexError = Problem(L.Get("ThemeHexInvalid"));
        (hexError.IsVisible, hexError.Name) = (false, "ThemeHexError");

        // Die Felder in drei Reihen: die vier besonderen, dann zweimal acht. Das gewählte hat einen Rahmen in der Farbe der Schrift – der
        // hebt sich in jedem Aussehen ab.
        var syncing = false;
        var swatches = new Dictionary<ThemeColorSlot, (Border Frame, Border Fill, Button Button)>();
        StackPanel Row(IEnumerable<ThemeColorSlot> slots)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var slot in slots)
            {
                var fill = new Border { Width = 34, Height = 22, CornerRadius = new CornerRadius(3), Background = Brush(slot.Hex) };
                var button = new Button { Padding = new Thickness(3), Content = fill, MinWidth = 0, MinHeight = 0 };
                ToolTip.SetTip(button, slot.Label);
                AutomationProperties.SetName(button, slot.Summary);
                var frame = new Border { BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(6), Child = button };
                Mark(frame, slot.IsSelected);
                swatches[slot] = (frame, fill, button);
                button.Click += (_, _) =>
                {
                    Mark(swatches[editor.Selected].Frame, false);
                    editor.Select(slot);
                    Mark(frame, true);
                    selectedLabel.Text = slot.Label;
                    AutomationProperties.SetName(hex, slot.Label);
                    hexError.IsVisible = false;

                    // Das Feld zeigt jetzt diese Farbe – das ist keine Änderung.
                    syncing = true;
                    hex.Text = slot.Hex;
                    syncing = false;
                };
                row.Children.Add(frame);
            }

            return row;
        }

        void Paint()
        {
            var theme = editor.ToTheme();
            preview.Background = Brush(theme.Background);
            previewText.Inlines ??= new InlineCollection();
            previewText.Inlines.Clear();
            void Add(string text, string color) => previewText.Inlines.Add(new Run(text) { Foreground = Brush(color) });
            Add("user@server", theme.Ansi[10]);
            Add(":", theme.Foreground);
            Add("~/www", theme.Ansi[12]);
            Add("$ ls -l\n", theme.Foreground);
            Add("drwxr-xr-x ", theme.Foreground);
            Add("assets  ", theme.Ansi[4]);
            Add("deploy.sh  ", theme.Ansi[2]);
            Add("backup.tar.gz\n", theme.Ansi[1]);
            Add("warning: ", theme.Ansi[3]);
            Add("disk 91% ", theme.Foreground);
            Add("error ", theme.Ansi[9]);
            Add("ok ", theme.Ansi[6]);
            Add("link", theme.Ansi[5]);
        }

        Paint();
        var content = new StackPanel { Width = 480, Spacing = 10 };
        content.Children.Add(Labeled(new TextBlock { Text = L.Get("ThemeName") }, name));
        content.Children.Add(nameError);
        content.Children.Add(preview);
        content.Children.Add(Row(editor.Slots.Take(4)));
        content.Children.Add(Row(editor.Slots.Skip(4).Take(8)));
        content.Children.Add(Row(editor.Slots.Skip(12)));
        content.Children.Add(selectedLabel);
        content.Children.Add(hex);
        content.Children.Add(hexError);

        var dialog = new FormDialog(editor.Title, content, (L.Get("Save"), () => editor.IsValid ? editor.ToTheme() : null), focus: name)
        {
            CanConfirm = editor.IsValid,
        };
        name.TextChanged += (_, _) =>
        {
            editor.Name = name.Text ?? string.Empty;
            nameError.Text = editor.NameError;
            nameError.IsVisible = nameError.Text.Length > 0;
            dialog.CanConfirm = editor.IsValid;
        };
        hex.TextChanged += (_, _) =>
        {
            if (syncing)
            {
                return;
            }

            var taken = editor.SetColor(hex.Text);
            hexError.IsVisible = !taken;
            if (taken)
            {
                // Das Feld heißt nach Farbe und Wert; eine Sprachausgabe liest danach den neuen.
                var (_, fill, button) = swatches[editor.Selected];
                fill.Background = Brush(editor.Selected.Hex);
                AutomationProperties.SetName(button, editor.Selected.Summary);
                Paint();
            }
        };
        return dialog;

        static void Mark(Border frame, bool selected)
        {
            (frame.Tag as IDisposable)?.Dispose();
            frame.Tag = selected ? frame.Bind(Border.BorderBrushProperty, frame.GetResourceObservable("TextFillColorPrimaryBrush")) : null;
            if (!selected)
            {
                frame.BorderBrush = Brushes.Transparent;
            }
        }

        // Die Farben kommen aus einem Schema, das Core geprüft hat (#rrggbb); was sich nicht lesen lässt, bleibt durchsichtig.
        static IBrush Brush(string hex) => Color.TryParse(hex, out var color) ? new SolidColorBrush(color) : Brushes.Transparent;
    }

    /// <summary>
    /// Zeigt, was auf dem Server läuft. Liefert die gewählte Sitzung (<c>null</c> = nicht anhängen), den Schritt, der für diesen Server
    /// gemerkt wird, und ob tmux im Steuermodus anhängen soll – oder <c>null</c>, wenn der Benutzer abbricht (dann bleibt alles, wie es
    /// war). Geht von selbst auf: Was gerade getippt wird, gilt nicht ihm. Die Namen kommen vom Server und stehen gesäubert da.
    /// </summary>
    public async Task<(MuxSession? Chosen, MuxStep Step, bool Control)?> ChooseMuxAsync(Window window, SessionViewModel session, IReadOnlyList<MuxSession> running, MuxStep current, bool controlBefore)
        => running.Count > 0 && await ShowAsync(() => Paused(MuxDialog(session, running, current, controlBefore)), window, null, CancellationToken.None) is MuxAnswer answer
            ? (answer.Chosen, answer.Step, answer.Control)
            : null;

    private static FormDialog MuxDialog(SessionViewModel session, IReadOnlyList<MuxSession> running, MuxStep current, bool controlBefore)
    {
        var list = new ListBox
        {
            ItemsSource = running.Select(candidate => Format.Visible(candidate.ToString())).ToList(),
            SelectionMode = SelectionMode.Single | SelectionMode.AlwaysSelected,
            SelectedIndex = 0,
            MaxHeight = 260,
            Name = "MuxList",
        };
        AutomationProperties.SetName(list, L.Get("MuxListName"));

        var step = new ComboBox
        {
            ItemsSource = new List<string> { L.Get("MuxStepNone"), L.Get("MuxStepOffer"), L.Get("MuxStepAttach") },
            SelectedIndex = (int)current,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Name = "MuxStepBox",
        };

        // tmux kann seine Fenster der App überlassen (Steuermodus); bei screen gibt es das nicht.
        var control = Check(L.Get("MuxControl"), controlBefore);
        MuxSession? Chosen() => list.SelectedIndex is >= 0 and var index && index < running.Count ? running[index] : null;
        void Offer() => control.IsEnabled = Chosen() is { Kind: "tmux" };
        list.SelectionChanged += (_, _) => Offer();
        Offer();

        var content = new StackPanel { Width = 460, Spacing = 12 };
        content.Children.Add(list);
        content.Children.Add(control);
        content.Children.Add(Labeled(new TextBlock { Text = L.Get("MuxStepLabel") }, step));
        content.Children.Add(Hint(L.Get("MuxHint")));

        MuxStep Wanted() => (MuxStep)Math.Clamp(step.SelectedIndex, 0, 2);
        var dialog = new FormDialog(
            L.Get("MuxTitle", Format.Visible(session.Profile.Name)),
            content,
            (L.Get("MuxAttach"), () => Chosen() is { } chosen ? new MuxAnswer(chosen, Wanted(), control.IsChecked == true) : null),
            (L.Get("MuxNotNow"), () => new MuxAnswer(null, Wanted(), false)),
            focus: list);

        // In der Liste beginnt, wer sie mit den Pfeiltasten durchgeht: auf ihrer gewählten Zeile – die Liste selbst nimmt den Fokus nicht.
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(
            () => (list.ContainerFromIndex(Math.Max(list.SelectedIndex, 0)) ?? (Control)list).Focus(NavigationMethod.Directional),
            DispatcherPriority.Loaded);
        return dialog;
    }

    private sealed record MuxAnswer(MuxSession? Chosen, MuxStep Step, bool Control);
}
