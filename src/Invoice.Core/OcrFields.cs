using System.Text.Json;
using System.Text.RegularExpressions;

namespace Invoice.Core;

public record OcrPage(byte[] Png, int Width, int Height, int SourceWidth, int SourceHeight, int Orientation, int Page = 1, int ExtraRotation = 0, PageBounds? PdfBounds = null, int PdfRotation = 0, int PageCount = 1);
public record OcrGeometry(int Page, int Width, int Height, int SourceWidth, int SourceHeight, int Orientation, int ExtraRotation, PageBounds? PdfBounds, int PdfRotation);
public record OcrPoint(int X, int Y);
public record OcrBlock(string Text, double Score, OcrPoint[] Polygon, bool EnhancedHeader = false);
public record OcrFieldEvidence(string Field, string Raw, int[] Blocks);
public record OcrReading(string Engine, string Device, Fields Fields, Cardinality Cardinality, string Raw,
    string[] Issues, OcrBlock[] Blocks, OcrFieldEvidence[] Evidence, bool Failed = false, long? ElapsedMs = null,
    long? PeakWorkingSetBytes = null, OcrExecution? Execution = null);
public record OcrExecution(string Device, int? ProcessId = null, string? PciBusId = null, int? GpuLayers = null,
    string? ProjectorDevice = null, int? Context = null, int? Batch = null, int? UBatch = null,
    bool Reduced = false, double? LogBufferMiB = null, int[]? EarlierProcessIds = null,
    string? RuntimePath = null, string[]? ModelPaths = null, long? StartupMs = null, long? InferenceMs = null,
    string? FinishReason = null, string? RetryReason = null, int? ResourceReferenceMiB = null, int? DriverFreeMiBAtLoad = null, double? ProcessCpuTimeMs = null, int? MaxTokens = null, string[]? ParameterSources = null, string? ResourceFailure = null);
public record LocalOcrDetails(OcrGeometry? Image, OcrReading? Xiaomi, OcrReading? Paddle, string[] Differences,
    Recognition? Native, OcrPageResult[]? Pages = null, long? PreparationMs = null, int? ContentRotation = null);
public record OcrPageResult(int Page, Recognition Result);

public interface IOcrImageReader
{
    OcrPage Read(byte[] snapshot, bool pdf, int maxEdge, CancellationToken token);
    int PageCount(byte[] snapshot, bool pdf, CancellationToken token) => ReadPage(snapshot, pdf, 1, 0, token).PageCount;
    OcrPage ReadRegion(byte[] snapshot, bool pdf, int maxEdge, InvoiceLocation location, CancellationToken token) =>
        ReadPage(snapshot, pdf, maxEdge, location.Page - 1, token);
    IOcrImageReader WithRotation(int degrees) => throw new NotSupportedException("此图像读取器无法调整旋转。");
    OcrPage ReadPage(byte[] snapshot, bool pdf, int maxEdge, int index, CancellationToken token) =>
        index == 0 ? Read(snapshot, pdf, maxEdge, token) : throw new MultipleOcrPagesException();
}

public interface ILocalInvoiceOcr
{
    bool SupportsPageSequences => false;
    string? Version(CancellationToken token);
    Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token);
    Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, int? rotation, CancellationToken token) =>
        rotation is null ? Recognize(snapshot, pdf, native, version, token) :
        throw new NotSupportedException("此 OCR 引擎无法调整旋转。");
}

public sealed class MultipleOcrPagesException() : IOException("检测到多页，需单独处理整份文件。");

public static partial class OcrFields
{
    private const string ElectronicTitle = @"电子发票\((?:普通发票|增值税专用发票|专用发票)\)";
    private const string TraditionalTitle = @"增值税(?:电子)?(?:普通|专用)发票";
    private const string InvoiceTitle = ElectronicTitle + "|" + TraditionalTitle;
    private const string InvalidUpperTotal = "UpperTotal 的值无效。";

    internal static bool ContainsPaddleTitle(OcrBlock block) => Regex.IsMatch(Normalize.Compact(block.Text), InvoiceTitle);

