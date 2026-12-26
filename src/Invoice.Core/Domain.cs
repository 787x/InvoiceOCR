using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Invoice.Core;

public enum RecognitionState { Native, NeedsOcr, Review, Error, LocalConsensus, LocalDisputed, OcrUnavailable, OcrFailed, Cloud, CloudFailed, NoInvoice }
public enum ValidationState { Pending, Qualified, TaxMismatch, DuplicateFile, DuplicateInvoice, Conflict, Stale, AwaitingScan }
public enum MoveState { None, Pending, Renamed, Failed, Undone }
public enum ExportState { None, Exported, Outdated }
public enum Cardinality { Unknown, Single, Multiple }
[Flags]
public enum ConfirmedFields { None = 0, Identity = 1, Date = 2, Amount = 4, BuyerTaxId = 8 }

public record Fields(
    string? InvoiceNumber = null, DateOnly? InvoiceDate = null, decimal? TotalAmount = null,
    string? BuyerTaxId = null, string? Type = null, string? Code = null, string? BuyerName = null,
    string? SellerTaxId = null, decimal? NetAmount = null, decimal? TaxAmount = null, string? UpperTotal = null, bool BuyerTaxIdAbsent = false);

public record Evidence(string Field, int Page, double Left, double Bottom, double Right, double Top, string Raw);

public record DuplicateEvidence(Fields Fields, ConfirmedFields Confirmed, bool BuyerNameTrusted = false)
{
    internal const ConfirmedFields AllFields =
        ConfirmedFields.Identity | ConfirmedFields.Date | ConfirmedFields.Amount | ConfirmedFields.BuyerTaxId;
    private bool HasBuyerName => BuyerNameTrusted && !string.IsNullOrWhiteSpace(Fields.BuyerName);

    // Keep newer confirmed values. Older values can fill only the same identity's unresolved fields.
    internal static DuplicateEvidence? Combine(DuplicateEvidence? newer, DuplicateEvidence? older)
    {
        if (newer is null) return older;
        older = older?.UnresolvedBy(newer);
        if (older is null) return newer;
        return newer with
        {
            Fields = newer.Fields with
            {
                InvoiceDate = older.Confirmed.HasFlag(ConfirmedFields.Date) ? older.Fields.InvoiceDate : newer.Fields.InvoiceDate,
                TotalAmount = older.Confirmed.HasFlag(ConfirmedFields.Amount) ? older.Fields.TotalAmount : newer.Fields.TotalAmount,
                BuyerTaxId = older.Confirmed.HasFlag(ConfirmedFields.BuyerTaxId) ? older.Fields.BuyerTaxId : newer.Fields.BuyerTaxId,
                BuyerName = older.HasBuyerName ? older.Fields.BuyerName : newer.Fields.BuyerName
            },
            Confirmed = newer.Confirmed | older.Confirmed,
            BuyerNameTrusted = newer.BuyerNameTrusted || older.BuyerNameTrusted
        };
    }

