using System.Text;
using NexusSSH.Core.Terminals;

namespace NexusSSH.Core.Services;

/// <summary>
/// Der Text eines Hinweises des Desktops (unter Linux <c>org.freedesktop.Notifications</c>). Was darin steht, kann vom Server
/// kommen – ein Dateiname, die Meldung eines Programms im Terminal: ohne Steuerzeichen, begrenzt, und so, dass der Dienst daraus
/// weder Markup noch einen Link macht.
/// </summary>
public static class DesktopNotice
{
    /// <summary>Länger wird die Überschrift nicht.</summary>
    public const int MaxSummary = 120;

    /// <summary>Länger wird der Text nicht, über alle Zeilen.</summary>
    public const int MaxBody = 400;

    /// <summary>Mehr Zeilen hat der Text nicht.</summary>
    public const int MaxLines = 4;

    // Ohne Breite und ohne Umbruch: Der Text sieht aus wie vorher.
    private const char Joiner = '⁠';

    /// <summary>Die Überschrift: nach der Spezifikation nie Markup, eine Zeile.</summary>
    public static string Summary(string? text)
        => Defuse(TerminalMessages.NoticeText(Head(text, MaxSummary)?.Replace('\n', ' '), MaxSummary));

    /// <summary>
    /// Der Text. <paramref name="markup"/>: Der Dienst nennt <c>body-markup</c> – dann liest er <c>&lt;</c> und <c>&amp;</c> als
    /// Markup, und sie gehen maskiert hinüber. Gekürzt wird vorher: Ein halbes <c>&amp;lt;</c> verwürfe der Dienst als kaputtes
    /// Markup samt dem ganzen Text.
    /// </summary>
    public static string Body(string? text, bool markup)
    {
        var lines = (Head(text, MaxBody) ?? string.Empty)
            .Split('\n')
            .Select(line => TerminalMessages.NoticeText(line, MaxBody))
            .Where(line => line.Length > 0)
            .Take(MaxLines);
        var clean = Defuse(Cut(string.Join('\n', lines), MaxBody));
        return markup ? Escape(clean) : clean;
    }

    private static string Cut(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        // Nicht mitten in einem Ersatzpaar.
        var length = max - 1;
        if (char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length] + "…";
    }

    // Erst kürzen, dann säubern: Ein Server kann Kilobytes schicken.
    private static string? Head(string? text, int max) => text is { Length: var length } && length > max * 4 ? text[..(max * 4)] : text;

    // Manche Dienste machen aus einer Adresse im Text selbst einen Link (GNOME Shell: Schema://, www., name.tld/; dunst dazu mailto:).
    // Ein Zeichen ohne Breite vor jedem Punkt, Schrägstrich, Doppelpunkt und @ nimmt ihnen das Muster.
    private static string Defuse(string text)
    {
        var defused = new StringBuilder(text.Length + 8);
        foreach (var character in text)
        {
            if (character is '.' or '/' or ':' or '@')
            {
                defused.Append(Joiner);
            }

            defused.Append(character);
        }

        return defused.ToString();
    }

    private static string Escape(string text)
        => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
}
