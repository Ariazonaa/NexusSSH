using NexusSSH.Core.Localization;

namespace NexusSSH.Core.Terminals;

/// <summary>Was am Prozess der Terminal-Seite schiefging.</summary>
public enum TerminalPageFailure
{
    /// <summary>Der Prozess der Seite ist abgestürzt oder wurde beendet – sie lässt sich neu laden.</summary>
    Crashed,

    /// <summary>Der Browser-Prozess dahinter ist beendet – das Bedienelement muss neu aufgebaut werden.</summary>
    BrowserExited,

    /// <summary>Die Seite antwortet seit einer Weile nicht mehr; vielleicht fängt sie sich noch.</summary>
    Hangs,
}

/// <summary>Was die Oberfläche nach einer Störung, einer Meldung oder beim Neuladen tun soll.</summary>
public enum PageRecoveryAction
{
    /// <summary>Nichts (etwa ein fremder Hilfsprozess oder das Fenster schließt schon).</summary>
    None,

    /// <summary>Die Karte mit Hinweis und „Neu laden“ zeigen; die Seite weicht.</summary>
    ShowProblem,

    /// <summary>Die Karte wieder ausblenden und die Seite zeigen (sie hat sich gefangen).</summary>
    HideProblem,

    /// <summary>Die bestehende Seite neu laden; die Karte weicht.</summary>
    Reload,

    /// <summary>Das Bedienelement der Seite neu aufbauen und sie laden; die Karte weicht.</summary>
    Recreate,
}

/// <summary>Wohin der Fokus beim Zeigen der Problemkarte geht.</summary>
public enum ProblemFocusTarget
{
    /// <summary>Der Fokus bleibt, wo er ist (das Terminal hatte ihn nicht).</summary>
    None,

    /// <summary>Auf die Karte selbst (solange die Seite hängt oder sich nicht neu laden lässt).</summary>
    Card,

    /// <summary>Auf den Knopf „Neu laden“ (nach einem Absturz).</summary>
    ReloadButton,
}

/// <summary>
/// Hält Zustand und Übergänge fest, wenn der Prozess der Terminal-Seite abstürzt oder hängt (unter Windows über
/// <c>CoreWebView2.ProcessFailed</c>). Meldet den Verlust an <see cref="TerminalHostCore.PageLost"/>, damit angehaltene
/// Sitzungen nicht nach 1 MiB Ausgabe stehen bleiben, und sagt der Oberfläche, was sie zeigen und wie sie neu laden soll.
/// </summary>
public sealed class TerminalPageRecovery(Action pageLost)
{
    private bool _lost;
    private bool _needsRecreate;
    private bool _hangs;
    private bool _gone;
    private bool _problemShown;
    private bool _hadFocus;
    private bool _released;

    /// <summary>Ob die Karte mit dem Hinweis gerade zu sehen ist.</summary>
    public bool IsProblemShown => _problemShown;

    /// <summary>Ob die Seite gerade hängt (statt abgestürzt zu sein) – vielleicht fängt sie sich noch.</summary>
    public bool IsHanging => _hangs;

    /// <summary>Ob sich die Seite auf der Karte noch neu laden lässt (nicht, wenn ihr Kern endgültig fort ist).</summary>
    public bool CanReload => _problemShown && !_gone;

    /// <summary>
    /// Ob der Fokus auf den Knopf „Neu laden“ darf: nach einem Absturz ja, beim Hängen nicht – der Benutzer tippt
    /// vielleicht gerade weiter, und die Eingabetaste beendete eine Seite, die sich noch gefangen hätte.
    /// </summary>
    public bool FocusReloadButton => _problemShown && !_hangs && !_gone;

    /// <summary>Überschrift der Karte.</summary>
    public string ProblemTitle => _gone ? L.Get("TerminalPageGone") : _hangs ? L.Get("TerminalPageHangs") : L.Get("TerminalPageCrashed");

    /// <summary>Erklärung auf der Karte.</summary>
    public string ProblemText => _gone ? L.Get("TerminalPageGoneText") : _hangs ? L.Get("TerminalPageHangsText") : L.Get("TerminalPageCrashedText");

