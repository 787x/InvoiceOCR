using ClosedXML.Excel;
using Invoice.Core;
using Microsoft.Data.Sqlite;

namespace Invoice.Tests;

public sealed class ClassificationReliabilityTests
{
    [Theory]
    [InlineData(ClassificationMode.RulesFirst, "会议茶歇")]
    [InlineData(ClassificationMode.XiaomiOnly, "")]
    public void ModelUsesCustomSemanticsDespiteTheTaxAbbreviation(ClassificationMode mode, string meetingKeyword)
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("meeting.pdf", PdfFixture.Invoice(items: ["*餐饮服务*会议茶歇"]));
        var settings = new ClassificationSettings(true, mode,
        [
            new("餐饮", "日常人员用餐", "餐饮服务、餐费"),
            new("会议费", "为会场来宾提供的饮料和轻食", meetingKeyword),
            new("住宿", "差旅过程中支付给酒店的费用", "住宿服务")
        ]);
        var recognizer = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        var model = new FakeModel { Prediction = new("会议费", "会议茶歇") };
        var batch = new Batch(store, recognizer, model);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", settings)), null, default).Job;
        var row = Assert.Single(store.Rows(job.Id));
        Assert.Equal("会议费", row.Category);
        Assert.Equal(ClassificationSource.Xiaomi, row.CurrentClassification!.Source);
        Assert.Equal(ClassificationSupport.IndependentText, row.CurrentClassification.Support);
        batch.CompleteReview(job, row.Id, row.Fields with { BuyerName = "经复核的购买方" }, "");
        Assert.Equal("会议费", store.GetRow(row.Id).Category);
        batch.Run(job, null, default);
        Assert.Equal("会议费", store.GetRow(row.Id).Category);
        Assert.Equal(1, model.Calls);
        Assert.Equal(0, model.OcrCalls);
        Assert.Equal(1, recognizer.Calls);
    }

    [Fact]
    public void ExclusionsAreSerializedAndChangingThemCannotReuseThePriorPrediction()
    {
        using var folder = new TestFolder();
        using var store = new Store(folder.Database);
        folder.Write("computer.pdf", PdfFixture.Invoice(items: ["*计算机设备*笔记本电脑"]));
        var settings = new ClassificationSettings(true, ClassificationMode.XiaomiOnly,
            [new("办公用品", "日常办公设备及耗材"), new("固定资产", "可持续使用的耐用设备")]);
        var recognizer = new CountingRecognizer(new NativeRecognizer(new Pdfium()));
        var model = new FakeModel { Prediction = new("办公用品", "笔记本电脑") };
        var batch = new Batch(store, recognizer, model);
        var job = batch.Run(store.AddJob(folder.Files, new("", false, false, "", settings)), null, default).Job;
        Assert.Equal("办公用品", Assert.Single(store.Rows(job.Id)).Category);
        Assert.DoesNotContain("ExcludedItems", model.LastPrompt!);

        var changed = settings with
        {
            Categories = [settings.Categories[0] with { ExcludedItems = "笔记本电脑\n显示器 \"Pro\"、<手机>" }, settings.Categories[1]]
        };
        var workflow = new ClassificationWorkflow(store, recognizer, model);
        workflow.Reclassify(job, null, false, changed, null, default);
        var row = Assert.Single(store.Rows(job.Id));
        AssertPending(row, "明确排除");
        using (var json = System.Text.Json.JsonDocument.Parse(CandidateJson(model.LastPrompt!)))
        {
            var entries = json.RootElement;
            Assert.Equal(new[] { "笔记本电脑", "显示器 \"Pro\"", "<手机>" },
                entries[0].GetProperty("ExcludedItems").EnumerateArray().Select(x => x.GetString()));
            Assert.False(entries[1].TryGetProperty("ExcludedItems", out _));
        }
        Assert.Equal(2, model.Calls);
        batch.Run(job, null, default);
        AssertPending(store.GetRow(row.Id), "明确排除");
        Assert.Equal(2, model.Calls);
        model.Prediction = new("固定资产", "笔记本电脑");
        workflow.Reclassify(job, row.Id, false, null, null, default);
        Assert.Equal("固定资产", store.GetRow(row.Id).Category);
        Assert.Equal(1, recognizer.Calls);
        Assert.Equal(0, model.OcrCalls);

        static string CandidateJson(string prompt) => prompt.Split("\n候选（JSON 数据）：", StringSplitOptions.None)[1]
            .Split("\n定位到的原件摘录（JSON 数据）：", StringSplitOptions.None)[0];
    }

    [Fact]
    public async Task OversizedItemListFailsBeforeTheModelStarts()
    {
        var evidence = new CategoryEvidence(Enumerable.Range(1, 25).Select(i => $"采购项目{i}").ToArray(), CompleteItems: true);
        var settings = ClassificationSettings.Defaults;
        var prompt = InvoiceClassification.Prompt(settings, evidence);
        Assert.Contains("采购项目25", prompt);
        using var model = new LlamaOcr(new LocalOcrSettings());
        var result = await model.Classify(new([], 1, 1, 1, 1, 1), settings, evidence, default);
        Assert.Null(result.Category);
        Assert.Contains("过长", result.Failure);
        Assert.False(result.RuntimeFailure);
    }

    [Fact]
    public void MultiItemResponseRequiresAWellFormedCitationList()
    {
        var settings = ClassificationSettings.Defaults;
        Assert.Equal(new[] { "出差用餐", "酒店住宿" }, InvoiceClassification.Parse(
            """{"Category":"其他","Evidence":"出差用餐","ItemEvidence":["出差用餐","酒店住宿"]}""",
            true, settings, 2).ItemEvidence);
        Assert.NotNull(InvoiceClassification.Parse(
            """{"Category":"其他","Evidence":"出差用餐","ItemEvidence":["出差用餐",123]}""",
            true, settings, 2).Failure);
        Assert.NotNull(InvoiceClassification.Parse(
            """{"Category":"其他","Evidence":"出差用餐","ItemEvidence":[],"ItemEvidence":[]}""",
            true, settings, 2).Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScannedPartyNamesAndDetachedRemarksUseReliableRegions(bool stacked)
    {
        const string buyer = "华南采购有限公司";
        const string seller = "悦安酒店管理有限公司";
        const string remark = "仅供内部行政核对";
        const string item = "酒店住宿一晚";
        int sellerX = stacked ? 20 : 250, sellerY = stacked ? 83 : 20;
        OcrBlock[] parties =
        [
            Box("购买方信息", 20, 20, 65), Box("名称：", 39, 40, 28), Box(buyer, 81, 40, 110),
            Box("销售方信息", sellerX, sellerY, 65),
            Box("名称：", sellerX + 19, sellerY + 20, 28),
            Box(seller, sellerX + 19, sellerY + 34, 125),
            Box("备注：", 20, 253, 35), Box(remark, 62, 253, 140)
        ];
        var unknown = Observe(parties, Cardinality.Unknown);
        Assert.Equal(seller, unknown.Seller);
        Assert.Equal(buyer, unknown.Buyer);
        Assert.Contains(remark, unknown.ExcludedText!);
        Assert.Empty(unknown.Items);
        AssertPending(Verify(unknown, seller), "销售方");
        AssertPending(Verify(unknown, buyer), "购买方");
        AssertPending(Verify(unknown with { Buyer = "江苏华南采购有限公司" }, "江苏华安采购有限公司"), "购买方");
        AssertPending(Verify(unknown, remark), "无关区域");
        Assert.Equal(ClassificationSupport.ImageOnly, Verify(unknown, item).CurrentClassification!.Support);

        OcrBlock[] table = [.. parties, Box("项目名称", 30, 150, 60), Box("规格型号", 210, 150, 65),
            Box("合计", 30, 212, 35), Box("价税合计", 30, 230, 55)];
        var items = Observe([.. table, Box(item, 30, 180, 110)]);
        Assert.Equal(new[] { item }, items.Items);
        Assert.Equal(ClassificationSupport.IndependentText, Verify(items, item).CurrentClassification!.Support);
        Assert.Equal(ClassificationSupport.IndependentText,
            Verify(Observe([.. table, Box(seller, 30, 180, 125)]), seller).CurrentClassification!.Support);
        Assert.Equal(ClassificationSupport.IndependentText,
            Verify(Observe([.. table, Box(remark, 30, 180, 140)]), remark).CurrentClassification!.Support);

        var unclear = Observe(parties.Select(b => b.Text == seller ? b with { Score = .65 } : b).ToArray());
        Assert.Null(unclear.Seller);
        Assert.Equal(ClassificationSupport.ImageOnly, Verify(unclear, item).CurrentClassification!.Support);

        var local = Reading(parties, Cardinality.Unknown);
        var native = new Recognition(RecognitionState.Native, "native", "native-v1", Cardinality.Single,
            new(), [], [], ClassificationEvidence: new([], ExcludedText: ["备注：原生记录"], LayoutVersion: CategoryLayout.Version));
        var combined = ClassificationWorkflow.ReadEvidence(native with { State = RecognitionState.LocalConsensus,
            Local = new(null, null, local, [], native) });
        Assert.Equal(seller, combined.Seller);
        Assert.Equal(buyer, combined.Buyer);
        Assert.Contains(remark, combined.ExcludedText!);
        Assert.Contains("备注：原生记录", combined.ExcludedText!);
        AssertPending(Verify(combined, seller), "销售方");
    }

    [Fact]
    public void ScannedNamesCanBeInlineAndDoNotCrossTheConfirmedTaxBoundary()
    {
        var blocks = new[]
        {
            Box("购买方信息", 18, 15, 68), Box("销售方信息", 220, 15, 65),
            Box("名称：业务采购公司", 33, 42, 147),
            Box("纳税人识别号：91300000987654321X", 229, 70, 220),
            Box("名称：票据附注", 237, 94, 137)
        };
        var paddle = Reading(blocks, Cardinality.Unknown) with
        {
            Fields = new(SellerTaxId: PdfFixture.Seller),
            Evidence = [new(nameof(Fields.SellerTaxId), PdfFixture.Seller, [3])]
        };
        var evidence = CategoryLayout.FromOcr(new(null, null, paddle, [], null));
        Assert.Equal("业务采购公司", evidence.Buyer);
        Assert.Null(evidence.Seller);
        paddle = paddle with { Blocks = [.. blocks, Box("名称：悦安酒店有限公司", 237, 44, 160)] };
        evidence = CategoryLayout.FromOcr(new(null, null, paddle, [], null));
        Assert.Equal("悦安酒店有限公司", evidence.Seller);
    }

    private static OcrBlock Box(string text, int x, int y, int width) =>
        new(text, .98, [new(x, y), new(x + width, y), new(x + width, y + 10), new(x, y + 10)]);

    private static OcrReading Reading(OcrBlock[] boxes, Cardinality cardinality) =>
        new("PP-OCRv6", "CPU", new(), cardinality, "", [], boxes, []);

    private static CategoryEvidence Observe(OcrBlock[] boxes, Cardinality cardinality = Cardinality.Single) =>
        CategoryLayout.FromOcr(new(null, null, Reading(boxes, cardinality), [], null));

    private static InvoiceRow Verify(CategoryEvidence evidence, string quote)
    {
        var settings = ClassificationSettings.Defaults;
        InvoiceRow row = new(1, 1, "invoice.png", "invoice.png", "hash", null, null,
            ValidationState.Qualified, "", MoveState.None, ExportState.None, "");
        var prediction = new ClassificationResult("住宿", quote, ClassificationSource.Xiaomi,
            row.Hash!, settings.Fingerprint, InvoiceClassification.Version);
        return row with { Classification = InvoiceClassification.VerifyPrediction(row, settings, evidence, prediction) };
    }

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

        var unverifiedFallback = Classify(PdfFixture.Invoice(11),
            new("其他", InvoiceCategory.LegacyFallbackDescription));
        AssertPending(unverifiedFallback, "重复了兜底类别说明");

        var partial = Classify(PdfFixture.Invoice(8, items: ["餐费", "备注：缺少可靠项目"]), new("住宿", "酒店过夜住宿"));
        Assert.False(partial.Automatic!.ClassificationEvidence!.CompleteItems);
        AssertPending(partial, "未覆盖");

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
            new("出差支出", "代表公司外出办理公务产生的过夜开支和途中用餐"),
            new("其他", "实验室仪器", "检测仪"),
            new("通用采购", "已明确但不属于其他类别", IsFallback: true)
        ]);
        int number = 0;
        AssertPending(Classify(["餐费", "住宿费"], new("餐饮", "餐费")), "未覆盖所有已确认项目");
        AssertPending(Classify(["餐费、住宿费"], new("餐饮", "餐费")), "未覆盖所有已确认项目");
        AssertPending(Classify(["餐费", "住宿费"], new("通用采购", "餐费")), "未覆盖所有已确认项目");
        AssertPending(Classify(["餐费", "住宿费"], new("餐饮", "餐费", ItemEvidence: ["餐费", "酒店"])), "未覆盖所有已确认项目");
        Assert.Equal("出差支出", Classify(["*餐饮服务*餐费", "住宿费"],
            new("出差支出", "*餐饮服务*餐费，住宿费", ItemEvidence: ["住宿费", "*餐饮服务*餐费"])).Category);
        Assert.Equal("通用采购", Classify(["餐费"], new("通用采购", "餐费")).Category);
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
            var legacy = new ClassificationResult("车辆费用", "充电", ClassificationSource.Rule, rows[0].Hash!, "rules-v2", "invoice-category-2");
            store.SaveRow(rows[0] with { Classification = legacy, Export = ExportState.Exported });
            store.CacheClassification("rules-v2", legacy);
            store.SaveRow(rows[1] with
            {
                Classification = new("住宿", null, ClassificationSource.Manual, rows[1].Hash!, "rules-v2", "invoice-category-2"),
                Export = ExportState.Exported
            });
        }
        using (var db = new SqliteConnection($"Data Source={folder.Database};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA user_version=3;";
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
        public string? LastPrompt { get; private set; }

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
            LastPrompt = InvoiceClassification.Prompt(settings, evidence);
            return Prediction;
        }
    }
}
