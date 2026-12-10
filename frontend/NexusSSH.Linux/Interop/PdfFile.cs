using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace NexusSSH.Linux.Interop;

/// <summary>
/// Ein PDF, Seite für Seite zu einem Bild gerendert – wie unter Windows (<c>Windows.Data.Pdf</c>): über Poppler
/// (<c>libpoppler-glib</c>, dieselbe Bibliothek wie Evince, Okular und die Vorschau der Dateimanager) in eine Fläche von Cairo.
/// Gezeichnet wird nur; Verweise, Formulare und Skripte des PDF tun nichts. Die Datei ist die Kopie im Arbeitsordner der App,
/// Größere holt der Betrachter gar nicht erst (<see cref="Core.ViewModels.FileViewerViewModel"/>).
/// <para>
/// Poppler ist kein fester Teil der App: Fehlt die Bibliothek, gilt <see cref="Available"/> nicht, und der Betrachter zeigt wie
/// bisher einen Hinweis. Ein Dokument ist nicht für mehrere Threads gedacht – alles daran läuft unter einer Sperre.
/// </para>
/// </summary>
internal sealed unsafe partial class PdfFile : IDisposable
{
    private const string LibPoppler = "libpoppler-glib.so.8";
    private const string LibCairo = "libcairo.so.2";
    private const string LibGLib = "libglib-2.0.so.0";
    private const string LibGObject = "libgobject-2.0.so.0";

    // CAIRO_FORMAT_ARGB32: je Bildpunkt vier Bytes, vormultipliziert, in der Reihenfolge des Rechners – auf x86 und ARM BGRA.
    private const int Argb32 = 0;

    /// <summary>So groß wird eine Seite gerendert: etwa 144 dpi, die längere Seite höchstens so viele Bildpunkte.</summary>
    internal const double Scale = 2.0;
    internal const int MaxSide = 4096;

    private static readonly Lazy<bool> Probe = new(() =>
        NativeLibrary.TryLoad(LibPoppler, out _) && NativeLibrary.TryLoad(LibCairo, out _));

    private readonly Lock _lock = new();
    private nint _document;

    private PdfFile(nint document, int pages) => (_document, PageCount) = (document, pages);

    /// <summary>Ob dieser Rechner ein PDF zeichnen kann (Poppler und Cairo sind da).</summary>
    public static bool Available => Probe.Value;

    public int PageCount { get; }

    /// <summary>Öffnet die Datei; <c>null</c>, wenn sie kein lesbares PDF mit Seiten ist (oder Poppler fehlt).</summary>
    public static PdfFile? Open(string path)
    {
        if (!Available)
        {
            return null;
        }

        nint error = 0;
        var uri = FilenameToUri(path, 0, &error);
        if (uri == 0)
        {
            FreeError(error);
            return null;
        }

        nint document;
        try
        {
            document = NewFromFile(uri, 0, &error);
        }
        finally
        {
            Free(uri);
        }

        if (document == 0)
        {
            FreeError(error);
            return null;
        }

        var pages = PagesOf(document);
        if (pages > 0)
        {
            return new PdfFile(document, pages);
        }

        Unref(document);
        return null;
    }

    /// <summary>Rendert eine Seite (ab 0) auf weißem Grund; <c>null</c>, wenn es sie nicht gibt oder sie sich nicht zeichnen lässt.</summary>
    public WriteableBitmap? Render(int index)
    {
        lock (_lock)
        {
            if (_document == 0 || index < 0 || index >= PageCount)
            {
                return null;
            }

            var page = PageOf(_document, index);
            if (page == 0)
            {
                return null;
            }

            try
            {
                double width, height;
                PageSize(page, &width, &height);
                if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
                {
                    return null;
                }

                var scale = Math.Min(Scale, MaxSide / Math.Max(width, height));
                var (pixelsWide, pixelsHigh) = ((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale));
                return Draw(page, scale, Math.Max(1, pixelsWide), Math.Max(1, pixelsHigh));
            }
            finally
            {
                Unref(page);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_document != 0)
            {
                Unref(_document);
                _document = 0;
            }
        }
    }

