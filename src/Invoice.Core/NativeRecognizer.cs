using System.Text.RegularExpressions;

namespace Invoice.Core;

public sealed class NativeRecognizer(Pdfium pdf) : IInvoiceRecognizer
{
    public string Version => "pdfium-157.0.8100/spatial-6";

    public Recognition Recognize(ReadOnlyMemory<byte> document, CancellationToken cancellationToken)
    {
        try
        {
            var (count, page) = pdf.Read(document, cancellationToken);
            return Extract(page, count);
        }
        catch (InvalidDataException ex)
        {
            return new(RecognitionState.Error, "PDFium 原生文本", Version, Cardinality.Unknown, new(), [], [ex.Message]);
        }
    }

    public Recognition Extract(PdfPage page, int pageCount = 1)
    {
        var glyphs = page.Glyphs.Where(g => !g.Suspicious && g.Right > g.Left && g.Top > g.Bottom
            && double.IsFinite(g.CenterY) && double.IsFinite(g.Left) && double.IsFinite(g.Right)).ToArray();
        var heights = glyphs.Select(g => g.Top - g.Bottom).Order().ToArray();
        double unit = heights.Length == 0 ? 8 : Math.Max(1, heights[heights.Length / 2]);
        var lines = GroupLines(glyphs, unit, false);
        var headerLines = GroupLines(glyphs, unit, true);
        var evidence = new List<Evidence>();
        var reasons = new List<string>();
        var titles = Find(lines, @"电子发票\((?:普通发票|增值税专用发票|专用发票)\)").Where(IsRegionLabel).ToArray();
        var numberLabels = Find(headerLines, @"发票号码:?").ToArray();
        var dateLabels = Find(headerLines, @"开票日期:?").ToArray();
        var totalLines = lines.Where(l => l.Text.Contains("价税合计") && l.Text.Contains("(小写)")).ToArray();
        var totals = Find(totalLines, @"\(小写\):?").ToArray();
        var totalLabels = Find(lines, @"价税合计").Where(IsRegionLabel).ToArray();
        var smallLabels = Find(lines, @"\(小写\):?").Where(IsRegionLabel).ToArray();
        var summary = lines.Where(l => l.Text.Contains("合计") && !l.Text.Contains("价税合计") &&
            totalLines.Length == 1 && l.Y > totalLines[0].Y).ToArray();
        var components = summary.Select(l => Find([l], @"[-−]?[¥￥]").ToArray()).Where(hits => hits.Length > 0).ToArray();
        decimal? net = null, tax = null;
        if (components is [{ Length: 2 } pair])
        {
            net = ReadComponent("不含税金额", pair[0]);
            tax = ReadComponent("税额", pair[1]);
        }
        if (components.Length > 0 && (net is null || tax is null))
            reasons.Add("不含税金额或税额无法可靠确认。");

        var taxLabels = Find(lines, @"(?:统一社会信用代码/)?纳税人识别号:?").ToArray();
        var parties = taxLabels.OrderBy(x => x.Left).ToArray();

        var number = Normalize.Number(ReadValues("发票号码", numberLabels));
        var date = Normalize.Date(ReadValues("开票日期", dateLabels));
        var total = Normalize.Amount(ReadValues("价税合计（小写）", totals));
        var type = Keep("发票类型", titles);
        var upperLabels = Find(totalLines, @"价税合计\(大写\):?").Where(IsRegionLabel).ToArray();
        var upper = totals.Length == 1
            ? ReadValues("价税合计（大写）", upperLabels, nextLabel: totals[0], requireAttached: false) : null;
        if (upper is not null && !ChineseAmount.TryRead(Normalize.Compact(upper), out _))
        {
            reasons.Add("价税合计大写金额无法可靠确认。");
            upper = null;
        }
        if (upper is not null) upper = Normalize.Compact(upper);
        string? buyer = null, seller = null, buyerName = null;
        var sellerMarker = parties.Length == 2 ? PartyMarker(parties[1], "销", "售") : null;
        bool sideBySide = sellerMarker is not null && parties[0].Left < parties[1].Left - 8 * unit &&
            Math.Abs(parties[0].Line.Y - parties[1].Line.Y) <= 2 * unit &&
            PartyMarker(parties[0], "购", "买") is not null;
        bool buyerTaxIdAbsent = false;
        if (sideBySide)
        {
            var label = parties[0].Glyphs(parties[0].Match).ToArray();
            var last = label[^1];
            buyerTaxIdAbsent = IsRegionLabel(parties[0]) && !glyphs.Except(label).Any(g =>
                g.Left >= last.Right - 0.45 * unit && g.Left < sellerMarker!.Left &&
                Math.Abs(g.CenterY - last.CenterY) < 0.6 * unit);
            if (!buyerTaxIdAbsent)
                buyer = Normalize.TaxId(ReadValues("购买方税号", [parties[0]], sellerMarker!.Left, parties[1]));
            seller = Normalize.TaxId(ReadValues("销售方税号", [parties[1]]));
            var nameHits = Find(lines.Where(l => l.Y > parties[0].Line.Y &&
                l.Y < parties[0].Line.Y + 6 * unit), @"名称:?(?<value>[^:]+?)(?=销?名称:|$)")
                .Where(h => h.Left < parties[1].Left - unit).ToArray();
            if (nameHits.Length == 1)
            {
                // Restrict the value to the buyer column, including when a vertical seller label shares the line.
                var hit = nameHits[0];
                buyerName = Keep("购买方名称", [hit], parties[1].Left - 2 * unit);
            }
        }
        else
        {
            ReadValues("未定位购销方的税号", parties);
        }

        var cardinality = pageCount != 1 || titles.Length > 1 ||
            Math.Max(Find(lines, @"发票号码:?").Count(), numberLabels.Length) > 1 ? Cardinality.Multiple :
            titles.Length == 1 ? Cardinality.Single : Cardinality.Unknown;
        bool numberInHeader = numberLabels.Length == 1 && InHeader(numberLabels[0]);
        bool dateInHeader = dateLabels.Length == 1 && InHeader(dateLabels[0]) &&
            (!numberInHeader || Math.Abs(dateLabels[0].Left - numberLabels[0].Left) <= 3 * unit);
        bool inTotalArea = totalLabels.Length == 1 && smallLabels.Length == 1 &&
            totalLabels[0].Line == smallLabels[0].Line && smallLabels[0].Left > totalLabels[0].Left &&
            (!sideBySide || smallLabels[0].Line.Y < parties.Min(p => p.Line.Y) - unit);
        var fields = new Fields(numberInHeader ? number : null, dateInHeader ? date : null, inTotalArea ? total : null,
            buyer, type, BuyerName: buyerName, SellerTaxId: seller, NetAmount: net, TaxAmount: tax, UpperTotal: upper, BuyerTaxIdAbsent: buyerTaxIdAbsent);
        if (cardinality == Cardinality.Multiple) reasons.Add("多页或重复出现发票标题/号码标签，无法确认整份文件仅有一张发票。");
        if (titles.Length != 1) reasons.Add("未确认受支持的数电发票版式。");
        if (fields.InvoiceNumber?.Length != 20) reasons.Add("未从发票表头的号码标签确认唯一的 20 位号码。");
        if (fields.InvoiceDate is null) reasons.Add("未从发票表头的日期标签确认有效日期。");
        if (fields.TotalAmount is null) reasons.Add("未从价税合计小写区域确认唯一金额。");

        if (InvoiceRules.AmountProblem(fields) is { } amountProblem) reasons.Add(amountProblem);
        bool suspicious = page.Glyphs.Any(g => g.Suspicious);
        if (suspicious)
            reasons.Add("文本层包含不可见字符、乱码或异常 Unicode 映射。");
        if (page.VisibleBounds is not { IsValid: true })
            reasons.Add("无法确认 PDF 页面的可见范围。");

        var confirmed = ConfirmedFields.None;
        if (cardinality == Cardinality.Single && !suspicious)
        {
            if (fields.InvoiceNumber?.Length == 20) confirmed |= ConfirmedFields.Identity;
            if (fields.InvoiceDate is not null) confirmed |= ConfirmedFields.Date;
            if (fields.TotalAmount is not null) confirmed |= ConfirmedFields.Amount;
            if (fields.BuyerTaxId is not null || fields.BuyerTaxIdAbsent) confirmed |= ConfirmedFields.BuyerTaxId;
        }
        bool taxUncertain = reasons.Count == 0 && buyer is null && !buyerTaxIdAbsent && sideBySide;
        if (taxUncertain) reasons.Add("购买方税号无法从原生文本确认。");
        var state = reasons.Count == 0 ? RecognitionState.Native :
            (glyphs.Length < 12 && cardinality != Cardinality.Multiple ? RecognitionState.NeedsOcr : RecognitionState.Review);
        return new(state, "PDFium 原生文本", Version, cardinality, fields, [.. evidence], [.. reasons], confirmed,
            ClassificationEvidence: state == RecognitionState.Native || taxUncertain ? ReadCategoryEvidence() : null,
            BuyerTaxIdUncertain: taxUncertain);

        CategoryEvidence ReadCategoryEvidence()
        {
            string? sellerName = null;
            var names = Find(lines.Where(l => l.Y > parties[1].Line.Y && l.Y < parties[1].Line.Y + 6 * unit),
                @"名称:?").Where(h => h.Left >= sellerMarker!.Right && h.Left >= parties[1].Left - unit).ToArray();
            if (names is [{ } sellerLabel])
            {
                var name = ReadToken(sellerLabel.Line, sellerLabel.Match.Index + sellerLabel.Match.Length,
                    sellerLabel.Line.Characters.Length, sellerLabel.Left, useBaseline: false);
                if (name.Length > 0 && name.All(IsVisible)) sellerName = string.Concat(name.Select(g => g.Text));
            }

            var excluded = CategoryLayout.Exclusions(lines.Select(l => l.Text));
            var headers = Find(lines, CategoryLayout.ItemHeader).Where(IsRegionLabel).ToArray();
            if (headers is not [{ } header] || header.Line.Y >= parties.Min(p => p.Line.Y) - unit ||
                header.Line.Y <= totalLines[0].Y + unit) return Unknown();
            var next = Find([header.Line], CategoryLayout.NextColumn).Where(h => h.Left > header.Left + 3 * unit)
                .OrderBy(h => h.Left).FirstOrDefault();
            var summaryLines = summary.Where(l => l.Y < header.Line.Y && l.Text.StartsWith("合计", StringComparison.Ordinal)).ToArray();
            if (next is null || summaryLines is not [{ } end]) return Unknown();
            // The next column's heading is centered inside that column. Leave a margin before it.
            double right = next.Left - unit;
            var items = new List<string>();
            bool complete = true;
            foreach (var line in lines.Where(l => l.Y < header.Line.Y - unit / 2 && l.Y > end.Y + unit / 2))
            {
                var characters = line.Characters.Distinct().Where(g => g.Left < right).ToArray();
                if (characters.Length == 0 || !characters.All(IsVisible) ||
                    characters.Any(g => g.Left < header.Left - 12 * unit || g.Right > right) ||
                    !IsContinuous(characters, 2.5 * unit))
                {
                    complete = false;
                    continue;
                }
                var item = string.Concat(characters.Select(g => g.Text));
                if (items.Count == 24 || item.Length > 160 || CategoryLayout.IsNonItem(item))
                {
                    complete = false;
                    continue;
                }
                items.Add(item);
            }
            // Raster or outlined text can occupy an apparent blank in the text layer.
            bool clearItemRegion = page.GraphicBounds is { } graphics && !graphics.Any(bounds =>
                bounds.Right > header.Left - 12 * unit && bounds.Left < right &&
                bounds.Top > end.Y + unit && bounds.Bottom < header.Line.Y - unit);
            return new([.. items], sellerName, complete && clearItemRegion,
                ConfirmedEmpty: complete && items.Count == 0 && clearItemRegion,
                ExcludedText: excluded, LayoutVersion: CategoryLayout.Version);

            CategoryEvidence Unknown() => new([], sellerName, ExcludedText: excluded, LayoutVersion: CategoryLayout.Version);
        }

        bool InHeader(Hit label) => titles.Length == 1 &&
            label.Left > (titles[0].Left + titles[0].Glyphs(titles[0].Match).Max(g => g.Right)) / 2 &&
            Math.Abs(label.Line.Y - titles[0].Line.Y) < 0.18 * page.Height &&
            (parties.Length == 0 || label.Line.Y > parties.Max(p => p.Line.Y) + unit);

        Glyph? PartyMarker(Hit label, string first, string second)
        {
            var nearby = glyphs.Where(g => IsVisible(g) && g.Left >= label.Left - 6 * unit && g.Left < label.Left + 0.4 * unit &&
                g.CenterY > label.Line.Y - 4 * unit && g.CenterY < label.Line.Y + 10 * unit).ToArray();
            return nearby.FirstOrDefault(a => a.Text == first && nearby.Any(b => b.Text == second &&
                Math.Abs(a.Left - b.Left) <= 2 * unit && Math.Abs(a.CenterY - b.CenterY) <= 3 * unit &&
                (a.CenterY - b.CenterY > unit / 3 || b.Left > a.Left)));
        }

        string? Keep(string field, Hit[] hits, double right = double.PositiveInfinity)
        {
            string? value = null;
            foreach (var hit in hits) value = AddEvidence(field, hit, right);
            return hits.Length == 1 ? value : null;
        }

        decimal? ReadComponent(string field, Hit hit) => Normalize.Amount(RecordValue(field,
            ReadToken(hit.Line, hit.Match.Index, hit.Line.Characters.Length, hit.Left), double.PositiveInfinity, []));

        string? ReadValues(string field, Hit[] labels, double right = double.PositiveInfinity, Hit? nextLabel = null,
            bool requireAttached = true)
        {
            string? result = null;
            foreach (var label in labels)
            {
                var anchor = label.Glyphs(label.Match).ToArray();
                int start = label.Match.Index + label.Match.Length;
                int end = nextLabel?.Line == label.Line ? nextLabel.Match.Index : label.Line.Characters.Length;
                var last = anchor[^1];
                double startX = Math.Max(Math.BitIncrement(last.Left), last.Right - 0.45 * LabelScale(anchor));
                var token = ReadToken(label.Line, start, end, startX, nextLabel?.Left ?? double.PositiveInfinity,
                    anchor, labels.Length == 1);
                result = RecordValue(field, token, right, requireAttached ? anchor : []);
            }
            return labels.Length == 1 ? result : null;
        }

        Glyph[] ReadToken(Line line, int start, int end, double startX, double limit = double.PositiveInfinity,
            Glyph[]? anchor = null, bool useBaseline = true)
        {
            if (start >= end) return [];
            var following = line.Characters[start..end].Distinct().ToArray();
            // Include an attached suffix or punctuation on the same baseline even when it fell into another band.
            if (useBaseline && following[0].Baseline is double baseline)
                following = following.Concat(glyphs.Where(g => g.Left >= startX && g.Left < limit &&
                        g.Baseline is double y && Math.Abs(y - baseline) <= 0.15 * unit))
                    .Except(anchor ?? []).OrderBy(g => g.Left).ToArray();
            int length = Math.Min(1, following.Length);
            while (length < following.Length && following[length].Left - following[length - 1].Right <= 1.35 * unit)
                length++;
            return following[..length];
        }

        string? AddEvidence(string field, Hit hit, double right = double.PositiveInfinity)
        {
            var group = hit.Match.Groups["value"];
            if (!group.Success) group = hit.Match;
            var characters = hit.Glyphs(group).ToArray();
            // The name is optional and its free-form text is clipped to the buyer column.
            if (field == "购买方名称") characters = characters.Where(g => g.Right <= right).ToArray();
            return RecordValue(field, characters, right, []);
        }

        string? RecordValue(string field, Glyph[] characters, double right, Glyph[] label)
        {
            if (characters.Length == 0) return null;
            string raw = string.Concat(characters.Select(g => g.Text));
            evidence.Add(new(field, 1, characters.Min(g => g.Left), characters.Min(g => g.Bottom),
                characters.Max(g => g.Right), characters.Max(g => g.Top), raw));
            if (characters.Any(g => !IsVisible(g)) || label.Any(g => !IsVisible(g)))
            {
                reasons.Add($"{field}的标签或取值超出页面可见范围，或明显被裁切。");
                return null;
            }
            if (characters.Any(g => g.Right > right) || label.Length > 0 && !IsAttached(label, characters) ||
                field is "发票号码" or "税额" or "不含税金额" or "开票日期" or "价税合计（小写）" or "购买方税号" or "销售方税号" &&
                !IsContinuous(characters, 1.35 * unit))
            {
                reasons.Add($"{field}的字符跨越了独立文本区域。");
                return null;
            }
            return raw;
        }

        bool IsAttached(Glyph[] label, Glyph[] value)
        {
            // Use local label scale. A spacing break between the label and the value marks a different text region.
            double scale = LabelScale(label);
            double gap = value[0].Left - label[^1].Right;
            return gap >= -0.45 * scale && gap <= 2.25 * scale &&
                IsContinuous(label, 1.5 * scale) &&
                Math.Abs(label.Select(g => g.CenterY).Average() - value.Select(g => g.CenterY).Average()) <= scale;
        }

        bool IsRegionLabel(Hit hit)
        {
            var chars = hit.Glyphs(hit.Match).ToArray();
            return chars.All(IsVisible) && IsContinuous(chars, 1.5 * LabelScale(chars));
        }

        bool IsVisible(Glyph glyph)
        {
            if (page.VisibleBounds is not { IsValid: true } bounds) return false;
            return Fits(glyph.Left, glyph.Right, bounds.Left, bounds.Right) &&
                Fits(glyph.Bottom, glyph.Top, bounds.Bottom, bounds.Top);

            static bool Fits(double min, double max, double pageMin, double pageMax)
            {
                double visible = Math.Min(max, pageMax) - Math.Max(min, pageMin);
                return visible > 0 && max - min - visible <= Math.Max(0.75, 0.2 * (max - min));
            }
        }

        double LabelScale(Glyph[] label)
        {
            var sizes = label.Select(g => Math.Max(g.Right - g.Left, g.Top - g.Bottom)).Order().ToArray();
            return Math.Max(unit * 0.75, sizes[sizes.Length / 2]);
        }

        static bool IsContinuous(Glyph[] chars, double maximumGap) =>
            !chars.Zip(chars.Skip(1)).Any(pair => pair.Second.Left - pair.First.Right > maximumGap);
    }

