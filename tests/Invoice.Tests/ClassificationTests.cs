using ClosedXML.Excel;
using Invoice.Core;
using Microsoft.Data.Sqlite;

namespace Invoice.Tests;

public sealed class ClassificationTests
{
    [Theory]
    [InlineData("*食品*酒", "待分类")]
    [InlineData("*食品*茶、*食品*酒", "待分类")]
    [InlineData("*食品*茶\n酒", "待分类")]
    [InlineData("*食品*茶、*食品*酒酿", "食品")]
    [InlineData("*食品*酒酿", "食品")]
    [InlineData("*酒*葡萄酒", "食品")]
    public void ModelExclusionsMatchOnlyWholeItemNames(string item, string expected)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01.pdf", PdfFixture.Invoice(1, items: [item]));
        var config = new ClassificationSettings(true, ClassificationMode.RulesFirst,
            [new("食品", ExcludedItems: "酒")]).Validate();
        var native = new NativeRecognizer(new Pdfium());
        var job = new Batch(store, native).Run(store.AddJob(folder.Files, new("", false, false, "", config)), null, default).Job;
        var row = store.Rows(job.Id).Single() with { SuggestedClassification = new("食品", [item], config.Fingerprint, "test", true) };
        var cloud = new ClassificationWorkflow(store, native).DuringScan(job, row, null,
            File.ReadAllBytes(row.CurrentPath), true, () => { }, default);
        Assert.Equal(expected, cloud.Category);
        var historical = row with { Classification = new("食品", item, ClassificationSource.Cloud,
            row.Hash!, config.Fingerprint, InvoiceClassification.Version, ItemEvidence: [item]) };
        Assert.Equal(expected, ClassificationWorkflow.RevalidateStored(historical, config).Category);

