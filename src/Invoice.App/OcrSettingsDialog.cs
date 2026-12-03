using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Invoice.Core;
using Microsoft.Win32;

namespace Invoice.App;

internal sealed class OcrSettingsDialog : FormDialog
{
    private static string? lastSample;
    private CancellationTokenSource? testing;
    public LocalOcrSettings Value { get; private set; }

    public OcrSettingsDialog(LocalOcrSettings initial, Pdfium pdf) : base("本地 OCR 设置", 790, 780)
    {
        Value = initial;
        var defaults = new LocalOcrSettings();
        var bindings = new List<(Panel Group, Action<LocalOcrSettings> Set)>();
        var readiness = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var validation = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var diagnosticsState = new DiagnosticState();
        string diagnosticKind = "双模型";
        string? previousReport = null;
        CancellationTokenSource? scan = null;
        FrameworkElement? invalid = null;
        Action? refreshView = null;
        var enabled = Toggle("启用本地双模型 OCR", initial.Enabled);
        bindings.Add((Form, s => enabled.IsChecked = s.Enabled));
        Form.Children.Add(readiness);
        Form.Children.Add(validation);

        var hardware = Group("硬件与性能");
        var models = Group("模型管理");
        var image = Group("识别设置");
        var expert = Group("专家设置");
        var diagnostics = Group("测试与诊断", expanded: true);
        var mode = Choice(models, "模型来源", [
            new("built-in", "使用内置模型"), new("suite", "使用自定义整套目录"), new("expert", "专家模式 · 各组件单独指定")
        ], OcrInstallation.Mode(initial), OcrInstallation.Mode);
        var builtInPaths = new TextBlock { Text = "使用发行目录内的模型。下方列出当前路径。", TextWrapping = TextWrapping.Wrap };
        models.Children.Add(builtInPaths);
        var customFolder = new StackPanel();
        var advancedPaths = new StackPanel();
        models.Children.Add(customFolder);
        models.Children.Add(advancedPaths);
        var folder = PathBox(customFolder, "模型目录（专家模式用于未指定的组件）", s => s.ModelDirectory);
        var model = PathBox(advancedPaths, "主模型 GGUF", s => s.Model, "GGUF|*.gguf");
        var projector = PathBox(advancedPaths, "配套视觉投影器 GGUF", s => s.Projector, "GGUF|*.gguf");
        var det = PathBox(advancedPaths, "PP-OCRv6 检测模型目录", s => s.Detection);
        var rec = PathBox(advancedPaths, "PP-OCRv6 识别模型目录", s => s.Recognition);
        var variant = new ComboBox { IsEditable = true, Text = initial.Variant, Margin = new Thickness(0, 0, 0, 8) };
        Label(models, "PP-OCRv6 规格（选择已发现的规格，或输入已安装的规格）");
        AddReset(models, variant, s => variant.Text = s.Variant);
        var server = PathBox(models, "llama-server.exe（留空用内置）", s => s.Server, "程序|*.exe");
        var python = PathBox(models, "Python（留空用内置）", s => s.Python, "程序|*.exe");
        var prompt = PathBox(models, "自定义提示词（可补充业务要求）", s => s.PromptFile, "文本|*.txt");
        var template = PathBox(models, "自定义 Jinja 模板（留空用 GGUF 模板）", s => s.TemplateFile, "Jinja|*.jinja;*.j2;*.txt");
        AddButton(models, "查看输出协议和内置提示词", () => ShowText("输出协议", LocalInvoiceOcr.DefaultPrompt()));
        AddButton(models, "编辑自定义提示词…", () => _ = EditFile(prompt, isTemplate: false));
        AddButton(models, "编辑自定义模板…", () => _ = EditFile(template, isTemplate: true));
        AddButton(models, "查看提示词或模板文件", async () =>
        {
            try
            {
                var inputs = new[] { prompt.Text.Trim(), template.Text.Trim() }.Where(path => path.Length > 0).ToArray();
                var content = await Task.Run(() => string.Join(Environment.NewLine + Environment.NewLine,
                    inputs.Select(path => Path.GetFileName(path) + Environment.NewLine +
                        File.ReadAllText(Path.GetFullPath(path, AppContext.BaseDirectory)))));
                if (IsVisible) ShowText("提示词和模板预览", content);
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { Error(e.Message); }
        });
        var componentList = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        models.Children.Add(componentList);
        AddButton(models, "刷新解析路径、模型和规格", () => _ = RefreshFiles());
        AddButton(models, "取消目录扫描", () => scan?.Cancel());

        var devices = new ComboBox { IsEditable = false, DisplayMemberPath = nameof(Option.Label), SelectedValuePath = nameof(Option.Value) };
        var deviceChoices = new List<Option> { new("", "自动 · 使用底层设备枚举") };
        SetDevice(DeviceValue(initial));
        Label(hardware, "推理设备（使用「检测运行环境」枚举实际设备）");
        AddReset(hardware, devices, s => SetDevice(DeviceValue(s)));
        static string LayerMode(int layers) => layers switch { -1 => "auto", -2 => "all", 0 => "cpu", _ => "manual" };
        var layerMode = Choice(hardware, "GPU 卸载方式",
            [new("auto", "自动"), new("all", "全部卸载"), new("cpu", "纯 CPU"), new("manual", "手动层数")],
            LayerMode(initial.GpuLayers), s => LayerMode(s.GpuLayers));
        var manualLayers = new StackPanel();
        hardware.Children.Add(manualLayers);
        var layers = Num(manualLayers, "手动 GPU 卸载层数", s => s.GpuLayers > 0 ? s.GpuLayers : 1);
        var mm = Check(hardware, "视觉投影使用 GPU（未勾选时使用 CPU）", s => s.ProjectorOnGpu);
        Label(hardware, "纯 CPU 模式请选择自动设备，并关闭 GPU 视觉投影。选择 GPU 投影时使用当前单个设备。");
        var flash = Choice(hardware, "Flash Attention", [new("", "框架默认"), new("auto", "自动"), new("on", "启用"), new("off", "关闭")],
            initial.FlashAttention, s => s.FlashAttention);
        var memory = Num(diagnostics, "CUDA 日志缓冲区参考目标（MiB，0 不设置）", s => s.GpuMemoryMiB);
        Label(diagnostics, "参考值仅出现在诊断中。旧配置中的 1900 MiB 原样保留为参考。");
        var mainThreads = Num(hardware, "主模型 CPU 线程 · 0 自动、-1 沿用旧线程配置", s => s.PrimaryThreads);
        var threads = Num(hardware, "复核模型 CPU 线程 · 0 自动", s => s.CpuThreads);
        var cpuBatch = Num(hardware, "复核模型文本识别批大小", s => s.CpuRecognitionBatch);
        var retry = Check(hardware, "后端报告资源分配失败时允许一次降载重试", s => s.RetryOom);
        var reuse = Check(hardware, "同批次复用模型进程", s => s.ReuseWorkers);
        var parallel = Check(hardware, "并行运行两个引擎", s => s.ParallelEngines);
        AddButton(hardware, "恢复设备、卸载与线程相关初始值", () =>
        {
            if (MessageBox.Show(this, "将恢复自动设备、卸载层数、CPU 线程和 Flash Attention。视觉投影恢复 CPU。", Title,
                MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            SetDevice(""); layerMode.SelectedValue = "auto"; flash.SelectedValue = ""; mainThreads.Text = "0"; threads.Text = "0"; mm.IsChecked = false;
        });

        var edge = Num(image, "输入图片长边（像素）", s => s.MaxEdge);
        var rotate = Num(image, "先应用 EXIF，再顺时针追加旋转（90° 的整数倍）", s => s.Rotate);
        var autoRotate = Check(image, "方向不明时尝试旋转，两个模型一致才采用新方向", s => s.AutoRotate);
        var side = Num(image, "PaddleOCR 检测长边（像素）", s => s.DetectionSide);
        var threshold = Num(image, "文字检测阈值（0～1）", s => s.DetectionThreshold);
        var box = Num(image, "检测框阈值（0～1）", s => s.BoxThreshold);
        var unclip = Num(image, "检测框扩展比例（正数）", s => s.Unclip);
        var score = Num(image, "字段证据最低置信度（大于 0、至 1）", s => s.MinimumScore);
        Label(image, "调整置信度会影响可用证据。金额、税号和双模型一致性继续由业务规则检查。");

        var cacheKey = Text(expert, "KV Cache K 类型（留空用框架默认）", s => s.CacheTypeK);
        var cacheValue = Text(expert, "KV Cache V 类型（留空用框架默认）", s => s.CacheTypeV);
        Label(expert, "可用类型及其与 Flash Attention 的组合由当前 llama-server 判定。");
        var context = Num(expert, "上下文长度（0 用模型和框架默认）", s => s.Context);
        var batch = Num(expert, "逻辑批大小 Batch（0 用框架默认）", s => s.Batch);
        var ubatch = Num(expert, "物理批大小 UBatch（0 用框架默认）", s => s.UBatch);
        var minImageTokens = Num(expert, "视觉 token 下限（0 用模型默认）", s => s.ImageMinTokens);
        var imageTokens = Num(expert, "视觉 token 上限（0 用模型默认）", s => s.ImageTokens);
        var temperature = Num(expert, "采样温度 Temperature（0 使用贪心解码）", s => s.Temperature);
        var topP = Num(expert, "累计采样概率 Top P（0～1）", s => s.TopP);
        var topK = Num(expert, "候选数量 Top K（非正数关闭）", s => s.TopK);
        var maxTokens = Num(expert, "最大生成 token（-1 由框架控制）", s => s.MaxTokens);
        var retryTokens = Num(expert, "明确截断后重试的 token 预算（0 禁用）", s => s.RetryMaxTokens);
        var startup = Num(expert, "单次模型加载超时（秒，0 不设应用计时器）", s => s.StartupTimeoutSeconds);
        var timeout = Num(expert, "单次推理超时（秒，0 不设应用计时器）", s => s.TimeoutSeconds);

        var profileBar = new WrapPanel();
        Form.Children.Add(profileBar);
        AddButton(profileBar, "标准识别参数", () =>
        {
            if (MessageBox.Show(this, "应用双模型实测的图像与采样起点。输入长边 2560，视觉上限 1024、下限由模型决定，温度 0、Top P 1、Top K 40。",
                Title, MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            Set(edge, defaults.MaxEdge); Set(imageTokens, defaults.ImageTokens); Set(minImageTokens, defaults.ImageMinTokens);
            Set(temperature, defaults.Temperature); Set(topP, defaults.TopP); Set(topK, defaults.TopK);
        });
        AddButton(profileBar, "全层 GPU 试用配置", () =>
        {
            if (MessageBox.Show(this, "切换为全部卸载并启用 GPU 视觉投影。此组合在 RTX 5070 Laptop 与 BF16 模型上实测过，请在当前设备上测试。",
                Title, MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            layerMode.SelectedValue = "all";
            mm.IsChecked = true;
        });
        AddButton(profileBar, "全部恢复默认", () => Apply(defaults));

        static void Set<T>(TextBox field, T value) where T : IFormattable =>
            field.Text = value.ToString(null, CultureInfo.InvariantCulture);
        AddButton(profileBar, "导入配置…", () =>
        {
            var picker = new OpenFileDialog { Filter = "OCR 配置|*.json" };
            if (picker.ShowDialog(this) != true) return;
            try { Apply(JsonSerializer.Deserialize<LocalOcrSettings>(File.ReadAllText(picker.FileName)) ?? throw new InvalidDataException("配置为空。")); }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidDataException) { Error(e.Message); }
        });
        AddButton(profileBar, "导出当前配置…", () =>
        {
            if (ReadOrWarn() is { } settings) SaveJson("ocr-settings.json", settings);
        });

        var bar = new WrapPanel();
        diagnostics.Children.Add(bar);
        var probe = AddButton(bar, "检测运行环境");
        var testMode = new ComboBox { ItemsSource = new[] { "双模型", "主模型", "复核模型" }, SelectedIndex = 0, MinWidth = 86 };
        bar.Children.Add(testMode);
        var testFiles = AddButton(bar, "测试文件…");
        var testFolder = AddButton(bar, "测试文件夹…");
        var cancel = AddButton(bar, "取消", () => testing?.Cancel());
        cancel.IsEnabled = false;
        var export = AddButton(bar, "导出当前诊断…", () =>
        {
            if (diagnosticsState.Payload is { } payload) SaveJson("ocr-diagnostics.json", payload);
        });
        export.IsEnabled = false;
        diagnostics.Children.Add(status);
        var report = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        diagnostics.Children.Add(report);
        probe.Click += (_, _) => _ = Probe();
        testFiles.Click += (_, _) => _ = Test(false);
        testFolder.Click += (_, _) => _ = Test(true);

        foreach (var entry in bindings.SelectMany(b => b.Group.Children.OfType<DockPanel>()).Distinct())
            foreach (var control in entry.Children)
                if (control is TextBox t) t.TextChanged += (_, _) => ValidateDraft();
        foreach (var choice in new[] { mode, devices, flash, variant, layerMode }) choice.SelectionChanged += (_, _) => ValidateDraft();
        variant.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => ValidateDraft()));
        foreach (var checkbox in new[] { enabled, mm, retry, reuse, parallel, autoRotate })
        {
            checkbox.Checked += (_, _) => ValidateDraft();
            checkbox.Unchecked += (_, _) => ValidateDraft();
        }
        foreach (var field in new[] { folder, model, projector, det, rec, server, python, prompt, template })
        {
            field.TextChanged += (_, _) => ValidateDraft();
            field.LostFocus += (_, _) => _ = RefreshFiles();
        }
        mode.SelectionChanged += (_, _) => _ = RefreshFiles();
        variant.SelectionChanged += (_, _) => _ = RefreshFiles();
        layerMode.SelectionChanged += (_, _) => ShowLayerMode();
        testMode.SelectionChanged += (_, _) =>
        {
            diagnosticKind = (string?)testMode.SelectedItem ?? "双模型";
            ValidateDraft();
        };

        refreshView = () => { _ = RefreshFiles(); ShowLayerMode(); ValidateDraft(); };
        refreshView();
        Closing += (_, e) => { scan?.Cancel(); if (testing is not null) { e.Cancel = true; testing.Cancel(); } };
        Buttons("保存本地 OCR 设置", () =>
        {
            if (testing is not null || ReadOrWarn() is not { } settings) return;
            Value = settings;
            DialogResult = true;
        });

        LocalOcrSettings Paths(LocalOcrSettings s) => s with
        {
            ModelMode = (string?)mode.SelectedValue ?? OcrInstallation.Mode(s), ModelDirectory = folder.Text.Trim(),
            Model = model.Text.Trim(), Projector = projector.Text.Trim(), Detection = det.Text.Trim(), Recognition = rec.Text.Trim(),
            Variant = variant.Text.Trim(), Server = server.Text.Trim(), Python = python.Text.Trim(),
            PromptFile = prompt.Text.Trim(), TemplateFile = template.Text.Trim()
        };

        LocalOcrSettings Read(bool force = false)
        {
            string selected = (string?)devices.SelectedValue ?? "";
            bool legacy = selected.StartsWith("legacy:", StringComparison.Ordinal);
            bool active = force || enabled.IsChecked == true;
            var v = Paths(initial) with
            {
                Enabled = active, Gpu = legacy ? int.Parse(selected.AsSpan(7), CultureInfo.InvariantCulture) : -1,
                Device = legacy ? "" : selected,
                GpuLayers = layerMode.SelectedValue switch
                {
                    "all" => -2, "auto" => -1, "cpu" => 0, _ => Get(layers, initial.GpuLayers)
                },
                ProjectorOnGpu = mm.IsChecked == true, FlashAttention = (string?)flash.SelectedValue ?? "",
                GpuMemoryMiB = Get(memory, initial.GpuMemoryMiB), PrimaryThreads = Get(mainThreads, initial.PrimaryThreads),
                CpuThreads = Get(threads, initial.CpuThreads), CpuRecognitionBatch = Get(cpuBatch, initial.CpuRecognitionBatch),
                RetryOom = retry.IsChecked == true, ReuseWorkers = reuse.IsChecked == true, ParallelEngines = parallel.IsChecked == true,
                MaxEdge = Get(edge, initial.MaxEdge), Rotate = Get(rotate, initial.Rotate), AutoRotate = autoRotate.IsChecked == true, DetectionSide = Get(side, initial.DetectionSide),
                DetectionThreshold = GetReal(threshold, initial.DetectionThreshold), BoxThreshold = GetReal(box, initial.BoxThreshold),
                Unclip = GetReal(unclip, initial.Unclip), MinimumScore = GetReal(score, initial.MinimumScore),
                CacheTypeK = cacheKey.Text.Trim(), CacheTypeV = cacheValue.Text.Trim(),
                Context = Get(context, initial.Context), Batch = Get(batch, initial.Batch), UBatch = Get(ubatch, initial.UBatch),
                ImageMinTokens = Get(minImageTokens, initial.ImageMinTokens), ImageTokens = Get(imageTokens, initial.ImageTokens),
                Temperature = GetReal(temperature, initial.Temperature), TopP = GetReal(topP, initial.TopP), TopK = Get(topK, initial.TopK),
                MaxTokens = Get(maxTokens, initial.MaxTokens), RetryMaxTokens = Get(retryTokens, initial.RetryMaxTokens),
                StartupTimeoutSeconds = Get(startup, initial.StartupTimeoutSeconds), TimeoutSeconds = Get(timeout, initial.TimeoutSeconds)
            };
            if (active && Equals(layerMode.SelectedValue, "manual") && v.GpuLayers <= 0)
                throw InputError(layers, "手动 GPU 卸载层数须为正整数。");
            try { v.Validate(); }
            catch (InvalidDataException e) when (v.Enabled)
            {
                var field = e.Message switch
                {
                    var m when m.Contains("纯 CPU") => layerMode,
                    var m when m.Contains("投影") => mm,
                    var m when m.Contains("UBatch") => ubatch,
                    var m when m.Contains("视觉 token") => minImageTokens,
                    var m when m.Contains("截断") => retryTokens,
                    var m when m.Contains("超时") => v.StartupTimeoutSeconds is < 0 or > 4294966 ? startup : timeout,
                    var m when m.Contains("旋转") => rotate,
                    var m when m.Contains("Temperature") => v.Temperature < 0 ? temperature : topP,
                    var m when m.Contains("置信度") => v.MinimumScore is <= 0 or > 1 ? score :
                        v.DetectionThreshold is < 0 or > 1 ? threshold : v.BoxThreshold is < 0 or > 1 ? box : unclip,
                    _ => null as FrameworkElement
                };
                if (field is not null) invalid = field;
                throw;
            }
            return v;

            int Get(TextBox field, int fallback) => int.TryParse(field.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                ? value : active ? throw InputError(field, $"{field.Tag}需要整数。") : fallback;
            double GetReal(TextBox field, double fallback) => double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value)
                ? value : active ? throw InputError(field, $"{field.Tag}需要有限数字。") : fallback;
        }

        InvalidDataException InputError(FrameworkElement field, string message)
        {
            invalid = field;
            return new(message);
        }

        void ShowLayerMode() =>
            manualLayers.Visibility = Equals(layerMode.SelectedValue, "manual") ? Visibility.Visible : Visibility.Collapsed;

        void ValidateDraft()
        {
            if (invalid is Control previous) previous.ClearValue(Control.BorderBrushProperty);
            invalid = null;
            try
            {
                var current = Read();
                validation.Text = current.Enabled ? "" : "OCR 已关闭。无法解析的数字保留此前的值。";
                bool valid = diagnosticsState.IsCurrent(current with { Enabled = true }, diagnosticKind);
                status.Text = valid ? $"报告对应当前配置和检测类型（{diagnosticKind}）。" : diagnosticsState.Payload is null
                    ? "尚无诊断报告。" : "历史诊断报告。类型或配置已变更，或新测试尚未完成。";
                export.IsEnabled = valid && testing is null;
            }
            catch (InvalidDataException e)
            {
                validation.Text = e.Message;
                if (invalid is Control field) field.BorderBrush = Brushes.Firebrick;
                export.IsEnabled = false;
                status.Text = diagnosticsState.Payload is null ? "" : "历史诊断报告。当前设置有待修正的输入。";
            }
        }

        LocalOcrSettings? ReadOrWarn(bool force = false)
        {
            try { return Read(force); }
            catch (InvalidDataException e)
            {
                if (invalid is { } field)
                {
                    if (field is Control control) control.BorderBrush = Brushes.Firebrick;
                    for (DependencyObject? parent = field; parent is not null; parent = LogicalTreeHelper.GetParent(parent))
                        if (parent is Expander group) group.IsExpanded = true;
                    field.BringIntoView();
                    field.Focus();
                }
                Error(e.Message);
                return null;
            }
        }

        async Task RefreshFiles()
        {
            var draft = Paths(initial);
            string profile = OcrInstallation.Mode(draft);
            builtInPaths.Visibility = profile == "built-in" ? Visibility.Visible : Visibility.Collapsed;
            customFolder.Visibility = profile == "built-in" ? Visibility.Collapsed : Visibility.Visible;
            advancedPaths.Visibility = profile == "expert" ? Visibility.Visible : Visibility.Collapsed;
            scan?.Cancel();
            using var cts = new CancellationTokenSource();
            scan = cts;
            var scanToken = cts.Token;
            readiness.Text = "正在读取模型候选…";
            try
            {
                var summary = await Task.Run(() =>
                {
                    var resolved = OcrInstallation.Resolve(draft, token: scanToken);
                    var variants = OcrInstallation.Variants(OcrInstallation.ModelsDirectory(draft), scanToken).ToArray();
                    var header = File.Exists(resolved.Model) ? GgufModel.Read(resolved.Model, scanToken) : null;
                    string Describe(string name, string path, bool exists) => $"{name} · {(exists ? "找到候选" : "缺失")} · {path}";
                    var components = new[] { Describe("主模型", resolved.Model, File.Exists(resolved.Model)),
                        Describe("视觉投影", resolved.Projector, File.Exists(resolved.Projector)),
                        Describe("检测", resolved.Detection, OcrInstallation.HasPaddleModel(resolved.Detection)),
                        Describe("识别", resolved.Recognition, OcrInstallation.HasPaddleModel(resolved.Recognition)),
                        Describe("llama-server", resolved.Server, File.Exists(resolved.Server)),
                        Describe("Python", resolved.Python, File.Exists(resolved.Python)) };
                    return (resolved, variants, header, components);
                }, scanToken).WaitAsync(scanToken);
                if (scan != cts) return;
                var (resolved, variants, header, components) = summary;
                if (variant.ItemsSource is not IEnumerable<string> previous || !previous.SequenceEqual(variants))
                {
                    variant.ItemsSource = variants;
                    variant.Text = draft.Variant;
                }
                readiness.Text = resolved.ModelResolutionIssue ?? resolved.VerificationResolutionIssue ??
                    (components.Any(c => c.Contains(" · 缺失 · ")) ? "本地 OCR 组件不齐，详见模型管理。" :
                    "已发现候选。模型与投影器的兼容性由实际加载和图像测试确认。");
                string[] inactive = profile == "expert" ? [] : new[] { draft.Model, draft.Projector, draft.Detection, draft.Recognition }
                    .Concat(profile == "built-in" ? [draft.ModelDirectory] : Array.Empty<string>()).Where(path => path.Length > 0).ToArray();
                componentList.Text = "当前解析路径\n" + string.Join(Environment.NewLine, components) +
                    (header is null ? "" : $"\nGGUF v{header.FormatVersion} · {header.Name} · {header.Architecture} · 模型层 {header.Layers} · {header.Quantization}") +
                    (inactive.Length == 0 ? "" : "\n已保存、当前模式未使用的路径\n" + string.Join(Environment.NewLine, inactive));
            }
            catch (OperationCanceledException) { if (scan == cts) readiness.Text = "目录扫描已取消。"; }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
            { if (scan == cts) readiness.Text = "无法解析模型路径：" + e.Message; }
            finally { if (scan == cts) scan = null; }
        }

        async Task Probe()
        {
            if (testing is not null || ReadOrWarn(true) is not { } draft) return;
            using var cts = new CancellationTokenSource();
            SetBusy(cts);
            diagnosticKind = "环境";
            diagnosticsState.Begin();
            report.Text = "正在检测运行环境…";
            try
            {
                var resolved = await ResolveForDiagnosis(draft, cts.Token);
                string llama = await Inspect(() => LocalInvoiceOcr.ProbeServer(resolved, cts.Token));
                var detected = llama.Split('\n').Select(line => Regex.Match(line, @"^\s+([^\s:]+):\s+(.+)$")).Where(m => m.Success)
                    .Select(m => new Option(m.Groups[1].Value, $"{m.Groups[1].Value} · {m.Groups[2].Value.Trim()}")).ToArray();
                var old = (string?)devices.SelectedValue ?? "";
                deviceChoices = [new("", "自动 · 使用底层设备枚举"), .. detected];
                if (old.StartsWith("legacy:", StringComparison.Ordinal) && detected.Any(d => d.Value == "CUDA" + old[7..]))
                    report.Text = "已找到旧设置对应的设备，当前仍保留旧设置值。";
                SetDevice(old);
                string paddle = await Inspect(() => LocalInvoiceOcr.ProbePython(resolved, Worker(), cts.Token));
                report.Text = $"llama-server\n{llama}\n\nPython / PaddleOCR\n{paddle}";
                previousReport = report.Text;
                diagnosticsState.Complete(draft, "环境", new { Configuration = draft, Resolved = resolved, Engine = "环境", Llama = llama, Paddle = paddle });
            }
            catch (OperationCanceledException) { ShowInterrupted("检测已取消。"); }
            catch (Exception e) { ShowInterrupted(e.Message); }
            finally { SetBusy(null); ValidateDraft(); }

            async Task<string> Inspect(Func<Task<string>> action)
            {
                try { return await action(); }
                catch (OperationCanceledException) when (!cts.IsCancellationRequested) { return "检测超时。"; }
                catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { return e.Message; }
            }
        }

        async Task Test(bool entireFolder)
        {
            if (testing is not null || ReadOrWarn(true) is not { } draft) return;
            string? folderPath = null;
            string[] files = [];
            if (entireFolder)
            {
                var picker = new OpenFolderDialog { InitialDirectory = Path.GetDirectoryName(lastSample) };
                if (picker.ShowDialog(this) != true) return;
                folderPath = picker.FolderName;
            }
            else
            {
                var picker = new OpenFileDialog { Multiselect = true, FileName = lastSample ?? "",
                    Filter = "发票样本|*.pdf;*.jpg;*.jpeg;*.png;*.tif;*.tiff;*.webp" };
                if (picker.ShowDialog(this) != true) return;
                files = picker.FileNames;
            }
            int engine = testMode.SelectedIndex;
            using var cts = new CancellationTokenSource();
            SetBusy(cts);
            string testKind = (string?)testMode.SelectedItem ?? "双模型";
            diagnosticKind = testKind;
            diagnosticsState.Begin();
            report.Text = "正在准备诊断…";
            var systemBefore = SystemResources.Read();
            try
            {
                var token = cts.Token;
                if (folderPath is not null)
                {
                    string[] extensions = [".pdf", ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".webp"];
                    files = await Task.Run(() =>
                    {
                        var matches = new List<string>();
                        foreach (string path in Directory.EnumerateFiles(folderPath))
                        {
                            token.ThrowIfCancellationRequested();
                            if (extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) matches.Add(path);
                        }
                        return matches.Order().ToArray();
                    }, token).WaitAsync(token);
                }
                if (files.Length == 0) { ShowInterrupted("未找到可测试的发票文件。"); return; }
                lastSample = files[0];
                var resolved = await ResolveForDiagnosis(draft, token);
                report.Text = $"正在测试 {files.Length} 份文件…";
                var results = await Task.Run(() =>
                {
                    using var ocr = new LocalInvoiceOcr(resolved, new OcrImageReader(pdf, draft.Rotate), Worker());
                    var readings = new List<(int Index, Recognition? Result, string? Error)>();
                    for (int i = 0; i < files.Length; i++)
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        try
                        {
                            var bytes = Batch.ReadSnapshot(files[i], cts.Token);
                            readings.Add((i + 1, ocr.TestImage(bytes, Path.GetExtension(files[i]).Equals(".pdf", StringComparison.OrdinalIgnoreCase),
                                engine == 1, engine == 2, cts.Token), null));
                        }
                        catch (Exception e) when (LocalInvoiceOcr.IsImageError(e))
                        { readings.Add((i + 1, null, e.Message)); }
                    }
                    return readings;
                });
                var systemAfter = SystemResources.Read();
                var system = new
                {
                    AverageCpuPercent = SystemResources.CpuPercent(systemBefore, systemAfter),
                    CpuScope = SystemResources.CpuScope,
                    PhysicalMemoryTotalBytes = systemAfter?.MemoryTotal,
                    PhysicalMemoryAvailableBytesAtStart = systemBefore?.MemoryAvailable,
                    PhysicalMemoryAvailableBytesAtEnd = systemAfter?.MemoryAvailable
                };
                string cpuText = system.AverageCpuPercent is double usage ? $"{usage:F1}%" : "不可用";
                string memoryText = systemAfter is { MemoryTotal: > 0 } memory
                    ? $"{memory.MemoryAvailable / 1048576d:F0}/{memory.MemoryTotal / 1048576d:F0} MiB" : "不可用";
                report.Text = $"测试期间 {system.CpuScope} CPU 平均 {cpuText} · 结束时系统可用/物理内存 {memoryText}\n" +
                    "进程 GPU 专用和共享占用请查看测量脚本报告。\n\n" + string.Join("\n\n", results.Select(r => $"样本 {r.Index}\n" +
                    (r.Result is { } result ? WorkspaceView.DescribeLocal(result) + "\n" + string.Join("\n", result.Reasons) : r.Error)));
                previousReport = report.Text;
                diagnosticsState.Complete(draft, testKind, new
                {
                    Configuration = draft, Resolved = resolved, Engine = testKind, System = system,
                    Results = results.Select(r => new { r.Index, ReadFailure = r.Error is not null,
                        Result = SafeResult(r.Result) }).ToArray()
                });
            }
            catch (OperationCanceledException) { ShowInterrupted("测试已取消。"); }
            catch (Exception e) { ShowInterrupted(e.Message); }
            finally { SetBusy(null); ValidateDraft(); }
        }

        void ShowInterrupted(string statusText) =>
            report.Text = previousReport is null ? statusText : statusText + "\n\n历史诊断报告\n" + previousReport;

        static object? SafeResult(Recognition? result) => result is null ? null : new
        {
            result.State, result.Version, result.Local?.PreparationMs, Main = Safe(result.Local?.Xiaomi),
            Verification = Safe(result.Local?.Paddle),
            Pages = result.Local?.Pages?.Select(page => new { page.Page, Result = SafeResult(page.Result) }).ToArray()
        };

        static object? Safe(OcrReading? reading) => reading is null ? null :
            new { reading.Engine, reading.Failed, reading.ElapsedMs, reading.PeakWorkingSetBytes, reading.Execution };
        static Task<LocalOcrSettings> ResolveForDiagnosis(LocalOcrSettings draft, CancellationToken token) =>
            Task.Run(() => OcrInstallation.Resolve(draft, token: token), token).WaitAsync(token);

        static string Worker() => Path.Combine(AppContext.BaseDirectory, "Ocr", "paddle_worker.py");

        void SetBusy(CancellationTokenSource? source)
        {
            testing = source;
            probe.IsEnabled = testFiles.IsEnabled = testFolder.IsEnabled = source is null;
            cancel.IsEnabled = source is not null;
            if (source is not null) export.IsEnabled = false;
        }

        void SaveJson(string file, object data)
        {
            var picker = new SaveFileDialog { FileName = file, Filter = "JSON|*.json" };
            if (picker.ShowDialog(this) != true) return;
            try { File.WriteAllText(picker.FileName, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true })); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Error(e.Message); }
        }

        void Apply(LocalOcrSettings config)
        {
            initial = config;
            foreach (var binding in bindings) binding.Set(config);
            refreshView?.Invoke();
        }

        static string DeviceValue(LocalOcrSettings s) => s.Gpu >= 0 ? $"legacy:{s.Gpu}" : s.Device;
        void SetDevice(string selected)
        {
            if (!deviceChoices.Any(item => item.Value == selected))
                deviceChoices.Add(new(selected, selected.StartsWith("legacy:", StringComparison.Ordinal)
                    ? $"旧设置 · CUDA{selected[7..]}" : selected + "（待检测）"));
            devices.ItemsSource = deviceChoices.ToArray();
            devices.SelectedValue = selected;
        }

        StackPanel Group(string title, bool expanded = false)
        {
            var panel = new StackPanel { Margin = new Thickness(12, 4, 0, 8) };
            Form.Children.Add(new Expander { Header = title, Content = panel, IsExpanded = expanded, Margin = new Thickness(0, 6, 0, 0) });
            if (!expanded) AddButton(panel, "恢复本组默认", () =>
            {
                foreach (var binding in bindings.Where(b => b.Group == panel || panel.Children.Contains(b.Group))) binding.Set(defaults);
                refreshView?.Invoke();
            });
            return panel;
        }

        TextBox PathBox(Panel group, string label, Func<LocalOcrSettings, string> get, string? filter = null)
        {
            var panel = new StackPanel();
            var input = PathField(label, get(initial), filter, panel);
            AddReset(group, panel, s => input.Text = get(s));
            return input;
        }

        TextBox Text(Panel group, string label, Func<LocalOcrSettings, string> get)
        {
            Label(group, label);
            var input = new TextBox { Text = get(initial) };
            AutomationName(input, label);
            AddReset(group, input, s => input.Text = get(s));
            return input;
        }

        TextBox Num<T>(Panel group, string label, Func<LocalOcrSettings, T> get) where T : IFormattable
        {
            Label(group, label);
            string Format(LocalOcrSettings settings) => get(settings).ToString(null, CultureInfo.InvariantCulture);
            var input = new TextBox { Text = Format(initial), Tag = label, ToolTip = $"默认值 {Format(defaults)}" };
            AutomationName(input, label);
            AddReset(group, input, s => input.Text = Format(s));
            return input;
        }

        CheckBox Check(Panel group, string label, Func<LocalOcrSettings, bool> get)
        {
            var input = new CheckBox { Content = label, IsChecked = get(initial) };
            AddReset(group, input, s => input.IsChecked = get(s));
            return input;
        }

        ComboBox Choice(Panel group, string label, Option[] options, string value, Func<LocalOcrSettings, string> get)
        {
            Label(group, label);
            var input = new ComboBox { ItemsSource = options, DisplayMemberPath = nameof(Option.Label),
                SelectedValuePath = nameof(Option.Value), SelectedValue = value };
            AutomationName(input, label);
            AddReset(group, input, s => input.SelectedValue = get(s));
            return input;
        }

        void AddReset(Panel panel, FrameworkElement input, Action<LocalOcrSettings> set)
        {
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var reset = AddButton(line, "默认", () => set(defaults));
            DockPanel.SetDock(reset, Dock.Right);
            line.Children.Add(input);
            panel.Children.Add(line);
            bindings.Add((panel, set));
        }
    }

    internal sealed class DiagnosticState
    {
        private LocalOcrSettings? configuration;
        private string? kind;
        private bool completed;
        internal object? Payload { get; private set; }

        internal void Begin() => completed = false;

        internal void Complete(LocalOcrSettings settings, string type, object payload)
        {
            configuration = settings;
            kind = type;
            Payload = payload;
            completed = true;
        }

        internal bool IsCurrent(LocalOcrSettings settings, string type) =>
            completed && configuration == settings && kind == type;
    }

    private record Option(string Value, string Label);

    private static Button AddButton(Panel panel, string label, Action? run = null)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 4), HorizontalAlignment = HorizontalAlignment.Left };
        if (run is not null) button.Click += (_, _) => run();
        panel.Children.Add(button);
        return button;
    }

    private static void Label(Panel panel, string text) =>
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });

    private void ShowText(string title, string text)
    {
        new Window { Owner = this, Title = title, Width = 680, Height = 500, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto } }.ShowDialog();
    }

    private async Task EditFile(TextBox field, bool isTemplate)
    {
        string original = field.Text.Trim();
        string content;
        try
        {
            content = original.Length == 0 ? "" :
                await Task.Run(() => File.ReadAllText(Path.GetFullPath(original, AppContext.BaseDirectory)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Error(e.Message);
            return;
        }

        if (!IsVisible) return;
        var editor = new OcrTextEditor(content, isTemplate) { Owner = this };
        if (editor.ShowDialog() == true) field.Text = editor.FilePath;
    }

    private sealed class OcrTextEditor : FormDialog
    {
        public string FilePath { get; private set; } = "";

        public OcrTextEditor(string content, bool isTemplate)
            : base(isTemplate ? "编辑 Jinja 模板" : "编辑补充提示词", 740, 620)
        {
            var field = Field(isTemplate ? "保存后可通过主模型测试检查模板。" : "补充要求与内置输出协议一同提交。", content);
            field.AcceptsReturn = true;
            field.TextWrapping = TextWrapping.Wrap;
            field.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            field.Height = 420;
            Buttons("保存到文件…", () =>
            {
                if (string.IsNullOrWhiteSpace(field.Text)) { Error("内容为空。可在模型管理中恢复默认。"); return; }
                var picker = new SaveFileDialog { FileName = isTemplate ? "ocr-template.jinja" : "ocr-prompt.txt",
                    Filter = isTemplate ? "Jinja|*.jinja;*.j2;*.txt" : "文本|*.txt" };
                if (picker.ShowDialog(this) != true) return;
                try
                {
                    File.WriteAllText(picker.FileName, field.Text);
                    FilePath = picker.FileName;
                    DialogResult = true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Error(e.Message); }
            });
        }
    }

    private sealed record SystemResources(long Idle, long Kernel, long User, ulong MemoryTotal, ulong MemoryAvailable)
    {
        public static string CpuScope => GetActiveProcessorGroupCount() > 1 ? "当前处理器组" : "系统";

        public static SystemResources? Read()
        {
            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (!GetSystemTimes(out long idle, out long kernel, out long user) || !GlobalMemoryStatusEx(ref memory)) return null;
            return new(idle, kernel, user, memory.Total, memory.Available);
        }

        public static double? CpuPercent(SystemResources? before, SystemResources? after)
        {
            if (before is null || after is null) return null;
            long total = after.Kernel - before.Kernel + after.User - before.User;
            long idle = after.Idle - before.Idle;
            return total > 0 && idle >= 0 && idle <= total ? 100d * (total - idle) / total : null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, Load;
            public ulong Total, Available, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory);
        [DllImport("kernel32.dll")]
        private static extern ushort GetActiveProcessorGroupCount();
    }

    private TextBox PathField(string label, string value, string? filter = null, Panel? parent = null,
        string? help = null, Func<string>? startAt = null)
    {
        parent ??= Form;
        var line = new DockPanel();
        var browse = new Button { Content = "浏览…" };
        DockPanel.SetDock(browse, Dock.Right);
        line.Children.Add(browse);
        var fields = new StackPanel();
        line.Children.Add(fields);
        parent.Children.Add(line);
        var input = Field(label, value, parent: fields);
        if (help is not null)
            fields.Children.Add(new TextBlock
            {
                Text = help, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -4, 0, 10)
            });
        browse.Click += async (_, _) =>
        {
            var location = input.Text.Trim();
            if (location.Length == 0) location = startAt?.Invoke() ?? "";
            string directory;
            try
            {
                directory = await Task.Run(() => Directory.Exists(location) ? location : ExistingDirectory(Path.GetDirectoryName(location)));
            }
            catch (ArgumentException) { directory = ""; }
            if (!IsVisible) return;
            if (filter is null)
            {
                var picker = new OpenFolderDialog { Title = "选择" + label, InitialDirectory = directory };
                if (picker.ShowDialog(this) == true) input.Text = picker.FolderName;
            }
            else
            {
                var picker = new OpenFileDialog { Title = "选择" + label, Filter = filter, InitialDirectory = directory };
                if (picker.ShowDialog(this) == true) input.Text = picker.FileName;
            }
        };
        return input;

        static string ExistingDirectory(string? directory) => Directory.Exists(directory) ? directory! : "";
    }
}
