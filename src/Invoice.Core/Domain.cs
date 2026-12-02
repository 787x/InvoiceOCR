using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Invoice.Core;

public enum RecognitionState { Native, NeedsOcr, Review, Error }
public enum ValidationState { Pending, Qualified, TaxMismatch, DuplicateFile, DuplicateInvoice, Conflict, Stale }
public enum MoveState { None, Pending, Renamed, Failed, Undone }
public enum ExportState { None, Exported, Outdated }
public enum Cardinality { Unknown, Single, Multiple }

public record Fields(
    string? InvoiceNumber = null, DateOnly? InvoiceDate = null, decimal? TotalAmount = null,
    string? BuyerTaxId = null, string? Type = null, string? Code = null, string? BuyerName = null,
    string? SellerTaxId = null, decimal? NetAmount = null, decimal? TaxAmount = null, string? UpperTotal = null);

public record Evidence(string Field, int Page, double Left, double Bottom, double Right, double Top, string Raw);
public record Recognition(RecognitionState State, string Source, string Version, Cardinality Cardinality,
    Fields Fields, Evidence[] Evidence, string[] Reasons);
public record ManualReview(Fields Fields, DateTimeOffset Time, string Note, string? ContentHash = null);
public interface IInvoiceRecognizer
{
    string Version { get; }
    Recognition Recognize(ReadOnlyMemory<byte> document, CancellationToken cancellationToken);
}

public record JobSettings(string BuyerTaxId, bool Recursive, bool AutoRename, string OutputDirectory);
public record Preferences(string BuyerTaxId = "", bool Recursive = false, bool AutoRename = false,
    bool SoftwareRendering = false, string OutputDirectory = "", bool ClassicLayout = false);
