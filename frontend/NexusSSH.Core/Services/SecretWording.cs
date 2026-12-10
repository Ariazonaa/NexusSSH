using NexusSSH.Core.Localization;

namespace NexusSSH.Core.Services;

/// <summary>
/// Was in der Rückfrage nach einem Geheimnis steht. Die eigenen Sätze nennen immer, um welches Konto es geht; was der Server
/// sagt, steht getrennt davon als sein Text da (<see cref="FromServer"/>, <see cref="Field"/>) und nie im Titel.
/// </summary>
public static class SecretWording
{
    /// <summary>Mehr Fragen auf einmal zeigt kein Dialog: Sie schöben die Knöpfe aus dem Bild.</summary>
    public const int MaxFields = 8;

    public static string Title(ConnectionPrompt.Secret prompt) => prompt.Kind switch
    {
        SecretKind.Passphrase => L.Get("PassphraseTitle"),
        SecretKind.KeyboardInteractive => L.Get("InteractiveTitle"),
        _ => L.Get("PasswordTitle"),
    };

    public static string Intro(ConnectionPrompt.Secret prompt) => prompt.Kind switch
    {
        SecretKind.Passphrase => L.Get("PassphraseIntroFor", PromptText.Line(prompt.KeyPath, 300), Account(prompt)),
        SecretKind.KeyboardInteractive => L.Get("InteractiveIntro", Account(prompt)),
        _ => L.Get("PasswordIntro", Account(prompt)),
    };

    /// <summary>Das Konto, um das es geht. Beides hat seine eigene Grenze: Ein langer Name verdeckt nicht, welcher Server fragt.</summary>
    public static string Account(ConnectionPrompt.Secret prompt) => $"{PromptText.Line(prompt.User, 64)}@{PromptText.Line(prompt.Host, 255)}";

    /// <summary>Überschrift und Hinweis des Servers; leer, wenn er nichts sagt.</summary>
    public static string FromServer(ConnectionPrompt.Secret prompt) => PromptText.Block($"{prompt.Name}\n{prompt.Instructions}");

    /// <summary>Wie ein Feld heißt. Eine Frage des Servers ist als solche zu erkennen.</summary>
    public static string Field(ConnectionPrompt.Secret prompt, SecretField field) => prompt.Kind switch
    {
        SecretKind.Passphrase => L.Get("PassphraseField"),
        SecretKind.Password => L.Get("PasswordField"),
        _ when PromptText.Line(field.Text) is { Length: > 0 } text => L.Get("InteractiveField", text),
        _ => L.Get("InteractiveFieldUnnamed"),
    };

    /// <summary>
    /// Ab dem zweiten Versuch war die vorige Eingabe falsch – nur bei Passwort und Passphrase, die Runden der Serverfragen
    /// zählen anders.
    /// </summary>
    public static bool WasWrong(ConnectionPrompt.Secret prompt) => prompt.Attempt > 1 && prompt.Kind != SecretKind.KeyboardInteractive;

    /// <summary>Wirft, wenn sich die Frage nicht zeigen lässt: Dann gilt sie als abgelehnt.</summary>
    public static void Check(ConnectionPrompt.Secret prompt)
    {
        if (prompt.Fields.Count > MaxFields)
        {
            throw new PromptRefusedException(L.Get("PromptTooManyFields", prompt.Fields.Count, MaxFields));
        }
    }
}

/// <summary>Eine Rückfrage, die die App nicht zeigt. Sie gilt als abgelehnt, und der Text sagt dem Benutzer, warum.</summary>
public sealed class PromptRefusedException(string message) : Exception(message);