    internal DuplicateEvidence? UnresolvedBy(DuplicateEvidence? current)
    {
        if (current is null) return this;
        if (InvoiceRules.Identity(Fields) != InvoiceRules.Identity(current.Fields)) return null;
        var verified = current.Confirmed;
        if (current.Fields.InvoiceDate is null) verified &= ~ConfirmedFields.Date;
        if (current.Fields.TotalAmount is null) verified &= ~ConfirmedFields.Amount;
        if (current.Fields.BuyerTaxId is null) verified &= ~ConfirmedFields.BuyerTaxId;
        var remaining = Confirmed & ~verified & ~ConfirmedFields.Identity;
        bool keepName = HasBuyerName && !current.HasBuyerName;
        return remaining != ConfirmedFields.None || keepName
            ? this with { Confirmed = remaining | ConfirmedFields.Identity, BuyerNameTrusted = keepName }
            : null;
    }
}
public record Recognition(RecognitionState State, string Source, string Version, Cardinality Cardinality,
    Fields Fields, Evidence[] Evidence, string[] Reasons, ConfirmedFields? Confirmed = null, LocalOcrDetails? Local = null, bool ForcedOcr = false, bool ModelMultipleRisk = false, string? OcrRulesVersion = null, bool StoredConflictOnly = false, DuplicateEvidence? RetainedDuplicateEvidence = null,
    ConfirmedFields RetainedNativeConflicts = ConfirmedFields.None, bool RetainedDefiniteMultipleRisk = false,
    CategoryEvidence? ClassificationEvidence = null, int? OcrRotation = null, string? CloudDiagnostic = null, bool BuyerTaxIdUncertain = false, string? CloudRulesVersion = null)
{
    [JsonIgnore] internal bool IsLegacyCloud =>
        (State is RecognitionState.Cloud or RecognitionState.CloudFailed or RecognitionState.NoInvoice) &&
        CloudRulesVersion != CloudInvoiceRecognition.RulesVersion;
    [JsonIgnore] public bool IsTrusted => State is RecognitionState.Native or RecognitionState.Cloud ||
        (State == RecognitionState.LocalConsensus || State == RecognitionState.Review && BuyerTaxIdUncertain) &&
        Cardinality == Cardinality.Single && HasConfirmed(InvoiceRules.CoreFields);
    [JsonIgnore] public bool HasUsableCore => IsTrusted || State == RecognitionState.LocalDisputed && BuyerTaxIdUncertain &&
        Cardinality == Cardinality.Single && HasConfirmed(InvoiceRules.CoreFields);
    [JsonIgnore] public bool HasModelMultipleRisk => State is not (RecognitionState.Cloud or RecognitionState.CloudFailed or RecognitionState.NoInvoice) && (ModelMultipleRisk ||
        Local?.Xiaomi?.Cardinality == Cardinality.Multiple || Local?.Paddle?.Cardinality == Cardinality.Multiple);
    [JsonIgnore] public bool IsDefiniteMultiple => State is not (RecognitionState.Cloud or RecognitionState.CloudFailed or RecognitionState.NoInvoice) &&
        (RetainedDefiniteMultipleRisk || Local?.Native?.Cardinality == Cardinality.Multiple || Cardinality == Cardinality.Multiple && !HasModelMultipleRisk);
    [JsonIgnore] internal bool CanReuseLocalCache =>
        OcrRulesVersion == LocalInvoiceOcr.RulesVersion && !StoredConflictOnly &&
        RetainedDuplicateEvidence is null && RetainedNativeConflicts == ConfirmedFields.None && !RetainedDefiniteMultipleRisk &&
        !(ModelMultipleRisk && Local?.Xiaomi?.Cardinality != Cardinality.Multiple && Local?.Paddle?.Cardinality != Cardinality.Multiple) &&
        State is RecognitionState.LocalConsensus or RecognitionState.LocalDisputed &&
        Local?.Xiaomi?.Failed != true && Local?.Paddle?.Failed != true && Local?.Xiaomi?.Execution?.Reduced != true &&
        (Local?.Pages?.All(page => page.Result.CanReuseLocalCache) ?? true);
    public bool HasConfirmed(ConfirmedFields field) => Confirmed?.HasFlag(field) ?? State == RecognitionState.Native;
    internal DuplicateEvidence? ConfirmedDuplicateEvidence() =>
        HasConfirmed(ConfirmedFields.Identity) && InvoiceRules.Identity(Fields) is not null
            ? new(Fields, Confirmed ?? DuplicateEvidence.AllFields, IsTrusted) : null;
}
public record ManualReview(Fields Fields, DateTimeOffset Time, string Note, string? ContentHash = null, string? ResolvedMultipleRiskVersion = null);
public interface IInvoiceRecognizer
{
    string Version { get; }
    Recognition Recognize(ReadOnlyMemory<byte> document, CancellationToken cancellationToken);
}

public record JobSettings(string BuyerTaxId, bool Recursive, bool AutoRename, string OutputDirectory, ClassificationSettings? Classification = null,
    RecognitionMode RecognitionMode = RecognitionMode.Smart, MultiInvoiceHandling MultiInvoice = MultiInvoiceHandling.Split);
