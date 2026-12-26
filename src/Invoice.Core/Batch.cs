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
        var sources = store.Rows(job.Id).Where(r => r.ParentSourceId is null).ToArray();
        var known = sources.ToLookup(r => r.CurrentPath, StringComparer.Ordinal);
        var forcedSource = forceOcrRow is long forcedRow ? store.Rows(job.Id).FirstOrDefault(r => r.Id == forcedRow)?.SourceId : null;
        var cloudForJob = job.Settings.RecognitionMode == RecognitionMode.LocalOnly ? null : cloud;
        cloudForJob?.BeginOperation();
        var pendingCloud = new Queue<Action>();
        var inFlight = new Dictionary<(string Hash, string Key), Task<CloudDocument>>();
        try
        {
            progress?.Report(new(0, 0, "正在扫描文件夹…"));
            Scan(job.Folder);
            var aliases = sources.ToLookup(r => r.CurrentPath, StringComparer.OrdinalIgnoreCase);
            var scanned = paths.ToLookup(path => path, StringComparer.OrdinalIgnoreCase);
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
                var candidates = known[path].ToArray();
                // Only reuse an unambiguous spelling of the same filesystem entry.
                // Process still checks the content hash before retaining manual decisions.
                if (scanned[path].Count() == 1 && aliases[path].Count() > candidates.Length &&
                    LockedFile.ResolvePath(path) is { } resolved)
                    candidates = aliases[path].Where(r => r.CurrentPath == path ||
                        !r.RecoveryProtected && r.Move != MoveState.Pending && LockedFile.ResolvePath(r.CurrentPath) == resolved).ToArray();
                var prior = SelectSource(path, candidates, token);
                var row = prior is null ? store.AddRow(job.Id, path) : prior with { CurrentPath = path };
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
                var conflicting = current.Where(r => r.Validation == ValidationState.Conflict).ToArray();
                var repairs = conflicting.Where(r => r.Review is null).Select(r => r.SourceId).Distinct().ToArray();
                var byId = current.ToDictionary(row => row.Id);
                foreach (long id in repairs)
                {
                    token.ThrowIfCancellationRequested();
                    var source = byId[id];
                    var identities = conflicting.Where(r => r.SourceId == id).Select(r => InvoiceRules.Identity(r.Fields)).ToHashSet();
                    var peers = conflicting.Where(r => r.SourceId == id || identities.Contains(InvoiceRules.Identity(r.Fields)))
                        .Select(r => new { r.Hash, r.Fields, r.Locations, r.Automatic?.RetainedNativeConflicts, r.Automatic?.RetainedDuplicateEvidence,
                            r.Automatic?.OcrRotation, r.Automatic?.Confirmed }).Select(Store.Pack).Distinct().Order(StringComparer.Ordinal).ToArray();
                    Process(job, source, false, null, cloudForJob, forceCloud: false, conflict: true,
                        message => progress?.Report(new(processed, paths.Count, $"{message} · {source.Name}")), token,
                        conflictEvidence: Store.Pack(peers));
                }
            }
            store.Atomic(() =>
            {
                foreach (var row in sources.Where(r => !seen.Contains(r.Id) && !r.RecoveryProtected && r.Move != MoveState.Pending))
                    MarkSourceStale(row, "当前文件未找到或所在目录无法扫描。");
                Validate(job);
                SaveScanResult(finished: true);
                new Renaming(store).RefreshDerivedState(job, store.Rows(job.Id));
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

        bool IsGenerated(string path, DerivedInvoiceFile derived)
        {
            string hash = HashFile(path, token);
            if (hash == derived.Hash || derived.Retired && hash == derived.RetainedHash) return true;
            if (!derived.Retired || derived.FileIdentity is null) return false;
            try
            {
                using var locked = LockedFile.Open(path, rename: false);
                return locked.Identity == derived.FileIdentity;
            }
            catch (System.ComponentModel.Win32Exception) { return false; }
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
                            (!generated.TryGetValue(file, out var derived) || !IsGenerated(file, derived))) paths.Add(file);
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
            if (job.Finished) new Renaming(store).RefreshDerivedState(job, store.Rows(job.Id));
        });
        return new(store.GetJob(job.Id), warnings);
    }

    // A journaled move can land on a name used by an older, now missing invoice.
    // Resolve only within this path, never by looking for identical copies elsewhere.
    private static InvoiceRow? SelectSource(string path, InvoiceRow[] candidates, CancellationToken token)
    {
        if (candidates.Length <= 1) return candidates.FirstOrDefault();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (LockedFile.TryIdentity(stream.SafeFileHandle) is { } identity)
            {
                var matches = candidates.Where(r => r.FileIdentity == identity).ToArray();
                if (matches.Length == 1) return matches[0];
                candidates = matches.Length > 0 ? matches : candidates.Where(r => r.FileIdentity is null).ToArray();
            }
            if (candidates.Length == 0) return null;
            var hash = HashStream(stream, token);
            var same = candidates.Where(r => (r.Hash ?? r.LastReadableHash) == hash).ToArray();
            if (same.Length == 1) return same[0];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Let Process record the read error without clearing a historical review.
        }
        return candidates.FirstOrDefault(r => r.Hash is null && r.LastReadableHash is null);
    }

    private void Process(Job job, InvoiceRow row, bool force, int? rotationOverride, CloudInvoiceRecognition? cloudForJob,
        bool forceCloud, bool conflict, Action<string> report, CancellationToken token, IReadOnlySet<int>? selectedPages = null,
        IReadOnlyList<InvoiceRow>? selectedInvoices = null,
        Action<Action>? defer = null, Dictionary<(string Hash, string Key), Task<CloudDocument>>? inFlight = null,
        CloudDocument? failedCloud = null, string? conflictEvidence = null, bool preserveLegacyOnFailure = false)
    {
        try
        {
            var bytes = ReadSnapshot(row.CurrentPath, token, out var identity);
            row = row with { FileIdentity = identity, LastReadableHash = null };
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
            if (same && !force && !forceCloud && !conflict && !canCloud && failedCloud is null &&
                (row.Automatic?.State is RecognitionState.Cloud or RecognitionState.NoInvoice || row.SourceInvoiceCount > 1))
            {
                var previous = new[] { row }.Concat(store.SourceChildren(job.Id, row.Id)).Where(r => !r.Superseded && r.Hash == hash).ToArray();
                if (previous.Any(r => r.Automatic?.State is RecognitionState.Cloud or RecognitionState.NoInvoice))
                {
                    store.Atomic(() =>
                    {
                        foreach (var saved in previous)
                            store.SaveRow(ClassificationWorkflow.RevalidateStored(saved with
                                { CurrentPath = row.CurrentPath, FileIdentity = identity, LastReadableHash = null,
                                    Validation = ValidationState.Pending, ReadAt = DateTimeOffset.Now }, job.Categories));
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
            string? cloudKey = canCloud ? $"{cloudForJob!.Version}/{rotation}/normal" : null;
            var cachedCloud = cloudKey is not null && !force && !forceCloud && !conflict ? store.CachedCloud(hash, cloudKey) : null;
            bool useCloudCache = cachedCloud?.Complete == true && !cachedCloud.Invoices.Any(r => InvoiceRules.NeedsBuyerTaxId(r.Result, job));
            bool pendingCloudTax = cachedCloud?.Invoices.Any(r => InvoiceRules.NeedsBuyerTaxId(r.Result, job)) == true;
            var sourceRows = same ? new[] { row }.Concat(store.SourceChildren(job.Id, row.Id))
                .Where(r => !r.Superseded && r.Hash == hash).ToArray() : [];
            bool refreshLegacyCloud = sourceRows.Any(r => r.Automatic?.IsLegacyCloud == true);
            bool taskAssociation = sourceRows.Any(r => r.Review is not null && r.AssociationPending);
            var priorReadings = sourceRows.Where(r => r.Review is null && r.Automatic is { } auto && !auto.IsLegacyCloud &&
                (auto.State is RecognitionState.Cloud or RecognitionState.CloudFailed || auto.HasUsableCore))
                .Select(r => Observation(r, rotationOverride)).ToArray();
            var result = native;
            var previousConflict = same && row.HasOcrConflictEvidence &&
                (row.Automatic?.Local?.Native is not { } previousNative || previousNative.Version == native.Version)
                ? row.Automatic : null;
            if (previousConflict is not null && !force && !pdf && row.CanReplayImageConflict)
                result = RetainConflictEvidence(previousConflict, forced);
            else if (!forceCloud && !conflict && cachedCloud is null && !(preserveLegacyOnFailure && refreshLegacyCloud) &&
                (force || !canCloud || job.Settings.RecognitionMode != RecognitionMode.CloudFirst) &&
                ocr is not null && (native.Cardinality != Cardinality.Multiple || ocr.SupportsPageSequences) &&
                native.State != RecognitionState.Error &&
                (forced || !native.IsTrusted || InvoiceRules.NeedsBuyerTaxId(native, job)))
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
                }, [new(p.Page, Rotation: p.Result.Local?.Image?.ExtraRotation ?? rotation ?? 0)])));
            }
            bool needsCloud = readings is null
                ? !Reliable(result) || InvoiceRules.NeedsBuyerTaxId(result, job) || same && row.SourceInvoiceCount > 1
                : incomplete || InConflict(readings) || readings.Any(r => InvoiceRules.NeedsBuyerTaxId(r.Result, job)) ||
                    pdf && pageCount > 1 || readings.Any(r => r.Locations.Length > 1);
            if (canCloud && (forceCloud || conflict || refreshLegacyCloud || taskAssociation ||
                rotationOverride is not null && sourceRows.Any(r => r.Automatic?.State == RecognitionState.Cloud) || cachedCloud is not null && (cachedCloud.Complete || !Reliable(native) || pendingCloudTax ||
                same && (row.SourceInvoiceCount > 1 || row.Automatic?.State == RecognitionState.Cloud)) ||
                row.Review?.ContentHash != hash && needsCloud))
            {
                var baseline = forceCloud || conflict ? store.CachedCloud(hash, cloudKey!) : cachedCloud;
                string? arbitrationKey = conflict ? cloudKey + "/arbitrated/" +
                    InvoiceClassification.Digest(new
                    {
                        conflictEvidence,
                        Current = (baseline?.Invoices ?? priorReadings).Select(r => new { r.Result.Fields, r.Locations, r.Result.Confirmed })
                    }) : null;
                if (!forceCloud && (!conflict && useCloudCache ||
                    conflict && baseline?.Complete == true && store.CachedCloud(hash, arbitrationKey!) is not null))
                {
                    FinishCloud(baseline!);
                    return;
                }
                report(conflict ? "云端复核重复发票" : "云端识别或复核中");
                var attemptKey = (hash, arbitrationKey ?? cloudKey!);
                if (forceCloud || inFlight?.TryGetValue(attemptKey, out var request) != true)
                {
                    request = ReadCloud(baseline);
                    if (!forceCloud && inFlight is not null) inFlight[attemptKey] = request;
                }
                void FinishRequest()
                {
                    try
                    {
                        var received = request!.GetAwaiter().GetResult();
                        bool cacheable = received.PageCount > 0 && (received.Complete || received.Invoices.Any(r => !r.PageProblem));
                        FinishCloud(received, cacheable ? () =>
                        {
                            store.SaveCloud(hash, cloudKey!, received);
                            if (arbitrationKey is not null && received.Complete)
                                store.SaveCloud(hash, arbitrationKey, new([], 0, [], []));
                        } : null);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SaveReadFailure(ex); }
                    finally { if (!forceCloud) inFlight?.Remove(attemptKey); }
                }
                if (defer is null) FinishRequest();
                else defer(FinishRequest);
                return;

                async Task<CloudDocument> ReadCloud(CloudDocument? previous)
                {
                    bool requestBuyerTax = job.Settings.BuyerTaxId.Length > 0;
                    var missing = previous?.Invoices.Where(r => !r.Result.IsTrusted || requestBuyerTax &&
                        InvoiceRules.NeedsBuyerTaxId(r.Result, job)).SelectMany(r => r.Locations).Select(location => location.Page).ToHashSet();
                    if (previous is not null && missing is not null)
                        missing.UnionWith(Enumerable.Range(1, previous.PageCount).Except(previous.CoveredPages));
                    var scopes = selectedPages ?? (!forceCloud && !conflict && missing is { Count: > 0 } ? missing : null);
                    var history = previous ?? new CloudDocument([], same ? row.SourcePageCount : 0, [], []);
                    if (previous is null && priorReadings.Length > 0)
                    {
                        var current = new CloudDocument(priorReadings, row.SourcePageCount,
                            priorReadings.Where(r => !r.PageProblem).SelectMany(r => r.Locations).Select(l => l.Page).Distinct().ToArray(), []);
                        history = history.Reconcile(current);
                    }
                    if (previous is null)
                    {
                        var verifiedLocal = readings?.Where(r => Reliable(r.Result)).ToArray() ??
                            (Reliable(result) ? [new(result, [new(1)])] : []);
                        if (verifiedLocal.Length > 0)
                            history = history.Reconcile(new(verifiedLocal, pageCount,
                                verifiedLocal.SelectMany(r => r.Locations).Select(l => l.Page).Distinct().ToArray(), []));
                    }
                    string? selection = history.Invoices.Length == 0 && selectedInvoices is null ? null :
                        "复核相关页面上的全部票据。若明确否定旧记录或归为附件，请标明实际范围。已有记录：" +
                        Store.Pack(history.Invoices.Where(r => scopes is null || r.Locations.Any(l => scopes.Contains(l.Page)))
                            .Select(r => new { reference = CloudInvoiceRecognition.ReviewReference(r), r.Result.Fields, r.Locations, r.Result.Reasons })) +
                        (selectedInvoices is { Count: > 0 } ? Store.Pack(selectedInvoices.Select(r =>
                            new { InvoiceNumber = r.Automatic?.Fields.InvoiceNumber, r.Locations })) : "");
                    var hint = conflict && row.Automatic is { } disputed && !disputed.IsLegacyCloud ? disputed : result;
                    var received = await cloudForJob!.ReadAsync(bytes, pdf, hint, job.Categories,
                        rotation, token, scopes, selection, requestBuyerTax).ConfigureAwait(false);
                    bool reviseTrusted = forceCloud || conflict || scopes is not null || rotationOverride is not null ||
                        history.Invoices.Any(r => r.Result.HasUsableCore && r.Result.State != RecognitionState.Cloud);
                    var merged = history.Reconcile(received, reviseTrusted);
                    var ambiguous = merged.Invoices.Where(r => r.MatchPending).SelectMany(r => r.Locations).Select(l => l.Page).Distinct().ToArray();
                    if (ambiguous.Length == 0 || !cloudForJob.CanRetryAssociations) return merged;
                    var focused = await cloudForJob.ReadAsync(bytes, pdf, hint, job.Categories, rotation, token, ambiguous,
                        selection + "\n请解决新旧票据之间的对应关系，并给出同页票据的边界及确认后的 previousReference。",
                        requestBuyerTax).ConfigureAwait(false);
                    return history.Reconcile(received.Reconcile(focused, reviseTrusted: true), reviseTrusted);

                }
            }
            Save();

            void FinishCloud(CloudDocument cloudResult, Action? saveCache = null)
            {
                if (HashFile(row.CurrentPath, token) != hash)
                {
                    MarkSourceStale(row, "云端识别期间文件内容已变化，请重新读取。");
                    return;
                }
                pageCount = Math.Max(pageCount, cloudResult.PageCount);
                var cloudReadings = cloudResult.Invoices;
                if (preserveLegacyOnFailure && refreshLegacyCloud && !cloudResult.Complete &&
                    !cloudReadings.Any(r => r.Result.HasUsableCore))
                    return;
                if (!cloudResult.Complete && !cloudReadings.Any(r => r.Result.IsTrusted) && !conflict && !forceCloud &&
                    ocr is not null && job.Settings.RecognitionMode == RecognitionMode.CloudFirst && !Reliable(result))
                {
                    Process(job, row, false, rotation, null, false, false, report, token, failedCloud: cloudResult);
                    return;
                }
                if (cloudResult.Complete && cloudReadings.Length == 0)
                {
                    readings = [new(new(RecognitionState.NoInvoice, "云端识别", cloudForJob!.Version,
                        Cardinality.Unknown, new(), [], ["云端确认原件没有独立发票。"],
                        Local: result.Local ?? new(null, null, null, [], pdf ? native : null),
                        OcrRotation: rotation, CloudRulesVersion: CloudInvoiceRecognition.RulesVersion), [])];
                }
                else if (cloudReadings.Length > 0)
                {
                    // This document is already reconciled with the current cache and any first-time local observations.
                    readings = cloudReadings;
                    incomplete = !cloudResult.Complete;
                }
                if (readings is not null)
                    readings = readings.Select(r => r.Result.State is RecognitionState.Cloud or RecognitionState.CloudFailed
                        ? r with { Result = r.Result with { Local = result.Local ?? new(null, null, null, [], pdf ? native : null),
                            OcrRotation = rotation, CloudRulesVersion = CloudInvoiceRecognition.RulesVersion } } : r).ToArray();
                Save(saveCache, cloudResult.CoveredPages);
            }

            void Save(Action? saveCache = null, IReadOnlyCollection<int>? coveredPages = null)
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
                SaveReadings(job, row, hash, readings, pageCount, incomplete, bytes, pdf, report, token, saveCache,
                    coveredPages, rotationOverride, canCloud ? cloudForJob : null, rotation);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SaveReadFailure(ex); }

        void SaveReadFailure(Exception ex)
        {
            MarkSourceStale(row, "文件无法读取：" + ex.Message);
            var saved = store.GetRow(row.Id);
            store.SaveRow(saved with { LastReadableHash = saved.Hash ?? saved.LastReadableHash,
                Hash = null, Review = null, Validation = ValidationState.Pending,
                Automatic = new(RecognitionState.Error, "文件读取", "", Cardinality.Unknown, new(), [], [ex.Message]) });
        }
    }

    private static bool Reliable(Recognition result) => result.HasUsableCore && !result.IsDefiniteMultiple &&
        !result.HasModelMultipleRisk && InvoiceRules.FieldProblem(result.Fields) is null &&
        result.Local?.Xiaomi?.Failed != true && result.Local?.Paddle?.Failed != true;

    private static bool InConflict(InvoiceReading[] readings) => readings.Select(r => InvoiceRules.Identity(r.Result.Fields))
        .OfType<string>().GroupBy(x => x, StringComparer.Ordinal).Any(g => g.Skip(1).Any());

    private static InvoiceReading Observation(InvoiceRow row, int? rotationOverride = null)
    {
        var automatic = row.Automatic ?? new(RecognitionState.NeedsOcr, "", "", Cardinality.Unknown, new(), [], []);
        var locations = row.Locations is { Length: > 0 } existing ? existing :
            row.SourcePageCount == 1 && automatic.State != RecognitionState.NoInvoice ? [new(1)] : [];
        var tagged = locations.Select(location =>
        {
            int fallback = automatic.State is RecognitionState.Cloud or RecognitionState.CloudFailed
                ? automatic.OcrRotation ?? 0
                : automatic.Local?.Pages?.FirstOrDefault(p => p.Page == location.Page)?.Result.Local?.Image?.ExtraRotation ??
                    automatic.Local?.Image?.ExtraRotation ?? automatic.Local?.ContentRotation ?? automatic.OcrRotation ?? 0;
            var known = location with { Rotation = location.Rotation ?? fallback };
            return rotationOverride is int angle ? known.RotateTo(angle) : known;
        }).ToArray();
        return new(automatic, tagged, automatic.IsLegacyCloud || rotationOverride is not null ? null : row.SuggestedClassification,
            row.CloudNeedsContext, row.CloudPageProblem, row.CloudUncertainFields, MatchPending: row.CloudMatchPending);
    }

    private void SaveReadings(Job job, InvoiceRow source, string hash, InvoiceReading[] readings, int pageCount, bool incomplete,
        byte[] bytes, bool pdf, Action<string> report, CancellationToken token, Action? saveCache = null,
        IReadOnlyCollection<int>? coveredPages = null, int? rotationOverride = null,
        CloudInvoiceRecognition? associationModel = null, int? rotation = null)
    {
        var previous = new[] { source }.Concat(store.SourceChildren(job.Id, source.Id)).ToArray();
        var candidates = previous.Select(r => Observation(r, rotationOverride)).ToArray();
        var used = Enumerable.Range(0, previous.Length)
            .Where(i => previous[i].Hash != hash || previous[i].Superseded).ToHashSet();
        var incomingScope = readings;
        readings = [.. readings];
        var matches = Enumerable.Repeat(-1, readings.Length).ToList();
        if (coveredPages is null && !incomplete)
            coveredPages = readings.Where(r => r.Result.HasUsableCore && !r.PageProblem).SelectMany(r => r.Locations)
                .Select(l => l.Page).Distinct().ToArray();
        var fullPages = coveredPages ?? [];
        var oldScope = candidates.Where((candidate, i) => !used.Contains(i) &&
            (!candidate.PageProblem || candidate.Locations.Any(location => !fullPages.Contains(location.Page)))).ToArray();
        foreach (int i in Enumerable.Range(0, readings.Length).OrderByDescending(i =>
            oldScope.Any(candidate => CloudInvoiceRecognition.SamePhysicalInvoice(candidate, readings[i], oldScope, incomingScope, fullPages))))
        {
            var reading = readings[i];
            var unavailable = used;
            if (!reading.PageProblem && previous.Any(r => r.ManualDistinctReferences is { Length: > 0 }))
            {
                string reference = CloudInvoiceRecognition.ReviewReference(reading);
                unavailable = used.Concat(Enumerable.Range(0, previous.Length)
                    .Where(j => previous[j].ManualDistinctReferences?.Contains(reference) == true)).ToHashSet();
            }
            int index = reading.PageProblem ? Array.FindIndex(candidates, candidate => candidate.PageProblem &&
                candidate.Locations.Select(l => l.Page).SequenceEqual(reading.Locations.Select(l => l.Page))) :
                CloudInvoiceRecognition.FindPrevious(candidates, reading, unavailable, reviseTrusted: true,
                    soleIncoming: incomingScope.Count(other => !other.PageProblem && CloudInvoiceRecognition.SharesPage(other, reading)) == 1,
                    physicalPeers: oldScope, observedPeers: incomingScope, coveredPages: fullPages);
            if (index < 0 && !reading.PageProblem)
            {
                var aliases = Enumerable.Range(0, previous.Length)
                    .Where(j => !unavailable.Contains(j) && MatchesManualIdentity(j, reading)).ToArray();
                if (aliases.Length == 1) index = aliases[0];
            }
            if (index < 0 || used.Contains(index)) continue;
            used.Add(index);
            matches[i] = index;
        }
        var manualIndexes = Enumerable.Range(0, previous.Length).Where(i => !used.Contains(i) &&
            previous[i].Review is { } manual && (manual.ContentHash ?? previous[i].Hash) == hash).ToArray();
        var distinctByManual = manualIndexes.ToDictionary(i => i, i =>
            (previous[i].ManualDistinctReferences ?? []).ToHashSet(StringComparer.Ordinal));
        var competing = manualIndexes.SelectMany(manualIndex => Enumerable.Range(0, incomingScope.Length)
            .Where(i => incomingScope[i].Result.HasUsableCore && !incomingScope[i].PageProblem &&
                CloudInvoiceRecognition.SharesPage(candidates[manualIndex], incomingScope[i]) &&
                !CloudInvoiceRecognition.DisjointOnSharedPage(candidates[manualIndex], incomingScope[i]))
            .Select(automaticIndex => (Manual: manualIndex, Automatic: automaticIndex))).ToArray();
        if (associationModel is not null)
        {
            var pendingPairs = competing.Where(pair =>
                !distinctByManual[pair.Manual].Contains(CloudInvoiceRecognition.ReviewReference(incomingScope[pair.Automatic]))).ToArray();
            if (pendingPairs.Length > 0)
            {
                report("云端核对人工记录关联中");
                var decisions = new List<(int Manual, int Automatic, bool SameInvoice)>();
                var pages = pendingPairs.SelectMany(pair => candidates[pair.Manual].Locations.Select(l => l.Page)
                    .Intersect(incomingScope[pair.Automatic].Locations.Select(l => l.Page))).Distinct().Order();
                foreach (int page in pages)
                {
                    var pairs = pendingPairs.Where(pair => candidates[pair.Manual].Locations.Any(l => l.Page == page) &&
                        incomingScope[pair.Automatic].Locations.Any(l => l.Page == page)).ToArray();
                    var manuals = pairs.Select(pair => pair.Manual).Distinct().ToDictionary(i => $"m{i}", i => i);
                    var automatic = pairs.Select(pair => pair.Automatic).Distinct().ToDictionary(i => $"a{i}", i => i);
                    var answers = associationModel.AssociatePageAsync(bytes, pdf, page, rotation,
                        manuals.Select(entry => new AssociationCandidate(entry.Key, previous[entry.Value].Fields,
                            candidates[entry.Value].Locations)).ToArray(),
                        automatic.Select(entry => new AssociationCandidate(entry.Key, incomingScope[entry.Value].Result.Fields,
                            incomingScope[entry.Value].Locations)).ToArray(), token).GetAwaiter().GetResult();
                    foreach (var answer in answers)
                    {
                        var pair = (Manual: manuals[answer.ManualReference], Automatic: automatic[answer.AutomaticReference]);
                        if (pairs.Contains(pair)) decisions.Add((pair.Manual, pair.Automatic, answer.SameInvoice));
                    }
                }
                if (HashFile(source.CurrentPath, token) != hash)
                {
                    MarkSourceStale(source, "云端复核期间文件内容已变化，请重新读取。");
                    return;
                }
                var confirmedLinks = decisions.Distinct().GroupBy(d => (d.Manual, d.Automatic))
                    .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
                foreach (var link in confirmedLinks.Where(d => !d.SameInvoice))
                    distinctByManual[link.Manual].Add(CloudInvoiceRecognition.ReviewReference(incomingScope[link.Automatic]));
                var same = confirmedLinks.Where(d => d.SameInvoice).ToArray();
                foreach (var link in same.Where(d => same.Count(other => other.Manual == d.Manual ||
                    other.Automatic == d.Automatic) == 1))
                {
                    int oldMatch = matches[link.Automatic];
                    if (oldMatch >= 0 && previous[oldMatch].Review is not null) continue;
                    if (oldMatch >= 0) used.Remove(oldMatch);
                    used.Add(link.Manual);
                    matches[link.Automatic] = link.Manual;
                    // This reference is only a projection for this job, separate from the shared document.
                    readings[link.Automatic] = incomingScope[link.Automatic] with
                    {
                        PreviousReference = CloudInvoiceRecognition.ReviewReference(candidates[link.Manual])
                    };
                }
            }
        }
        // Apply task-local manual decisions only after matching the automatic results one-to-one.
        // An unassociated decision stays available without counting a second copy on an ambiguous page.
        var unassociated = new HashSet<int>();
        for (int i = 0; i < previous.Length; i++)
        {
            var old = previous[i];
            if (used.Contains(i) || old.Review is null || (old.Review.ContentHash ?? old.Hash) != hash) continue;
            var retained = candidates[i];
            if (competing.Any(pair => pair.Manual == i &&
                    !distinctByManual[i].Contains(CloudInvoiceRecognition.ReviewReference(incomingScope[pair.Automatic]))) ||
                old.AssociationPending && !incomingScope.Any(r => r.Result.HasUsableCore || r.Result.State == RecognitionState.NoInvoice))
                unassociated.Add(i);
            if (incomingScope.Length == 1 && readings.Length == 1 && ReferenceEquals(incomingScope[0], readings[0]) && readings is
                [{ Result.State: RecognitionState.NoInvoice } or { Result.HasUsableCore: false, Locations.Length: 0 }])
            {
                readings = [];
                matches.Clear();
            }
            readings = [.. readings, retained];
            matches.Add(i);
        }
        int primary = matches.IndexOf(0);
        if (primary < 0) primary = matches.IndexOf(-1);
        if (primary < 0) primary = 0;
        int count = readings.Select((reading, i) =>
        {
            int match = matches[i];
            return unassociated.Contains(match) ? null :
                match >= 0 && previous[match].Review is { } manual && KeepsMatchedDecision(match, reading)
                    ? InvoiceRules.Identity(manual.Fields) : InvoiceRules.Identity(reading.Result.Fields);
        }).OfType<string>().Distinct().Count();

        bool MatchesManualIdentity(int index, InvoiceReading reading) => !previous[index].AssociationPending &&
            previous[index].Review is { } manual &&
            (manual.ContentHash ?? previous[index].Hash) == hash && InvoiceRules.Identity(manual.Fields) is { } identity &&
            identity == InvoiceRules.Identity(reading.Result.Fields) &&
            !CloudInvoiceRecognition.DisjointOnSharedPage(candidates[index], reading) &&
            CloudInvoiceRecognition.SharesPage(candidates[index], reading);

        bool KeepsMatchedDecision(int index, InvoiceReading reading) =>
            ReferenceEquals(candidates[index], reading) ||
            CloudInvoiceRecognition.SameIdentity(candidates[index], reading) &&
                !CloudInvoiceRecognition.DisjointOnSharedPage(candidates[index], reading) ||
            CloudInvoiceRecognition.SamePhysicalInvoice(candidates[index], reading, oldScope, incomingScope, fullPages) ||
            MatchesManualIdentity(index, reading) ||
            reading.PreviousReference == CloudInvoiceRecognition.ReviewReference(candidates[index]) &&
                CloudInvoiceRecognition.SharesPage(candidates[index], reading) &&
                !CloudInvoiceRecognition.DisjointOnSharedPage(candidates[index], reading);

        var prepared = new List<InvoiceRow>();
        for (int i = 0; i < readings.Length; i++)
        {
            var reading = readings[i];
            int matched = matches[i];
            var old = matched >= 0 ? previous[matched] : i == primary ? source : null;
            var target = i == primary ? source : matched > 0 ? previous[matched] : source with
            {
                Id = 0, ParentSourceId = source.Id, Move = MoveState.None, FileMessage = "", Export = ExportState.None
            };
            bool same = old?.Hash == hash;
            bool legacySingle = i == primary && readings.Length == 1 && source.SourceInvoiceCount <= 1 &&
                reading.Result.State != RecognitionState.NoInvoice &&
                (source.Locations is not { Length: > 0 } || source.Review is not null && reading.Result.Fields.InvoiceNumber is null);
            bool keep = matched >= 0 && KeepsMatchedDecision(matched, reading) || legacySingle;
            var review = !keep || old is null ? null : same ? old.Review : store.ReviewFor(old.Id, hash);
            var recognized = target with
            {
                Hash = hash, CurrentPath = source.CurrentPath, FileIdentity = source.FileIdentity, LastReadableHash = null,
                Automatic = reading.Result, Review = review,
                ReadAt = DateTimeOffset.Now, Validation = ValidationState.Pending, Locations = CloudInvoiceRecognition.CombineLocations([], reading.Locations),
                Classification = !keep || old is null ? null : old.Classification?.Hash == hash
                    ? old.Classification : !same && readings.Length == 1 && source.SourceInvoiceCount == 1
                        ? store.ManualCategoryFor(old.Id, hash) : null,
                SuggestedClassification = reading.Category, SourceInvoiceCount = count, SourcePageCount = pageCount,
                Superseded = false, SourceIncomplete = incomplete || unassociated.Count > 0,
                CloudNeedsContext = reading.NeedsContext, CloudPageProblem = reading.PageProblem, CloudUncertainFields = reading.Uncertain,
                ManualAssociationPending = review is not null && unassociated.Contains(matched),
                CloudMatchPending = reading.MatchPending &&
                    (!distinctByManual.TryGetValue(matched, out var distinctEvidence) || distinctEvidence.Count == 0),
                ManualDistinctReferences = review is not null && distinctByManual.TryGetValue(matched, out var distinct)
                    ? [.. distinct.Order(StringComparer.Ordinal)] : null
            };
            prepared.Add(classification.DuringScan(job, recognized, keep && same ? old!.Automatic : null, bytes, pdf,
                () => report("自动分类中"), token));
        }
        if (prepared.Any(row => row.Validation == ValidationState.Stale))
        {
            MarkSourceStale(source, "处理期间原件内容已变化，请重新读取。");
            return;
        }
        store.Atomic(() =>
        {
            if (source.SourceInvoiceCount == 1 && source.Hash != hash)
                store.RememberCategory(source);
            foreach (var row in prepared)
                store.SaveRow(row.Id == 0 ? row with { Id = store.AddRow(job.Id, source.OriginalPath).Id } : row);
            var active = prepared.Select(r => r.Id).ToHashSet();
            foreach (var child in previous.Skip(1).Where(c => !c.Superseded && !active.Contains(c.Id)))
                store.SaveRow(child with { Superseded = true });
            saveCache?.Invoke();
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

    public Job Revalidate(Job job, string target, CancellationToken token = default)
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
            if (updated.Finished) new Renaming(store).RefreshDerivedState(updated, store.Rows(updated.Id));
        });
        if (updated.Finished && target.Length > 0 && updated.Settings.RecognitionMode != RecognitionMode.LocalOnly && cloud?.Available == true)
        {
            var unknownTax = store.Rows(job.Id).Where(r => r.Validation == ValidationState.Pending && r.Review is null &&
                r.Automatic is { HasUsableCore: true } automatic && InvoiceRules.NeedsBuyerTaxId(automatic, updated))
                .Select(r => r.Id).ToHashSet();
            if (unknownTax.Count > 0) return RetryCloud(updated, unknownTax, null, token).Job;
        }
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
        if (row.AssociationPending && cloud?.Available == true && job.Settings.RecognitionMode != RecognitionMode.LocalOnly)
            RefreshCloudSources(job, new HashSet<long> { row.SourceId });
    }

    private void RefreshOutputSources(Job job)
    {
        var outdated = store.Rows(job.Id).Where(r => r.UsesOldCloudRules).ToArray();
        if (outdated.Length == 0) return;
        if (cloud?.Available == true && job.Settings.RecognitionMode != RecognitionMode.LocalOnly)
            RefreshCloudSources(job, outdated.Select(r => r.SourceId).ToHashSet());
        else
            Validate(job);
    }

    private void RefreshCloudSources(Job job, IReadOnlySet<long> sourceIds)
    {
        cloud!.BeginOperation();
        var sources = store.Rows(job.Id).Where(row => sourceIds.Contains(row.Id) && row.HasCurrentSource).ToArray();
        foreach (var source in sources)
        {
            if (FileProblem(source) is not null) continue;
            Process(job, source, false, null, cloud, false, false, _ => { }, CancellationToken.None,
                preserveLegacyOnFailure: true);
        }
        store.Atomic(() =>
        {
            store.InvalidateExport(job.Id);
            Validate(job);
            if (job.Finished) new Renaming(store).RefreshDerivedState(job, store.Rows(job.Id));
        });
    }

    public void CheckCurrent(Job job, bool refreshCloud = true)
    {
        job = store.GetJob(job.Id);
        if (!job.Finished)
            throw new InvalidOperationException("请先处理完任务，再导出或执行重命名。");
        if (Normalize.OptionalTargetTaxIds(job.Settings.BuyerTaxId) != job.Settings.BuyerTaxId)
            throw new InvalidOperationException(Normalize.TargetTaxIdHint);
        if (refreshCloud) RefreshOutputSources(job);
        else if (store.Rows(job.Id).Any(r => r.UsesOldCloudRules)) Validate(job);
        var all = store.Rows(job.Id);
        var changed = new List<(InvoiceRow Row, string Error)>();
        var checkedFiles = new Dictionary<(string Path, string? Hash), string?>();
        foreach (var row in all.Where(r => !r.UsesOldCloudRules && !r.RecoveryProtected && r.Hash is not null && r.Validation != ValidationState.Stale &&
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

    internal static IReadOnlyList<InvoiceRow> RowsForOutput(Job job, IReadOnlyList<InvoiceRow> rows) =>
        rows.Any(r => r.UsesOldCloudRules || r.AssociationPending) ? InvoiceRules.Validate(rows, job.Settings.BuyerTaxId) : rows;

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

    public static byte[] ReadSnapshot(string path, CancellationToken token = default) => ReadSnapshot(path, token, out _);

    private static byte[] ReadSnapshot(string path, CancellationToken token, out string? identity)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        identity = LockedFile.TryIdentity(stream.SafeFileHandle);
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
        return HashStream(stream, token);
    }

    private static string HashStream(Stream stream, CancellationToken token)
    {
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