    private static WriteableBitmap? Draw(nint page, double scale, int width, int height)
    {
        var surface = ImageSurfaceCreate(Argb32, width, height);
        if (surface == 0)
        {
            return null;
        }

        try
        {
            if (SurfaceStatus(surface) != 0)
            {
                return null;
            }

            var cairo = Create(surface);
            try
            {
                // Ein PDF hat keinen Hintergrund: ohne Weiß darunter stünde schwarzer Text auf dem dunklen Betrachter.
                SetSourceRgb(cairo, 1, 1, 1);
                Paint(cairo);
                ScaleBy(cairo, scale, scale);
                RenderPage(page, cairo);
            }
            finally
            {
                Destroy(cairo);
            }

            SurfaceFlush(surface);
            var data = ImageSurfaceData(surface);
            var stride = ImageSurfaceStride(surface);
            if (data == null || stride < width * 4)
            {
                return null;
            }

            var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var frame = bitmap.Lock();
            for (var row = 0; row < height; row++)
            {
                Buffer.MemoryCopy(data + (row * stride), (byte*)frame.Address + (row * frame.RowBytes), frame.RowBytes, width * 4);
            }

            return bitmap;
        }
        finally
        {
            SurfaceDestroy(surface);
        }
    }

    private static void FreeError(nint error)
    {
        if (error != 0)
        {
            ErrorFree(error);
        }
    }

    [LibraryImport(LibGLib, EntryPoint = "g_filename_to_uri", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint FilenameToUri(string filename, nint hostname, nint* error);

    [LibraryImport(LibGLib, EntryPoint = "g_free")]
    private static partial void Free(nint memory);

    [LibraryImport(LibGLib, EntryPoint = "g_error_free")]
    private static partial void ErrorFree(nint error);

    [LibraryImport(LibGObject, EntryPoint = "g_object_unref")]
    private static partial void Unref(nint instance);

    [LibraryImport(LibPoppler, EntryPoint = "poppler_document_new_from_file")]
    private static partial nint NewFromFile(nint uri, nint password, nint* error);

    [LibraryImport(LibPoppler, EntryPoint = "poppler_document_get_n_pages")]
    private static partial int PagesOf(nint document);

    [LibraryImport(LibPoppler, EntryPoint = "poppler_document_get_page")]
    private static partial nint PageOf(nint document, int index);

    [LibraryImport(LibPoppler, EntryPoint = "poppler_page_get_size")]
    private static partial void PageSize(nint page, double* width, double* height);

    [LibraryImport(LibPoppler, EntryPoint = "poppler_page_render")]
    private static partial void RenderPage(nint page, nint cairo);

    [LibraryImport(LibCairo, EntryPoint = "cairo_image_surface_create")]
    private static partial nint ImageSurfaceCreate(int format, int width, int height);

    [LibraryImport(LibCairo, EntryPoint = "cairo_surface_status")]
    private static partial int SurfaceStatus(nint surface);

    [LibraryImport(LibCairo, EntryPoint = "cairo_create")]
    private static partial nint Create(nint surface);

    [LibraryImport(LibCairo, EntryPoint = "cairo_set_source_rgb")]
    private static partial void SetSourceRgb(nint cairo, double red, double green, double blue);

    [LibraryImport(LibCairo, EntryPoint = "cairo_paint")]
    private static partial void Paint(nint cairo);

    [LibraryImport(LibCairo, EntryPoint = "cairo_scale")]
    private static partial void ScaleBy(nint cairo, double x, double y);

    [LibraryImport(LibCairo, EntryPoint = "cairo_destroy")]
    private static partial void Destroy(nint cairo);

    [LibraryImport(LibCairo, EntryPoint = "cairo_surface_flush")]
    private static partial void SurfaceFlush(nint surface);

    [LibraryImport(LibCairo, EntryPoint = "cairo_image_surface_get_data")]
    private static partial byte* ImageSurfaceData(nint surface);

    [LibraryImport(LibCairo, EntryPoint = "cairo_image_surface_get_stride")]
    private static partial int ImageSurfaceStride(nint surface);

    [LibraryImport(LibCairo, EntryPoint = "cairo_surface_destroy")]
    private static partial void SurfaceDestroy(nint surface);
}
