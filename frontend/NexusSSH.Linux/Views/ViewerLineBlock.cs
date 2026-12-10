using Avalonia.Controls;
using Avalonia.Controls.Documents;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Eine Zeile des Betrachters: reiner Text (ohne Steuerzeichen, das tut Core), in Stücken mit der Farbe dessen, was sie sind
/// (<see cref="SyntaxColors"/>). Die Farben kommen aus den Ressourcen und folgen dem Aussehen.
/// </summary>
internal sealed class ViewerLineBlock : TextBlock
{
    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        var inlines = new InlineCollection();
        if (DataContext is ViewerLine line)
        {
            if (line.Spans.Count == 0)
            {
                inlines.Add(new Run(line.Text));
            }

            foreach (var span in line.Spans)
            {
                var run = new Run(line.Text.Substring(span.Start, span.Length));
                if (BrushOf(span.Token) is { } key)
                {
                    run.Bind(TextElement.ForegroundProperty, run.GetResourceObservable(key));
                }

                inlines.Add(run);
            }
        }

        Inlines = inlines;
    }

    /// <summary>Welche Farbe ein Stück hat; <c>null</c>: die der Schrift.</summary>
    internal static string? BrushOf(SyntaxToken token) => token switch
    {
        SyntaxToken.Comment => "SyntaxCommentBrush",
        SyntaxToken.String => "SyntaxStringBrush",
        SyntaxToken.Number => "SyntaxNumberBrush",
        SyntaxToken.Key => "SyntaxKeyBrush",
        SyntaxToken.Section or SyntaxToken.Tag => "SyntaxTagBrush",
        _ => null,
    };
}
