using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using NexusSSH.Core.Localization;

namespace NexusSSH.Linux;

/// <summary>Ein Hinweis über den Karten, bis der Benutzer ihn schließt.</summary>
public sealed partial class Notice(string text, Action<Notice> dismiss)
{
    public string Text { get; } = text;

    /// <summary>Der Knopf daneben: Mit der Tab-Taste erreicht, liest eine Sprachausgabe nur ihn vor.</summary>
    public string CloseName { get; } = $"{L.Get("Close")}: {text}";

    [RelayCommand]
    private void Dismiss() => dismiss(this);

    public override string ToString() => Text;
}

/// <summary>
/// Die Hinweise vom Start über den Karten. Jeder erscheint einmal: Kommt derselbe noch einmal, auch nachdem er geschlossen wurde, bleibt
/// es dabei. Was unterwegs schiefgeht, zählt „Probleme n“ in der Zeile unten.
/// </summary>
public sealed class Notices
{
    private readonly HashSet<string> _shown = new(StringComparer.Ordinal);

    public ObservableCollection<Notice> Items { get; } = [];

    /// <summary><c>false</c>, wenn es diesen Hinweis schon gab.</summary>
    public bool Add(string text)
    {
        if (!_shown.Add(text))
        {
            return false;
        }

        Items.Add(new Notice(text, notice => Items.Remove(notice)));
        return true;
    }
}
