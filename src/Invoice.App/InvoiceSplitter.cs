using System.IO;
using System.Windows.Media.Imaging;
using Invoice.Core;

namespace Invoice.App;

internal sealed class InvoiceSplitter(Pdfium pdf) : IInvoiceSplitter
{
    public void Write(byte[] snapshot, bool isPdf, bool fullPdfPages, InvoiceLocation[] locations,
        int? rotation, Stream output, CancellationToken token)
    {
        if (fullPdfPages)
        {
            var pages = locations.GroupBy(l => l.Page).ToDictionary(group => group.Key,
                group => group.Last().Rotation ?? rotation ?? 0);
            pdf.CopyPages(snapshot, pages.Keys.Order().ToArray(), output, token, rotation ?? 0, pages);
            return;
        }
        BitmapEncoder encoder = locations.Length > 1 ? new TiffBitmapEncoder { Compression = TiffCompressOption.Zip } : new PngBitmapEncoder();
        foreach (var location in locations.OrderBy(l => l.Page))
        {
            token.ThrowIfCancellationRequested();
            var reader = new OcrImageReader(pdf, location.Rotation ?? rotation ?? 0);
            var page = reader.ReadPage(snapshot, isPdf, 3600, location.Page - 1, token);
            encoder.Frames.Add(BitmapFrame.Create(OcrImageReader.ReadRegionBitmap(page, location)));
        }
        encoder.Save(output);
        token.ThrowIfCancellationRequested();
    }
}
