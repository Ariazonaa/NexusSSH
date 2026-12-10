using Avalonia.Controls;
using NexusSSH.Core.Terminals;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Controls;

/// <summary>
/// Die Terminal-Seite als Bedienelement – ein eingebetteter Browser (<see cref="WebKitPage"/>) oder, in Tests, eine, die nur
/// aufschreibt. Alles auf dem Thread der Oberfläche.
/// </summary>
internal interface ITerminalView : ITerminalPage
{
    /// <summary>Was davon im Fenster steht.</summary>
    Control Control { get; }

    /// <summary>Die Seite meldet etwas, als JSON – ungeprüft.</summary>
    event Action<string>? Message;

    /// <summary>Die Seite ist abgestürzt oder hängt.</summary>
    event Action<PageFailure>? Failed;

    /// <summary>
    /// Ob sie den Fokus ihres Fensters nehmen darf: nicht, solange ein Dialog darüber offen oder ein anderes Fenster der App
    /// vorn ist.
    /// </summary>
    bool CanTakeFocus { get; }

    /// <summary>Ob sie den Fokus vor einem Dialog hatte und ihn danach zurückbekommt.</summary>
    bool ExpectsFocus { get; }

    /// <summary>
    /// Gibt ihr den Fokus, in ihrem Fenster – wenn sie ihn dafür nehmen darf (<see cref="FocusRules"/>). Den Vordergrund nimmt
    /// sie sich damit nicht.
    /// </summary>
    void Focus(FocusRequest request);

    /// <summary>Der zuletzt irgendwo markierte Text, wenn der Benutzer gerade mit der mittleren Taste in sie geklickt hat.</summary>
    Task<string?> ReadSelectionAsync();

    /// <summary>Beendet eine, die nicht mehr antwortet; sie meldet sich dann als abgestürzt.</summary>
    void Stop();

    /// <summary>Lädt sie neu, mit einem neuen Prozess.</summary>
    void Reload();

    /// <summary>Das Fenster schließt: Von jetzt an bekommt sie keine Taste mehr, und der Fokus geht zurück an die App.</summary>
    void Release();
}
