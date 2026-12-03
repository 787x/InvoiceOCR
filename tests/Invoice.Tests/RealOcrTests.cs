using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Invoice.App;
using Invoice.Core;
using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libwebp;
using Xunit.Abstractions;

namespace Invoice.Tests;

public sealed class RealOcrTests(ITestOutputHelper output)
{
    private const string ExpectedNumber = "01928374652038174652";

    [InstalledOcrFact]
    [Trait("Category", "RealOcr")]
    public void SyntheticInvoicesThroughActualLocalEngines()
    {
        var config = Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_CONFIG");
        var settings = InstalledSettings(config!);
        var pdf = new Pdfium();
        var reader = new OcrImageReader(pdf, settings.Rotate);
        using var ocr = new LocalInvoiceOcr(settings, reader, Path.Combine(InstallDirectory, "Ocr", "paddle_worker.py"));
        var clock = Stopwatch.StartNew();
        var version = ocr.Version(default);
        using var folder = new TestFolder();
        var original = PdfFixture.Invoice(reversed: false, upperAmount: "陆拾捌元玖角整", printedNumber: ExpectedNumber);
        var raster = pdf.Render(original, 0, settings.MaxEdge);
        var png = reader.Read(original, true, settings.MaxEdge, default).Png;
        folder.Write("01.png", png);
        folder.Write("02.pdf", ScannedPdf(raster));
        using var store = new Store(folder.Database);
        var batch = new Batch(store, new NativeRecognizer(pdf), ocr);
        var job = store.AddJob(folder.Files, new(PdfFixture.Buyer, false, false, ""));
        job = batch.Run(job, null, default).Job;
        var rows = store.Rows(job.Id);
        foreach (var row in rows)
        {
            output.WriteLine($"{row.Name}, elapsed {clock.Elapsed.TotalSeconds:F1} s");
            output.WriteLine(WorkspaceView.DescribeLocal(row.Automatic!));
            output.WriteLine(string.Join(Environment.NewLine, row.Automatic!.Reasons));
        }
        foreach (var row in rows)
        {
            Assert.Equal(RecognitionState.LocalConsensus, row.Automatic!.State);
            Assert.Equal(ExpectedNumber, row.Fields.InvoiceNumber);
            Assert.Equal(new DateOnly(2026, 12, 1), row.Fields.InvoiceDate);
            Assert.Equal(68.90m, row.Fields.TotalAmount);
            Assert.Equal(PdfFixture.Buyer, row.Fields.BuyerTaxId);
        }
        Assert.NotNull(version);
        batch.CheckCurrent(job);
        new ExcelExport(store).Save(job, Path.Combine(folder.Root, "report.xlsx"));
        var renaming = new Renaming(store);
        var plan = renaming.Plan(job);
        var move = Assert.Single(plan);
        var hash = Batch.HashFile(move.Source);
        renaming.Execute(job, plan);
        Assert.Equal(hash, Batch.HashFile(move.Target));
    }

