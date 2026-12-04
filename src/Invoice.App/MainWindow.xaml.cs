using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Invoice.Core;
using Microsoft.Win32;

namespace Invoice.App;

public partial class MainWindow : Window
{
    private readonly string database;
    private readonly WorkspaceView view = new();
    private readonly Pdfium pdf = new();
    private static readonly string[] StatusChoices = ["全部状态", "合格", "购买方税号不匹配", "待 OCR", "待人工复核", "重复／冲突",
        "读取或解析失败", "文件状态已变化", "已重命名", "文件操作失败", "文件操作待恢复", "Excel 需重新导出", "待处理", "文件名需处理"];
    private CancellationTokenSource? batchCancellation;
    private CancellationTokenSource? previewCancellation;
    private Preferences preferences = new();
    private ClassicWorkspace? classic;
    private bool classicActive, changingHistory, closeRequested, syncingTaxChoices;
    private TextBox FolderBox => classicActive ? classic!.Folder : Folder;
    private TextBox TaxBox => classicActive ? classic!.TaxId : TaxId;
    private Expander TaxChoices => classicActive ? classic!.SavedTaxChoices : SavedTaxChoices;
    private WrapPanel TaxOptions => classicActive ? classic!.SavedTaxOptions : SavedTaxOptions;
    private CheckBox IncludeChildren => classicActive ? classic!.Recursive : Recursive;
    private ComboBox JobPicker => classicActive ? classic!.History : History;
    private TextBox SearchBox => classicActive ? classic!.Search : Search;
    private ComboBox StatusPicker => classicActive ? classic!.Filter : Filter;
    private ComboBox CategoryPicker => classicActive ? classic!.CategoryFilter : CategoryFilter;
    private DataGrid ResultGrid => classicActive ? classic!.Results : Results;

