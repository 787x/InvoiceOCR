using ClosedXML.Excel;
using Invoice.Core;

namespace Invoice.Tests;

public class WorkflowTests
{
    [Theory]
    [InlineData("01abc.pdf", true, false, false)]
    [InlineData("zabc.pdf", true, false, false)]
    [InlineData("abc.pdf", false, true, false)]
    [InlineData("abc.pdf", false, false, true)]
    [InlineData("abc.pdf", true, true, true)]
    public void JournaledMoveKeepsReviewedSourceAcrossRescansAndUndo(string name, bool reuse, bool changeCase, bool locked)
    {
        using var folder = new TestFolder();
        var path = folder.Write(name, PdfFixture.Invoice(1));
        var previous = reuse ? folder.Write("68.90.pdf", PdfFixture.Invoice(2)) : null;
        using var store = new Store(folder.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = Run(folder, store, batch);
        var row = store.Rows(job.Id).Single(r => r.CurrentPath == path);
        batch.CompleteReview(job, row.Id, row.Fields with
            { NetAmount = null, TaxAmount = null, TotalAmount = 88m, UpperTotal = null }, "核对", categoryChoice: "住宿");
        if (previous is not null) File.Move(previous, Path.Combine(folder.Root, "移出.pdf"));
        if (locked)
        {
            using var handle = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            batch.Run(job, null, default);
            batch.Run(job, null, default);
            Assert.Null(store.GetRow(row.Id).Hash);
        }
        if (changeCase) File.Move(path, Path.Combine(folder.Files, "ABC.PDF"));
        var other = Run(folder, store, batch);
        var service = new Renaming(store);
        service.Execute(other, service.Plan(other));
        Assert.False(File.Exists(path));
        for (int i = 0; i < 3; i++)
        {
            if (i == 2) service.Undo(other);
            job = batch.Run(job, null, default).Job;
            var rows = store.Rows(job.Id);
            Assert.Equal(reuse ? 2 : 1, rows.Count);
            Assert.Equal(row.Id, Assert.Single(rows, r => r.IsQualified).Id);
            Assert.All(rows.Where(r => r.Id != row.Id), r => Assert.Equal(ValidationState.Stale, r.Validation));
            var report = Path.Combine(folder.Root, $"核对{i}.xlsx");
            new ExcelExport(store, batch).Save(job, report);
            using var book = new XLWorkbook(report);
            var sheet = book.Worksheet("合格发票");
            Assert.Equal(88, sheet.Cell("C2").GetDouble());
            Assert.Equal("住宿", sheet.Cell("D2").GetString());
        }
    }

    [Fact]
    public void LegacyPathCollisionUsesUniqueContentMatchAndRetiresMissingRow()
    {
        using var folder = new TestFolder();
        var original = folder.Write("01.pdf", PdfFixture.Invoice(1));
        var destination = folder.Write("68.90.pdf", PdfFixture.Invoice(2));
        using var store = new Store(folder.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = Run(folder, store, batch);
        var reviewed = store.Rows(job.Id).Single(r => r.CurrentPath == original);
        batch.CompleteReview(job, reviewed.Id, reviewed.Fields, "已核对", categoryChoice: "住宿");
        File.Move(destination, Path.Combine(folder.Root, "移出.pdf"));
        File.Move(original, destination);
        // Older databases can already have two source records at the same path.
        foreach (var row in store.Rows(job.Id))
            store.SaveRow(row with { CurrentPath = destination, FileIdentity = null });
        job = batch.Run(job, null, default).Job;
        batch.CheckCurrent(job);
        var rows = store.Rows(job.Id);
        var current = Assert.Single(rows, r => r.IsQualified);
        Assert.Equal(reviewed.Id, current.Id);
        Assert.Equal("住宿", current.Category);
        Assert.Equal("已核对", current.Review?.Note);
        Assert.Single(rows, r => r.Validation == ValidationState.Stale);
    }

    [Fact]
    public void JournaledMoveDoesNotTransferReviewToReplacementWithIdenticalBytes()
    {
        using var folder = new TestFolder();
        var bytes = PdfFixture.Invoice(1);
        var path = folder.Write("原件.pdf", bytes);
        using var store = new Store(folder.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = Run(folder, store, batch);
        var row = Assert.Single(store.Rows(job.Id));
        batch.CompleteReview(job, row.Id, row.Fields, "原件", categoryChoice: "住宿");
        File.Move(path, Path.Combine(folder.Root, "移出.pdf"));
        File.WriteAllBytes(path, bytes);
        var other = Run(folder, store, batch);
        var service = new Renaming(store);
        service.Execute(other, service.Plan(other));
        batch.Run(job, null, default);
        var current = Assert.Single(store.Rows(job.Id), r => r.IsQualified);
        Assert.NotEqual(row.Id, current.Id);
        Assert.Null(current.Review);
        Assert.NotEqual("住宿", current.Category);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReviewAndCategoryFollowJournaledMoveOrRestoredContents(bool move)
    {
        using var folder = new TestFolder();
        var bytes = PdfFixture.Invoice(1);
        string path = folder.Write("原件.pdf", bytes);
        using var store = new Store(folder.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = Run(folder, store, batch);
        var row = Assert.Single(store.Rows(job.Id));
        batch.CompleteReview(job, row.Id, row.Fields with
            { NetAmount = null, TaxAmount = null, TotalAmount = 88m, UpperTotal = null }, "核对", categoryChoice: "住宿");
        if (move)
        {
            var other = Run(folder, store, batch);
            var rename = new Renaming(store);
            rename.Execute(other, rename.Plan(other));
            Assert.False(File.Exists(path));
        }
        else
        {
            File.WriteAllBytes(path, PdfFixture.Invoice(2));
            batch.Run(job, null, default);
            Assert.Null(store.GetRow(row.Id).Review);
            Assert.NotEqual("住宿", store.GetRow(row.Id).Category);
            File.WriteAllBytes(path, bytes);
        }
        job = batch.Run(job, null, default).Job;
        Assert.Equal(row.Id, Assert.Single(store.Rows(job.Id), r => r.IsQualified).Id);
        var report = Path.Combine(folder.Root, "恢复.xlsx");
        new ExcelExport(store, batch).Save(job, report);
        using var book = new XLWorkbook(report);
        Assert.Equal(88, book.Worksheet("合格发票").Cell("C2").GetDouble());
        Assert.Equal("住宿", book.Worksheet("合格发票").Cell("D2").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaseOnlyRenamePreservesReviewOnlyForUnchangedContent(bool replace)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var path = folder.Write("abc.pdf", PdfFixture.Invoice(1));
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        batch.CompleteReview(job, row.Id, row.Fields with
            { NetAmount = null, TaxAmount = null, TotalAmount = 88m, UpperTotal = null }, "核对", categoryChoice: "住宿");
        var renamed = Path.Combine(folder.Files, "ABC.PDF");
        File.Move(path, renamed);
        if (replace) File.WriteAllBytes(renamed, PdfFixture.Invoice(2));
        job = batch.Run(job, null, default).Job;
        var current = Assert.Single(store.Rows(job.Id));
        Assert.Equal(row.Id, current.Id);
        Assert.Equal(renamed, current.CurrentPath);
        Assert.Equal(!replace, current.Review is not null);
        var report = Path.Combine(folder.Root, "report.xlsx");
        new ExcelExport(store, batch).Save(job, report);
        using var book = new XLWorkbook(report);
        var sheet = book.Worksheet("合格发票");
        Assert.Equal(replace ? 68.9 : 88, sheet.Cell("C2").GetDouble(), 2);
        Assert.Equal(replace ? "待分类" : "住宿", sheet.Cell("D2").GetString());
    }

    [Fact]
    public void UndoReleasesReusedOriginalNameBeforeRestoringEarlierInvoice()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var first = PdfFixture.Invoice(1, total: "10.00", net: "9.00", tax: "1.00");
        var second = PdfFixture.Invoice(2);
        string original = folder.Write("68.90.pdf", first);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var renaming = new Renaming(store);
        renaming.Execute(job, renaming.Plan(job));
        Assert.False(File.Exists(original));

        string added = folder.Write("新票.pdf", second);
        job = batch.Run(job, null, default).Job;
        renaming.Execute(job, renaming.Plan(job));
        Assert.Equal(second, File.ReadAllBytes(original));
        renaming.Undo(job);

        Assert.Equal(first, File.ReadAllBytes(original));
        Assert.Equal(second, File.ReadAllBytes(added));
        Assert.All(store.Rows(job.Id), row => Assert.Equal(row.OriginalPath, row.CurrentPath));
    }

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
            Assert.Equal(4, sheet.LastColumnUsed()!.ColumnNumber());
            Assert.Equal(4, sheet.LastRowUsed()!.RowNumber());
            Assert.Equal(2, sheet.Table("QualifiedInvoices").DataRange.RowsUsed().Count());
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
        temp.Write("b.pdf", PdfFixture.Invoice(2, buyer: PdfFixture.Seller));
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
            job = batch.Revalidate(job, PdfFixture.Seller);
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
        Assert.False(store.GetJob(job.Id).Finished);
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
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = Run(temp, store, batch);
        var row = Assert.Single(store.Rows(job.Id));
        var previousTask = Run(temp, store, batch);
        using (var file = LockedFile.Open(original, rename: true))
            store.PrepareMove(row, target, file.Identity, undo: false);
        File.Move(original, displaced);
        File.WriteAllBytes(target, bytes);
        var service = new Renaming(store);
        service.Recover();
        Assert.Single(store.PendingMoves());
        Assert.Equal(MoveState.Pending, store.GetRow(row.Id).Move);
        Assert.Empty(service.Plan(job));
        Assert.Empty(service.Plan(previousTask));
        Assert.False(Assert.Single(store.Rows(previousTask.Id)).IsQualified);
        string previousExport = Path.Combine(temp.Root, "历史任务.xlsx");
        batch.CheckCurrent(previousTask);
        new ExcelExport(store).Save(previousTask, previousExport);
        using (var book = new XLWorkbook(previousExport))
        {
            Assert.True(book.Worksheet("合格发票").Cell("A2").IsEmpty());
            Assert.Equal("文件操作待恢复", book.Worksheet("识别异常").Cell("F2").GetString());
        }

        File.WriteAllBytes(original, PdfFixture.Invoice(44));
        string normal = temp.Write("正常.pdf", PdfFixture.Invoice(45));
        string normalHash = Batch.HashFile(normal);
        var rescanned = batch.Run(job, null, default);
        Assert.Contains(rescanned.Warnings, warning => warning.Contains("2 个路径"));
        Assert.DoesNotContain(store.Rows(job.Id), item => item.CurrentPath == target);
        Assert.Equal(normal, Assert.Single(service.Plan(job)).Source);
        var newTask = Run(temp, store, batch);
        Assert.Equal(normal, Assert.Single(store.Rows(newTask.Id)).CurrentPath);
        Assert.Equal(normal, Assert.Single(service.Plan(newTask)).Source);
        string output = Path.Combine(temp.Root, "待恢复.xlsx");
        new ExcelExport(store).Save(rescanned.Job, output);
        using (var book = new XLWorkbook(output))
            Assert.Equal(PdfFixture.Number(45), book.Worksheet("合格发票").Cell("A2").GetString());

        // The target remains reserved while absent, so the unrelated invoice receives a safe suffix.
        File.Delete(target);
        var normalPlan = service.Plan(newTask);
        Assert.NotEqual(target, Assert.Single(normalPlan).Target);
        service.Execute(newTask, normalPlan);
        Assert.Equal(normalHash, Batch.HashFile(normalPlan[0].Target));
        Assert.False(File.Exists(target));
        File.Move(displaced, target);
        service.Recover();
        Assert.Empty(store.PendingMoves());
        Assert.Equal(MoveState.Renamed, store.GetRow(row.Id).Move);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BatchOutcomeReflectsFailuresAfterAutoRenameStarts(bool sourceChanged)
    {
        using var temp = new TestFolder();
        string source = temp.Write("发票.pdf", PdfFixture.Invoice());
        using var store = new Store(temp.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var result = batch.Run(store.AddJob(temp.Files, Settings() with { AutoRename = true }), null, default);
        Assert.True(result.Job.Finished);
        batch.CheckCurrent(result.Job);
        var renaming = new Renaming(store);
        var plan = renaming.Plan(result.Job, includePreviouslyRenamed: false);
        if (sourceChanged) File.AppendAllText(source, "外部修改");
        else File.WriteAllText(Assert.Single(plan).Target, "目标已占用");
        renaming.Execute(result.Job, plan, includePreviouslyRenamed: false);
        var persisted = store.GetJob(result.Job.Id);
        Assert.Equal(!sourceChanged, persisted.Finished);
        Assert.Equal(MoveState.Failed, Assert.Single(store.Rows(persisted.Id)).Move);
        var view = new Invoice.App.WorkspaceView();
        view.Load(persisted, store.Rows(persisted.Id));
        view.ShowBatchOutcome(result.Warnings);
        Assert.Contains(sourceChanged ? "任务尚未完成" : "文件操作失败", view.Activity);
        Assert.DoesNotContain("处理完成", view.Activity);
    }

    [Fact]
    public void DirectoryJunctionCannotBypassPendingSourceOrTargetProtection()
    {
        using var temp = new TestFolder();
        string source = temp.Write("源.pdf", PdfFixture.Invoice());
        string target = Path.Combine(temp.Files, "68.90.pdf");
        using var store = new Store(temp.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var owner = Run(temp, store, batch);
        var row = Assert.Single(store.Rows(owner.Id));
        using (var file = LockedFile.Open(source, rename: true))
            store.PrepareMove(row, target, file.Identity, undo: false);
        File.Copy(source, target);
        temp.Write("正常.pdf", PdfFixture.Invoice(45));

        string junction = Path.Combine(temp.Root, "别名");
        using var create = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", $"/d /c mklink /J \"{junction}\" \"{temp.Files}\"")
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        Assert.True(create.WaitForExit(5000));
        Assert.Equal(0, create.ExitCode);
        try
        {
            var job = batch.Run(store.AddJob(junction, Settings()), null, default).Job;
            var normal = Assert.Single(store.Rows(job.Id));
            Assert.Equal("正常.pdf", normal.Name);
            Assert.True(normal.IsQualified);
        }
        finally { Directory.Delete(junction); }
    }

    [Fact]
    public void ExportAbortsIfAnotherTaskReservesAQualifiedFileBeforePublication()
    {
        using var temp = new TestFolder();
        string source = temp.Write("源.pdf", PdfFixture.Invoice());
        string workbook = Path.Combine(temp.Root, "汇总.xlsx");
        using var store = new Store(temp.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var owner = Run(temp, store, batch);
        var exportedJob = Run(temp, store, batch);
        var row = Assert.Single(store.Rows(owner.Id));
        Assert.Throws<IOException>(() => new ExcelExport(store).Save(exportedJob, workbook, () =>
        {
            using var otherStore = new Store(temp.Database);
            using var file = LockedFile.Open(source, rename: true);
            otherStore.PrepareMove(row, Path.Combine(temp.Files, "68.90.pdf"), file.Identity, undo: false);
        }));
        Assert.False(File.Exists(workbook));
        Assert.Single(store.PendingMoves());
        Assert.False(Assert.Single(store.Rows(exportedJob.Id)).IsQualified);
    }

    [Fact]
    public void RecoveryDoesNotRestoreQualificationForAnOldTargetTaxId()
    {
        using var temp = new TestFolder();
        string path = temp.Write("原票.pdf", PdfFixture.Invoice(10));
        string unrelated = temp.Write("其他票.pdf", PdfFixture.Invoice(11, buyer: PdfFixture.Seller));
        using var store = new Store(temp.Database);
        var recognizer = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        var batch = new Batch(store, recognizer);
        var historical = Run(temp, store, batch);
        var owner = Run(temp, store, batch);
        ReserveSource(store, owner, path);
        historical = batch.Revalidate(historical, PdfFixture.Seller);
        var rename = new Renaming(store);
        Assert.Equal(unrelated, Assert.Single(rename.Plan(historical)).Source);
        AssertExportedNumbers(store, historical, Path.Combine(temp.Root, "保护期间.xlsx"), PdfFixture.Number(11));
        rename.Recover();
        Assert.Empty(store.PendingMoves());
        Assert.False(store.GetJob(historical.Id).Finished);
        Assert.Empty(rename.Plan(historical));
        Assert.Throws<InvalidOperationException>(() =>
            new ExcelExport(store).Save(historical, Path.Combine(temp.Root, "待核对.xlsx")));
        historical = batch.Run(historical, null, default).Job;
        Assert.Equal(2, recognizer.Calls);
        Assert.Equal(ValidationState.TaxMismatch, store.Rows(historical.Id).Single(r => r.CurrentPath == path).Validation);
        Assert.Equal(unrelated, Assert.Single(rename.Plan(historical)).Source);
        AssertExportedNumbers(store, historical, Path.Combine(temp.Root, "重扫后.xlsx"), PdfFixture.Number(11));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void RecoveryDoesNotReinstateASecondQualifiedCopy()
    {
        using var temp = new TestFolder();
        byte[] bytes = PdfFixture.Invoice(20);
        string first = temp.Write("a.pdf", bytes);
        string second = temp.Write("b.pdf", bytes);
        temp.Write("c.pdf", PdfFixture.Invoice(21, buyer: PdfFixture.Seller));
        using var store = new Store(temp.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var historical = Run(temp, store, batch);
        var owner = Run(temp, store, batch);
        Assert.Equal(first, Assert.Single(store.Rows(historical.Id), r => r.IsQualified).CurrentPath);
        ReserveSource(store, owner, first);
        historical = batch.Revalidate(historical, PdfFixture.Seller);
        historical = batch.Revalidate(historical, PdfFixture.Buyer);
        var rename = new Renaming(store);
        Assert.Equal(second, Assert.Single(rename.Plan(historical)).Source);
        AssertExportedNumbers(store, historical, Path.Combine(temp.Root, "保护期间.xlsx"), PdfFixture.Number(20));
        rename.Recover();
        Assert.Empty(rename.Plan(historical));
        Assert.Throws<InvalidOperationException>(() => new ExcelExport(store).Save(historical, Path.Combine(temp.Root, "待核对.xlsx")));
        historical = batch.Run(historical, null, default).Job;
        Assert.Equal(first, Assert.Single(rename.Plan(historical)).Source);
        Assert.Equal(ValidationState.DuplicateFile, store.Rows(historical.Id).Single(r => r.CurrentPath == second).Validation);
        AssertExportedNumbers(store, historical, Path.Combine(temp.Root, "重扫后.xlsx"), PdfFixture.Number(20));
    }

    [Fact]
    public void RecoveryReopensJobsThatSkippedAProtectedPathWithoutCreatingInvoiceRows()
    {
        using var temp = new TestFolder();
        string first = temp.Write("a.pdf", PdfFixture.Invoice(30));
        temp.Write("b.pdf", PdfFixture.Invoice(31));
        using var store = new Store(temp.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var owner = Run(temp, store, batch);
        ReserveSource(store, owner, first);
        var job = Run(temp, store, batch);
        Assert.DoesNotContain(store.Rows(job.Id), row => row.CurrentPath == first);
        Assert.Equal(first, Assert.Single(job.RecoveryDeferredPaths!));
        var entry = Assert.Single(store.Exports(job.Id), item => item.State == "扫描跳过待恢复路径");
        Assert.Equal(first, entry.Path);
        Assert.Contains("重新扫描", entry.Message);
        string duringRecovery = Path.Combine(temp.Root, "保护期间.xlsx");
        AssertExportedNumbers(store, job, duringRecovery, PdfFixture.Number(31));
        using (var workbook = new XLWorkbook(duringRecovery))
            Assert.Contains(workbook.Worksheet("处理日志").RowsUsed(), row => row.Cell(3).GetString() == first &&
                row.Cell(8).GetString().Contains("重新扫描"));
        var legacy = store.AddJob(temp.Files, Settings()) with { Finished = true };
        store.SaveJob(legacy);
        store.SaveExport(new(legacy.Id, "", DateTimeOffset.Now, "扫描警告", "已跳过涉及待恢复文件操作的 1 个路径。"));
        var rename = new Renaming(store);
        rename.Recover();
        Assert.False(store.GetJob(job.Id).Finished);
        Assert.False(store.GetJob(legacy.Id).Finished);
        Assert.Contains(store.Exports(job.Id), item => item.State == "恢复后待重扫" && item.Path == first);
        Assert.Empty(rename.Plan(job));
        Assert.Throws<InvalidOperationException>(() => new ExcelExport(store).Save(job, Path.Combine(temp.Root, "待核对.xlsx")));
        job = batch.Run(job, null, default).Job;
        Assert.Empty(job.RecoveryDeferredPaths!);
        Assert.Equal(2, rename.Plan(job).Count);
        AssertExportedNumbers(store, job, Path.Combine(temp.Root, "重扫后.xlsx"), PdfFixture.Number(31), PdfFixture.Number(30));
    }

    private static void ReserveSource(Store store, Job owner, string path)
    {
        var row = Assert.Single(store.Rows(owner.Id), item => item.CurrentPath == path);
        using var file = LockedFile.Open(path, rename: true);
        store.PrepareMove(row, Path.Combine(Path.GetDirectoryName(path)!, "待恢复目标.pdf"), file.Identity, undo: false);
    }

    private static void AssertExportedNumbers(Store store, Job job, string output, params string[] numbers)
    {
        new ExcelExport(store).Save(job, output);
        using var workbook = new XLWorkbook(output);
        Assert.Equal(numbers, workbook.Worksheet("合格发票").Table("QualifiedInvoices").DataRange.RowsUsed().Select(row => row.Cell(1).GetString()));
    }

    [Fact]
    public void ConfirmedPartialIdentityCanBlockConflictsButDetachedNumbersCannot()
    {
        using var temp = new TestFolder();
        temp.Write("01-正常.pdf", PdfFixture.Invoice(5));
        temp.Write("02-缺日期且金额冲突.pdf", PdfFixture.Invoice(5, missingDate: true, total: "71.00", net: "71.00", tax: "0"));
        temp.Write("03-正常.pdf", PdfFixture.Invoice(6));
        temp.Write("04-分离号码.pdf", PdfFixture.Invoice(6, numberSpaces: 5, total: "79.00", net: "79.00", tax: "0"));
        temp.Write("05-缺税号.pdf", PdfFixture.Invoice(6, buyer: ""));
        using var store = new Store(temp.Database);
        var job = Run(temp, store, new Batch(store, new NativeRecognizer(new Pdfium())));
        var rows = store.Rows(job.Id);
        Assert.Equal(RecognitionState.Review, rows[1].Automatic!.State);
        Assert.True(rows[1].HasConfirmed(ConfirmedFields.Identity));
        Assert.False(rows[1].HasConfirmed(ConfirmedFields.Date));
        Assert.All(rows.Take(2), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        Assert.Equal(rows[2].Id, Assert.Single(rows, row => row.IsQualified).Id);
        Assert.False(rows[3].HasConfirmed(ConfirmedFields.Identity));
        Assert.Equal(ValidationState.Pending, rows[3].Validation);
        Assert.Equal(ValidationState.TaxMismatch, rows[4].Validation);
        Assert.True(rows[4].Fields.BuyerTaxIdAbsent);
        Assert.True(rows[4].HasConfirmed(ConfirmedFields.Identity));

        string output = Path.Combine(temp.Root, "冲突.xlsx");
        new ExcelExport(store).Save(job, output);
        using var book = new XLWorkbook(output);
        var duplicates = book.Worksheet("重复发票");
        Assert.Equal(XLDataType.DateTime, duplicates.Cell("H2").DataType);
        Assert.Equal(new DateTime(2026, 12, 1), duplicates.Cell("H2").GetDateTime());
        Assert.True(duplicates.Cell("H3").IsEmpty());
        Assert.Equal(XLDataType.Number, duplicates.Cell("I3").DataType);
        Assert.Equal(71m, duplicates.Cell("I3").GetValue<decimal>());
        Assert.Equal("0.00", duplicates.Cell("I3").Style.NumberFormat.Format);
        Assert.Equal(4, book.Worksheet("合格发票").LastColumnUsed()!.ColumnNumber());
    }

    [Fact]
    public void BusinessChangesUpdateNameAdviceWithoutRewritingSuccessfulMoveHistory()
    {
        using var temp = new TestFolder();
        string original = temp.Write("未改名.pdf", PdfFixture.Invoice());
        using var store = new Store(temp.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var renaming = new Renaming(store);
        var job = Run(temp, store, batch);
        var plan = renaming.Plan(job);
        var id = Assert.Single(plan).Id;
        renaming.Execute(job, plan);
        var renamed = store.GetRow(id);
        var firstMove = Assert.Single(store.Moves(id));
        new ExcelExport(store).Save(job, Path.Combine(temp.Root, "原汇总.xlsx"));

        var revised = renamed.Fields with { TotalAmount = 73m, NetAmount = 69.10m };
        batch.CompleteReview(job, id, revised, "更正小写金额");
        var review = store.GetRow(id);
        Assert.Equal(MoveState.Renamed, review.Move);
        Assert.Equal("需重新改名", review.MoveLabel);
        Assert.Equal(ExportState.Outdated, review.Export);
        Assert.Equal(firstMove, Assert.Single(store.Moves(id)));
        Assert.Equal("73.00.pdf", Path.GetFileName(Assert.Single(renaming.Plan(job)).Target));
        Assert.Empty(renaming.Plan(job, includePreviouslyRenamed: false));
        Assert.True(File.Exists(renamed.CurrentPath));

        batch.CompleteReview(job, id, revised with { BuyerTaxId = PdfFixture.Seller }, "更正实际购买方税号");
        Assert.Equal(ValidationState.TaxMismatch, store.GetRow(id).Validation);
        Assert.Equal("请撤销改名或人工核对", store.GetRow(id).NameAdvice);
        Assert.Empty(renaming.Plan(job));
        Assert.Equal(firstMove, Assert.Single(store.Moves(id)));

        job = batch.Revalidate(job, PdfFixture.Seller);
        renaming.Execute(job, renaming.Plan(job));
        var renamedAgain = store.GetRow(id);
        Assert.Equal("", renamedAgain.NameAdvice);
        Assert.Equal(73m, renamedAgain.Fields.TotalAmount);
        Assert.Equal(renamed.Hash, Batch.HashFile(renamedAgain.CurrentPath));
        Assert.Equal(firstMove, store.Moves(id).Last());
        job = batch.Revalidate(job, PdfFixture.Buyer);
        Assert.Equal("请撤销改名或人工核对", store.GetRow(id).NameAdvice);
        renaming.Undo(job);
        renaming.Undo(job);
        Assert.Equal(original, store.GetRow(id).CurrentPath);
        Assert.Equal(renamed.Hash, Batch.HashFile(original));
    }

    [Fact]
    public void PausedRescanDoesNotCountUncheckedOrDeletedHistory()
    {
        using var temp = new TestFolder();
        temp.Write("a.pdf", PdfFixture.Invoice(1));
        string mutable = temp.Write("b.pdf", PdfFixture.Invoice(2));
        string deleted = temp.Write("c.pdf", PdfFixture.Invoice(3));
        using var store = new Store(temp.Database);
        var counter = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        var batch = new Batch(store, counter);
        var job = Run(temp, store, batch);
        Assert.Equal(3, store.Rows(job.Id).Count(row => row.IsQualified));
        Assert.Equal(3, counter.Calls);
        new ExcelExport(store).Save(job, Path.Combine(temp.Root, "历史汇总.xlsx"));

        File.WriteAllBytes(mutable, PdfFixture.Invoice(1, total: "70.00", net: "70.00", tax: "0"));
        File.Delete(deleted);
        using var cancel = new CancellationTokenSource();
        job = batch.Run(job, new InlineProgress(p =>
        {
            if (p.Processed == 1) cancel.Cancel();
        }), cancel.Token).Job;
        var paused = store.Rows(job.Id);
        Assert.False(job.Finished);
        Assert.Equal("a.pdf", Assert.Single(paused, row => row.IsQualified).Name);
        Assert.Equal(2, paused.Count(row => row.Validation == ValidationState.AwaitingScan));
        Assert.All(paused, row => Assert.Equal(ExportState.Outdated, row.Export));
        Assert.Empty(new Renaming(store).Plan(job));
        Assert.Throws<InvalidOperationException>(() => new ExcelExport(store).Save(job, Path.Combine(temp.Root, "暂停.xlsx")));
        Assert.Throws<InvalidOperationException>(() => batch.CompleteReview(job, paused[1].Id, paused[1].Fields, "未核对"));
        Assert.Equal(3, counter.Calls);
        var view = new Invoice.App.WorkspaceView();
        view.Load(job, paused);
        Assert.Contains("¥68.90", view.BriefSummary);
        Assert.Contains("待核对历史记录 2 份", view.BriefSummary);

        job = batch.Run(job, null, default).Job;
        var resumed = store.Rows(job.Id);
        Assert.True(job.Finished);
        Assert.Equal(ValidationState.Stale, resumed[2].Validation);
        Assert.All(resumed.Take(2), row => Assert.Equal(ValidationState.Conflict, row.Validation));
        Assert.Equal(4, counter.Calls);
    }

    [Fact]
    public void CreatingAndUpdatingAJobRejectsInvalidTargetsButStillReadsShortActualTaxIds()
    {
        using var temp = new TestFolder();
        string shortTax = PdfFixture.Buyer[..^1];
        temp.Write("税号长度异常.pdf", PdfFixture.Invoice(buyer: shortTax));
        using var store = new Store(temp.Database);
        Assert.Throws<ArgumentException>(() => store.AddJob(temp.Files, Settings() with { BuyerTaxId = shortTax }));
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = Run(temp, store, batch);
        Assert.Throws<ArgumentException>(() => batch.Revalidate(job, shortTax));
        var row = Assert.Single(store.Rows(job.Id));
        Assert.Equal(shortTax, row.Fields.BuyerTaxId);
        Assert.Equal(RecognitionState.Native, row.Automatic!.State);
        Assert.Equal(ValidationState.TaxMismatch, row.Validation);
    }

    [Fact]
    public void BlankTargetAllowsOtherwiseQualifiedInvoicesAndCanBeAppliedOrCleared()
    {
        using var temp = new TestFolder();
        temp.Write("01.pdf", PdfFixture.Invoice());
        temp.Write("02.pdf", PdfFixture.Invoice(124, missingDate: true));
        using var store = new Store(temp.Database);
        var counter = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        var batch = new Batch(store, counter);
        var job = batch.Run(store.AddJob(temp.Files, Settings() with { BuyerTaxId = "  " }), null, default).Job;
        Assert.Empty(job.Settings.BuyerTaxId);
        var rows = store.Rows(job.Id);
        Assert.Equal(ValidationState.Qualified, rows[0].Validation);
        Assert.Equal(ValidationState.Pending, rows[1].Validation);
        batch.CheckCurrent(job);
        new ExcelExport(store).Save(job, Path.Combine(temp.Root, "no-target.xlsx"), () => batch.CheckCurrent(job));
        Assert.Single(new Renaming(store).Plan(job));

        job = batch.Revalidate(job, PdfFixture.Seller);
        Assert.Equal(ValidationState.TaxMismatch, store.GetRow(rows[0].Id).Validation);
        Assert.Equal(ExportState.Outdated, store.GetRow(rows[0].Id).Export);
        Assert.Empty(new Renaming(store).Plan(job));

        job = batch.Revalidate(job, "");
        batch.CheckCurrent(job);
        Assert.Empty(job.Settings.BuyerTaxId);
        Assert.Equal(ValidationState.Qualified, store.GetRow(rows[0].Id).Validation);
        Assert.Equal(ValidationState.Pending, store.GetRow(rows[1].Id).Validation);
        Assert.Equal(2, counter.Calls);
    }

    [Fact]
    public void MultipleTargetsMatchAnyTaxIdAndNormalizeBeforePersisting()
    {
        using var temp = new TestFolder();
        const string otherTax = "91300000555555555C";
        temp.Write("01.pdf", PdfFixture.Invoice(123, buyer: PdfFixture.Buyer));
        temp.Write("02.pdf", PdfFixture.Invoice(124, buyer: PdfFixture.Seller, seller: otherTax));
        temp.Write("03.pdf", PdfFixture.Invoice(125, buyer: otherTax));
        using var store = new Store(temp.Database);
        var counter = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        var batch = new Batch(store, counter);
        var input = $" {PdfFixture.Seller.ToLowerInvariant()}，{PdfFixture.Buyer}\r\n{PdfFixture.Seller} ";
        var job = batch.Run(store.AddJob(temp.Files, Settings() with { BuyerTaxId = input }), null, default).Job;
        string canonical = $"{PdfFixture.Buyer}, {PdfFixture.Seller}";
        Assert.Equal(canonical, job.Settings.BuyerTaxId);
        Assert.Equal(canonical, store.GetJob(job.Id).Settings.BuyerTaxId);
        Assert.Equal(new[] { ValidationState.Qualified, ValidationState.Qualified, ValidationState.TaxMismatch },
            store.Rows(job.Id).Select(row => row.Validation));
        batch.CheckCurrent(job);
        var workbook = Path.Combine(temp.Root, "targets.xlsx");
        new ExcelExport(store).Save(job, workbook, () => batch.CheckCurrent(job));
        using (var book = new XLWorkbook(workbook))
            Assert.Equal(2, book.Worksheet("合格发票").Table("QualifiedInvoices").DataRange.RowsUsed().Count());
        Assert.Equal(2, new Renaming(store).Plan(job).Count);

        job = batch.Revalidate(job, $"{PdfFixture.Seller}；{PdfFixture.Buyer}");
        Assert.Equal(canonical, job.Settings.BuyerTaxId);
        Assert.All(store.Rows(job.Id).Where(row => row.IsQualified), row => Assert.Equal(ExportState.Exported, row.Export));
        Assert.Throws<ArgumentException>(() => batch.Revalidate(job, $"{PdfFixture.Buyer}, invalid"));
        Assert.Equal(canonical, store.GetJob(job.Id).Settings.BuyerTaxId);
        Assert.Equal(3, counter.Calls);
    }

    [Fact]
    public void MissingFileDuringReviewInvalidatesTheJobAndItsExport()
    {
        using var temp = new TestFolder();
        string path = temp.Write("待检查.pdf", PdfFixture.Invoice());
        using var store = new Store(temp.Database);
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = Run(temp, store, batch);
        var row = Assert.Single(store.Rows(job.Id));
        new ExcelExport(store).Save(job, Path.Combine(temp.Root, "历史汇总.xlsx"));
        File.Delete(path);
        Assert.Throws<InvalidOperationException>(() => batch.CompleteReview(job, row.Id, row.Fields, "确认"));
        Assert.False(store.GetJob(job.Id).Finished);
        Assert.Equal(ValidationState.Stale, store.GetRow(row.Id).Validation);
        Assert.Equal(ExportState.Outdated, store.GetRow(row.Id).Export);
    }

    private static JobSettings Settings() => new(PdfFixture.Buyer, false, false, "");
    private static Job Run(TestFolder temp, Store store, Batch batch) =>
        batch.Run(store.AddJob(temp.Files, Settings()), null, default).Job;

    private sealed class InlineProgress(Action<BatchProgress> report) : IProgress<BatchProgress>
    {
        public void Report(BatchProgress value) => report(value);
    }
}
