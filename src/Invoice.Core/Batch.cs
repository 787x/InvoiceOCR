using System.Security.Cryptography;

namespace Invoice.Core;

public record BatchProgress(int Processed, int Total, string Message);
public record BatchResult(Job Job, IReadOnlyList<string> Warnings);

public sealed class Batch(Store store, IInvoiceRecognizer recognizer, ILocalInvoiceOcr? ocr = null, CloudInvoiceRecognition? cloud = null)
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".webp" };
    private readonly ClassificationWorkflow classification = new(store, recognizer, ocr as IInvoiceCategoryModel, cloud);
    public const long MaxFileBytes = 128 * 1024 * 1024;

    public BatchResult Run(Job job, IProgress<BatchProgress>? progress, CancellationToken token, long? forceOcrRow = null,
        int? forceOcrRotation = null)
    {
        if (forceOcrRotation is int degrees && (forceOcrRow is null || degrees % 90 != 0))
            throw new ArgumentException("请为选中的文件指定 90 度的整数倍。", nameof(forceOcrRotation));
        job = store.GetJob(job.Id) with { Finished = false };
        store.BeginScan(job);
        var paths = new List<string>();
        var warnings = new List<string>();
        var skippedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var protectedPaths = store.PendingFilePaths();
        var generated = store.DerivedFiles().ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var known = store.Rows(job.Id).Where(r => r.ParentSourceId is null).GroupBy(r => r.CurrentPath, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Id).First(), StringComparer.Ordinal);
        var forcedSource = forceOcrRow is long forcedRow ? store.Rows(job.Id).FirstOrDefault(r => r.Id == forcedRow)?.SourceId : null;
        var cloudForJob = job.Settings.RecognitionMode == RecognitionMode.LocalOnly ? null : cloud;
        cloudForJob?.BeginOperation();
        var pendingCloud = new Queue<Action>();
        var inFlight = new Dictionary<(string Hash, string Key), Task<CloudDocument>>();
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
                bool force = row.Id == forcedSource;
                bool deferred = false;
                Process(job, row, force, force ? forceOcrRotation : null, cloudForJob, forceCloud: false,
                    conflict: false, message => progress?.Report(new(processed, paths.Count, $"{message} · {row.Name}")), token,
                    defer: complete =>
                    {
                        deferred = true;
                        pendingCloud.Enqueue(() => { complete(); progress?.Report(new(++processed, paths.Count, row.Name)); });
                    }, inFlight: inFlight);
                if (!deferred) progress?.Report(new(++processed, paths.Count, row.Name));
                if (pendingCloud.Count >= (cloudForJob?.Concurrency ?? 1) && pendingCloud.TryDequeue(out var next)) next();
            }
            while (pendingCloud.TryDequeue(out var complete)) complete();
            Validate(job);
            if (cloudForJob?.Available == true)
            {
                var current = store.Rows(job.Id);
                var repairs = current.Where(r => r.Validation == ValidationState.Conflict && r.Review is null)
                    .Select(r => r.SourceId).Distinct().ToArray();
                var byId = current.ToDictionary(row => row.Id);
                foreach (long id in repairs)
                {
                    token.ThrowIfCancellationRequested();
                    var source = byId[id];
                    Process(job, source, false, null, cloudForJob, forceCloud: false, conflict: true,
                        message => progress?.Report(new(processed, paths.Count, $"{message} · {source.Name}")), token);
                }
            }
            store.Atomic(() =>
            {
                foreach (var row in known.Values.Where(r => !seen.Contains(r.Id) && !r.RecoveryProtected && r.Move != MoveState.Pending))
                    MarkSourceStale(row, "当前文件未找到或所在目录无法扫描。");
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
                        if (!File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint) &&
                            (!generated.TryGetValue(file, out var derived) || HashFile(file, token) != derived.Hash)) paths.Add(file);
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

    public BatchResult RetryCloud(Job job, IReadOnlySet<long> rowIds, IProgress<BatchProgress>? progress, CancellationToken token,
        bool wholeSource = false)
    {
        if (cloud?.Available != true) throw new InvalidOperationException("请先在软件设置中配置云端模型。");
        cloud.BeginOperation();
        job = store.GetJob(job.Id);
        var rows = store.Rows(job.Id);
        var byId = rows.ToDictionary(r => r.Id);
        var selected = rows.Where(r => rowIds.Contains(r.Id) && r.HasCurrentSource).GroupBy(r => r.SourceId).ToArray();
        int processed = 0;
        var warnings = new List<string>();
        try
        {
            foreach (var group in selected)
            {
                token.ThrowIfCancellationRequested();
                var source = byId[group.Key];
                var chosen = group.ToArray();
                var scopes = !wholeSource && chosen.All(r => r.Locations is { Length: > 0 })
                    ? chosen.SelectMany(r => r.Locations!).Select(l => l.Page).ToHashSet() : null;
                if (scopes?.Count == source.SourcePageCount && chosen.Length >= rows.Count(r => r.SourceId == source.Id)) scopes = null;
                Process(job, source, false, null, cloud, true, false,
                    message => progress?.Report(new(processed, selected.Length, $"{message} · {source.Name}")), token, scopes, chosen);
                progress?.Report(new(++processed, selected.Length, source.Name));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { warnings.Add("云端复核已暂停，已处理结果已保存。"); }
        store.Atomic(() =>
        {
            if (processed > 0) store.InvalidateExport(job.Id);
            Validate(job);
        });
        return new(store.GetJob(job.Id), warnings);
    }

    private void Process(Job job, InvoiceRow row, bool force, int? rotationOverride, CloudInvoiceRecognition? cloudForJob,
        bool forceCloud, bool conflict, Action<string> report, CancellationToken token, IReadOnlySet<int>? selectedPages = null,
        IReadOnlyList<InvoiceRow>? selectedInvoices = null,
        Action<Action>? defer = null, Dictionary<(string Hash, string Key), Task<CloudDocument>>? inFlight = null,
        CloudDocument? failedCloud = null)
    {
        try
        {
            var bytes = ReadSnapshot(row.CurrentPath, token);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            bool pdf = string.Equals(Path.GetExtension(row.CurrentPath), ".pdf", StringComparison.OrdinalIgnoreCase);
            var version = pdf ? recognizer.Version : "image-1";
            bool same = hash == row.Hash;
            if (!same)
            {
                selectedPages = null;
                selectedInvoices = null;
            }
            int? rotation = rotationOverride ?? (same ? row.Automatic?.OcrRotation : null);
            bool canCloud = cloudForJob?.Available == true;
            if (same && !force && !forceCloud && !conflict && !canCloud &&
                (row.Automatic?.State == RecognitionState.Cloud || row.SourceInvoiceCount > 1))
            {
                var previous = new[] { row }.Concat(store.SourceChildren(job.Id, row.Id)).Where(r => !r.Superseded && r.Hash == hash).ToArray();
                if (previous.Any(r => r.Automatic?.State == RecognitionState.Cloud))
                {
                    store.Atomic(() =>
                    {
                        foreach (var saved in previous)
                            store.SaveRow(ClassificationWorkflow.RevalidateStored(saved with
                                { Validation = ValidationState.Pending, ReadAt = DateTimeOffset.Now }, job.Categories));
                    });
                    return;
                }
            }
            var native = same && row.Automatic?.Version == version ? row.Automatic : store.Cache(hash, version);
            if (native is null)
            {
                native = pdf ? recognizer.Recognize(bytes, token) :
                    new(RecognitionState.NeedsOcr, "图片", version, Cardinality.Unknown, new(), [], ["图片需 OCR 或人工录入。"]);
                store.SaveCache(hash, native);
            }
            bool forced = force || same && row.Automatic?.ForcedOcr == true;
            var result = native;
            var previousConflict = same && row.HasOcrConflictEvidence &&
                (row.Automatic?.Local?.Native is not { } previousNative || previousNative.Version == native.Version)
                ? row.Automatic : null;
            if (previousConflict is not null && !force && !pdf && row.CanReplayImageConflict)
                result = RetainConflictEvidence(previousConflict, forced);
            else if (!forceCloud && !conflict && (force || !canCloud || job.Settings.RecognitionMode != RecognitionMode.CloudFirst) &&
                ocr is not null && (native.Cardinality != Cardinality.Multiple || ocr.SupportsPageSequences) &&
                native.State != RecognitionState.Error &&
                (forced || native.State != RecognitionState.Native))
            {
                string? local = null;
                string unavailable = "local-ocr-unavailable/" + version;
                Recognition? cached = null;
                try
                {
                    local = OcrVersion(version, token, rotation);
                    // Forced native re-reads remain separate from ordinary native and fallback cache entries.
                    if (forced && local is not null) local += "/forced";
                    if (!force && local is not null)
                        cached = same && row.Automatic?.Version == local && row.Automatic.CanReuseLocalCache
                            ? row.Automatic : store.Cache(hash, local) is { CanReuseLocalCache: true } stored ? stored : null;
                    if (cached is null)
                    {
                        report("本地 OCR 识别中");
                        result = ocr.Recognize(bytes, pdf, pdf ? native : null, local ?? unavailable, rotation, token);
                    }
                    else result = cached;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result = new(RecognitionState.OcrFailed, "本地 OCR", local ?? unavailable, native.Cardinality,
                        native.Fields, native.Evidence, ["本轮 OCR 执行失败：" + ex.Message], native.Confirmed,
                        new(null, null, null, [], pdf ? native : null));
                }
                token.ThrowIfCancellationRequested();
                if (HashFile(row.CurrentPath, token) != hash)
                {
                    MarkSourceStale(row, "OCR 期间文件内容已变化，请重新读取。");
                    return;
                }
                result = result with { ForcedOcr = forced, OcrRulesVersion = LocalInvoiceOcr.RulesVersion, OcrRotation = rotation };
                // Cache the observation itself. Carried evidence belongs to this file's review history.
                if (cached is null && local is not null && result.Version == local && result.CanReuseLocalCache)
                    store.SaveCache(hash, result);
                if (previousConflict is not null)
                    result = ReconcileConflictEvidence(previousConflict, result, row.HasUnresolvedMultipleRisk);
            }
            else if (previousConflict is not null && !native.IsDefiniteMultiple)
                result = RetainConflictEvidence(previousConflict, forced, RecognitionState.NeedsOcr, ["本轮未运行 OCR。"]);
            var localPages = result.Local?.Pages;
            InvoiceReading[]? readings = null;
            int pageCount = localPages?.Length ?? 1;
            bool incomplete = false;
            if (localPages is { Length: > 0 } && localPages.Any(p => Reliable(p.Result)))
            {
                incomplete = localPages.Any(p => !Reliable(p.Result));
                readings = CloudInvoiceRecognition.Merge(localPages.Select(p => new InvoiceReading(p.Result with
                {
                    OcrRulesVersion = LocalInvoiceOcr.RulesVersion, OcrRotation = rotation, ForcedOcr = forced
                }, [new(p.Page)])));
            }
            if (canCloud && (forceCloud || conflict || row.Review?.ContentHash != hash &&
                (readings is null ? !Reliable(result) || same && row.SourceInvoiceCount > 1 : incomplete || InConflict(readings))))
            {
                string key = $"{cloudForJob!.Version}/{rotation}/{(conflict ? "conflict" : "normal")}";
                var cloudResult = forceCloud ? null : store.CachedCloud(hash, key);
                if (cloudResult?.Complete != true)
                {
                    report(conflict ? "云端复核重复发票" : "云端识别或复核中");
                    var attemptKey = (hash, key);
                    if (forceCloud || inFlight?.TryGetValue(attemptKey, out var request) != true)
                    {
                        request = ReadCloud(cloudResult);
                        if (!forceCloud && inFlight is not null) inFlight[attemptKey] = request;
                    }
                    void FinishRequest()
                    {
                        try
                        {
                            var received = request!.GetAwaiter().GetResult();
                            if (selectedPages is null && (received.Complete || received.Invoices.Any(r => r.Result.IsTrusted)))
                                store.SaveCloud(hash, key, received);
                            FinishCloud(received);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SaveReadFailure(ex); }
                        finally { if (!forceCloud) inFlight?.Remove(attemptKey); }
                    }
                    if (defer is null) FinishRequest();
                    else defer(FinishRequest);
                    return;

                    async Task<CloudDocument> ReadCloud(CloudDocument? previous)
                    {
                        var missing = previous?.Invoices.Where(r => !r.Result.IsTrusted).SelectMany(r => r.Locations)
                            .Select(location => location.Page).ToHashSet();
                        var scopes = selectedPages ?? (missing is { Count: > 0 } ? missing : null);
                        string? selection = selectedPages is not null && selectedInvoices is { Count: > 0 }
                            ? "优先核对所选发票的区域，候选票号仅用于定位，字段以原件为准。" +
                                Store.Pack(selectedInvoices.Select(r => new { r.Fields.InvoiceNumber, r.Locations })) : null;
                        var received = await cloudForJob.ReadAsync(bytes, pdf, conflict ? row.Automatic ?? result : result, job.Categories,
                            rotation, token, scopes, selection).ConfigureAwait(false);
                        return previous is null ? received : received with { Invoices = CloudInvoiceRecognition.Merge([
                            .. previous.Invoices.Where(r => r.Result.IsTrusted), .. received.Invoices]) };
                    }
                }
                FinishCloud(cloudResult);
                return;
            }
            Save();

            void FinishCloud(CloudDocument cloudResult)
            {
                if (HashFile(row.CurrentPath, token) != hash)
                {
                    MarkSourceStale(row, "云端识别期间文件内容已变化，请重新读取。");
                    return;
                }
                pageCount = Math.Max(pageCount, cloudResult.PageCount);
                var cloudReadings = cloudResult.Invoices;
                if (cloudReadings.Length == 0)
                {
                    if (cloudResult.Complete && selectedPages is null && !Reliable(result) && row.Review?.ContentHash != hash &&
                        (!same || row.Automatic?.IsTrusted != true))
                    {
                        readings = [new(new(RecognitionState.NoInvoice, "云端识别", cloudForJob!.Version,
                            Cardinality.Unknown, new(), [], ["云端在原件中未发现发票。"],
                            Local: result.Local ?? new(null, null, null, [], pdf ? native : null)), [])];
                        Save();
                        return;
                    }
                    cloudReadings = [new(new(RecognitionState.CloudFailed, "云端复核", cloudForJob!.Version,
                        Cardinality.Unknown, new(), [], ["云端未发现可确认的发票。"]), [])];
                }
                if (cloudReadings.Any(r => r.Result.IsTrusted))
                {
                    var existing = readings ?? (Reliable(result) ? [new(result, [new(1)])] : []);
                    if (same && !cloudResult.Complete)
                        existing = CloudInvoiceRecognition.Merge([.. existing, .. new[] { row }.Concat(store.SourceChildren(job.Id, row.Id))
                            .Where(r => !r.Superseded && r.Hash == hash && r.Automatic?.IsTrusted == true)
                            .Select(r => new InvoiceReading(r.Automatic!, r.Locations ?? [], r.SuggestedClassification))]);
                    readings = cloudResult.Complete ? cloudReadings : CloudInvoiceRecognition.Merge([.. cloudReadings, .. existing.Where(r =>
                        r.Result.IsTrusted && !cloudReadings.Any(c => c.Result.IsTrusted && InvoiceRules.Identity(c.Result.Fields) == InvoiceRules.Identity(r.Result.Fields)))]);
                    if (selectedPages is not null && same)
                    {
                        var selectedIds = selectedInvoices?.Select(r => r.Id).ToHashSet() ?? [];
                        var retained = new[] { row }.Concat(store.SourceChildren(job.Id, row.Id))
                            .Where(r => !r.Superseded && r.Hash == hash && r.Automatic is not null && !selectedIds.Contains(r.Id))
                            .Select(r => new InvoiceReading(r.Automatic!, r.Locations ?? [], r.SuggestedClassification)).ToArray();
                        var retainedIdentities = retained.Select(r => InvoiceRules.Identity(r.Result.Fields)).OfType<string>().ToHashSet();
                        readings = CloudInvoiceRecognition.Merge([.. retained, .. readings.Where(r =>
                            InvoiceRules.Identity(r.Result.Fields) is not { } identity || !retainedIdentities.Contains(identity))]);
                    }
                    incomplete = !cloudResult.Complete || readings.Any(r => !r.Result.IsTrusted);
                }
                else
                {
                    string diagnostic = string.Join(" ", cloudReadings.SelectMany(r => r.Result.Reasons).Distinct());
                    if (!cloudResult.Complete && !conflict && !forceCloud && ocr is not null && job.Settings.RecognitionMode == RecognitionMode.CloudFirst)
                    {
                        Process(job, row, false, rotation, null, false, false, report, token, failedCloud: cloudResult);
                        return;
                    }
                    if (same && (conflict || forceCloud || row.Automatic?.State == RecognitionState.Cloud))
                    {
                        foreach (var saved in store.Rows(job.Id).Where(r => r.SourceId == row.Id && r.Hash == hash))
                            store.SaveRow(saved with { Validation = ValidationState.Pending, ReadAt = DateTimeOffset.Now,
                                Automatic = saved.Automatic is { } previous ? previous with { CloudDiagnostic = diagnostic } : null });
                        return;
                    }
                    result = result with { CloudDiagnostic = diagnostic };
                    if (readings is null && !Reliable(result) && !result.IsDefiniteMultiple && !result.HasModelMultipleRisk)
                        readings = cloudReadings;
                }
                if (readings is not null)
                    readings = readings.Select(r => r.Result.State is RecognitionState.Cloud or RecognitionState.CloudFailed
                        ? r with { Result = r.Result with { Local = result.Local ?? new(null, null, null, [], pdf ? native : null),
                            OcrRotation = rotation } } : r).ToArray();
                Save();
            }

            void Save()
            {
                if (failedCloud is not null)
                {
                    string diagnostic = string.Join(" ", failedCloud.Invoices.SelectMany(r => r.Result.Reasons).Distinct());
                    result = result with { CloudDiagnostic = diagnostic };
                    if (readings is not null)
                        readings = readings.Select(r => r with { Result = r.Result with { CloudDiagnostic = diagnostic } }).ToArray();
                    pageCount = Math.Max(pageCount, failedCloud.PageCount);
                }
                readings ??= [new(result with { OcrRotation = rotation }, [])];
                SaveReadings(job, row, hash, readings, pageCount, incomplete, bytes, pdf, report, token);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SaveReadFailure(ex); }

        void SaveReadFailure(Exception ex)
        {
            MarkSourceStale(row, "文件无法读取：" + ex.Message);
            store.SaveRow(store.GetRow(row.Id) with { Hash = null, Review = null, Validation = ValidationState.Pending,
                Automatic = new(RecognitionState.Error, "文件读取", "", Cardinality.Unknown, new(), [], [ex.Message]) });
        }
    }

    private static bool Reliable(Recognition result) => result.IsTrusted && !result.IsDefiniteMultiple &&
        !result.HasModelMultipleRisk && InvoiceRules.FieldProblem(result.Fields) is null &&
        result.Local?.Xiaomi?.Failed != true && result.Local?.Paddle?.Failed != true;

    private static bool InConflict(InvoiceReading[] readings) => readings.Select(r => InvoiceRules.Identity(r.Result.Fields))
        .OfType<string>().GroupBy(x => x, StringComparer.Ordinal).Any(g => g.Skip(1).Any());

    private void SaveReadings(Job job, InvoiceRow source, string hash, InvoiceReading[] readings, int pageCount, bool incomplete,
        byte[] bytes, bool pdf, Action<string> report, CancellationToken token)
    {
        var children = store.SourceChildren(job.Id, source.Id).ToList();
        var prepared = new List<InvoiceRow>();
        {
            var pending = readings.ToList();
            int count = readings.Count(r => InvoiceRules.Identity(r.Result.Fields) is not null || r.Result.IsTrusted);
            int primary = pending.FindIndex(r => Matches(source, r));
            if (primary < 0) primary = 0;
            Save(source, pending[primary]);
            pending.RemoveAt(primary);
            // Match existing records before allocating IDs, so manual corrections and classifications stay with their invoices.
            foreach (var child in children.ToArray())
            {
                int index = pending.FindIndex(r => Matches(child, r));
                if (index < 0) continue;
                Save(child, pending[index]);
                pending.RemoveAt(index);
                children.Remove(child);
            }
            foreach (var reading in pending) Save(source with { Id = 0, ParentSourceId = source.Id, Hash = null, Automatic = null,
                Move = MoveState.None, Export = ExportState.None, FileMessage = "", Review = null, Classification = null }, reading);

            bool Matches(InvoiceRow previous, InvoiceReading reading) => previous.Hash == hash &&
                (InvoiceRules.Identity(previous.Automatic?.Fields ?? previous.Fields) is { } identity
                    ? identity == InvoiceRules.Identity(reading.Result.Fields)
                    : previous.Locations is { Length: > 0 } && previous.SourcePages == string.Join(", ", reading.Locations.Select(l => l.Page).Distinct().Order()));

            void Save(InvoiceRow previous, InvoiceReading reading)
            {
                bool same = previous.Hash == hash;
                bool keep = Matches(previous, reading) || previous.ParentSourceId is null && previous.SourceInvoiceCount <= 1 && readings.Length == 1;
                var review = keep ? same ? previous.Review : store.ReviewFor(previous.Id, hash) : null;
                var recognized = previous with
                {
                    Hash = hash, CurrentPath = source.CurrentPath, Automatic = reading.Result, Review = review,
                    ReadAt = DateTimeOffset.Now, Validation = ValidationState.Pending, Locations = reading.Locations,
                    Classification = keep && previous.Classification?.Hash == hash ? previous.Classification : null, SuggestedClassification = reading.Category,
                    SourceInvoiceCount = count, SourcePageCount = pageCount, Superseded = false,
                    SourceIncomplete = incomplete || readings.Length > Math.Max(1, count)
                };
                prepared.Add(classification.DuringScan(job, recognized, keep && same ? previous.Automatic : null, bytes, pdf,
                    () => report("自动分类中"), token));
            }
        }
        if (prepared.Any(row => row.Validation == ValidationState.Stale))
        {
            MarkSourceStale(source, "处理期间原件内容已变化，请重新读取。");
            return;
        }
        store.Atomic(() =>
        {
            foreach (var row in prepared)
                store.SaveRow(row.Id == 0 ? row with { Id = store.AddRow(job.Id, source.OriginalPath).Id } : row);
            foreach (var child in children.Where(c => !c.Superseded)) store.SaveRow(child with { Superseded = true });
        });
    }

    private void MarkSourceStale(InvoiceRow source, string reason)
    {
        MarkStale(source, reason);
        foreach (var child in store.SourceChildren(source.JobId, source.Id).Where(r => !r.Superseded)) MarkStale(child, reason);
        var job = store.GetJob(source.JobId);
        if (job.Finished) store.SaveJob(job with { Finished = false });
    }

    private static Recognition RetainConflictEvidence(Recognition stored, bool forced,
        RecognitionState? attemptState = null, string[]? diagnostics = null) =>
        stored with
        {
            State = attemptState == RecognitionState.Error ? RecognitionState.OcrFailed : attemptState ?? stored.State,
            Fields = new(), Confirmed = ConfirmedFields.None, ForcedOcr = forced,
            RetainedDuplicateEvidence = PriorDuplicateEvidence(stored),
            OcrRulesVersion = LocalInvoiceOcr.RulesVersion, StoredConflictOnly = true,
            Reasons = [.. (diagnostics ?? stored.Reasons)
                .Append("保留内容未变化的文件已有冲突或多票证据，供查重保护和人工复核。").Distinct(StringComparer.Ordinal)]
        };

    private static Recognition ReconcileConflictEvidence(Recognition previous, Recognition current, bool unresolvedMultiple)
    {
        if (!current.HasModelMultipleRisk && !current.IsDefiniteMultiple &&
            current.State is RecognitionState.OcrFailed or RecognitionState.OcrUnavailable or RecognitionState.NeedsOcr or RecognitionState.Error)
        {
            // Keep the earlier readings when the failed attempt produced no usable model result.
            if (current.Local is not ({ Xiaomi.Failed: false } or { Paddle.Failed: false }))
                return RetainConflictEvidence(previous, current.ForcedOcr, current.State, current.Reasons);
            current = current with
            {
                State = current.State == RecognitionState.Error ? RecognitionState.OcrFailed : current.State,
                Fields = new(), Confirmed = ConfirmedFields.None, StoredConflictOnly = true
            };
        }
        return RetainUnresolvedEvidence(previous, current, unresolvedMultiple);
    }

    private static Recognition RetainUnresolvedEvidence(Recognition previous, Recognition current, bool unresolvedMultiple)
    {
        var retained = PriorDuplicateEvidence(previous)?.UnresolvedBy(current.ConfirmedDuplicateEvidence());
        var nativeConflicts = previous.RetainedNativeConflicts | OcrFields.NativeConflictFields(previous.Local);
        if (OcrFields.ConfirmedNativeIdentity(current.Local?.Native) != OcrFields.ConfirmedNativeIdentity(previous.Local?.Native))
            nativeConflicts = ConfirmedFields.None;
        nativeConflicts &= ~OcrFields.NativeFieldsRecheckedByOcr(current.Local);
        bool definiteMultiple = previous.IsDefiniteMultiple && !current.IsDefiniteMultiple;
        bool modelMultiple = unresolvedMultiple && previous.HasModelMultipleRisk &&
            !current.IsDefiniteMultiple && !current.HasModelMultipleRisk && OcrFields.ConfirmedSingleIdentityByOcr(current.Local) is null;
        if (retained is null && nativeConflicts == ConfirmedFields.None && !definiteMultiple && !modelMultiple)
            return current;

        return current with
        {
            RetainedDuplicateEvidence = retained,
            RetainedNativeConflicts = nativeConflicts,
            RetainedDefiniteMultipleRisk = definiteMultiple,
            ModelMultipleRisk = current.ModelMultipleRisk || modelMultiple,
            Cardinality = definiteMultiple || modelMultiple ? Cardinality.Multiple : current.Cardinality,
            Reasons = [.. current.Reasons, "本轮结果尚未解决已有争议，保留原可靠冲突或多票证据。"]
        };
    }

    private static DuplicateEvidence? PriorDuplicateEvidence(Recognition stored)
    {
        var older = stored.RetainedDuplicateEvidence;
        if (older?.Confirmed.HasFlag(ConfirmedFields.Amount) != true && stored.StoredConflictOnly && stored.Local is { } local)
            older = DuplicateEvidence.Combine(older,
                OcrFields.DuplicateEvidenceFromAgreedAmount(local, OcrFields.ConfirmedNativeIdentity(local.Native)));
        return DuplicateEvidence.Combine(stored.ConfirmedDuplicateEvidence(), older);
    }

    private string? OcrVersion(string sourceVersion, CancellationToken token, int? rotation = null) =>
        ocr?.Version(token) is { } current ? current + "/" + sourceVersion +
            (rotation is int degrees ? "/rotate-" + degrees.ToString(System.Globalization.CultureInfo.InvariantCulture) : "") : null;

    public Job Revalidate(Job job, string target)
    {
        target = Normalize.OptionalTargetTaxIds(target) ?? throw new ArgumentException(Normalize.TargetTaxIdHint);
        job = store.GetJob(job.Id);
        if (target == job.Settings.BuyerTaxId) return job;
        var updated = job with { Settings = job.Settings with { BuyerTaxId = target } };
        store.Atomic(() =>
        {
            store.SaveJob(updated);
            string before = job.Settings.BuyerTaxId.Length > 0 ? job.Settings.BuyerTaxId : "未设置";
            string after = target.Length > 0 ? target : "未设置";
            store.SaveExport(new(job.Id, "", DateTimeOffset.Now, "目标税号更改", $"{before} → {after}"));
            store.InvalidateExport(job.Id);
            Validate(updated);
        });
        return updated;
    }

    public void CompleteReview(Job job, long id, Fields fields, string note, bool confirmedWholeDocument = false, string? categoryChoice = null)
    {
        job = store.GetJob(job.Id);
        var row = store.GetRow(id);
        if (row.JobId != job.Id || row.Hash is null || row.Move == MoveState.Pending ||
            Store.IsProtectedPath(store.PendingFilePaths(), row.CurrentPath) ||
            row.Validation is ValidationState.Stale or ValidationState.AwaitingScan ||
            row.Automatic?.IsDefiniteMultiple == true)
            throw new InvalidOperationException("当前文件无法确认是一张有效的独立发票。");
        if (row.Automatic?.HasModelMultipleRisk == true && !confirmedWholeDocument)
            throw new InvalidOperationException("请查看整个原件并明确确认文件只对应一张发票。");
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
            var correction = new ManualReview(fields, DateTimeOffset.Now, note, row.Hash,
                row.Automatic?.HasModelMultipleRisk == true ? row.Automatic.Version : null);
            store.SaveReview(id, correction);
            store.InvalidateExport(job.Id);
            var reviewed = store.GetRow(id) with { Review = correction };
            store.SaveRow(categoryChoice is null
                ? ClassificationWorkflow.RevalidateStored(reviewed, store.GetJob(job.Id).Categories)
                : reviewed);
            if (categoryChoice is not null)
                classification.SetManual(job, id, categoryChoice, row.Hash);
            Validate(job);
        });
    }

    public void CheckCurrent(Job job)
    {
        job = store.GetJob(job.Id);
        if (!job.Finished)
            throw new InvalidOperationException("请先处理完任务，再导出或执行重命名。");
        if (Normalize.OptionalTargetTaxIds(job.Settings.BuyerTaxId) != job.Settings.BuyerTaxId)
            throw new InvalidOperationException(Normalize.TargetTaxIdHint);
        var all = store.Rows(job.Id);
        var changed = new List<(InvoiceRow Row, string Error)>();
        var checkedFiles = new Dictionary<(string Path, string? Hash), string?>();
        foreach (var row in all.Where(r => !r.RecoveryProtected && r.Hash is not null && r.Validation != ValidationState.Stale &&
            r.Move != MoveState.Pending))
        {
            bool pdf = Path.GetExtension(row.CurrentPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
            string sourceVersion = pdf ? recognizer.Version : "image-1";
            var automatic = row.Automatic;
            bool outdatedNative = pdf && automatic?.State is not (RecognitionState.Cloud or RecognitionState.CloudFailed or RecognitionState.NoInvoice) &&
                !(row.SourcePageCount > 1 && automatic?.Local?.Native is null && row.Locations is { Length: > 0 }) &&
                (automatic?.Local is null ? automatic?.Version != sourceVersion :
                row.Review is null && automatic.Local.Native is { } native && native.Version != sourceVersion);
            // Fresh execution failures contain at most trusted native fields. They can protect a
            // duplicate without a working runtime or a repeat OCR attempt just to export exceptions.
            bool usesModelEvidence = row.UsesLocalEvidenceForOutput && automatic?.StoredConflictOnly != true &&
                (automatic?.State == RecognitionState.LocalConsensus ||
                    automatic is { State: RecognitionState.LocalDisputed, Local: null or { Xiaomi.Failed: false, Paddle.Failed: false } });
            bool outdatedOcr = row.UsesOldOcrRules || usesModelEvidence &&
                (OcrVersion(sourceVersion, CancellationToken.None, automatic?.OcrRotation) is not { } version ||
                    automatic!.Version != (automatic.ForcedOcr ? version + "/forced" : version));
            if (outdatedNative || outdatedOcr)
            {
                changed.Add((row, "解析规则已更新，请恢复任务重新读取。"));
                continue;
            }
            var key = (row.CurrentPath, row.Hash);
            if (!checkedFiles.TryGetValue(key, out var problem)) checkedFiles[key] = problem = FileProblem(row);
            if (problem is not null) changed.Add((row, problem));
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

    internal static void RequireCurrentOcrRules(IReadOnlyList<InvoiceRow> rows)
    {
        if (rows.Any(row => row.UsesOldOcrRules))
            throw new InvalidOperationException("历史任务含旧版 OCR 记录，请先恢复任务重新核对。");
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

    internal static string HashFile(string path, CancellationToken token = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!token.CanBeCanceled) return Convert.ToHexString(SHA256.HashData(stream));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = stream.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
