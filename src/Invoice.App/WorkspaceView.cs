using System.ComponentModel;
using System.Globalization;
using System.Windows.Media;
using Invoice.Core;

namespace Invoice.App;

public sealed class WorkspaceView : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    private InvoiceRow? selected;
    public InvoiceRow? Selected
    {
        get => selected;
        set
        {
            if (ReferenceEquals(selected, value)) return;
            selected = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
            PropertyChanged?.Invoke(this, new(nameof(HasSelection)));
            PropertyChanged?.Invoke(this, new(nameof(Detail)));
        }
    }
    public IReadOnlyList<InvoiceRow> Rows { get; private set; } = [];
    public Job? Job { get; private set; }
    public bool Idle { get; private set; } = true;
    public bool BusyNow => !Idle;
    public bool CanPause { get; private set; }
    public bool CanResume => Job is { Finished: false };
    public bool HasJob => Job is not null;
    public bool HasRows => Rows.Count > 0;
    public bool Finished => Job?.Finished == true;
    public bool HasSelection => Selected is not null;
    public bool HasPendingReview => Idle && Finished && Rows.Any(NeedsReview);

    internal static bool CanReview(InvoiceRow row) =>
        row.Hash is not null && !row.FileOperationPending &&
        row.Validation is not (ValidationState.Stale or ValidationState.AwaitingScan) &&
        row.Automatic?.IsDefiniteMultiple != true;

    internal static bool NeedsReview(InvoiceRow row) =>
        CanReview(row) && (row.HasUnresolvedMultipleRisk || row.Validation == ValidationState.Conflict ||
            row.Validation == ValidationState.Pending && (row.Review is not null ||
                row.Automatic?.State is RecognitionState.Review or RecognitionState.NeedsOcr or RecognitionState.LocalDisputed or
                    RecognitionState.OcrUnavailable or RecognitionState.OcrFailed or RecognitionState.CloudFailed ||
                row.Automatic?.HasUsableCore == true && row.Fields.BuyerTaxId is null && !row.Fields.BuyerTaxIdAbsent));
    public string BriefSummary { get; private set; } = "选择文件夹即可开始整理。可按需设置购方税号。";
    public string Summary { get; private set; } = "";
    public string RecoveryDetails => Job?.RecoveryDeferredPaths is { Length: > 0 } paths
        ? "下列路径因待恢复文件操作跳过。保护解除后请重新扫描。\n" + string.Join("\n", paths) : "";
    public string Activity { get; private set; } = "";
    public int Processed { get; private set; }
    public int ProgressMaximum { get; private set; } = 1;
    public bool Indeterminate { get; private set; }
    public ImageSource? Preview { get; private set; }
    public string PreviewMessage { get; private set; } = "选择文件以查看预览";
    public int PageIndex { get; private set; }
    private int PageCount { get; set; }
    public bool HasMultiplePages => PageCount > 1;
    public bool HasPreviousPage => PageIndex > 0;
    public bool HasNextPage => PageIndex + 1 < PageCount;
    public string PageLabel => PageCount == 0 ? "" : $"{PageIndex + 1} / {PageCount}";
    public string Detail => Selected is { } row ? Describe(row) : "选择文件以查看字段和处理记录。";

    public void Load(Job? job, IReadOnlyList<InvoiceRow> rows)
    {
        Job = job;
        Rows = rows;
        if (job is null)
        {
            BriefSummary = "选择文件夹即可开始整理。可按需设置购方税号。";
            Summary = "";
            Refresh();
            return;
        }
        int Count(ValidationState state) => rows.Count(r => r.Validation == state);
        int Label(string status) => rows.Count(r => r.Status == status);
        var qualified = rows.Where(r => r.IsQualified).ToArray();
        var total = Normalize.Money(qualified.Sum(r => r.Fields.TotalAmount!.Value));
        int files = rows.Select(r => r.SourceId).Distinct().Count();
        int invoices = rows.Where(r => r.HasConfirmed(ConfirmedFields.Identity)).Select(r => InvoiceRules.Identity(r.Fields))
            .OfType<string>().Distinct(StringComparer.Ordinal).Count();
        string mode = job.Settings.RecognitionMode switch { RecognitionMode.CloudFirst => "云端优先", RecognitionMode.LocalOnly => "仅本地", _ => "智能自动" };
        BriefSummary = rows.Count == 0 ? (job.Finished ? "此任务没有找到支持的发票文件。" : "任务尚未完成，可以继续整理。") :
            job.Finished ? $"{mode} · {files} 个文件 · 已识别 {invoices} 张发票    合格 {qualified.Length} 张（¥{total}）    未纳入汇总 {rows.Count - qualified.Length} 条" :
            $"本轮已核对合格 {qualified.Length} 份（¥{total}），待核对历史记录 {Count(ValidationState.AwaitingScan)} 份。任务完成后可导出。";
        var targets = Normalize.SplitTargetTaxIds(job.Settings.BuyerTaxId);
        string taxSummary = targets.Length switch { 0 => "未设置", 1 => targets[0], _ => $"{targets.Length} 个" };
        Summary = $"任务税号 {taxSummary}    税号异常 {Count(ValidationState.TaxMismatch)}    " +
            $"原生 {rows.Count(r => r.Automatic?.State == RecognitionState.Native)}    本地一致 {rows.Count(r => r.Automatic?.State == RecognitionState.LocalConsensus)}    云端 {rows.Count(r => r.Automatic?.State == RecognitionState.Cloud)}    " +
            $"待 OCR {Label("待 OCR") + Label("OCR 模型未配置或不可用")}   待复核 {rows.Count(r => NeedsReview(r) || r.Automatic?.IsDefiniteMultiple == true)}   " +
            $"重复 {Count(ValidationState.DuplicateFile) + Count(ValidationState.DuplicateInvoice)}   " +
            $"失败／失效 {Label("读取或解析失败") + Count(ValidationState.Stale)}   " +
            $"已重命名 {rows.Count(r => r.Move == MoveState.Renamed && r.NameAdvice.Length == 0)}   " +
            $"文件名需处理 {rows.Count(r => r.NameAdvice.Length > 0)}   文件操作异常 {rows.Count(r => r.FileOperationPending || r.Move == MoveState.Failed)}";
        int outdated = Label("旧版云端结果待更新");
        if (outdated > 0) Summary += $"   旧版云端待更新 {outdated}";
        if (job.RecoveryDeferredPaths is { Length: > 0 } skipped)
            Summary += $"\n曾跳过 {skipped.Length} 个待恢复路径。悬停查看路径，也可在 Excel 处理日志中查询。";
        Refresh();
    }
    public void Busy(bool busy, bool canPause = false)
    {
        Idle = !busy;
        CanPause = canPause;
        Indeterminate = busy;
        if (busy)
        {
            Processed = 0;
            ProgressMaximum = 1;
        }
        Refresh();
    }
    public void Report(BatchProgress progress)
    {
        Indeterminate = progress.Total == 0;
        Processed = progress.Processed;
        ProgressMaximum = Math.Max(1, progress.Total);
        Activity = progress.Total == 0 ? progress.Message : $"已处理 {progress.Processed} / {progress.Total}  {progress.Message}";
        PropertyChanged?.Invoke(this, new(nameof(Indeterminate)));
        PropertyChanged?.Invoke(this, new(nameof(Processed)));
        PropertyChanged?.Invoke(this, new(nameof(ProgressMaximum)));
        PropertyChanged?.Invoke(this, new(nameof(Activity)));
    }
    public void Status(string message)
    {
        Activity = message;
        PropertyChanged?.Invoke(this, new(nameof(Activity)));
    }

    public void ShowBatchOutcome(IReadOnlyList<string> warnings)
    {
        string message = Job?.Finished != true ? "任务尚未完成，请继续整理并重新核对。" :
            Rows.Any(row => row.Move == MoveState.Failed || row.FileOperationPending) ? "扫描结束，请处理文件操作失败或待恢复的记录。" :
            warnings.Count > 0 ? "扫描结束，请查看提示。" : "处理完成，可复核、导出或重命名。";
        Status(string.Join(" ", warnings.Prepend(message)));
    }
    public void ShowPage(ImageSource? image, string message, int index, int count)
    {
        Preview = image;
        PreviewMessage = message;
        PageIndex = index;
        PageCount = count;
        Refresh();
    }

    internal static string DescribeLocal(Recognition recognition)
    {
        var local = recognition.Local;
        var lines = new List<string> { recognition.State == RecognitionState.LocalConsensus ? "本地双模型一致" : "本地 OCR 详情" };
        if (local?.ContentRotation is int angle) lines.Add($"按票面复识确认额外旋转 {angle}°");
        if (local?.PreparationMs is long prepare) lines.Add($"图像预处理 {prepare / 1000d:F3} 秒");
        if (local?.Pages is { Length: > 0 } pages)
            foreach (var item in pages)
            {
                lines.Add($"\n来源页/帧 {item.Page}");
                lines.Add(DescribeLocal(item.Result));
                lines.AddRange(item.Result.Reasons);
            }
        if (local?.Image is { } page)
        {
            var source = page.PdfBounds is { IsValid: true } bounds
                ? $"PDF 可见页框 {bounds.Width:F1} × {bounds.Height:F1} pt · PDF 旋转 {page.PdfRotation}°"
                : $"原始 {page.SourceWidth} × {page.SourceHeight} px · EXIF 方向 {page.Orientation}";
            lines.Add($"第 {page.Page} 页 · 输入 {page.Width} × {page.Height} px · {source} · 追加旋转 {page.ExtraRotation}°");
        }
        foreach (var reading in new[] { local?.Xiaomi, local?.Paddle })
        {
            if (reading is null) continue;
            var f = reading.Fields;
            lines.Add($"\n{reading.Engine} · {reading.Device}" +
                (reading.ElapsedMs is long ms ? $" · {ms / 1000d:F1} 秒" : "") +
                (reading.PeakWorkingSetBytes is long bytes ? $" · 峰值工作集 {bytes / 1048576d:F0} MiB" : ""));
            if (reading.Execution is { } profile)
            {
                if (profile.StartupMs is long startup) lines.Add($"冷启动 / 加载 {startup / 1000d:F3} 秒");
                if (profile.InferenceMs is long inference) lines.Add($"推理 {inference / 1000d:F3} 秒" + (profile.StartupMs is null ? " · 复用模型进程" : ""));
                if (profile.GpuLayers is int layers)
                    lines.Add($"实际卸载 {layers} 层 · {profile.PciBusId ?? "PCI 地址不可用"} · 上下文 {profile.Context} · Batch / UBatch {profile.Batch}/{profile.UBatch}");
                if (profile.DriverFreeMiBAtLoad is int free) lines.Add($"加载时驱动报告可用 {free} MiB");
                if (profile.ResourceReferenceMiB is int target) lines.Add($"日志缓冲区参考目标 {target} MiB");
                if (profile.ProcessCpuTimeMs is double cpuTime) lines.Add($"进程累计 CPU 时间 {cpuTime / 1000:F2} 秒");
                if (profile.ParameterSources is { Length: > 0 } parameters) lines.AddRange(parameters);
                if (profile.ResourceFailure is { } resource) lines.Add("内存分配错误类型 " + resource);
                if (profile.RetryReason is { } retry) lines.Add(retry);
                if (profile.FinishReason is { } finish) lines.Add($"生成结束状态 {finish} · token 预算 {profile.MaxTokens}");
            }
            if (reading.Execution is { RuntimePath: { } runtime, ModelPaths: { } models })
                lines.Add($"组件  {runtime}\n模型  {string.Join(" ｜ ", models)}");
            lines.Add($"发票号码 {f.InvoiceNumber ?? "未确认"} · 开票日期 {f.InvoiceDate:yyyy-MM-dd} · 金额 {f.TotalAmount:0.00} · 购买方税号 {f.BuyerTaxId ?? "未确认"}");
            lines.AddRange(reading.Issues);
            foreach (var evidence in reading.Evidence)
            {
                lines.Add($"{evidence.Field}  {evidence.Raw}");
                foreach (int index in evidence.Blocks)
                {
                    var block = reading.Blocks[index];
                    lines.Add($"  {block.Text}{(block.EnhancedHeader ? "（增强票头）" : "")} · {block.Score:P0} · {string.Join(" ", block.Polygon.Select(p => $"({p.X}, {p.Y})"))}");
                }
            }
            if (reading.Raw.Length > 0)
                lines.Add("原始结果  " + (reading.Blocks.Length == 0 ? reading.Raw :
                    string.Join(" ｜ ", reading.Blocks.Select(b => b.Text))));
        }
        if (local?.Native is { } native)
        {
            lines.Add("\n原生解析证据");
            lines.AddRange(native.Evidence.Select(e => $"{e.Field} · {e.Raw} · 第 {e.Page} 页 ({e.Left:F0}, {e.Bottom:F0})"));
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string Describe(InvoiceRow row)
    {
        var f = row.Fields;
        var entries = new List<string>
        {
            $"{row.Status} · {row.Message}", $"原始路径  {row.OriginalPath}", $"当前路径  {row.CurrentPath}",
            $"发票号码  {f.InvoiceNumber ?? "未确认"}", $"开票日期  {f.InvoiceDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "未确认"}",
            $"价税合计  {Money(f.TotalAmount)}", $"购买方税号  {f.BuyerTaxId ?? "未确认"}",
            $"消费分类  {row.CategoryDetail}",
            $"购买方名称  {f.BuyerName ?? "未提取"}", $"销售方税号  {f.SellerTaxId ?? "未提取"}",
            $"发票类型  {f.Type ?? "未提取"}", $"发票代码  {f.Code ?? "未提取"}",
            $"不含税金额  {Money(f.NetAmount)}    税额  {Money(f.TaxAmount)}",
            $"价税合计大写  {f.UpperTotal ?? "未提取"}"
        };
        if (row.NameAdvice.Length > 0) entries.Add($"当前文件名  {row.NameAdvice}");
        if (row.SourcePages.Length > 0 || row.SourcePageCount > 1)
            entries.Add($"原件共 {row.SourcePageCount} 页/帧 · 识别 {row.SourceInvoiceCount} 张 · 当前来源页/帧 {row.SourcePages}");
        if (row.Move != MoveState.None) entries.Add($"上次文件操作  {row.FileMessage}");
        if (row.DuplicateContentOf is long first) entries.Add($"文件内容与任务内记录 #{first} 相同。");
        if (row.Export != ExportState.None) entries.Add($"Excel  {row.ExportLabel}");
        if (row.Review is { } review) entries.Add($"人工复核  {review.Time:yyyy-MM-dd HH:mm}  {review.Note}");
        if (row.Automatic is { } automatic)
        {
            entries.Add($"\n自动提取  {automatic.Source}  {automatic.Version}");
            entries.AddRange(automatic.Reasons);
            if (automatic.CloudDiagnostic is { } problem) entries.Add($"云端复核  {problem}");
            if (automatic.Local?.Native is { } native)
                entries.Add($"原生解析  {native.State} · {native.Fields.InvoiceNumber} · {Money(native.Fields.TotalAmount)} · {string.Join(" ", native.Reasons)}");
            if (automatic.Local is not null) entries.Add(DescribeLocal(automatic));
            entries.AddRange(automatic.Evidence.Select(e =>
                $"{e.Field}  {e.Raw}  （第 {e.Page} 页，{e.Left:F1}, {e.Bottom:F1} 至 {e.Right:F1}, {e.Top:F1}）"));
        }
        return string.Join(Environment.NewLine, entries);

        static string Money(decimal? amount) => amount.HasValue ? Normalize.Money(amount.Value) : "未提取";
    }
}