    internal static bool IsEnhancedTitle(OcrBlock block, double minScore) => block.Score >= Math.Max(minScore, .93) &&
        Regex.IsMatch(Normalize.Compact(block.Text), $@"\A(?:{InvoiceTitle})\z");
    private const string AmountValue = @"[-−¥￥]?[¥￥−-]?[0-9][0-9,.]*";
    private const string TaxLabel = @"(?:统一社会信用代码(?:/纳税人识别号)?|纳税人识别号|税号):?";
    internal const string BuyerMarker = @"\A(?:购买(?:方(?:信息)?)?|购方):?\z|\A购买方信息:";
    internal const string SellerMarker = @"\A(?:销售(?:方(?:信息)?)?|销方):?\z|\A销售方信息:";
    private const ConfirmedFields All = ConfirmedFields.Identity | ConfirmedFields.Date | ConfirmedFields.Amount | ConfirmedFields.BuyerTaxId;
    private static readonly string[] Keys = ["InvoiceNumber", "InvoiceDate", "TotalAmount", "BuyerTaxId", "Type", "InvoiceCount",
        "Code", "BuyerName", "SellerTaxId", "NetAmount", "TaxAmount", "UpperTotal"];
    private static readonly string[] RequiredKeys = Keys[..6];
    private static readonly Dictionary<string, string> InvoiceLabels = new(StringComparer.Ordinal)
    {
        ["发票号码"] = "InvoiceNumber", ["开票日期"] = "InvoiceDate", ["发票标题"] = "Type", ["发票张数"] = "InvoiceCount",
        ["发票代码"] = "Code", ["购买方名称"] = "BuyerName", ["购买方纳税人识别号"] = "BuyerTaxId",
        ["销售方纳税人识别号"] = "SellerTaxId", ["合计行金额列"] = "NetAmount", ["合计行税额列"] = "TaxAmount",
        ["价税合计小写"] = "TotalAmount", ["价税合计大写"] = "UpperTotal"
    };

    internal static readonly object Schema = new
    {
        type = "object",
        properties = InvoiceLabels.ToDictionary(label => label.Key, _ => new { type = new[] { "string", "null" } }),
        required = InvoiceLabels.Where(label => RequiredKeys.Contains(label.Value)).Select(label => label.Key).ToArray(),
        additionalProperties = false
    };

