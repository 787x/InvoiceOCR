using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClosedXML.Excel;
using Invoice.App;
using Invoice.Core;

namespace Invoice.Tests;

public sealed class CloudWorkflowTests
{
    [Theory]
    [InlineData(CloudProvider.MiMo, false)]
    [InlineData(CloudProvider.DeepSeek, true)]
    [InlineData(CloudProvider.Compatible, true)]
    public async Task SendsProviderParametersAndReadsOnlyFinalOutput(CloudProvider provider, bool stream)
    {
        using var handler = new Api(request =>
        {
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("test", request.Key);
            Assert.Equal("future-vision", request.Body["model"]!.GetValue<string>());
            Assert.Equal("override", request.Body["extra"]!.GetValue<string>());
            Assert.Equal(stream, request.Body["stream"]!.GetValue<bool>());
            var parts = request.Body["messages"]![0]!["content"]!.AsArray();
            Assert.Equal(2, parts.Count(part => part!["type"]!.GetValue<string>() == "image_url"));
            Assert.StartsWith("data:image/png;base64,", parts[2]!["image_url"]!["url"]!.GetValue<string>());
            Assert.Equal(1300, request.Body[provider == CloudProvider.MiMo ? "max_completion_tokens" : "max_tokens"]!.GetValue<int>());
            if (provider != CloudProvider.Compatible)
            {
                Assert.Equal("enabled", request.Body["thinking"]!["type"]!.GetValue<string>());
                Assert.Equal("json_object", request.Body["response_format"]!["type"]!.GetValue<string>());
            }
            else Assert.Null(request.Body["thinking"]);
            if (provider == CloudProvider.DeepSeek) Assert.Null(request.Body["temperature"]);
            else Assert.Equal(.2, request.Body["temperature"]!.GetValue<double>());
            if (provider != CloudProvider.MiMo) Assert.Equal("high", request.Body["reasoning_effort"]!.GetValue<string>());
            return stream ? Sse() : Answer(new { verified = true });
        });
        using var http = new HttpClient(handler);
        var model = new CloudModel(provider, "https://api.example/v1", "future-vision", "test", CloudThinking.On, "high",
            .2, .97, 1300, ExtraJson: "{\"extra\":\"override\"}", Stream: stream);
        var client = new CloudLlmClient(httpClient: http);
        var final = await client.RequestAsync(model, "json", [new([1], 1, 1, 1, 1, 1), new([2], 1, 1, 1, 1, 1, Page: 2)], false, default);
        Assert.True(final["verified"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(null, RecognitionMode.Smart, false)]
    [InlineData(RecognitionState.LocalDisputed, RecognitionMode.Smart, false)]
    [InlineData(RecognitionState.OcrFailed, RecognitionMode.Smart, true)]
    [InlineData(RecognitionState.OcrFailed, RecognitionMode.Smart, false)]
    [InlineData(RecognitionState.OcrUnavailable, RecognitionMode.Smart, false)]
    [InlineData(RecognitionState.LocalConsensus, RecognitionMode.CloudFirst, false)]
    public void KeepsNativeFastPathAndUsesIndependentCloudFields(RecognitionState? localState, RecognitionMode mode, bool onePeerSucceeded)
    {
        using var folder = new TestFolder();
        folder.Write("01.pdf", PdfFixture.Invoice(1));
        folder.Write("02.pdf", PdfFixture.Invoice(2, missingDate: true));
        folder.Write("03.pdf", PdfFixture.Invoice(3, buyer: PdfFixture.Seller));
        var matchingTax = "123456789012345";
        using var api = new Api(req =>
        {
            Assert.DoesNotContain(matchingTax, req.Body.ToJsonString());
            return Invoices([Entry(9, 1)]);
        });
        using var http = new HttpClient(api);
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        var fake = localState is { } state ? new Local(state, onePeerSucceeded) : null;
        var batch = new Batch(store, new NativeRecognizer(pdf), fake, Cloud(http, pdf));
        var settings = new JobSettings($"{PdfFixture.Buyer}, {matchingTax}", false, false, "", ClassificationSettings.Legacy, mode);
        var job = batch.Run(store.AddJob(folder.Files, settings), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(3, rows.Count);
        Assert.Equal(RecognitionState.Native, rows[0].Automatic!.State);
        Assert.Equal(RecognitionState.Cloud, rows[1].Automatic!.State);
        Assert.Equal(PdfFixture.Number(9), rows[1].Fields.InvoiceNumber);
        Assert.Equal(ValidationState.TaxMismatch, rows[2].Validation);
        Assert.Single(api.Requests);
        if (fake is not null) Assert.Equal(mode == RecognitionMode.CloudFirst ? 0 : 1, fake.Calls);
        batch.CheckCurrent(job);
        var second = batch.Run(store.AddJob(folder.Files, settings with { BuyerTaxId = "" }), null, default).Job;
        Assert.All(store.Rows(second.Id), row => Assert.True(row.IsQualified));
        Assert.Single(api.Requests);
        batch.RetryCloud(job, new HashSet<long> { rows[1].Id }, null, default);
        Assert.Equal(2, api.Requests.Count);
    }

    [Theory]
    [InlineData(RecognitionMode.Smart, 0)]
    [InlineData(RecognitionMode.LocalOnly, 0)]
    [InlineData(RecognitionMode.CloudFirst, 1)]
    public void KeepsReliableLocalReadingAndCanFallBackToItIfCloudFirstFails(RecognitionMode mode, int requestCount)
    {
        using var folder = new TestFolder();
        folder.Write("待 OCR.pdf", PdfFixture.Invoice(missingDate: true));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        using var api = new Api(_ => new(HttpStatusCode.ServiceUnavailable));
        using var http = new HttpClient(api);
        var local = new Local(RecognitionState.LocalConsensus);
        var batch = new Batch(store, new NativeRecognizer(pdf), local, Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy, mode)), null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        Assert.True(row.IsQualified);
        Assert.Equal(RecognitionState.LocalConsensus, row.Automatic!.State);
        Assert.Equal(requestCount, api.Requests.Count);
        if (requestCount > 0) Assert.Contains("503", row.Automatic.CloudDiagnostic);
        batch.CheckCurrent(job);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExportsAndSplitsIndependentInvoicesFromPdfOrTiff(bool tif)
    {
        using var folder = new TestFolder();
        var path = folder.Write(tif ? "原件.tiff" : "原件.pdf", tif ? Raster(tiff: true) : PdfFixture.Invoice(pages: 3));
        using var api = new Api(_ => Invoices([Entry(10, 1, category: "餐饮", items: ["套餐"]),
            Entry(10, 2, category: "餐饮", items: ["套餐"]), Entry(11, 3, category: "交通", items: ["客运"]) ]));
        using var http = new HttpClient(api);
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", true, false, "")), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(2, rows.Count);
        Assert.Equal(rows[0].Id, rows[1].ParentSourceId);
        Assert.Equal("1, 2", rows[0].SourcePages);
        Assert.All(rows, row => Assert.Equal(ClassificationSource.Cloud, row.Classification!.Source));
        Assert.Single(api.Requests);
        batch.CheckCurrent(job);
        string export = Path.Combine(folder.Root, "汇总.xlsx");
        new ExcelExport(store).Save(job, export);
        using (var book = new XLWorkbook(export))
        {
            var invoices = book.Worksheet("合格发票");
            Assert.Equal(PdfFixture.Number(10), invoices.Cell(2, 1).GetString());
            Assert.Equal(XLDataType.Text, invoices.Cell(2, 1).DataType);
            Assert.Equal(137.80, invoices.Cell(4, 3).GetDouble(), 2);
            Assert.Equal(68.90, book.Worksheet("分类汇总").Cell(2, 3).GetDouble(), 2);
        }
        var renaming = new Renaming(store, new InvoiceSplitter(pdf));
        var plan = renaming.Plan(job);
        Assert.Equal(2, plan.Count);
        Assert.All(plan, item => Assert.True(item.Derived));
        renaming.Execute(job, plan);
        Assert.True(File.Exists(path));
        Assert.All(plan, item => Assert.True(File.Exists(item.Target)));
        if (!tif) Assert.Contains(plan, item => Path.GetFileNameWithoutExtension(item.Target) == "68.90_2");
        if (!tif) Assert.Equal(2, pdf.Render(File.ReadAllBytes(plan[0].Target), 0).PageCount);
        Assert.All(renaming.Plan(job), item => Assert.False(item.ChangesPath));
        var rescanned = batch.Run(store.AddJob(folder.Files, job.Settings), null, default).Job;
        Assert.Equal(2, store.Rows(rescanned.Id).Count);
        Assert.Single(api.Requests);
        renaming.Undo(job);
        Assert.True(File.Exists(path));
        Assert.All(plan, item => Assert.False(File.Exists(item.Target)));
    }

    [Fact]
    public void KeepsQualifiedInvoiceOnSharedPageAndCropsOnlyItsRegion()
    {
        using var folder = new TestFolder();
        folder.Write("三票.png", Raster(tiff: false));
        using var api = new Api(_ => Invoices([Entry(10, 1, box: [0, 0, .5, 1]),
            Entry(11, 1, buyer: PdfFixture.Seller, box: [.5, 0, 1, 1]), Entry(12, 1, missingDate: true)]));
        using var http = new HttpClient(api);
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new(PdfFixture.Buyer, false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(3, rows.Count);
        Assert.Single(rows, row => row.IsQualified);
        Assert.Single(rows, row => row.Validation == ValidationState.TaxMismatch);
        Assert.Single(rows, row => row.Validation == ValidationState.Pending);
        var renaming = new Renaming(store, new InvoiceSplitter(pdf));
        var plan = renaming.Plan(job);
        var one = Assert.Single(plan);
        renaming.Execute(job, plan);
        using var stream = File.OpenRead(one.Target);
        var png = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        Assert.Equal(png.PixelHeight / 2, png.PixelWidth);
    }

    [Fact]
    public void AutomaticallyRepairsDuplicateIdentityAndUsesCloudClassificationForNativeInvoice()
    {
        using var folder = new TestFolder();
        folder.Write("01.pdf", PdfFixture.Invoice(1));
        folder.Write("02.pdf", PdfFixture.Invoice(1, total: "100.00", net: "96.10"));
        using var api = new Api(req =>
        {
            string prompt = req.Body["messages"]![0]!["content"]![0]!["text"]!.GetValue<string>();
            if (prompt.StartsWith("只分类")) return Answer(new { category = "办公用品", items = new[] { "桌面文具" } });
            return prompt.Contains("100.00", StringComparison.Ordinal) ? Invoices([Entry(2, 1)]) : Invoices([Entry(1, 1)]);
        });
        using var http = new HttpClient(api);
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        Assert.Equal(2, store.Rows(job.Id).Count(r => r.IsQualified));
        Assert.All(store.Rows(job.Id), r => Assert.Equal("办公用品", r.Category));
        Assert.Equal(4, api.Requests.Count);
    }

    [Fact]
    public void AuthenticationErrorIsSuppressedForBatchAndDoesNotPoisonNextRun()
    {
        using var folder = new TestFolder();
        foreach (int number in new[] { 1, 2, 3 }) folder.Write($"{number}.pdf", PdfFixture.Invoice(number, missingDate: true));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        using var denied = new Api(_ => new(HttpStatusCode.Unauthorized));
        using var deniedHttp = new HttpClient(denied);
        var job = store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy));
        new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(deniedHttp, pdf, concurrency: 1)).Run(job, null, default);
        Assert.Single(denied.Requests);
        Assert.All(store.Rows(job.Id), row => Assert.Equal(RecognitionState.CloudFailed, row.Automatic!.State));
        using var allowed = new Api(_ => Invoices([Entry(1, 1)]));
        using var allowedHttp = new HttpClient(allowed);
        new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(allowedHttp, pdf)).Run(job, null, default);
        Assert.Single(store.Rows(job.Id), row => row.IsQualified);
        Assert.Equal(3, allowed.Requests.Count);
    }

