namespace NexusSSH.Core.Terminals;

/// <summary>
/// Was <see cref="TerminalHostCore"/> von der Oberfläche braucht. Gerufen wird auf dem Thread der Oberfläche, außer
/// <see cref="Enqueue"/>: Ausgabe kommt von einem beliebigen Thread.
/// <para>
/// Der Wirt wartet mit <c>await</c> auf diese Antworten und macht danach auf dem Thread der Oberfläche weiter. Dort muss
/// deshalb ein <see cref="SynchronizationContext"/> stehen, der dorthin zurückführt, bevor der Wirt entsteht; fertig werden
/// dürfen die Aufgaben auf jedem Thread.
/// </para>
/// </summary>
public interface ITerminalHostUi
{
    /// <summary>Führt etwas demnächst auf dem Thread der Oberfläche aus – nie sofort, auch nicht von dort aus. Von jedem Thread aus.</summary>
    void Enqueue(Action action);

    /// <summary>Führt etwas nach dieser Zeit einmal auf dem Thread der Oberfläche aus.</summary>
    void After(TimeSpan delay, Action action);

    /// <summary>Gibt der Seite den Fokus – nur, wenn ihr Fenster schon vorn ist: Die App nimmt sich nie selbst den Vordergrund.</summary>
    void FocusPage();

    /// <summary>
    /// Dasselbe, aber niemand hat es verlangt: Die Anordnung hat sich geändert – vielleicht, weil ein Server es wollte. Wo der
    /// Benutzer gerade in ein Feld tippt, bleibt der Fokus dort (<see cref="FocusRules"/>).
    /// </summary>
    void OfferFocus() => FocusPage();

    /// <summary>
    /// Ob die Seite den Fokus hat. Ein Kürzel, das den Bereich wechselt, gilt nur dann: Ist der Benutzer unterdessen
    /// woanders, holte ihn eine verspätete Meldung zurück.
    /// </summary>
    bool HoldsFocus => true;

    /// <summary>Die Farbe hinter der Seite (<c>#rrggbb</c>).</summary>
    /// <param name="around">Auch die Flächen um das Terminal im Hauptfenster bekommen sie.</param>
    void ShowBackground(string color, bool around);

    /// <summary>
    /// Der Text der Zwischenablage; <c>null</c>, wenn kein Text darin steht oder er sich nicht holen lässt – dann wird nichts
    /// eingefügt. Werfen darf das nur <see cref="System.Runtime.InteropServices.COMException"/> und
    /// <see cref="UnauthorizedAccessException"/> (so meldet Windows, dass sie gerade einem anderen Programm gehört). Aus
    /// allem anderen macht die Oberfläche <c>null</c>: ein Programm, das den Text anbietet und dann nicht liefert, eine
    /// abgelaufene Frist, eine Form, die sich nicht lesen lässt, ein Fenster, das unterdessen schloss. Gerufen wird es nur
    /// auf eine Handlung des Benutzers hin.
    /// </summary>
    Task<string?> ReadClipboardAsync();

    /// <summary>
    /// Der Text, der zuletzt irgendwo markiert wurde (PRIMARY unter X11); <c>null</c>, wo es das nicht gibt, und sonst wie
    /// bei <see cref="ReadClipboardAsync"/>. Die Bitte der Seite allein genügt nicht: Gelesen wird nur, wenn der Benutzer
    /// gerade wirklich mit der mittleren Taste in sie geklickt hat.
    /// </summary>
    Task<string?> ReadSelectionAsync();

    /// <summary>
    /// Legt Text in die Zwischenablage, auf Wunsch auch als HTML (<see cref="RichCopy.ClipboardHtml"/>) und RTF.
    /// <c>false</c>, wenn sie sich nicht füllen ließ, etwa weil sie gerade einem anderen Programm gehört. Wer es sofort
    /// weiß, antwortet mit einer fertigen Aufgabe: Dann geschieht alles Weitere noch im selben Schritt.
    /// </summary>
    Task<bool> WriteClipboardAsync(string text, byte[]? html, string? rtf);

    /// <summary>
    /// Die Rückfrage vor dem Einfügen mehrerer Zeilen. <c>true</c> nur, wenn der Benutzer ausdrücklich zugestimmt hat:
    /// „Abbrechen“ ist die Vorgabe, und schließt die Frage ohne Antwort, heißt das „nein“.
    /// </summary>
    Task<bool> ConfirmPasteAsync(string title, string text, string confirm);

    /// <summary>Fragt, wohin eine Datei gespeichert werden soll; <c>null</c> bei Abbruch.</summary>
    /// <param name="name">Der vorgeschlagene Name.</param>
    /// <param name="kind">Wie die Art der Datei heißt.</param>
    /// <param name="extensions">Ihre Endungen mit Punkt; die erste ist die Vorgabe.</param>
    Task<string?> PickSaveFileAsync(string name, string kind, IReadOnlyList<string> extensions);

    /// <summary>
    /// Öffnet eine angeklickte Adresse im Browser. Sie ist geprüft (<see cref="TerminalMessages.WebLink"/>: nur
    /// <c>http</c> und <c>https</c>), stand aber in der Ausgabe eines Servers: Sie geht als Adresse an das System, nie
    /// über eine Befehlszeile, die eine Shell liest.
    /// </summary>
    void OpenLink(Uri link);

    /// <summary>Hält einen Fehler im Protokoll der App fest.</summary>
    void LogError(Exception exception);
}
