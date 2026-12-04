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
            pdf.CopyPages(snapshot, locations.Select(l => l.Page).Distinct().Order().ToArray(), output, token, rotation ?? 0);
            return;
        }
        var reader = new OcrImageReader(pdf, rotation ?? 0);
        BitmapEncoder encoder = locations.Length > 1 ? new TiffBitmapEncoder { Compression = TiffCompressOption.Zip } : new PngBitmapEncoder();
        foreach (var location in locations.OrderBy(l => l.Page))
        {
            token.ThrowIfCancellationRequested();
            var page = reader.ReadPage(snapshot, isPdf, 3600, location.Page - 1, token);
            encoder.Frames.Add(BitmapFrame.Create(OcrImageReader.ReadRegionBitmap(page, location)));
        }
        encoder.Save(output);
        token.ThrowIfCancellationRequested();
    }
}
