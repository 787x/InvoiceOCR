using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Invoice.Core;
using Microsoft.Win32;

namespace Invoice.App;

internal sealed class OcrSettingsDialog : FormDialog
{
    private CancellationTokenSource? testing;
    public LocalOcrSettings Value { get; private set; }

    public OcrSettingsDialog(LocalOcrSettings initial, Pdfium pdf) : base("本地 OCR 设置", 660, 720)
    {
        Value = initial;
        var enabled = Toggle("启用本地双模型 OCR", initial.Enabled);
        var readiness = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 12) };
        Form.Children.Add(readiness);
        Form.Children.Add(new TextBlock
        {
            Text = "使用软件自带模型时，下面三项都留空。只更换主识别模型时，请同时选择配套视觉模型。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        });
        TextBox? modelDirectory = null;
        LocalOcrSettings FolderSettings() => initial with { ModelDirectory = modelDirectory?.Text.Trim() ?? initial.ModelDirectory };
        var model = PathField("主识别模型", initial.Model, "GGUF 模型|*.gguf",
            help: "选择 Xiaomi-OCR-0 的权重文件，例如 Xiaomi-OCR-0.Q4_K_M.gguf。",
            startAt: () => OcrInstallation.Resolve(FolderSettings() with { Model = "" }).Model);
        var projector = PathField("配套视觉模型", initial.Projector, "GGUF 视觉模型|*.gguf",
            help: "选择与主识别模型配套的投影器，例如 mmproj-f16.gguf。",
            startAt: () => string.IsNullOrWhiteSpace(model.Text)
                ? OcrInstallation.Resolve(FolderSettings() with { Projector = "" }).Projector : model.Text.Trim());
        modelDirectory = PathField("整套模型目录", initial.ModelDirectory,
            help: "选择包含 Xiaomi-OCR-0.gguf、mmproj-f16.gguf、PP-OCRv6_medium_det_onnx 和 PP-OCRv6_medium_rec_onnx 的外层文件夹。单独指定的模型优先。",
            startAt: () => OcrInstallation.ModelsDirectory(new()));
        var advanced = new StackPanel();
        Form.Children.Add(new Expander { Header = "高级设置", Content = advanced });
        var variant = new ComboBox { ItemsSource = new[] { "medium", "small" }, SelectedItem = initial.Variant };
        var det = PathField("PP-OCRv6 检测模型目录", initial.Detection, parent: advanced,
            help: "选择文字检测模型的文件夹，里面应有 inference.onnx 和 inference.yml。",
            startAt: () => OcrInstallation.Resolve(FolderSettings() with { Detection = "", Variant = (string?)variant.SelectedItem ?? "medium" }).Detection);
        var rec = PathField("PP-OCRv6 识别模型目录", initial.Recognition, parent: advanced,
            help: "选择文字识别模型的文件夹，里面应有 inference.onnx 和 inference.yml。",
            startAt: () => OcrInstallation.Resolve(FolderSettings() with { Recognition = "", Variant = (string?)variant.SelectedItem ?? "medium" }).Recognition);
        advanced.Children.Add(new TextBlock { Text = "PP-OCRv6 规格" });
        advanced.Children.Add(variant);
        var server = PathField("自定义 llama-server.exe", initial.Server, "llama-server|*.exe", advanced,
            help: "留空使用软件自带的主识别组件。可在此选择为 MX150 编译的版本。",
            startAt: () => OcrInstallation.Resolve(initial with { Server = "" }).Server);
        var python = PathField("自定义 Python 运行环境", initial.Python, "Python|python.exe", advanced,
            help: "留空使用软件自带的复核组件。自定义时请选择已安装指定 PP-OCRv6 依赖的 python.exe。",
            startAt: () => OcrInstallation.Resolve(initial with { Python = "" }).Python);
        var restoreRuntime = new Button { Content = "恢复自带运行组件", HorizontalAlignment = HorizontalAlignment.Left };
        restoreRuntime.Click += (_, _) => { server.Clear(); python.Clear(); };
        advanced.Children.Add(restoreRuntime);
        var components = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 0, 0, 8) };
        advanced.Children.Add(components);
        UpdateReadiness();
        foreach (var field in new[] { modelDirectory, model, projector, det, rec, server, python })
            field.TextChanged += (_, _) => UpdateReadiness();
        variant.SelectionChanged += (_, _) => UpdateReadiness();
        var prompt = PathField("自定义提示词（留空用内置资源）", initial.PromptFile, "文本|*.txt", advanced);
        var template = PathField("自定义 Jinja 模板（留空用 GGUF 模板）", initial.TemplateFile, "Jinja|*.jinja;*.j2;*.txt", advanced);
        var mm = new CheckBox { Content = "视觉投影器使用 GPU", IsChecked = initial.ProjectorOnGpu };
        var retry = new CheckBox { Content = "显存不足时降低卸载层数及批大小后重试一次", IsChecked = initial.RetryOom };
        var reuse = new CheckBox { Content = "同一批次复用已加载的模型进程", IsChecked = initial.ReuseWorkers };
        advanced.Children.Add(mm);
        advanced.Children.Add(retry);
        advanced.Children.Add(reuse);

        var gpu = Number("GPU 编号（PCI 顺序，从 0 开始）", initial.Gpu);
        var layers = Number("GPU 卸载层数", initial.GpuLayers);
        var memory = Number("CUDA 缓冲区目标（MiB）", initial.GpuMemoryMiB);
        var context = Number("上下文长度", initial.Context);
        var batch = Number("Batch", initial.Batch);
        var ubatch = Number("UBatch", initial.UBatch);
        var imageTokens = Number("视觉 token 上限", initial.ImageTokens);
        var edge = Number("输入长边上限（像素）", initial.MaxEdge);
        var rotate = Number("归一化后顺时针旋转角度（0/90/180/270）", initial.Rotate);
        var temperature = Number("Temperature", initial.Temperature);
        var topP = Number("Top P", initial.TopP);
        var topK = Number("Top K", initial.TopK);
        var maxTokens = Number("最大生成 token 数", initial.MaxTokens);
        var timeout = Number("单引擎超时时间（秒）", initial.TimeoutSeconds);
        var threads = Number("CPU 线程数", initial.CpuThreads);
        var cpuBatch = Number("CPU 文本识别批大小", initial.CpuRecognitionBatch);
        var side = Number("文字检测长边上限（像素）", initial.DetectionSide);
        var threshold = Number("文字检测阈值", initial.DetectionThreshold);
        var box = Number("检测框阈值", initial.BoxThreshold);
        var unclip = Number("检测框扩展系数", initial.Unclip);
        var score = Number("字段证据最低文字置信度", initial.MinimumScore);
        var profiles = new WrapPanel();
        AddGpuProfile("显卡投影 + 12 层", "12");
        AddGpuProfile("显卡投影 + 全部层（试跑）", "99");
        advanced.Children.Add(profiles);

        void AddGpuProfile(string label, string layerCount)
        {
            var preset = new Button { Content = label };
            preset.ToolTip = "应用后先用实际发票测试正确性、耗时和显存，再保存。";
            preset.Click += (_, _) => { mm.IsChecked = true; layers.Text = layerCount; batch.Text = "128"; ubatch.Text = "64"; };
            profiles.Children.Add(preset);
        }

        var probe = new Button { Content = "选择样本并测试实际图片推理…" };
        var cancel = new Button { Content = "取消测试", IsEnabled = false };
        var bar = new WrapPanel();
        bar.Children.Add(probe);
        bar.Children.Add(cancel);
        Form.Children.Add(bar);
        var report = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Form.Children.Add(report);
        cancel.Click += (_, _) => testing?.Cancel();
        probe.Click += async (_, _) =>
        {
            if (!TryRead(out var settings)) return;
            var picker = new OpenFileDialog { Filter = "发票样本|*.pdf;*.jpg;*.jpeg;*.png;*.tif;*.tiff;*.webp" };
            if (picker.ShowDialog(this) != true) return;
            using var cts = new CancellationTokenSource();
            testing = cts;
            probe.IsEnabled = false;
            cancel.IsEnabled = true;
            report.Text = "正在运行双引擎样本测试…";
            try
            {
                var result = await Task.Run(() =>
                {
                    using var ocr = new LocalInvoiceOcr(OcrInstallation.Resolve(settings with { Enabled = true }), new OcrImageReader(pdf, settings.Rotate),
                        Path.Combine(AppContext.BaseDirectory, "Ocr", "paddle_worker.py"));
                    var version = ocr.Version(cts.Token);
                    return ocr.Recognize(Batch.ReadSnapshot(picker.FileName, cts.Token),
                        Path.GetExtension(picker.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase),
                        null, version ?? "", cts.Token);
                });
                report.Text = WorkspaceView.DescribeLocal(result) + Environment.NewLine + string.Join(Environment.NewLine, result.Reasons);
            }
            catch (OperationCanceledException) { report.Text = "测试已取消。"; }
            catch (Exception e) { report.Text = e.Message; }
            finally { testing = null; probe.IsEnabled = true; cancel.IsEnabled = false; }
        };
        Closing += (_, e) => { if (testing is not null) { e.Cancel = true; testing.Cancel(); } };
        Buttons("保存本地 OCR 设置", () =>
        {
            if (testing is not null || !TryRead(out var settings)) return;
            Value = settings;
            DialogResult = true;
        });

        void UpdateReadiness()
        {
            var resolved = OcrInstallation.Resolve(initial with
            {
                ModelDirectory = modelDirectory.Text.Trim(), Server = server.Text.Trim(), Python = python.Text.Trim(),
                Model = model.Text.Trim(), Projector = projector.Text.Trim(), Detection = det.Text.Trim(),
                Recognition = rec.Text.Trim(), Variant = (string?)variant.SelectedItem ?? "medium"
            });
            readiness.Text = !File.Exists(resolved.Server) && !string.IsNullOrWhiteSpace(server.Text)
                ? "找不到指定的 llama-server.exe。请更正路径或恢复自带运行组件。"
                : !File.Exists(resolved.Python) && !string.IsNullOrWhiteSpace(python.Text)
                    ? "找不到指定的 python.exe。请更正路径或恢复自带运行组件。"
                    : !File.Exists(resolved.Server) || !File.Exists(resolved.Python)
                        ? "需要安装带本地 OCR 的完整版。"
                        : !File.Exists(resolved.Model) || !File.Exists(resolved.Projector) ||
                            !HasPaddleModel(resolved.Detection) || !HasPaddleModel(resolved.Recognition)
                            ? "OCR 模型文件不齐。请检查上面的模型文件和目录。"
                            : "已找到本地 OCR 组件，可以选择样本试识别。";
            components.Text = $"主识别组件  {resolved.Server}\n复核组件  {resolved.Python}\n模型  {resolved.Model}\n视觉投影  {resolved.Projector}\n检测模型  {resolved.Detection}\n识别模型  {resolved.Recognition}";
        }

        static bool HasPaddleModel(string directory) =>
            File.Exists(Path.Combine(directory, "inference.onnx")) && File.Exists(Path.Combine(directory, "inference.yml"));

        bool TryRead(out LocalOcrSettings settings)
        {
            settings = initial;
            try
            {
                settings = new(enabled.IsChecked == true, server.Text.Trim(), model.Text.Trim(), projector.Text.Trim(),
                    python.Text.Trim(), det.Text.Trim(), rec.Text.Trim(), (string)variant.SelectedItem, prompt.Text.Trim(), template.Text.Trim(),
                    Int(gpu), Int(layers), mm.IsChecked == true, Int(memory), Int(context), Int(batch), Int(ubatch), Int(imageTokens),
                    Int(edge), Real(temperature), Real(topP), Int(topK), Int(maxTokens), Int(timeout), retry.IsChecked == true,
                    Int(threads), Int(side), Real(threshold), Real(box), Real(unclip), Real(score), Int(rotate), Int(cpuBatch),
                    reuse.IsChecked == true, modelDirectory.Text.Trim());
                settings.Validate();
                return true;
            }
            catch (Exception e) when (e is InvalidDataException or FormatException or OverflowException)
            {
                Error(e is InvalidDataException ? e.Message : "请检查高级参数的数字格式。");
                return false;
            }
        }

        TextBox Number(string label, IFormattable value) => Field(label, value.ToString(null, CultureInfo.InvariantCulture), parent: advanced);
        static int Int(TextBox field) => int.Parse(field.Text, CultureInfo.InvariantCulture);
        static double Real(TextBox field) => double.Parse(field.Text, CultureInfo.InvariantCulture);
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
        browse.Click += (_, _) =>
        {
            var location = input.Text.Trim();
            if (location.Length == 0) location = startAt?.Invoke() ?? "";
            var directory = Directory.Exists(location) ? location : Path.GetDirectoryName(location);
            if (filter is null)
            {
                var picker = new OpenFolderDialog { Title = "选择" + label, InitialDirectory = ExistingDirectory(directory) };
                if (picker.ShowDialog(this) == true) input.Text = picker.FolderName;
            }
            else
            {
                var picker = new OpenFileDialog { Title = "选择" + label, Filter = filter, InitialDirectory = ExistingDirectory(directory) };
                if (picker.ShowDialog(this) == true) input.Text = picker.FileName;
            }
        };
        return input;

        static string ExistingDirectory(string? directory) => Directory.Exists(directory) ? directory! : "";
    }
}