    [Fact]
    public void SplitsRejectedMultiImageRequestAndRetriesOnlyUnresolvedPageOnResume()
    {
        using var folder = new TestFolder();
        string original = folder.Write("跨页.pdf", PdfFixture.Invoice(pages: 3));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        bool available = false;
        using var api = new Api(input =>
        {
            var content = input.Body["messages"]![0]!["content"]!.AsArray();
            if (content.Count > 3) return new(HttpStatusCode.RequestEntityTooLarge);
            int page = content[1]!["text"]!.GetValue<string>()[^1] - '0';
            if (page == 3 && !available) return Answer(new { invoices = Array.Empty<object>(), unresolvedPages = new[] { 3 } });
            return Invoices([Entry(99, page)]);
        });
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        Assert.Equal(4, api.Requests.Count);
        Assert.Single(store.Rows(job.Id), row => row.IsQualified && row.SourceIncomplete);
        available = true;
        batch.Run(job, null, default);
        Assert.Equal(5, api.Requests.Count);
        var recognized = Assert.Single(store.Rows(job.Id));
        Assert.True(recognized.IsQualified);
        Assert.Equal("1, 2, 3", recognized.SourcePages);
        var renamer = new Renaming(store, new InvoiceSplitter(pdf));
        var plan = renamer.Plan(job);
        Assert.False(Assert.Single(plan).Derived);
        renamer.Execute(job, plan);
        Assert.False(File.Exists(original));
        Assert.Equal(3, pdf.Render(File.ReadAllBytes(plan[0].Target), 0).PageCount);
        renamer.Undo(job);
        Assert.True(File.Exists(original));
    }