    public MainWindow(string database)
    {
        this.database = database;
        InitializeComponent();
        DataContext = view;
        TaxId.TextChanged += OnTaxInputChanged;
        Filter.ItemsSource = StatusChoices;
        Filter.SelectedIndex = 0;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await Operation("正在读取本地任务…", async () =>
        {
            preferences = await WithStore(store =>
            {
                new Renaming(store).Recover();
                return store.ReadPreferences();
            });
            App.Rendering(preferences.SoftwareRendering);
            SwitchLayout(preferences.ClassicLayout);
            await Reload(null, useLatest: true, loadSettings: true);
            view.Status(view.Job is { Finished: false } ? "上次任务尚未完成，可以继续整理。" : "");
        });
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!view.Idle)
        {
            e.Cancel = true;
            closeRequested = true;
            batchCancellation?.Cancel();
            view.Status("正在保存任务，完成当前操作后关闭。");
            return;
        }
        previewCancellation?.Cancel();
    }

    private async void OnFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择包含发票的文件夹", InitialDirectory = FolderBox.Text };
        if (dialog.ShowDialog(this) != true) return;
        if (view.Job is null)
        {
            FolderBox.Text = dialog.FolderName;
            return;
        }
        await Operation("正在准备新任务…", async () =>
        {
            await Reload(null, loadSettings: true);
            FolderBox.Text = dialog.FolderName;
            view.Status("已载入新任务默认设置。历史任务可从任务列表重新打开。");
        });
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        string folder = FolderBox.Text;
        string? tax = Normalize.OptionalTargetTaxIds(TaxBox.Text);
        if (!Path.IsPathFullyQualified(folder)) { Notice("请选择有效文件夹。"); return; }
        if (tax is null) { Notice(Normalize.TargetTaxIdHint); return; }
        var settings = new JobSettings(tax, IncludeChildren.IsChecked == true, preferences.AutoRename, preferences.OutputDirectory,
            preferences.Classification ?? ClassificationSettings.Defaults, preferences.RecognitionMode, preferences.MultiInvoice);
        await RunBatch(null, folder, settings);
    }

    private async void OnResume(object sender, RoutedEventArgs e)
    {
        if (view.Job is { } job) await RunBatch(job, job.Folder, job.Settings);
    }
    private void OnPause(object sender, RoutedEventArgs e)
    {
        batchCancellation?.Cancel();
        view.Status("正在暂停并保存…");
    }

    private async void OnRetryOcr(object sender, RoutedEventArgs e) => await RetryOcr(rotate: false);
    private async void OnRotateOcr(object sender, RoutedEventArgs e) => await RetryOcr(rotate: true);

    private async Task RetryOcr(bool rotate)
    {
        if (view.Selected is not { } row || view.Job is not { } job) return;
        if (preferences.LocalOcr?.Enabled == false &&
            !(rotate && job.Settings.RecognitionMode != RecognitionMode.LocalOnly && OpenCloud()?.Available == true))
        { Notice("请先在设置中启用本地 OCR。"); return; }
        if (row.FileOperationPending || row.Automatic?.State == RecognitionState.Error)
        {
            Notice("当前文件不符合本地 OCR 条件。");
            return;
        }
        int? degrees = null;
        if (rotate)
        {
            var picker = new OcrRotationDialog(row.Automatic?.OcrRotation ?? preferences.LocalOcr?.Rotate ?? 0) { Owner = this };
            if (picker.ShowDialog() != true) return;
            degrees = picker.Degrees;
        }
        await RunBatch(job, job.Folder, job.Settings, row.Id, degrees);
    }

    private sealed class OcrRotationDialog : FormDialog
    {
        public int Degrees { get; private set; }

        public OcrRotationDialog(int current) : base("旋转后重新识别", 420, 260)
        {
            var rotation = new ComboBox { ItemsSource = new[] { 0, 90, 180, 270 }, SelectedItem = (current % 360 + 360) % 360 };
            Form.Children.Add(new TextBlock { Text = "对这份文件应用 EXIF/PDF 方向后，再顺时针旋转。原文件保持原样。",
                TextWrapping = TextWrapping.Wrap });
            Form.Children.Add(rotation);
            Buttons("使用选定角度重跑", () => { Degrees = (int)rotation.SelectedItem; DialogResult = true; });
        }
    }

    private DeferredOcr OpenOcr()
    {
        var settings = preferences.LocalOcr ?? new LocalOcrSettings();
        return new(() => new(settings.Enabled ? OcrInstallation.Resolve(settings) : settings,
            new OcrImageReader(pdf, settings.Rotate), Path.Combine(AppContext.BaseDirectory, "Ocr", "paddle_worker.py")));
    }

    private sealed class DeferredOcr(Func<LocalInvoiceOcr> create) : ILocalInvoiceOcr, IInvoiceCategoryModel, IDisposable
    {
        private readonly Lazy<LocalInvoiceOcr> inner = new(create);
        public bool SupportsPageSequences => true;
        public string? Version(CancellationToken token) => inner.Value.Version(token);
        public string? ClassificationVersion(CancellationToken token) => inner.Value.ClassificationVersion(token);
        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token) =>
            inner.Value.Recognize(snapshot, pdf, native, version, token);
        public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, int? rotation, CancellationToken token) =>
            inner.Value.Recognize(snapshot, pdf, native, version, rotation, token);
        public CategoryPrediction Classify(byte[] snapshot, bool pdf, ClassificationSettings settings, CategoryEvidence evidence, CancellationToken token) =>
            inner.Value.Classify(snapshot, pdf, settings, evidence, token);
        public CategoryPrediction Classify(byte[] snapshot, bool pdf, ClassificationSettings settings, CategoryEvidence evidence, int? rotation, CancellationToken token) =>
            inner.Value.Classify(snapshot, pdf, settings, evidence, rotation, token);
        public void Dispose() { if (inner.IsValueCreated) inner.Value.Dispose(); }
    }

    private CloudInvoiceRecognition? OpenCloud() => preferences.Cloud is { } cloud
        ? new CloudInvoiceRecognition(cloud, new OcrImageReader(pdf, 0)) : null;

    private async void OnRetryCloud(object sender, RoutedEventArgs e)
    {
        await RetryCloud(ResultGrid.SelectedItems.OfType<InvoiceRow>().Select(row => row.Id));
    }

    private async void OnRetryCloudFile(object sender, RoutedEventArgs e)
    {
        var sources = ResultGrid.SelectedItems.OfType<InvoiceRow>().Select(row => row.SourceId).ToHashSet();
        await RetryCloud(view.Rows.Where(row => sources.Contains(row.SourceId)).Select(row => row.Id), wholeSource: true);
    }

    private async void OnRetryCloudPending(object sender, RoutedEventArgs e) => await RetryCloud(view.Rows
        .Where(row => row.Hash is not null && row.Automatic?.State != RecognitionState.NoInvoice &&
            (row.Validation is ValidationState.Pending or ValidationState.Conflict || row.HasUnresolvedMultipleRisk))
        .Select(row => row.Id));

    private async Task RetryCloud(IEnumerable<long> ids, bool wholeSource = false)
    {
        if (!view.Idle || view.Job is not { } job) return;
        if (OpenCloud()?.Available != true) { Notice("请先在软件设置中配置云端模型。"); return; }
        var selected = ids.ToHashSet();
        if (selected.Count == 0) { Notice("当前没有待云端复核的发票。"); return; }
        await RunBatch(job, job.Folder, job.Settings, cloudRows: selected, wholeSource: wholeSource);
    }

    private async Task RunBatch(Job? job, string folder, JobSettings settings, long? forceOcrRow = null, int? rotation = null,
        IReadOnlySet<long>? cloudRows = null, bool wholeSource = false)
    {
        using var cancellation = new CancellationTokenSource();
        batchCancellation = cancellation;
        long? id = job?.Id;
        var clock = Stopwatch.StartNew();
        long last = -100;
        IProgress<BatchProgress> progress = new Progress<BatchProgress>(view.Report);
        bool completed = false;
        await Operation("正在准备任务…", async () =>
        {
            view.Load(job is null ? null : job with { Finished = false }, []);
            var outcome = await WithStore(store =>
            {
                var renaming = new Renaming(store, new InvoiceSplitter(pdf));
                renaming.Recover();
                var active = job ?? store.AddJob(folder, settings);
                id = active.Id;
                using var ocr = OpenOcr();
                var batch = new Batch(store, new NativeRecognizer(pdf), ocr, OpenCloud());
                var updates = new ProgressAdapter(update =>
                {
                    var ticks = clock.ElapsedMilliseconds;
                    if (update.Processed == update.Total || ticks - last >= 100)
                    {
                        last = ticks;
                        progress.Report(update);
                    }
                });
                var affectedSources = cloudRows is null ? null : store.Rows(active.Id).Where(r => cloudRows.Contains(r.Id)).Select(r => r.SourceId).ToHashSet();
                var result = cloudRows is null ? batch.Run(active, updates, cancellation.Token, forceOcrRow, rotation)
                    : batch.RetryCloud(active, cloudRows, updates, cancellation.Token, wholeSource);
                if (forceOcrRow is null && result.Job.Finished && active.Settings.AutoRename && !cancellation.IsCancellationRequested)
                {
                    progress.Report(new(0, 0, "正在执行设定的自动重命名…"));
                    batch.CheckCurrent(result.Job, refreshCloud: false);
                    try
                    {
                        var initialPlan = renaming.Plan(result.Job);
                        if (affectedSources is not null)
                            initialPlan = initialPlan.Where(item => affectedSources.Contains(store.GetRow(item.Id).SourceId)).ToArray();
                        renaming.Execute(result.Job, initialPlan, cancellation.Token);
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        return new BatchResult(result.Job, [.. result.Warnings, "自动重命名已暂停，已完成的操作已保存。"]);
                    }
                }
                return result;
            });
            await Reload(id, loadSettings: true);
            view.ShowBatchOutcome(outcome.Warnings);
            completed = outcome.Job.Finished && view.Finished && !cancellation.IsCancellationRequested;
        }, canPause: true, reloadId: () => id);
        batchCancellation = null;
        if (completed && !closeRequested && cloudRows is null &&
            (settings.RecognitionMode == RecognitionMode.LocalOnly || OpenCloud()?.Available != true))
            await ReviewPending(forceOcrRow);
    }

    private async void OnTax(object sender, RoutedEventArgs e)
    {
        if (view.Job is not { } job) return;
        string? tax = Normalize.OptionalTargetTaxIds(TaxBox.Text);
        if (tax is null) { Notice(Normalize.TargetTaxIdHint); return; }
        using var cancellation = new CancellationTokenSource();
        batchCancellation = cancellation;
        await Operation("正在重新校验…", async () =>
        {
            await WithStore(store =>
            {
                new Batch(store, new NativeRecognizer(pdf), cloud: OpenCloud()).Revalidate(job, tax, cancellation.Token);
                return true;
            });
            await Reload(job.Id, loadSettings: true);
            view.Status(cancellation.IsCancellationRequested ? "已保存目标税号及已完成的结果，剩余发票可继续复核。" : tax.Length > 0 ? "已按当前税号重新校验。旧工作簿可重新导出。" :
                "已清除目标购买方税号并重新校验。旧工作簿可重新导出。");
        }, canPause: true);
        batchCancellation = null;
    }

    private async void OnHistory(object sender, SelectionChangedEventArgs e)
    {
        if (changingHistory || !view.Idle || sender != JobPicker || JobPicker.SelectedItem is not Job job || job.Id == view.Job?.Id) return;
        await Operation("正在打开历史任务…", async () =>
        {
            await Reload(job.Id, loadSettings: true);
            view.Status(job.Finished ? "已打开历史任务。" : "此任务尚未完成，可恢复继续。");
        });
    }

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        if (ResultGrid is null) return;
        var collection = CollectionViewSource.GetDefaultView(ResultGrid.ItemsSource);
        if (collection is null) return;
        string query = SearchBox?.Text.Trim() ?? "";
        int category = StatusPicker?.SelectedIndex ?? 0;
        string? consumerCategory = CategoryPicker?.SelectedIndex > 0 ? CategoryPicker.SelectedItem as string : null;
        collection.Filter = item => item is InvoiceRow row &&
            (consumerCategory is null || row.Category == consumerCategory) &&
            (query.Length == 0 || row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.CurrentPath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.Fields.InvoiceNumber?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
             row.Fields.BuyerTaxId?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) &&
            category switch
            {
                1 => row.IsQualified,
                2 => row.Validation == ValidationState.TaxMismatch,
                3 => row.Review is null && row.Automatic?.State is RecognitionState.NeedsOcr or RecognitionState.OcrUnavailable,
                4 => row.HasUnresolvedMultipleRisk || WorkspaceView.NeedsReview(row),
                5 => row.Validation is ValidationState.Conflict or ValidationState.DuplicateFile or ValidationState.DuplicateInvoice,
                6 => row.Status == "读取或解析失败",
                7 => row.Validation == ValidationState.Stale,
                8 => row.Move == MoveState.Renamed && row.NameAdvice.Length == 0,
                9 => row.Move == MoveState.Failed,
                10 => row.FileOperationPending,
                11 => row.Export == ExportState.Outdated,
                12 => row.Validation == ValidationState.AwaitingScan || row.Automatic is null,
                13 => row.NameAdvice.Length > 0,
                _ => true
            };
    }

    private void OnColumns(object sender, RoutedEventArgs e)
    {
        var visible = sender is CheckBox { IsChecked: true } ? Visibility.Visible : Visibility.Collapsed;
        NumberColumn.Visibility = TaxColumn.Visibility = SourceColumn.Visibility = ExportColumn.Visibility = visible;
    }

    private void OnExpandTaskTools(object sender, RoutedEventArgs e) => SearchTools.IsExpanded = false;
    private void OnExpandSearchTools(object sender, RoutedEventArgs e) => TaskTools.IsExpanded = false;

    private void OnViewInvoice(object sender, RoutedEventArgs e) => ShowInvoice(this);

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject element && ItemsControl.ContainerFromElement(Results, element) is DataGridRow)
            ShowInvoice(this);
    }

    private void ShowInvoice(Window owner)
    {
        if (view.Selected is not { } row) return;
        new PreviewWindow(view, row, Preview, preferences.LocalOcr?.MaxEdge is > 0 and int edge ? edge : new LocalOcrSettings().MaxEdge)
        { Owner = owner }.ShowDialog();
        previewCancellation?.Cancel();
        if (classicActive) _ = Preview(row, FirstSourcePage(row));
        else view.ShowPage(null, "", 0, 0);
    }

    private async Task Preview(InvoiceRow row, int index)
    {
        previewCancellation?.Cancel();
        using var request = new CancellationTokenSource();
        previewCancellation = request;
        view.ShowPage(null, "正在载入预览…", 0, 0);
        try
        {
            if (classicActive) await Task.Delay(75, request.Token);
            var preview = await Task.Run(() => new PreviewReader(pdf).Read(row.CurrentPath, index, request.Token, reviewRotation: row.Locations?.FirstOrDefault(location => location.Page == index + 1)?.Rotation ?? row.Automatic?.OcrRotation), request.Token);
            if (!request.IsCancellationRequested)
                view.ShowPage(preview.Image, "", Math.Clamp(index, 0, preview.Count - 1), preview.Count);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested) view.ShowPage(null, $"无法预览：{ex.Message}", 0, 0);
        }
        finally { if (previewCancellation == request) previewCancellation = null; }
    }

    private static int FirstSourcePage(InvoiceRow row) => row.Locations is { Length: > 0 } pages ? pages.Min(p => p.Page) - 1 : 0;

    private async void OnReview(object sender, RoutedEventArgs e)
    {
        if (view.Selected is not { } row || view.Job is not { } job) return;
        if (!WorkspaceView.CanReview(row))
        {
            Notice("当前文件不可确认。请检查文件状态，多张发票须先分开再重新扫描。");
            return;
        }
        var dialog = new ReviewDialog(row, pdf, categories: job.Categories) { Owner = this };
        if (dialog.ShowDialog() == true) await SaveReview(job, row.Id, dialog);
    }

    private async void OnReviewPending(object sender, RoutedEventArgs e) => await ReviewPending();

    private async Task ReviewPending(long? onlyRow = null)
    {
        if (!view.Idle || view.Job is not { Finished: true } job) return;
        var pending = view.Rows.Where(row => (onlyRow is null || row.Id == onlyRow) && WorkspaceView.NeedsReview(row))
            .Select(row => row.Id).ToArray();
        var rows = view.Rows.ToDictionary(row => row.Id);
        for (int i = 0; i < pending.Length && !closeRequested; i++)
        {
            if (!rows.TryGetValue(pending[i], out var row) || !WorkspaceView.NeedsReview(row)) continue;
            var dialog = new ReviewDialog(row, pdf, i + 1, pending.Length, job.Categories) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                if (!await SaveReview(job, row.Id, dialog)) break;
                rows = view.Rows.ToDictionary(current => current.Id);
            }
            else if (!dialog.Skipped) break;
        }
    }

    private async Task<bool> SaveReview(Job job, long rowId, ReviewDialog dialog)
    {
        bool saved = false;
        await Operation("正在保存复核并重新校验…", async () =>
        {
            await WithStore(store =>
            {
                new Batch(store, new NativeRecognizer(pdf), cloud: OpenCloud()).CompleteReview(job, rowId, dialog.Reviewed!, dialog.Note,
                    confirmedWholeDocument: dialog.ConfirmedWholeDocument, categoryChoice: dialog.CategoryChoice);
                return true;
            });
            await Reload(job.Id);
            bool associationPending = view.Rows.Any(row => row.Id == rowId && (row.ManualAssociationPending || row.CloudMatchPending));
            view.Status(associationPending ? "人工字段已保存，发票关联仍待核对。" :
                "复核已保存。若已导出，请重新导出。重命名计划需重新预览。");
            saved = true;
        });
        return saved;
    }

    private async void OnClassification(object sender, RoutedEventArgs e)
    {
        if (!view.Idle || view.Job is not { } job) return;
        var row = view.Selected;
        var defaults = preferences.Classification ?? ClassificationSettings.Defaults;
        var dialog = new InvoiceClassificationDialog(job, row, defaults.Enabled) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (dialog.Action == ClassificationAction.Manual)
        {
            if (row is null || dialog.Choice is null) return;
            await Operation("正在保存分类…", async () =>
            {
                await WithStore(store =>
                {
                    new ClassificationWorkflow(store, new NativeRecognizer(pdf)).SetManual(job, row.Id, dialog.Choice, row.Hash);
                    return true;
                });
                await Reload(job.Id);
                view.Status("人工分类已保存。可在 Excel 中重新导出更新。");
            });
            return;
        }

        long? onlyRow = dialog.Action == ClassificationAction.Selected ? row?.Id : null;
        var settings = dialog.Action == ClassificationAction.ApplyDefaults ? defaults : null;
        using var cancellation = new CancellationTokenSource();
        batchCancellation = cancellation;
        IProgress<BatchProgress> displayProgress = new Progress<BatchProgress>(view.Report);
        var clock = Stopwatch.StartNew();
        long last = -100;
        var progress = new ProgressAdapter(update =>
        {
            long now = clock.ElapsedMilliseconds;
            if (update.Processed != update.Total && now - last < 100) return;
            last = now;
            displayProgress.Report(update);
        });
        bool settingsOnly = settings?.Enabled == false;
        await Operation(settingsOnly ? "正在应用分类设置…" : "正在准备重新分类…", async () =>
        {
            var outcome = await WithStore(store =>
            {
                using var ocr = settingsOnly ? null : OpenOcr();
                try
                {
                    return new ClassificationWorkflow(store, new NativeRecognizer(pdf), ocr, OpenCloud())
                        .Reclassify(job, onlyRow, dialog.OverwriteManual, settings, progress, cancellation.Token);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return null; }
            });
            await Reload(job.Id);
            view.Status(outcome is null ? "分类已停止，已完成的修改已保存。"
                : settingsOnly ? "已保存任务分类设置。自动分类已关闭。"
                : $"分类处理结束，更新了 {outcome.Updated} 条记录。" +
                    (outcome.UnverifiedFiles > 0 ? $" {outcome.UnverifiedFiles} 个文件无法核对，请重新扫描。" : ""));
        }, canPause: !settingsOnly);
        batchCancellation = null;
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (view.Job is not { } job) return;
        var dialog = new SaveFileDialog
        {
            Title = "保存 Excel 工作簿", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx", DefaultExt = ".xlsx",
            FileName = $"发票汇总-{DateTime.Now:yyyyMMdd-HHmmss}.xlsx", OverwritePrompt = false,
            InitialDirectory = Directory.Exists(job.Settings.OutputDirectory) ? job.Settings.OutputDirectory : job.Folder
        };
        if (dialog.ShowDialog(this) != true) return;
        await Operation("正在核对文件并导出工作簿…", async () =>
        {
            await WithStore(store =>
            {
                using var ocr = OpenOcr();
                var batch = new Batch(store, new NativeRecognizer(pdf), ocr, OpenCloud());
                new ExcelExport(store, batch).Save(job, dialog.FileName);
                return true;
            });
            await Reload(job.Id);
            view.Status($"已导出  {dialog.FileName}");
        });
    }

    private async void OnRename(object sender, RoutedEventArgs e)
    {
        if (view.Job is not { } job) return;
        await Operation("正在生成重命名计划…", async () =>
        {
            var plan = await WithStore(store =>
            {
                using var ocr = OpenOcr();
                var batch = new Batch(store, new NativeRecognizer(pdf), ocr, OpenCloud());
                return new Renaming(store, new InvoiceSplitter(pdf), batch).Plan(job);
            });
            await Reload(job.Id);
            if (plan.Count == 0) { Notice("当前任务没有符合文件操作条件的发票。"); return; }
            var dialog = new PlanDialog(plan) { Owner = this };
            if (dialog.ShowDialog() != true) { view.Status("已关闭重命名计划。"); return; }
            view.Status("正在执行重命名…");
            await WithStore(store =>
            {
                using var ocr = OpenOcr();
                var batch = new Batch(store, new NativeRecognizer(pdf), ocr);
                new Renaming(store, new InvoiceSplitter(pdf), batch).Execute(job, plan);
                return true;
            });
            await Reload(job.Id);
                view.Status("改名处理结束。可在「文件操作」列查看结果。");
        });
    }

    private async void OnUndo(object sender, RoutedEventArgs e)
    {
        if (view.Job is not { } job || MessageBox.Show(this, "撤销此任务的改名，并移除内容未变的独立发票副本？", Title,
            MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await Operation("正在撤销重命名…", async () =>
        {
            await WithStore(store =>
            {
                var service = new Renaming(store);
                service.Recover();
                service.Undo(job);
                return true;
            });
            await Reload(job.Id);
            view.Status("撤销处理结束，请查看各文件的操作状态。");
        });
    }

    private async void OnSettings(object sender, RoutedEventArgs e)
    {
        var current = view.Job;
        var displayed = current is null ? preferences : preferences with { MultiInvoice = current.Settings.MultiInvoice };
        var dialog = new SettingsDialog(displayed, pdf) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        bool updateMultiInvoice = dialog.Value.MultiInvoice != displayed.MultiInvoice;
        var chosen = updateMultiInvoice ? dialog.Value : dialog.Value with { MultiInvoice = preferences.MultiInvoice };
        await Operation("正在保存设置…", async () =>
        {
            await WithStore(store =>
            {
                store.SavePreferences(chosen);
                if (updateMultiInvoice && current is not null) new Renaming(store).SetMultiInvoiceHandling(current, chosen.MultiInvoice);
                return true;
            });
            preferences = chosen;
            SwitchLayout(chosen.ClassicLayout);
            if (view.Job is null)
            {
                TaxBox.Text = chosen.BuyerTaxId;
                IncludeChildren.IsChecked = chosen.Recursive;
            }
            RefreshTaxChoices();
            App.Rendering(chosen.SoftwareRendering);
            if (updateMultiInvoice && current is not null)
            {
                await Reload(current.Id);
                view.Status("已更新当前任务及新任务的多票整理方式。");
            }
            else view.Status("新任务默认设置已保存。当前历史任务继续使用自己的设置。");
        });
    }

    private async Task Reload(long? id, bool useLatest = false, bool loadSettings = false)
    {
        long? previousJob = view.Job?.Id;
        string? selectedCategory = CategoryPicker.SelectedIndex > 0 ? CategoryPicker.SelectedItem as string : null;
        var saved = await WithStore(store =>
        {
            var jobs = store.Jobs();
            var job = id is { } key ? jobs.FirstOrDefault(j => j.Id == key) : useLatest ? jobs.FirstOrDefault() : null;
            return (jobs, job, rows: job is null ? Array.Empty<InvoiceRow>() : store.Rows(job.Id));
        });
        long? selected = view.Selected?.Id;
        changingHistory = true;
        try
        {
            JobPicker.ItemsSource = saved.jobs;
            JobPicker.SelectedItem = saved.job;
            view.Load(saved.job, saved.rows);
            RefreshCategoryChoices(saved.job, saved.job?.Id == previousJob ? selectedCategory : null);
            OnFilter(this, new RoutedEventArgs());
            ResultGrid.SelectedItem = saved.rows.FirstOrDefault(r => r.Id == selected) ?? ResultGrid.Items.OfType<InvoiceRow>().FirstOrDefault();
            if (loadSettings)
            {
                FolderBox.Text = saved.job?.Folder ?? "";
                TaxBox.Text = saved.job?.Settings.BuyerTaxId ?? preferences.BuyerTaxId;
                IncludeChildren.IsChecked = saved.job?.Settings.Recursive ?? preferences.Recursive;
                RefreshTaxChoices();
            }
        }
        finally { changingHistory = false; }
    }

    private void SwitchLayout(bool useClassic)
    {
        if (classicActive == useClassic) return;
        string folder = FolderBox.Text, tax = TaxBox.Text, query = SearchBox.Text;
        bool? recursive = IncludeChildren.IsChecked;
        int filter = StatusPicker.SelectedIndex;
        string? selectedCategory = CategoryPicker.SelectedIndex > 0 ? CategoryPicker.SelectedItem as string : null;
        var jobs = JobPicker.ItemsSource;
        var selected = view.Selected;
        previewCancellation?.Cancel();
        if (useClassic && classic is null)
        {
            classic = new ClassicWorkspace();
            classic.Filter.ItemsSource = StatusChoices;
            classic.Settings.Click += OnSettings;
            classic.SelectFolder.Click += OnFolder;
            classic.Start.Click += OnStart;
            classic.Pause.Click += OnPause;
            classic.Resume.Click += OnResume;
            classic.Revalidate.Click += OnTax;
            classic.TaxId.TextChanged += OnTaxInputChanged;
            classic.Review.Click += OnReview;
            classic.Classification.Click += OnClassification;
            classic.ReviewQueue.Click += OnReviewPending;
            classic.RetryOcr.Click += OnRetryOcr;
            classic.RetryCloud.Click += OnRetryCloud;
            classic.RetryCloudFile.Click += OnRetryCloudFile;
            classic.RetryCloudPending.Click += OnRetryCloudPending;
            classic.RotateOcr.Click += OnRotateOcr;
            classic.Export.Click += OnExport;
            classic.Rename.Click += OnRename;
            classic.Undo.Click += OnUndo;
            classic.History.SelectionChanged += OnHistory;
            classic.Search.TextChanged += OnFilter;
            classic.Filter.SelectionChanged += OnFilter;
            classic.CategoryFilter.SelectionChanged += OnFilter;
            classic.Results.SelectionChanged += async (_, _) =>
            {
                if (!classicActive) return;
                if (classic.Results.SelectedItem is InvoiceRow row) await Preview(row, FirstSourcePage(row));
                else
                {
                    previewCancellation?.Cancel();
                    view.ShowPage(null, "选择文件以查看预览", 0, 0);
                }
            };
            classic.Previous.Click += async (_, _) => { if (view.Selected is { } row) await Preview(row, view.PageIndex - 1); };
            classic.Next.Click += async (_, _) => { if (view.Selected is { } row) await Preview(row, view.PageIndex + 1); };
            ClassicHost.Content = classic;
        }
        classicActive = useClassic;
        ClassicHost.Visibility = useClassic ? Visibility.Visible : Visibility.Collapsed;
        LargeWorkspace.Visibility = useClassic ? Visibility.Collapsed : Visibility.Visible;
        FolderBox.Text = folder;
        TaxBox.Text = tax;
        RefreshTaxChoices();
        IncludeChildren.IsChecked = recursive;
        SearchBox.Text = query;
        StatusPicker.SelectedIndex = Math.Max(filter, 0);
        RefreshCategoryChoices(view.Job, selectedCategory);
        JobPicker.ItemsSource = jobs;
        JobPicker.SelectedItem = view.Job;
        ResultGrid.SelectedItem = selected;
        if (useClassic && selected is not null) _ = Preview(selected, FirstSourcePage(selected));
        else view.ShowPage(null, "选择文件以查看预览", 0, 0);
    }

    private void RefreshCategoryChoices(Job? job, string? selected)
    {
        string[] categories = job?.Categories.Choices.ToArray() ?? [];
        CategoryPicker.ItemsSource = new[] { "全部分类" }.Concat(categories).ToArray();
        CategoryPicker.SelectedIndex = selected is null ? 0 : Array.IndexOf(categories, selected) + 1;
    }

    private void RefreshTaxChoices()
    {
        TaxOptions.Children.Clear();
        var saved = Normalize.TargetTaxIds(preferences.SavedBuyerTaxIds) ?? [];
        var defaults = Normalize.TargetTaxIds(preferences.BuyerTaxId) ?? [];
        foreach (string tax in saved.Concat(defaults).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var choice = new CheckBox { Content = tax, Margin = new Thickness(0, 3, 12, 3) };
            choice.Checked += OnSavedTaxChanged;
            choice.Unchecked += OnSavedTaxChanged;
            TaxOptions.Children.Add(choice);
        }
        TaxChoices.Visibility = TaxOptions.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OnTaxInputChanged(TaxBox, null);
    }

    private void OnTaxInputChanged(object sender, TextChangedEventArgs? e)
    {
        if (!ReferenceEquals(sender, TaxBox)) return;
        var entered = Normalize.SplitTargetTaxIds(TaxBox.Text).Select(Normalize.TargetTaxId).ToHashSet(StringComparer.Ordinal);
        syncingTaxChoices = true;
        try
        {
            foreach (CheckBox option in TaxOptions.Children)
                option.IsChecked = entered.Contains((string)option.Content);
        }
        finally { syncingTaxChoices = false; }
    }

    private void OnSavedTaxChanged(object sender, RoutedEventArgs e)
    {
        if (syncingTaxChoices || sender is not CheckBox { Content: string tax } choice) return;
        var selected = Normalize.SplitTargetTaxIds(TaxBox.Text);
        TaxBox.Text = string.Join(", ", choice.IsChecked == true
            ? selected.Append(tax)
            : selected.Where(entry => Normalize.TargetTaxId(entry) != tax));
    }

    private async Task Operation(string message, Func<Task> action, bool canPause = false, Func<long?>? reloadId = null)
    {
        if (!view.Idle) return;
        view.Busy(true, canPause);
        view.Status(message);
        try { await action(); }
        catch (Exception ex)
        {
            try { await Reload(reloadId?.Invoke() ?? view.Job?.Id); }
            catch (Exception reload) { view.Status($"无法刷新任务：{reload.Message}"); }
            if (!closeRequested) Notice(ex.Message);
        }
        finally
        {
            view.Busy(false);
            if (closeRequested) Close();
        }
    }

    private Task<T> WithStore<T>(Func<Store, T> action) => Task.Run(() =>
    {
        using var store = new Store(database);
        return action(store);
    });
    private void Notice(string message)
    {
        view.Status(message);
        MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private sealed class ProgressAdapter(Action<BatchProgress> report) : IProgress<BatchProgress>
    {
        public void Report(BatchProgress value) => report(value);
    }
}
