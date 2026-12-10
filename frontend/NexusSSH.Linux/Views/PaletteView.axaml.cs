using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Controls;

namespace NexusSSH.Linux.Views;

/// <summary>Eine Zeile der Palette, wie sie dasteht: Was ein Server oder eine fremde Datei nannte, nur gesäubert.</summary>
public sealed record PaletteRow(PaletteItem Item)
{
    public string Title { get; } = Format.Visible(Item.Title);

    public string Detail { get; } = Format.Visible(Item.Detail);

    public string Shortcut => Item.Shortcut;

    /// <summary>Titel und Einzelheit – so liest eine Sprachausgabe die Zeile.</summary>
    public override string ToString() => Detail.Length > 0 ? $"{Title}, {Detail}" : Title;
}

/// <summary>
/// Die Befehlspalette (<see cref="CommandPalette"/>): Ihr Ziel entsteht beim Öffnen und bleibt, solange Text im Feld steht. Passt es nicht
/// mehr, geschieht beim ersten Enter nichts, und sie sagt warum; das zweite zählt erst, wenn der Satz zu sehen war.
/// </summary>
public sealed partial class PaletteView : UserControl
{
    private readonly ShellViewModel _shell;
    private List<PaletteRow> _rows = [];

    internal PaletteView(ShellViewModel shell, TimeProvider? time = null)
    {
        _shell = shell;
        Palette = new CommandPalette(shell, time);
        InitializeComponent();
        PaletteBox.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        PaletteBox.TextChanged += (_, _) => OnTextChanged();
        PaletteBox.GotFocus += (_, _) => ShowSuggestions();
        PaletteBox.LostFocus += (_, _) => Suggestions.IsOpen = false;
        // Schon beim Drücken: Danach verlöre das Feld den Fokus, und die Zeilen gingen zu, bevor der Klick zählt.
        Rows.AddHandler(
            PointerPressedEvent,
            (_, e) =>
            {
                if (e.GetCurrentPoint(Rows).Properties.IsLeftButtonPressed
                    && (e.Source as Control)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is PaletteRow row)
                {
                    e.Handled = true;
                    Submit(row);
                }
            },
            RoutingStrategies.Tunnel);
        Spoken.Follow(NoticeText);

        // Der Fokus bleibt im Feld: Welche Zeile gewählt ist, hört eine Sprachausgabe am Namen des Felds.
        Rows.SelectionChanged += (_, _) => AnnounceChoice();
    }

    internal CommandPalette Palette { get; }

    /// <summary>
    /// Wohin der Fokus geht, wenn die Palette zugeht (Esc, oder vor einem Befehl): ins Terminal, auf die offenen Einstellungen oder zu den
    /// Reitern – das weiß das Fenster.
    /// </summary>
    internal Action FocusBack { get; set; } = () => { };

    /// <summary>Ein Befehl ist gelaufen (seine Kennung): Zeigt er eine Seite, nimmt sie das Fenster danach in den Fokus.</summary>
    internal Action<string> Ran { get; set; } = _ => { };

    /// <summary>Die Zeilen, die gerade dastehen; die Tests sehen so hinein.</summary>
    internal IReadOnlyList<PaletteRow> Shown => _rows;

    internal bool HasFocus => PaletteBox.IsKeyboardFocusWithin;

    /// <summary>Strg+Umschalt+P oder die Palette aus einem Menü: Sie gilt der Sitzung, die jetzt aktiv ist.</summary>
    internal void Open()
    {
        Palette.Open();
        PaletteBox.Focus();
        ShowSuggestions();
    }

    private void AnnounceChoice()
    {
        var before = AutomationProperties.GetName(PaletteBox);
        var name = Rows.SelectedItem is PaletteRow row ? $"{L.Get("CmdPalette")}: {row}" : L.Get("CmdPalette");
        if (name != before)
        {
            AutomationProperties.SetName(PaletteBox, name);
            Spoken.NameChanged(PaletteBox, before);
        }
    }

    // Auch Text, den eine Bedienhilfe einträgt, zählt als Eingabe – nur das eigene Leeren nach einem Befehl nicht.
    private void OnTextChanged()
    {
        Palette.NoteText(PaletteBox.Text);
        if (PaletteBox.IsKeyboardFocusWithin)
        {
            ShowSuggestions();
        }
    }

    // Der Fokus kommt auch von selbst wieder (ein Dialog ging zu): Solange etwas im Feld steht, gilt die Palette weiter derselben.
    private void ShowSuggestions()
    {
        var found = Palette.Search(PaletteBox.Text);
        var notice = found.FirstOrDefault(item => item.Kind == PaletteKind.Notice)?.Title;
        NoticeText.Text = notice is null ? string.Empty : Format.Visible(notice);
        NoticeBar.IsVisible = notice is not null;

        // Was diese Fassung noch nicht kann, steht nicht da: Enter täte nichts.
        _rows = [.. found.Where(item => item.Kind != PaletteKind.Notice && !NotBuilt.Lacks(item.Id)).Select(item => new PaletteRow(item))];
        Rows.ItemsSource = _rows;
        Rows.SelectedIndex = _rows.Count > 0 ? 0 : -1;
        Suggestions.IsOpen = PaletteBox.IsKeyboardFocusWithin && (_rows.Count > 0 || notice is not null);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down or Key.Up when _rows.Count > 0:
                if (!Suggestions.IsOpen)
                {
                    ShowSuggestions();
                }
                else
                {
                    Rows.SelectedIndex = (Math.Max(Rows.SelectedIndex, 0) + (e.Key == Key.Down ? 1 : _rows.Count - 1)) % _rows.Count;
                    Rows.ScrollIntoView(Rows.SelectedIndex);
                }

                break;

            case Key.Enter when e.KeyModifiers == KeyModifiers.None:
                Submit(Rows.SelectedItem as PaletteRow);
                break;

            case Key.Escape:
                Leave();
                break;

            default:
                return;
        }

        e.Handled = true;
    }

    // Enter ohne Auswahl nimmt den ersten Treffer.
    private void Submit(PaletteRow? chosen)
    {
        if ((chosen ?? _rows.FirstOrDefault())?.Item is not { } item)
        {
            return;
        }

        // Die Sitzung, für die die Palette aufging, ist nicht mehr die aktive: Es geschieht nichts, der Text bleibt, und ein zweites
        // Enter meint die, die jetzt da ist. Ein Enter, das zu früh kam, tut nichts – auch nicht noch einmal ansagen.
        if (!Palette.Accepts(item))
        {
            if (Palette.IsUnseen)
            {
                Dispatcher.UIThread.Post(ShowNotice);
            }

            return;
        }

        PaletteBox.Text = string.Empty;
        Suggestions.IsOpen = false;
        Rows.SelectedIndex = -1;

        // Zurück ins Terminal – und zwar vor dem Befehl: Holt der Befehl den Fokus selbst (Suche, Dialog, Einstellungen), kommt das danach.
        FocusBack();

        Palette.Run(item);
        if (item.Id is { } id)
        {
            Ran(id);
        }
    }

    // Warum nichts geschah, steht über den Zeilen und wird angesagt; erst dann zählt ein zweites Enter.
    private void ShowNotice()
    {
        ShowSuggestions();
        if (Suggestions.IsOpen && NoticeBar.IsVisible)
        {
            Palette.Seen();
        }
    }

    // Esc: Die Palette ist zu, ihr Text weg; der Benutzer ist wieder, wo er tippen kann.
    private void Leave()
    {
        Suggestions.IsOpen = false;
        PaletteBox.Text = string.Empty;
        Rows.SelectedIndex = -1;
        FocusBack();
    }
}
