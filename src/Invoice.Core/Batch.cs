using System.Security.Cryptography;

namespace Invoice.Core;

public record BatchProgress(int Processed, int Total, string Message);
public record BatchResult(Job Job, IReadOnlyList<string> Warnings);

public sealed class Batch(Store store, IInvoiceRecognizer recognizer)
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".webp" };
    public const long MaxFileBytes = 128 * 1024 * 1024;

    public BatchResult Run(Job job, IProgress<BatchProgress>? progress, CancellationToken token)
    {
        job = store.GetJob(job.Id) with { Finished = false };
        store.BeginScan(job);
        var paths = new List<string>();
        var warnings = new List<string>();
        var skippedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var protectedPaths = store.PendingFilePaths();
        var known = store.Rows(job.Id).GroupBy(r => r.CurrentPath, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Id).First(), StringComparer.Ordinal);
        try
        {
            progress?.Report(new(0, 0, "正在扫描文件夹…"));
            Scan(job.Folder);
            paths.Sort((a, b) =>
            {
                var result = StringComparer.OrdinalIgnoreCase.Compare(a, b);
                return result == 0 ? StringComparer.Ordinal.Compare(a, b) : result;
            });
            var seen = new HashSet<long>();
            int processed = 0;
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (Store.IsProtectedPath(protectedPaths, path))
                {
                    skippedPaths.Add(path);
                    progress?.Report(new(++processed, paths.Count, "跳过待恢复路径"));
                    continue;
                }
                var row = known.GetValueOrDefault(path) ?? store.AddRow(job.Id, path);
                seen.Add(row.Id);
                if (row.Move == MoveState.Pending)
                {
                    progress?.Report(new(++processed, paths.Count, row.Name));
                    continue;
                }
                store.SaveRow(Process(row, token) with { Validation = ValidationState.Pending, ReadAt = DateTimeOffset.Now });
                progress?.Report(new(++processed, paths.Count, row.Name));
            }
            store.Atomic(() =>
            {
                foreach (var row in known.Values.Where(r => !seen.Contains(r.Id) && !r.RecoveryProtected && r.Move != MoveState.Pending))
                    MarkStale(row, "当前文件未找到或所在目录无法扫描。");
                Validate(job);
                SaveScanResult(finished: true);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            store.Atomic(() =>
            {
                Validate(job);
                SaveScanResult(finished: false);
            });
            warnings.Add("任务已暂停，已处理结果已保存。");
        }
        return new(job, warnings);

        void SaveScanResult(bool finished)
        {
            if (skippedPaths.Count > 0)
            {
                const string reason = "路径涉及待恢复的文件操作，已跳过识别。保护解除后请重新扫描。";
                warnings.Add($"已跳过涉及待恢复文件操作的 {skippedPaths.Count} 个路径。保护解除后请重新扫描。");
                foreach (var path in skippedPaths)
                    store.SaveExport(new(job.Id, path, DateTimeOffset.Now, "扫描跳过待恢复路径", reason));
            }
            if (!finished) skippedPaths.UnionWith(job.RecoveryDeferredPaths ?? []);
            job = job with { Finished = finished, RecoveryDeferredPaths = skippedPaths.ToArray() };
            store.SaveJob(job);
            foreach (var warning in warnings)
                store.SaveExport(new(job.Id, "", DateTimeOffset.Now, "扫描警告", warning));
        }

        void Scan(string folder)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    token.ThrowIfCancellationRequested();
                    if (!Extensions.Contains(Path.GetExtension(file))) continue;
                    try
                    {
                        if (!File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) paths.Add(file);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Keep individually unavailable entries so processing can record the failure.
                        paths.Add(file);
                    }
                }
                if (job.Settings.Recursive)
                    foreach (var child in Directory.EnumerateDirectories(folder))
                        if (!File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint)) Scan(child);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (folder == job.Folder && paths.Count == 0) throw;
                warnings.Add($"无法完整扫描「{folder}」：{ex.Message}");
            }
        }
    }

    private InvoiceRow Process(InvoiceRow row, CancellationToken token)
    {
        try
        {
            var bytes = ReadSnapshot(row.CurrentPath, token);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            bool pdf = string.Equals(Path.GetExtension(row.CurrentPath), ".pdf", StringComparison.OrdinalIgnoreCase);
            var version = pdf ? recognizer.Version : "image-1";
            bool same = hash == row.Hash;
            if (same && row.Automatic?.Version == version)
                return row;
            var result = store.Cache(hash, version);
            if (result is null)
            {
                result = pdf ? recognizer.Recognize(bytes, token) :
                    new(RecognitionState.NeedsOcr, "图片", version, Cardinality.Unknown, new(), [], ["图片需 OCR 或人工录入。"]);
                store.SaveCache(hash, result);
            }
            var review = same ? row.Review : row.Automatic is null ? null : store.ReviewFor(row.Id, hash);
            return row with { Hash = hash, Automatic = result, Review = review };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return row with { Hash = null, Review = null,
                Automatic = new(RecognitionState.Error, "文件读取", "", Cardinality.Unknown, new(), [], [ex.Message]) };
        }
    }

    public Job Revalidate(Job job, string target)
    {
        target = Normalize.TargetTaxId(target) ?? throw new ArgumentException(Normalize.TargetTaxIdHint);
        job = store.GetJob(job.Id);
        if (target == job.Settings.BuyerTaxId) return job;
        var updated = job with { Settings = job.Settings with { BuyerTaxId = target } };
        store.Atomic(() =>
        {
            store.SaveJob(updated);
            store.SaveExport(new(job.Id, "", DateTimeOffset.Now, "目标税号更改", $"{job.Settings.BuyerTaxId} → {target}"));
            store.InvalidateExport(job.Id);
            Validate(updated);
        });
        return updated;
    }

    public void CompleteReview(Job job, long id, Fields fields, string note)
    {
        job = store.GetJob(job.Id);
        var row = store.GetRow(id);
        if (row.JobId != job.Id || row.Hash is null || row.Move == MoveState.Pending ||
            Store.IsProtectedPath(store.PendingFilePaths(), row.CurrentPath) ||
            row.Validation is ValidationState.Stale or ValidationState.AwaitingScan ||
            row.Automatic?.Cardinality == Cardinality.Multiple)
            throw new InvalidOperationException("当前文件无法确认是一张有效的独立发票。");
        if (FileProblem(row) is { } problem)
        {
            store.Atomic(() =>
            {
                MarkStale(row, problem);
                store.SaveJob(job with { Finished = false });
                Validate(job);
            });
            throw new InvalidOperationException(problem);
        }
        store.Atomic(() =>
        {
            var correction = new ManualReview(fields, DateTimeOffset.Now, note, row.Hash);
            store.SaveReview(id, correction);
            store.InvalidateExport(job.Id);
            store.SaveRow(store.GetRow(id) with { Review = correction });
            Validate(job);
        });
    }

    public void CheckCurrent(Job job)
    {
        job = store.GetJob(job.Id);
        if (!job.Finished)
            throw new InvalidOperationException("请先处理完任务，再导出或执行重命名。");
        if (Normalize.TargetTaxId(job.Settings.BuyerTaxId) != job.Settings.BuyerTaxId)
            throw new InvalidOperationException(Normalize.TargetTaxIdHint);
        var all = store.Rows(job.Id);
        var changed = new List<(InvoiceRow Row, string Error)>();
        foreach (var row in all.Where(r => !r.RecoveryProtected && r.Hash is not null && r.Validation != ValidationState.Stale &&
            r.Move != MoveState.Pending))
        {
            if (Path.GetExtension(row.CurrentPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase) &&
                row.Automatic?.Version != recognizer.Version)
            {
                changed.Add((row, "解析规则已更新，请恢复任务重新读取。"));
                continue;
            }
            if (FileProblem(row) is { } problem) changed.Add((row, problem));
        }
        if (changed.Count == 0) return;
        store.Atomic(() =>
        {
            foreach (var (row, message) in changed) MarkStale(row, message);
            store.SaveJob(job with { Finished = false });
            Validate(job);
        });
        throw new InvalidOperationException($"{changed.Count} 个文件的内容、可用性或解析版本已变化，请先恢复任务重新读取。");
    }

    internal void MarkStale(InvoiceRow row, string reason)
    {
        if (row.Validation == ValidationState.Stale && row.Message == reason) return;
        store.InvalidateExport(row.JobId);
        store.SaveRow(store.GetRow(row.Id) with { Validation = ValidationState.Stale, Message = reason });
    }

    private void Validate(Job job)
    {
        var before = store.Rows(job.Id);
        var after = InvoiceRules.Validate(before, job.Settings.BuyerTaxId);
        for (int i = 0; i < after.Count; i++)
            if (before[i] != after[i]) store.SaveRow(after[i]);
    }

    private static string? FileProblem(InvoiceRow row)
    {
        try
        {
            return HashFile(row.CurrentPath) == row.Hash ? null : "文件内容已改变，请恢复任务重新读取。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"当前文件不可读取，请恢复任务重新读取。{ex.Message}";
        }
    }

    public static byte[] ReadSnapshot(string path, CancellationToken token = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxFileBytes) throw new IOException("单文件超过 128 MB 上限。");
        var bytes = new byte[(int)stream.Length];
        int offset = 0;
        while (offset < bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            var read = stream.Read(bytes, offset, Math.Min(128 * 1024, bytes.Length - offset));
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
        return bytes;
    }

    internal static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
