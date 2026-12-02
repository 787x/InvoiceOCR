using ClosedXML.Excel;
using Invoice.Core;

namespace Invoice.Tests;

public class WorkflowTests
{
    [Fact]
    public void MixedFolderExportsTypedCellsAndRenamesOnlyEligibleFiles()
    {
        using var temp = new TestFolder();
        var proper = PdfFixture.Invoice();
        string first = temp.Write("01-发票.pdf", proper);
        string mismatched = temp.Write("02-税号.pdf", PdfFixture.Invoice(124, PdfFixture.Buyer[..^1], seller: PdfFixture.Buyer));
        temp.Write("03-扫描件.pdf", PdfFixture.Empty());
        temp.Write("04-缺字段.pdf", PdfFixture.Invoice(125, missingDate: true));
        temp.Write("05-图片.PNG", [8]);
        temp.Write("06-损坏.pdf", [1, 2, 3]);
        temp.Write("07-相同内容.pdf", proper);
        temp.Write("08-同一发票重新生成.pdf", PdfFixture.Invoice(reversed: false));
        temp.Write("09-忽略.txt", [1]);
        temp.Write("=1+1.jpg", [7]);
        temp.Write("10-多票.pdf", PdfFixture.Invoice(pages: 2));
        string second = temp.Write("11-同金额不同发票.PDF", PdfFixture.Invoice(126));
        using var store = new Store(temp.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = Run(temp, store, batch);
        var rows = store.Rows(job.Id);
        Assert.Equal(11, rows.Count);
        Assert.Equal(2, rows.Count(r => r.Validation == ValidationState.Qualified));
        Assert.Single(rows, r => r.Validation == ValidationState.DuplicateFile);
        Assert.Single(rows, r => r.Validation == ValidationState.DuplicateInvoice);
        var mismatch = Assert.Single(rows, r => r.Validation == ValidationState.TaxMismatch);
        Assert.Equal(RecognitionState.Native, mismatch.Automatic!.State);
        Assert.Equal(PdfFixture.Buyer[..^1], mismatch.Fields.BuyerTaxId);
        Assert.Contains(PdfFixture.Buyer, mismatch.Message);
        Assert.Equal(2, rows.Count(r => r.Automatic?.State == RecognitionState.Review));
        Assert.Equal(3, rows.Count(r => r.Automatic?.State == RecognitionState.NeedsOcr));
        Assert.Single(rows, r => r.Automatic?.State == RecognitionState.Error);
        Assert.Throws<InvalidOperationException>(() => batch.CompleteReview(job,
            rows.Single(r => r.Automatic?.Cardinality == Cardinality.Multiple).Id, rows[0].Fields, ""));

        string output = Path.Combine(temp.Files, "汇总.xlsx");
        batch.CheckCurrent(job);
        var excel = new ExcelExport(store);
        excel.Save(job, output);
        byte[] workbookHash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(output));
        using (var book = new XLWorkbook(output))
        {
            var sheet = book.Worksheet("合格发票");
            Assert.Equal(3, sheet.LastColumnUsed()!.ColumnNumber());
            Assert.Equal(3, sheet.LastRowUsed()!.RowNumber());
            Assert.Equal(2, sheet.RowsUsed().Skip(1).Count());
            Assert.Equal(XLDataType.Text, sheet.Cell("A2").DataType);
            Assert.Equal(PdfFixture.Number(123), sheet.Cell("A2").GetString());
            Assert.Equal(PdfFixture.Number(126), sheet.Cell("A3").GetString());
            Assert.Equal(XLDataType.DateTime, sheet.Cell("B2").DataType);
            Assert.Equal(new DateTime(2026, 12, 1), sheet.Cell("B2").GetDateTime());
            Assert.Equal(XLDataType.Number, sheet.Cell("C2").DataType);
            Assert.Equal(68.90m, sheet.Cell("C2").GetValue<decimal>());
            Assert.Equal("0.00", sheet.Cell("C2").Style.NumberFormat.Format);
            Assert.Equal("yyyy-mm-dd", sheet.Cell("B2").Style.DateFormat.Format);
            Assert.Equal(PdfFixture.Buyer[..^1], book.Worksheet("税号异常").Cell("D2").GetString());
            var literal = book.Worksheet("待 OCR").RowsUsed().Select(r => r.Cell(1)).Single(c => c.GetString() == "=1+1.jpg");
            Assert.False(literal.HasFormula);
        }
        Assert.Throws<IOException>(() => excel.Save(job, output));
        Assert.Equal(workbookHash, System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(output)));

