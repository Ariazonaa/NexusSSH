namespace NexusSSH.Core.Terminals;

/// <summary>
/// Die Terminal-Seite (<c>Assets/terminal</c>), wie <see cref="TerminalHostCore"/> sie sieht: Er schickt ihr Nachrichten
/// (<see cref="TerminalMessages"/>); was sie meldet, reicht die Oberfläche an <see cref="TerminalHostCore.Receive"/>.
/// Alles läuft auf dem Thread der Oberfläche.
/// </summary>
public interface ITerminalPage
{
    /// <summary>
    /// Ob es die Seite noch gibt: <c>false</c>, sobald <see cref="Post"/> oder die Oberfläche gemerkt hat, dass sie abgebaut
    /// oder abgestürzt ist, und wieder <c>true</c>, sobald sie sich meldet. Vor ihrer ersten Meldung steht hier auch
    /// <c>false</c>. Ob sie schon Nachrichten annimmt, sagt das nicht: Das sagt erst ihr <c>ready</c>, und das merkt sich
    /// <see cref="TerminalHostCore"/>. Gelesen wird es nur unmittelbar nach <see cref="Post"/>.
    /// </summary>
    bool IsOpen { get; }

    /// <summary>
    /// Schickt der Seite eine Nachricht. Ist sie abgebaut, wirft das nicht: Dann ist <see cref="IsOpen"/> danach
    /// <c>false</c> – wer gerade etwas ändert (etwa eine Sitzung beendet), darf daran nicht scheitern.
    /// </summary>
    void Post(string json);

    /// <summary>Wertet in der Seite etwas aus; das Ergebnis als JSON. Nur für den Selbsttest – nie mit Text eines Servers.</summary>
    Task<string?> RunAsync(string script);
}
