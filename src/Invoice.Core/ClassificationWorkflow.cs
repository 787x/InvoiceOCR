namespace Invoice.Core;

public record ReclassificationResult(int Updated, int UnverifiedFiles);

public sealed class ClassificationWorkflow(Store store, IInvoiceRecognizer recognizer, IInvoiceCategoryModel? model = null)
{
    internal InvoiceRow DuringScan(Job job, InvoiceRow row, Recognition? previous, byte[] snapshot, bool pdf, Action onModel, CancellationToken token)
    {
        if (!row.HasCurrentSource) return row;
        var settings = job.Categories;
        var existing = row.CurrentClassification;
        if (existing?.Source == ClassificationSource.Manual)
            return row with { Classification = WithCurrentConfiguration(existing, settings) };
        if (!settings.Enabled) return row;
        bool ranModel = false;
        var classification = Predict(row, snapshot, pdf, settings, () => { ranModel = true; onModel(); }, token, previous: previous);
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
        if (newSettings is not null) ApplySettings(job.Id, newSettings.Validate());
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
                result = Predict(row, snapshot, string.Equals(Path.GetExtension(row.CurrentPath), ".pdf", StringComparison.OrdinalIgnoreCase), settings,
                    () => progress?.Report(new(processed - 1, rows.Length, $"Xiaomi-OCR 分类中 · {row.Name}")), token,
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
        if (job.Settings.Classification?.Fingerprint == settings.Fingerprint) return;
        store.SaveJob(job with { Settings = job.Settings with { Classification = settings } });
        store.InvalidateExport(jobId);
        foreach (var row in store.Rows(jobId))
        {
            var classification = row.Classification is { Source: ClassificationSource.Manual } manual
                ? WithCurrentConfiguration(manual, settings) : null;
            if (classification != row.Classification) store.SaveRow(row with { Classification = classification });
        }
        store.SaveExport(new(jobId, "", DateTimeOffset.Now, "应用分类设置", string.Join("、", settings.Choices)));
    });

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

    private ClassificationResult Predict(InvoiceRow row, byte[] snapshot, bool pdf, ClassificationSettings settings,
        Action onModel, CancellationToken token, bool refreshModel = false, Recognition? previous = null)
    {
        var automatic = row.Automatic;
        string hash = row.Hash!;
        string config = settings.Fingerprint;
        if (row.HasUnresolvedMultipleRisk || automatic?.State == RecognitionState.Error)
            return new(null, null, ClassificationSource.Unclassified, hash, config, InvoiceClassification.Version,
                Failure: "需先核对原件是否为单张发票。");
        var native = automatic?.State == RecognitionState.Native ? automatic : automatic?.Local?.Native;
        var evidence = native?.ClassificationEvidence;
        try
        {
            // Replay only PDF text extraction for legacy OCR snapshots lacking the classification evidence.
            if (evidence is null && pdf && native?.State == RecognitionState.Native)
                evidence = recognizer.Recognize(snapshot, token).ClassificationEvidence;
        }
        catch (Exception ex) when (IsClassificationFailure(ex)) { }
        var ocrEvidence = CategoryLayout.FromOcr(automatic?.Local?.Paddle is { Failed: false } ? automatic.Local : previous?.Local);
        evidence = evidence is { CompleteItems: true } ? evidence :
            ocrEvidence.Items.Length > 0 ? ocrEvidence with { Seller = evidence?.Seller } : evidence ?? ocrEvidence;
        string evidenceVersion = InvoiceClassification.Digest(evidence);
        var baseResult = new ClassificationResult(null, null, ClassificationSource.Unclassified, hash, config,
            InvoiceClassification.Version, evidenceVersion);

        if (settings.Mode == ClassificationMode.RulesFirst)
        {
            string ruleKey = InvoiceClassification.Digest(new { config, evidenceVersion, InvoiceClassification.Version });
            if (store.CachedClassification(hash, ruleKey) is { } cached) return cached;
            if (InvoiceClassification.Match(settings, evidence) is { } match)
            {
                var result = baseResult with { Category = match.Name, Evidence = string.Join("；", evidence.Items), Source = ClassificationSource.Rule };
                store.CacheClassification(ruleKey, result);
                return result;
            }
        }

        try
        {
            string? version = model?.ClassificationVersion(token);
            if (version is null)
                return baseResult with { Failure = "Xiaomi-OCR 分类不可用，请检查本地 OCR 设置。" };
            string modelKey = InvoiceClassification.Digest(new { config, evidenceVersion, InvoiceClassification.Version, Model = version });
            if (!refreshModel && store.CachedClassification(hash, modelKey) is { } cached) return cached;
            onModel();
            token.ThrowIfCancellationRequested();
            var reply = model!.Classify(snapshot, pdf, settings, evidence, token);
            token.ThrowIfCancellationRequested();
            string? name = reply.Category;
            string? quote = reply.Evidence;
            string? failure = reply.Failure;
            if (failure is null && name is not null)
            {
                string normalizedQuote = Normalize.Compact(quote);
                bool itemQuote = normalizedQuote.Length > 0 && evidence.Items
                    .Any(text => Normalize.Compact(text).Contains(normalizedQuote, StringComparison.OrdinalIgnoreCase));
                bool sellerQuote = normalizedQuote.Length > 0 &&
                    Normalize.Compact(evidence.Seller).Contains(normalizedQuote, StringComparison.OrdinalIgnoreCase);
                bool onlyBuyer = normalizedQuote.Length > 0 &&
                    new[] { row.Fields.BuyerName, automatic?.Local?.Xiaomi?.Fields.BuyerName, automatic?.Local?.Paddle?.Fields.BuyerName }
                        .Any(text => Normalize.Compact(text).Contains(normalizedQuote, StringComparison.OrdinalIgnoreCase)) &&
                    !itemQuote && !sellerQuote;
                if (!settings.Categories.Any(c => c.Name == name) || quote is not { Length: > 0 and <= 64 } ||
                    normalizedQuote.Length == 0 || onlyBuyer ||
                    evidence.CompleteItems && !itemQuote && !sellerQuote ||
                    name == "其他" && !itemQuote && (sellerQuote || evidence.CompleteItems))
                    failure = "模型分类引用无法在定位到的商品、服务或销售方文字中确认。";
                else if (name == "其他" && InvoiceClassification.Match(settings, evidence) is { Name: not "其他" })
                    failure = "模型返回「其他」，但定位到的项目与具体类别的关键词吻合，请核对分类。";
            }
            else if (failure is null && quote is not null)
                failure = "模型分类响应无效。";

            var result = baseResult with
            {
                Category = failure is null ? name : null,
                Evidence = failure is null ? quote : null,
                Source = failure is null && name is not null ? ClassificationSource.Xiaomi : ClassificationSource.Unclassified,
                ModelVersion = version,
                Failure = failure ?? (name is null ? "模型未能确定唯一分类。" : null),
                ElapsedMs = reply.ElapsedMs,
                Execution = reply.Execution
            };
            // Transient failures or a reduced GPU retry may give a different result on the next run.
            if (failure is null && reply.Execution?.Reduced != true) store.CacheClassification(modelKey, result);
            return result;
        }
        catch (Exception ex) when (IsClassificationFailure(ex) || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return baseResult with { Failure = "分类失败：" + ex.Message };
        }
    }

    private static bool IsClassificationFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidDataException or InvalidOperationException or ArgumentException or TimeoutException or NotSupportedException;
}