    [InstalledOcrFact(extended: true)]
    [Trait("Category", "RealOcrExtended")]
    public void DetectsRotatedAndCompressedImageInvoices()
    {
        var config = Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_CONFIG")!;
        var settings = InstalledSettings(config);
        var pdf = new Pdfium();
        var reader = new OcrImageReader(pdf, 0);
        CodecManager.Configure(codecs => codecs.UseLibwebp());
        using var ocr = new LocalInvoiceOcr(settings, reader, Path.Combine(InstallDirectory, "Ocr", "paddle_worker.py"));
        string? version = ocr.Version(default);
        var page = reader.Read(PdfFixture.Invoice(reversed: false, printedNumber: ExpectedNumber, upperAmount: "陆拾捌元玖角整"),
            true, settings.MaxEdge, default);
        using var stream = new MemoryStream(page.Png);
        var bitmap = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        var rotated = new TransformedBitmap(bitmap, new RotateTransform(270));
        var exif = new BitmapMetadata("jpg");
        exif.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
        var jpeg = new JpegBitmapEncoder { QualityLevel = 92 };
        jpeg.Frames.Add(BitmapFrame.Create(rotated, null, exif, null));
        var tiff = new TiffBitmapEncoder();
        tiff.Frames.Add(BitmapFrame.Create(bitmap));
        var low = new JpegBitmapEncoder { QualityLevel = 35 };
        low.Frames.Add(BitmapFrame.Create(new TransformedBitmap(bitmap, new ScaleTransform(.25, .25))));
        var webpSettings = new ProcessImageSettings();
        Assert.True(webpSettings.TrySetEncoderFormat(ImageMimeTypes.Webp));
        using var webp = new MemoryStream();
        stream.Position = 0;
        MagicImageProcessor.ProcessImage(stream, webp, webpSettings);

        var samples = new[] { ("EXIF JPEG", Encode(jpeg)), ("TIFF", Encode(tiff)), ("WebP", webp.ToArray()), ("Low quality JPEG", Encode(low)) };
        foreach (var (name, input) in samples)
        {
            var result = ocr.Recognize(input, false, null, version ?? "", default);
            output.WriteLine($"{name}: {result.State}\n{WorkspaceView.DescribeLocal(result)}\n{string.Join(" ", result.Reasons)}");
            Assert.NotNull(result.Local?.Paddle);
            Assert.NotNull(result.Local.Xiaomi);
            Assert.False(result.Local.Paddle.Failed);
            if (result.State != RecognitionState.LocalConsensus)
            {
                Assert.False(result.IsTrusted);
                continue;
            }
            Assert.Equal(ExpectedNumber, result.Fields.InvoiceNumber);
            Assert.Equal(new DateOnly(2026, 12, 1), result.Fields.InvoiceDate);
            Assert.Equal(68.90m, result.Fields.TotalAmount);
            Assert.Equal(PdfFixture.Buyer, result.Fields.BuyerTaxId);
        }

        string shortId = PdfFixture.Buyer[..^1];
        var shortTax = reader.Read(PdfFixture.Invoice(reversed: false, printedNumber: ExpectedNumber, buyer: shortId,
            upperAmount: "陆拾捌元玖角整"), true, settings.MaxEdge, default);
        var shortResult = ocr.Recognize(shortTax.Png, false, null, version ?? "", default);
        output.WriteLine($"Printed short tax ID: {shortResult.State}\n{WorkspaceView.DescribeLocal(shortResult)}");
        var row = new InvoiceRow(1, 1, "source.png", "source.png", "fixture", shortResult, null,
            ValidationState.Pending, "", MoveState.None, ExportState.None, "");
        var validated = Assert.Single(InvoiceRules.Validate([row], PdfFixture.Buyer));
        Assert.False(validated.IsQualified);
        if (shortResult.IsTrusted)
        {
            Assert.Equal(shortId, validated.Fields.BuyerTaxId);
            Assert.Equal(ValidationState.TaxMismatch, validated.Validation);
        }

        static byte[] Encode(BitmapEncoder encoder)
        {
            using var bytes = new MemoryStream();
            encoder.Save(bytes);
            return bytes.ToArray();
        }
    }

    private static string InstallDirectory =>
        Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_INSTALL_DIR") ?? AppContext.BaseDirectory;

    private static LocalOcrSettings InstalledSettings(string config) =>
        OcrInstallation.Resolve(JsonSerializer.Deserialize<LocalOcrSettings>(File.ReadAllText(config))!, InstallDirectory);

    internal static byte[] ScannedPdf(PageImage raster)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, true))
        {
            var line = new byte[raster.Width * 3];
            for (int y = 0; y < raster.Height; y++)
            {
                for (int x = 0; x < raster.Width; x++)
                {
                    int at = (y * raster.Width + x) * 4;
                    line[x * 3] = raster.Bgra[at + 2];
                    line[x * 3 + 1] = raster.Bgra[at + 1];
                    line[x * 3 + 2] = raster.Bgra[at];
                }
                zlib.Write(line);
            }
        }
        using var pdf = new MemoryStream();
        void Write(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));
        Write("%PDF-1.7\n");
        var offsets = new List<long>();
        void Object(string content)
        {
            offsets.Add(pdf.Position);
            Write($"{offsets.Count} 0 obj\n{content}\n");
        }
        Object("<< /Type /Catalog /Pages 2 0 R >>\nendobj");
        Object("<< /Type /Pages /Count 1 /Kids [3 0 R] >>\nendobj");
        Object($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {raster.Width} {raster.Height}] /Resources << /XObject << /Im 5 0 R >> >> /Contents 4 0 R >>\nendobj");
        string contents = $"q {raster.Width} 0 0 {raster.Height} 0 0 cm /Im Do Q\n";
        Object($"<< /Length {contents.Length} >>\nstream\n{contents}endstream\nendobj");
        Object($"<< /Type /XObject /Subtype /Image /Width {raster.Width} /Height {raster.Height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /Length {compressed.Length} >>\nstream");
        compressed.WriteTo(pdf);
        Write("\nendstream\nendobj\n");
        long xref = pdf.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }
}

public sealed class InstalledOcrFactAttribute : FactAttribute
{
    public InstalledOcrFactAttribute(bool extended = false)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_CONFIG")))
            Skip = "Set INVOICE_DESK_OCR_TEST_CONFIG to an installed LocalOcrSettings JSON file.";
        else if (extended && Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_EXTENDED") != "1")
            Skip = "Set INVOICE_DESK_OCR_TEST_EXTENDED=1 to run additional image-format fixtures.";
    }
}
