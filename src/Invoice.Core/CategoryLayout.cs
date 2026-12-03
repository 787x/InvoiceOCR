using System.Text.RegularExpressions;

namespace Invoice.Core;

internal static class CategoryLayout
{
    internal const int Version = 2;
    internal const string ItemHeader = @"(?:项目名称|货物或应税劳务[、及和]?服务名称|货物或应税劳务名称|商品名称|服务名称)";
    internal const string NextColumn = @"(?:规格型号|单[位价]|数量|金额|税率|税额)";
    private const string PartyName = @"\A(?:(?:购(?:买)?方|销(?:售)?方)(?:信息)?:?)?名称(?::(?<value>.*))?\z";
    private const string Remark = @"\A备[注註]:?\z";

    internal static bool IsNonItem(string text) => Regex.IsMatch(Normalize.Compact(text),
        @"^(?:备[注註]|购[买買]方|销售方|订单号|发票号码|发票代码|开票日期|开票人|收款人|纳税人识别号|统一社会信用代码|价税合计|合计|小计|名称[:：]|[¥￥\d.,%+-]+$)");

    internal static string[] Exclusions(IEnumerable<string> text) =>
        text.Where(s => s.Length <= 240 && IsNonItem(s)).Distinct(StringComparer.Ordinal).Take(32).ToArray();

    internal static CategoryEvidence MergeMetadata(CategoryEvidence primary, CategoryEvidence secondary)
    {
        var excluded = (primary.ExcludedText ?? []).Concat(secondary.ExcludedText ?? []).ToList();
        if (primary.Buyer is not null && secondary.Buyer is { } buyer && buyer != primary.Buyer) excluded.Add(buyer);
        if (primary.Seller is not null && secondary.Seller is { } seller && seller != primary.Seller) excluded.Add(seller);
        return primary with { Buyer = primary.Buyer ?? secondary.Buyer, Seller = primary.Seller ?? secondary.Seller,
            ExcludedText = excluded.Distinct(StringComparer.Ordinal).ToArray() };
    }

    internal static CategoryEvidence FromOcr(LocalOcrDetails? local)
    {
        if (local?.Paddle is not { Failed: false, Cardinality: not Cardinality.Multiple } reading) return new([]);
        var boxes = reading.Blocks.Select((block, index) => (block, index))
            .Where(x => !x.block.EnhancedHeader && x.block.Polygon.Length >= 4)
            .Select(x => new Box(x.index, Normalize.Compact(x.block.Text), x.block.Score,
                x.block.Polygon.Min(p => p.X), x.block.Polygon.Max(p => p.X),
                x.block.Polygon.Min(p => p.Y), x.block.Polygon.Max(p => p.Y)))
            .Where(box => box.Right > box.X && box.Bottom > box.Y && box.Text.Length > 0).ToArray();
        var headers = boxes.Where(b => b.Reliable && Regex.IsMatch(b.Text, "^" + ItemHeader + "$")).ToArray();
        var totals = boxes.Where(b => b.Reliable && b.Text.StartsWith("价税合计", StringComparison.Ordinal)).ToArray();
        int headerY = headers is [{ } firstHeader] ? firstHeader.Y : int.MaxValue;
        var (buyer, seller) = ReadParties(reading, boxes, headerY);
        var excluded = Exclusions(boxes.Where(b => b.Reliable).Select(b => b.Text))
            .Concat(boxes.Where(b => b.Reliable && Regex.IsMatch(b.Text, Remark) &&
                    (totals is not [{ } summary] || b.Y >= summary.Bottom))
                .Select(b => DetachedValue(b, boxes.Where(candidate => candidate.Y >= b.Y - b.Height / 2)))
                .OfType<string>()).Distinct(StringComparer.Ordinal).Take(40).ToArray();
        if (reading.Cardinality != Cardinality.Single || headers is not [{ } header] ||
            totals is not [{ } total] || total.Y <= header.Bottom)
            return Result([], complete: false);
        var next = boxes.Where(b => b.Score >= .85 && b.X > header.Right && SameRow(b, header) &&
            Regex.IsMatch(Normalize.Compact(b.Text), "^" + NextColumn)).MinBy(b => b.X);
        var ends = boxes.Where(b => b.Score >= .85 && b.Y > header.Bottom && b.Bottom <= total.Bottom &&
            b.X < (next?.X ?? header.Right) && Regex.IsMatch(Normalize.Compact(b.Text), @"^合计(?:$|[¥￥])")).ToArray();
        if (next is null || ends is not [{ } end]) return Result([], complete: false);

        var body = boxes.Where(b => b.Y >= header.Bottom && b.Bottom <= end.Y)
            .OrderBy(b => b.Y).ThenBy(b => b.X).ToArray();
        var items = body.Where(b => b.X < next.X).ToArray();
        bool complete = items.Length is > 0 and <= 24 &&
            items.All(b => b.Right < next.X && b.Score >= .85 && b.Text.Length <= 160 && !IsNonItem(b.Text)) &&
            body.Where(b => b.X >= next.X).All(b => items.Any(i => SameRow(b, i)));
        return Result(items.Where(b => b.Right < next.X && b.Reliable && b.Text.Length <= 160 && !IsNonItem(b.Text))
            .Take(24).Select(b => b.Text).ToArray(), complete);

        CategoryEvidence Result(string[] projects, bool complete) =>
            new(projects, seller, complete, ExcludedText: excluded, LayoutVersion: Version, Buyer: buyer);
    }