public record Preferences(string BuyerTaxId = "", bool Recursive = false, bool AutoRename = false,
    bool SoftwareRendering = false, string OutputDirectory = "", bool ClassicLayout = false, LocalOcrSettings? LocalOcr = null,
    string SavedBuyerTaxIds = "", ClassificationSettings? Classification = null, CloudSettings? Cloud = null,
    RecognitionMode RecognitionMode = RecognitionMode.Smart, MultiInvoiceHandling MultiInvoice = MultiInvoiceHandling.Split);
public record Job(long Id, string Folder, JobSettings Settings, DateTimeOffset Created, bool Finished,
    string[]? RecoveryDeferredPaths = null)
{
    [JsonIgnore] public ClassificationSettings Categories => Settings.Classification ?? ClassificationSettings.Legacy;
}
public record InvoiceRow(long Id, long JobId, string OriginalPath, string CurrentPath, string? Hash,
    Recognition? Automatic, ManualReview? Review, ValidationState Validation, string Message,
    MoveState Move, ExportState Export, string FileMessage, long? DuplicateContentOf = null, DateTimeOffset? ReadAt = null,
    ClassificationResult? Classification = null, long? ParentSourceId = null, InvoiceLocation[]? Locations = null,
    int SourceInvoiceCount = 1, int SourcePageCount = 1, bool Superseded = false, CloudClassification? SuggestedClassification = null,
    bool SourceIncomplete = false, bool CloudNeedsContext = false, bool CloudPageProblem = false, ConfirmedFields CloudUncertainFields = ConfirmedFields.None, bool ManualAssociationPending = false, bool CloudMatchPending = false, string[]? ManualDistinctReferences = null)
{
    // Bound to the last successfully read snapshot. A read failure must not make
    // the old hash eligible for validation, but a journaled move can still use it.
    public string? FileIdentity { get; init; }
    public string? LastReadableHash { get; init; }
    [JsonIgnore] public long SourceId => ParentSourceId ?? Id;
    [JsonIgnore] public string SourcePages => Locations is { Length: > 0 }
        ? string.Join(", ", Locations.Select(x => x.Page).Distinct().Order()) : "";
    [JsonIgnore] public ClassificationResult? CurrentClassification
    {
        get
        {
            if (!HasCurrentSource || Classification is not { } result || result.Hash != Hash) return null;
            return result.Source is ClassificationSource.Rule or ClassificationSource.Xiaomi && result.Algorithm != InvoiceClassification.Version
                ? result with { Category = null, Evidence = null, Source = ClassificationSource.Unclassified,
                    Support = ClassificationSupport.None, Failure = InvoiceClassification.OldResult }
                : result;
        }
    }
    [JsonIgnore] public string Category => CurrentClassification is { NeedsSelection: false, Category: { } name }
        ? name : ClassificationSettings.Pending;
    [JsonIgnore] public string CategoryDetail
    {
        get
        {
            var value = CurrentClassification;
            string source = value?.Source switch
            {
                ClassificationSource.Rule => "规则",
                ClassificationSource.Xiaomi when value.Support == ClassificationSupport.IndependentText => "Xiaomi-OCR · 引用已有独立原文支持",
                ClassificationSource.Xiaomi => "Xiaomi 图像判断 · 引用尚未独立核实",
                ClassificationSource.Manual => "人工",
                ClassificationSource.Cloud => "云端",
                _ => "未分类"
            };
            string? quote = value?.ItemEvidence is { Length: > 0 } items ? string.Join("；", items) : value?.Evidence;
            return string.Join(" · ", new[] { Category, source, quote, value?.Failure }
                .Where(text => !string.IsNullOrWhiteSpace(text)));
        }
    }
    [JsonIgnore] public bool HasUnresolvedMultipleRisk => Automatic is { } automatic &&
        (automatic.IsDefiniteMultiple || automatic.HasModelMultipleRisk &&
            (Review is null || Review.ContentHash != Hash || Review.ResolvedMultipleRiskVersion != automatic.Version));
    [JsonIgnore] public Fields Fields => Review?.Fields ?? Automatic?.Fields ?? new();
    [JsonIgnore] internal bool RecoveryProtected { get; init; }
    [JsonIgnore] public bool FileOperationPending => RecoveryProtected || Move == MoveState.Pending;
    [JsonIgnore] internal bool UsesOldCloudRules => Automatic?.IsLegacyCloud == true &&
        (Review is null || Review.ContentHash is { } reviewedHash && reviewedHash != Hash);
    [JsonIgnore] internal bool AssociationPending => ManualAssociationPending || CloudMatchPending;
    [JsonIgnore] public bool IsQualified => !FileOperationPending && !UsesOldCloudRules && !AssociationPending &&
        Validation == ValidationState.Qualified && Hash is not null && !HasUnresolvedMultipleRisk;
    [JsonIgnore] public bool IsAtRenamedPath => !StringComparer.OrdinalIgnoreCase.Equals(OriginalPath, CurrentPath);
    [JsonIgnore] public string NameAdvice => !IsAtRenamedPath ? "" : Validation switch
    {
        _ when RecoveryProtected => "待恢复后核对文件名",
        ValidationState.AwaitingScan or ValidationState.Stale => "文件名待重新核对",
        _ when Move == MoveState.Pending => "待恢复后核对文件名",
        _ when !IsQualified => "请撤销改名或人工核对",
        _ when Fields.TotalAmount is decimal amount && !Normalize.HasAmountName(CurrentPath, amount) => "需重新改名",
        _ => ""
    };
    [JsonIgnore] internal bool HasCurrentSource => !FileOperationPending && Hash is not null &&
        Validation is not (ValidationState.AwaitingScan or ValidationState.Stale);
    [JsonIgnore] internal bool HasOcrConflictEvidence
    {
        get
        {
            if (Automatic is not { } automatic) return false;
            if (HasUnresolvedMultipleRisk) return true;
            if (automatic.Local is not { } local) return false;
            if (Review is not null || automatic.State is RecognitionState.Cloud or RecognitionState.CloudFailed or RecognitionState.NoInvoice ||
                automatic.State is not (RecognitionState.LocalDisputed or RecognitionState.LocalConsensus) && !automatic.StoredConflictOnly)
                return false;
            if (automatic.RetainedNativeConflicts != ConfirmedFields.None || automatic.RetainedDuplicateEvidence is not null ||
                automatic.ConfirmedDuplicateEvidence() is not null)
                return true;
            var identity = OcrFields.ConfirmedNativeIdentity(local.Native);
            return OcrFields.DuplicateEvidenceFromAgreedAmount(local, identity) is not null ||
                identity is not null && (OcrFields.HasCompetingIdentity(local, identity) ||
                    OcrFields.HasCompetingAmount(local, local.Native!, identity));
        }
    }
    [JsonIgnore] internal bool CanReplayImageConflict =>
        Automatic is { State: RecognitionState.LocalDisputed, Local.Native: null } automatic &&
        (automatic.StoredConflictOnly || automatic.OcrRulesVersion != LocalInvoiceOcr.RulesVersion) &&
        HasOcrConflictEvidence;
    [JsonIgnore] internal bool UsesLocalEvidenceForOutput => HasCurrentSource && Review is null && !HasUnresolvedMultipleRisk &&
        Automatic is { State: not (RecognitionState.Cloud or RecognitionState.CloudFailed or RecognitionState.NoInvoice) } automatic &&
        (automatic.State == RecognitionState.LocalConsensus || HasOcrConflictEvidence ||
            (automatic.Local is not null ||
                automatic.State is RecognitionState.LocalDisputed or RecognitionState.OcrFailed or RecognitionState.OcrUnavailable) &&
            (automatic.Confirmed.GetValueOrDefault() != ConfirmedFields.None ||
                automatic.Local?.Native is { Cardinality: Cardinality.Single } native && native.HasConfirmed(ConfirmedFields.Identity)));
    [JsonIgnore] internal bool UsesOldOcrRules =>
        UsesLocalEvidenceForOutput && Automatic!.OcrRulesVersion != LocalInvoiceOcr.RulesVersion;
    public bool HasConfirmed(ConfirmedFields field) =>
        HasCurrentSource && !HasUnresolvedMultipleRisk && (Review is not null || Automatic?.HasConfirmed(field) == true);
    [JsonIgnore] public string Name => Path.GetFileName(OriginalPath);
    [JsonIgnore] public string Status => RecoveryProtected ? "文件操作待恢复" :
        Automatic?.IsDefiniteMultiple == true ? "多页或多票，待识别" :
        HasUnresolvedMultipleRisk ? "疑似多票，待核实" :
        AssociationPending ? "发票关联待核对" : UsesOldCloudRules ? "旧版云端结果待更新" : Validation switch
    {
        ValidationState.Qualified => Review is not null ? "人工复核通过" :
            Automatic?.State switch { RecognitionState.Cloud => "云端识别通过", RecognitionState.LocalConsensus => "本地双模型一致",
                RecognitionState.LocalDisputed => "本地主要字段通过", _ => "原生解析通过" },
        ValidationState.TaxMismatch => "购买方税号不匹配",
        ValidationState.DuplicateFile => "文件内容重复",
        ValidationState.DuplicateInvoice => "重复发票",
        ValidationState.Conflict => "重复发票字段冲突",
        ValidationState.Stale => "文件状态已变化",
        ValidationState.AwaitingScan => "本轮待核对",
        _ => Automatic?.State switch
        {
            RecognitionState.NeedsOcr when Review is null => "待 OCR",
            RecognitionState.OcrUnavailable when Review is null => "OCR 模型未配置或不可用",
            RecognitionState.OcrFailed when Review is null => "OCR 推理失败，待复核",
            RecognitionState.LocalDisputed when Review is null => "本地 OCR 有争议，待复核",
            RecognitionState.Error when Review is null => "读取或解析失败",
            RecognitionState.CloudFailed when Review is null => "云端未确认，待复核",
            RecognitionState.NoInvoice when Review is null => "云端未发现发票",
            null => "待处理",
            _ => "待人工复核"
        }
    };
    [JsonIgnore] public string Source => Review is not null ? "人工复核" : Automatic?.Source ?? "";
    [JsonIgnore] public string MoveLabel => RecoveryProtected ? "待恢复" : NameAdvice.Length > 0 && Move != MoveState.Pending ? NameAdvice : Move switch
    {
        MoveState.Pending => "待恢复", MoveState.Renamed when SourceInvoiceCount > 1 || SourceIncomplete => "已生成独立发票",
        MoveState.Renamed => "已重命名",
        MoveState.Failed => "操作失败", MoveState.Undone => "已撤销", _ => ""
    };
    [JsonIgnore] public string ExportLabel => Export switch
    {
        ExportState.Exported => "已导出", ExportState.Outdated => "需重新导出", _ => ""
    };
}