        var local = InvoiceClassification.VerifyPrediction(row, config, new([]),
            new("食品", item, ClassificationSource.Xiaomi, row.Hash!, config.Fingerprint, InvoiceClassification.Version));
        Assert.Equal(expected, local.Category ?? ClassificationSettings.Pending);
        if (local.Category is null) Assert.Contains("明确排除", local.Failure);
    }

    [Fact]
    public void LeadingApostropheKeepsExcelTotalsSeparate()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01.pdf", PdfFixture.Invoice(1, items: ["*食品*茶"]));
        var config = new ClassificationSettings(true, ClassificationMode.RulesFirst,
            [new("'食品", Keywords: "食品"), new("食品")]).Validate();
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", config)), null, default).Job;
        var path = Path.Combine(folder.Root, "report.xlsx");
        new ExcelExport(store).Save(job, path);
        using var book = new XLWorkbook(path);
        var summary = book.Worksheet("分类汇总");
        Assert.Equal("'食品", book.Worksheet("合格发票").Cell("D2").GetString());
        Assert.Equal("'食品", summary.Cell("A2").GetString());
        Assert.Equal("食品", summary.Cell("A3").GetString());
        Assert.Equal(1, summary.Cell("B2").GetDouble());
        Assert.Equal(68.90, summary.Cell("C2").GetDouble(), 2);
        foreach (var cell in summary.Range("B3:C4").Cells()) Assert.Equal(0, cell.GetDouble());
    }

    [Fact]
    public void SingleCharacterTermsMatchWholeItemsAndRespectExclusions()
    {
        var config = new ClassificationSettings(true, ClassificationMode.RulesFirst,
            [new("食品", Keywords: "食品、茶", ExcludedItems: "酒")]).Validate();
        InvoiceCategory? Match(string item) => InvoiceClassification.Match(config, new([item], CompleteItems: true));
        Assert.Null(Match("*食品*酒"));
        Assert.Null(Match("*食品*茶、*食品*酒"));
        Assert.Null(Match("*食品*茶\r\n酒"));
        Assert.Equal("食品", Match("*食品*茶、*食品*茶")?.Name);
        Assert.Equal("食品", Match("茶")?.Name);
        Assert.Null(Match("茶杯"));
        Assert.Equal("食品", Match("*食品*酒酿")?.Name);
    }

    [Fact]
    public void OversizedCategoryRoundTripsAcrossExcelCellsWithoutChangingJob()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01.pdf", PdfFixture.Invoice(1, items: ["*食品*茶"]));
        string name = new string('甲', 32766) + "🍵末尾";
        string quoted = "'" + new string('乙', 32766) + "'尾";
        var config = new ClassificationSettings(true, ClassificationMode.RulesFirst,
            [new(name, Keywords: "食品"), new("超长分类-1"), new(quoted)]).Validate();
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()));
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", config)), null, default).Job;
        var path = Path.Combine(folder.Root, "report.xlsx");
        Assert.Contains("分类名称对照", new ExcelExport(store).Save(job, path));
        using var book = new XLWorkbook(path);
        var map = book.Worksheet("分类名称对照");
        Assert.Equal(name, map.Cell("C2").GetString() + map.Cell("C3").GetString());
        Assert.Equal("超长分类-2", book.Worksheet("合格发票").Cell("D2").GetString());
        Assert.Equal("超长分类-2", book.Worksheet("分类汇总").Cell("A2").GetString());
        Assert.Equal("超长分类-3", map.Cell("A4").GetString());
        Assert.Equal(quoted, map.Cell("C4").GetString() + map.Cell("C5").GetString());
        Assert.Equal(name, store.GetJob(job.Id).Categories.Categories[0].Name);
    }

    [Fact]
    public void LargeClassificationSettingsPreserveEveryCategoryAndTerm()
    {
        var categories = Enumerable.Range(1, 35).Select(i => new InvoiceCategory(
            $"分类{i}\n第二行\n第三行\n第四行" + new string('名', 40), new string('说', 150),
            string.Join("、", Enumerable.Range(1, 100).Select(n => $"项目{n}")),
            ExcludedItems: new string('排', 250))).ToArray();
        var settings = new ClassificationSettings(true, ClassificationMode.RulesFirst, categories);
        Assert.Equal(categories, settings.Validate().Categories);
        Assert.Throws<ArgumentException>(() => (settings with { Categories = [.. categories, categories[0]] }).Validate());
    }

    [Fact]
    public void NativeRulesUseOnlyTheItemRegionAndDoNotTouchEitherEngine()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01.pdf", PdfFixture.Invoice(1, items: ["*餐饮服务*工作餐"], remark: "住宿费"));
        folder.Write("02.pdf", PdfFixture.Invoice(2, items: ["*运输服务*出租车"], buyerName: "餐饮酒店有限公司"));
        folder.Write("03.pdf", PdfFixture.Invoice(3, items: ["*住宿服务*房费"], sellerName: "某文具公司"));
        var models = new Classifier();
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()), models);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(new[] { "餐饮", "交通", "住宿" }, rows.Select(row => row.Category));
        Assert.Equal("某文具公司", rows[2].Automatic?.ClassificationEvidence?.Seller);
        Assert.All(rows, row =>
        {
            Assert.True(row.IsQualified);
            Assert.Equal(RecognitionState.Native, row.Automatic!.State);
            Assert.Equal(ClassificationSource.Rule, row.Classification!.Source);
            Assert.StartsWith("*", row.Classification.Evidence);
        });
        Assert.Equal(0, models.Fingerprints);
        Assert.Equal(0, models.Classifications);
        Assert.Equal(0, models.Reads);
    }

    [Fact]
    public void NativeMixedAndUnrecognizedItemsAndBuyerKeywordsFallThroughToModel()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01.pdf", PdfFixture.Invoice(1, items: ["餐饮服务", "住宿服务"]));
        folder.Write("02.pdf", PdfFixture.Invoice(2, items: ["餐费", "家电"]));
        folder.Write("03.pdf", PdfFixture.Invoice(3, items: ["家电"], buyerName: "餐饮服务有限公司", remark: "住宿服务"));
        folder.Write("04.pdf", PdfFixture.Invoice(4, items: ["餐饮服务及住宿服务"]));
        var models = new Classifier();
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()), models);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        Assert.Equal(4, models.Classifications);
        Assert.Equal(0, models.Reads);
        Assert.All(store.Rows(job.Id), row =>
        {
            Assert.Equal(ClassificationSettings.Pending, row.Category);
            Assert.True(row.IsQualified);
        });
        Assert.Equal(4, new Renaming(store).Plan(job).Count);
    }

    [Fact]
    public void OcrBoxesNeedAConfidentAndBoundedItemRegion()
    {
        OcrBlock Box(string text, int x, int y, int width, double score = .99) =>
            new(text, score, [new(x, y), new(x + width, y), new(x + width, y + 10), new(x, y + 10)]);
        OcrBlock[] blocks =
        [
            Box("名称：餐饮有限公司", 20, 10, 100),
            Box("项目名称", 20, 40, 60), Box("规格型号", 220, 40, 60),
            Box("*住宿服务*房费", 20, 65, 100), Box("68.90", 290, 65, 50),
            Box("合计", 20, 85, 60), Box("价税合计（小写）", 20, 110, 100),
            Box("备注：餐饮服务", 20, 150, 100)
        ];
        CategoryEvidence Read(OcrBlock[] input) => CategoryLayout.FromOcr(
            new(null, null, new("Paddle", "CPU", new(), Cardinality.Single, "", [], input, []), [], null));
        var evidence = Read(blocks);
        Assert.Equal(new[] { "*住宿服务*房费" }, evidence.Items);
        Assert.Equal("住宿", InvoiceClassification.Match(ClassificationSettings.Defaults, evidence)?.Name);
        blocks[3] = blocks[3] with { Score = .70 };
        Assert.Null(InvoiceClassification.Match(ClassificationSettings.Defaults, Read(blocks)));
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("invalid", true)]
    [InlineData("{\"Category\":\"餐饮\",\"Evidence\":\"餐费\",\"Evidence\":\"餐费\"}", true)]
    [InlineData("{\"Category\":\"餐饮\",\"Evidence\":123}", true)]
    [InlineData("{\"Category\":null,\"Evidence\":\"餐费\"}", true)]
    [InlineData("{\"Category\":\"其他\",\"Evidence\":\"餐费\"}", true)]
    [InlineData("{\"Category\":\"餐饮\",\"Evidence\":\"餐费\"}", false)]
    public void InvalidOrIncompleteModelOutputCannotBeAccepted(string raw, bool complete)
    {
        var config = ClassificationSettings.Defaults with { Categories = [new("餐饮")] };
        var result = InvoiceClassification.Parse(raw, complete, config);
        Assert.Null(result.Category);
        Assert.NotNull(result.Failure);
    }

    [Fact]
    public void ConfigurationValidatesNamesAndEscapesSpecialCharacters()
    {
        var defaults = ClassificationSettings.Defaults;
        Assert.Throws<ArgumentException>(() => (defaults with { Categories = [new("待分类 ")] }).Validate());
        Assert.Throws<ArgumentException>(() => (defaults with { Categories = [new("Aa"), new(" ａa ")] }).Validate());
        Assert.Throws<ArgumentException>(() => (defaults with { Categories = [new(" ")] }).Validate());
        const string name = "=a\"*?\n<水>";
        var config = (defaults with { Categories = [new(" " + name + " ", "测试说明\n第二行", "设备")] }).Validate();
        Assert.Equal(name, Assert.Single(config.Categories).Name);
        Assert.Contains("测试说明\\n第二行", InvoiceClassification.Prompt(config, new([])));
        using var schema = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
            InvoiceClassification.Schema(config), System.Text.Json.JsonSerializerOptions.Web));
        var allowed = schema.RootElement.GetProperty("properties").GetProperty("Category").GetProperty("enum");
        Assert.Equal(name, allowed[0].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, allowed[1].ValueKind);
        Assert.Equal(name, InvoiceClassification.Parse(Store.Pack(new { Category = name, Evidence = "设备" }), true, config).Category);
    }

    [Fact]
    public void CacheTracksConfigurationModelAndContentWithoutInvalidatingOcr()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        string source = folder.Write("01.pdf", PdfFixture.Invoice(1, items: ["*专用设备*投影仪"]));
        var config = new ClassificationSettings(true, ClassificationMode.XiaomiOnly, [new("设备", "租赁设备", "投影仪")]);
        var native = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        var model = new Classifier { Prediction = new("设备", "投影仪") };
        var batch = new Batch(store, native, model);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", config)), null, default).Job;
        Assert.Equal("设备", Assert.Single(store.Rows(job.Id)).Category);
        batch.Run(job, null, default);
        Assert.Equal(1, model.Classifications);
        var classifier = new ClassificationWorkflow(store, native, model);
        classifier.Reclassify(job, null, false, config with { Categories = [new("设备", "办公及租赁设备", "投影仪")] }, null, default);
        Assert.Equal(2, model.Classifications);
        Assert.Equal(1, native.Calls);
        model.VersionKey = "mock-2";
        classifier.Reclassify(job, null, false, null, null, default);
        Assert.Equal(3, model.Classifications);
        File.WriteAllBytes(source, PdfFixture.Invoice(2, items: ["*专用设备*投影仪"]));
        batch.Run(job, null, default);
        Assert.Equal(4, model.Classifications);
        Assert.Equal(2, native.Calls);
        Assert.Equal(0, model.Reads);
    }

    [Fact]
    public void TransientFailureIsRetriedAndManualClassificationSurvivesRescanAndConfigurationChanges()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        string file = folder.Write("01.pdf", PdfFixture.Invoice(1, items: ["餐费"]));
        var config = ClassificationSettings.Defaults with { Mode = ClassificationMode.XiaomiOnly };
        var native = new NativeRecognizer(new Pdfium());
        var model = new Classifier { Timeout = true };
        var batch = new Batch(store, native, model);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", config)), null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        Assert.Equal(ClassificationSettings.Pending, row.Category);
        Assert.Contains("timeout", row.Classification!.Failure);
        Assert.True(row.IsQualified);
        model.Timeout = false;
        model.Prediction = new("餐饮", "餐费");
        batch.Run(job, null, default);
        Assert.Equal("餐饮", store.GetRow(row.Id).Category);
        new ExcelExport(store).Save(job, Path.Combine(folder.Root, "report.xlsx"));
        var classifier = new ClassificationWorkflow(store, native, model);
        classifier.SetManual(job, row.Id, "住宿", row.Hash);
        Assert.Equal(ExportState.Outdated, store.GetRow(row.Id).Export);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.False(batch.Run(job, null, cancel.Token).Job.Finished);
        batch.Run(job, null, default);
        batch.Run(job, null, default, forceOcrRow: row.Id);
        classifier.Reclassify(job, null, false, null, null, default);
        Assert.Equal("住宿", store.GetRow(row.Id).Category);
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            batch.Run(job, null, default);
            Assert.Equal(ClassificationSettings.Pending, store.GetRow(row.Id).Category);
        }
        batch.Run(job, null, default);
        Assert.Equal("住宿", store.GetRow(row.Id).Category);
        Assert.Equal(2, model.Classifications);
        var reduced = config with { Categories = [new("餐饮")] };
        store.SavePreferences(new(Classification: reduced));
        using var reopened = new Store(folder.Database);
        Assert.Equal("住宿", reopened.GetRow(row.Id).Category);
        Assert.Contains("住宿", reopened.GetJob(job.Id).Categories.Choices);
        Assert.DoesNotContain("住宿", reopened.ReadPreferences().Classification!.Choices);
        classifier.Reclassify(job, null, false, reduced, null, default);
        var invalid = store.GetRow(row.Id);
        Assert.Equal(ClassificationSettings.Pending, invalid.Category);
        Assert.Equal("住宿", invalid.Classification!.Category);
        Assert.True(invalid.Classification.NeedsSelection);
        classifier.Reclassify(job, row.Id, true, null, null, default);
        Assert.Equal("餐饮", store.GetRow(row.Id).Category);
        classifier.SetManual(job, row.Id, "餐饮", row.Hash);
        File.WriteAllBytes(file, PdfFixture.Invoice(2, items: ["餐费"]));
        batch.Run(job, null, default);
        Assert.Equal(ClassificationSource.Xiaomi, store.GetRow(row.Id).Classification!.Source);
    }

    [Fact]
    public void LegacyDatabaseCanOpenExportAndAssignCategoriesWithoutRerunningOcr()
    {
        using var folder = new TestFolder();
        folder.Write("01.pdf", PdfFixture.Invoice());
        Job job;
        long rowId;
        var native = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        using (var store = new Store(folder.Database))
        {
            job = new Batch(store, native).Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
            rowId = Assert.Single(store.Rows(job.Id)).Id;
        }
        using (var db = new SqliteConnection($"Data Source={folder.Database};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                DROP TABLE classification_cache;
                UPDATE jobs SET data=json_remove(data,'$.Settings.Classification');
                UPDATE rows SET data=json_remove(data,'$.Classification','$.Automatic.ClassificationEvidence');
                UPDATE cache SET data=json_remove(data,'$.ClassificationEvidence');
                PRAGMA user_version=1;
                """;
            command.ExecuteNonQuery();
        }
        using var upgraded = new Store(folder.Database);
        Assert.False(upgraded.GetJob(job.Id).Categories.Enabled);
        var row = upgraded.GetRow(rowId);
        Assert.True(row.IsQualified);
        Assert.Equal(ClassificationSettings.Pending, row.Category);
        new ClassificationWorkflow(upgraded, native).SetManual(job, row.Id, "办公用品", row.Hash);
        Assert.Equal("办公用品", upgraded.GetRow(row.Id).Category);
        new ExcelExport(upgraded).Save(job, Path.Combine(folder.Root, "legacy.xlsx"));
        Assert.Equal(1, native.Calls);
    }

    [Fact]
    public void WorkbookTotalsReadBackAndRecalculateFromTheQualifiedTable()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        const string special = "=a\"*?\n物流";
        var config = new ClassificationSettings(false, ClassificationMode.RulesFirst,
            [new(special), new(">1"), new("零")]);
        var native = new NativeRecognizer(new Pdfium());
        var first = PdfFixture.Invoice(1);
        folder.Write("01.pdf", first);
        folder.Write("02.pdf", PdfFixture.Invoice(2, total: "-10.00", net: "-9.00", tax: "-1.00"));
        folder.Write("03.pdf", PdfFixture.Invoice(3, total: "120.00", net: "100.00", tax: "20.00"));
        folder.Write("04.pdf", PdfFixture.Invoice(4, total: "0.00", net: "0.00", tax: "0.00"));
        folder.Write("05.pdf", first);
        folder.Write("06.pdf", PdfFixture.Invoice(6, buyer: PdfFixture.Buyer[..^1]));
        var batch = new Batch(store, native);
        var job = batch.Run(store.AddJob(folder.Files, new(PdfFixture.Buyer, false, false, "", config)), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(4, rows.Count(row => row.IsQualified));
        Assert.Single(rows, row => row.Validation == ValidationState.DuplicateFile);
        Assert.Single(rows, row => row.Validation == ValidationState.TaxMismatch);
        var classifier = new ClassificationWorkflow(store, native);
        foreach (var (index, name) in new[] { (0, special), (1, special), (2, ">1") })
            classifier.SetManual(job, rows[index].Id, name, rows[index].Hash);
        string output = Path.Combine(folder.Root, "summary.xlsx");
        new ExcelExport(store).Save(job, output);
        using var book = new XLWorkbook(output);
        var main = book.Worksheet("合格发票");
        var summary = book.Worksheet("分类汇总");
        var table = main.Table("QualifiedInvoices");
        Assert.Equal(4, table.DataRange.RowCount());
        Assert.True(table.ShowAutoFilter);
        Assert.Equal(5, table.AutoFilter.Range.LastRow().RowNumber());
        Assert.Equal("总金额", table.TotalsRow().Cell(1).GetString());
        Assert.Equal("分类", main.Cell("D1").GetString());
        Assert.Equal(new[] { XLDataType.Text, XLDataType.DateTime, XLDataType.Number, XLDataType.Text },
            Enumerable.Range(1, 4).Select(i => main.Cell(2, i).DataType));
        Assert.Equal(special, main.Cell("D2").GetString());
        Assert.False(main.Cell("D2").HasFormula);
        Assert.True(main.Cell("D2").HasDataValidation);
        Assert.Equal(178.90, summary.Cell("C6").CachedValue.GetNumber(), precision: 2);
        AssertTotals((2, 58.90m), (1, 120m), (0, 0m), (1, 0m), (4, 178.90m));
        main.Cell("D2").Value = ">1";
        main.Cell("C2").Value = 10.25m;
        main.Cell("D3").Value = "未知";
        AssertTotals((0, 0m), (2, 130.25m), (0, 0m), (2, -10m), (4, 120.25m));
        table.AppendData(new[] { new object[] { PdfFixture.Number(99), new DateTime(2026, 12, 1), 17.75m, special } });
        Assert.Equal(5, table.DataRange.RowCount());
        AssertTotals((1, 17.75m), (2, 130.25m), (0, 0m), (2, -10m), (5, 138m));
        foreach (var cell in table.Field(3).DataCells) cell.Value = ClassificationSettings.Pending;
        AssertTotals((0, 0m), (0, 0m), (0, 0m), (5, 138m), (5, 138m));

        void AssertTotals(params (int Count, decimal Amount)[] expected)
        {
            book.RecalculateAllFormulas();
            Assert.Equal(expected, Enumerable.Range(2, expected.Length)
                .Select(i => (summary.Cell(i, 2).GetValue<int>(), summary.Cell(i, 3).GetValue<decimal>())));
            Assert.Equal(expected[^1].Amount, table.TotalsRow().Cell(3).GetValue<decimal>());
        }
    }

    [Fact]
    public void EmptyWorkbookAndConcurrentClassificationDoNotPublishAnOldSnapshot()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var native = new NativeRecognizer(new Pdfium());
        var batch = new Batch(store, native);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
        string output = Path.Combine(folder.Root, "empty.xlsx");
        var export = new ExcelExport(store);
        export.Save(job, output);
        using (var book = new XLWorkbook(output))
        {
            book.RecalculateAllFormulas();
            var sheet = book.Worksheet("分类汇总");
            Assert.All(sheet.Range("B2:C11").Cells(), cell => Assert.Equal(0m, cell.GetValue<decimal>()));
        }
        folder.Write("01.pdf", PdfFixture.Invoice());
        batch.Run(job, null, default);
        var row = Assert.Single(store.Rows(job.Id));
        var classifier = new ClassificationWorkflow(store, native);
        string concurrent = Path.Combine(folder.Root, "concurrent.xlsx");
        Assert.Throws<IOException>(() => export.Save(job, concurrent, () => classifier.SetManual(job, row.Id, "办公用品", row.Hash)));
        Assert.False(File.Exists(concurrent));
        Assert.Equal("办公用品", store.GetRow(row.Id).Category);
        Assert.NotEqual(ExportState.Exported, store.GetRow(row.Id).Export);
    }

    private sealed class Classifier : ILocalInvoiceOcr, IInvoiceCategoryModel
    {
        public int Reads { get; private set; }
        public int Fingerprints { get; private set; }
        public int Classifications { get; private set; }
        public string VersionKey { get; set; } = "mock-1";
        public CategoryPrediction Prediction { get; set; } = new(null, null);
        public bool Timeout { get; set; }
        public string? Version(CancellationToken token) => null;
        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token)
        {
            Reads++;
            return native!;
        }
        public string ClassificationVersion(CancellationToken token)
        {
            Fingerprints++;
            return VersionKey;
        }
        public CategoryPrediction Classify(byte[] snapshot, bool pdf, ClassificationSettings settings, CategoryEvidence evidence, CancellationToken token)
        {
            Classifications++;
            if (Timeout) throw new TimeoutException("timeout");
            return Prediction;
        }
    }
}
