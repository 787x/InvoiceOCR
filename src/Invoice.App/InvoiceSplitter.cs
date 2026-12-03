using System.IO;
using System.Windows;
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
            pdf.CopyPages(snapshot, locations.Select(l => l.Page).Distinct().Order().ToArray(), output, token);
            return;
        }
        var reader = new OcrImageReader(pdf, rotation ?? 0);
        BitmapEncoder encoder = locations.Length > 1 ? new TiffBitmapEncoder { Compression = TiffCompressOption.Zip } : new PngBitmapEncoder();
        foreach (var location in locations.OrderBy(l => l.Page))
        {
            token.ThrowIfCancellationRequested();
            var page = reader.ReadPage(snapshot, isPdf, 3600, location.Page - 1, token);
            using var png = new MemoryStream(page.Png, writable: false);
            BitmapSource image = BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            if (location.HasRegion)
            {
                var box = location.Box!;
                int left = (int)Math.Floor(box[0] * image.PixelWidth), top = (int)Math.Floor(box[1] * image.PixelHeight);
                int right = (int)Math.Ceiling(box[2] * image.PixelWidth), bottom = (int)Math.Ceiling(box[3] * image.PixelHeight);
                image = new CroppedBitmap(image, new Int32Rect(left, top, right - left, bottom - top));
            }
            encoder.Frames.Add(BitmapFrame.Create(image));
        }
        encoder.Save(output);
        token.ThrowIfCancellationRequested();
    }
}