public static class Normalize
{
    public static string Width(string value) => string.Concat(value.Select(c =>
        c is >= '\uFF01' and <= '\uFF5E' ? (char)(c - 0xFEE0) : c == '\u3000' ? ' ' : c));
    public static string Compact(string? value) =>
        string.Concat(Width(value ?? "").Where(c => !char.IsWhiteSpace(c)));
    public static string? TaxId(string? value)
    {
        var normalized = Compact(value).ToUpperInvariant();
        return Regex.IsMatch(normalized, @"\A[A-Z0-9]{1,40}\z") ? normalized : null;
    }
    public const string TargetTaxIdHint = "目标购买方税号可留空。请输入 15 位数字税号或包含数字的 18 位字母数字税号，多个税号用逗号或换行分隔。";

    public static string[] SplitTargetTaxIds(string? value) =>
        (value ?? "").Split([',', '，', '、', ';', '；', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public static string[]? TargetTaxIds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        string[] entries = SplitTargetTaxIds(value);
        var normalized = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string entry in entries)
        {
            if (TargetTaxId(entry) is not { } tax) return null;
            normalized.Add(tax);
        }
        return normalized.Count > 0 ? normalized.ToArray() : null;
    }

    public static string? OptionalTargetTaxIds(string? value) =>
        TargetTaxIds(value) is { } targets ? string.Join(", ", targets) : null;
    public static string? TargetTaxId(string? value)
    {
        var tax = TaxId(value);
        if (tax is null || tax.All(c => c == tax[0])) return null;
        return tax.Length switch
        {
            15 when tax.All(char.IsAsciiDigit) => tax,
            18 when tax.Any(char.IsAsciiDigit) => tax,
            _ => null
        };
    }
    public static string? Number(string? value)
    {
        var normalized = Compact(value);
        return Regex.IsMatch(normalized, @"\A(?:[0-9]{8}|[0-9]{20})\z") ? normalized : null;
    }
    public static DateOnly? Date(string? value) => DateOnly.TryParseExact(Compact(value),
        ["yyyy-M-d", "yyyy/M/d", "yyyy.M.d", "yyyy年M月d日"], CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var date) && date.Year >= 1900 ? date : null;

