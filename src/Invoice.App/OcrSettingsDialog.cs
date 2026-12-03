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
        var server = PathField("llama-server.exe（CUDA 12.4）", initial.Server, "可执行程序|*.exe");
        var model = PathField("Xiaomi-OCR-0 GGUF", initial.Model, "GGUF|*.gguf");
        var projector = PathField("视觉投影器 GGUF", initial.Projector, "GGUF|*.gguf");
        var python = PathField("PP-OCR 工作环境的 python.exe", initial.Python, "Python|python.exe");
        var det = PathField("PP-OCRv6 检测模型目录", initial.Detection);
        var rec = PathField("PP-OCRv6 识别模型目录", initial.Recognition);
        var variant = new ComboBox { ItemsSource = new[] { "medium", "small" }, SelectedItem = initial.Variant };
        Form.Children.Add(new TextBlock { Text = "PP-OCRv6 规格" });
        Form.Children.Add(variant);
        var advanced = new StackPanel();
        Form.Children.Add(new Expander { Header = "高级参数（默认值需在目标设备验证）", Content = advanced });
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
                    using var ocr = new LocalInvoiceOcr(settings with { Enabled = true }, new OcrImageReader(pdf, settings.Rotate),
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
                    reuse.IsChecked == true);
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

    private TextBox PathField(string label, string value, string? filter = null, Panel? parent = null)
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
        browse.Click += (_, _) =>
        {
            if (filter is null)
            {
                var picker = new OpenFolderDialog();
                if (picker.ShowDialog(this) == true) input.Text = picker.FolderName;
            }
            else
            {
                var picker = new OpenFileDialog { Filter = filter };
                if (picker.ShowDialog(this) == true) input.Text = picker.FileName;
            }
        };
        return input;
    }
}