    public static OcrReading Xiaomi(string raw, string device, bool completed)
    {
        OcrReading Failed(string reason) => new("Xiaomi-OCR-0", device, new(), Cardinality.Unknown, raw, [reason], [], [], true);
        if (!completed) return Failed("生成未正常结束（可能达到 token 上限）。");
        try
        {
            string json = raw.Trim();
            // Some compatible templates emit an empty thinking delimiter even with thinking disabled.
            if (Regex.Match(json, @"\A<think>\s*</think>\s*") is { Success: true } wrapper)
                json = json[wrapper.Length..];
            if (json.StartsWith("```json\n", StringComparison.OrdinalIgnoreCase) && json.EndsWith("```", StringComparison.Ordinal))
                json = json[8..^3].Trim();
            using var parsed = JsonDocument.Parse(json, new() { MaxDepth = 4 });
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var p in parsed.RootElement.EnumerateObject())
            {
                string key = InvoiceLabels.GetValueOrDefault(p.Name, p.Name);
                if (!Keys.Contains(key) || p.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                    !values.TryAdd(key, p.Value.GetString()))
                    return Failed("结构化结果含未定义字段、重复字段或无效类型。");
            }
            var issues = new List<string>();
            if (!RequiredKeys.All(values.ContainsKey))
                issues.Add("结构化结果缺少必要键。");
            string? Read(string name) => values.GetValueOrDefault(name);
            var fields = Parse(Read, issues);
            var count = Read("InvoiceCount") switch
            {
                "1" => Cardinality.Single,
                "2+" => Cardinality.Multiple,
                _ => Cardinality.Unknown
            };
            return new("Xiaomi-OCR-0", device, fields, count, raw, [.. issues], [],
                values.Where(p => p.Value is not null).Select(p => new OcrFieldEvidence(p.Key, p.Value!, [])).ToArray());
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return Failed("模型输出不是有效的 KIE JSON 对象。"); }
    }

    public static OcrReading Paddle(OcrBlock[] blocks, string raw, double minScore)
    {
        var boxes = blocks.Select((b, i) => new Box(i, Normalize.Compact(b.Text), b.Score,
            b.Polygon.Min(p => p.X), b.Polygon.Max(p => p.X), b.Polygon.Min(p => p.Y), b.Polygon.Max(p => p.Y))).ToArray();
        var issues = new List<string>();
        var evidence = new List<OcrFieldEvidence>();
        var values = new Dictionary<string, string?>();
        var titles = Hits(InvoiceTitle);
        var number = Hits("发票号码:?");
        var dates = Hits("开票日期:?");
        var total = Hits("价税合计(?:\\(大写\\))?:?");
        var small = Hits("\\(小写\\):?");
        var tax = Hits(TaxLabel);
        var buyer = Hits(BuyerMarker);
        var seller = Hits(SellerMarker);
        var cardinality = titles.Length > 1 || number.Length > 1
            ? Cardinality.Multiple
            : titles.Length == 1 && number.Length == 1 && total.Length == 1 && small.Length == 1 &&
              dates.Length == 1 && titles[0].Box.Y < total[0].Box.Y && number[0].Box.Y < total[0].Box.Y &&
              dates[0].Box.Y < total[0].Box.Y ? Cardinality.Single : Cardinality.Unknown;
        if (titles is [var title]) Add("Type", title.Match.Value, title.Box);
        Read("InvoiceNumber", number, "[0-9]{8}|[0-9]{20}");
        Read("InvoiceDate", dates, @"[0-9]{4}(?:[-./][0-9]{1,2}[-./][0-9]{1,2}|年[0-9]{1,2}月[0-9]{1,2}日)");
        Read("Code", Hits("发票代码:?"), "[0-9]{10}|[0-9]{12}");
        if (total is [var sum] && small is [var lower] && SameRow(sum.Box, lower.Box) &&
            (sum.Box.Id == lower.Box.Id ? sum.Match.Index < lower.Match.Index : sum.Box.X < lower.Box.X))
        {
            Read("TotalAmount", [lower], AmountValue, sum.Box);
            Read("UpperTotal", Hits(@"价税合计\(大写\):?"), @"[负零壹贰叁肆伍陆柒捌玖拾佰仟万亿兆圆元角分整正]+",
                before: lower);
        }
        if (buyer is [var buy] && seller is [var sell] && tax.Length == 2 && buy.Box.Id != sell.Box.Id &&
            buy.Box.Score >= minScore && sell.Box.Score >= minScore)
        {
            var ordered = tax.OrderBy(t => t.Box.X).ToArray();
            var a = ordered[0].Box;
            var b = ordered[1].Box;
            int unit = Math.Max(a.Height, b.Height);
            if (b.X - a.X > 4 * unit && SameRow(a, b) && SameRow(buy.Box, sell.Box) &&
                Near(buy.Box, a, unit) && Near(sell.Box, b, unit))
            {
                Read("BuyerTaxId", [ordered[0]], "[A-Za-z0-9]{1,40}", buy.Box, boundary: b.X);
                Read("SellerTaxId", [ordered[1]], "[A-Za-z0-9]{1,40}", sell.Box);
            }
            else if (tax.OrderBy(t => t.Box.Y).ToArray() is [var upper, var bottom] &&
                buy.Box.Bottom <= upper.Box.Bottom && upper.Box.Bottom < sell.Box.Y && sell.Box.Bottom <= bottom.Box.Bottom &&
                bottom.Box.Y < (total.Length == 1 ? total[0].Box.Y : 0) &&
                upper.Box.Y - buy.Box.Bottom <= 8 * unit && bottom.Box.Y - sell.Box.Bottom <= 8 * unit)
            {
                Read("BuyerTaxId", [upper], "[A-Za-z0-9]{1,40}", buy.Box);
                Read("SellerTaxId", [bottom], "[A-Za-z0-9]{1,40}", sell.Box);
            }
        }

        if (total is [var summaryBelow])
        {
            var rows = Hits(@"(?:^|(?<=:))合计:?").Where(h => h.Box.Bottom < summaryBelow.Box.Y &&
                summaryBelow.Box.Y - h.Box.Bottom < 5 * h.Box.Height).ToArray();
            if (rows is [var row])
            {
                var own = row.Box.Text[(row.Match.Index + row.Match.Length)..];
                var tokens = Regex.Matches(own, @"[-−]?[¥￥]-?[0-9][0-9,.]*").Select(m => (Box: row.Box, Value: m.Value))
                    .Concat(boxes.Where(b => b.X >= row.Box.Right && SameRow(b, row.Box) &&
                        Regex.IsMatch(b.Text, @"\A[-−]?[¥￥]-?[0-9][0-9,.]*\z")).OrderBy(b => b.X).Select(b => (Box: b, Value: b.Text))).ToArray();
                if (tokens is [var net, var levy])
                {
                    Add("NetAmount", net.Value, row.Box, net.Box);
                    Add("TaxAmount", levy.Value, row.Box, levy.Box);
                }
            }
        }

        var fields = Parse(name => values.GetValueOrDefault(name), issues);
        return new("PP-OCRv6", "CPU / ONNX Runtime", fields, cardinality, raw, [.. issues], blocks, [.. evidence]);

        (Box Box, Match Match)[] Hits(string pattern) => boxes.SelectMany(b =>
            Regex.Matches(b.Text, pattern).Select(m => (b, m))).ToArray();

        void Read(string field, (Box Box, Match Match)[] labels, string pattern, Box? extra = null,
            int boundary = int.MaxValue, (Box Box, Match Match)? before = null)
        {
            if (labels.Length != 1) return;
            var (label, hit) = labels[0];
            if (label.Right > boundary) return;
            int start = hit.Index + hit.Length;
            var suffix = label.Text[start..(before is { } end && end.Box.Id == label.Id && end.Match.Index >= start
                ? end.Match.Index : label.Text.Length)];
            string fullPattern = $@"\A(?:{pattern})\z";
            var sources = new List<Box> { label };
            if (extra is not null) sources.Add(extra);
            int limit = before is { } stop && stop.Box.Id != label.Id ? Math.Min(boundary, stop.Box.X) : boundary;
            // An inline value ends at the same visual boundary as a detached value. Retain the nearest
            // boxes in reading order, including labels and prose that may terminate this field.
            var candidates = before?.Box.Id == label.Id ? [] : boxes.Where(b =>
                b.Id != label.Id && b.Id != extra?.Id && b.Id != before?.Box.Id &&
                b.Right > label.Right && b.X >= label.Right - label.Height * .12 && b.X < limit &&
                NearFieldRow(b, label) && b.X - label.Right <= 7 * label.Height).OrderBy(b => b.X).ToArray();
            string value = suffix;
            Box last = label;
            foreach (var next in candidates)
            {
                if (next.Right <= last.Right) continue;
                bool fragment = PossibleFragment(next.Text, field);
                int gap = next.X - last.Right;
                if (value.Length == 0)
                {
                    if (!fragment) break;
                }
                else
                {
                    if (gap >= label.Height) break;
                    if (!fragment)
                    {
                        // A labelled next field is a boundary. A touching lexical prefix with an
                        // unknown suffix may instead be part of this value.
                        if (gap <= label.Height * .28 && Regex.IsMatch(next.Text, @"\A[A-Za-z0-9.,/¥+−-]"))
                            Reject(next);
                        break;
                    }
                    if (gap > label.Height * .28 || gap < -label.Height * .12)
                    {
                        Reject(next);
                        return;
                    }
                }
                if (next.Right > limit)
                {
                    Reject(next);
                    return;
                }
                sources.Add(next);
                value += next.Text;
                last = next;
            }
            if (value.Length == 0) return;
            if (!Regex.IsMatch(value, fullPattern))
            {
                evidence.Add(new(field, value, sources.Select(b => b.Id).Distinct().ToArray()));
                issues.Add($"{field} 的完整值无法确认。");
                return;
            }
            Add(field, value, [.. sources]);

            void Reject(Box next)
            {
                evidence.Add(new(field, value + " ｜ " + next.Text, [.. sources.Select(b => b.Id).Distinct(), next.Id]));
                issues.Add($"{field} 的相邻文本框边界不明确。");
                value = "";
            }
        }

        static bool PossibleFragment(string text, string field) =>
            field == nameof(Fields.UpperTotal)
                ? Regex.IsMatch(text, @"\A[负零壹贰叁肆伍陆柒捌玖拾佰仟万亿兆圆元角分整正]+\z")
                : Regex.IsMatch(text, @"\A[A-Za-z0-9.,/¥+−\-年月日]+\z");

        static bool NearFieldRow(Box candidate, Box label) => SameRow(candidate, label) ||
            candidate.Text is "." or "," or "-" or "−" && candidate.Y < label.Bottom + label.Height * .25 &&
            candidate.Bottom > label.Y;
        void Add(string field, string value, params Box[] sources)
        {
            evidence.Add(new(field, value, sources.Select(b => b.Id).Distinct().ToArray()));
            if (sources.All(b => b.Score >= minScore)) values[field] = value;
            else issues.Add($"{field} 的文字置信度低于阈值。");
        }
    }

    private record Box(int Id, string Text, double Score, int X, int Right, int Y, int Bottom)
    {
        public int Height => Math.Max(1, Bottom - Y);
    }

    private static bool SameRow(Box a, Box b) => Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y) >= Math.Min(a.Height, b.Height) / 2d;
    private static bool Near(Box marker, Box label, int unit) => marker.Right >= label.X - 8 * unit &&
        marker.X < label.X + 2 * unit && marker.Y <= label.Bottom && marker.Bottom >= label.Y - 8 * unit;

    private static Fields Parse(Func<string, string?> read, List<string> issues)
    {
        T? Value<T>(string field, Func<string?, T?> normalize)
        {
            var raw = read(field);
            if (string.IsNullOrWhiteSpace(raw)) return default;
            var result = normalize(raw);
            if (result is null) issues.Add($"{field} 的值无效。");
            return result;
        }
        return new(Value<string>("InvoiceNumber", Normalize.Number), Value<DateOnly?>("InvoiceDate", Normalize.Date),
            Value<decimal?>("TotalAmount", Normalize.Amount), Value<string>("BuyerTaxId", Normalize.TaxId),
            Value<string>("Type", t => Regex.Match(Normalize.Compact(t), $@"\A(?:{InvoiceTitle})\z") is { Success: true } match ? match.Value : null),
            Value<string>("Code", s => Normalize.Compact(s) is var code && code.Length is 10 or 12 && code.All(char.IsAsciiDigit) ? code : null),
            read("BuyerName")?.Trim(), Value<string>("SellerTaxId", Normalize.TaxId),
            Value<decimal?>("NetAmount", Normalize.Amount), Value<decimal?>("TaxAmount", Normalize.Amount),
            Value<string>("UpperTotal", s => ChineseAmount.TryRead(Normalize.Compact(s), out _) ? Normalize.Compact(s) : null));
    }

    // Independent agreement used only to protect duplicate groups, never to confirm a disputed field.
    internal static (string Identity, decimal Amount)? AgreedDuplicateAmount(LocalOcrDetails? local)
    {
        if (local is not
            { Xiaomi: { Failed: false, Cardinality: Cardinality.Single } xiaomi,
              Paddle: { Failed: false, Cardinality: Cardinality.Single } paddle })
            return null;
        var a = xiaomi.Fields;
        var b = paddle.Fields;
        string title = Normalize.Compact(a.Type);
        if (title != Normalize.Compact(b.Type) || !Regex.IsMatch(title, $@"\A(?:{InvoiceTitle})\z") ||
            a.InvoiceNumber is null || a.InvoiceNumber != Normalize.Number(a.InvoiceNumber) || a.InvoiceNumber != b.InvoiceNumber ||
            (a.InvoiceNumber.Length == 20) != title.StartsWith("电子发票(", StringComparison.Ordinal) ||
            InvoiceRules.Identity(a) is not { } identity || identity != InvoiceRules.Identity(b) ||
            a.TotalAmount is not decimal amount || amount != b.TotalAmount ||
            amount is < -9_999_999_999_999.99m or > 9_999_999_999_999.99m || decimal.Round(amount, 2) != amount ||
            HasIdentityOrAmountIssue(xiaomi) || HasIdentityOrAmountIssue(paddle) ||
            InvoiceRules.AmountProblem(a) is not null || InvoiceRules.AmountProblem(b) is not null)
            return null;
        return (identity, amount);

        static bool HasIdentityOrAmountIssue(OcrReading reading) => reading.Issues.Any(issue =>
            issue.Contains(nameof(Fields.InvoiceNumber), StringComparison.Ordinal) ||
            issue.Contains(nameof(Fields.Code), StringComparison.Ordinal) ||
            issue.Contains(nameof(Fields.Type), StringComparison.Ordinal) ||
            issue.Contains(nameof(Fields.TotalAmount), StringComparison.Ordinal) ||
            issue.Contains(nameof(Fields.NetAmount), StringComparison.Ordinal) ||
            issue.Contains(nameof(Fields.TaxAmount), StringComparison.Ordinal) ||
            issue.Contains(nameof(Fields.UpperTotal), StringComparison.Ordinal) ||
            issue.Contains("发票号码", StringComparison.Ordinal) || issue.Contains("发票代码", StringComparison.Ordinal) ||
            issue.Contains("发票类型", StringComparison.Ordinal) || issue.Contains("价税合计", StringComparison.Ordinal));
    }

    internal static string? ConfirmedNativeIdentity(Recognition? native) =>
        native is { Cardinality: Cardinality.Single } && native.HasConfirmed(ConfirmedFields.Identity)
            ? InvoiceRules.Identity(native.Fields) : null;

    internal static bool HasCompetingIdentity(LocalOcrDetails local, string nativeIdentity) =>
        local.Xiaomi is { Cardinality: Cardinality.Single, Failed: false } xiaomi &&
        local.Paddle is { Cardinality: Cardinality.Single, Failed: false } paddle &&
        xiaomi.Fields.Type is { } type && type == paddle.Fields.Type &&
        InvoiceRules.Identity(xiaomi.Fields) is { } competing &&
        competing != nativeIdentity && competing == InvoiceRules.Identity(paddle.Fields);

    internal static bool HasCompetingAmount(LocalOcrDetails local, Recognition native, string nativeIdentity) =>
        native.HasConfirmed(ConfirmedFields.Amount) && native.Fields.TotalAmount is decimal nativeAmount &&
        AgreedDuplicateAmount(local) is { } observed && observed.Identity == nativeIdentity && observed.Amount != nativeAmount;

    internal static ConfirmedFields NativeConflictFields(LocalOcrDetails? local)
    {
        if (local is null || ConfirmedNativeIdentity(local.Native) is not { } identity) return ConfirmedFields.None;
        return (HasCompetingIdentity(local, identity) ? ConfirmedFields.Identity : ConfirmedFields.None) |
            (HasCompetingAmount(local, local.Native!, identity) ? ConfirmedFields.Amount : ConfirmedFields.None);
    }

    internal static string? ConfirmedSingleIdentityByOcr(LocalOcrDetails? local)
    {
        if (local is not
            { Xiaomi: { Cardinality: Cardinality.Single, Failed: false, Fields: { } a },
              Paddle: { Cardinality: Cardinality.Single, Failed: false, Fields: { } b } })
            return null;
        string title = Normalize.Compact(a.Type);
        return InvoiceRules.Identity(a) is { } id && id == InvoiceRules.Identity(b) &&
            title == Normalize.Compact(b.Type) && Regex.IsMatch(title, $@"\A(?:{InvoiceTitle})\z") &&
            (a.InvoiceNumber?.Length == 20) == title.StartsWith("电子发票(", StringComparison.Ordinal) ? id : null;
    }

    internal static ConfirmedFields NativeFieldsRecheckedByOcr(LocalOcrDetails? local)
    {
        if (local?.Native is not { } native || ConfirmedNativeIdentity(native) is not { } id ||
            ConfirmedSingleIdentityByOcr(local) != id)
            return ConfirmedFields.None;
        return ConfirmedFields.Identity |
            (native.HasConfirmed(ConfirmedFields.Amount) && AgreedDuplicateAmount(local) is { } agreed &&
                agreed.Amount == native.Fields.TotalAmount ? ConfirmedFields.Amount : ConfirmedFields.None);
    }

    internal static DuplicateEvidence? DuplicateEvidenceFromAgreedAmount(LocalOcrDetails local, string? nativeIdentity) =>
        AgreedDuplicateAmount(local) is { } agreed &&
        (nativeIdentity is null ||
            agreed.Identity == nativeIdentity && local.Native?.HasConfirmed(ConfirmedFields.Amount) != true)
            ? new(local.Xiaomi!.Fields, ConfirmedFields.Identity | ConfirmedFields.Amount) : null;

    public static Recognition Compare(string version, OcrPage page, Recognition? native, OcrReading xiaomi, OcrReading paddle)
    {
        var a = xiaomi.Fields;
        var b = paddle.Fields;
        var n = native?.Fields;
        var reasons = new List<string>();
        var matches = ConfirmedFields.None;
        var restoredNative = ConfirmedFields.None;
        bool nativeMultiple = native?.Cardinality == Cardinality.Multiple;
        bool modelMultiple = xiaomi.Cardinality == Cardinality.Multiple || paddle.Cardinality == Cardinality.Multiple;
        bool multiple = nativeMultiple || modelMultiple;
        bool bothSingle = !xiaomi.Failed && !paddle.Failed &&
            xiaomi.Cardinality == Cardinality.Single && paddle.Cardinality == Cardinality.Single;
        foreach (var reading in new[] { xiaomi, paddle }.Where(r => r.Cardinality == Cardinality.Multiple))
            reasons.Add($"{reading.Engine} 报告可能含多张发票，请核对整个原件。");
        if (nativeMultiple) reasons.Add("原生解析已确认多页或多票。");
        else if (!bothSingle && !modelMultiple) reasons.Add("双引擎未能确认整个输入仅对应一张发票。");
        bool typeAgrees = a.Type is not null && a.Type == b.Type &&
            (a.InvoiceNumber?.Length == 20) == a.Type.StartsWith("电子发票(", StringComparison.Ordinal);
        if (!typeAgrees) reasons.Add("无法确认一致且适用的发票类型。");

        string? idA = InvoiceRules.Identity(a), idB = InvoiceRules.Identity(b);
        string? idN = n is not null && native!.HasConfirmed(ConfirmedFields.Identity) ? InvoiceRules.Identity(n) : null;
        var identityLabel = a.InvoiceNumber != b.InvoiceNumber || a.InvoiceNumber is null ? "发票号码" : "发票标识";
        string? matchedIdentity = Match(identityLabel, ConfirmedFields.Identity, idA, idB, idN);
        bool nativeIdentity = idN is not null && matchedIdentity == idN;
        bool sharedIdentity = !multiple && matchedIdentity is not null &&
            (nativeIdentity || bothSingle && typeAgrees && matchedIdentity == idA && idA == idB);
        var identityFields = sharedIdentity ? nativeIdentity ? n : a : null;
        var common = new Fields(identityFields?.InvoiceNumber,
            Match<DateOnly?>("开票日期", ConfirmedFields.Date, a.InvoiceDate, b.InvoiceDate, n?.InvoiceDate),
            Match<decimal?>("价税合计", ConfirmedFields.Amount, a.TotalAmount, b.TotalAmount, n?.TotalAmount),
            a.BuyerTaxId is null && b.BuyerTaxId is null && n?.BuyerTaxId is null
                ? null : Match("购买方税号", ConfirmedFields.BuyerTaxId, a.BuyerTaxId, b.BuyerTaxId, n?.BuyerTaxId),
            a.Type == b.Type ? a.Type : n?.Type, identityFields?.Code,
            Normalize.Compact(a.BuyerName) == Normalize.Compact(b.BuyerName) ? a.BuyerName : null,
            Auxiliary("销售方税号", a.SellerTaxId, b.SellerTaxId),
            Auxiliary<decimal?>("不含税金额", a.NetAmount, b.NetAmount, n?.NetAmount),
            Auxiliary<decimal?>("税额", a.TaxAmount, b.TaxAmount, n?.TaxAmount),
            a.UpperTotal ?? b.UpperTotal, BuyerTaxIdAbsent: a.BuyerTaxId is null && b.BuyerTaxId is null &&
                (n?.BuyerTaxIdAbsent == true || a.BuyerTaxIdAbsent && b.BuyerTaxIdAbsent));
        if (common.BuyerTaxId is not null && !common.BuyerTaxId.Any(char.IsAsciiDigit))
            reasons.Add("购买方税号没有数字，无法确认实际税号。");
        if (common.BuyerTaxId is not null && common.BuyerTaxId == common.SellerTaxId)
            reasons.Add("购销方税号相同，无法独立确认购买方字段归属。");
        if (ChineseAmount.TryRead(a.UpperTotal, out var upperA) && ChineseAmount.TryRead(b.UpperTotal, out var upperB) && upperA != upperB)
            reasons.Add("两个模型的价税合计大写金额不一致。");
        if (native?.Reasons.Any(r => r.Contains("不等于价税合计") || r.Contains("大小写金额不一致") || r.Contains("大写金额与小写金额不一致")) == true)
            reasons.Add("原生解析存在未解决的金额矛盾。");
        foreach (var f in new[] { a, b, common, common with { UpperTotal = n?.UpperTotal } })
            if (InvoiceRules.AmountProblem(f) is { } issue && !reasons.Contains(issue)) reasons.Add(issue);
        var differences = reasons.ToArray();
        // A duplicated Arabic amount supplies no uppercase evidence. Accept it only when the other
        // engine found a real uppercase text block and both amounts already match it exactly.
        bool verifiedUpper = common.TotalAmount is decimal agreedTotal &&
            ChineseAmount.TryRead(b.UpperTotal, out var printedUpper) && printedUpper == agreedTotal &&
            paddle.Evidence.Any(e => e.Field == nameof(Fields.UpperTotal) && e.Blocks.Length > 0) &&
            xiaomi.Evidence.Any(e => e.Field == nameof(Fields.UpperTotal) && Normalize.Amount(e.Raw) == agreedTotal);
        reasons.AddRange(xiaomi.Issues.Where(i => i != InvalidUpperTotal || !verifiedUpper)
            .Select(i => $"{xiaomi.Engine}：{i}"));
        reasons.AddRange(paddle.Issues.Select(i => $"{paddle.Engine}：{i}"));
        if (verifiedUpper)
            xiaomi = xiaomi with
            {
                Issues = xiaomi.Issues.Select(i => i == InvalidUpperTotal
                    ? "此引擎在大写栏重复返回了小写金额。大写核对使用 PP-OCRv6 读取的中文金额。" : i).ToArray()
            };
        bool failed = xiaomi.Failed || paddle.Failed;
        bool taxOnly = reasons.Count > 0 && reasons.All(reason =>
            reason.StartsWith("购买方税号", StringComparison.Ordinal) || reason.StartsWith("购销方税号", StringComparison.Ordinal));
        bool coreAgreed = !failed && !multiple && matches.HasFlag(InvoiceRules.CoreFields);
        bool agreed = coreAgreed && reasons.Count == 0;
        if (coreAgreed && taxOnly)
            common = common with { BuyerTaxId = null, BuyerTaxIdAbsent = false };
        var confirmed = multiple ? ConfirmedFields.None : sharedIdentity ? matches : matches & restoredNative & ~ConfirmedFields.Identity;
        if (!agreed && reasons.Any(reason => reason.Contains("金额") || reason.Contains("价税合计") ||
            reason.Contains(nameof(Fields.UpperTotal)) || reason.Contains(nameof(Fields.NetAmount)) ||
            reason.Contains(nameof(Fields.TaxAmount))) && !restoredNative.HasFlag(ConfirmedFields.Amount))
            confirmed &= ~ConfirmedFields.Amount;
        if (common.BuyerTaxId == common.SellerTaxId || common.BuyerTaxId?.Any(char.IsAsciiDigit) != true)
            confirmed &= ~ConfirmedFields.BuyerTaxId;
        if (agreed && common.BuyerTaxIdAbsent) confirmed |= ConfirmedFields.BuyerTaxId;
        return new(failed ? RecognitionState.OcrFailed : agreed ? RecognitionState.LocalConsensus : RecognitionState.LocalDisputed,
            "双本地 OCR", version, multiple ? Cardinality.Multiple :
            bothSingle || native?.Cardinality == Cardinality.Single ? Cardinality.Single : Cardinality.Unknown,
            common, native?.Evidence ?? [], [.. reasons], confirmed,
            new(new(page.Page, page.Width, page.Height, page.SourceWidth, page.SourceHeight, page.Orientation, page.ExtraRotation, page.PdfBounds, page.PdfRotation), xiaomi, paddle,
                differences, native), ModelMultipleRisk: modelMultiple && !nativeMultiple, BuyerTaxIdUncertain: coreAgreed && taxOnly);

        T? Match<T>(string label, ConfirmedFields field, T? left, T? right, T? original)
        {
            var equal = EqualityComparer<T>.Default;
            bool nativeConfirmed = original is not null && native?.HasConfirmed(field) == true;
            bool directConflict = nativeConfirmed &&
                (!xiaomi.Failed && xiaomi.Cardinality == Cardinality.Single && left is not null && !equal.Equals(left, original) ||
                 !paddle.Failed && paddle.Cardinality == Cardinality.Single && right is not null && !equal.Equals(right, original));
            if (directConflict)
            {
                reasons.Add($"{label}与可靠原生证据冲突。");
                return default;
            }

            if (left is null || right is null || xiaomi.Failed || paddle.Failed)
                reasons.Add($"{label}缺失或无效。");
            else if (!equal.Equals(left, right))
                reasons.Add($"{label}不一致。");
            else if (bothSingle && !multiple)
            {
                matches |= field;
                if (nativeConfirmed) restoredNative |= field;
                return left;
            }

            if (!nativeConfirmed) return default;
            matches |= field;
            restoredNative |= field;
            return original;
        }
        T? Auxiliary<T>(string label, T? left, T? right, T? original = default)
        {
            var candidates = new[] { left, right, original }.Where(v => v is not null).Distinct().ToArray();
            if (candidates.Length > 1) reasons.Add($"{label}证据冲突。");
            return candidates.Length == 1 ? candidates[0] : default;
        }
    }
}
