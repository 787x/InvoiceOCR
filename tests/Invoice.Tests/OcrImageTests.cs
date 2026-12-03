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
    public void SnapshotDecoderHonorsExifAndRejectsMultiFrameInputs()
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
        multi.Frames.Add(BitmapFrame.Create(image));
        Assert.Throws<MultipleOcrPagesException>(() => reader.Read(Encode(multi), false, 2560, default));

        var rotated = reader.Read(PdfFixture.Invoice(rotation: 90), true, 2560, default);
        Assert.Equal(90, rotated.PdfRotation);
        Assert.True(rotated.Height > rotated.Width);
        Assert.True(rotated.PdfBounds?.IsValid);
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
