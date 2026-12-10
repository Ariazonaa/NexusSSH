using Avalonia.Media.Imaging;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using SkiaSharp;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Liest ein Bild für den Betrachter. Die Datei kommt vom Server: Ein paar Hundert Bytes können ein Bild von 40 000 × 40 000 Punkten
/// ankündigen, und dekodiert bräuchte es Gigabytes. Deshalb erst der Kopf (Breite und Höhe, ohne zu dekodieren), und nur, was in die
/// Grenzen aus Core (<see cref="ViewerImageLimits"/>) passt, wird ein Bild.
/// </summary>
internal static class ViewerImages
{
    /// <summary>Das Bild – oder warum es keines gibt. Abseits der Oberfläche zu rufen.</summary>
    public static (Bitmap? Image, string? Problem) Load(string path)
    {
        try
        {
            using (var codec = SKCodec.Create(path))
            {
                if (codec is null)
                {
                    return (null, L.Get("PreviewNotText"));
                }

                if (ViewerImageLimits.Problem(codec.Info.Width, codec.Info.Height) is { } problem)
                {
                    return (null, problem);
                }
            }

            return (new Bitmap(path), null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or OutOfMemoryException)
        {
            return (null, L.Get("PreviewNotText"));
        }
    }
}