    /// <summary>Der Prozess hat versagt; <c>null</c> für Hilfsprozesse (GPU, Utility), die WebView2 selbst neu startet.</summary>
    public PageRecoveryAction OnProcessFailed(TerminalPageFailure? failure)
    {
        if (_released || _gone || failure is null)
        {
            return PageRecoveryAction.None;
        }

        if (failure == TerminalPageFailure.Hangs)
        {
            // Ist sie schon abgestürzt, überschreibt ein nachlaufendes „hängt“ das nicht.
            if (_lost)
            {
                return PageRecoveryAction.None;
            }

            _hangs = true;
            _problemShown = true;
            return PageRecoveryAction.ShowProblem;
        }

        _hangs = false;
        _needsRecreate |= failure == TerminalPageFailure.BrowserExited;
        _problemShown = true;
        if (!_lost)
        {
            _lost = true;
            pageLost();
        }

        return PageRecoveryAction.ShowProblem;
    }

    /// <summary>Die Seite hat sich gemeldet: Hing sie, fängt sie sich damit von selbst.</summary>
    public PageRecoveryAction OnMessage()
    {
        if (_released || !_problemShown || _lost)
        {
            return PageRecoveryAction.None;
        }

        _problemShown = false;
        _hangs = false;
        return PageRecoveryAction.HideProblem;
    }

    /// <summary>Der Benutzer verlangt „Neu laden“.</summary>
    public PageRecoveryAction Reload()
    {
        if (_released || _gone)
        {
            return PageRecoveryAction.None;
        }

        var action = _needsRecreate || _hangs ? PageRecoveryAction.Recreate : PageRecoveryAction.Reload;
        pageLost();
        _lost = false;
        _hangs = false;
        _needsRecreate = false;
        _problemShown = false;
        return action;
    }

    /// <summary>
    /// Das bestehende WebView ließ sich nicht mehr neu laden (etwa nach <see cref="TerminalPageFailure.BrowserExited"/>):
    /// Die Karte weist ohne Knopf auf den Neustart hin, die Sitzungen laufen weiter.
    /// </summary>
    public PageRecoveryAction OnReloadFailed()
    {
        if (_released)
        {
            return PageRecoveryAction.None;
        }

        _gone = true;
        _hangs = false;
        _needsRecreate = false;
        _problemShown = true;
        if (!_lost)
        {
            _lost = true;
            pageLost();
        }

        return PageRecoveryAction.ShowProblem;
    }

    /// <summary>
    /// Entscheidet beim Zeigen der Karte, wohin der Fokus gehört, und merkt sich, ob das Terminal ihn hatte.
    /// Hatte weder das Terminal noch die Karte den Fokus, bleibt er, wo er ist.
    /// </summary>
    public ProblemFocusTarget FocusForProblem(bool terminalHasFocus, bool problemHasFocus)
    {
        _hadFocus |= terminalHasFocus;
        if (!_problemShown || (!terminalHasFocus && !problemHasFocus))
        {
            return ProblemFocusTarget.None;
        }

        return FocusReloadButton ? ProblemFocusTarget.ReloadButton : ProblemFocusTarget.Card;
    }

    /// <summary>
    /// Entscheidet beim Ausblenden der Karte (Neuladen oder Erholung), ob der Fokus zurück ins Terminal geht,
    /// und setzt den gemerkten Fokus zurück. Wer unterdessen woanders hin gewechselt ist, bleibt dort.
    /// </summary>
    public bool ShouldReturnFocus(bool problemHasFocus, bool focusIsNobody)
    {
        var giveBack = problemHasFocus || (_hadFocus && focusIsNobody);
        _hadFocus = false;
        return giveBack;
    }

    /// <summary>
    /// Solange die Seite hängt und der Fokus auf der Karte liegt, bleibt Tab dort: Wer blind weitertippt, landet nicht
    /// auf „Neu laden“ oder anderswo im Fenster.
    /// </summary>
    public bool BlocksTab(bool problemCardHasFocus) => _hangs && problemCardHasFocus;

    /// <summary>Das Fenster schließt: späte Ereignisse tun nichts mehr.</summary>
    public void Release() => _released = true;
}
