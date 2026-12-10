using Avalonia.Controls;
using Avalonia.Input;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.Linux.Dialogs;

/// <summary>
/// Eine Frage mit eigenem Inhalt: Was übernommen wird, sagt <c>first</c> bzw. <c>second</c> beim Drücken ihres Knopfs. Abgebrochen
/// (Esc, geschlossen) heißt <c>null</c>. Der Titel des Fensters ist immer „NexusSSH“; die Überschrift steht im Dialog, sie kann den
/// Namen einer Datei vom Server enthalten.
/// </summary>
public sealed partial class FormDialog : AppDialog
{
    private readonly InputElement? _first;

    /// <param name="heading">Die Überschrift im Dialog; gekürzt und ohne Steuerzeichen gezeigt.</param>
    /// <param name="body">Der Inhalt.</param>
    /// <param name="first">Text und Antwort des ersten Knopfs; <c>null</c>: nur „Schließen“.</param>
    /// <param name="second">Text und Antwort eines zweiten Knopfs.</param>
    /// <param name="focus">Wohin der Fokus beim Öffnen geht; ohne Angabe „Abbrechen“.</param>
    public FormDialog(string heading, Control body, (string Text, Func<object?> Answer)? first, (string Text, Func<object?> Answer)? second = null, InputElement? focus = null)
    {
        InitializeComponent();
        Title = "NexusSSH";
        Heading.Text = PromptText.Line(heading, 320);
        Heading.IsVisible = Heading.Text.Length > 0;
        Body.Content = body;
        if (first is { } one)
        {
            FirstButton.Content = one.Text;
            FirstButton.Click += async (_, _) => await ApplyAsync(one.Answer);
        }

        FirstButton.IsVisible = first is not null;
        if (second is { } two)
        {
            SecondButton.Content = two.Text;
            SecondButton.Click += (_, _) => Take(two.Answer);
        }

        SecondButton.IsVisible = second is not null;
        CancelButton.Content = first is null ? L.Get("Close") : L.Get("Cancel");
        CancelButton.Click += (_, _) => Finish(null);
        _first = focus;
    }

    // Ob die Eingaben taugen und ob der erste Knopf gerade arbeitet: Drücken lässt er sich nur, wenn beides passt. Getrennt, damit
    // Tippen während der Arbeit den Knopf nicht wieder freigibt und das Ende der Arbeit ihn nicht für Eingaben freigibt, die nicht taugen.
    private bool _valid = true;
    private bool _busy;

    /// <summary>Ob die Eingaben taugen; drücken lässt sich der erste Knopf nur dann und nicht, solange er arbeitet (<see cref="Applying"/>).</summary>
    public bool CanConfirm
    {
        get => _valid;
        set
        {
            _valid = value;
            ShowConfirm();
        }
    }

    /// <summary>Ob der erste Knopf gerade arbeitet.</summary>
    internal bool IsBusy => _busy;

    /// <summary>Was auf „Abbrechen“ steht, wenn es mehr sagen soll (die Zeit, die einer Frage bleibt).</summary>
    internal string CancelText
    {
        get => CancelButton.Content as string ?? string.Empty;
        set => CancelButton.Content = value;
    }

    /// <summary>Ob Enter den ersten Knopf drückt; sonst ist „Abbrechen“ der Knopf für Enter.</summary>
    public bool ConfirmsOnEnter
    {
        get => FirstButton.IsDefault;
        set => (FirstButton.IsDefault, CancelButton.IsDefault) = (value, !value);
    }

    /// <summary>
    /// Was der erste Knopf tut, bevor der Dialog zugeht (der Kern rechnet, ein Server antwortet): <c>false</c> heißt, er bleibt offen,
    /// und im Dialog steht, woran es lag. Solange es läuft, lässt sich der Knopf nicht noch einmal drücken – auch nicht mit Enter. Geht
    /// der Dialog unterdessen zu (Esc, Abbrechen), läuft es zu Ende; was dann gilt, steht in der Ausgabe, und die Liste liest der Kern neu.
    /// </summary>
    public Func<Task<bool>>? Applying { get; set; }

    protected override InputElement First => _first ?? CancelButton;

    private void ShowConfirm() => FirstButton.IsEnabled = _valid && !_busy;

    private void Take(Func<object?> answer) => Finish(answer());

    private async Task ApplyAsync(Func<object?> answer)
    {
        // Ein gesperrter Knopf lässt sich nicht drücken; ein Klick, der doch ankommt (Enter kurz vor dem Sperren), tut nichts, solange
        // gearbeitet wird – und vor der Arbeit nichts mit Eingaben, die nicht taugen.
        if (_busy || (Applying is not null && !_valid))
        {
            return;
        }

        if (Applying is { } apply)
        {
            _busy = true;
            ShowConfirm();
            bool done;
            try
            {
                done = await apply();
            }
            finally
            {
                _busy = false;
                ShowConfirm();
            }

            if (!done || !IsVisible)
            {
                return;
            }
        }

        Take(answer);
    }
}
