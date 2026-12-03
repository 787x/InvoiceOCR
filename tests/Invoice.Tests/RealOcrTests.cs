using ClosedXML.Excel;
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
        using var ocr = new LocalInvoiceOcr(settings, reader, WorkerPath);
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
        var job = store.AddJob(folder.Files, new(PdfFixture.Buyer, false, false, "", ClassificationSettings.Defaults with { Enabled = false }));
        job = batch.Run(job, null, default).Job;
        var rows = store.Rows(job.Id);
        foreach (var row in rows)
        {
            output.WriteLine($"{row.Name}, elapsed {clock.Elapsed.TotalSeconds:F1} s");
            output.WriteLine(WorkspaceView.DescribeLocal(row.Automatic!));
            output.WriteLine(string.Join(Environment.NewLine, row.Automatic!.Reasons));
            if (row.Automatic.Local?.Xiaomi?.Execution is { } active)
                output.WriteLine($"OCR-CUDA {JsonSerializer.Serialize(active)}");
        }
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, row => row.IsQualified);
        Assert.Single(rows, row => row.Validation == ValidationState.DuplicateInvoice);
        foreach (var row in rows) AssertNormal(row.Automatic!, PdfFixture.Buyer);
        Assert.NotNull(version);
        batch.CheckCurrent(job);
        var workbook = Path.Combine(folder.Root, "report.xlsx");
        new ExcelExport(store).Save(job, workbook, () => batch.CheckCurrent(job));
        using (var book = new XLWorkbook(workbook))
        {
            var sheet = book.Worksheet("合格发票");
            Assert.Single(sheet.Table("QualifiedInvoices").DataRange.RowsUsed());
            Assert.Equal(XLDataType.Text, sheet.Cell("A2").DataType);
            Assert.Equal(ExpectedNumber, sheet.Cell("A2").GetString());
            Assert.Equal(XLDataType.DateTime, sheet.Cell("B2").DataType);
            Assert.Equal(new DateTime(2026, 12, 1), sheet.Cell("B2").GetDateTime());
            Assert.Equal(XLDataType.Number, sheet.Cell("C2").DataType);
            Assert.Equal(68.90m, sheet.Cell("C2").GetValue<decimal>());
        }
        var renaming = new Renaming(store);
        var plan = renaming.Plan(job);
        var move = Assert.Single(plan);
        Assert.Equal("68.90.png", Path.GetFileName(move.Target));
        var hash = Batch.HashFile(move.Source);
        renaming.Execute(job, plan);
        Assert.Equal(hash, Batch.HashFile(move.Target));
    }

    [InstalledOcrFact]
    [Trait("Category", "RealOcrResource")]
    public void InstalledModelReturnsCandidatesWithAResourceReferenceAndInCpuMode()
    {
        var config = Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_CONFIG")!;
        var original = InstalledSettings(config);
        var pdf = new Pdfium();
        var snapshot = PdfFixture.Invoice(reversed: false, upperAmount: "陆拾捌元玖角整", printedNumber: ExpectedNumber);
        foreach (bool cpu in new[] { false, true })
        {
            var settings = original with
            {
                GpuLayers = cpu ? 0 : -2, ProjectorOnGpu = !cpu, GpuMemoryMiB = cpu ? 0 : 3072,
                RetryOom = false, Device = "", Gpu = -1
            };
            using var ocr = new LocalInvoiceOcr(settings, new OcrImageReader(pdf, settings.Rotate), WorkerPath);
            var result = ocr.TestImage(snapshot, true, mainOnly: true, verificationOnly: false, default);
            output.WriteLine(WorkspaceView.DescribeLocal(result));
            var reading = Assert.IsType<OcrReading>(result.Local?.Xiaomi);
            Assert.False(reading.Failed, string.Join(" ", reading.Issues));
            Assert.NotEmpty(reading.Raw);
            var execution = Assert.IsType<OcrExecution>(reading.Execution);
            Assert.False(execution.Reduced);
            Assert.Equal("stop", execution.FinishReason);
            if (cpu)
            {
                Assert.Equal(0, execution.GpuLayers);
                Assert.Equal("CPU", execution.ProjectorDevice);
                Assert.Null(execution.ResourceReferenceMiB);
            }
            else
            {
                Assert.True(execution.GpuLayers > 0);
                Assert.Equal("CUDA", execution.ProjectorDevice);
                Assert.Equal(3072, execution.ResourceReferenceMiB);
            }
            output.WriteLine("OCR-RESOURCE " + JsonSerializer.Serialize(execution));
        }
    }

    [InstalledOcrFact]
    [Trait("Category", "RealOcrResource")]
    public void ExplicitGenerationLimitCanRetryWithTheConfiguredBudget()
    {
        var config = Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_CONFIG")!;
        var settings = InstalledSettings(config) with { MaxTokens = 8, RetryMaxTokens = 384 };
        var pdf = new Pdfium();
        var reader = new OcrImageReader(pdf, settings.Rotate);
        using var ocr = new LocalInvoiceOcr(settings, reader, WorkerPath);
        var snapshot = PdfFixture.Invoice(reversed: false, upperAmount: "陆拾捌元玖角整", printedNumber: ExpectedNumber);
        var result = ocr.TestImage(snapshot, true, mainOnly: true, verificationOnly: false, default);
        var reading = Assert.IsType<OcrReading>(result.Local?.Xiaomi);
        var execution = Assert.IsType<OcrExecution>(reading.Execution);
        Assert.False(reading.Failed, string.Join(" ", reading.Issues));
        Assert.Equal("stop", execution.FinishReason);
        Assert.Equal(384, execution.MaxTokens);
        Assert.Contains("8 → 384", execution.RetryReason);
        Assert.True(execution.StartupMs > 0);
        Assert.True(execution.InferenceMs > 0);
        output.WriteLine(WorkspaceView.DescribeLocal(result));
    }

    [InstalledOcrFact]
    [Trait("Category", "RealOcrDirection")]
    public void OptionalContentRotationConfirmsAnUnmarkedSidewaysInvoice()
    {
        var settings = InstalledSettings(Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_CONFIG")!) with { Rotate = 0, AutoRotate = true };
        var pdf = new Pdfium();
        var rotated = new OcrImageReader(pdf, 270).Read(PdfFixture.Invoice(reversed: false,
            upperAmount: "陆拾捌元玖角整", printedNumber: ExpectedNumber), true, settings.MaxEdge, default);
        using var ocr = new LocalInvoiceOcr(settings, new OcrImageReader(pdf, 0), WorkerPath);
        var result = ocr.Recognize(rotated.Png, false, null, ocr.Version(default) ?? "", default);
        output.WriteLine(WorkspaceView.DescribeLocal(result));
        AssertNormal(result, PdfFixture.Buyer);
        Assert.Equal(90, result.Local?.ContentRotation);
    }

    [InstalledOcrFact]
    [Trait("Category", "RealOcrPages")]
    public void VerificationOnlyTestsEveryPdfPageAndTiffFrame()
    {
        var settings = InstalledSettings(Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_CONFIG")!);
        var pdf = new Pdfium();
        var reader = new OcrImageReader(pdf, 0);
        using var ocr = new LocalInvoiceOcr(settings, reader, WorkerPath);
        var pdfResult = ocr.TestImage(PdfFixture.Invoice(pages: 2), true, false, true, default);
        var tiff = new TiffBitmapEncoder();
        var first = pdf.Render(PdfFixture.Invoice(), 0, 1280);
        var pixels = BitmapSource.Create(first.Width, first.Height, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, first.Bgra, first.Width * 4);
        tiff.Frames.Add(BitmapFrame.Create(pixels));
        tiff.Frames.Add(BitmapFrame.Create(pixels));
        using var buffer = new MemoryStream();
        tiff.Save(buffer);
        var tiffResult = ocr.TestImage(buffer.ToArray(), false, false, true, default);
        foreach (var result in new[] { pdfResult, tiffResult })
        {
            var pages = Assert.IsType<OcrPageResult[]>(result.Local?.Pages);
            Assert.Equal(new[] { 1, 2 }, pages.Select(page => page.Page));
            Assert.All(pages, page =>
            {
                Assert.False(page.Result.IsTrusted);
                Assert.Null(page.Result.Local?.Xiaomi);
                var reading = Assert.IsType<OcrReading>(page.Result.Local?.Paddle);
                Assert.False(reading.Failed, string.Join(" ", reading.Issues));
                Assert.Equal("CPU / ONNX Runtime", reading.Execution?.Device);
            });
        }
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
        using var ocr = new LocalInvoiceOcr(settings, reader, WorkerPath);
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
            AssertBothRan(result);
            if (name != "Low quality JPEG")
                AssertNormal(result, PdfFixture.Buyer);
            else
            {
                AssertConfirmedValues(result, PdfFixture.Buyer);
                if (result.IsTrusted) AssertNormal(result, PdfFixture.Buyer);
                else Assert.False(Assert.Single(InvoiceRules.Validate(
                    [new(1, 1, "low.jpg", "low.jpg", "fixture", result, null, ValidationState.Pending, "", MoveState.None, ExportState.None, "")],
                    PdfFixture.Buyer)).IsQualified);
            }
        }

        string shortId = PdfFixture.Buyer[..^1];
        var shortTax = reader.Read(PdfFixture.Invoice(reversed: false, printedNumber: ExpectedNumber, buyer: shortId,
            upperAmount: "陆拾捌元玖角整"), true, settings.MaxEdge, default);
        var shortResult = ocr.Recognize(shortTax.Png, false, null, version ?? "", default);
        output.WriteLine($"Printed short tax ID: {shortResult.State}\n{WorkspaceView.DescribeLocal(shortResult)}");
        var row = new InvoiceRow(1, 1, "source.png", "source.png", "fixture", shortResult, null,
            ValidationState.Pending, "", MoveState.None, ExportState.None, "");
        var validated = Assert.Single(InvoiceRules.Validate([row], PdfFixture.Buyer));
        AssertNormal(shortResult, shortId);
        Assert.False(validated.IsQualified);
        Assert.Equal(shortId, validated.Fields.BuyerTaxId);
        Assert.Equal(ValidationState.TaxMismatch, validated.Validation);

        static byte[] Encode(BitmapEncoder encoder)
        {
            using var bytes = new MemoryStream();
            encoder.Save(bytes);
            return bytes.ToArray();
        }
    }

    [InstalledOcrFact]
    [Trait("Category", "RealClassification")]
    public void XiaomiClassifiesInvoiceImagesWithTheInstalledGrammar()
    {
        var settings = InstalledSettings(Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_CONFIG")!);
        var pdf = new Pdfium();
        var reader = new OcrImageReader(pdf, settings.Rotate);
        using var ocr = new LocalInvoiceOcr(settings, reader, WorkerPath);
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var tracked = new TrackedClassification(ocr);
        var config = ClassificationSettings.Defaults with { Mode = ClassificationMode.XiaomiOnly };
        var custom = config with { Categories = [new("会议\"*?\n物资", "专用于会议的茶歇，提供饮料和小食", ""), new("客房费用", "酒店客房及住宿")] };
        var meeting = config with
        {
            Mode = ClassificationMode.RulesFirst,
            Categories = [new("餐饮", "日常工作用餐或个人餐费", "餐饮服务、餐费"),
                new("会议费", "为会议活动安排的茶点及相关餐饮", "会议茶歇")]
        };
        var procurement = config with
        {
            Categories = [new("办公用品", "日常办公设备及耗材", ExcludedItems: "笔记本电脑、手机"),
                new("固定资产", "长期使用的耐用设备，包括便携计算机", "")]
        };
        var travel = config with
        {
            Categories = [new("餐饮", "日常用餐", "餐饮服务、工作餐"), new("住宿", "单独的客房开支", "住宿服务、住宿费"),
                new("差旅费", "因公出行发生的住宿与餐食等合并报销开支")]
        };
        var samples = new (string Name, string[]? Items, string? Expected, ClassificationSettings Config)[]
        {
            ("餐饮原生 PDF", ["*餐饮服务*工作餐"], "餐饮", config),
            ("住宿扫描 PDF", ["*住宿服务*客房费"], "住宿", config),
            ("交通 PNG", ["*运输服务*出租车客运"], "交通", config),
            ("自定义", ["*餐饮服务*会议茶歇"], "会议\"*?\n物资", custom),
            ("项目栏已确认空白", [], null, config),
            ("宽泛词出现在商品名", ["手机充电器"], null, config with
                { Mode = ClassificationMode.RulesFirst, Categories = config.Categories.Where(c => !c.Fallback).ToArray() }),
            ("餐饮与住宿混合", ["*餐饮服务*工作餐", "*住宿服务*住宿费"], null, config with { Mode = ClassificationMode.RulesFirst }),
            ("无法定位项目栏", null, null, config),
            ("会议茶歇与税收简称冲突", ["*餐饮服务*会议茶歇"], "会议费", meeting),
            ("存在排除项及适用候选", ["*计算机设备*笔记本电脑"], "固定资产", procurement),
            ("餐饮及住宿统一报销", ["*餐饮服务*出差工作餐", "*住宿服务*差旅住宿费"], "差旅费", travel),
            ("仅有酒店销售方的图片", null, null, config)
        };
        var results = new List<(string? Expected, string Actual)>();
        foreach (var sample in samples)
        {
            int index = results.Count;
            bool pngInput = index == 2 || index == samples.Length - 1;
            var original = PdfFixture.Invoice(number: 991 + index, reversed: false, upperAmount: "陆拾捌元玖角整",
                items: sample.Items, buyerName: "采购方餐饮酒店有限公司",
                sellerName: index == samples.Length - 1 ? "悦安酒店管理有限公司" : "测试销售方");
            var path = Path.Combine(folder.Files, $"batch-{index}");
            Directory.CreateDirectory(path);
            var file = pngInput ? reader.Read(original, true, settings.MaxEdge, default).Png
                : index == 1 ? ScannedPdf(pdf.Render(original, 0, settings.MaxEdge)) : original;
            File.WriteAllBytes(Path.Combine(path, pngInput ? "样本.png" : "样本.pdf"), file);
            var job = store.AddJob(path, new("", false, false, "", sample.Config));
            tracked.LastPrediction = null;
            job = new Batch(store, new NativeRecognizer(pdf), tracked).Run(job, null, default).Job;
            var row = Assert.Single(store.Rows(job.Id));
            results.Add((sample.Expected, row.Category));
            output.WriteLine($"CATEGORY {sample.Name} expected={sample.Expected ?? "待分类"} actual={row.CategoryDetail}");
            output.WriteLine($"CATEGORY-CUDA {JsonSerializer.Serialize(row.CurrentClassification)}");
            output.WriteLine($"CATEGORY-PREDICTION {JsonSerializer.Serialize(tracked.LastPrediction)}");
        }
        Assert.All(results, result => Assert.Equal(result.Expected ?? ClassificationSettings.Pending, result.Actual));
    }

    private sealed class TrackedClassification(LocalInvoiceOcr ocr) : ILocalInvoiceOcr, IInvoiceCategoryModel
    {
        public CategoryPrediction? LastPrediction { get; set; }
        public string? Version(CancellationToken token) => ocr.Version(token);
        public string? ClassificationVersion(CancellationToken token) => ocr.ClassificationVersion(token);
        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token) =>
            ocr.Recognize(snapshot, pdf, native, version, token);
        public CategoryPrediction Classify(byte[] snapshot, bool pdf, ClassificationSettings settings,
            CategoryEvidence evidence, CancellationToken token) =>
            LastPrediction = ocr.Classify(snapshot, pdf, settings, evidence, token);
    }

    private static void AssertNormal(Recognition result, string taxId)
    {
        AssertBothRan(result);
        Assert.Equal(RecognitionState.LocalConsensus, result.State);
        Assert.True(result.IsTrusted);
        var local = result.Local!;
        foreach (var fields in new[] { result.Fields, local.Xiaomi!.Fields, local.Paddle!.Fields })
        {
            Assert.Equal(ExpectedNumber, fields.InvoiceNumber);
            Assert.Equal(new DateOnly(2026, 12, 1), fields.InvoiceDate);
            Assert.Equal(68.90m, fields.TotalAmount);
            Assert.Equal(taxId, fields.BuyerTaxId);
        }
    }

    private static void AssertBothRan(Recognition result)
    {
        var xiaomi = Assert.IsType<OcrReading>(result.Local?.Xiaomi);
        var paddle = Assert.IsType<OcrReading>(result.Local?.Paddle);
        Assert.False(xiaomi.Failed);
        Assert.False(paddle.Failed);
        Assert.True(xiaomi.Execution?.GpuLayers > 0);
        Assert.True(xiaomi.Execution?.Batch > 0);
        Assert.Equal("CPU / ONNX Runtime", paddle.Execution?.Device);
        Assert.NotEmpty(xiaomi.Raw);
        Assert.NotEmpty(paddle.Blocks);
    }

    private static void AssertConfirmedValues(Recognition result, string taxId)
    {
        if (result.HasConfirmed(ConfirmedFields.Identity)) Assert.Equal(ExpectedNumber, result.Fields.InvoiceNumber);
        if (result.HasConfirmed(ConfirmedFields.Date)) Assert.Equal(new DateOnly(2026, 12, 1), result.Fields.InvoiceDate);
        if (result.HasConfirmed(ConfirmedFields.Amount)) Assert.Equal(68.90m, result.Fields.TotalAmount);
        if (result.HasConfirmed(ConfirmedFields.BuyerTaxId)) Assert.Equal(taxId, result.Fields.BuyerTaxId);
    }

    private static string InstallDirectory =>
        Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_INSTALL_DIR") ?? AppContext.BaseDirectory;

    private static string WorkerPath => Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_WORKER") ??
        Path.Combine(InstallDirectory, "Ocr", "paddle_worker.py");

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
