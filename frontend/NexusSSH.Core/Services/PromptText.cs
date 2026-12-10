using System.Globalization;
using System.Text;

namespace NexusSSH.Core.Services;

/// <summary>
/// Text eines Servers in einer Rückfrage: seine Überschrift, sein Hinweis, die Namen seiner Felder. Wer ihn schickt, ist noch
/// nicht einmal angemeldet, und der Dialog gehört der App: Der Text darf ihn nicht sprengen, nichts überdecken und sich nicht
/// als etwas anderes ausgeben. Nur für die Anzeige.
/// </summary>
public static class PromptText
{
    /// <summary>So lang ist eine Zeile höchstens (ein Feld, ein Konto).</summary>
    public const int LineLength = 160;

    /// <summary>So lang ist ein Absatz höchstens, und so viele Zeilen hat er. Ein QR-Code aus Zeichen passt hinein.</summary>
    public const int BlockLength = 6000;

    public const int BlockLines = 60;

    // Mehr Zeichen, die auf dem vorigen sitzen, braucht keine Schrift; gestapelt überdeckten sie, was darüber und darunter steht.
    private const int MaxMarks = 3;

    /// <summary>Eine Zeile: Zeilenumbrüche und alles Unsichtbare erscheinen als Zeichen.</summary>
    public static string Line(string? text, int longest = LineLength) => Clean((text ?? string.Empty).Trim(), longest);

    /// <summary>Ein Absatz: Zeilen bleiben Zeilen, mehr als eine leere hintereinander nicht.</summary>
    public static string Block(string? text)
    {
        var lines = new List<string>();
        var left = BlockLength;
        var cut = false;
        foreach (var line in (text ?? string.Empty).ReplaceLineEndings("\n").Split('\n'))
        {
            var empty = string.IsNullOrWhiteSpace(line);
            if (empty && (lines.Count == 0 || lines[^1].Length == 0))
            {
                continue;
            }

            if (lines.Count >= BlockLines || left <= 0)
            {
                cut = true;
                break;
            }

            var shown = empty ? string.Empty : Clean(line.TrimEnd(), left);
            lines.Add(shown);
            left -= shown.Length + 1;
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return string.Join('\n', lines) + (cut ? "\n…" : string.Empty);
    }

    private static string Clean(string text, int longest)
    {
        var clean = new StringBuilder();
        var marks = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (clean.Length >= longest)
            {
                return clean.Append('…').ToString();
            }

            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpacingCombiningMark:
                    if (++marks <= MaxMarks)
                    {
                        clean.Append(rune);
                    }

                    continue;

                // Was nicht zu sehen ist (weiche Trennstriche, Zeichen ohne Breite, gedrehte Schrift), ist als etwas zu sehen.
                case UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned:
                    clean.Append(Rune.ReplacementChar);
                    break;

                case UnicodeCategory.SpaceSeparator:
                    clean.Append(' ');
                    break;

                default:
                    clean.Append(Core.Format.Visible(rune.ToString()));
                    break;
            }

            marks = 0;
        }

        return clean.ToString();
    }
}