        var renaming = new Renaming(store);
        var plan = renaming.Plan(job);
        Assert.Collection(plan, p => Assert.Equal("68.90.pdf", Path.GetFileName(p.Target)),
            p => Assert.Equal("68.90_2.PDF", Path.GetFileName(p.Target)));
        var hashes = plan.ToDictionary(p => p.Id, p => Batch.HashFile(p.Source));
        renaming.Execute(job, plan);
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.True(File.Exists(mismatched));
        foreach (var row in store.Rows(job.Id).Where(r => hashes.ContainsKey(r.Id)))
        {
            Assert.Equal(MoveState.Renamed, row.Move);
            Assert.Equal(hashes[row.Id], Batch.HashFile(row.CurrentPath));
            Assert.Equal(ExportState.Outdated, row.Export);
        }
        var rerun = batch.Run(job, null, default).Job;
        Assert.Equal(11, store.Rows(rerun.Id).Count);
        Assert.All(renaming.Plan(rerun), p => Assert.False(p.ChangesPath));
        renaming.Undo(job);
        Assert.Equal(proper, File.ReadAllBytes(first));
        Assert.True(File.Exists(second));
        Assert.Equal(2, store.Rows(job.Id).Count(row => row.Move == MoveState.Undone));
    }

    [Fact]
    public void ConflictAndManualReviewRecomputeValidationAndPreserveSource()
    {
        using var temp = new TestFolder();
        temp.Write("首张.pdf", PdfFixture.Invoice(1));
        temp.Write("重复票数据不同.pdf", PdfFixture.Invoice(1, total: "1.00", net: "1.00", tax: "0.00"));
        temp.Write("缺税号.png", [6, 9]);
        using var store = new Store(temp.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = Run(temp, store, batch);
        var rows = store.Rows(job.Id);
        Assert.Equal(2, rows.Count(r => r.Validation == ValidationState.Conflict));
        var image = rows.Single(r => r.Name.EndsWith(".png"));
        var f = new Fields(PdfFixture.Number(500), new(2026, 10, 1), -45.50m, PdfFixture.Buyer[..^1]);
        batch.CompleteReview(job, image.Id, f, "核对原件");
        Assert.Equal(ValidationState.TaxMismatch, store.GetRow(image.Id).Validation);
        batch.CompleteReview(job, image.Id, f with { BuyerTaxId = PdfFixture.Buyer }, "更正税号");
        var updated = store.GetRow(image.Id);
        Assert.Equal(ValidationState.Qualified, updated.Validation);
        Assert.Equal(RecognitionState.NeedsOcr, updated.Automatic!.State);
        Assert.Equal("更正税号", updated.Review!.Note);
        Assert.Equal("-45.50.png", Path.GetFileName(Assert.Single(new Renaming(store).Plan(job)).Target));
    }

    [Fact]
    public void ResumeUsesContentCacheAndNewTaxNeedsNoParsing()
    {
        using var temp = new TestFolder();
        string first = temp.Write("a.pdf", PdfFixture.Invoice(1));
        temp.Write("b.pdf", PdfFixture.Invoice(2, buyer: PdfFixture.Buyer[..^1]));
        using var cancel = new CancellationTokenSource();
        var firstPass = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        long id;
        using (var store = new Store(temp.Database))
        {
            var job = store.AddJob(temp.Files, Settings());
            id = job.Id;
            var result = new Batch(store, firstPass).Run(job, new InlineProgress(p =>
            {
                if (p.Processed == 1) cancel.Cancel();
            }), cancel.Token);
            Assert.False(result.Job.Finished);
            Assert.Single(store.Rows(id));
            Assert.Equal(1, firstPass.Calls);
        }
        using (var store = new Store(temp.Database))
        {
            var counter = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
            var batch = new Batch(store, counter);
            var job = batch.Run(store.GetJob(id), null, default).Job;
            Assert.True(job.Finished);
            Assert.Equal(1, counter.Calls);
            Assert.Equal(2, store.Rows(id).Count);
            job = batch.Revalidate(job, PdfFixture.Buyer[..^1]);
            Assert.Equal(1, counter.Calls);
            Assert.Equal("b.pdf", Assert.Single(store.Rows(id), r => r.Validation == ValidationState.Qualified).Name);
            File.WriteAllBytes(first, PdfFixture.Invoice(3));
            Assert.Throws<InvalidOperationException>(() => batch.CheckCurrent(job));
            Assert.Equal(ValidationState.Stale, store.Rows(id)[0].Validation);
            job = batch.Run(job, null, default).Job;
            Assert.Equal(PdfFixture.Number(3), store.Rows(id)[0].Fields.InvoiceNumber);
            var newer = new CountingRecognizer(new NativeRecognizer(new Pdfium()), "version-2");
            var updated = new Batch(store, newer);
            Assert.Throws<InvalidOperationException>(() => updated.CheckCurrent(job));
            updated.Run(job, null, default);
            Assert.Equal(2, newer.Calls);
        }
    }

    [Fact]
    public void AllocatesNewNamesForCyclesAndProtectsUnexpectedTargetsAndChangedSources()
    {
        using var temp = new TestFolder();
        string one = temp.Write("1.00.pdf", PdfFixture.Invoice(1, total: "2.00", net: "2.00", tax: "0.00"));
        string two = temp.Write("2.00.pdf", PdfFixture.Invoice(2, total: "1.00", net: "1.00", tax: "0.00"));
        using var store = new Store(temp.Database);
        var job = Run(temp, store, new Batch(store, new NativeRecognizer(new Pdfium())));
        var rename = new Renaming(store);
        var plan = rename.Plan(job);
        Assert.Equal("2.00_2.pdf", Path.GetFileName(plan[0].Target));
        Assert.Equal("1.00_2.pdf", Path.GetFileName(plan[1].Target));
        File.WriteAllText(plan[0].Target, "目标占用");
        File.AppendAllText(two, "源文件已变化");
        string hash = Batch.HashFile(two);
        rename.Execute(job, plan);
        Assert.Equal("目标占用", File.ReadAllText(plan[0].Target));
        Assert.True(File.Exists(one));
        Assert.Equal(hash, Batch.HashFile(two));
        Assert.All(store.Rows(job.Id), row => Assert.Equal(MoveState.Failed, row.Move));
        Assert.Equal(ValidationState.Stale, store.Rows(job.Id)[1].Validation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoversBothSidesOfRenameJournalAndProtectsUndo(bool moveHappened)
    {
        using var temp = new TestFolder();
        string original = temp.Write("测试原件.pdf", PdfFixture.Invoice());
        string target = Path.Combine(temp.Files, "68.90.pdf");
        long id;
        using (var store = new Store(temp.Database))
        {
            var job = Run(temp, store, new Batch(store, new NativeRecognizer(new Pdfium())));
            var row = Assert.Single(store.Rows(job.Id));
            id = row.Id;
            using var file = LockedFile.Open(original, rename: true);
            store.PrepareMove(row, target, file.Identity, false);
            if (moveHappened) file.MoveTo(target);
        }
        using (var store = new Store(temp.Database))
        {
            var service = new Renaming(store);
            service.Recover();
            var row = store.GetRow(id);
            Assert.Empty(store.PendingMoves());
            Assert.Equal(moveHappened ? MoveState.Renamed : MoveState.Failed, row.Move);
            Assert.Equal(moveHappened ? target : original, row.CurrentPath);
            Assert.Equal(row.Hash, Batch.HashFile(row.CurrentPath));
            if (!moveHappened) return;
            File.WriteAllText(original, "第三方文件");
            var job = store.GetJob(row.JobId);
            service.Undo(job);
            Assert.Equal("第三方文件", File.ReadAllText(original));
            Assert.Equal(row.Hash, Batch.HashFile(target));
            Assert.Equal(MoveState.Failed, store.GetRow(id).Move);
            File.Delete(original);
            service.Undo(job);
            Assert.Equal(row.Hash, Batch.HashFile(original));
            Assert.Equal(MoveState.Undone, store.GetRow(id).Move);
        }
    }

    [Fact]
    public void ProcessesThousandFilesWithStableOrderAndCachedRecognition()
    {
        using var temp = new TestFolder();
        byte[] document = PdfFixture.Invoice();
        temp.Write("0000.pdf", document);
        temp.Write("0001.pdf", document);
        for (int i = 2; i < 1002; i++) temp.Write($"{i:D4}.png", [(byte)(i % 50)]);
        using var store = new Store(temp.Database);
        var counter = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        var job = Run(temp, store, new Batch(store, counter));
        var rows = store.Rows(job.Id);
        Assert.Equal(1002, rows.Count);
        Assert.Equal("1001.png", rows[^1].Name);
        Assert.Equal(1, counter.Calls);
        Assert.Single(rows, r => r.Validation == ValidationState.Qualified);
    }

    [Fact]
    public void ATransientReadFailureKeepsAuditedReviewBoundToItsOriginalContent()
    {
        using var temp = new TestFolder();
        string path = temp.Write("manual.jpg", [1, 2]);
        using var store = new Store(temp.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = Run(temp, store, batch);
        long id = Assert.Single(store.Rows(job.Id)).Id;
        batch.CompleteReview(job, id, new(PdfFixture.Number(5), new(2026, 12, 1), 9.95m, PdfFixture.Buyer), "已核原件");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            batch.Run(job, null, default);
        Assert.Equal(RecognitionState.Error, store.GetRow(id).Automatic!.State);
        batch.Run(job, null, default);
        Assert.Equal(ValidationState.Qualified, store.GetRow(id).Validation);
        Assert.Equal("已核原件", store.GetRow(id).Review!.Note);
        File.WriteAllBytes(path, [3, 4]);
        batch.Run(job, null, default);
        Assert.Null(store.GetRow(id).Review);
    }

    [Fact]
    public void RecoveryDoesNotAcceptAReplacementWithOnlyTheSameBytes()
    {
        using var temp = new TestFolder();
        var bytes = PdfFixture.Invoice();
        string original = temp.Write("原件.pdf", bytes);
        string target = Path.Combine(temp.Files, "68.90.pdf");
        string displaced = Path.Combine(temp.Root, "displaced.pdf");
        using var store = new Store(temp.Database);
        var job = Run(temp, store, new Batch(store, new NativeRecognizer(new Pdfium())));
        var row = Assert.Single(store.Rows(job.Id));
        using (var file = LockedFile.Open(original, rename: true))
            store.PrepareMove(row, target, file.Identity, undo: false);
        File.Move(original, displaced);
        File.WriteAllBytes(target, bytes);
        var service = new Renaming(store);
        service.Recover();
        Assert.Single(store.PendingMoves());
        Assert.Equal(MoveState.Pending, store.GetRow(row.Id).Move);
        Assert.Empty(service.Plan(job));
        File.Delete(target);
        File.Move(displaced, target);
        service.Recover();
        Assert.Empty(store.PendingMoves());
        Assert.Equal(MoveState.Renamed, store.GetRow(row.Id).Move);
    }

    private static JobSettings Settings() => new(PdfFixture.Buyer, false, false, "");
    private static Job Run(TestFolder temp, Store store, Batch batch) =>
        batch.Run(store.AddJob(temp.Files, Settings()), null, default).Job;

    private sealed class InlineProgress(Action<BatchProgress> report) : IProgress<BatchProgress>
    {
        public void Report(BatchProgress value) => report(value);
    }
}
