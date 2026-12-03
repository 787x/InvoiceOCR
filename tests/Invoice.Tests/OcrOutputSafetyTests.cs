using ClosedXML.Excel;
using Invoice.Core;

namespace Invoice.Tests;

public sealed class OcrOutputSafetyTests
{
    private static readonly Fields Expected = new(PdfFixture.Number(123), new(2026, 12, 1), 100m, PdfFixture.Buyer,
        "电子发票(普通发票)");
    private static readonly OcrPage Page = new([], 1000, 600, 1000, 600, 1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectNativeConflictProtectsDuplicateUntilManualReview(bool identityConflict)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        WritePair(folder, identityConflict);
        if (identityConflict)
            folder.Write("03-unrelated.pdf", PdfFixture.Invoice(456, total: "100.00", net: "90.00", tax: "10.00"));
        var source = new NativeRecognizer(new Pdfium());
        var ocr = new TestOcr(Expected with { InvoiceNumber = identityConflict ? PdfFixture.Number(456) : Expected.InvoiceNumber });
        var batch = new Batch(store, source, ocr);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var rows = store.Rows(job.Id);
        var disputed = rows[1];
        Assert.Equal(PdfFixture.Number(123), disputed.Automatic!.Local!.Native!.Fields.InvoiceNumber);
        Assert.Equal(identityConflict ? 100m : 200m, disputed.Automatic.Local.Native.Fields.TotalAmount);
        if (identityConflict)
        {
            Assert.Null(disputed.Fields.InvoiceNumber);
            Assert.False(disputed.HasConfirmed(ConfirmedFields.Identity));
            Assert.Equal(ValidationState.Qualified, rows[2].Validation);
        }
        else
        {
            Assert.Null(disputed.Fields.TotalAmount);
            Assert.False(disputed.HasConfirmed(ConfirmedFields.Amount));
        }
        Assert.All(rows.Take(2), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        Assert.DoesNotContain(new Renaming(store).Plan(job), item => item.Id == rows[0].Id || item.Id == disputed.Id);
        string report = Path.Combine(folder.Root, "conflict.xlsx");
        new ExcelExport(store).Save(job, report, () => batch.CheckCurrent(job));
        using (var workbook = new XLWorkbook(report))
            Assert.Equal(identityConflict ? 2 : 1, workbook.Worksheet("合格发票").RowsUsed().Count());

        batch.CompleteReview(job, disputed.Id, Expected, "已核对整个原件");
        Assert.Equal(ValidationState.Qualified, store.GetRow(rows[0].Id).Validation);
        Assert.Equal(ValidationState.DuplicateInvoice, store.GetRow(disputed.Id).Validation);
    }

    [Theory]
    [InlineData(RecognitionState.LocalDisputed, true)]
    [InlineData(RecognitionState.OcrFailed, false)]
    [InlineData(RecognitionState.OcrUnavailable, true)]
    public void OldLocalEvidenceStopsOutputAndRescanRestoresDuplicateProtection(RecognitionState legacyState, bool export)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var (original, duplicate) = WritePair(folder, identityConflict: false);
        var source = new NativeRecognizer(new Pdfium());
        var nativeOnly = new Batch(store, source);
        var job = nativeOnly.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var rows = store.Rows(job.Id);
        var old = OcrFields.Compare("local-ocr-3/legacy/" + source.Version, Page, rows[1].Automatic,
            Reading(Expected), Reading(Expected)) with { State = legacyState, Fields = new(), Confirmed = ConfirmedFields.None };
        // Reproduce the result and qualification persisted by an older application.
        store.SaveRow(rows[0] with { Validation = ValidationState.Qualified, Message = "" });
        store.SaveRow(rows[1] with { Validation = ValidationState.Pending, Automatic = old });
        var engine = new TestOcr(Expected);
        var updated = new Batch(store, source, engine);
        var book = Path.Combine(folder.Root, "must-not-exist.xlsx");
        Assert.Throws<InvalidOperationException>(() => new ExcelExport(store).Save(job, book));
        Assert.Throws<InvalidOperationException>(() => new Renaming(store).Plan(job));
        Assert.Throws<InvalidOperationException>(() =>
        {
            updated.CheckCurrent(job);
            if (export) new ExcelExport(store).Save(job, book);
            else
            {
                var renamer = new Renaming(store);
                renamer.Execute(job, renamer.Plan(job));
            }
        });
        Assert.False(File.Exists(book));
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(duplicate));
        Assert.False(store.GetJob(job.Id).Finished);
        Assert.Equal(0, engine.Calls);
        job = updated.Run(job, null, default).Job;
        Assert.All(store.Rows(job.Id), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        Assert.Empty(new Renaming(store).Plan(job));
        updated.CheckCurrent(job);
    }

