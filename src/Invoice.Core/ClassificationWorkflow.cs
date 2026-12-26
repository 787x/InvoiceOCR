namespace Invoice.Core;

public record ReclassificationResult(int Updated, int UnverifiedFiles);

public sealed class ClassificationWorkflow(Store store, IInvoiceRecognizer recognizer, IInvoiceCategoryModel? model = null,
    CloudInvoiceRecognition? cloud = null)
{
    internal InvoiceRow DuringScan(Job job, InvoiceRow row, Recognition? previous, byte[] snapshot, bool pdf, Action onModel, CancellationToken token)
    {
        if (!row.HasCurrentSource) return row;
        var settings = job.Categories;
        var existing = row.CurrentClassification;
        if (existing?.Source == ClassificationSource.Manual)
            return row with { Classification = WithCurrentConfiguration(existing, settings) };
        if (!settings.Enabled)
            return existing?.Source is ClassificationSource.Rule or ClassificationSource.Xiaomi
                ? RevalidateStored(row, settings, ReadEvidence(row.Automatic, previous)) : row;
        bool ranModel = false;
        var classification = PredictWithCloud(job, row, snapshot, pdf, settings, () => { ranModel = true; onModel(); }, token, previous: previous);
        if (ranModel)
        {
            try
            {
                if (Batch.HashFile(row.CurrentPath, token) != row.Hash)
                    return row with { Validation = ValidationState.Stale, Message = "分类期间文件内容已变化，请重新读取。" };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return row with { Validation = ValidationState.Stale, Message = "分类后无法核对文件，请重新读取。" };
            }
        }
        return row with { Classification = classification };
    }

    public void SetManual(Job job, long rowId, string choice, string? expectedHash)
    {
        var row = store.Rows(job.Id).Single(r => r.Id == rowId);
        if (!row.HasCurrentSource || row.Hash != expectedHash || Batch.HashFile(row.CurrentPath) != row.Hash)
            throw new InvalidOperationException("文件内容或状态已变化，请重新扫描后修改分类。");
        store.Atomic(() =>
        {
            var settings = store.GetJob(job.Id).Categories;
            var current = store.GetRow(rowId);
            if (current.Hash != expectedHash || current.CurrentPath != row.CurrentPath ||
                !current.HasCurrentSource || Store.IsProtectedPath(store.PendingFilePaths(), current.CurrentPath))
                throw new InvalidOperationException("文件状态已变化，请重新扫描后修改分类。");
            if (!settings.Choices.Contains(choice, StringComparer.Ordinal))
                throw new ArgumentException("请选择当前任务中的分类。");
            var existing = current.CurrentClassification;
            string? category = choice == ClassificationSettings.Pending ? null : choice;
            if (existing is { Source: ClassificationSource.Manual, NeedsSelection: false } && existing.Category == category)
                return;
            Save(current, new(category, null, ClassificationSource.Manual, current.Hash!, settings.Fingerprint,
                InvoiceClassification.Version));
            store.SaveExport(new(job.Id, current.CurrentPath, DateTimeOffset.Now, "人工分类", $"{current.Category} → {choice}"));
        });
    }

    public ReclassificationResult Reclassify(Job job, long? onlyRow, bool overwriteManual, ClassificationSettings? newSettings,
        IProgress<BatchProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        cloud?.BeginOperation();
        if (newSettings is not null)
        {
            var applied = newSettings.Validate();
            ApplySettings(job.Id, applied);
            if (!applied.Enabled) return new(0, 0);
        }
        var settings = store.GetJob(job.Id).Categories;
        var rows = store.Rows(job.Id).Where(r => onlyRow is null || r.Id == onlyRow).ToArray();
        int processed = 0, updated = 0, unverified = 0;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(new(processed++, rows.Length, $"正在分类 · {row.Name}"));
            if (!row.HasCurrentSource || !overwriteManual && row.CurrentClassification?.Source == ClassificationSource.Manual)
                continue;
            ClassificationResult result;
            try
            {
                var snapshot = Batch.ReadSnapshot(row.CurrentPath, token);
                if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(snapshot)) != row.Hash)
                {
                    unverified++;
                    continue;
                }
                result = PredictWithCloud(job, row, snapshot, string.Equals(Path.GetExtension(row.CurrentPath), ".pdf", StringComparison.OrdinalIgnoreCase), settings,
                    () => progress?.Report(new(processed - 1, rows.Length, $"自动分类中 · {row.Name}")), token,
                    refreshModel: newSettings is null);
                if (Batch.HashFile(row.CurrentPath, token) != row.Hash)
                {
                    unverified++;
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Preserve the current result if the file can no longer be verified against the scan.
                unverified++;
                continue;
            }
            token.ThrowIfCancellationRequested();
            store.Atomic(() =>
            {
                var current = store.GetRow(row.Id);
                if (store.GetJob(job.Id).Categories.Fingerprint != settings.Fingerprint ||
                    current.Hash != row.Hash || current.CurrentPath != row.CurrentPath || !current.HasCurrentSource ||
                    Store.Pack(current.Classification) != Store.Pack(row.Classification) ||
                    Store.IsProtectedPath(store.PendingFilePaths(), current.CurrentPath))
                    return;
                if (result is { Source: ClassificationSource.Xiaomi, Observation: { } observation })
                    result = InvoiceClassification.VerifyPrediction(current, settings, observation, result);
                if (Store.Pack(current.Classification) == Store.Pack(result)) return;
                Save(current, result);
                updated++;
            });
        }
        progress?.Report(new(processed, rows.Length, "分类已完成。"));
        return new(updated, unverified);
    }

    private void ApplySettings(long jobId, ClassificationSettings settings) => store.Atomic(() =>
    {
        var job = store.GetJob(jobId);
        if (job.Settings.Classification is { } previous &&
            previous.Fingerprint == settings.Fingerprint && previous.Enabled == settings.Enabled) return;
        bool changed = job.Categories.Fingerprint != settings.Fingerprint;
        store.SaveJob(job with { Settings = job.Settings with { Classification = settings } });
        if (changed)
        {
            store.InvalidateExport(jobId);
            foreach (var row in store.Rows(jobId))
            {
                if (row.Classification is not { } existing) continue;
                var classification = existing.Source == ClassificationSource.Manual
                    ? WithCurrentConfiguration(existing, settings)
                    : Unassign(existing, "任务分类条件已变更，可主动重新分类。");
                if (classification != existing) store.SaveRow(row with { Classification = classification });
            }
        }
        store.SaveExport(new(jobId, "", DateTimeOffset.Now, "应用分类设置", string.Join("、", settings.Choices)));
    });

    private static bool HasExcludedCloudItem(ClassificationSettings settings, ClassificationResult result)
    {
        var category = settings.Categories.FirstOrDefault(c => c.Name == result.Category);
        return category is not null && InvoiceClassification.HasExcludedItem(category,
            (result.ItemEvidence ?? [result.Evidence ?? ""]).Concat(result.Observation?.Items ?? []));
    }

    internal static InvoiceRow RevalidateStored(InvoiceRow row, ClassificationSettings settings, CategoryEvidence? evidence = null)
    {
        if (row.CurrentClassification is { Source: ClassificationSource.Cloud } cloudResult)
            return cloudResult.Configuration != settings.Fingerprint || row.HasUnresolvedMultipleRisk ||
                HasExcludedCloudItem(settings, cloudResult) ||
                cloudResult.SourceScope is { } scope && scope != CloudScope(row, cloudResult.Observation ?? new([])) ||
                cloudResult.SourceScope is null && row.Review is not null &&
                    InvoiceRules.Identity(row.Fields) != InvoiceRules.Identity(row.Automatic?.Fields ?? new())
                ? row with { Classification = Unassign(cloudResult, "分类条件或发票记录已变化，可重新分类。") } : row;
        if (row.CurrentClassification is not { Source: ClassificationSource.Rule or ClassificationSource.Xiaomi } saved)
            return row;
        if (saved.Configuration != settings.Fingerprint)
            return row with { Classification = Unassign(saved, "任务分类条件已变更，可主动重新分类。") };
        if (row.HasUnresolvedMultipleRisk)
            return row with { Classification = Unassign(saved, "需先核对原件是否为单张发票。") };

        // The observation came from the same bytes. Prefer newly produced reliable evidence during a scan.
        var current = evidence ?? ReadEvidence(row.Automatic);
        var observation = saved.Observation is null ? current :
            current is { ConfirmedEmpty: true } or { CompleteItems: true }
                ? CategoryLayout.MergeMetadata(current, saved.Observation)
                : CategoryLayout.MergeMetadata(saved.Observation, current);
        var result = saved.Source == ClassificationSource.Xiaomi
            ? InvoiceClassification.VerifyPrediction(row, settings, observation, saved)
            : InvoiceClassification.Match(settings, observation)?.Name == saved.Category
                ? saved : Unassign(saved, "现有项目证据无法确认此前的规则分类。");
        return row with { Classification = result };
    }

    private static ClassificationResult Unassign(ClassificationResult value, string reason) => value with
    {
        Source = ClassificationSource.Unclassified, Category = null, Evidence = null,
        Failure = reason, Support = ClassificationSupport.None
    };

    private static ClassificationResult WithCurrentConfiguration(ClassificationResult manual, ClassificationSettings settings)
    {
        bool missing = manual.Category is { } name && !settings.Categories.Any(c => c.Name == name);
        return missing
            ? manual with { NeedsSelection = true, Failure = $"原人工分类「{manual.Category}」已不在任务配置中，请重新选择。" }
            : manual with { Configuration = settings.Fingerprint, NeedsSelection = false, Failure = null };
    }

    private void Save(InvoiceRow current, ClassificationResult? classification)
    {
        store.InvalidateExport(current.JobId);
        store.SaveRow(current with
        {
            Classification = classification,
            Export = current.Export == ExportState.Exported ? ExportState.Outdated : current.Export
        });
    }

    private ClassificationResult PredictWithCloud(Job job, InvoiceRow row, byte[] snapshot, bool pdf, ClassificationSettings settings,
        Action onModel, CancellationToken token, bool refreshModel = false, Recognition? previous = null)
    {
        var result = Predict(row, snapshot, pdf, settings, onModel, token, refreshModel, previous, allowLocal: false);
        if (result.Category is not null && !result.NeedsSelection || row.HasUnresolvedMultipleRisk ||
            row.Automatic?.State == RecognitionState.NoInvoice || row.CloudPageProblem)
            return result;
        var evidence = result.Observation ?? new([]);
        string scope = CloudScope(row, evidence);
        bool canCloud = job.Settings.RecognitionMode != RecognitionMode.LocalOnly && (settings.Enabled || refreshModel) &&
            InvoiceRules.FieldProblem(row.Fields) is null;
        bool cloudFirst = canCloud && cloud?.Available == true && job.Settings.RecognitionMode == RecognitionMode.CloudFirst;
        if (canCloud && !refreshModel && row.SuggestedClassification is { } suggestion && Accept(suggestion) is { } inline)
            return inline;
        if (canCloud && !refreshModel && row.CurrentClassification is { Source: ClassificationSource.Cloud, NeedsSelection: false, Category: not null } cached &&
            cached.Configuration == settings.Fingerprint && cached.SourceScope == scope && !HasExcludedCloudItem(settings, cached))
            return cached;
        string? key = canCloud && cloud?.Available == true
            ? InvoiceClassification.Digest(new { cloud.Version, settings.Fingerprint, scope }) : null;
        if (!refreshModel && key is not null && store.CachedClassification(row.Hash!, key) is { } stored &&
            !HasExcludedCloudItem(settings, stored)) return stored;
        if (!cloudFirst)
        {
            result = Predict(row, snapshot, pdf, settings, onModel, token, refreshModel, previous);
            if (result.Category is not null && !result.NeedsSelection) return result;
        }
        if (key is null) return result;
        onModel();
        var (reply, failure) = cloud!.ClassifyAsync(snapshot, pdf, row, evidence, settings with { Enabled = true }, token).GetAwaiter().GetResult();
        var classified = reply is null ? null : Accept(reply);
        if (classified is not null)
        {
            store.CacheClassification(key, classified);
            return classified;
        }
        if (cloudFirst)
        {
            result = Predict(row, snapshot, pdf, settings, onModel, token, refreshModel, previous);
            if (result.Category is not null && !result.NeedsSelection) return result;
        }
        return result with { Failure = string.Join(" ", new[] { result.Failure, failure ?? "云端未找到符合当前排除规则的分类。" }.OfType<string>()) };

        ClassificationResult? Accept(CloudClassification prediction)
        {
            if (prediction.Configuration != settings.Fingerprint || prediction.Category is null) return null;
            var category = settings.Categories.FirstOrDefault(c => c.Name == prediction.Category);
            if (category is null) return null;
            if (InvoiceClassification.HasExcludedItem(category, prediction.Items.Concat(result.Observation?.Items ?? []))) return null;
            return result with { Category = category.Name, Source = ClassificationSource.Cloud, ModelVersion = prediction.ModelVersion,
                Evidence = string.Join("；", prediction.Items), ItemEvidence = prediction.Items,
                NeedsSelection = false, Failure = null, Support = ClassificationSupport.ImageOnly, SourceScope = scope };
        }
    }

    private static string CloudScope(InvoiceRow row, CategoryEvidence evidence) => InvoiceClassification.Digest(new
    {
        CloudInvoiceRecognition.RulesVersion, Identity = InvoiceRules.Identity(row.Fields), Locations = row.Locations is { Length: > 0 } locations ? CloudInvoiceRecognition.CombineLocations([], locations) : [new(1)],
        row.Automatic?.OcrRotation, ContentRotation = row.Automatic?.Local?.ContentRotation, evidence,
        Suggestion = row.SuggestedClassification is { } suggestion && (suggestion.Category is not null || suggestion.Items.Length > 0)
            ? suggestion : null
    });

    private ClassificationResult Predict(InvoiceRow row, byte[] snapshot, bool pdf, ClassificationSettings settings,
        Action onModel, CancellationToken token, bool refreshModel = false, Recognition? previous = null, bool allowLocal = true)
    {
        var automatic = row.Automatic;
        string hash = row.Hash!;
        string config = settings.Fingerprint;
        if (row.HasUnresolvedMultipleRisk || automatic?.State == RecognitionState.Error)
            return new(null, null, ClassificationSource.Unclassified, hash, config, InvoiceClassification.Version,
                Failure: "需先核对原件是否为单张发票。");
        var native = NativeEvidence(automatic);
        try
        {
            // Replay only PDF text extraction for legacy OCR snapshots lacking the classification evidence.
            var original = automatic?.State == RecognitionState.Native ? automatic : automatic?.Local?.Native;
            if (native?.LayoutVersion != CategoryLayout.Version && pdf && original?.State == RecognitionState.Native &&
                (automatic?.State != RecognitionState.Cloud || InvoiceRules.Identity(original.Fields) == InvoiceRules.Identity(row.Fields)))
                native = recognizer.Recognize(snapshot, token).ClassificationEvidence ?? native;
        }
        catch (Exception ex) when (IsClassificationFailure(ex)) { }
        var evidence = (automatic?.State == RecognitionState.Cloud && (row.SourceInvoiceCount > 1 || row.SourcePageCount > 1) ||
            row.Locations is { Length: > 1 }) ? new CategoryEvidence([]) : ReadEvidence(automatic, previous, native);
        string evidenceVersion = InvoiceClassification.Digest(evidence);
        var baseResult = new ClassificationResult(null, null, ClassificationSource.Unclassified, hash, config,
            InvoiceClassification.Version, evidenceVersion, Observation: evidence);
        if (evidence.ConfirmedEmpty)
            return baseResult with { Failure = "已确认项目栏为空，缺少消费分类依据。" };

        if (settings.Mode == ClassificationMode.RulesFirst)
        {
            string ruleKey = InvoiceClassification.Digest(new { config, evidenceVersion, InvoiceClassification.Version, TermRules = 3 });
            if (store.CachedClassification(hash, ruleKey) is { } cached) return cached;
            if (InvoiceClassification.Match(settings, evidence) is { } match)
            {
                var result = baseResult with { Category = match.Name, Evidence = string.Join("；", evidence.Items),
                    Source = ClassificationSource.Rule, Support = ClassificationSupport.IndependentText };
                store.CacheClassification(ruleKey, result);
                return result;
            }
        }

        if (!allowLocal) return baseResult;
        try
        {
            // The local classifier reads an entire file. Individual invoices from a sequence use their own cloud evidence.
            string? version = row.SourceInvoiceCount > 1 || row.SourcePageCount > 1
                ? null : model?.ClassificationVersion(token);
            if (version is null)
                return baseResult with { Failure = "Xiaomi-OCR 分类不可用，请检查本地 OCR 设置。" };
            int? rotation = row.Automatic?.OcrRotation ?? row.Automatic?.Local?.ContentRotation;
            string modelKey = InvoiceClassification.Digest(new { config, Prompt = InvoiceClassification.Prompt(settings, evidence),
                InvoiceClassification.Version, Model = version, OcrRotation = rotation });
            if (!refreshModel && store.CachedClassification(hash, modelKey) is { } cached)
                return InvoiceClassification.VerifyPrediction(row, settings, evidence,
                    cached with { EvidenceVersion = evidenceVersion, Observation = evidence });
            onModel();
            token.ThrowIfCancellationRequested();
            var reply = model!.Classify(snapshot, pdf, settings, evidence, rotation, token);
            token.ThrowIfCancellationRequested();
            var prediction = baseResult with
            {
                ModelVersion = version,
                ElapsedMs = reply.ElapsedMs,
                Execution = reply.Execution
            };
            if (reply.Failure is not null) return prediction with { Failure = reply.Failure };
            if (!InvoiceClassification.IsWellFormed(settings, reply.Category, reply.Evidence))
                return prediction with { Failure = "模型分类响应无效。" };
            prediction = prediction with { Category = reply.Category, Evidence = reply.Evidence, Source = ClassificationSource.Xiaomi,
                ItemEvidence = reply.ItemEvidence };
            // Cache the raw, well-formed prediction. Its acceptance always depends on the current row.
            if (reply.Execution?.Reduced != true) store.CacheClassification(modelKey, prediction with { Observation = null });
            return InvoiceClassification.VerifyPrediction(row, settings, evidence, prediction);
        }
        catch (Exception ex) when (IsClassificationFailure(ex) || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return baseResult with { Failure = "分类失败：" + ex.Message };
        }
    }

    private static CategoryEvidence? NativeEvidence(Recognition? automatic)
    {
        if (automatic?.State == RecognitionState.Native) return automatic.ClassificationEvidence;
        var native = automatic?.Local?.Native;
        return automatic?.State != RecognitionState.Cloud || native is not null && InvoiceRules.Identity(native.Fields) == InvoiceRules.Identity(automatic.Fields)
            ? native?.ClassificationEvidence : null;
    }

    internal static CategoryEvidence ReadEvidence(Recognition? automatic, Recognition? previous = null, CategoryEvidence? native = null)
    {
        native ??= NativeEvidence(automatic) ?? NativeEvidence(previous);
        if (native is not null && native.LayoutVersion != CategoryLayout.Version)
            native = native with { CompleteItems = false, ConfirmedEmpty = false };
        var paddle = CategoryLayout.FromOcr(automatic?.Local?.Paddle is { Failed: false } ? automatic.Local : previous?.Local);
        if (native is null) return paddle;
        var items = native.ConfirmedEmpty || native.CompleteItems && native.Items.Length > 0 || paddle.Items.Length == 0
            ? native : paddle;
        var metadata = CategoryLayout.MergeMetadata(native, paddle);
        return items with { CompleteItems = items.CompleteItems && items.Items.Length > 0,
            Seller = metadata.Seller, Buyer = metadata.Buyer, ExcludedText = metadata.ExcludedText };
    }

    private static bool IsClassificationFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidDataException or InvalidOperationException or ArgumentException or TimeoutException or NotSupportedException;
}