    // Require exact cents and a grouping convention Excel can round-trip at this magnitude.
    public static decimal? Amount(string? value)
    {
        string normalized = Compact(value).Replace('−', '-');
        if (!Regex.IsMatch(normalized, @"\A(?:-?[¥￥]?|[¥￥]-)(?:[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+)(?:\.[0-9]{1,2})?\z"))
            return null;
        normalized = normalized.Replace("¥", "").Replace("￥", "").Replace(",", "");
        return decimal.TryParse(normalized, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var amount) && Math.Abs(amount) <= 9_999_999_999_999.99m ? amount : null;
    }
    public static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
    public static bool HasAmountName(string path, decimal amount)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var prefix = Money(amount);
        if (stem == prefix) return true;
        return stem.StartsWith(prefix + "_", StringComparison.Ordinal) &&
            Regex.IsMatch(stem[(prefix.Length + 1)..], @"\A(?:[2-9]|[1-9][0-9]+)\z");
    }
}

public static class InvoiceRules
{
    public static string? AmountProblem(Fields fields)
    {
        if (fields.TotalAmount is not decimal total) return null;
        if (fields.NetAmount is decimal net && fields.TaxAmount is decimal tax && net + tax != total)
            return "不含税金额与税额相加不等于价税合计。";
        return ChineseAmount.TryRead(fields.UpperTotal, out var uppercase) && total != uppercase
            ? "价税合计大写金额与小写金额不一致。" : null;
    }

