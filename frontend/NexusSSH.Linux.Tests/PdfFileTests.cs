using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Ein PDF wird über Poppler Seite für Seite zu einem Bild (<see cref="PdfFile"/>). Ohne Poppler auf dem Rechner gibt es nichts zu
/// zeichnen – dann liefert <see cref="PdfFile.Open"/> nichts, und der Betrachter zeigt seinen Hinweis.
/// </summary>
public sealed class PdfFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nexus-pdf-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // Eine Seite von 100 × 100 Punkten mit einem schwarzen Quadrat unten links (10…60), ohne Querverweise – die stellt Poppler selbst her.
    private string OnePage()
    {
        const string content = "0 0 0 rg 10 10 50 50 re f";
        var text = "%PDF-1.4\n"
            + "1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj\n"
            + "2 0 obj << /Type /Pages /Kids [3 0 R] /Count 1 >> endobj\n"
            + "3 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R >> endobj\n"
            + $"4 0 obj << /Length {content.Length} >> stream\n{content}\nendstream endobj\n"
            + "trailer << /Root 1 0 R >>\n%%EOF\n";
        var path = Path.Combine(_folder, "one page.pdf");
        File.WriteAllText(path, text, Encoding.ASCII);
        return path;
    }

    private static uint Pixel(WriteableBitmap bitmap, int x, int y)
    {
        using var frame = bitmap.Lock();
        return (uint)Marshal.ReadInt32(frame.Address, (y * frame.RowBytes) + (x * 4));
    }

    [AvaloniaFact]
    public void A_page_is_drawn_on_white_at_twice_its_size()
    {
        var path = OnePage();
        using var pdf = PdfFile.Open(path);
        if (!OperatingSystem.IsLinux() || !PdfFile.Available)
        {
            Assert.Null(pdf);
            return;
        }

        Assert.NotNull(pdf);
        Assert.Equal(1, pdf.PageCount);
        using var page = pdf.Render(0);
        Assert.NotNull(page);
        Assert.Equal((200, 200), (page.PixelSize.Width, page.PixelSize.Height));

        // BGRA, deckend: oben rechts weiß, im Quadrat (35 Punkte von links und unten) schwarz.
        Assert.Equal(0xFFFFFFFFu, Pixel(page, 190, 10));
        Assert.Equal(0xFF000000u, Pixel(page, 70, 200 - 70));

        Assert.Null(pdf.Render(1));
        Assert.Null(pdf.Render(-1));
    }

    [Fact]
    public void What_is_no_pdf_opens_as_nothing()
    {
        var path = Path.Combine(_folder, "kein.pdf");
        File.WriteAllText(path, "Das ist Text.");
        Assert.Null(PdfFile.Open(path));
        Assert.Null(PdfFile.Open(Path.Combine(_folder, "fehlt.pdf")));
    }
}
