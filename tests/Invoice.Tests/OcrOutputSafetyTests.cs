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
            Assert.Equal(identityConflict ? 1 : 0, workbook.Worksheet("合格发票").Table("QualifiedInvoices").DataRange.RowsUsed().Count());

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
            Assert.Empty(book.Worksheet("合格发票").Table("QualifiedInvoices").DataRange.RowsUsed());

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

    [Theory]
    [InlineData(RecognitionState.OcrFailed)]
    [InlineData(RecognitionState.OcrUnavailable)]
    [InlineData(RecognitionState.NeedsOcr)]
    [InlineData(RecognitionState.Error)]
    [InlineData(null)]
    public void CurrentImageConflictSurvivesAnUnsuccessfulReread(RecognitionState? failure)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01-native.pdf", PdfFixture.Invoice(total: "100.00", net: "90.00", tax: "10.00"));
        var image = folder.Write("02-image.png", [1, 2, 3]);
        var native = new NativeRecognizer(new Pdfium());
        var prior = Expected with { TotalAmount = 200m };
        var initial = new TestOcr(prior) { OtherReading = Reading(prior with { InvoiceDate = new(2026, 12, 2) }) };
        var batch = new Batch(store, native, initial);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var rows = store.Rows(job.Id);
        var id = rows[1].Id;
        Assert.All(rows, row => Assert.Equal(ValidationState.Conflict, row.Validation));
        Assert.Equal(RecognitionState.LocalDisputed, rows[1].Automatic!.State);
        Assert.Equal(LocalInvoiceOcr.RulesVersion, rows[1].Automatic!.OcrRulesVersion);
        Assert.False(rows[1].Automatic!.StoredConflictOnly);

        var failing = failure is null ? null : new TestOcr(prior) { FailureState = failure };
        var retry = new Batch(store, native, failing);
        job = retry.Run(job, null, default, forceOcrRow: id).Job;
        if (failing is not null) Assert.Equal(1, failing.Calls);
        rows = store.Rows(job.Id);
        Assert.All(rows, row => Assert.Equal(ValidationState.Conflict, row.Validation));
        Assert.Null(rows[1].Fields.TotalAmount);
        Assert.False(rows[1].HasConfirmed(ConfirmedFields.Identity | ConfirmedFields.Amount));
        Assert.Equal(200m, rows[1].Automatic!.Local!.Paddle!.Fields.TotalAmount);
        Assert.Contains(failure is null ? "本轮未运行 OCR" : "本轮模拟故障", rows[1].Message, StringComparison.Ordinal);
        retry.CheckCurrent(job);
        var rename = new Renaming(store);
        Assert.Empty(rename.Plan(job));
        string path = Path.Combine(folder.Root, "blocked.xlsx");
        new ExcelExport(store).Save(job, path, () => retry.CheckCurrent(job));
        using (var book = new XLWorkbook(path)) Assert.Empty(book.Worksheet("合格发票").Table("QualifiedInvoices").DataRange.RowsUsed());

        if (failure == RecognitionState.OcrFailed)
        {
            // A normal recovery can also retry a failed attempt; it does not need another forced read.
            var working = new TestOcr(Expected) { Profile = "working-runtime" };
            var resumed = new Batch(store, native, working);
            job = resumed.Run(job, null, default).Job;
            Assert.Equal(1, working.Calls);
            Assert.Equal(ValidationState.Qualified, store.Rows(job.Id)[0].Validation);
            Assert.Equal(ValidationState.DuplicateInvoice, store.GetRow(id).Validation);
        }
        else if (failure == RecognitionState.OcrUnavailable)
        {
            retry.CompleteReview(job, id, Expected, "已核对原件");
            Assert.Equal(ValidationState.Qualified, store.Rows(job.Id)[0].Validation);
            Assert.Equal(ValidationState.DuplicateInvoice, store.GetRow(id).Validation);
        }
        else
        {
            File.WriteAllBytes(image, [4, 5, 6]);
            Assert.Throws<InvalidOperationException>(() => retry.CheckCurrent(job));
            job = retry.Run(job, null, default).Job;
            Assert.Equal(ValidationState.Qualified, store.Rows(job.Id)[0].Validation);
            Assert.False(store.GetRow(id).Automatic!.StoredConflictOnly);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PriorLocalConsensusContinuesToProtectDuplicateAmountDuringOutage(bool pdf)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01-native.pdf", PdfFixture.Invoice(total: "100.00", net: "90.00", tax: "10.00"));
        if (pdf) folder.Write("02-scan.pdf", PdfFixture.Invoice(total: "??", net: "190.00", tax: "10.00"));
        else folder.Write("02-image.png", [1, 2, 3]);
        var native = new NativeRecognizer(new Pdfium());
        var prior = Expected with { TotalAmount = 200m };
        var batch = new Batch(store, native, new TestOcr(prior));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(RecognitionState.LocalConsensus, rows[1].Automatic!.State);
        Assert.All(rows, item => Assert.Equal(ValidationState.Conflict, item.Validation));

        var failure = new TestOcr(prior) { FailureState = RecognitionState.OcrUnavailable };
        var retry = new Batch(store, native, failure);
        job = retry.Run(job, null, default, forceOcrRow: rows[1].Id).Job;
        Assert.All(store.Rows(job.Id), item => Assert.Equal(ValidationState.Conflict, item.Validation));
        Assert.False(store.GetRow(rows[1].Id).Automatic!.IsTrusted);
        retry.CheckCurrent(job);
    }

    [Fact]
    public void NativeAndOcrAmountConflictSurvivesRuntimeFailure()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        WritePair(folder, identityConflict: true);
        var native = new NativeRecognizer(new Pdfium());
        var agreeing = Expected with { TotalAmount = 200m };
        var batch = new Batch(store, native, new TestOcr(agreeing));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var id = store.Rows(job.Id)[1].Id;
        Assert.All(store.Rows(job.Id), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        var failing = new TestOcr(agreeing) { FailureState = RecognitionState.OcrFailed };
        var retry = new Batch(store, native, failing);
        job = retry.Run(job, null, default, forceOcrRow: id).Job;
        Assert.Equal(1, failing.Calls);
        Assert.All(store.Rows(job.Id), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        var disputed = store.GetRow(id);
        Assert.Equal(100m, disputed.Automatic!.Local!.Native!.Fields.TotalAmount);
        Assert.Equal(200m, disputed.Automatic.Local.Paddle!.Fields.TotalAmount);
        Assert.Null(disputed.Fields.TotalAmount);
        Assert.False(disputed.HasConfirmed(ConfirmedFields.Amount));
    }

    [Fact]
    public void ModelMultipleRiskSurvivesFailedRereadOfUnchangedImage()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("image.png", [1]);
        var native = new NativeRecognizer(new Pdfium());
        var engine = new TestOcr(Expected) { OtherReading = Reading(Expected) with { Cardinality = Cardinality.Multiple } };
        var batch = new Batch(store, native, engine);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var id = Assert.Single(store.Rows(job.Id)).Id;
        Assert.True(store.GetRow(id).HasUnresolvedMultipleRisk);
        var failure = new TestOcr(Expected) { FailureState = RecognitionState.OcrFailed };
        var retry = new Batch(store, native, failure);
        job = retry.Run(job, null, default, forceOcrRow: id).Job;
        Assert.Equal(1, failure.Calls);
        var disputed = store.GetRow(id);
        Assert.True(disputed.HasUnresolvedMultipleRisk);
        Assert.Equal(Cardinality.Multiple, disputed.Automatic!.Local!.Paddle!.Cardinality);
        Assert.Throws<InvalidOperationException>(() => retry.CompleteReview(job, id, Expected, ""));
        retry.CompleteReview(job, id, Expected, "已核对整个原件", confirmedWholeDocument: true);
        Assert.True(store.GetRow(id).IsQualified);
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("date")]
    [InlineData("buyer-tax")]
    [InlineData("buyer-name")]
    public void AllTrustedDuplicateFieldsSurviveRuntimeFailure(string field)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01-native.pdf", PdfFixture.Invoice(total: "100.00", net: "90.00", tax: "10.00"));
        var imagePath = folder.Write("02-image.png", [1, 2, 3]);
        var native = new NativeRecognizer(new Pdfium());
        var probe = new Batch(store, native);
        var job = probe.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var original = store.Rows(job.Id)[0].Fields;
        var matching = Expected with { BuyerName = original.BuyerName };
        var different = field switch
        {
            "amount" => matching with { TotalAmount = 200m },
            "date" => matching with { InvoiceDate = new(2026, 12, 2) },
            "buyer-tax" => matching with { BuyerTaxId = PdfFixture.Seller },
            _ => matching with { BuyerName = "另一购买单位" }
        };
        var batch = new Batch(store, native, new TestOcr(different));
        job = batch.Run(job, null, default).Job;
        var id = store.Rows(job.Id)[1].Id;
        Assert.Equal(RecognitionState.LocalConsensus, store.GetRow(id).Automatic!.State);
        Assert.All(store.Rows(job.Id), item => Assert.Equal(ValidationState.Conflict, item.Validation));

        var failure = new TestOcr(different) { FailureState = RecognitionState.OcrFailed };
        var retry = new Batch(store, native, failure);
        job = retry.Run(job, null, default, forceOcrRow: id).Job;
        Assert.Equal(1, failure.Calls);
        retry.CheckCurrent(job);
        Assert.All(store.Rows(job.Id), item => Assert.Equal(ValidationState.Conflict, item.Validation));
        var failed = store.GetRow(id);
        Assert.Equal(new Fields(), failed.Fields);
        Assert.False(failed.HasConfirmed(ConfirmedFields.Identity));
        Assert.Contains("本轮模拟故障", failed.Message, StringComparison.Ordinal);
        Assert.Equal(different, failed.Automatic!.Local!.Paddle!.Fields);
        Assert.Empty(new Renaming(store).Plan(job));
        string report = Path.Combine(folder.Root, "conflicts.xlsx");
        new ExcelExport(store).Save(job, report, () => retry.CheckCurrent(job));
        using (var book = new XLWorkbook(report)) Assert.Empty(book.Worksheet("合格发票").Table("QualifiedInvoices").DataRange.RowsUsed());

        if (field == "amount" || field == "buyer-name")
        {
            var working = new TestOcr(matching) { Profile = "recovered-runtime" };
            job = new Batch(store, native, working).Run(job, null, default, forceOcrRow: id).Job;
            Assert.Equal(1, working.Calls);
            Assert.Equal(ValidationState.DuplicateInvoice, store.GetRow(id).Validation);
        }
        else if (field == "date")
        {
            var unavailable = new TestOcr(different) { FailureState = RecognitionState.OcrUnavailable };
            retry = new Batch(store, native, unavailable);
            job = retry.Run(job, null, default).Job;
            Assert.Equal(1, unavailable.Calls);
            Assert.All(store.Rows(job.Id), item => Assert.Equal(ValidationState.Conflict, item.Validation));
            retry.CompleteReview(job, id, matching, "已核对原件");
            Assert.Equal(ValidationState.DuplicateInvoice, store.GetRow(id).Validation);
        }
        else
        {
            File.WriteAllBytes(imagePath, [4, 5, 6]);
            Assert.Throws<InvalidOperationException>(() => retry.CheckCurrent(job));
            job = retry.Run(job, null, default).Job;
            Assert.False(store.GetRow(id).Automatic!.StoredConflictOnly);
            Assert.Equal(ValidationState.Pending, store.GetRow(id).Validation);
        }
        Assert.Equal(ValidationState.Qualified, store.Rows(job.Id)[0].Validation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyPreviouslyConfirmedFieldsInAPartialResultProtectDuplicates(bool dateConfirmed)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01-native.pdf", PdfFixture.Invoice(total: "100.00", net: "90.00", tax: "10.00"));
        folder.Write("02-image.png", [1, 2, 3]);
        var native = new NativeRecognizer(new Pdfium());
        var weak = Expected with { InvoiceDate = new(2026, 12, 2), BuyerName = "另一购买单位" };
        var engine = new TestOcr(weak)
        {
            OtherReading = Reading(weak with { InvoiceDate = dateConfirmed ? weak.InvoiceDate : null, TotalAmount = 101m })
        };
        var batch = new Batch(store, native, engine);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var rows = store.Rows(job.Id);
        var expected = dateConfirmed ? ValidationState.Conflict : ValidationState.Qualified;
        Assert.Equal(expected, rows[0].Validation);
        Assert.Equal(dateConfirmed, rows[1].HasConfirmed(ConfirmedFields.Date));
        Assert.False(rows[1].HasConfirmed(ConfirmedFields.Amount));
        var retry = new Batch(store, native, new TestOcr(weak) { FailureState = RecognitionState.OcrFailed });
        retry.Run(job, null, default, forceOcrRow: rows[1].Id);
        Assert.Equal(expected, store.Rows(job.Id)[0].Validation);
        Assert.Equal(dateConfirmed ? ValidationState.Conflict : ValidationState.Pending, store.GetRow(rows[1].Id).Validation);
    }

    [Theory]
    [InlineData("date")]
    [InlineData("amount")]
    [InlineData("buyer-tax")]
    [InlineData("buyer-name")]
    public void CompletedInferenceDoesNotResolveAnUnconfirmedDuplicateField(string field)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01-native.pdf", PdfFixture.Invoice(total: "100.00", net: "90.00", tax: "10.00"));
        var image = folder.Write("02-image.png", [1, 2, 3]);
        var native = new NativeRecognizer(new Pdfium());
        var job = store.AddJob(folder.Files, new("", false, false, ""));
        job = new Batch(store, native).Run(job, null, default).Job;
        var matching = Expected with { BuyerName = store.Rows(job.Id)[0].Fields.BuyerName };
        var conflicted = field switch
        {
            "date" => matching with { InvoiceDate = new(2026, 12, 2) },
            "amount" => matching with { TotalAmount = 200m },
            "buyer-tax" => matching with { BuyerTaxId = PdfFixture.Seller },
            _ => matching with { BuyerName = "另一购买单位" }
        };
        var initial = new Batch(store, native, new TestOcr(conflicted));
        job = initial.Run(job, null, default).Job;
        var id = store.Rows(job.Id)[1].Id;
        Assert.Equal(RecognitionState.LocalConsensus, store.GetRow(id).Automatic!.State);
        Assert.All(store.Rows(job.Id), row => Assert.Equal(ValidationState.Conflict, row.Validation));

        var uncertain = field switch
        {
            "date" => matching with { InvoiceDate = null },
            "amount" => matching with { TotalAmount = null },
            "buyer-tax" => matching with { BuyerTaxId = null },
            _ => matching with { BuyerName = null, InvoiceDate = null }
        };
        var reread = new TestOcr(matching) { OtherReading = Reading(uncertain) with { Raw = "本轮原始结果" } };
        var batch = new Batch(store, native, reread);
        job = batch.Run(job, null, default, forceOcrRow: id).Job;
        Assert.Equal(1, reread.Calls);
        var updated = store.GetRow(id);
        Assert.Equal(RecognitionState.LocalDisputed, updated.Automatic!.State);
        Assert.Equal("本轮原始结果", updated.Automatic.Local!.Paddle!.Raw);
        Assert.All(store.Rows(job.Id), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        Assert.Empty(new Renaming(store).Plan(job));
        var report = Path.Combine(folder.Root, "unresolved.xlsx");
        new ExcelExport(store).Save(job, report, () => batch.CheckCurrent(job));
        using (var book = new XLWorkbook(report)) Assert.Empty(book.Worksheet("合格发票").Table("QualifiedInvoices").DataRange.RowsUsed());

        if (field == "date")
            batch.CompleteReview(job, id, matching, "已核对原件");
        else if (field == "amount")
            job = new Batch(store, native, new TestOcr(matching)).Run(job, null, default, forceOcrRow: id).Job;
        else
        {
            File.WriteAllBytes(image, [6, 7, 8]);
            job = new Batch(store, native).Run(job, null, default).Job;
            Assert.Null(store.GetRow(id).Automatic!.RetainedDuplicateEvidence);
        }
        Assert.Equal(ValidationState.Qualified, store.Rows(job.Id)[0].Validation);
        Assert.Single(new Renaming(store).Plan(job));
    }

    [Fact]
    public void UnknownCardinalityOnCompletedRereadDoesNotClearMultipleRisk()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("image.png", [1, 2, 3]);
        var native = new NativeRecognizer(new Pdfium());
        var initial = new Batch(store, native, new TestOcr(Expected)
            { OtherReading = Reading(Expected) with { Cardinality = Cardinality.Multiple } });
        var job = initial.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var id = Assert.Single(store.Rows(job.Id)).Id;
        Assert.True(store.GetRow(id).HasUnresolvedMultipleRisk);

        var incomplete = new TestOcr(Expected) { OtherReading = Reading(Expected) with { Cardinality = Cardinality.Unknown } };
        var batch = new Batch(store, native, incomplete);
        job = batch.Run(job, null, default, forceOcrRow: id).Job;
        Assert.Equal(1, incomplete.Calls);
        var row = store.GetRow(id);
        Assert.Equal(RecognitionState.LocalDisputed, row.Automatic!.State);
        Assert.Equal(Cardinality.Unknown, row.Automatic.Local!.Paddle!.Cardinality);
        Assert.True(row.HasUnresolvedMultipleRisk);
        Assert.Throws<InvalidOperationException>(() => batch.CompleteReview(job, id, Expected, ""));
        Assert.Empty(new Renaming(store).Plan(job));

        var weakTitle = new TestOcr(Expected) { OtherReading = Reading(Expected with { Type = null }) };
        job = new Batch(store, native, weakTitle).Run(job, null, default, forceOcrRow: id).Job;
        Assert.True(store.GetRow(id).HasUnresolvedMultipleRisk);

        var complete = new TestOcr(Expected) { Profile = "confirmed-single" };
        job = new Batch(store, native, complete).Run(job, null, default, forceOcrRow: id).Job;
        Assert.Equal(1, complete.Calls);
        Assert.False(store.GetRow(id).HasUnresolvedMultipleRisk);
        Assert.True(store.GetRow(id).IsQualified);
    }

    [Fact]
    public void APartialRereadReplacesOnlyTheConfirmedFieldsOfPriorEvidence()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01-native.pdf", PdfFixture.Invoice(total: "100.00", net: "90.00", tax: "10.00"));
        folder.Write("02-image.png", [1, 2, 3]);
        var native = new NativeRecognizer(new Pdfium());
        var initial = new TestOcr(Expected with { TotalAmount = 200m, InvoiceDate = new(2026, 12, 2) });
        var job = new Batch(store, native, initial).Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var id = store.Rows(job.Id)[1].Id;
        var amount = new TestOcr(Expected) { OtherReading = Reading(Expected with { InvoiceDate = null }) };
        job = new Batch(store, native, amount).Run(job, null, default, forceOcrRow: id).Job;
        Assert.All(store.Rows(job.Id), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        var retained = store.GetRow(id).Automatic!.RetainedDuplicateEvidence!;
        Assert.True(retained.Confirmed.HasFlag(ConfirmedFields.Date));
        Assert.False(retained.Confirmed.HasFlag(ConfirmedFields.Amount));

        var date = new TestOcr(Expected) { OtherReading = Reading(Expected with { TotalAmount = null }) };
        job = new Batch(store, native, date).Run(job, null, default, forceOcrRow: id).Job;
        Assert.Equal(ValidationState.Qualified, store.Rows(job.Id)[0].Validation);
        Assert.Equal(ValidationState.Pending, store.GetRow(id).Validation);
        Assert.Single(new Renaming(store).Plan(job));
    }

    [Fact]
    public void PartialNativeRereadKeepsCompetingAmountUntilBothEnginesRecheckIt()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        WritePair(folder, identityConflict: true);
        var native = new NativeRecognizer(new Pdfium());
        var initial = new TestOcr(Expected with { TotalAmount = 200m });
        var job = new Batch(store, native, initial).Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var id = store.Rows(job.Id)[1].Id;
        Assert.All(store.Rows(job.Id), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        var partial = new TestOcr(Expected) { OtherReading = Reading(Expected with { TotalAmount = null }) };
        job = new Batch(store, native, partial).Run(job, null, default, forceOcrRow: id).Job;
        Assert.All(store.Rows(job.Id), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        Assert.True(store.GetRow(id).Automatic!.RetainedNativeConflicts.HasFlag(ConfirmedFields.Amount));

        var failed = new TestOcr(Expected) { FailureState = RecognitionState.OcrFailed };
        job = new Batch(store, native, failed).Run(job, null, default, forceOcrRow: id).Job;
        Assert.All(store.Rows(job.Id), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        job = new Batch(store, native, new TestOcr(Expected)).Run(job, null, default, forceOcrRow: id).Job;
        Assert.Equal(ValidationState.Qualified, store.Rows(job.Id)[0].Validation);
        Assert.Equal(ValidationState.DuplicateInvoice, store.GetRow(id).Validation);
    }

    [Fact]
    public void PartialRuntimeFailureShowsTheNewReadingWithoutDiscardingConfirmedPriorEvidence()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01-native.pdf", PdfFixture.Invoice(total: "100.00", net: "90.00", tax: "10.00"));
        folder.Write("02-image.png", [1, 2, 3]);
        var native = new NativeRecognizer(new Pdfium());
        var initial = new TestOcr(Expected with { TotalAmount = 200m });
        var job = new Batch(store, native, initial).Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var id = store.Rows(job.Id)[1].Id;
        var retry = new TestOcr(Expected)
        {
            OtherReading = Reading(new()) with { Failed = true, Issues = ["本轮复核引擎故障"] }
        };
        job = new Batch(store, native, retry).Run(job, null, default, forceOcrRow: id).Job;
        var row = store.GetRow(id);
        Assert.Equal(RecognitionState.OcrFailed, row.Automatic!.State);
        Assert.Equal(100m, row.Automatic.Local!.Xiaomi!.Fields.TotalAmount);
        Assert.Equal(200m, row.Automatic.RetainedDuplicateEvidence!.Fields.TotalAmount);
        Assert.Contains("本轮复核引擎故障", row.Message, StringComparison.Ordinal);
        Assert.False(row.HasConfirmed(ConfirmedFields.Amount));
        Assert.All(store.Rows(job.Id), item => Assert.Equal(ValidationState.Conflict, item.Validation));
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
        public RecognitionState? FailureState { get; init; }
        public string Profile { get; set; } = "test-runtime";
        public string? Version(CancellationToken token) =>
            FailureState is RecognitionState.OcrUnavailable or RecognitionState.NeedsOcr ? null : Profile;
        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token)
        {
            Calls++;
            if (FailureState == RecognitionState.Error) throw new IOException("本轮模拟故障");
            if (FailureState is { } failure)
                return new(failure, "本地 OCR", version, native?.Cardinality ?? Cardinality.Unknown, native?.Fields ?? new(),
                    native?.Evidence ?? [], ["本轮模拟故障"], native?.Confirmed ?? ConfirmedFields.None,
                    new(null, null, null, [], native));
            return OcrFields.Compare(version, Page, native, Reading(fields), OtherReading ?? Reading(fields) with { Failed = Fails });
        }
    }
}
