using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Invoice.App;
using Invoice.Core;
using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libwebp;
using DesktopApp = Invoice.App.App;
using PixelFormats = System.Windows.Media.PixelFormats;

namespace Invoice.Tests;

[CollectionDefinition("WPF preview", DisableParallelization = true)]
public sealed class PreviewCollection { }

[Collection("WPF preview")]
public sealed class WpfWorkflowTests
{
    [InteractiveWindows]
    public async Task WindowRemainsResponsiveAndCanPauseResumePreviewReviewAndRename()
    {
        using var temp = new TestFolder();
        temp.Write("0000-正常.pdf", PdfFixture.Invoice(items: ["*餐饮服务*餐费"]));
        temp.Write("0001-需要复核.pdf", PdfFixture.Invoice(124, missingDate: true));
        temp.Write("0002-图片.webp", Convert.FromBase64String("UklGRh4AAABXRUJQVlA4TBEAAAAvD8ACAAdQrXqUrP+BiOh/AAA="));
        for (int i = 0; i < 500; i++) temp.Write($"item-{i:D4}.png", [(byte)i]);
        var historyFolder = Directory.CreateDirectory(Path.Combine(temp.Root, "历史任务")).FullName;
        using (var store = new Store(temp.Database))
        {
            store.SavePreferences(new(BuyerTaxId: PdfFixture.Seller, Recursive: true));
            var historical = store.AddJob(historyFolder, new(PdfFixture.Buyer, false, false, ""));
            store.SaveJob(historical with { Finished = true });
        }
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                var app = new DesktopApp();
                app.InitializeComponent();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                CodecManager.Configure(codecs => codecs.UseLibwebp());
                var window = new MainWindow(temp.Database) { Width = 1100, Height = 730 };
                app.MainWindow = window;
                try
                {
                    window.Show();
                    var vm = (WorkspaceView)window.DataContext;
                    await WaitFor(() => vm.Idle);
                    Assert.Equal(historyFolder, ((TextBox)window.FindName("Folder")).Text);
                    Assert.Equal(PdfFixture.Buyer, ((TextBox)window.FindName("TaxId")).Text);
                    Assert.False(((CheckBox)window.FindName("Recursive")).IsChecked);
                    Assert.Contains(Children<Button>(window), button =>
                        Equals(button.Content, "导出 Excel…") && button.IsVisible && button.IsEnabled);
                    var saveTaxes = InDialog(app, "软件设置", dialog =>
                    {
                        var input = Children<TextBox>(dialog).Single(box =>
                            System.Windows.Automation.AutomationProperties.GetName(box).StartsWith("常用购买方税号"));
                        input.Text = $"{PdfFixture.Seller}\n{PdfFixture.Buyer}";
                        Click(dialog, "保存设置");
                    });
                    Click(window, "设置");
                    await saveTaxes;
                    await WaitFor(() => vm.Idle);
                    var configureCloud = InDialog(app, "软件设置", async settings =>
                    {
                        var editor = InDialog(app, "云端模型", dialog =>
                        {
                            Children<ComboBox>(dialog).Single(box =>
                                System.Windows.Automation.AutomationProperties.GetName(box) == "填入模型预设").SelectedIndex = 2;
                            Assert.Contains(Children<TextBox>(dialog), box => box.Text == "deepseek-flash");
                            Assert.Contains(Children<Button>(dialog), button => Equals(button.Content, "测试图片识别…"));
                            Click(dialog, "保存模型");
                        });
                        Click(settings, "设置云端模型…");
                        await editor;
                        settings.Close();
                    });
                    Click(window, "设置");
                    await configureCloud;
                    await WaitFor(() => vm.Idle);
                    var saveCategories = InDialog(app, "软件设置", async settings =>
                    {
                        var editor = InDialog(app, "发票分类设置", dialog =>
                        {
                            Click(dialog, "新增");
                            Children<TextBox>(dialog).Single(box =>
                                System.Windows.Automation.AutomationProperties.GetName(box) == "名称").Text = "项目报销";
                            Click(dialog, "上移");
                            Click(dialog, "保存分类设置");
                        });
                        Click(settings, "发票分类设置…");
                        await editor;
                        Click(settings, "保存设置");
                    });
                    Click(window, "设置");
                    await saveCategories;
                    await WaitFor(() => vm.Idle);
                    using (var store = new Store(temp.Database))
                        Assert.Equal($"{PdfFixture.Buyer}, {PdfFixture.Seller}", store.ReadPreferences().SavedBuyerTaxIds);
                    SetText(window, "Folder", temp.Files);
                    SetText(window, "TaxId", "");
                    Click(window, "开始整理");
                    Assert.False(vm.Idle);
                    Assert.True(vm.CanPause);
                    await dispatcher.InvokeAsync(() =>
                    {
                        Assert.False(vm.Idle);
                        Click(window, "暂停整理");
                    }, DispatcherPriority.Background);
                    await WaitFor(() => vm.Idle);
                    Assert.False(vm.Job!.Finished);
                    var automaticReview = InDialog(app, "人工复核", async dialog =>
                    {
                        Assert.Contains(Children<TextBlock>(dialog), text => text.Text.StartsWith("待复核 1 /"));
                        await WaitFor(() => ReviewPreview(dialog).Source is not null);
                        await ExercisePreviewMouse(dialog, ReviewPreview(dialog), verifyUpgrade: true);
                        Click(dialog, "稍后复核");
                    });
                    Click(window, "继续上次任务");
                    await automaticReview;
                    await WaitFor(() => vm.Idle);
                    Assert.True(vm.Job!.Finished);
                    Assert.Empty(vm.Job.Settings.BuyerTaxId);
                    Assert.Equal(503, vm.Rows.Count);
                    Assert.Single(vm.Rows, r => r.Validation == ValidationState.Qualified);
                    Assert.Equal("餐饮", vm.Rows[0].Category);
                    var grid = (DataGrid)window.FindName("Results");
                    Assert.True(grid.EnableRowVirtualization);
                    CaptureIfRequested(window);
                    await OpenPreview(vm.Rows.Single(r => r.Name.EndsWith(".webp")), false);
                    await OpenPreview(vm.Rows[0], true);
                    await CheckAnimationReview();

                    grid.SelectedItem = vm.Rows[1];
                    Task review = InDialog(app, "人工复核", async dialog =>
                    {
                        await WaitFor(() => ReviewPreview(dialog).Source is not null);
                        var date = Children<TextBox>(dialog).Single(x =>
                            System.Windows.Automation.AutomationProperties.GetName(x).StartsWith("开票日期"));
                        date.Text = "2026-12-01";
                        CategoryChoice(dialog).SelectedItem = "项目报销";
                        Assert.DoesNotContain(Children<CheckBox>(dialog), box => box.Content?.ToString()?.StartsWith("我已") == true);
                        Click(dialog, "保存并重新校验");
                    });
                    Click(window, "人工复核…");
                    await review;
                    await WaitFor(() => vm.Idle);
                    Assert.Equal(2, vm.Rows.Count(r => r.Validation == ValidationState.Qualified));
                    Assert.Equal("项目报销", vm.Rows[1].Category);
                    await ReviewModelConflict(vm.Rows[1]);

                    grid.SelectedItem = vm.Rows[0];
                    await ChangeCategory("住宿");
                    Assert.Equal("住宿", vm.Rows[0].Category);
                    var searchTools = (Expander)window.FindName("SearchTools");
                    searchTools.IsExpanded = true;
                    var categoryFilter = (ComboBox)window.FindName("CategoryFilter");
                    categoryFilter.SelectedItem = "住宿";
                    Assert.Single(grid.Items.OfType<InvoiceRow>());
                    categoryFilter.SelectedIndex = 0;
                    searchTools.IsExpanded = false;
                    grid.SelectedItem = vm.Rows[0];

                    Task rename = InDialog(app, "重命名计划", dialog => Click(dialog, "执行 2 项重命名"));
                    Click(window, "按金额改名…");
                    await rename;
                    await WaitFor(() => vm.Idle);
                    Assert.True(File.Exists(Path.Combine(temp.Files, "68.90.pdf")));
                    Assert.True(File.Exists(Path.Combine(temp.Files, "68.90_2.pdf")));
                    Assert.Equal(2, vm.Rows.Count(r => r.Move == MoveState.Renamed));
                    Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("LargeWorkspace")).Visibility);
                    var taskTools = (Expander)window.FindName("TaskTools");
                    taskTools.IsExpanded = true;
                    await WaitFor(() => Children<Button>(window).Any(b => b.IsVisible && Equals(b.Content, "应用税号并重新校验")));
                    var savedTaxes = (Expander)window.FindName("SavedTaxChoices");
                    savedTaxes.IsExpanded = true;
                    await WaitFor(() => Children<CheckBox>(savedTaxes).Count() == 2);
                    var buyerChoice = Children<CheckBox>(savedTaxes).Single(c => Equals(c.Content, PdfFixture.Buyer));
                    var sellerChoice = Children<CheckBox>(savedTaxes).Single(c => Equals(c.Content, PdfFixture.Seller));
                    SetText(window, "TaxId", PdfFixture.Buyer);
                    Assert.True(buyerChoice.IsChecked);
                    sellerChoice.IsChecked = true;
                    Click(window, "应用税号并重新校验");
                    await WaitFor(() => vm.Idle);
                    Assert.Equal($"{PdfFixture.Buyer}, {PdfFixture.Seller}", vm.Job!.Settings.BuyerTaxId);
                    sellerChoice = Children<CheckBox>(savedTaxes).Single(c => Equals(c.Content, PdfFixture.Seller));
                    Assert.True(sellerChoice.IsChecked);
                    sellerChoice.IsChecked = false;
                    Assert.Equal(PdfFixture.Buyer, ((TextBox)window.FindName("TaxId")).Text);
                    Click(window, "应用税号并重新校验");
                    await WaitFor(() => vm.Idle);
                    Assert.Equal(PdfFixture.Buyer, vm.Job!.Settings.BuyerTaxId);
                    savedTaxes.IsExpanded = false;
                    taskTools.IsExpanded = false;
                    await ChangeLayout(1);
                    Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("ClassicHost")).Visibility);
                    var classic = Assert.IsType<ClassicWorkspace>(((ContentControl)window.FindName("ClassicHost")).Content);
                    await WaitFor(() => classic.OriginalPreview.Source is not null);
                    await ExercisePreviewMouse(window, classic.OriginalPreview);
                    await CheckPageNavigation(classic.OriginalPreview);
                    CaptureIfRequested(window, "-classic");
                    await ChangeCategory("交通");
                    Assert.Equal("交通", vm.Rows[0].Category);
                    classic.CategoryFilter.SelectedItem = "交通";
                    Assert.Single(classic.Results.Items.OfType<InvoiceRow>());
                    classic.CategoryFilter.SelectedIndex = 0;
                    using (var store = new Store(temp.Database))
                    {
                        Assert.True(store.ReadPreferences().ClassicLayout);
                        Assert.Equal(PdfFixture.Seller, store.ReadPreferences().BuyerTaxId);
                        Assert.True(store.ReadPreferences().Recursive);
                    }
                    Assert.Equal(2, vm.Rows.Count(r => r.Move == MoveState.Renamed));
                    await ChangeLayout(0);
                    Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("LargeWorkspace")).Visibility);
                    Assert.Equal(2, vm.Rows.Count(r => r.Move == MoveState.Renamed));
                    Assert.Equal(PdfFixture.Buyer, ((TextBox)window.FindName("TaxId")).Text);
                    Assert.False(((CheckBox)window.FindName("Recursive")).IsChecked);
                    var modelSettings = InDialog(app, "软件设置", async settings =>
                    {
                        var ocr = InDialog(app, "本地 OCR 设置", async dialog =>
                        {
                            var models = Children<Expander>(dialog).Single(expander => Equals(expander.Header, "模型管理"));
                            var hardware = Children<Expander>(dialog).Single(expander => Equals(expander.Header, "硬件与性能"));
                            models.IsExpanded = hardware.IsExpanded = true;
                            dialog.UpdateLayout();
                            Assert.Contains(Children<ComboBox>(models), box => Equals(box.SelectedValue, "built-in"));
                            await WaitFor(() => Children<TextBlock>(models).Any(t => t.IsVisible && t.Text.Contains("Xiaomi-OCR-0.gguf")));
                            var visibleText = string.Join(" ", Children<TextBlock>(models).Where(t => t.IsVisible).Select(t => t.Text));
                            Assert.Contains("Xiaomi-OCR-0.gguf", visibleText);
                            Assert.Contains("mmproj-f16.gguf", visibleText);
                            Assert.Contains("PP-OCRv6_medium_det_onnx", visibleText);
                            var customServer = Children<TextBox>(models).Single(box =>
                                System.Windows.Automation.AutomationProperties.GetName(box) == "llama-server.exe（留空用内置）");
                            customServer.Text = Path.Combine(temp.Root, "missing", "llama-server.exe");
                            Click(dialog, "刷新解析路径、模型和规格");
                            await WaitFor(() => Children<TextBlock>(models).Any(text => text.Text.Contains(customServer.Text)));
                            Children<Button>(models).Single(b => Equals(b.Content, "恢复本组默认")).RaiseEvent(new(Button.ClickEvent));
                            Assert.Empty(customServer.Text);

                            var gpuMode = Children<ComboBox>(hardware).Single(box =>
                                System.Windows.Automation.AutomationProperties.GetName(box) == "GPU 卸载方式");
                            Assert.Equal("auto", gpuMode.SelectedValue);
                            gpuMode.SelectedValue = "manual";
                            dialog.UpdateLayout();
                            var gpuLayers = Children<TextBox>(hardware).Single(box =>
                                System.Windows.Automation.AutomationProperties.GetName(box) == "手动 GPU 卸载层数");
                            gpuLayers.Text = "abc";
                            Assert.Equal(Brushes.Firebrick, gpuLayers.BorderBrush);
                            gpuLayers.Text = "128";
                            Assert.Equal("128", gpuLayers.Text);
                            Children<Button>(hardware).Single(b => Equals(b.Content, "恢复本组默认")).RaiseEvent(new(Button.ClickEvent));
                            Assert.Equal("auto", gpuMode.SelectedValue);
                            dialog.Close();
                        });
                        try
                        {
                            Click(settings, "本地 OCR 设置…");
                            await ocr;
                        }
                        finally { settings.Close(); }
                    });
                    Click(window, "设置");
                    await modelSettings;
                    if (Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_GUI_TEST") == "1")
                        await PauseActualOcr();

                    await VerifyCloudAutoRename();
                    completed.SetResult();

                    async Task VerifyCloudAutoRename()
                    {
                        using var api = new System.Net.HttpListener();
                        int port;
                        using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
                        {
                            probe.Start();
                            port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
                        }
                        string endpoint = $"http://127.0.0.1:{port}/";
                        api.Prefixes.Add(endpoint);
                        api.Start();
                        int revision = 0;
                        var service = Task.Run(async () =>
                        {
                            try
                            {
                                while (api.IsListening)
                                {
                                    var context = await api.GetContextAsync();
                                    using var body = new StreamReader(context.Request.InputStream);
                                    await body.ReadToEndAsync();
                                    int current = Volatile.Read(ref revision);
                                    var invoice = new
                                    {
                                        invoiceNumber = PdfFixture.Number(999), invoiceDate = "2026-12-01", buyerTaxId = PdfFixture.Buyer,
                                        totalAmount = current >= 2 ? "51.00" : "41.00",
                                        unresolvedFields = current == 0 ? new[] { "totalAmount" } : [],
                                        category = "餐饮", items = new[] { "餐费" }, locations = new[] { new { page = 1, box = current >= 3 ? new double[] { 0, 0, .5, 1 } : null } }
                                    };
                                    double[] otherBox = [.5, 0, 1, 1];
                                    var other = new
                                    {
                                        invoiceNumber = PdfFixture.Number(998), invoice.invoiceDate, invoice.buyerTaxId,
                                        totalAmount = "21.00", invoice.unresolvedFields, invoice.category, invoice.items,
                                        locations = new[] { new { page = 1, box = (double[]?)otherBox } }
                                    };
                                    string answer = JsonSerializer.Serialize(new
                                    {
                                        invoices = current == 3 ? new[] { invoice, other } : new[] { invoice },
                                        unresolvedPages = Array.Empty<int>(),
                                        nonInvoiceRegions = current == 4 ? new[] { new { page = 1, box = otherBox } } : []
                                    });
                                    byte[] wire = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                                    {
                                        choices = new[] { new { message = new { content = answer }, finish_reason = "stop" } }
                                    }));
                                    context.Response.ContentType = "application/json";
                                    context.Response.ContentLength64 = wire.Length;
                                    await context.Response.OutputStream.WriteAsync(wire);
                                    context.Response.Close();
                                }
                            }
                            catch (Exception ex) when (!api.IsListening && ex is System.Net.HttpListenerException or ObjectDisposedException) { }
                        });
                        try
                        {
                            var cloudPrefs = InDialog(app, "软件设置", async settings =>
                            {
                                Children<CheckBox>(settings).Single(box => Equals(box.Content, "新任务处理完成后自动重命名合格文件")).IsChecked = true;
                                var setup = InDialog(app, "云端模型", dialog =>
                                {
                                    foreach (var input in Children<TextBox>(dialog))
                                    {
                                        string name = System.Windows.Automation.AutomationProperties.GetName(input);
                                        if (name == "API 地址") input.Text = endpoint;
                                        if (name == "模型名称") input.Text = "synthetic-vision";
                                    }
                                    Click(dialog, "保存模型");
                                });
                                Click(settings, "设置云端模型…");
                                await setup;
                                Click(settings, "保存设置");
                            });
                            Click(window, "设置");
                            await cloudPrefs;
                            await WaitFor(() => vm.Idle);
                            string inputFolder = Directory.CreateDirectory(Path.Combine(temp.Root, "云端自动改名")).FullName;
                            var image = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgr32, null, new byte[16], 8);
                            var png = new PngBitmapEncoder();
                            png.Frames.Add(BitmapFrame.Create(image));
                            using (var stream = File.Create(Path.Combine(inputFolder, "原件.png"))) png.Save(stream);
                            SetText(window, "Folder", inputFolder);
                            SetText(window, "TaxId", "");
                            Click(window, "开始整理");
                            await WaitFor(() => vm.Idle && vm.Finished);
                            Assert.Equal(ValidationState.Pending, Assert.Single(vm.Rows).Validation);
                            Volatile.Write(ref revision, 1);
                            ((DataGrid)window.FindName("Results")).SelectedIndex = 0;
                            Click(window, "重跑选中项云端");
                            await WaitFor(() => vm.Idle && vm.Rows.Any(r => r.IsQualified));
                            Assert.Equal("41.00.png", Path.GetFileName(Assert.Single(vm.Rows).CurrentPath));
                            var switchUi = InDialog(app, "软件设置", dialog =>
                            {
                                Children<ComboBox>(dialog).Single(box =>
                                    System.Windows.Automation.AutomationProperties.GetName(box) == "界面样式").SelectedIndex = 1;
                                Click(dialog, "保存设置");
                            });
                            Click(window, "设置");
                            await switchUi;
                            await WaitFor(() => vm.Idle);
                            Volatile.Write(ref revision, 2);
                            var compact = Assert.IsType<ClassicWorkspace>(((ContentControl)window.FindName("ClassicHost")).Content);
                            compact.Results.SelectedIndex = 0;
                            Click(window, "云端复核原件");
                            await WaitFor(() => vm.Idle && vm.Rows.Any(r => r.Fields.TotalAmount == 51m));
                            Assert.Equal("51.00.png", Path.GetFileName(Assert.Single(vm.Rows).CurrentPath));
                            Assert.False(File.Exists(Path.Combine(inputFolder, "41.00.png")));
                            Volatile.Write(ref revision, 3);
                            Click(window, "云端复核原件");
                            await WaitFor(() => vm.Idle && vm.Rows.Count(r => r.IsQualified) == 2);
                            Assert.Equal(3, Directory.GetFiles(inputFolder, "*.png").Length);
                            Volatile.Write(ref revision, 4);
                            compact.Results.SelectedIndex = 0;
                            Click(window, "云端复核原件");
                            await WaitFor(() => vm.Idle && vm.Rows.Count == 1);
                            Assert.Equal("51.00.png", Path.GetFileName(Assert.Single(Directory.GetFiles(inputFolder, "*.png"))));
                        }
                        finally
                        {
                            api.Stop();
                            await service;
                        }
                    }

                    static ComboBox CategoryChoice(Window dialog) => Children<ComboBox>(dialog).Single(box =>
                        System.Windows.Automation.AutomationProperties.GetName(box) == "消费分类");

                    async Task ChangeCategory(string name)
                    {
                        var change = InDialog(app, "发票分类", dialog =>
                        {
                            CategoryChoice(dialog).SelectedItem = name;
                            Click(dialog, "保存人工分类");
                        });
                        Click(window, "发票分类…");
                        await change;
                        await WaitFor(() => vm.Idle);
                    }

                    async Task ReviewModelConflict(InvoiceRow row)
                    {
                        var fields = row.Fields;
                        var xiaomi = new OcrReading("Xiaomi-OCR-0", "测试", fields with { TotalAmount = 67.50m },
                            Cardinality.Single, "", [], [], []);
                        var paddle = new OcrReading("PP-OCRv6", "测试", fields with { TotalAmount = 68.90m },
                            Cardinality.Single, "", [], [], []);
                        var reviewRow = row with
                        {
                            Review = null,
                            Automatic = row.Automatic! with
                            {
                                State = RecognitionState.LocalDisputed, Fields = fields with { TotalAmount = null },
                                ModelMultipleRisk = true, Reasons = ["价税合计不一致。"],
                                Local = new(null, xiaomi, paddle, ["价税合计不一致。"], null)
                            }
                        };
                        var review = new ReviewDialog(reviewRow, new Pdfium(), categories: vm.Job!.Categories) { Owner = window };
                        var verify = InDialog(app, "人工复核", async dialog =>
                        {
                            await WaitFor(() => ReviewPreview(dialog).Source is not null);
                            Assert.Contains(Children<TextBlock>(dialog), text => text.Text == "价税合计小写 · 两个模型不一致");
                            Assert.Contains(Children<TextBlock>(dialog), text => text.Text == "67.50");
                            Assert.Contains(Children<TextBlock>(dialog), text => text.Text == "68.90");
                            CaptureIfRequested(dialog, "-review");
                            var pick = Children<Button>(dialog).Single(button =>
                                System.Windows.Automation.AutomationProperties.GetName(button) == "采用 PP-OCRv6 的价税合计小写");
                            pick.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, pick));
                            var price = Children<TextBox>(dialog).Single(box =>
                                System.Windows.Automation.AutomationProperties.GetName(box) == "价税合计小写");
                            Assert.Equal("68.90", price.Text);
                            price.Text = "69.00";
                            Children<CheckBox>(dialog).Single(box => Equals(box.Content, "将所选分类保存为人工分类")).IsChecked = true;
                            Assert.DoesNotContain(Children<CheckBox>(dialog), box => box.Content?.ToString()?.StartsWith("我已") == true);
                            Click(dialog, "按单张发票保存并重新校验");
                        });
                        Assert.True(review.ShowDialog());
                        await verify;
                        Assert.True(review.ConfirmedWholeDocument);
                        Assert.Equal(69.00m, review.Reviewed!.TotalAmount);
                        Assert.Equal(row.Category, review.CategoryChoice);
                    }

                    async Task PauseActualOcr()
                    {
                        string configPath = Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_CONFIG")!;
                        var settings = OcrInstallation.Resolve(JsonSerializer.Deserialize<LocalOcrSettings>(File.ReadAllText(configPath))!,
                            Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_INSTALL_DIR")) with { ParallelEngines = true };
                        using (var store = new Store(temp.Database))
                            store.SavePreferences(store.ReadPreferences() with { LocalOcr = settings });
                        var input = Directory.CreateDirectory(Path.Combine(temp.Root, "OCR")).FullName;
                        var reader = new OcrImageReader(new Pdfium(), 0);
                        File.WriteAllBytes(Path.Combine(input, "image.png"), reader.Read(PdfFixture.Invoice(), true, 2560, default).Png);
                        var imageWindow = new MainWindow(temp.Database) { Width = 1100, Height = 730 };
                        var imageView = (WorkspaceView)imageWindow.DataContext;
                        imageWindow.Show();
                        try
                        {
                            await WaitFor(() => imageView.Idle);
                            SetText(imageWindow, "Folder", input);
                            SetText(imageWindow, "TaxId", PdfFixture.Buyer);
                            var before = Running();
                            Click(imageWindow, "开始整理");
                            await WaitFor(() => Running().Except(before).Count() >= 2);
                            var started = Running().Except(before).ToArray();
                            await dispatcher.InvokeAsync(() =>
                            {
                                Assert.True(imageView.CanPause);
                                Click(imageWindow, "暂停整理");
                            }, DispatcherPriority.Background);
                            await WaitFor(() => imageView.Idle);
                            Assert.False(imageView.Job!.Finished);
                            Assert.DoesNotContain(imageView.Rows, row => row.IsQualified);
                            Assert.Empty(Running().Intersect(started));
                        }
                        finally { imageWindow.Close(); }

                        int[] Running()
                        {
                            var processes = new[] { settings.Server, settings.Python }.Select(Path.GetFileNameWithoutExtension)
                                .Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(Process.GetProcessesByName).ToArray();
                            try { return processes.Select(process => process.Id).ToArray(); }
                            finally { foreach (var process in processes) process.Dispose(); }
                        }
                    }

                    async Task ChangeLayout(int index)
                    {
                        Task settings = InDialog(app, "软件设置", dialog =>
                        {
                            Assert.Equal(PdfFixture.Seller, Children<TextBox>(dialog).Single(input =>
                                System.Windows.Automation.AutomationProperties.GetName(input) == "默认购买方税号").Text);
                            var picker = Children<ComboBox>(dialog).Single(box =>
                                System.Windows.Automation.AutomationProperties.GetName(box) == "界面样式");
                            picker.SelectedIndex = index;
                            Click(dialog, "保存设置");
                        });
                        Click(window, "设置");
                        await settings;
                        await WaitFor(() => vm.Idle);
                    }

                    async Task OpenPreview(InvoiceRow row, bool capture)
                    {
                        grid.SelectedItem = row;
                        var preview = InDialog(app, "发票原件与详情", async dialog =>
                        {
                            try
                            {
                                var original = Children<InvoicePreviewControl>(dialog).Single();
                                await WaitFor(() => original.Source is not null || original.Status.StartsWith("无法预览"));
                                Assert.True(original.Source is not null, original.Status);
                                Assert.Contains("购买方税号", vm.Detail);
                                if (capture) await ExercisePreviewMouse(dialog, original);
                                if (capture) CaptureIfRequested(dialog, "-preview");
                            }
                            finally { dialog.Close(); }
                        });
                        Click(window, "查看原件和详情");
                        await preview;
                    }

                    async Task CheckPageNavigation(InvoicePreviewControl classicPreview)
                    {
                        using var pages = new TestFolder();
                        string path = pages.Write("pages.pdf", PdfFixture.Invoice(pages: 2));
                        var row = vm.Rows[0] with { CurrentPath = path, Locations = null, Automatic = null };
                        classicPreview.ScrollAt(classicPreview.ImageBounds.Location, 240);
                        var classicBounds = classicPreview.ImageBounds;
                        var classicBitmap = classicPreview.Source;
                        var detail = new PreviewWindow(vm, row, new Pdfium()) { Owner = window };
                        var navigation = InDialog(app, detail.Title, async dialog =>
                        {
                            try
                            {
                                var original = detail.OriginalPreview;
                                await WaitFor(() => original.PageLabel == "1 / 2");
                                var buttons = Children<Button>(dialog).ToArray();
                                Assert.False(buttons.Single(b => Equals(b.Content, "上一页")).IsEnabled);
                                Assert.True(buttons.Single(b => Equals(b.Content, "另存当前页…")).IsEnabled);
                                original.ScrollAt(original.ImageBounds.Location, 360);
                                Click(dialog, "下一页");
                                await WaitFor(() => original.PageLabel == "2 / 2");
                                Assert.Equal(1, original.Zoom);
                                Assert.False(buttons.Single(b => Equals(b.Content, "下一页")).IsEnabled);
                                Click(dialog, "上一页");
                            }
                            finally { dialog.Close(); }
                        });
                        detail.ShowDialog();
                        await navigation;
                        Assert.Null(detail.OriginalPreview.Source);
                        var review = new ReviewDialog(row with { Locations = [new(1), new(2)], SourcePageCount = 2 },
                            new Pdfium()) { Owner = window };
                        var check = InDialog(app, review.Title, async dialog =>
                        {
                            try
                            {
                                var preview = ReviewPreview(dialog);
                                await WaitFor(() => preview.Source is not null && preview.PageLabel == "1 / 2");
                                Click(dialog, "下一页");
                                await WaitFor(() => preview.Source is not null && preview.PageLabel == "2 / 2");
                                Click(dialog, "上一页");
                                await WaitFor(() => preview.Source is not null && preview.PageLabel == "1 / 2");
                            }
                            finally { dialog.Close(); }
                        });
                        review.ShowDialog();
                        await check;
                        Assert.Same(classicBitmap, classicPreview.Source);
                        Assert.Equal(classicBounds, classicPreview.ImageBounds);
                        Click(window, "适合窗口");
                    }

                    async Task CheckAnimationReview()
                    {
                        using var images = new TestFolder();
                        string apng = images.Write("animation.png", Convert.FromBase64String(PreviewTests.AnimatedPng));
                        string webp = images.Write("animation.webp", Convert.FromBase64String(PreviewTests.AnimatedWebp));
                        string still = vm.Rows.Single(row => row.Name.EndsWith(".webp")).CurrentPath;
                        foreach (var (path, partial) in new[] { (apng, true), (webp, true), (still, false) })
                        {
                            var row = vm.Rows[0] with { CurrentPath = path, Locations = [new InvoiceLocation(1)] };
                            var review = new ReviewDialog(row, new Pdfium()) { Owner = window };
                            var check = InDialog(app, review.Title, async dialog =>
                            {
                                await WaitFor(() => ReviewPreview(dialog).Source is not null && (!partial ||
                                    Children<TextBlock>(dialog).Any(text => text.Text.Contains("仅预览首帧"))));
                                var owner = new WindowInteropHelper(dialog).Handle;
                                using var cancel = new CancellationTokenSource();
                                var dismiss = DismissReviewWarning(owner, cancel.Token);
                                try { Click(dialog, "保存并重新校验"); }
                                finally { cancel.Cancel(); }
                                Assert.Equal(partial, await dismiss);
                                Assert.Equal(!partial, review.ConfirmedWholeDocument);
                                Assert.Equal(partial, review.Reviewed is null);
                                if (partial) dialog.Close();
                            });
                            review.ShowDialog();
                            await check;
                        }
                    }
                }
                catch (Exception ex) { completed.SetException(ex); }
                finally
                {
                    window.Close();
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                }
            });
            Dispatcher.Run();
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(45));
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
    }

    private static async Task InDialog(Application app, string title, Action<Window> action)
        => await InDialog(app, title, window => { action(window); return Task.CompletedTask; });

    private static async Task InDialog(Application app, string title, Func<Window, Task> action)
    {
        Window? window = null;
        await WaitFor(() => (window = app.Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible && w.Title == title)) is not null);
        try { await action(window!); }
        catch
        {
            window!.Close();
            throw;
        }
    }

    private static void CaptureIfRequested(Window window, string suffix = "")
    {
        var path = Environment.GetEnvironmentVariable("INVOICE_GUI_CAPTURE");
        if (string.IsNullOrWhiteSpace(path)) return;
        if (suffix.Length > 0) path = Path.ChangeExtension(path, null) + suffix + Path.GetExtension(path);
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static InvoicePreviewControl ReviewPreview(Window window) => Children<InvoicePreviewControl>(window).Single();

    private static async Task ExercisePreviewMouse(Window window, InvoicePreviewControl preview, bool verifyUpgrade = false)
    {
        bool wasTopmost = window.Topmost;
        window.Topmost = true;
        try { await ExerciseMouseInput(window, preview, verifyUpgrade); }
        finally { window.Topmost = wasTopmost; }
    }

    private static async Task ExerciseMouseInput(Window window, InvoicePreviewControl preview, bool verifyUpgrade)
    {
        const uint leftDown = 0x0002, leftUp = 0x0004, wheel = 0x0800;
        window.Activate();
        await WaitFor(() => !preview.ImageBounds.IsEmpty);
        var fitted = preview.ImageBounds;
        var viewport = preview.Viewport;
        var center = new Point(fitted.X + fitted.Width / 2, fitted.Y + fitted.Height / 2);
        var anchor = center + new Vector(8, -6);
        MoveTo(center);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        MoveTo(anchor);
        if (!window.IsActive)
        {
            MouseEvent(leftDown, 0, 0, 0, 0);
            MouseEvent(leftUp, 0, 0, 0, 0);
            await WaitFor(() => window.IsActive);
        }
        // Activation and layout can move the viewport after the initial cursor placement.
        await WaitFor(() =>
        {
            if (viewport.IsMouseOver && (System.Windows.Input.Mouse.GetPosition(viewport) - anchor).Length <= 1)
                return true;
            MoveTo(center);
            MoveTo(anchor);
            System.Windows.Input.Mouse.Synchronize();
            return false;
        });
        MouseEvent(wheel, 0, 0, 480, 0);
        await WaitFor(() => preview.Zoom > 1);
        Assert.Equal(Math.Pow(1.15, 4), preview.Zoom, 8);
        var zoomed = preview.ImageBounds;
        if (zoomed.Width > viewport.ActualWidth)
            Assert.InRange(Math.Abs((zoomed.X + (anchor.X - fitted.X) / fitted.Width * zoomed.Width) - anchor.X), 0, 1.5);
        if (zoomed.Height > viewport.ActualHeight)
            Assert.InRange(Math.Abs((zoomed.Y + (anchor.Y - fitted.Y) / fitted.Height * zoomed.Height) - anchor.Y), 0, 1.5);

        if (verifyUpgrade)
        {
            var before = preview.Source;
            MouseEvent(wheel, 0, 0, 1920, 0);
            await WaitFor(() => preview.Zoom > 10);
            Assert.Equal(Math.Pow(1.15, 20), preview.Zoom, 8);
            var magnified = preview.ImageBounds;
            await WaitFor(() => preview.Source != before);
            Assert.True(Math.Max(preview.Source!.PixelWidth, preview.Source.PixelHeight) > 1600);
            Assert.Equal(magnified, preview.ImageBounds);
        }

        try
        {
            MouseEvent(leftDown, 0, 0, 0, 0);
            await WaitFor(() => viewport.IsMouseCaptured);
            var before = preview.ImageBounds;
            MoveTo(anchor + new Vector(25, 24));
            await WaitFor(() => preview.ImageBounds.Location != before.Location);
        }
        finally { MouseEvent(leftUp, 0, 0, 0, 0); }
        await WaitFor(() => !viewport.IsMouseCaptured);
        var dragged = preview.ImageBounds;
        MoveTo(center);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(dragged, preview.ImageBounds);
        MouseEvent(leftDown, 0, 0, 0, 0);
        MouseEvent(leftUp, 0, 0, 0, 0);
        MouseEvent(leftDown, 0, 0, 0, 0);
        MouseEvent(leftUp, 0, 0, 0, 0);
        await WaitFor(() => preview.Zoom == 1);
        Assert.Equal(fitted, preview.ImageBounds);
        MouseEvent(wheel, 0, 0, 240, 0);
        await WaitFor(() => preview.Zoom > 1);
        Click(window, "适合窗口");
        Assert.Equal(fitted, preview.ImageBounds);

        void MoveTo(Point point)
        {
            Point screen = viewport.PointToScreen(point);
            const uint moveAbsolute = 0x8000 | 0x4000 | 0x0001;
            const int left = 76, top = 77, width = 78, height = 79; // SM_*VIRTUALSCREEN
            static uint Normalize(double position, int origin, int size) =>
                (uint)((Math.Round(position) - GetSystemMetrics(origin) + .5) * 65536 / GetSystemMetrics(size));
            MouseEvent(moveAbsolute, Normalize(screen.X, left, width), Normalize(screen.Y, top, height), 0, 0);
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", EntryPoint = "mouse_event")]
    private static extern void MouseEvent(uint flags, uint x, uint y, uint data, nuint extraInfo);

    private static Task<bool> DismissReviewWarning(nint owner, CancellationToken token) => Task.Run(async () =>
    {
        const uint enabledPopup = 6, buttonClick = 0x00F5;
        const int ok = 1, cancel = 2;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var popup = GetWindow(owner, enabledPopup);
                if (popup != 0 && popup != owner)
                {
                    var button = GetDlgItem(popup, ok);
                    if (button == 0) button = GetDlgItem(popup, cancel);
                    if (button != 0 && PostMessage(button, buttonClick, 0, 0)) return true;
                }
                await Task.Delay(20, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        return false;
    });

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint window, int id);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);

    private static void SetText(Window window, string name, string text) =>
        ((TextBox)window.FindName(name)).Text = text;
    private static void Click(Window window, string content)
    {
        var button = Children<Button>(window).Single(x => x.IsVisible && Equals(x.Content, content));
        Assert.True(button.IsEnabled, $"按钮不可用：{content}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private static IEnumerable<T> Children<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T item) yield return item;
            foreach (var descendant in Children<T>(child)) yield return descendant;
        }
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!condition()) await Task.Delay(25, timeout.Token);
    }

    private sealed class InteractiveWindowsAttribute : FactAttribute
    {
        public InteractiveWindowsAttribute()
        {
            if (Environment.GetEnvironmentVariable("INVOICE_GUI_TEST") != "1")
                Skip = "未启用可选的 Windows 桌面集成测试。";
        }
    }
}