    private static Line[] GroupLines(IEnumerable<Glyph> glyphs, double unit, bool header)
    {
        var bands = new List<List<Glyph>>();
        foreach (var glyph in glyphs.OrderByDescending(g => g.CenterY).ThenBy(g => g.Left))
        {
            if (bands.Count == 0 || (header ? bands[^1][^1] : bands[^1][0]).CenterY - glyph.CenterY >
                unit * (header ? 0.36 : 0.57))
                bands.Add([]);
            bands[^1].Add(glyph);
        }
        return bands.Select(band =>
        {
            var chars = band.OrderBy(g => g.Left).ThenByDescending(g => g.CenterY).ToArray();
            var map = new List<Glyph>();
            var text = new System.Text.StringBuilder();
            foreach (var glyph in chars)
            {
                string normalized = Normalize.Compact(glyph.Text);
                text.Append(normalized);
                for (int i = 0; i < normalized.Length; i++) map.Add(glyph);
            }
            return new Line(band[0].CenterY, text.ToString(), [.. map]);
        }).ToArray();
    }

    private static IEnumerable<Hit> Find(IEnumerable<Line> lines, string pattern) =>
        lines.SelectMany(line => Regex.Matches(line.Text, pattern).Select(match => new Hit(line, match)));

    private record Line(double Y, string Text, Glyph[] Characters);
    private record Hit(Line Line, Match Match)
    {
        public double Left => Line.Characters[Match.Index].Left;
        public IEnumerable<Glyph> Glyphs(Group group) =>
            Line.Characters.Skip(group.Index).Take(group.Length).Distinct();
    }
}

