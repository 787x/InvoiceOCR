using System.Text.Json;
using ClosedXML.Excel;
using Invoice.Core;

namespace Invoice.Tests;

public sealed class LocalOcrTests
{
    private static readonly OcrPage Page = new([], 1000, 600, 1000, 600, 1);

    [Fact]
    public void NativeFastPathSkipsEvenProbingOcrAndBlocksInvalidOrMultiplePdf()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01.pdf", PdfFixture.Invoice());
        folder.Write("02.pdf", PdfFixture.Invoice(124, PdfFixture.Buyer[..^1]));
        folder.Write("03.pdf", PdfFixture.Invoice(pages: 2));
        folder.Write("04.pdf", [1, 2, 3]);
        var engine = new RecordedEngine();
        var job = store.AddJob(folder.Files, new(PdfFixture.Buyer, false, false, ""));
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()), engine);
        batch.Run(job, null, default);
        Assert.Equal(0, engine.VersionReads);
        Assert.Equal(0, engine.Calls);
        Assert.Equal(ValidationState.Qualified, store.Rows(job.Id)[0].Validation);
        Assert.Equal(ValidationState.TaxMismatch, store.Rows(job.Id)[1].Validation);
        batch.Run(job, null, default, store.Rows(job.Id)[0].Id);
        Assert.Equal(1, engine.Calls);
        Assert.True(store.Rows(job.Id)[0].Automatic?.ForcedOcr);
    }

    [Theory]
    [InlineData("InvoiceNumber", "00000000000000000124", "发票号码不一致")]
    [InlineData("InvoiceDate", "2026-12-02", "开票日期不一致")]
    [InlineData("TotalAmount", "68.91", "价税合计不一致")]
    [InlineData("BuyerTaxId", "91300000123456789Y", "购买方税号不一致")]
    [InlineData("InvoiceDate", "2026-02-30", "开票日期缺失")]
    [InlineData("TotalAmount", "68.990", "价税合计缺失")]
    [InlineData("BuyerTaxId", null, "购买方税号缺失")]
    [InlineData("TaxAmount", "4.00", "不含税金额与税额相加不等于价税合计")]
    public void KeepsIndependentFieldDisputes(string key, string? other, string reason)
    {
        var first = Read();
        var second = Read(key, other);
        var result = OcrFields.Compare("v", Page, null, first, second);
        Assert.Equal(RecognitionState.LocalDisputed, result.State);
        Assert.Contains(result.Reasons, r => r.Contains(reason));
        Assert.Equal(first.Raw, result.Local!.Xiaomi!.Raw);
        Assert.Equal(second.Raw, result.Local.Paddle!.Raw);
        Assert.False(result.IsTrusted);
        Assert.Equal(key != "InvoiceNumber", result.HasConfirmed(ConfirmedFields.Identity));
    }

    [Fact]
    public void RejectsUnresolvedEvidenceAndInvalidStructuredOutput()
    {
        var valid = Read();
        var native = new Recognition(RecognitionState.Review, "PDF", "v", Cardinality.Single,
            valid.Fields with { TotalAmount = 69.99m }, [], [], ConfirmedFields.Amount);
        Assert.Contains(OcrFields.Compare("v", Page, native, valid, valid).Reasons, r => r.Contains("可靠原生证据冲突"));
        foreach (var raw in new[] { "{", "{\"InvoiceNumber\": \"1\", \"InvoiceNumber\": \"2\"}", "{\"TotalAmount\": 68.90}", "[]" })
            Assert.Equal(RecognitionState.OcrFailed, OcrFields.Compare("v", Page, null,
                OcrFields.Xiaomi(raw, "CUDA", true), valid).State);
        Assert.Equal(RecognitionState.OcrFailed, OcrFields.Compare("v", Page, null,
            OcrFields.Xiaomi(valid.Raw, "CUDA", false), valid).State);
        var nulls = OcrFields.Xiaomi("{}", "CUDA", true);
        Assert.Equal(RecognitionState.LocalDisputed, OcrFields.Compare("v", Page, null, nulls, nulls).State);
    }

    [Fact]
    public void PaddleUsesPartyLabelsEvidenceAndThresholds()
    {
        OcrBlock B(string text, int x, int y, int width, double score = .99) =>
            new(text, score, [new(x, y), new(x + width, y), new(x + width, y + 15), new(x, y + 15)]);
        OcrBlock[] blocks =
        [
            B("电子发票（普通发票）", 200, 20, 160), B("发票号码：", 590, 45, 80),
            B(PdfFixture.Number(123), 680, 45, 210), B("开票日期：2026年12月1日", 590, 75, 230),
            B("购买方", 30, 108, 45), B("销售方", 480, 108, 45),
            B("纳税人识别号：" + PdfFixture.Buyer, 60, 155, 300),
            B("纳税人识别号：" + PdfFixture.Seller, 510, 155, 330),
            B("价税合计（大写）", 40, 430, 140), B("（小写）￥68.90", 560, 431, 145),
            B("陆拾捌元玖角整", 205, 431, 145),
            B("订单号：" + PdfFixture.Number(999), 50, 500, 300)
        ];
        var reading = OcrFields.Paddle(blocks, "cpu", .85);
        Assert.Equal(PdfFixture.Buyer, reading.Fields.BuyerTaxId);
        Assert.Equal(PdfFixture.Seller, reading.Fields.SellerTaxId);
        Assert.Equal(new[] { 6, 4 }, reading.Evidence.Single(e => e.Field == "BuyerTaxId").Blocks);
        Assert.Equal(RecognitionState.LocalConsensus, OcrFields.Compare("v", Page, null, Read(), reading).State);
        // A stamped title may be absent from the full-page pass. Only an independently zoned,
        // high-confidence title is appended by the worker.
        var enhancedBlock = blocks[0] with { EnhancedHeader = true };
        Assert.True(OcrFields.IsEnhancedTitle(enhancedBlock, .85));
        Assert.False(OcrFields.IsEnhancedTitle(enhancedBlock with { Score = .90 }, .85));
        Assert.False(OcrFields.IsEnhancedTitle(enhancedBlock with { Text = "补充电子发票（普通发票）" }, .85));
        var withoutHeader = OcrFields.Paddle(blocks[1..], "page", .85);
        Assert.Equal(Cardinality.Unknown, withoutHeader.Cardinality);
        var repaired = OcrFields.Paddle([.. blocks[1..], enhancedBlock], "page with enhanced header", .85);
        Assert.Equal(Cardinality.Single, repaired.Cardinality);
        Assert.Equal(RecognitionState.LocalConsensus, OcrFields.Compare("v", Page, null, Read("UpperTotal", "68.90"), repaired).State);
        Assert.Equal(RecognitionState.LocalDisputed, OcrFields.Compare("v", Page, null, Read("UpperTotal", "65.00"), repaired).State);
        Assert.Equal(RecognitionState.LocalDisputed, OcrFields.Compare("v", Page, null, Read("UpperTotal", "unknown"), repaired).State);
        Assert.Equal(RecognitionState.LocalDisputed, OcrFields.Compare("v", Page, null, Read("UpperTotal", "68.90"),
            repaired with { Fields = repaired.Fields with { UpperTotal = null } }).State);
        Assert.Null(OcrFields.Paddle(blocks.Where((_, index) => index != 4).ToArray(), "", .85).Fields.BuyerTaxId);
        blocks[6] = blocks[6] with { Score = .50 };
        Assert.Null(OcrFields.Paddle(blocks, "", .85).Fields.BuyerTaxId);
        Assert.Equal(Cardinality.Multiple, OcrFields.Paddle([.. blocks, B("发票号码：", 100, 550, 80)], "", .85).Cardinality);
    }

    [Fact]
    public void UpgradesLegacyImageCacheAndReusesConsensusAcrossTaxChanges()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var oldFile = folder.Write("01.png", [1]);
        folder.Write("02.jpg", [2]);
        var native = new NativeRecognizer(new Pdfium());
        var job = store.AddJob(folder.Files, new("", false, false, ""));
        new Batch(store, native).Run(job, null, default);
        Assert.All(store.Rows(job.Id), r => Assert.Equal("image-1", r.Automatic!.Version));
        var ocr = new RecordedEngine();
        var batch = new Batch(store, native, ocr);
        batch.Run(job, null, default);
        Assert.Equal(2, ocr.Calls);
        Assert.Single(store.Rows(job.Id), row => row.Validation == ValidationState.Qualified);
        Assert.Single(store.Rows(job.Id), row => row.Validation == ValidationState.DuplicateInvoice);
        job = batch.Revalidate(job, PdfFixture.Seller);
        Assert.Equal(2, ocr.Calls);
        Assert.Equal(ValidationState.TaxMismatch, store.Rows(job.Id)[0].Validation);
        batch.Run(job, null, default);
        Assert.Equal(2, ocr.Calls);
        job = batch.Revalidate(job, "  ");
        Assert.Empty(job.Settings.BuyerTaxId);
        Assert.Equal(2, ocr.Calls);
        Assert.Equal(ValidationState.Qualified, store.Rows(job.Id)[0].Validation);
        Assert.Equal(PdfFixture.Buyer, store.Rows(job.Id)[0].Fields.BuyerTaxId);
        var report = Path.Combine(folder.Root, "out.xlsx");
        batch.CheckCurrent(job);
        new ExcelExport(store).Save(job, report);
        using (var book = new XLWorkbook(report))
        {
            Assert.Equal(PdfFixture.Number(123), book.Worksheet("合格发票").Cell("A2").GetString());
            Assert.Equal(68.90m, book.Worksheet("合格发票").Cell("C2").GetValue<decimal>());
        }
        var renaming = new Renaming(store);
        var plan = renaming.Plan(job);
        var move = Assert.Single(plan);
        Assert.Equal(oldFile, move.Source);
        var hash = Batch.HashFile(move.Source);
        renaming.Execute(job, plan);
        Assert.Equal(hash, Batch.HashFile(move.Target));

        var changed = new RecordedEngine { Profile = "changed-prompt" };
        var next = new Batch(store, native, changed);
        Assert.Throws<InvalidOperationException>(() => next.CheckCurrent(job));
        next.Run(job, null, default);
        Assert.Equal(2, changed.Calls);
    }

    [Fact]
    public void AgreedShortTaxIdIsAValidReadingButFailsBusinessRules()
    {
        var observed = Read("BuyerTaxId", PdfFixture.Buyer[..^1]);
        var automatic = OcrFields.Compare("v", Page, null, observed, observed);
        var row = new InvoiceRow(1, 1, "old", "old", "hash", automatic, null, ValidationState.Pending, "", MoveState.None, ExportState.None, "");
        var validated = Assert.Single(InvoiceRules.Validate([row], PdfFixture.Buyer));
        Assert.Equal(RecognitionState.LocalConsensus, automatic.State);
        Assert.Equal(PdfFixture.Buyer[..^1], validated.Fields.BuyerTaxId);
        Assert.Equal(ValidationState.TaxMismatch, validated.Validation);
        Assert.False(validated.IsQualified);
    }

    [Fact]
    public void ChangedFilesAndCancellationCannotBeQualifiedAndFailureIsRetried()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var path = folder.Write("01.png", [1]);
        var ocr = new RecordedEngine();
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()), ocr);
        var job = store.AddJob(folder.Files, new(PdfFixture.Buyer, false, false, ""));
        ocr.OnRead = () => File.WriteAllBytes(path, [2]);
        batch.Run(job, null, default);
        Assert.Equal(ValidationState.Stale, Assert.Single(store.Rows(job.Id)).Validation);

        using var cancel = new CancellationTokenSource();
        ocr.OnRead = cancel.Cancel;
        Assert.False(batch.Run(job, null, cancel.Token).Job.Finished);
        Assert.False(Assert.Single(store.Rows(job.Id)).IsQualified);

        ocr.OnRead = null;
        ocr.Fail = true;
        batch.Run(job, null, default);
        Assert.Equal(RecognitionState.OcrFailed, Assert.Single(store.Rows(job.Id)).Automatic!.State);
        ocr.Fail = false;
        batch.Run(job, null, default);
        Assert.Equal(RecognitionState.LocalConsensus, Assert.Single(store.Rows(job.Id)).Automatic!.State);
        Assert.Equal(4, ocr.Calls);
    }

    [Fact]
    public async Task LoopbackTransportVerifiesTheActualConnectedProcess()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<IOException>(() => OwnedLoopback.Connect(port, -1, timeout.Token).AsTask());
        using var rejected = await listener.AcceptSocketAsync(timeout.Token);
        var bytes = new byte[1];
        Assert.Equal(0, await rejected.ReceiveAsync(bytes, System.Net.Sockets.SocketFlags.None, timeout.Token));
        using var connection = await OwnedLoopback.Connect(port, Environment.ProcessId, timeout.Token);
        using var accepted = await listener.AcceptSocketAsync(timeout.Token);
        await connection.WriteAsync(new byte[] { 42 }, timeout.Token);
        Assert.Equal(1, await accepted.ReceiveAsync(bytes, System.Net.Sockets.SocketFlags.None, timeout.Token));
        Assert.Equal(42, bytes[0]);
    }

    [Fact]
    public void WorkerDisposalTerminatesTheOwnedProcess()
    {
        string shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        int pid;
        using (var process = new OcrProcess(shell, ["-NoProfile", "-Command", "Start-Sleep -Seconds 30"], true, _ => { }))
        {
            pid = process.Process.Id;
            Assert.False(process.Process.HasExited);
        }
        bool Running()
        {
            try
            {
                using var exited = System.Diagnostics.Process.GetProcessById(pid);
                return !exited.HasExited;
            }
            catch (ArgumentException) { return false; }
        }
        Assert.False(Running());
    }

    [Fact]
    public void FileRotationSurvivesRescanButDoesNotFollowReplacedContent()
    {
        using var folder = new TestFolder();
        string source = folder.Write("one.png", [1, 2, 3]);
        folder.Write("two.png", [4, 5, 6]);
        using var store = new Store(folder.Database);
        var engine = new RecordedEngine();
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()), engine);
        var job = store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Defaults with { Enabled = false }));
        job = batch.Run(job, null, default).Job;
        long selected = store.Rows(job.Id).Single(row => row.CurrentPath == source).Id;

        job = batch.Run(job, null, default, selected, 90).Job;
        var recorded = store.GetRow(selected).Automatic!;
        Assert.Equal(90, recorded.OcrRotation);
        Assert.EndsWith("/rotate-90/forced", recorded.Version);
        Assert.Null(store.Rows(job.Id).Single(row => row.Id != selected).Automatic!.OcrRotation);
        job = batch.Run(job, null, default).Job;
        Assert.Equal(90, store.GetRow(selected).Automatic!.OcrRotation);
        batch.CheckCurrent(job);

        File.WriteAllBytes(source, [7, 8, 9]);
        batch.Run(job, null, default);
        Assert.Null(store.GetRow(selected).Automatic!.OcrRotation);
        Assert.Equal(new byte[] { 7, 8, 9 }, File.ReadAllBytes(source));
    }

    private static OcrReading Read(string? change = null, string? value = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["InvoiceNumber"] = PdfFixture.Number(123), ["InvoiceDate"] = "2026年12月1日", ["TotalAmount"] = "￥68.90",
            ["BuyerTaxId"] = PdfFixture.Buyer, ["Type"] = "电子发票（普通发票）", ["InvoiceCount"] = "1",
            ["NetAmount"] = "65.00", ["TaxAmount"] = "3.90"
        };
        if (change is not null) values[change] = value;
        return OcrFields.Xiaomi(JsonSerializer.Serialize(values), "CUDA mock", true);
    }

    private sealed class RecordedEngine : ILocalInvoiceOcr
    {
        public string Profile { get; init; } = "recorded-1";
        public int Calls { get; private set; }
        public int VersionReads { get; private set; }
        public bool Fail { get; set; }
        public Action? OnRead { get; set; }
        public string Version(CancellationToken token) { VersionReads++; return Profile; }

        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, int? rotation, CancellationToken token) =>
            Recognize(snapshot, pdf, native, version, token);

        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token)
        {
            Calls++;
            OnRead?.Invoke();
            var reading = Read();
            return OcrFields.Compare(version, Page, native, reading, reading with { Failed = Fail });
        }
    }
}