public record Job(long Id, string Folder, JobSettings Settings, DateTimeOffset Created, bool Finished);
public record InvoiceRow(long Id, long JobId, string OriginalPath, string CurrentPath, string? Hash,
    Recognition? Automatic, ManualReview? Review, ValidationState Validation, string Message,
    MoveState Move, ExportState Export, string FileMessage, long? DuplicateContentOf = null, DateTimeOffset? ReadAt = null)
{
    [JsonIgnore] public Fields Fields => Review?.Fields ?? Automatic?.Fields ?? new();
    [JsonIgnore] public string Name => Path.GetFileName(OriginalPath);
    [JsonIgnore] public string Status => Validation switch
    {
        ValidationState.Qualified => Review is null ? "原生解析通过" : "人工复核通过",
        ValidationState.TaxMismatch => "购买方税号不匹配",
        ValidationState.DuplicateFile => "文件内容重复",
        ValidationState.DuplicateInvoice => "重复发票",
        ValidationState.Conflict => "重复发票字段冲突",
        ValidationState.Stale => "文件状态已变化",
        _ => Automatic?.State switch
        {
            RecognitionState.NeedsOcr when Review is null => "待 OCR",
            RecognitionState.Error when Review is null => "读取或解析失败",
            null => "待处理",
            _ => "待人工复核"
        }
    };
    [JsonIgnore] public string Source => Review is not null ? "人工复核" : Automatic?.Source ?? "";
    [JsonIgnore] public string MoveLabel => Move switch
    {
        MoveState.Pending => "待恢复", MoveState.Renamed => "已重命名",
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

    public static string? Identity(Fields fields) => fields.InvoiceNumber switch
    {
        { Length: 20 } number => $"数电:{number}",
        { Length: 8 } number when fields.Code is { Length: 10 or 12 } code && code.All(char.IsAsciiDigit) => $"传统:{code}:{number}",
        _ => null
    };

    public static IReadOnlyList<InvoiceRow> Validate(IReadOnlyList<InvoiceRow> rows, string target)
    {
        var seen = new Dictionary<string, long>(StringComparer.Ordinal);
        var result = rows.Select(row =>
        {
            long? first = null;
            if (row is { Hash: { } hash, Validation: not ValidationState.Stale })
            {
                if (seen.TryGetValue(hash, out var id)) first = id;
                else seen.Add(hash, row.Id);
            }
            return Check(row with { DuplicateContentOf = first }, target);
        }).ToArray();
        foreach (var group in result.Select((row, index) => (row, index))
            .Where(x => x.row.Validation is ValidationState.Qualified or ValidationState.TaxMismatch)
            .GroupBy(x => x.row.Hash, StringComparer.Ordinal))
        {
            if (group.Select(x => Identity(x.row.Fields)).Distinct(StringComparer.Ordinal).Skip(1).Any())
            {
                foreach (var (row, index) in group)
                    result[index] = row with { Validation = ValidationState.Conflict, Message = "相同文件内容对应不同发票标识，请核对人工录入及原件。" };
            }
        }
        // Even a tax-mismatched copy participates in conflict detection.
        foreach (var group in result.Select((row, index) => (row, index))
            .Where(x => x.row.Validation is ValidationState.Qualified or ValidationState.TaxMismatch)
            .GroupBy(x => Identity(x.row.Fields), StringComparer.Ordinal))
        {
            var copies = group.OrderBy(x => x.row.Id).ToArray();
            var values = copies.Select(x =>
            {
                var f = x.row.Fields;
                return (f.InvoiceDate, f.TotalAmount, f.BuyerTaxId);
            }).Distinct().Count();
            if (values > 1)
            {
                foreach (var (row, index) in copies)
                    result[index] = row with { Validation = ValidationState.Conflict, Message = $"同一发票标识的开票日期、金额或购买方税号不一致。{row.Message}" };
                continue;
            }
            var names = copies.Select(x => Normalize.Compact(x.row.Fields.BuyerName)).Where(x => x.Length > 0);
            if (names.Distinct(StringComparer.Ordinal).Skip(1).Any())
            {
                foreach (var (row, index) in copies)
                    result[index] = row with { Validation = ValidationState.Conflict, Message = $"同一发票标识的购买方名称不一致。{row.Message}" };
                continue;
            }
            var first = copies[0].row;
            foreach (var (row, index) in copies.Skip(1))
            {
                result[index] = row with
                {
                    Validation = row.Hash == first.Hash ? ValidationState.DuplicateFile : ValidationState.DuplicateInvoice,
                    Message = $"已由文件「{first.Name}」代表此发票。{(row.Validation == ValidationState.TaxMismatch ? row.Message : "")}"
                };
            }
        }
        return result;
    }

    private static InvoiceRow Check(InvoiceRow row, string target)
    {
        if (row.Validation == ValidationState.Stale)
            return row;
        var automatic = row.Automatic;
        var fields = row.Fields;
        if (automatic?.Cardinality == Cardinality.Multiple)
            return row with { Validation = ValidationState.Pending, Message = "文件可能包含多张发票，整份文件需要另行处理。" };
        if (row.Review is null && automatic?.State != RecognitionState.Native || row.Hash is null)
            return row with { Validation = ValidationState.Pending, Message = automatic is null ? "尚未处理。" : string.Join(" ", automatic.Reasons) };
        if (Identity(fields) is null || Normalize.Number(fields.InvoiceNumber) != fields.InvoiceNumber ||
            fields.InvoiceDate is not { Year: >= 1900 } || fields.TotalAmount is not decimal total ||
            Math.Abs(total) > 9_999_999_999_999.99m || decimal.Round(total, 2) != total ||
            fields.BuyerTaxId is null || Normalize.TaxId(fields.BuyerTaxId) != fields.BuyerTaxId)
            return row with { Validation = ValidationState.Pending, Message = "发票号码、开票日期、金额或购买方税号无法确认，传统票还需要发票代码。" };
        if (AmountProblem(fields) is { } reason)
            return row with { Validation = ValidationState.Pending, Message = reason };
        return fields.BuyerTaxId == target
            ? row with { Validation = ValidationState.Qualified, Message = "购买方税号及可执行的金额校验通过。" }
            : row with { Validation = ValidationState.TaxMismatch, Message = $"实际税号 {fields.BuyerTaxId}，目标税号 {target}。" };
    }
}
