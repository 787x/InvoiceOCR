using ClosedXML.Excel;
using Invoice.Core;
using Microsoft.Data.Sqlite;

namespace Invoice.Tests;

public sealed class ClassificationReliabilityTests
{
    [Fact]
    public void NativeRulesRequireAnExactItemOrTaxAbbreviation()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var samples = new (string Item, string? Category)[]
        {
            ("手机充电器", null), ("充电宝", null), ("柴油发电机", null), ("客房家具", null),
            ("软件开发书籍", null), ("饮品包装设备", null),
            ("*餐饮服务*餐费", "餐饮"), ("*餐饮服务*工作餐", "餐饮"),
            ("*住宿服务*住宿费", "住宿"), ("*运输服务*出租车", "交通"),
            ("*电力服务*新能源汽车充电服务", "车辆费用"),
            ("*信息技术服务*数据处理", "技术服务"),
            ("*专用耗材*记录纸", "实验耗材"), ("专用耗材打印机", null),
            ("*餐饮服务*住宿费", null), ("*餐饮服务*餐费、家具", null),
            ("*通信服务*手机充电器", null), ("*专用耗材*普通打印纸", null)
        };
        var config = ClassificationSettings.Defaults;
        config = config with
        {
            Categories = [.. config.Categories, new("实验耗材", Keywords: "专用耗材、记录纸", ExcludedItems: "普通打印纸")]
        };
        for (int i = 0; i < samples.Length; i++)
            folder.Write($"{i:D2}.pdf", PdfFixture.Invoice(i + 100, items: [samples[i].Item]));
        var model = new FakeModel();
        var batch = new Batch(store, new NativeRecognizer(new Pdfium()), model);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", config)), null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(samples.Select(x => x.Category ?? ClassificationSettings.Pending), rows.Select(row => row.Category));
        Assert.All(rows.Where(r => r.Category != ClassificationSettings.Pending),
            row => Assert.Equal(ClassificationSource.Rule, row.CurrentClassification!.Source));
        Assert.All(rows, row => Assert.True(row.IsQualified));
        Assert.Equal(samples.Count(s => s.Category is null), model.Calls);
        Assert.Equal(model.Calls, model.Fingerprints);
        Assert.Equal(0, model.OcrCalls);
    }

    [Fact]
    public void CompletePartialAndEmptyObservationsHaveDifferentModelDecisions()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var config = ClassificationSettings.Defaults with { Mode = ClassificationMode.XiaomiOnly };
        var model = new FakeModel();
        var native = new NativeRecognizer(new Pdfium());

        var good = Classify(PdfFixture.Invoice(1, items: ["*餐饮服务*餐费"]), new("餐饮", "餐费"));
        Assert.Equal("餐饮", good.Category);
        Assert.Equal(ClassificationSupport.IndependentText, good.CurrentClassification!.Support);
        Assert.Contains("已有独立原文支持", good.CategoryDetail);

        var different = Classify(PdfFixture.Invoice(2, items: ["*餐饮服务*餐费"]), new("餐饮", "商务宴席"));
        AssertPending(different, "不符");
        var buyer = Classify(PdfFixture.Invoice(3, buyerName: "餐饮百货采购公司"), new("餐饮", "餐饮百货采购公司"));
        AssertPending(buyer, "购买方");
        var remark = Classify(PdfFixture.Invoice(4, remark: "住宿服务说明"), new("住宿", "住宿服务说明"));
        AssertPending(remark, "无关区域");
        var seller = Classify(PdfFixture.Invoice(5, sellerName: "餐饮连锁有限公司"), new("餐饮", "餐饮连锁有限公司"));
        AssertPending(seller, "销售方");

        int priorCalls = model.Calls;
        var empty = Classify(PdfFixture.Invoice(6, items: [], sellerName: "餐饮连锁有限公司"), new("餐饮", "餐饮连锁有限公司"));
        AssertPending(empty, "项目栏为空");
        Assert.Equal(priorCalls, model.Calls);
        Assert.True(empty.Automatic!.ClassificationEvidence!.ConfirmedEmpty);

        var visual = Classify(PdfFixture.Invoice(7), new("住宿", "酒店过夜住宿"));
        Assert.Equal("住宿", visual.Category);
        Assert.Equal(ClassificationSupport.ImageOnly, visual.CurrentClassification!.Support);
        Assert.Contains("引用尚未独立核实", visual.CategoryDetail);
        Assert.False(visual.Automatic!.ClassificationEvidence!.ConfirmedEmpty);

        var partial = Classify(PdfFixture.Invoice(8, items: ["餐费", "备注：缺少可靠项目"]), new("住宿", "酒店过夜住宿"));
        Assert.False(partial.Automatic!.ClassificationEvidence!.CompleteItems);
        AssertPending(partial, "冲突");

        var graphic = Classify(PdfFixture.Invoice(9, items: [], imageInItemRegion: true), new("住宿", "酒店过夜住宿"));
        Assert.False(graphic.Automatic!.ClassificationEvidence!.ConfirmedEmpty);
        Assert.Equal("住宿", graphic.Category);
        Assert.Equal(ClassificationSupport.ImageOnly, graphic.CurrentClassification!.Support);

        var excluded = Classify(PdfFixture.Invoice(10, items: ["*通信服务*手机充电器"]), new("通讯费", "手机充电器"));
        AssertPending(excluded, "明确排除");

        InvoiceRow Classify(byte[] bytes, CategoryPrediction prediction)
        {
            var path = Directory.CreateDirectory(Path.Combine(folder.Files, Guid.NewGuid().ToString("N"))).FullName;
            File.WriteAllBytes(Path.Combine(path, "invoice.pdf"), bytes);
            model.Prediction = prediction;
            var job = store.AddJob(path, new("", false, false, "", config));
            return Assert.Single(store.Rows(new Batch(store, native, model).Run(job, null, default).Job.Id));
        }
    }

    [Fact]
    public void MixedItemsRequireCoverageAndFallbackIsAConfiguredRole()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        var model = new FakeModel();
        var native = new NativeRecognizer(new Pdfium());
        var config = new ClassificationSettings(true, ClassificationMode.XiaomiOnly,
        [
            new("餐饮", Keywords: "餐费"), new("住宿", Keywords: "住宿费"),
            new("出差支出", "餐费、住宿费"),
            new("其他", "实验室仪器", "检测仪"),
            new("通用采购", "已明确但不属于其他类别", IsFallback: true)
        ]);
        int number = 0;
        AssertPending(Classify(["餐费", "住宿费"], new("餐饮", "餐费")), "无法覆盖所有项目");
        AssertPending(Classify(["餐费、住宿费"], new("餐饮", "餐费")), "无法覆盖所有项目");
        AssertPending(Classify(["餐费", "住宿费"], new("通用采购", "餐费")), "无法覆盖所有项目");
        Assert.Equal("出差支出", Classify(["餐费", "住宿费"], new("出差支出", "住宿费")).Category);
        Assert.Equal("其他", Classify(["检测仪"], new("其他", "检测仪")).Category);
        Assert.Equal("通用采购", Classify(["木制衣架"], new("通用采购", "木制衣架")).Category);
        AssertPending(Classify([], new("通用采购", "测试销售方")), "项目栏为空");
        Assert.True(new InvoiceCategory("改名的兜底类别", InvoiceCategory.LegacyFallbackDescription).Fallback);
        Assert.False(new InvoiceCategory("其他", "实验室仪器").Fallback);

        InvoiceRow Classify(string[] items, CategoryPrediction prediction)
        {
            var path = Directory.CreateDirectory(Path.Combine(folder.Files, Guid.NewGuid().ToString("N"))).FullName;
            File.WriteAllBytes(Path.Combine(path, "invoice.pdf"), PdfFixture.Invoice(++number, items: items));
            model.Prediction = prediction;
            var job = store.AddJob(path, new("", false, false, "", config));
            return Assert.Single(store.Rows(new Batch(store, native, model).Run(job, null, default).Job.Id));
        }
    }

    [Fact]
    public void DisablingAutomationRetainsResultsAndAllowsExplicitClassification()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("01.pdf", PdfFixture.Invoice(1, items: ["餐费"]));
        folder.Write("02.pdf", PdfFixture.Invoice(2, items: ["餐费"]));
        var native = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        var model = new FakeModel { Prediction = new("餐饮", "餐费") };
        var batch = new Batch(store, native, model);
        var workflow = new ClassificationWorkflow(store, native, model);
        var config = ClassificationSettings.Defaults with { Mode = ClassificationMode.XiaomiOnly };
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", config)), null, default).Job;
        var rows = store.Rows(job.Id);
        workflow.SetManual(job, rows[1].Id, "住宿", rows[1].Hash);
        new ExcelExport(store).Save(job, Path.Combine(folder.Root, "before.xlsx"));

        var disabled = config with { Enabled = false };
        workflow.Reclassify(job, null, true, disabled, null, default);
        Assert.False(store.GetJob(job.Id).Categories.Enabled);
        Assert.All(store.Rows(job.Id), row => Assert.Equal(ExportState.Exported, row.Export));
        Assert.Equal(new[] { "餐饮", "住宿" }, store.Rows(job.Id).Select(row => row.Category));
        Assert.Equal(2, model.Calls);
        using var pause = new CancellationTokenSource();
        pause.Cancel();
        Assert.False(batch.Run(job, null, pause.Token).Job.Finished);
        batch.Run(job, null, default);
        Assert.Equal(new[] { "餐饮", "住宿" }, store.Rows(job.Id).Select(row => row.Category));
        Assert.Equal(2, model.Calls);
        Assert.Equal(2, model.Fingerprints);

        workflow.Reclassify(job, rows[0].Id, false, null, null, default);
        workflow.Reclassify(job, null, false, null, null, default);
        Assert.Equal(4, model.Calls);
        Assert.False(store.GetJob(job.Id).Categories.Enabled);
        Assert.Equal("住宿", store.GetRow(rows[1].Id).Category);

        workflow.Reclassify(job, null, true, disabled with { Categories = [new("餐饮", "餐费"), new("住宿")] }, null, default);
        AssertPending(store.GetRow(rows[0].Id), "条件已变更");
        Assert.Equal("住宿", store.GetRow(rows[1].Id).Category);
        Assert.Equal(4, model.Calls);
        workflow.Reclassify(job, null, false, config, null, default);
        Assert.True(store.GetJob(job.Id).Categories.Enabled);
        Assert.Equal("餐饮", store.GetRow(rows[0].Id).Category);
        Assert.Equal(4, model.Calls);
        Assert.Equal(2, native.Calls);
    }

    [Fact]
    public void ReviewAndCacheValidateTheSamePredictionAgainstTheCurrentBuyer()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        const string buyerName = "悦安酒店业务有限公司";
        folder.Write("01.pdf", PdfFixture.Invoice(buyerName: ""));
        var native = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        var model = new FakeModel { Prediction = new("住宿", buyerName) };
        var batch = new Batch(store, native, model);
        var config = ClassificationSettings.Defaults with { Mode = ClassificationMode.XiaomiOnly };
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", config)), null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        Assert.True(string.IsNullOrWhiteSpace(row.Fields.BuyerName));
        Assert.Equal("住宿", row.Category);
        Assert.Equal(ClassificationSupport.ImageOnly, row.Classification!.Support);
        batch.Run(job, null, default);
        Assert.Equal(1, model.Calls);
        batch.CompleteReview(job, row.Id, row.Fields with { InvoiceDate = new DateOnly(2026, 12, 2) }, "");
        Assert.Equal("住宿", store.GetRow(row.Id).Category);
        var withoutComponents = store.GetRow(row.Id).Fields with { NetAmount = null, TaxAmount = null, TotalAmount = 70m };
        batch.CompleteReview(job, row.Id, withoutComponents, "");
        Assert.Equal("住宿", store.GetRow(row.Id).Category);
        new ExcelExport(store).Save(job, Path.Combine(folder.Root, "before-review.xlsx"));

        batch.CompleteReview(job, row.Id, withoutComponents with { BuyerName = buyerName }, "");
        AssertPending(store.GetRow(row.Id), "购买方");
        Assert.True(store.GetRow(row.Id).IsQualified);
        Assert.Equal(ExportState.Outdated, store.GetRow(row.Id).Export);
        batch.Run(job, null, default);
        AssertPending(store.GetRow(row.Id), "购买方");
        Assert.Equal(1, model.Calls);
        Assert.Equal(1, native.Calls);
        Assert.Equal(0, model.OcrCalls);
        Assert.Single(new Renaming(store).Plan(job));
        string after = Path.Combine(folder.Root, "after-review.xlsx");
        new ExcelExport(store).Save(job, after);
        using (var book = new XLWorkbook(after))
        {
            Assert.Equal("待分类", book.Worksheet("合格发票").Cell("D2").GetString());
            var summary = book.Worksheet("分类汇总");
            Assert.Equal(0m, summary.Cell("C4").GetValue<decimal>());
            Assert.Equal(70m, summary.Cell("C10").GetValue<decimal>());
        }

        batch.CompleteReview(job, row.Id, withoutComponents with { BuyerName = buyerName }, "", categoryChoice: "住宿");
        batch.Run(job, null, default);
        new ClassificationWorkflow(store, native, model).Reclassify(job, null, false, null, null, default);
        Assert.Equal("住宿", store.GetRow(row.Id).Category);
        Assert.Equal(ClassificationSource.Manual, store.GetRow(row.Id).Classification!.Source);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public void OldAutomaticResultsArePendingOnOpenAndTheirCacheIsNotReused()
    {
        using var folder = new TestFolder();
        folder.Write("01.pdf", PdfFixture.Invoice(1, items: ["手机充电器"]));
        folder.Write("02.pdf", PdfFixture.Invoice(2));
        var native = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        long firstId, secondId, jobId;
        using (var store = new Store(folder.Database))
        {
            var job = new Batch(store, native).Run(store.AddJob(folder.Files, new("", false, false, "")), null, default).Job;
            jobId = job.Id;
            var rows = store.Rows(job.Id);
            firstId = rows[0].Id;
            secondId = rows[1].Id;
            var legacy = new ClassificationResult("车辆费用", "充电", ClassificationSource.Rule, rows[0].Hash!, "rules-v1", "invoice-category-1");
            store.SaveRow(rows[0] with { Classification = legacy, Export = ExportState.Exported });
            store.CacheClassification("rules-v1", legacy);
            store.SaveRow(rows[1] with
            {
                Classification = new("住宿", null, ClassificationSource.Manual, rows[1].Hash!, "rules-v1", "invoice-category-1"),
                Export = ExportState.Exported
            });
        }
        using (var db = new SqliteConnection($"Data Source={folder.Database};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA user_version=2;";
            command.ExecuteNonQuery();
        }
        using var upgraded = new Store(folder.Database);
        AssertPending(upgraded.GetRow(firstId), "此前的自动分类");
        Assert.Equal("住宿", upgraded.GetRow(secondId).Category);
        Assert.All(upgraded.Rows(jobId), row => Assert.Equal(ExportState.Outdated, row.Export));
        Assert.Equal(2, native.Calls);
        string result = Path.Combine(folder.Root, "migrated.xlsx");
        var jobAfterUpgrade = upgraded.GetJob(jobId);
        new ExcelExport(upgraded).Save(jobAfterUpgrade, result);
        using (var book = new XLWorkbook(result))
            Assert.Equal("待分类", book.Worksheet("合格发票").Cell("D2").GetString());
        var model = new FakeModel();
        new Batch(upgraded, native, model).Run(jobAfterUpgrade, null, default);
        Assert.Equal(ClassificationSettings.Pending, upgraded.GetRow(firstId).Category);
        Assert.Equal(2, native.Calls);
        Assert.Equal(1, model.Calls);
    }

    private static void AssertPending(InvoiceRow row, string reason)
    {
        Assert.True(row.IsQualified);
        Assert.Equal(ClassificationSettings.Pending, row.Category);
        Assert.Equal(ClassificationSource.Unclassified, row.CurrentClassification!.Source);
        Assert.Equal(ClassificationSupport.None, row.CurrentClassification.Support);
        Assert.Contains(reason, row.CategoryDetail);
    }

    private sealed class FakeModel : ILocalInvoiceOcr, IInvoiceCategoryModel
    {
        public CategoryPrediction Prediction { get; set; } = new(null, null);
        public int Calls { get; private set; }
        public int OcrCalls { get; private set; }
        public int Fingerprints { get; private set; }

        public string? Version(CancellationToken token) => null;
        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token)
        {
            OcrCalls++;
            return native!;
        }

        public string ClassificationVersion(CancellationToken token)
        {
            Fingerprints++;
            return "fake-model";
        }

        public CategoryPrediction Classify(byte[] snapshot, bool pdf, ClassificationSettings settings, CategoryEvidence evidence, CancellationToken token)
        {
            Calls++;
            return Prediction;
        }
    }
}