    [Fact]
    public void ACurrentExecutionFailureUsesNativeEvidenceWithoutProbingTheRuntimeAtOutput()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        WritePair(folder, identityConflict: false);
        var engine = new TestOcr(Expected) { Fails = true };
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()), engine);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        Assert.All(store.Rows(job.Id), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        var output = new Batch(store, new NativeRecognizer(new Pdfium()));
        output.CheckCurrent(job);
        Assert.Empty(new Renaming(store).Plan(job));
        new ExcelExport(store).Save(job, Path.Combine(folder.Root, "current-failure.xlsx"));
        Assert.Equal(1, engine.Calls);
    }

    [Fact]
    public void ACurrentDisputeIsRecheckedWhenItsRuntimeVersionChanges()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        WritePair(folder, identityConflict: false);
        var native = new NativeRecognizer(new Pdfium());
        var engine = new TestOcr(Expected);
        var batch = new Batch(store, native, engine);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        batch.CheckCurrent(job);
        engine.Profile = "updated-runtime";
        Assert.Throws<InvalidOperationException>(() => new Batch(store, native, engine).CheckCurrent(job));
        Assert.False(store.GetJob(job.Id).Finished);
        Assert.Equal(1, engine.Calls);
    }

    [Fact]
    public void AFailedCompetingIdentityDoesNotBlockAnOtherwiseMatchingNativeCopy()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        WritePair(folder, identityConflict: true);
        var engine = new TestOcr(Expected with { InvoiceNumber = PdfFixture.Number(456) }) { Fails = true };
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()), engine);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.True(rows[0].IsQualified);
        Assert.False(rows[1].IsQualified);
    }

    [Fact]
    public void OldImageFailureWithoutAnyUsableEvidenceDoesNotRequireAnotherScanJustToExport()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("one.png", [1]);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        var old = new Recognition(RecognitionState.OcrFailed, "旧版 OCR", "local-ocr-3/example/image-1",
            Cardinality.Unknown, new(), [], ["运行失败"], ConfirmedFields.None, new(null, null, null, [], null));
        store.SaveRow(row with { Automatic = old });

        batch.CheckCurrent(job);
        new ExcelExport(store).Save(job, Path.Combine(folder.Root, "exceptions.xlsx"));
        Assert.Empty(new Renaming(store).Plan(job));
    }

    [Fact]
    public void OldImageDisputeWithConfirmedFieldsStillRequiresRescanWithoutNestedDetails()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("one.png", [1]);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        var old = new Recognition(RecognitionState.LocalDisputed, "旧版 OCR", "local-ocr-3/example/image-1",
            Cardinality.Single, Expected, [], ["旧版部分证据"], ConfirmedFields.Identity | ConfirmedFields.Amount);
        store.SaveRow(row with { Automatic = old });
        Assert.Throws<InvalidOperationException>(() => batch.CheckCurrent(job));
        Assert.False(store.GetJob(job.Id).Finished);
    }

    [Fact]
    public void OldImageDisputeProtectsDuplicateAfterReplayingStoredCandidatesWithoutInference()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01-native.pdf", PdfFixture.Invoice(total: "100.00", net: "90.00", tax: "10.00"));
        folder.Write("02-image.png", [1, 2, 3]);
        var source = new NativeRecognizer(new Pdfium());
        var batch = new Batch(store, source);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var row = store.Rows(job.Id)[1];
        var a = Reading(Expected with { TotalAmount = 200m });
        var b = Reading(a.Fields with { InvoiceDate = new(2026, 12, 2) });
        var old = OcrFields.Compare("local-ocr-2/old/image-1", Page, null, a, b) with
            { Fields = new(), Confirmed = ConfirmedFields.None };
        store.SaveRow(row with { Automatic = old });

        var export = new ExcelExport(store);
        var rename = new Renaming(store);
        string report = Path.Combine(folder.Root, "invoice.xlsx");
        Assert.Throws<InvalidOperationException>(() => export.Save(job, report));
        Assert.Throws<InvalidOperationException>(() => rename.Plan(job));
        Assert.Throws<InvalidOperationException>(() => batch.CheckCurrent(job));
        Assert.False(File.Exists(report));

        // Recovery has no OCR runtime configured. The stored pair alone supplies the protective evidence.
        job = batch.Run(job, null, default).Job;
        batch.CheckCurrent(job);
        var rows = store.Rows(job.Id);
        var disputed = rows[1];
        Assert.All(rows, item => Assert.Equal(ValidationState.Conflict, item.Validation));
        Assert.False(disputed.HasConfirmed(ConfirmedFields.Amount));
        Assert.Null(disputed.Fields.TotalAmount);
        Assert.Equal(200m, disputed.Automatic!.Local!.Paddle!.Fields.TotalAmount);
        Assert.Empty(rename.Plan(job));
        export.Save(job, report);
        using (var book = new XLWorkbook(report))
            Assert.Single(book.Worksheet("合格发票").RowsUsed());

        var failure = new TestOcr(a.Fields) { Fails = true };
        var retry = new Batch(store, source, failure);
        job = retry.Run(job, null, default, forceOcrRow: disputed.Id).Job;
        Assert.Equal(1, failure.Calls);
        Assert.All(store.Rows(job.Id), item => Assert.Equal(ValidationState.Conflict, item.Validation));
        retry.CheckCurrent(job);

        batch.CompleteReview(job, disputed.Id, Expected, "已核对原件");
        Assert.Equal(ValidationState.Qualified, store.Rows(job.Id)[0].Validation);
        Assert.Equal(ValidationState.DuplicateInvoice, store.Rows(job.Id)[1].Validation);
    }

    [Theory]
    [InlineData("both", true)]
    [InlineData("one", false)]
    [InlineData("low-confidence", false)]
    public void OcrAmountAgainstMatchingNativeCopiesOnlyBlocksWhenBothModelsSupportIt(string scenario, bool blocks)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        WritePair(folder, identityConflict: true);
        var candidate = Expected with { TotalAmount = 200m };
        var a = Reading(candidate);
        var b = scenario switch
        {
            "one" => Reading(Expected),
            "low-confidence" => Reading(candidate) with { Issues = ["TotalAmount 的文字置信度低于阈值。"] },
            _ => Reading(candidate)
        };
        var engine = new TestOcr(candidate) { OtherReading = b };
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()), engine);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(a.Fields.TotalAmount, rows[1].Automatic!.Local!.Xiaomi!.Fields.TotalAmount);
        Assert.Equal(100m, rows[1].Automatic!.Local!.Native!.Fields.TotalAmount);
        Assert.False(rows[1].HasConfirmed(ConfirmedFields.Amount));
        Assert.Null(rows[1].Fields.TotalAmount);
        Assert.Equal(blocks ? ValidationState.Conflict : ValidationState.Qualified, rows[0].Validation);
        Assert.Equal(blocks ? ValidationState.Conflict : ValidationState.Pending, rows[1].Validation);
        Assert.Equal(blocks ? 0 : 1, new Renaming(store).Plan(job).Count);
    }

    private static (string A, string B) WritePair(TestFolder folder, bool identityConflict) =>
        (folder.Write("01-native.pdf", PdfFixture.Invoice(total: "100.00", net: "90.00", tax: "10.00")),
         folder.Write("02-disputed.pdf", identityConflict
             ? PdfFixture.Invoice(total: "100.00", net: "90.00", tax: "10.00", missingDate: true)
             : PdfFixture.Invoice(total: "200.00", net: "190.00", tax: "10.00", missingDate: true)));

    private static OcrReading Reading(Fields fields) =>
        new("test", "test", fields, Cardinality.Single, "", [], [], []);

    private sealed class TestOcr(Fields fields) : ILocalInvoiceOcr
    {
        public int Calls { get; private set; }
        public bool Fails { get; init; }
        public OcrReading? OtherReading { get; init; }
        public string Profile { get; set; } = "test-runtime";
        public string Version(CancellationToken token) => Profile;
        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token)
        {
            Calls++;
            return OcrFields.Compare(version, Page, native, Reading(fields), OtherReading ?? Reading(fields) with { Failed = Fails });
        }
    }
}
