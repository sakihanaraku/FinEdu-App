using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FinEduApp;

/// <summary>
/// Renders the delivery Markdown document to one or more A4 PNG pages using the app's
/// existing local Markdown + LaTeX renderer (FlowDocument → RenderTargetBitmap).
/// Create and render the entire document on the same STA worker.
/// </summary>
internal static class PngDocumentRenderer
{
    private const double PageWidth = 794;   // A4 width in DIPs (96 DPI)
    private const double PageHeight = 1123; // A4 height in DIPs (96 DPI)
    private const double PagePadding = 56;
    private const double FontSize = 15;
    private const double RenderDpi = 192;   // 2x for crisp text
    private const int MaxPages = 20;

    public static List<byte[]> Render(string markdown)
    {
        var pages = new List<byte[]>();
        var parsed = MarkdownRenderer.Parse(markdown);
        var document = MarkdownRenderer.BuildDocument(parsed, MarkdownTheme.Light, FontSize, compact: false);
        document.PageWidth = PageWidth;
        document.PageHeight = PageHeight;
        document.PagePadding = new Thickness(PagePadding);
        document.ColumnWidth = PageWidth - PagePadding * 2;
        document.ColumnGap = 0;
        document.Background = Brushes.White;
        var paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
        paginator.PageSize = new Size(PageWidth, PageHeight);
        paginator.ComputePageCount();
        var count = Math.Min(Math.Max(paginator.PageCount, 0), MaxPages);
        for (var i = 0; i < count; i++)
        {
            var page = paginator.GetPage(i);
            if (page?.Visual == null) continue;
            pages.Add(RenderPage(page.Visual));
        }
        return pages;
    }

    private static byte[] RenderPage(Visual visual)
    {
        var width = (int)Math.Ceiling(PageWidth * RenderDpi / 96);
        var height = (int)Math.Ceiling(PageHeight * RenderDpi / 96);
        var raw = new RenderTargetBitmap(width, height, RenderDpi, RenderDpi, PixelFormats.Pbgra32);
        raw.Render(visual);

        // Compose over an opaque white background so the PNG looks right in every viewer.
        // Drawing coordinates are in DIPs (794x1123), not pixels: the raw bitmap already carries
        // the 192 DPI density, so drawing it into the page-sized DIP rect keeps the 2x detail.
        var pageRect = new Rect(0, 0, PageWidth, PageHeight);
        var composed = new DrawingVisual();
        using (var dc = composed.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, pageRect);
            dc.DrawImage(raw, pageRect);
        }
        var final = new RenderTargetBitmap(width, height, RenderDpi, RenderDpi, PixelFormats.Pbgra32);
        final.Render(composed);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(final));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
