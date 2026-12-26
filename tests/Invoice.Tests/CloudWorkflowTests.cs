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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(true, false, true)]
    public void SharedCopiesSurviveUntilLastUndo(bool ownerFirst, bool modify, bool pause = false)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var original = folder.Write("原件.pdf", PdfFixture.Invoice(pages: 2));
        var pdf = new Pdfium();
        using var api = new Api(_ => Invoices([Entry(10, 1, amount: "668.90"), Entry(11, 2, amount: "100.00")]));
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var rename = new Renaming(store, new InvoiceSplitter(pdf));
        Job Run()
        {
            var job = batch.Run(store.AddJob(folder.Files, new("", false, true, "")), null, default).Job;
            rename.Execute(job, rename.Plan(job));
            return job;
        }
        var owner = Run();
        var other = Run();
        var files = store.DerivedFiles();
        Assert.Equal(2, files.Count);
        Assert.All(files, file => Assert.Contains(other.Id, file.ReferencingJobs!));
        if (pause)
        {
            other = batch.Run(other, null, new CancellationToken(true)).Job;
            Assert.False(other.Finished);
        }
        rename.Undo(ownerFirst ? owner : other);
        Assert.All(files, file => Assert.True(File.Exists(file.Path)));
        if (modify) File.AppendAllText(files[0].Path, "保留");
        rename.Undo(ownerFirst ? other : owner);
        Assert.True(File.Exists(original));
        Assert.Equal(modify, File.Exists(files[0].Path));
        Assert.False(File.Exists(files[1].Path));
        Assert.Equal(modify ? 1 : 0, store.DerivedFiles().Count);
    }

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
            if (provider != CloudProvider.Compatible) Assert.Null(request.Body["temperature"]);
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
            return Invoices([Entry(prompt.Contains("100.00", StringComparison.Ordinal) ? 2 : 1, 1,
                category: "办公用品", items: ["桌面文具"])]);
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


    [Fact]
    public void RetryKeepsOmittedUnconfirmedInvoiceAndExportsTheConfirmedOnes()
    {
        using var folder = new TestFolder();
        folder.Write("三票.png", Raster(false));
        int attempt = 0;
        using var api = new Api(_ => Interlocked.Increment(ref attempt) == 1
            ? Invoices([Entry(10, 1, box: [0, 0, .3, 1]), Entry(11, 1, box: [.3, 0, .6, 1], issue: "金额无法确认"),
                Entry(12, 1, box: [.6, 0, 1, 1])])
            : Invoices([Entry(10, 1, box: [0, 0, .3, 1]), Entry(12, 1, box: [.6, 0, 1, 1])]));
        using var http = new HttpClient(api);
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf, retries: 1));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(2, attempt);
        Assert.Equal(3, rows.Count);
        var unresolved = Assert.Single(rows, r => r.Validation == ValidationState.Pending);
        Assert.Equal(PdfFixture.Number(11), unresolved.Fields.InvoiceNumber);
        Assert.Equal(RecognitionState.CloudFailed, unresolved.Automatic!.State);
        Assert.All(rows, r => Assert.True(r.SourceIncomplete));
        string output = Path.Combine(folder.Root, "partial.xlsx");
        new ExcelExport(store).Save(job, output);
        using var book = new XLWorkbook(output);
        var table = book.Worksheet("合格发票").Table("QualifiedInvoices");
        Assert.Equal(2, table.DataRange.RowCount());
        Assert.Equal(XLDataType.Text, table.DataRange.Cell(1, 1).DataType);
        Assert.Equal(137.80, table.TotalsRow().Cell(3).GetDouble(), 2);
    }

    [Fact]
    public void PartialCacheRequiresExplicitPageResolution()
    {
        using var folder = new TestFolder();
        folder.Write("含附件.pdf", PdfFixture.Invoice(pages: 2));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        int phase = 0;
        using var api = new Api(request =>
        {
            var pages = RequestPages(request);
            if (pages.Contains(1)) return Invoices([Entry(9, 1)]);
            return Answer(new { invoices = Array.Empty<object>(),
                unresolvedPages = phase == 0 ? new[] { 2 } : [],
                nonInvoicePages = phase == 2 ? new[] { 2 } : [] });
        });
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf, pagesPerRequest: 1));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        Assert.Equal(3, api.Requests.Count); // Page 2 also gets a contextual retry with page 1's confirmed fields.
        Assert.Single(store.Rows(job.Id), r => r.IsQualified && r.SourceIncomplete);
        phase = 1;
        batch.Run(job, null, default);
        Assert.Equal(4, api.Requests.Count);
        Assert.Single(store.Rows(job.Id), r => r.CloudPageProblem && r.SourceIncomplete);
        phase = 2;
        batch.Run(job, null, default);
        Assert.Equal(5, api.Requests.Count);
        Assert.True(Assert.Single(store.Rows(job.Id)).IsQualified);
        Assert.False(Assert.Single(store.Rows(job.Id)).SourceIncomplete);
        batch.Run(job, null, default);
        Assert.Equal(5, api.Requests.Count);
    }

    [Fact]
    public void ContinuationSearchCanLinkADistantPageAcrossBatches()
    {
        using var folder = new TestFolder();
        folder.Write("跨请求.pdf", PdfFixture.Invoice(pages: 6));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        using var api = new Api(request =>
        {
            var pages = RequestPages(request);
            bool linked = pages.Contains(1) && pages.Contains(6);
            var invoices = pages.Contains(1)
                ? new[] { Entry(40, 1, additionalPages: linked ? [6] : null) } : [];
            return Answer(new { invoices,
                unresolvedPages = pages.Contains(6) && !linked ? new[] { 6 } : [],
                nonInvoicePages = pages.Where(page => page is not (1 or 6)).ToArray() });
        });
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf, pagesPerRequest: 2));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        Assert.True(row.IsQualified);
        Assert.Equal("1, 6", row.SourcePages);
        Assert.False(row.SourceIncomplete);
        Assert.Contains(api.Requests, r => RequestPages(r).SequenceEqual([1, 6]));
    }

    [Fact]
    public void ScopedRetryCorrectsSiblingIdentityAndDerivativesAndUpdatesRecognitionCache()
    {
        using var folder = new TestFolder();
        string source = folder.Write("两票.png", Raster(false));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        int phase = 0;
        using var api = new Api(_ => Invoices(phase == 0
            ? [Entry(10, 1, box: [0, 0, .4, 1]), Entry(21, 1, box: [.4, 0, 1, 1])]
            : [Entry(10, 1, box: [0, 0, .5, 1]), Entry(22, 1, box: [.5, 0, 1, 1], amount: "50.00")]));
        using var http = new HttpClient(api);
        var local = new Local(RecognitionState.OcrFailed);
        var batch = new Batch(store, new NativeRecognizer(pdf), local, Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, true, "", ClassificationSettings.Legacy)), null, default).Job;
        var original = store.Rows(job.Id);
        var rename = new Renaming(store, new InvoiceSplitter(pdf));
        var initial = rename.Plan(job);
        rename.Execute(job, initial);
        Assert.Equal(2, initial.Count);
        Assert.All(initial, p => Assert.True(File.Exists(p.Target)));
        phase = 1;
        batch.RetryCloud(job, new HashSet<long> { original[0].Id }, null, default);
        var rows = store.Rows(job.Id);
        Assert.Equal(original.Select(r => r.Id), rows.Select(r => r.Id));
        Assert.Equal(new[] { PdfFixture.Number(10), PdfFixture.Number(22) }, rows.Select(r => r.Fields.InvoiceNumber));
        Assert.All(rows, r => Assert.True(r.IsQualified));
        var updated = rename.Plan(job);
        rename.Execute(job, updated);
        Assert.All(initial, p => Assert.False(File.Exists(p.Target)));
        Assert.All(updated, p => Assert.True(File.Exists(p.Target)));
        Assert.Contains(updated, p => Path.GetFileName(p.Target) == "50.00.png");
        batch.Run(job, null, default);
        Assert.Equal(2, api.Requests.Count);
        Assert.Equal(1, local.Calls);
        Assert.Equal(2, store.Rows(job.Id).Count);
        Assert.Equal(new[] { PdfFixture.Number(10), PdfFixture.Number(22) }, store.Rows(job.Id).Select(r => r.Fields.InvoiceNumber));
        rename.Undo(job);
        Assert.True(File.Exists(source));
        Assert.All(updated, p => Assert.False(File.Exists(p.Target)));
    }

    [Fact]
    public void CloudFirstClassifiesIndividualRegionsWithoutLocalCalls()
    {
        using var folder = new TestFolder();
        folder.Write("餐饮和住宿.png", Raster(false));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        using var api = new Api(request =>
        {
            var content = request.Body["messages"]![0]!["content"]!.AsArray();
            string prompt = content[0]!["text"]!.GetValue<string>();
            if (!prompt.StartsWith("只分类"))
                return Invoices([Entry(10, 1, box: [0, 0, .4, 1]), Entry(11, 1, box: [.4, 0, 1, 1])]);
            string url = content[2]!["image_url"]!["url"]!.GetValue<string>();
            byte[] png = Convert.FromBase64String(url[(url.IndexOf(',') + 1)..]);
            int width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
            Assert.Contains(width, new[] { 16, 24 });
            return width == 16 ? Answer(new { category = "餐饮", items = new[] { "餐费" } })
                : Answer(new { category = "住宿", items = new[] { "住宿费" } });
        });
        using var http = new HttpClient(api);
        var local = new CountingLocalClassification();
        var batch = new Batch(store, new NativeRecognizer(pdf), local, Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", RecognitionMode: RecognitionMode.CloudFirst)), null, default).Job;
        Assert.Equal(new[] { "餐饮", "住宿" }, store.Rows(job.Id).Select(r => r.Category));
        Assert.Equal(0, local.Calls);
        Assert.Equal(3, api.Requests.Count);
        batch.Run(job, null, default);
        Assert.Equal(3, api.Requests.Count);
        Assert.Equal(0, local.Calls);
    }

    [Theory]
    [InlineData(false, "待分类")]
    [InlineData(true, "其他")]
    public void MultipartClassificationRequiresWholeInvoiceEvidence(bool evidenceComplete, string expected)
    {
        using var folder = new TestFolder();
        folder.Write("跨页消费.pdf", PdfFixture.Invoice(pages: 2));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        using var api = new Api(request =>
        {
            var content = request.Body["messages"]![0]!["content"]!.AsArray();
            string prompt = content[0]!["text"]!.GetValue<string>();
            if (prompt.StartsWith("根据属于同一张"))
            {
                Assert.Contains("住宿费", prompt.Replace("\\u4F4F\\u5BBF\\u8D39", "住宿费"));
                return Answer(new { category = "其他" });
            }
            int page = Assert.Single(RequestPages(request));
            if (!prompt.StartsWith("只分类")) return Invoices([Entry(10, page)]);
            return page == 1 ? Answer(new { category = "餐饮", items = new[] { "餐费" }, itemsComplete = true })
                : Answer(new { category = (string?)null, items = new[] { "住宿费" }, itemsComplete = evidenceComplete });
        });
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf, pagesPerRequest: 1));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        Assert.True(row.IsQualified);
        Assert.Equal(expected, row.Category);
        Assert.Equal(evidenceComplete ? 5 : 4, api.Requests.Count);
    }

    [Fact]
    public void OptionalBuyerTaxWorksForNativeLocalAndCloudAndOnlyUnknownTaxIsRetried()
    {
        using var folder = new TestFolder();
        folder.Write("01-空.pdf", PdfFixture.Invoice(10, buyer: ""));
        folder.Write("02-未知.png", Raster(false));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        bool after = false;
        using var api = new Api(_ => Invoices([Entry(11, 1, buyer: after ? PdfFixture.Buyer : null)]));
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.True(row.IsQualified));
        Assert.True(rows[0].Fields.BuyerTaxIdAbsent);
        Assert.Null(rows[1].Fields.BuyerTaxId);
        Assert.Single(api.Requests);
        after = true;
        batch.Revalidate(job, PdfFixture.Seller + ", " + PdfFixture.Buyer);
        rows = store.Rows(job.Id);
        Assert.Equal(ValidationState.TaxMismatch, rows[0].Validation);
        Assert.True(rows[1].IsQualified);
        Assert.Equal(2, api.Requests.Count);
        batch.Run(job, null, default);
        Assert.Equal(2, api.Requests.Count);

        var fields = new Fields(PdfFixture.Number(23), new DateOnly(2026, 12, 1), 10m, Type: "电子发票(普通发票)");
        var engine = new OcrReading("test", "CPU", fields, Cardinality.Single, "", [], [], []);
        var local = OcrFields.Compare("test", new OcrPage([], 1, 1, 1, 1, 1), null, engine, engine);
        Assert.Equal(RecognitionState.LocalConsensus, local.State);
        Assert.True(local.IsTrusted);
        Assert.Null(local.Fields.BuyerTaxId);
    }


    [Fact]
    public void RepeatedMalformedNumberKeepsOnePendingObservationAndCanBeCorrected()
    {
        using var folder = new TestFolder();
        folder.Write("票号.png", Raster(false));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        int attempt = 0;
        using var api = new Api(_ => Invoices([Entry(10, 1, rawNumber: Interlocked.Increment(ref attempt) < 3
            ? new string('0', 19 + attempt) + "10" : null)]));
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf, retries: 1));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        Assert.Equal(2, attempt);
        var pending = Assert.Single(store.Rows(job.Id));
        Assert.False(pending.IsQualified);
        Assert.Contains("票号", pending.Message);
        batch.Run(job, null, default);
        Assert.Equal(3, attempt);
        var resolved = Assert.Single(store.Rows(job.Id));
        Assert.Equal(pending.Id, resolved.Id);
        Assert.Equal(PdfFixture.Number(10), resolved.Fields.InvoiceNumber);
        Assert.True(resolved.IsQualified);
    }

    [Fact]
    public void BackupModelContinuesAfterTemporaryFailure()
    {
        using var folder = new TestFolder();
        folder.Write("票据.png", Raster(false));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        using var api = new Api(request => request.Body["model"]!.GetValue<string>() == "primary"
            ? new(HttpStatusCode.ServiceUnavailable) : Invoices([Entry(10, 1)]));
        using var http = new HttpClient(api);
        var primary = new CloudModel(BaseUrl: "https://api.example", Model: "primary", Retries: 0, ImageEdge: 800);
        var cloud = new CloudInvoiceRecognition(new(primary, primary with { Model = "backup" }),
            new OcrImageReader(pdf, 0), new CloudLlmClient(httpClient: http));
        var job = new Batch(store, new NativeRecognizer(pdf), cloud: cloud).Run(
            store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        Assert.True(row.IsQualified);
        Assert.Contains("backup", row.Source);
        Assert.Equal(2, api.Requests.Count);
    }

    [Theory]
    [InlineData(CloudProvider.MiMo, "mimo-v2.6-flash", false, true, true)]
    [InlineData(CloudProvider.MiMo, "mimo-v2.6-pro", true, false, false)]
    [InlineData(CloudProvider.DeepSeek, "deepseek-flash", false, true, false)]
    [InlineData(CloudProvider.DeepSeek, "deepseek-flash", true, false, true)]
    [InlineData(CloudProvider.DeepSeek, "deepseek-v4-pro", false, true, true)]
    [InlineData(CloudProvider.DeepSeek, "deepseek-v4-pro", true, false, false)]
    public async Task AutomaticThinkingUsesProviderSamplingRules(CloudProvider provider, string name, bool complex, bool temperature, bool topP)
    {
        using var api = new Api(request =>
        {
            Assert.Equal(complex ? "enabled" : "disabled", request.Body["thinking"]!["type"]!.GetValue<string>());
            Assert.Equal(temperature, request.Body.ContainsKey("temperature"));
            Assert.Equal(topP, request.Body.ContainsKey("top_p"));
            Assert.Equal(provider == CloudProvider.DeepSeek && complex, request.Body.ContainsKey("reasoning_effort"));
            return Answer(new { ok = true });
        });
        using var http = new HttpClient(api);
        var model = new CloudModel(provider, "https://api.example", name, ReasoningEffort: "high", Temperature: .4, TopP: .97);
        await new CloudLlmClient(httpClient: http).RequestAsync(model, "json", [], complex, default);
        Assert.Single(api.Requests);
    }

    [Fact]
    public void CopiedPdfPagesHonorUpdatedRotation()
    {
        var pdf = new Pdfium();
        byte[] original = PdfFixture.Invoice(pages: 2, rotation: 90);
        using var output = new MemoryStream();
        new InvoiceSplitter(pdf).Write(original, true, true, [new(2)], 90, output, default);
        var copied = pdf.Render(output.ToArray(), 0);
        Assert.Equal(1, copied.PageCount);
        Assert.Equal(180, copied.Rotation);
        Assert.Equal(90, pdf.Render(original, 1).Rotation);
    }


    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExplicitRevocationWithdrawsAcceptedInvoiceAndRetiresOldOutputs(bool sharedPage, bool modifiedCopy)
    {
        using var folder = new TestFolder();
        string source = sharedPage ? folder.Write("原件.png", Raster(false)) : folder.Write("原件.pdf", PdfFixture.Invoice(pages: 2));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        int phase = 0;
        object a = Entry(10, 1, category: "餐饮", items: ["餐饮"], box: sharedPage ? [0, 0, .48, 1] : null, amount: "668.90");
        object b = Entry(11, sharedPage ? 1 : 2, category: "住宿", items: ["房费"], box: sharedPage ? [.52, 0, 1, 1] : null, amount: "100.00");
        using var api = new Api(_ => phase switch
        {
            0 => Invoices([a, b]),
            1 => Invoices([a]),
            _ => Answer(new { invoices = new[] { a }, unresolvedPages = Array.Empty<int>(),
                nonInvoicePages = sharedPage ? [] : new[] { 2 },
                nonInvoiceRegions = sharedPage ? new[] { new { page = 1, box = new[] { .51, 0d, 1d, 1d } } } : [] })
        });
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var rename = new Renaming(store, new InvoiceSplitter(pdf));
        var plan = rename.Plan(job);
        rename.Execute(job, plan);
        Assert.Equal(2, plan.Count);
        Assert.All(plan, item => Assert.True(File.Exists(item.Target)));
        var bad = Assert.Single(plan, item => Path.GetFileNameWithoutExtension(item.Target) == "100.00").Target;
        byte[] modified = Raster(false).Concat(new byte[] { 117 }).ToArray();
        if (modifiedCopy) File.WriteAllBytes(bad, modified);

        phase = 1;
        batch.RetryCloud(job, store.Rows(job.Id).Select(r => r.Id).ToHashSet(), null, default, wholeSource: true);
        Assert.Equal(2, store.Rows(job.Id).Count(r => r.IsQualified));
        phase = 2;
        batch.RetryCloud(job, store.Rows(job.Id).Select(r => r.Id).ToHashSet(), null, default, wholeSource: true);
        var row = Assert.Single(store.Rows(job.Id));
        Assert.True(row.IsQualified);
        Assert.Equal("餐饮", row.Category);
        Assert.True(File.Exists(bad)); // Recognition alone changes provenance and spreadsheet state.
        Assert.All(store.DerivedFiles(), file => Assert.True(file.Retired));
        CheckSheet(store, job, Path.Combine(folder.Root, "纠正.xlsx"), 668.90, 10);

        rename.Execute(job, rename.Plan(job));
        Assert.Equal(modifiedCopy, File.Exists(bad));
        if (modifiedCopy) Assert.Equal(modified, File.ReadAllBytes(bad));
        Assert.True(File.Exists(store.Rows(job.Id)[0].CurrentPath));
        var scanned = batch.Run(store.AddJob(folder.Files, job.Settings), null, default).Job;
        Assert.Single(store.Rows(scanned.Id), r => r.IsQualified && r.Fields.TotalAmount == 668.90m);
        rename.Undo(job);
        Assert.True(File.Exists(source));
        Assert.Equal(modifiedCopy, File.Exists(bad));
    }

    [Fact]
    public void WholeSourceNonInvoiceClearsAutomaticAndKeepsSeparateManualReview()
    {
        using var folder = new TestFolder();
        folder.Write("付款凭证.png", Raster(false));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        bool cleared = false;
        using var api = new Api(_ => cleared
            ? Answer(new { invoices = Array.Empty<object>(), unresolvedPages = Array.Empty<int>(), nonInvoicePages = new[] { 1 } })
            : Invoices([Entry(10, 1)]));
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        JobSettings settings = new("", false, false, "", ClassificationSettings.Legacy);
        var first = batch.Run(store.AddJob(folder.Files, settings), null, default).Job;
        var other = batch.Run(store.AddJob(folder.Files, settings), null, default).Job;
        var manual = Assert.Single(store.Rows(other.Id));
        batch.CompleteReview(other, manual.Id, manual.Fields, "人工确认");
        cleared = true;
        batch.RetryCloud(first, store.Rows(first.Id).Select(r => r.Id).ToHashSet(), null, default, wholeSource: true);
        Assert.Equal(RecognitionState.NoInvoice, Assert.Single(store.Rows(first.Id)).Automatic!.State);
        batch.Run(first, null, default);
        batch.Run(other, null, default);
        Assert.Equal(RecognitionState.NoInvoice, Assert.Single(store.Rows(first.Id)).Automatic!.State);
        Assert.NotNull(Assert.Single(store.Rows(other.Id)).Review);
        Assert.True(Assert.Single(store.Rows(other.Id)).IsQualified);
        Assert.Equal(2, api.Requests.Count);
    }

    [Fact]
    public void ReobservingKnownInvoiceDoesNotResolvePreviouslyUnexplainedPartOfItsPage()
    {
        using var folder = new TestFolder();
        folder.Write("部分覆盖.png", Raster(false));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        int phase = 0;
        using var api = new Api(_ => Answer(new
        {
            invoices = new[] { Entry(10, 1, amount: "668.90") },
            unresolvedPages = phase is 0 or 3 ? new[] { 1 } : [],
            resolvedPages = phase == 2 ? new[] { 1 } : []
        }));
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var a = Assert.Single(store.Rows(job.Id), row => row.IsQualified);
        Assert.True(a.SourceIncomplete);
        phase = 1;
        batch.Run(job, null, default);
        Assert.Single(store.Rows(job.Id), row => row.CloudPageProblem);
        CheckSheet(store, job, Path.Combine(folder.Root, "部分合格.xlsx"), 668.90, 10);
        phase = 2;
        batch.Run(job, null, default);
        Assert.False(Assert.Single(store.Rows(job.Id)).SourceIncomplete);
        phase = 3;
        batch.RetryCloud(job, new HashSet<long> { a.Id }, null, default);
        Assert.True(Assert.Single(store.Rows(job.Id), row => row.IsQualified).SourceIncomplete);
        Assert.Single(store.Rows(job.Id), row => row.CloudPageProblem);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ComplementaryFieldsRequireConfirmedIdentityAndCompatibleValues(bool sameIdentity, bool amountConflict)
    {
        using var folder = new TestFolder();
        folder.Write("跨页字段.pdf", PdfFixture.Invoice(pages: 2));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        using var api = new Api(request =>
        {
            int page = Assert.Single(RequestPages(request));
            return Invoices([new
            {
                invoiceNumber = PdfFixture.Number(page == 1 || sameIdentity ? 10 : 11),
                invoiceDate = page == 1 ? "2026-12-01" : null,
                totalAmount = page == 2 ? "68.90" : amountConflict ? "100.00" : null,
                buyerTaxId = page == 1 ? PdfFixture.Buyer : null,
                locations = new[] { new { page } }
            }]);
        });
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf, pagesPerRequest: 1));
        var job = batch.Run(store.AddJob(folder.Files, new(PdfFixture.Buyer, false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        if (!sameIdentity || amountConflict)
        {
            Assert.Equal(2, store.Rows(job.Id).Count);
            Assert.DoesNotContain(store.Rows(job.Id), row => row.IsQualified);
            return;
        }
        var row = Assert.Single(store.Rows(job.Id));
        Assert.True(row.IsQualified);
        Assert.Equal("1, 2", row.SourcePages);
        Assert.False(row.SourceIncomplete);
        CheckSheet(store, job, Path.Combine(folder.Root, "互补.xlsx"), 68.90, 10);
        batch.Run(job, null, default);
        Assert.Equal(2, api.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SinglePagePrimaryUsesContextToLinkDistantAttachment(bool withBackup)
    {
        using var folder = new TestFolder();
        folder.Write("主票与附件.pdf", PdfFixture.Invoice(pages: 3));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        using var api = new Api(request =>
        {
            int[] pages = RequestPages(request);
            string prompt = request.Body["messages"]![0]!["content"]![0]!["text"]!.GetValue<string>();
            string model = request.Body["model"]!.GetValue<string>();
            bool linked = withBackup ? model == "backup" && pages.SequenceEqual([1, 3]) :
                pages.SequenceEqual([3]) && prompt.Contains(PdfFixture.Number(10));
            if (linked)
                return Invoices([new
                {
                    invoiceNumber = PdfFixture.Number(10), invoiceDate = "2026-12-01", totalAmount = "68.90",
                    locations = pages.Select(p => new { page = p, role = p == 3 ? "attachment" : "invoice" }).ToArray()
                }]);
            if (pages.SequenceEqual([3]))
                return Answer(new { invoices = Array.Empty<object>(), unresolvedPages = new[] { 3 } });
            return Invoices([Entry(pages[0] * 10, pages[0])]);
        });
        using var http = new HttpClient(api);
        var primary = new CloudModel(BaseUrl: "https://api.example", Model: "primary", Retries: 0, ImageEdge: 800, PagesPerRequest: 1);
        var cloud = new CloudInvoiceRecognition(new(primary, withBackup ? primary with { Model = "backup", PagesPerRequest = 2 } : null),
            new OcrImageReader(pdf, 0), new CloudLlmClient(httpClient: http));
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: cloud);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.True(row.IsQualified && !row.SourceIncomplete));
        Assert.Equal("1, 3", Assert.Single(rows, row => row.Fields.InvoiceNumber == PdfFixture.Number(10)).SourcePages);
        CheckSheet(store, job, Path.Combine(folder.Root, "附件.xlsx"), 137.80, 10, 20);
    }

    private static void CheckSheet(Store store, Job job, string path, double amount, params int[] numbers)
    {
        new ExcelExport(store).Save(job, path);
        using var book = new XLWorkbook(path);
        var table = book.Worksheet("合格发票").Table("QualifiedInvoices");
        Assert.Equal(numbers.Select(PdfFixture.Number), table.DataRange.RowsUsed().Select(row => row.Cell(1).GetString()));
        Assert.All(table.DataRange.RowsUsed(), row => Assert.Equal(XLDataType.Text, row.Cell(1).DataType));
        Assert.Equal(amount, table.TotalsRow().Cell(3).GetDouble(), 2);
        var summary = book.Worksheet("分类汇总");
        foreach (var group in store.Rows(job.Id).Where(row => row.IsQualified).GroupBy(row => row.Category))
        {
            var line = Assert.Single(summary.RowsUsed(), row => row.Cell(1).GetString() == group.Key);
            Assert.Equal(group.Count(), line.Cell(2).GetDouble());
            Assert.Equal((double)group.Sum(row => row.Fields.TotalAmount!.Value), line.Cell(3).GetDouble(), 2);
        }
    }


    [Fact]
    public void NewAmountCannotBeOverwrittenByOldArbitrationCache()
    {
        using var folder = new TestFolder();
        folder.Write("a.pdf", PdfFixture.Invoice(12, total: "100.00", net: "96.10"));
        folder.Write("b.pdf", PdfFixture.Invoice(12, total: "115.00", net: "111.10"));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        int phase = 0;
        using var api = new Api(request =>
        {
            string prompt = request.Body["messages"]![0]!["content"]![0]!["text"]!.GetValue<string>();
            return Invoices([Entry(12, 1, amount: phase > 0 ? "120.00" :
                prompt.Contains("115.00", StringComparison.Ordinal) ? "115.00" : "100.00")]);
        });
        using var http = new HttpClient(api);
        var cloud = Cloud(http, pdf);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: cloud);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var a = Assert.Single(store.Rows(job.Id), r => r.Name == "a.pdf");
        Assert.Equal(100m, a.Fields.TotalAmount);
        string cacheKey = $"{cloud.Version}//normal";
        var obsolete = store.CachedCloud(a.Hash!, cacheKey)!;
        store.SaveCloud(a.Hash!, $"{cloud.Version}//conflict", obsolete);

        // Once the same evidence has been arbitrated, repeating it uses a marker rather than an old document.
        batch.Run(job, null, default);
        int before = api.Requests.Count;
        batch.Run(job, null, default);
        Assert.Equal(before, api.Requests.Count);
        phase = 1;
        batch.RetryCloud(job, new HashSet<long> { a.Id }, null, default, wholeSource: true);
        Assert.Equal(120m, store.GetRow(a.Id).Fields.TotalAmount);
        batch.Run(job, null, default);
        Assert.All(store.Rows(job.Id), row => Assert.Equal(120m, row.Fields.TotalAmount));
        Assert.Single(store.Rows(job.Id), row => row.IsQualified);
        CheckSheet(store, job, Path.Combine(folder.Root, "复核金额.xlsx"), 120.00, 12);
        int reseen = api.Requests.Count;
        var other = batch.Run(store.AddJob(folder.Files, job.Settings), null, default).Job;
        Assert.Single(store.Rows(other.Id), row => row.IsQualified && row.Fields.TotalAmount == 120m);
        Assert.Equal(reseen, api.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SimilarBoxesRepresentOnePhysicalRegionAndDistinctCopiesRemainSeparate(bool disjointCopy)
    {
        using var folder = new TestFolder();
        folder.Write("多个区域.png", Raster(false));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        using var api = new Api(_ => Invoices([Entry(10, 1, box: [.01, .02, .31, .98]),
            Entry(10, 1, box: [.02, .01, .32, .99]), Entry(11, 1, box: [.67, 0, 1, 1]),
            .. disjointCopy ? new[] { Entry(10, 1, box: [.35, .02, .64, .97]) } : []]));
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var a = Assert.Single(store.Rows(job.Id), row => row.Fields.InvoiceNumber == PdfFixture.Number(10));
        Assert.Equal(disjointCopy ? 2 : 1, a.Locations!.Length);
        Assert.Equal(.02, a.Locations[0].Box![0]);
        var rename = new Renaming(store, new InvoiceSplitter(pdf));
        var plan = rename.Plan(job);
        rename.Execute(job, plan);
        var output = Assert.Single(plan, operation => operation.Id == a.Id).Target;
        Assert.Equal(disjointCopy ? ".tiff" : ".png", Path.GetExtension(output));
        Assert.Equal(disjointCopy ? 2 : 1, new OcrImageReader(pdf, 0).PageCount(File.ReadAllBytes(output), false, default));
        CheckSheet(store, job, Path.Combine(folder.Root, "区域.xlsx"), 137.80, 10, 11);
    }

    [Fact]
    public void RegroupingKeepsAnotherValidOutputAndExportOnlyCanRetireWithoutRenaming()
    {
        using var folder = new TestFolder();
        string original = folder.Write("三页.pdf", PdfFixture.Invoice(pages: 3));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        bool merged = false;
        using var api = new Api(_ => Invoices(merged ?
            [new { invoiceNumber = PdfFixture.Number(10), invoiceDate = "2026-12-01", totalAmount = "68.90",
                locations = new[] { new { page = 1, role = "invoice" }, new { page = 3, role = "attachment" } } }, Entry(20, 2, amount: "88.00")]
            : [Entry(10, 1), Entry(20, 2, amount: "88.00"), Entry(30, 3, amount: "100.00")]));
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var rename = new Renaming(store, new InvoiceSplitter(pdf));
        var initial = rename.Plan(job);
        rename.Execute(job, initial);
        var kept = Assert.Single(initial, item => Path.GetFileName(item.Target) == "88.00.pdf").Target;
        byte[] bytes = File.ReadAllBytes(kept);
        var removed = Assert.Single(initial, item => Path.GetFileName(item.Target) == "100.00.pdf").Target;
        merged = true;
        batch.RetryCloud(job, store.Rows(job.Id).Select(r => r.Id).ToHashSet(), null, default, wholeSource: true);
        Assert.Equal(2, store.Rows(job.Id).Count(row => row.IsQualified));
        Assert.Equal("1, 3", Assert.Single(store.Rows(job.Id), r => r.Fields.InvoiceNumber == PdfFixture.Number(10)).SourcePages);
        var updated = rename.Plan(job);
        rename.Execute(job, updated);
        Assert.False(File.Exists(removed));
        Assert.Equal(bytes, File.ReadAllBytes(kept));
        var rerendered = Assert.Single(updated, op => op.ChangesPath).Target;
        Assert.Equal(2, pdf.Render(File.ReadAllBytes(rerendered), 0).PageCount);
        CheckSheet(store, job, Path.Combine(folder.Root, "已归组.xlsx"), 156.90, 10, 20);

        job = store.GetJob(job.Id);
        store.SaveJob(job with { Settings = job.Settings with { MultiInvoice = MultiInvoiceHandling.ExportOnly } });
        var cleanup = Assert.Single(rename.Plan(job));
        Assert.True(cleanup.Retirement);
        rename.Execute(job, [cleanup]);
        Assert.False(File.Exists(kept));
        Assert.False(File.Exists(rerendered));
        Assert.True(File.Exists(original));
        Assert.Equal(2, store.Rows(job.Id).Count(row => row.IsQualified));
    }


    [Fact]
    public void AWholeScopeArbitrationCanReplaceConflictingObservationsOfOneInvoice()
    {
        using var folder = new TestFolder();
        folder.Write("金额冲突.pdf", PdfFixture.Invoice(pages: 2));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        int request = 0;
        using var api = new Api(input =>
        {
            Assert.Equal(new[] { 1, 2 }, RequestPages(input));
            return Interlocked.Increment(ref request) == 1 ? Invoices([Entry(10, 1), Entry(10, 2, amount: "100.00")]) :
                Invoices([Entry(10, 1, amount: "80.00", additionalPages: [2])]);
        });
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        Assert.True(row.IsQualified);
        Assert.Equal("1, 2", row.SourcePages);
        CheckSheet(store, job, Path.Combine(folder.Root, "金额已核对.xlsx"), 80.00, 10);
        batch.Run(job, null, default);
        Assert.Equal(2, request);
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedWholePageCorrectionUpdatesOneRecordAndPreservesTaskLocalReview(bool manual)
    {
        using var folder = new TestFolder();
        folder.Write("两页整票.pdf", PdfFixture.Invoice(pages: 2));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        bool corrected = false;
        using var api = new Api(request =>
        {
            if (corrected)
            {
                Assert.Equal(new[] { 1 }, RequestPages(request));
                return Invoices([Entry(20, 1, amount: "668.90")]);
            }
            return Invoices([Entry(10, 1, amount: "668.00"), Entry(30, 2, amount: "100.00")]);
        });
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var settings = new JobSettings("", false, false, "", ClassificationSettings.Legacy);
        var job = batch.Run(store.AddJob(folder.Files, settings), null, default).Job;
        var a = Assert.Single(store.Rows(job.Id), row => row.SourcePages == "1");
        var b = Assert.Single(store.Rows(job.Id), row => row.SourcePages == "2");
        if (manual)
            batch.CompleteReview(job, a.Id, a.Fields with { InvoiceNumber = PdfFixture.Number(15), TotalAmount = 660m }, "人工核对", categoryChoice: "餐饮");
        corrected = true;
        batch.RetryCloud(job, new HashSet<long> { a.Id }, null, default);
        var rows = store.Rows(job.Id);
        Assert.Equal(2, rows.Count);
        var after = Assert.Single(rows, row => row.Id == a.Id);
        Assert.Equal(PdfFixture.Number(20), after.Automatic!.Fields.InvoiceNumber);
        Assert.Equal(668.90m, after.Automatic.Fields.TotalAmount);
        Assert.Equal(b.Fields, Assert.Single(rows, row => row.Id == b.Id).Fields);
        Assert.Equal(manual ? PdfFixture.Number(15) : PdfFixture.Number(20), after.Fields.InvoiceNumber);
        if (manual) Assert.Equal("餐饮", after.Category);
        CheckSheet(store, job, Path.Combine(folder.Root, "纠正后.xlsx"), manual ? 760.00 : 768.90, manual ? 15 : 20, 30);

        var other = batch.Run(store.AddJob(folder.Files, settings), null, default).Job;
        Assert.All(store.Rows(other.Id), row => Assert.Null(row.Review));
        CheckSheet(store, other, Path.Combine(folder.Root, "新任务.xlsx"), 768.90, 20, 30);
        batch.Run(job, null, default);
        Assert.Equal(2, api.Requests.Count);
        Assert.Equal(manual ? PdfFixture.Number(15) : PdfFixture.Number(20), store.GetRow(a.Id).Fields.InvoiceNumber);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void RotatedCropFollowsTheInvoiceInClassificationAndDerivedFiles(int angle)
    {
        using var folder = new TestFolder();
        folder.Write("左右两票.png", AsymmetricInvoices());
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        bool rotated = false;
        var seen = new List<(int Rotation, bool Left)>();
        double[] newLeft = angle switch { 90 => [0, 0, 1, .4], 180 => [.6, 0, 1, 1], _ => [0, .6, 1, 1] };
        using var api = new Api(request =>
        {
            var content = request.Body["messages"]![0]!["content"]!.AsArray();
            string prompt = content[0]!["text"]!.GetValue<string>();
            if (!prompt.StartsWith("只分类", StringComparison.Ordinal))
                return Invoices(rotated ? [Entry(20, 1, box: newLeft, amount: "120.00")] :
                    [Entry(10, 1, box: [0, 0, .4, 1], amount: "100.00"), Entry(30, 1, box: [.6, 0, 1, 1])]);
            string url = content[2]!["image_url"]!["url"]!.GetValue<string>();
            byte[] png = Convert.FromBase64String(url[(url.IndexOf(',') + 1)..]);
            bool left = prompt.Contains(PdfFixture.Number(10), StringComparison.Ordinal) ||
                prompt.Contains(PdfFixture.Number(15), StringComparison.Ordinal);
            using var stream = new MemoryStream(png);
            AssertInvoicePixels(stream, left, rotated ? angle : 0);
            seen.Add((rotated ? angle : 0, left));
            return Answer(new { category = left ? "餐饮" : "住宿", items = new[] { left ? "餐费" : "房费" } });
        });
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var initial = store.Rows(job.Id);
        var leftRow = Assert.Single(initial, row => row.Category == "餐饮");
        var rightRow = Assert.Single(initial, row => row.Category == "住宿");
        batch.CompleteReview(job, leftRow.Id, leftRow.Fields with { InvoiceNumber = PdfFixture.Number(15) }, "人工票号");
        var renaming = new Renaming(store, new InvoiceSplitter(pdf));
        var initialPlan = renaming.Plan(job);
        renaming.Execute(job, initialPlan);

        rotated = true;
        batch.Run(job, null, default, forceOcrRow: leftRow.Id, forceOcrRotation: angle);
        var rows = store.Rows(job.Id);
        Assert.Equal(2, rows.Count);
        Assert.Equal(PdfFixture.Number(15), store.GetRow(leftRow.Id).Fields.InvoiceNumber);
        Assert.Equal(PdfFixture.Number(20), store.GetRow(leftRow.Id).Automatic!.Fields.InvoiceNumber);
        Assert.Equal(PdfFixture.Number(30), store.GetRow(rightRow.Id).Fields.InvoiceNumber);
        Assert.All(rows, row => Assert.Equal(angle, Assert.Single(row.Locations!).Rotation));
        Assert.Contains((angle, true), seen);
        Assert.Contains((angle, false), seen);
        var after = renaming.Plan(job);
        renaming.Execute(job, after);
        Assert.All(initialPlan, old => Assert.False(File.Exists(old.Target)));
        foreach (var operation in after)
        {
            using var stream = File.OpenRead(operation.Target);
            AssertInvoicePixels(stream, operation.Id == leftRow.Id, angle);
        }
        CheckSheet(store, job, Path.Combine(folder.Root, "旋转.xlsx"), 168.90, 15, 30);
        int requests = api.Requests.Count;
        batch.Run(job, null, default);
        Assert.Equal(requests, api.Requests.Count);
    }

    [Fact]
    public void OlderCompleteCloudCacheAndHistoricalGuessesAreRefreshedTogether()
    {
        using var folder = new TestFolder();
        byte[] image = AsymmetricInvoices();
        string path = folder.Write("旧任务.png", image);
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        using var api = new Api(_ => Invoices([Entry(20, 1, box: [0, 0, .4, 1], amount: "668.90")]));
        using var http = new HttpClient(api);
        var cloud = Cloud(http, pdf);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: cloud);
        var job = store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy));
        var a = store.AddRow(job.Id, path);
        var b = store.AddRow(job.Id, path);
        InvoiceReading Legacy(int number, decimal amount, double[] box) => new(new(RecognitionState.Cloud, "旧模型", "old-model",
            Cardinality.Single, new(PdfFixture.Number(number), new DateOnly(2026, 12, 1), amount, PdfFixture.Buyer),
            [], [], DuplicateEvidence.AllFields), [new(1, box)]);
        var known = Legacy(10, 668m, [0, 0, .4, 1]);
        var mistake = Legacy(11, 100m, [.6, 0, 1, 1]);
        store.SaveCloud(hash, cloud.Version.Replace("cloud-invoice-3/", "cloud-invoice-2/") + "//normal",
            new([known, mistake], 1, [1], []));
        store.SaveRow(a with { Hash = hash, Automatic = known.Result, Locations = known.Locations, SourceInvoiceCount = 2,
            Validation = ValidationState.Qualified });
        store.SaveRow(b with { Hash = hash, ParentSourceId = a.Id, Automatic = mistake.Result, Locations = mistake.Locations, SourceInvoiceCount = 2,
            Validation = ValidationState.Qualified });
        store.SaveJob(job with { Finished = true });
        batch.CompleteReview(job, a.Id, known.Result.Fields with { InvoiceNumber = PdfFixture.Number(15), TotalAmount = 660m }, "保留人工", categoryChoice: "餐饮");
        batch.Run(job, null, default);
        var row = Assert.Single(store.Rows(job.Id));
        Assert.Equal(a.Id, row.Id);
        Assert.Equal(PdfFixture.Number(20), row.Automatic!.Fields.InvoiceNumber);
        Assert.Equal(PdfFixture.Number(15), row.Fields.InvoiceNumber);
        Assert.Equal("餐饮", row.Category);
        Assert.True(store.GetRow(b.Id).Superseded);
        CheckSheet(store, job, Path.Combine(folder.Root, "保留人工.xlsx"), 660.00, 15);
        batch.Run(job, null, default);
        var another = batch.Run(store.AddJob(folder.Files, job.Settings), null, default).Job;
        CheckSheet(store, another, Path.Combine(folder.Root, "升级缓存.xlsx"), 668.90, 20);
        Assert.Single(api.Requests);
    }


    [Fact]
    public void AmbiguousWholePageCorrectionAsksModelToLinkTheObservations()
    {
        using var folder = new TestFolder();
        folder.Write("同页两票.png", AsymmetricInvoices());
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        bool revised = false;
        string? reference = null;
        bool reviewed = false;
        using var api = new Api(input =>
        {
            if (!revised) return Invoices([Entry(10, 1, amount: "100.00"), Entry(30, 1)]);
            string prompt = input.Body["messages"]![0]!["content"]![0]!["text"]!.GetValue<string>();
            if (!prompt.Contains("请解决新旧票据", StringComparison.Ordinal))
                return Invoices([Entry(20, 1, amount: "120.00"), Entry(30, 1)]);
            reviewed = true;
            return Invoices([new
            {
                invoiceNumber = PdfFixture.Number(20), invoiceDate = "2026-12-01", totalAmount = "120.00",
                buyerTaxId = PdfFixture.Buyer, locations = new[] { new { page = 1 } }, previousReference = reference
            }, Entry(30, 1)]);
        });
        using var http = new HttpClient(api);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf, retries: 1));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", ClassificationSettings.Legacy)), null, default).Job;
        var a = Assert.Single(store.Rows(job.Id), row => row.Fields.InvoiceNumber == PdfFixture.Number(10));
        reference = CloudInvoiceRecognition.ReviewReference(new(a.Automatic!, a.Locations!));
        revised = true;
        batch.RetryCloud(job, new HashSet<long> { a.Id }, null, default);
        Assert.True(reviewed);
        CheckSheet(store, job, Path.Combine(folder.Root, "关联复核.xlsx"), 188.90, 20, 30);
        Assert.Equal(PdfFixture.Number(20), store.GetRow(a.Id).Fields.InvoiceNumber);
    }

    [Fact]
    public void PdfSplitterKeepsIndependentPageTurnsAfterThePdfNativeDirection()
    {
        var pdf = new Pdfium();
        byte[] original = PdfFixture.Invoice(pages: 2, rotation: 90);
        using var output = new MemoryStream();
        new InvoiceSplitter(pdf).Write(original, true, true,
            [new(1, Rotation: 0), new(2, Rotation: 180)], 90, output, default);
        Assert.Equal(90, pdf.Render(output.ToArray(), 0).Rotation);
        Assert.Equal(270, pdf.Render(output.ToArray(), 1).Rotation);
        Assert.Equal(90, pdf.Render(original, 1).Rotation);
    }

    private static byte[] AsymmetricInvoices()
    {
        const int width = 60, height = 40;
        var pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int index = (y * width + x) * 3;
            pixels[index] = (byte)(x < 30 ? 220 : 40);
            pixels[index + 1] = (byte)(y < 20 ? 30 : 180);
            pixels[index + 2] = (byte)(x < 30 ? x < 12 ? 35 : 200 : x < 48 ? 35 : 200);
        }
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb24, null, pixels, width * 3);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void AssertInvoicePixels(Stream png, bool left, int angle)
    {
        var frame = BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var rgb = new FormatConvertedBitmap(frame, PixelFormats.Rgb24, null, 0);
        Assert.Equal(angle is 90 or 270 ? 40 : 24, rgb.PixelWidth);
        Assert.Equal(angle is 90 or 270 ? 24 : 40, rgb.PixelHeight);
        var before = new (byte Green, byte Blue)[] { (30, 35), (30, 200), (180, 35), (180, 200) };
        int[] order = angle switch { 90 => [2, 0, 3, 1], 180 => [3, 2, 1, 0], 270 => [1, 3, 0, 2], _ => [0, 1, 2, 3] };
        for (int i = 0; i < order.Length; i++)
        {
            var pixel = new byte[3];
            int x = i % 2 == 0 ? 3 : rgb.PixelWidth - 4;
            int y = i < 2 ? 3 : rgb.PixelHeight - 4;
            rgb.CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), pixel, 3, 0);
            var expected = before[order[i]];
            Assert.Equal(new byte[] { left ? (byte)220 : (byte)40, expected.Green, expected.Blue }, pixel);
        }
    }


    [Theory]
    [InlineData("same")]
    [InlineData("distinct")]
    public void PendingManualAssociationSurvivesFieldSaveAndReviewUsesOnlyItsPage(string relationship)
    {
        using var folder = new TestFolder();
        string path = folder.Write("两页.pdf", PdfFixture.Invoice(pages: 2));
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        int associationCalls = 0;
        bool resolve = false;
        using var api = new Api(request =>
        {
            var content = request.Body["messages"]![0]!["content"]!.AsArray();
            string prompt = content[0]!["text"]!.GetValue<string>();
            if (!prompt.Contains("人工候选：", StringComparison.Ordinal))
            {
                Assert.Equal(new[] { 1, 2 }, RequestPages(request));
                return Invoices([Entry(10, 1, box: [0, 0, .45, 1], amount: "668.90"),
                    Entry(30, 2, amount: "100.00")]);
            }
            associationCalls++;
            Assert.Equal(new[] { 1 }, RequestPages(request));
            if (!resolve) return new(HttpStatusCode.ServiceUnavailable);
            const string middle = "\n自动候选：";
            int start = prompt.IndexOf("人工候选：", StringComparison.Ordinal) + "人工候选：".Length;
            int end = prompt.IndexOf(middle, start, StringComparison.Ordinal);
            using var manualCandidates = JsonDocument.Parse(prompt[start..end]);
            using var autoCandidates = JsonDocument.Parse(prompt[(end + middle.Length)..]);
            string? m = Assert.Single(manualCandidates.RootElement.EnumerateArray()).GetProperty("Reference").GetString();
            string? a = Assert.Single(autoCandidates.RootElement.EnumerateArray()).GetProperty("Reference").GetString();
            return Answer(new { associations = new[] { new { manualReference = m, automaticReference = a, relationship } } });
        });
        using var http = new HttpClient(api);
        var cloud = Cloud(http, pdf);
        var batch = new Batch(store, new NativeRecognizer(pdf), cloud: cloud);
        var settings = new JobSettings("", false, false, "", ClassificationSettings.Legacy);
        var job = batch.Run(store.AddJob(folder.Files, settings), null, default).Job;
        var first = Assert.Single(store.Rows(job.Id), r => r.SourcePages == "1");
        var pending = store.AddRow(job.Id, path) with
        {
            Hash = first.Hash, ParentSourceId = first.Id, Locations = [new(1, Rotation: 0)],
            Automatic = first.Automatic! with { Fields = first.Fields with { InvoiceNumber = PdfFixture.Number(15) } },
            Review = new(first.Fields with { InvoiceNumber = PdfFixture.Number(16) }, DateTimeOffset.Now, "既有人工复核", first.Hash),
            ManualAssociationPending = true, Validation = ValidationState.Pending, SourceInvoiceCount = 2, SourcePageCount = 2
        };
        store.SaveRow(pending);
        var offline = new Batch(store, new NativeRecognizer(pdf));
        offline.CompleteReview(job, pending.Id, pending.Fields with { InvoiceNumber = PdfFixture.Number(17), TotalAmount = 660m },
            "改字段", categoryChoice: "餐饮");
        Assert.True(store.GetRow(pending.Id).ManualAssociationPending);
        Assert.Equal(PdfFixture.Number(17), store.GetRow(pending.Id).Fields.InvoiceNumber);
        CheckSheet(store, job, Path.Combine(folder.Root, "人工保存后.xlsx"), 768.90, 10, 30);
        Assert.Equal(0, associationCalls);

        var another = batch.Run(store.AddJob(folder.Files, settings), null, default).Job;
        var independent = Assert.Single(store.Rows(another.Id), r => r.SourcePages == "1");
        batch.CompleteReview(another, independent.Id, independent.Fields with { InvoiceNumber = PdfFixture.Number(50), TotalAmount = 650m }, "另一任务");
        batch.CompleteReview(job, pending.Id, store.GetRow(pending.Id).Fields, "尝试关联");
        Assert.Equal(1, associationCalls);
        Assert.True(store.GetRow(pending.Id).ManualAssociationPending);
        Assert.Equal("餐饮", store.GetRow(pending.Id).Category);
        resolve = true;
        batch.Run(job, null, default);
        Assert.Equal(2, associationCalls);
        var resolved = Assert.Single(store.Rows(job.Id), r => r.Fields.InvoiceNumber == PdfFixture.Number(17));
        Assert.True(resolved.IsQualified);
        Assert.Equal("餐饮", resolved.Category);
        if (relationship == "same")
        {
            Assert.Equal(PdfFixture.Number(10), resolved.Automatic!.Fields.InvoiceNumber);
            CheckSheet(store, job, Path.Combine(folder.Root, "已合并.xlsx"), 760.00, 17, 30);
        }
        else
        {
            Assert.Equal(PdfFixture.Number(15), resolved.Automatic!.Fields.InvoiceNumber);
            CheckSheet(store, job, Path.Combine(folder.Root, "分别统计.xlsx"), 1428.90, 10, 30, 17);
        }
        batch.Run(job, null, default);
        batch.Run(another, null, default);
        Assert.Equal(2, associationCalls);
        Assert.Equal(3, api.Requests.Count);
        Assert.Equal(PdfFixture.Number(50), store.GetRow(independent.Id).Fields.InvoiceNumber);
        var cached = store.CachedCloud(first.Hash!, $"{cloud.Version}//normal")!;
        Assert.Equal(new[] { PdfFixture.Number(10), PdfFixture.Number(30) }, cached.Invoices.Select(r => r.Result.Fields.InvoiceNumber));
    }

    [Theory]
    [InlineData("live")]
    [InlineData("cache")]
    [InlineData("offline")]
    [InlineData("local")]
    [InlineData("error")]
    public void HistoricalExportRefreshesOnlyTheLegacySourceOrListsItAsAnException(string mode)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        var parser = new NativeRecognizer(pdf);
        var settings = new JobSettings("", false, false, "", ClassificationSettings.Legacy,
            mode == "local" ? RecognitionMode.LocalOnly : RecognitionMode.Smart);
        var (job, source, old) = AddLegacyJob(folder, store, settings);
        byte[] native = PdfFixture.Invoice(33);
        var unchanged = store.AddRow(job.Id, folder.Write("原生.pdf", native));
        store.SaveRow(unchanged with { Hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(native)),
            Automatic = parser.Recognize(native, default), Validation = ValidationState.Qualified });
        var engine = new Local(RecognitionState.LocalConsensus);
        byte[] localImage = Raster(false);
        var local = store.AddRow(job.Id, folder.Write("本地.png", localImage));
        var localResult = engine.Recognize(localImage, false, null, "local-test/image-1", default) with
            { OcrRulesVersion = LocalInvoiceOcr.RulesVersion };
        store.SaveRow(local with { Hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(localImage)),
            Automatic = localResult, Validation = ValidationState.Qualified });
        byte[] reviewedImage = Raster(false).Concat(new byte[] { 42 }).ToArray();
        var manual = store.AddRow(job.Id, folder.Write("人工.png", reviewedImage));
        var oldManual = CurrentCloud(44, 90m) with { CloudRulesVersion = "cloud-invoice-2" };
        var manualHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(reviewedImage));
        store.SaveRow(manual with { Hash = manualHash, Automatic = oldManual, Validation = ValidationState.Qualified,
            Review = new(oldManual.Fields with { InvoiceNumber = PdfFixture.Number(45), TotalAmount = 50m },
                DateTimeOffset.Now, "旧任务的有效人工决定", manualHash) });
        using var api = new Api(_ => mode == "error" ? new(HttpStatusCode.ServiceUnavailable) :
            Invoices([Entry(20, 1, box: [0, 0, .4, 1], amount: "668.90")]));
        using var http = new HttpClient(api);
        var cloud = mode == "offline" ? null : Cloud(http, pdf);
        if (mode == "cache")
            store.SaveCloud(source.Hash!, $"{cloud!.Version}//normal", new([new(CurrentCloud(20, 668.90m), [new(1, [0, 0, .4, 1], Rotation: 0)])],
                1, [1], []));
        var batch = new Batch(store, parser, engine, cloud);
        string output = Path.Combine(folder.Root, "直接导出.xlsx");
        new ExcelExport(store, batch).Save(job, output);
        bool refreshed = mode is "live" or "cache";
        using var book = new XLWorkbook(output);
        var table = book.Worksheet("合格发票").Table("QualifiedInvoices");
        Assert.Equal((refreshed ? new[] { 3, 20, 33, 45 } : [3, 33, 45]).Select(PdfFixture.Number),
            table.DataRange.RowsUsed().Select(line => line.Cell(1).GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(refreshed ? 809.80 : 140.90, table.TotalsRow().Cell(3).GetDouble(), 2);
        Assert.Equal((mode is "live" or "error") ? 1 : 0, api.Requests.Count);
        Assert.Equal(unchanged.Id, Assert.Single(store.Rows(job.Id), r => r.Automatic?.State == RecognitionState.Native).Id);
        Assert.Equal(refreshed, store.GetRow(old.Id).Superseded);
        Assert.Equal(1, engine.Calls);
        Assert.Equal(50m, store.GetRow(manual.Id).Fields.TotalAmount);
        if (!refreshed)
        {
            Assert.Equal(100m, store.GetRow(old.Id).Fields.TotalAmount);
            Assert.Contains(book.Worksheet("识别异常").Column(6).CellsUsed(),
                cell => cell.GetString() == "旧版云端结果待更新");
        }
    }

    [Fact]
    public void HistoricalRenamePlansAgainstRefreshedAmountsAndOfflinePlansExcludeLegacy()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var pdf = new Pdfium();
        var (job, source, old) = AddLegacyJob(folder, store, new("", false, false, "", ClassificationSettings.Legacy));
        var splitter = new InvoiceSplitter(pdf);
        Assert.Empty(new Renaming(store, splitter).Plan(job));
        using var api = new Api(_ => Invoices([Entry(20, 1, amount: "668.90")]));
        using var http = new HttpClient(api);
        var rename = new Renaming(store, splitter, new Batch(store, new NativeRecognizer(pdf), cloud: Cloud(http, pdf)));
        var operation = Assert.Single(rename.Plan(job));
        Assert.False(operation.Derived);
        Assert.Equal("668.90.png", Path.GetFileName(operation.Target));
        rename.Execute(job, [operation]);
        Assert.True(File.Exists(operation.Target));
        Assert.False(File.Exists(source.CurrentPath));
        Assert.True(store.GetRow(old.Id).Superseded);
        Assert.Single(api.Requests);
    }

    private static (Job Job, InvoiceRow Source, InvoiceRow Old) AddLegacyJob(TestFolder folder, Store store, JobSettings settings)
    {
        byte[] image = AsymmetricInvoices();
        string path = folder.Write("旧任务.png", image);
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image));
        var job = store.AddJob(folder.Files, settings) with { Finished = true };
        var first = store.AddRow(job.Id, path) with
        {
            Hash = hash, Automatic = CurrentCloud(10, 668.90m) with { CloudRulesVersion = "cloud-invoice-2" },
            Locations = [new(1, [0, 0, .4, 1])], SourceInvoiceCount = 2, Validation = ValidationState.Qualified
        };
        var old = store.AddRow(job.Id, path) with
        {
            Hash = hash, ParentSourceId = first.Id, Automatic = CurrentCloud(11, 100m) with { CloudRulesVersion = "cloud-invoice-2" },
            Locations = [new(1, [.6, 0, 1, 1])], SourceInvoiceCount = 2, Validation = ValidationState.Qualified
        };
        store.SaveRow(first);
        store.SaveRow(old);
        store.SaveJob(job);
        return (job, first, old);
    }

    private static Recognition CurrentCloud(int number, decimal amount) => new(RecognitionState.Cloud, "测试云端", "model",
        Cardinality.Single, new(PdfFixture.Number(number), new DateOnly(2026, 12, 1), amount, PdfFixture.Buyer),
        [], [], DuplicateEvidence.AllFields, CloudRulesVersion: CloudInvoiceRecognition.RulesVersion);

    private static int[] RequestPages(Input request) => request.Body["messages"]![0]!["content"]!.AsArray()
        .Where(part => part?["type"]?.GetValue<string>() == "text").Skip(1)
        .Select(part => int.Parse(part!["text"]!.GetValue<string>().Split(' ')[^1])).ToArray();

    private sealed class CountingLocalClassification : ILocalInvoiceOcr, IInvoiceCategoryModel
    {
        public int Calls { get; private set; }
        public string? Version(CancellationToken token) { Calls++; return null; }
        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token) =>
            throw new InvalidOperationException("云端优先不应启动本地识别。");
        public string? ClassificationVersion(CancellationToken token) { Calls++; return null; }
        public CategoryPrediction Classify(byte[] snapshot, bool pdf, ClassificationSettings settings, CategoryEvidence evidence, CancellationToken token) =>
            throw new InvalidOperationException("云端优先不应启动本地分类。");
    }

    private static CloudInvoiceRecognition Cloud(HttpClient http, Pdfium pdf, int concurrency = 2, int retries = 0, int pagesPerRequest = 4) => new(
        new(new CloudModel(BaseUrl: "https://api.example", Model: "vision", Retries: retries, PagesPerRequest: pagesPerRequest, ImageEdge: 800), Concurrency: concurrency),
        new OcrImageReader(pdf, 0), new CloudLlmClient(concurrency, http));

    private static object Entry(int number, int page, string? buyer = PdfFixture.Buyer, string? category = null,
        string[]? items = null, bool missingDate = false, double[]? box = null, string? issue = null,
        string amount = "68.90", int[]? additionalPages = null, string? rawNumber = null) => new
        {
            invoiceNumber = rawNumber ?? PdfFixture.Number(number), invoiceDate = missingDate ? null : "2026-12-01", totalAmount = amount,
            buyerTaxId = buyer, locations = new[] { new { page, box } }.Concat((additionalPages ?? [])
                .Select(index => new { page = index, box = (double[]?)null })).ToArray(), category, items = items ?? [], issue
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
