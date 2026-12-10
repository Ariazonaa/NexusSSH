using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.ViewModels;

/// <summary>
/// Für welche Sitzung die Befehlspalette aufging. Was einer Sitzung gilt, geschieht nur mit dieser: Bis jemand Enter drückt,
/// kann ein Server sie beendet haben – und bei Enter sucht die Palette noch einmal, also in dem, was für die nächste ginge.
/// Beim ersten Mal geschieht dann nichts, die Palette sagt warum (<see cref="Notice"/>, auch im Protokoll) und gilt ab da der
/// Sitzung, die jetzt aktiv ist; was im Feld steht, bleibt. Ein zweites Enter meint sie – aber erst, wenn der Satz zu sehen war
/// (<see cref="Seen"/>) und danach eine Weile kein Enter kam (<see cref="InputPause"/>, wie die erste Taste eines Dialogs): Wer
/// „Tab schließen“ zweimal schnell drückt, weil nichts geschah, schließt sonst den nächsten. Nur auf dem Thread der Oberfläche.
/// </summary>
public sealed class CommandPalette(ShellViewModel shell, TimeProvider? time = null)
{
    private MenuTarget? _target;
    private bool _unseen;
    private InputPause? _pause;

    /// <summary>Warum zuletzt nichts geschah; <c>null</c>, wenn es nichts zu sagen gibt. Steht über den Zeilen der Palette.</summary>
    public string? Notice { get; private set; }

    /// <summary>Der Benutzer öffnet sie: Sie gilt der Sitzung, die jetzt aktiv ist.</summary>
    public void Open()
    {
        _target = new MenuTarget(shell);
        Forget();
    }

    /// <summary>Ob der Satz neu ist und noch gezeigt werden muss (<see cref="Seen"/>).</summary>
    public bool IsUnseen => _unseen;

    /// <summary>
    /// Der Satz ist zu sehen (und angesagt). Ein Enter zählt wieder, sobald eine Weile keines kam: Was bis dahin kommt, galt noch
    /// dem, was nicht geschah.
    /// </summary>
    public void Seen()
    {
        if (_unseen)
        {
            _unseen = false;
            _pause = new InputPause(time ?? TimeProvider.System);
        }
    }

    /// <summary>
    /// Die Zeilen zu dem, was im Feld steht. Solange dort etwas steht, bleibt das Ziel, auch wenn der Fokus zwischendurch
    /// woanders war (ein Dialog, der von selbst zuging); ein leeres Feld beginnt von vorn. Immer eine echte Liste: Sie geht als
    /// <c>ItemsSource</c> an die Oberfläche (<see cref="BindableList"/>).
    /// </summary>
    public IReadOnlyList<PaletteItem> Search(string? text)
    {
        NoteText(text);
        _target ??= new MenuTarget(shell);
        var found = shell.SearchPalette(text);
        return Notice is { } notice ? BindableList.Of<PaletteItem>([new PaletteItem(PaletteKind.Notice, notice, string.Empty, string.Empty, () => { }), .. found]) : found;
    }

    /// <summary>Was jetzt im Feld steht.</summary>
    public void NoteText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            _target = null;
            Forget();
        }
    }

    /// <summary>
    /// Ob die Zeile ausgeführt werden darf. Wenn nicht, weil sie einer anderen Sitzung galt, gilt die Palette ab jetzt der aktiven
    /// (<see cref="Notice"/>). Der Satz selbst führt nichts aus und ändert nichts, ebenso ein Enter, das zu früh kommt.
    /// </summary>
    public bool Accepts(PaletteItem item)
    {
        if (item.Kind == PaletteKind.Notice)
        {
            return false;
        }

        if (!item.ForSession)
        {
            return true;
        }

        if (_unseen || _pause?.Swallows() == true)
        {
            return false;
        }

        if (_target is { IsShown: true })
        {
            return true;
        }

        var meant = _target?.Name ?? string.Empty;
        _target = new MenuTarget(shell);
        Notice = L.Get("PaletteRetarget", meant, Format.Visible(shell.ActiveSession?.Title ?? string.Empty));
        _unseen = true;
        shell.Log(Notice, LogSeverity.Warning);
        return false;
    }

    /// <summary>Führt eine Zeile aus, die <see cref="Accepts"/> angenommen hat; danach beginnt die Palette von vorn.</summary>
    public void Run(PaletteItem item)
    {
        _target = null;
        Forget();
        item.Run();
    }

    private void Forget() => (Notice, _unseen, _pause) = (null, false, null);
}