    public static string? Identity(Fields fields) => Normalize.Number(fields.InvoiceNumber) switch
    {
        { Length: 20 } number => $"数电:{number}",
        { Length: 8 } number when fields.Code is { Length: 10 or 12 } code && code.All(char.IsAsciiDigit) => $"传统:{code}:{number}",
        _ => null
    };

    public static IReadOnlyList<InvoiceRow> Validate(IReadOnlyList<InvoiceRow> rows, string target)
    {
        var targets = Normalize.TargetTaxIds(target)?.ToHashSet(StringComparer.Ordinal);
        var seen = new Dictionary<(string Hash, string? Identity), long>();
        var result = rows.Select(row =>
        {
            long? first = null;
            if (row is { RecoveryProtected: false, Hash: { } hash, Validation: not (ValidationState.Stale or ValidationState.AwaitingScan) } &&
                row.Move != MoveState.Pending)
            {
                var key = (hash, row.SourceInvoiceCount > 1 || row.SourceIncomplete ? Identity(row.Fields) : null);
                if (seen.TryGetValue(key, out var id)) first = id;
                else seen.Add(key, row.Id);
            }
            return Check(row with { DuplicateContentOf = first }, target, targets);
        }).ToArray();
        var identified = result.SelectMany(DuplicateObservations).ToArray();
        var conflictingIdentities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in identified.GroupBy(x => result[x.Index].Hash, StringComparer.Ordinal))
        {
            if (!group.Any(x => result[x.Index].SourceInvoiceCount > 1 || result[x.Index].SourceIncomplete) &&
                group.Select(x => x.Identity).Distinct(StringComparer.Ordinal).Skip(1).Any())
                foreach (var item in group) conflictingIdentities.Add(item.Identity);
        }
        foreach (var group in identified.GroupBy(x => x.Identity, StringComparer.Ordinal))
        {
            var members = group.Select(x => x.Index).Distinct().OrderBy(index => result[index].Id).ToArray();
            var names = group.Where(x => x.Evidence.BuyerNameTrusted)
                .Select(x => Normalize.Compact(x.Evidence.Fields.BuyerName)).Where(name => name.Length > 0);
            string? conflict = conflictingIdentities.Contains(group.Key) ? "相同文件内容对应不同发票标识，请核对人工录入及原件。" :
                members.Length > 1 && group.Any(x => x.UnresolvedIdentity)
                    ? "同一原生发票标识涉及未解决的双 OCR 标识冲突，请核对原件。" :
                members.Length > 1 && group.Any(x => x.UnresolvedAmount)
                    ? "同一发票标识涉及可靠原生金额与双 OCR 金额冲突，请核对原件。" :
                Differs(ConfirmedFields.Date, f => f.InvoiceDate) || Differs(ConfirmedFields.Amount, f => f.TotalAmount) ||
                Differs(ConfirmedFields.BuyerTaxId, f => f.BuyerTaxId)
                    ? "同一发票标识的可靠开票日期、金额或购买方税号证据不一致。" :
                names.Distinct(StringComparer.Ordinal).Skip(1).Any() ? "同一发票标识的购买方名称不一致。" : null;
            if (conflict is not null)
            {
                foreach (int index in members)
                    result[index] = result[index] with { Validation = ValidationState.Conflict, Message = conflict + result[index].Message };
                continue;
            }
            // Native observations only protect the group. Only final confirmed rows may represent a duplicate.
            var comparable = group.Where(x => x.IsFinal && result[x.Index].Validation is
                ValidationState.Qualified or ValidationState.TaxMismatch).Select(x => x.Index).OrderBy(index => result[index].Id)
                .GroupBy(index => result[index].Validation);
            foreach (var eligible in comparable)
            foreach (int index in eligible.Skip(1))
            {
                var first = result[eligible.First()];
                var row = result[index];
                result[index] = row with
                {
                    Validation = row.Hash == first.Hash ? ValidationState.DuplicateFile : ValidationState.DuplicateInvoice,
                    Message = $"已由文件「{first.Name}」代表此发票。{(row.Validation == ValidationState.TaxMismatch ? row.Message : "")}"
                };
            }

            bool Differs<T>(ConfirmedFields field, Func<Fields, T> select) => group
                .Where(x => x.Evidence.Confirmed.HasFlag(field))
                .Select(x => select(x.Evidence.Fields))
                .Where(value => value is not null).Distinct().Skip(1).Any();
        }
        return result;
    }

    private static IEnumerable<DuplicateObservation> DuplicateObservations(InvoiceRow row, int index)
    {
        if (!row.HasCurrentSource || row.AssociationPending || row.UsesOldCloudRules || row.HasUnresolvedMultipleRisk) yield break;
        if (row.HasConfirmed(ConfirmedFields.Identity) && Identity(row.Fields) is { } identity)
        {
            var evidence = row.Review is not null
                ? new DuplicateEvidence(row.Fields, DuplicateEvidence.AllFields, BuyerNameTrusted: true)
                : row.Automatic!.ConfirmedDuplicateEvidence()!;
            yield return new(index, identity, evidence, IsFinal: true);
        }
        if (row.Review is not null || row.Automatic is not { Local: { } local } automatic)
            yield break;

        var retained = automatic.RetainedDuplicateEvidence;
        if (retained is not null && Identity(retained.Fields) is { } retainedIdentity)
            yield return new(index, retainedIdentity, retained);
        if (automatic.IsTrusted && automatic.RetainedNativeConflicts == ConfirmedFields.None) yield break;

        var nativeIdentity = OcrFields.ConfirmedNativeIdentity(local.Native);
        if (automatic.StoredConflictOnly)
        {
            if (retained?.Confirmed.HasFlag(ConfirmedFields.Amount) != true &&
                OcrFields.DuplicateEvidenceFromAgreedAmount(local, nativeIdentity) is { } replayed &&
                Identity(replayed.Fields) is { } replayedIdentity)
                yield return new(index, replayedIdentity, replayed);
        }

        if (nativeIdentity is null || local.Native?.ConfirmedDuplicateEvidence() is not { } native)
            yield break;
        // A competing OCR identity only raises a group-level warning when both engines support it.
        // It never becomes a second identity under which this file participates in duplicate handling.
        var nativeConflicts = OcrFields.NativeConflictFields(local) | automatic.RetainedNativeConflicts;
        yield return new(index, nativeIdentity, native with { BuyerNameTrusted = false },
            UnresolvedIdentity: nativeConflicts.HasFlag(ConfirmedFields.Identity),
            UnresolvedAmount: nativeConflicts.HasFlag(ConfirmedFields.Amount));
    }

    private record DuplicateObservation(int Index, string Identity, DuplicateEvidence Evidence, bool IsFinal = false,
        bool UnresolvedIdentity = false, bool UnresolvedAmount = false);

    private static InvoiceRow Check(InvoiceRow row, string target, HashSet<string>? targets)
    {
        if (row.FileOperationPending)
            return row with { Validation = ValidationState.AwaitingScan, Message = "文件操作待恢复，解除保护后请重新扫描。" };
        if (row.Validation is ValidationState.Stale or ValidationState.AwaitingScan)
            return row;
        var automatic = row.Automatic;
        var fields = row.Fields;
        if (row.HasUnresolvedMultipleRisk)
            return row with { Validation = ValidationState.Pending, Message = automatic!.IsDefiniteMultiple
                ? "文件含多页或多张发票，仍需确认每张票的字段和来源。"
                : "识别引擎报告可能含多张发票，请核对整个原件的单票条件。" };
        if (row.AssociationPending)
            return row with { Validation = ValidationState.Pending, Message = "当前页面上的发票记录尚未明确关联。" };
        if (row.UsesOldCloudRules)
            return row with { Validation = ValidationState.Pending, Message = "旧版云端结果尚未按当前规则重新核对。" };
        if (row.Review is null && automatic?.HasUsableCore != true || row.Hash is null)
            return row with { Validation = ValidationState.Pending, Message = automatic is null ? "尚未处理。" : string.Join(" ", automatic.Reasons) };
        if (FieldProblem(fields) is { } reason)
            return row with { Validation = ValidationState.Pending, Message = reason };
        if (targets is null)
            return row with { Validation = ValidationState.Pending, Message = Normalize.TargetTaxIdHint };
        if (targets.Count == 0)
            return row with { Validation = ValidationState.Qualified, Message = "可执行的金额校验通过。任务未设置目标购买方税号。" };
        if (fields.BuyerTaxId is null)
            return row with
            {
                Validation = fields.BuyerTaxIdAbsent ? ValidationState.TaxMismatch : ValidationState.Pending,
                Message = fields.BuyerTaxIdAbsent ? $"票面没有购买方税号，目标税号 {target}。" : "购买方税号尚未确认。"
            };
        return targets.Contains(fields.BuyerTaxId)
            ? row with { Validation = ValidationState.Qualified, Message = "购买方税号及可执行的金额校验通过。" }
            : row with { Validation = ValidationState.TaxMismatch, Message = $"实际税号 {fields.BuyerTaxId}，目标税号 {target}。" };
    }

    internal const ConfirmedFields CoreFields = ConfirmedFields.Identity | ConfirmedFields.Date | ConfirmedFields.Amount;

    internal static bool NeedsBuyerTaxId(Recognition result, Job job) => job.Settings.BuyerTaxId.Length > 0 &&
        result.Fields.BuyerTaxId is null && !result.Fields.BuyerTaxIdAbsent;

    internal static string? FieldProblem(Fields fields)
    {
        if (Identity(fields) is null || Normalize.Number(fields.InvoiceNumber) != fields.InvoiceNumber ||
            fields.InvoiceDate is not { Year: >= 1900 } || fields.TotalAmount is not decimal total ||
            Math.Abs(total) > 9_999_999_999_999.99m || decimal.Round(total, 2) != total ||
            fields.BuyerTaxId is not null && Normalize.TaxId(fields.BuyerTaxId) != fields.BuyerTaxId)
            return "发票号码、开票日期、金额或已填写的购买方税号无效，传统票还需要发票代码。";
        return AmountProblem(fields);
    }
}
