using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Invoice.App;
using Invoice.Core;
using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libwebp;

namespace Invoice.Tests;

public sealed class OcrImageTests
{
    [Fact]
    public void SnapshotDecoderHonorsExifAndLetsThePageReaderSelectSeparateFrames()
    {
        var image = BitmapSource.Create(80, 36, 96, 96, System.Windows.Media.PixelFormats.Bgr32,
            null, new byte[80 * 36 * 4], 80 * 4);
        var metadata = new BitmapMetadata("jpg");
        metadata.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
        var jpg = new JpegBitmapEncoder();
        jpg.Frames.Add(BitmapFrame.Create(image, null, metadata, null));
        var reader = new OcrImageReader(new Pdfium(), 0);
        var oriented = reader.Read(Encode(jpg), false, 2560, default);
        Assert.Equal((80, 36, 36, 80, 6),
            (oriented.SourceWidth, oriented.SourceHeight, oriented.Width, oriented.Height, oriented.Orientation));

        var tif = new TiffBitmapEncoder();
        tif.Frames.Add(BitmapFrame.Create(image));
        Assert.Equal(80, reader.Read(Encode(tif), false, 2560, default).Width);
        var multi = new TiffBitmapEncoder();
        multi.Frames.Add(BitmapFrame.Create(image));
        var second = BitmapSource.Create(31, 45, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, new byte[31 * 45 * 4], 31 * 4);
        multi.Frames.Add(BitmapFrame.Create(second));
        var stack = Encode(multi);
        var secondFrame = reader.ReadPage(stack, false, 2560, 1, default);
        Assert.Equal((2, 2, 31, 45), (secondFrame.Page, secondFrame.PageCount, secondFrame.Width, secondFrame.Height));
        Assert.Throws<MultipleOcrPagesException>(() => reader.Read(stack, false, 2560, default));

        var rotated = reader.Read(PdfFixture.Invoice(rotation: 90), true, 2560, default);
        Assert.Equal(90, rotated.PdfRotation);
        Assert.True(rotated.Height > rotated.Width);
        Assert.True(rotated.PdfBounds?.IsValid);
    }

    [Fact]
    public void HighResolutionPdfRendersItsSeparateSecondPage()
    {
        var pdf = PdfFixture.Invoice(pages: 2);
        var reader = new OcrImageReader(new Pdfium(), 0);
        var second = reader.ReadPage(pdf, true, 4200, 1, default);
        Assert.Equal((2, 2, 4200), (second.Page, second.PageCount, Math.Max(second.Width, second.Height)));
        Assert.Throws<MultipleOcrPagesException>(() => reader.Read(pdf, true, 1600, default));
    }

    [Fact]
    public void SeparatePageExportRequiresExplicitOverwriteAndHonorsPageRotation()
    {
        using var folder = new TestFolder();
        var input = PdfFixture.Invoice(pages: 2);
        string source = folder.Write("source.pdf", input);
        var row = new InvoiceRow(1, 1, source, source, Convert.ToHexString(SHA256.HashData(input)), null, null,
            ValidationState.Pending, "", MoveState.None, ExportState.None, "");
        string target = Path.Combine(folder.Root, "page.png");
        PreviewWindow.SavePage(row, 1, target, default);
        var page = new OcrImageReader(new Pdfium(), 0).Read(File.ReadAllBytes(target), false, 2560, default);
        Assert.Equal(1, page.PageCount);
        Assert.Throws<IOException>(() => PreviewWindow.SavePage(row, 1, target, default));
        var rotated = row with { Locations = [new(2, Rotation: 90)] };
        PreviewWindow.SavePage(rotated, 1, target, default, overwrite: true);
        var saved = new OcrImageReader(new Pdfium(), 0).Read(File.ReadAllBytes(target), false, 2560, default);
        var preview = new PreviewReader(new Pdfium()).ForPage(rotated, 1)(2560, default).Image;
        Assert.Equal((page.Height, page.Width), (saved.Width, saved.Height));
        Assert.Equal((preview.PixelWidth, preview.PixelHeight), (saved.Width, saved.Height));
        Assert.Throws<IOException>(() => PreviewWindow.SavePage(row, 1, source, default, overwrite: true));
        Assert.Throws<IOException>(() => PreviewWindow.SavePage(row with { Hash = "changed" }, 1,
            Path.Combine(folder.Root, "different.png"), default));
        Assert.Equal(input, File.ReadAllBytes(source));
    }

    [Fact]
    public void CancelledPdfRenderDoesNotProducePixels()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            new Pdfium().Render(PdfFixture.Invoice(), 0, 6000, cancelled.Token));
    }

    [Fact]
    public void WebpDecoderReusesTheRegisteredImageCodec()
    {
        CodecManager.Configure(codecs => codecs.UseLibwebp());
        byte[] webp = Convert.FromBase64String("UklGRh4AAABXRUJQVlA4TBEAAAAvD8ACAAdQrXqUrP+BiOh/AAA=");
        var result = new OcrImageReader(new Pdfium(), 0).Read(webp, false, 2560, default);
        Assert.True(result.Width > 0);
        Assert.True(result.Height > 0);
        Assert.Equal(137, result.Png[0]);
    }

    private static byte[] Encode(BitmapEncoder encoder)
    {
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }
}
