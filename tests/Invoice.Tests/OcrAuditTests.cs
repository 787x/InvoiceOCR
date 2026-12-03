using Invoice.App;
using Invoice.Core;

namespace Invoice.Tests;

public sealed class OcrAuditTests
{
    private static readonly OcrPage Page = new([], 1000, 600, 1000, 600, 1);
    private static readonly Fields Expected = new(PdfFixture.Number(123), new(2026, 12, 1), 100m, PdfFixture.Buyer,
        "电子发票(普通发票)");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EitherEngineCanRaiseMultipleRiskAndOnlyWholeDocumentReviewClearsIt(bool xiaomi)
    {
        using var folder = new TestFolder();
        folder.Write("invoice.png", [1]);
        using var store = new Store(folder.Database);
        var job = store.AddJob(folder.Files, new("", false, false, ""));
        var engine = new TestOcr(version => OcrFields.Compare(version, Page, null,
            Reading("Xiaomi", xiaomi ? Cardinality.Multiple : Cardinality.Single),
            Reading("Paddle", xiaomi ? Cardinality.Single : Cardinality.Multiple)));
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()), engine);
        job = batch.Run(job, null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        Assert.Equal(Cardinality.Multiple, row.Automatic!.Cardinality);
        Assert.True(row.Automatic.HasModelMultipleRisk);
        Assert.True(WorkspaceView.CanReview(row));
        Assert.True(row.HasUnresolvedMultipleRisk);
        Assert.False(row.IsQualified);
        Assert.False(row.HasConfirmed(ConfirmedFields.Identity));
        Assert.Empty(new Renaming(store).Plan(job));
        // Older records did not surface the Xiaomi-only warning on the enclosing result.
        var legacy = row with { Automatic = row.Automatic with { ModelMultipleRisk = false, Cardinality = Cardinality.Unknown },
            Validation = ValidationState.Qualified, Review = new(Expected, DateTimeOffset.Now, "", row.Hash) };
        Assert.True(legacy.HasUnresolvedMultipleRisk);
        Assert.False(legacy.IsQualified);
        Assert.Throws<InvalidOperationException>(() => batch.CompleteReview(job, row.Id, Expected, ""));

        batch.CompleteReview(job, row.Id, Expected, "已核对整个原件", confirmedWholeDocument: true);
        Assert.True(store.GetRow(row.Id).IsQualified);

        var physical = row with { Automatic = row.Automatic with { Local = null, ModelMultipleRisk = false } };
        store.SaveRow(physical);
        Assert.False(WorkspaceView.CanReview(physical));
        Assert.Throws<InvalidOperationException>(() => batch.CompleteReview(job, row.Id, Expected, "", confirmedWholeDocument: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnrelatedOcrFailureOrConflictDoesNotHideReliableNativeDuplicateAmounts(bool failed)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01-good.pdf", PdfFixture.Invoice(total: "100.00", net: "90.00", tax: "10.00"));
        folder.Write("02-partial.pdf", PdfFixture.Invoice(total: "200.00", net: "190.00", tax: "10.00", missingDate: true));
        var source = new NativeRecognizer(new Pdfium());
        var ocr = new TestOcr((version, native) =>
        {
            var a = Reading("Xiaomi") with { Fields = Expected with { TotalAmount = 200 }, Failed = failed };
            var b = Reading("Paddle") with { Fields = Expected with { TotalAmount = 200, InvoiceDate = new(2026, 12, 2) }, Failed = failed };
            return OcrFields.Compare(version, Page, native, a, b);
        });
        var batch = new Batch(store, source, ocr);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.All(rows, row => Assert.Equal(ValidationState.Conflict, row.Validation));
        Assert.True(rows[1].HasConfirmed(ConfirmedFields.Identity | ConfirmedFields.Amount));
        Assert.Equal(200m, rows[1].Fields.TotalAmount);
        Assert.Empty(new Renaming(store).Plan(job));
    }

    [Fact]
    public void DirectConflictWithNativeEvidenceClearsOnlyTheContestedField()
    {
        var native = new Recognition(RecognitionState.Review, "PDF", "pdf", Cardinality.Single,
            Expected with { TotalAmount = 200 }, [], [], ConfirmedFields.Identity | ConfirmedFields.Amount);
        var result = OcrFields.Compare("v", Page, native, Reading("Xiaomi"), Reading("Paddle"));
        Assert.False(result.IsTrusted);
        Assert.True(result.HasConfirmed(ConfirmedFields.Identity));
        Assert.False(result.HasConfirmed(ConfirmedFields.Amount));
        Assert.Null(result.Fields.TotalAmount);
        Assert.Equal(200m, result.Local!.Native!.Fields.TotalAmount);
    }

    [Theory]
    [InlineData("packed", "91300000123456789X", "00000000000000000123", "2026-12-01", "-68.90")]
    [InlineData("short", "91300000123456789", "00000000000000000123", "2026-12-01", "-68.90")]
    [InlineData("ambiguous", null, null, null, null)]
    public void ChecksInlineAndDetachedFieldEndsWithoutJoiningUnrelatedBoxes(string shape, string? tax, string? number,
        string? date, string? total)
    {
        OcrBlock B(string text, int x, int y, int w) =>
            new(text, .99, [new(x, y), new(x+w, y), new(x+w, y+20), new(x, y+20)]);
        var blocks = new List<OcrBlock>
        {
            B("电子发票（普通发票）", 250, 30, 200),
            B("发票号码：", 600, 65, 75),
            B("0000000000", 688, 65, 100),
            B("0000000123", 790, 65, 105),
            B("开票日期：2026年12月", 600, 90, 180),
            B("1日", 782, 90, 22),
            B("购买方", 20, 128, 70), B("销售方", 480, 128, 70),
            B("税号：91300000123456789", 70, 176, 244),
            B("税号：" + PdfFixture.Seller, 510, 176, 330),
            B("价税合计（大写）", 40, 430, 140), B("（小写）", 560, 430, 55),
            B("-", 627, 430, 10), B("68", 639, 430, 22), B(".90", 662, 430, 22),
            B("备注信息", 700, 430, 70)
        };
        if (shape == "packed") blocks.Add(B("X", 316, 176, 13));
        if (shape == "short") blocks.Add(B("销售方备注", 321, 176, 83));
        if (shape == "ambiguous")
        {
            blocks[3] = B("0000000123", 797, 65, 105);
            blocks[5] = B("1日", 790, 90, 22);
            blocks.Add(B("X", 324, 176, 13));
            blocks[14] = B(".90", 671, 430, 22);
        }
        var seen = OcrFields.Paddle([.. blocks], "", .85);
        Assert.Equal(tax, seen.Fields.BuyerTaxId);
        Assert.Equal(number, seen.Fields.InvoiceNumber);
        Assert.Equal(Normalize.Date(date), seen.Fields.InvoiceDate);
        Assert.Equal(Normalize.Amount(total), seen.Fields.TotalAmount);
        if (shape == "ambiguous") Assert.NotEmpty(seen.Issues);
    }

    [Fact]
    public void FailedHeaderAndReducedProfileAreNotReusedButRecoveredResultIs()
    {
        using var folder = new TestFolder();
        folder.Write("invoice.png", [23]);
        using var store = new Store(folder.Database);
        var job = store.AddJob(folder.Files, new("", false, false, ""));
        var engine = new TestOcr(version => OcrFields.Compare(version, Page, null, Reading("Xiaomi"),
            PaddleOcr.HeaderFailure(Reading("Paddle", Cardinality.Unknown), "模拟超时")));
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()), engine);
        batch.Run(job, null, default);
        var failed = Assert.Single(store.Rows(job.Id)).Automatic!;
        Assert.Equal(RecognitionState.OcrFailed, failed.State);
        Assert.Equal(Expected, failed.Local!.Paddle!.Fields);
        Assert.Null(store.Cache(Assert.Single(store.Rows(job.Id)).Hash!, failed.Version));

        engine.Read = (version, _) => OcrFields.Compare(version, Page, null,
            Reading("Xiaomi") with { Execution = new("CUDA", Reduced: true, Batch: 128, UBatch: 64) }, Reading("Paddle"));
        batch.Run(job, null, default);
        Assert.True(Assert.Single(store.Rows(job.Id)).IsQualified);
        Assert.Equal(128, Assert.Single(store.Rows(job.Id)).Automatic!.Local!.Xiaomi!.Execution!.Batch);

        engine.Read = (version, _) => OcrFields.Compare(version, Page, null, Reading("Xiaomi"), Reading("Paddle"));
        batch.Run(job, null, default);
        batch.Run(job, null, default);
        Assert.Equal(3, engine.Calls);
        Assert.True(Assert.Single(store.Rows(job.Id)).IsQualified);
    }

    [Fact]
    public void FingerprintsActualPythonCodeEvenWhenPackageMetadataIsUnchanged()
    {
        using var folder = new TestFolder();
        string FileIn(string path)
        {
            var full = Path.Combine(folder.Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "same");
            return full;
        }
        var python = FileIn("python/python.exe");
        var module = FileIn("python/Lib/site-packages/paddlex/model.py");
        FileIn("python/Lib/site-packages/paddlex-info/RECORD");
        var worker = FileIn("paddle_worker.py");
        var config = new LocalOcrSettings(Server: FileIn("llama/server.exe"), Model: FileIn("weights.gguf"),
            Projector: FileIn("mmproj.gguf"), Python: python,
            Detection: Path.GetDirectoryName(FileIn("det/inference.onnx"))!,
            Recognition: Path.GetDirectoryName(FileIn("rec/inference.onnx"))!);
        FileIn("det/inference.yml");
        FileIn("rec/inference.yml");
        string? first;
        using (var engine = new LocalInvoiceOcr(config, null!, worker))
            first = engine.Version(default);
        File.WriteAllText(module, "different");
        using var changed = new LocalInvoiceOcr(config, null!, worker);
        var second = changed.Version(default);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
    }

    private static OcrReading Reading(string engine, Cardinality cardinality = Cardinality.Single) =>
        new(engine, "test", Expected, cardinality, "", [], [], []);

    private sealed class TestOcr(Func<string, Recognition?, Recognition> read) : ILocalInvoiceOcr
    {
        public TestOcr(Func<string, Recognition> read) : this((version, _) => read(version)) { }
        public Func<string, Recognition?, Recognition> Read { get; set; } = read;
        public int Calls { get; private set; }
        public string Version(CancellationToken token) => "audit-test";
        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token)
        {
            Calls++;
            return Read(version, native);
        }
    }
}