    [Fact]
    public async Task RetriesTruncatedFinalOutputWithLargerTokenBudget()
    {
        int attempt = 0;
        using var api = new Api(input =>
        {
            int tokens = input.Body["max_completion_tokens"]!.GetValue<int>();
            if (Interlocked.Increment(ref attempt) != 1)
            {
                Assert.Equal(600, tokens);
                return Answer(new { ok = true });
            }
            Assert.Equal(300, tokens);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"finish_reason":"length","message":{"content":"{"}}]}""")
            };
        });
        using var http = new HttpClient(api);
        var model = new CloudModel(CloudProvider.MiMo, "https://api.example", "vision", OutputTokens: 300, Retries: 1);
        var answer = await new CloudLlmClient(httpClient: http).RequestAsync(model, "json", [], false, default);
        Assert.True(answer["ok"]!.GetValue<bool>());
        Assert.Equal(2, attempt);
    }

    [Fact]
    public void UpgradesPreCloudDatabaseAndProtectsModelKey()
    {
        using var folder = new TestFolder();
        Job job;
        using (var old = new Store(folder.Database))
        {
            job = old.AddJob(folder.Files, new("", false, false, ""));
            old.AddRow(job.Id, Path.Combine(folder.Files, "legacy.pdf"));
        }
        using var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={folder.Database};Pooling=False");
        raw.Open();
        using var command = raw.CreateCommand();
        command.CommandText = "DROP TABLE cloud_cache; DROP TABLE derived_files; PRAGMA user_version=4;";
        command.ExecuteNonQuery();
        using var store = new Store(folder.Database);
        Assert.Single(store.Rows(job.Id));
        Assert.Equal(RecognitionMode.Smart, store.GetJob(job.Id).Settings.RecognitionMode);
        const string key = "synthetic-credential-for-dpapi-test";
        store.SavePreferences(new(Cloud: new(new CloudModel(ApiKey: key))));
        Assert.Equal(key, store.ReadPreferences().Cloud!.Primary!.ApiKey);
        command.CommandText = "SELECT data FROM settings;";
        string json = (string)command.ExecuteScalar()!;
        Assert.DoesNotContain(key, json);
        Assert.Contains("dpapi:", json);
    }

    private static CloudInvoiceRecognition Cloud(HttpClient http, Pdfium pdf, int concurrency = 2) => new(
        new(new CloudModel(BaseUrl: "https://api.example", Model: "vision", Retries: 0, ImageEdge: 800), Concurrency: concurrency),
        new OcrImageReader(pdf, 0), new CloudLlmClient(concurrency, http));

    private static object Entry(int number, int page, string buyer = PdfFixture.Buyer, string? category = null,
        string[]? items = null, bool missingDate = false, double[]? box = null) => new
        {
            invoiceNumber = PdfFixture.Number(number), invoiceDate = missingDate ? null : "2026-12-01", totalAmount = "68.90",
            buyerTaxId = buyer, locations = new[] { new { page, box } }, category, items = items ?? []
        };

    private static HttpResponseMessage Invoices(object[] invoices) => Answer(new { invoices, unresolvedPages = Array.Empty<int>() });
    private static HttpResponseMessage Answer(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            choices = new[] { new { finish_reason = "stop", message = new { reasoning_content = "{\"verified\":false}", content = JsonSerializer.Serialize(value) } } }
        }), Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage Sse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""
            data: {"choices":[{"delta":{"reasoning_content":"{\"verified\":false}"}}]}

            data: {"choices":[{"delta":{"content":"{\"verified\":"}}]}

            data: {"choices":[{"delta":{"content":"true}"},"finish_reason":"stop"}]}

            data: [DONE]
            """, Encoding.UTF8, "text/event-stream")
    };

    private static byte[] Raster(bool tiff)
    {
        var bitmap = BitmapSource.Create(40, 40, 96, 96, PixelFormats.Bgr32, null, new byte[40 * 40 * 4], 40 * 4);
        BitmapEncoder encoder = tiff ? new TiffBitmapEncoder() : new PngBitmapEncoder();
        for (int i = 0; i < (tiff ? 3 : 1); i++) encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private sealed record Input(JsonObject Body, string Path, string? Key);
    private sealed class Api(Func<Input, HttpResponseMessage> send) : HttpMessageHandler
    {
        public System.Collections.Concurrent.ConcurrentBag<Input> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var input = new Input(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject(),
                request.RequestUri!.AbsolutePath, request.Headers.Authorization?.Parameter);
            Requests.Add(input);
            return send(input);
        }
    }

    private sealed class Local(RecognitionState state, bool onePeerSucceeded = false) : ILocalInvoiceOcr
    {
        public int Calls { get; private set; }
        public string? Version(CancellationToken token) => state == RecognitionState.OcrUnavailable ? null : "local-test";
        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken cancellationToken)
        {
            Calls++;
            var x = new Fields(PdfFixture.Number(3), new DateOnly(2026, 12, 1), 22.00m, PdfFixture.Buyer);
            var y = x with { InvoiceNumber = PdfFixture.Number(4) };
            bool consensus = state == RecognitionState.LocalConsensus;
            return new(state, "本地", version, Cardinality.Single, x, [], consensus ? [] : ["测试争议"],
                consensus ? ConfirmedFields.Identity | ConfirmedFields.Date | ConfirmedFields.Amount | ConfirmedFields.BuyerTaxId : ConfirmedFields.None,
                new(null, new("Xiaomi", "test", x, Cardinality.Single, "", [], [], [], state == RecognitionState.OcrFailed),
                    new("Paddle", "test", consensus ? x : y, Cardinality.Single, "", [], [], [],
                        !consensus && state != RecognitionState.LocalDisputed && !onePeerSucceeded), [], native));
        }
    }
}