internal static class ChineseAmount
{
    public static bool TryRead(string? value, out decimal amount)
    {
        amount = 0;
        var match = Regex.Match(value ?? "", @"\A(?<negative>负?)(?<integer>[零壹贰叁肆伍陆柒捌玖拾佰仟万亿]+)[元圆](?:(?<jiao>[壹贰叁肆伍陆柒捌玖])角)?(?:零?(?<fen>[壹贰叁肆伍陆柒捌玖])分)?[整正]?\z");
        if (!match.Success) return false;
        const string digits = "零壹贰叁肆伍陆柒捌玖";
        long whole = 0, section = 0, pending = 0, previousUnit = 10000, previousSection = long.MaxValue;
        foreach (char c in match.Groups["integer"].Value)
        {
            int digit = digits.IndexOf(c);
            if (digit >= 0)
            {
                if (pending != 0) return false;
                pending = digit;
                continue;
            }
            long unit = c switch { '拾' => 10, '佰' => 100, '仟' => 1000, '万' => 10000, '亿' => 100000000, _ => 0 };
            if (unit >= 10000)
            {
                if (unit >= previousSection || section + pending == 0) return false;
                whole += (section + pending) * unit;
                previousSection = unit;
                section = 0;
                previousUnit = 10000;
            }
            else
            {
                if (unit == 0 || unit >= previousUnit || pending == 0) return false;
                section += pending * unit;
                previousUnit = unit;
            }
            pending = 0;
        }
        amount = whole + section + pending;
        if (match.Groups["jiao"] is { Success: true } jiao) amount += digits.IndexOf(jiao.Value[0]) / 10m;
        if (match.Groups["fen"] is { Success: true } fen) amount += digits.IndexOf(fen.Value[0]) / 100m;
        if (match.Groups["negative"].Length > 0) amount = -amount;
        return true;
    }
}