    private static (string? Buyer, string? Seller) ReadParties(OcrReading reading, Box[] boxes, int headerY)
    {
        var buyer = Marker(OcrFields.BuyerMarker, @"\A(?:购买方|购方)(?:信息)?:?名称:");
        var seller = Marker(OcrFields.SellerMarker, @"\A(?:销售方|销方)(?:信息)?:?名称:");
        bool sides = buyer is not null && seller is not null && SameRow(buyer, seller) &&
            seller.X > buyer.Right + Math.Min(buyer.Height, seller.Height);
        bool stacked = buyer is not null && seller is not null && buyer.Bottom <= seller.Y &&
            Math.Abs(buyer.X - seller.X) <= 4 * Math.Min(buyer.Height, seller.Height);
        if (buyer is not null && seller is not null && !sides && !stacked) return (null, null);
        return (ReadName(buyer, nameof(Fields.BuyerTaxId), sides ? seller!.X : int.MaxValue,
                stacked ? seller!.Y : headerY),
            ReadName(seller, nameof(Fields.SellerTaxId), int.MaxValue, headerY));

        Box? Marker(string pattern, string inline) => boxes.Where(b => b.Reliable && b.Y < headerY &&
            (Regex.IsMatch(b.Text, pattern) || Regex.IsMatch(b.Text, inline))).ToArray() is [{ } marker] ? marker : null;

        string? ReadName(Box? marker, string taxField, int right, int below)
        {
            if (marker is null) return null;
            // Reuse the confirmed tax-label location to end a party region when the OCR found it.
            string? actualTaxId = taxField == nameof(Fields.BuyerTaxId) ? reading.Fields.BuyerTaxId : reading.Fields.SellerTaxId;
            var anchor = actualTaxId is null ? null : reading.Evidence.FirstOrDefault(e => e.Field == taxField &&
                e.Blocks.Length > 0 && Normalize.TaxId(e.Raw) == actualTaxId);
            var tax = boxes.FirstOrDefault(b => b.Reliable && b.Index == anchor?.Blocks[0]);
            if (tax is not null && tax.Y >= marker.Y && tax.X >= marker.X - marker.Height && tax.Right <= right)
                below = Math.Min(below, tax.Y);
            var region = boxes.Where(b => b.X >= marker.X - marker.Height && b.Right <= right &&
                b.Y >= marker.Y - b.Height && b.Bottom <= below && b.Y <= marker.Bottom + 8 * b.Height).ToArray();
            var labels = region.Where(b => b.Reliable && Regex.IsMatch(b.Text, PartyName)).ToArray();
            if (labels is not [{ } label]) return null;
            string value = Regex.Match(label.Text, PartyName).Groups["value"].Value;
            return value.Length == 0 ? DetachedValue(label, region) : IsValue(value) ? value : null;
        }
    }

    private static string? DetachedValue(Box label, IEnumerable<Box> region)
    {
        var candidates = region.Where(b => b.Index != label.Index).ToArray();
        var inline = candidates.Where(b => SameRow(label, b) && b.X >= label.Right - label.Height / 4 &&
            b.X - label.Right <= 4 * label.Height).OrderBy(b => b.X).Take(2).ToArray();
        if (inline.Length > 0)
            return (inline.Length == 1 || inline[1].X >= inline[0].Right) && inline[0].Reliable && IsValue(inline[0].Text)
                ? inline[0].Text : null;
        var below = candidates.Where(b => b.Y >= label.Bottom && b.Y - label.Bottom <= 2 * label.Height &&
            Math.Abs(b.X - label.X) <= label.Height).OrderBy(b => b.Y).ToArray();
        return below is [var only] && only.Reliable && IsValue(only.Text) ? only.Text : null;
    }

    private static bool IsValue(string text) => text.Length is >= 2 and <= 96 && !IsNonItem(text) &&
        !Regex.IsMatch(text, "^" + ItemHeader + "$|" + PartyName + "|" + OcrFields.BuyerMarker + "|" + OcrFields.SellerMarker);

    private record Box(int Index, string Text, double Score, int X, int Right, int Y, int Bottom)
    {
        internal int Height => Bottom - Y;
        internal bool Reliable => Score >= .85;
    }
    private static bool SameRow(Box a, Box b) =>
        Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y) > Math.Min(a.Bottom - a.Y, b.Bottom - b.Y) / 2d;
}
