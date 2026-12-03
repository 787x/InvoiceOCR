using System.Text.RegularExpressions;

namespace Invoice.Core;

internal static class CategoryLayout
{
    internal const string ItemHeader = @"(?:项目名称|货物或应税劳务[、及和]?服务名称|货物或应税劳务名称|商品名称|服务名称)";
    internal const string NextColumn = @"(?:规格型号|单[位价]|数量|金额|税率|税额)";

    internal static bool IsNonItem(string text) => Regex.IsMatch(Normalize.Compact(text),
        @"^(?:备[注註]|购[买買]方|销售方|价税合计|合计|小计|名称[:：]|[¥￥\d.,%+-]+$)");

    internal static CategoryEvidence FromOcr(LocalOcrDetails? local)
    {
        if (local?.Paddle is not { Failed: false, Cardinality: Cardinality.Single } reading) return new([]);
        var boxes = reading.Blocks.Where(b => !b.EnhancedHeader && b.Polygon.Length >= 4)
            .Select(b => new Box(b.Text, b.Score, b.Polygon.Min(p => p.X), b.Polygon.Max(p => p.X),
                b.Polygon.Min(p => p.Y), b.Polygon.Max(p => p.Y))).ToArray();
        var headers = boxes.Where(b => b.Score >= .85 && Regex.IsMatch(Normalize.Compact(b.Text), "^" + ItemHeader + "$")).ToArray();
        var totals = boxes.Where(b => b.Score >= .85 && Normalize.Compact(b.Text).StartsWith("价税合计", StringComparison.Ordinal)).ToArray();
        if (headers is not [{ } header] || totals is not [{ } total] || total.Y <= header.Bottom)
            return new([]);
        var next = boxes.Where(b => b.Score >= .85 && b.X > header.Right && SameRow(b, header) &&
            Regex.IsMatch(Normalize.Compact(b.Text), "^" + NextColumn)).MinBy(b => b.X);
        var ends = boxes.Where(b => b.Score >= .85 && b.Y > header.Bottom && b.Bottom <= total.Bottom &&
            b.X < (next?.X ?? header.Right) && Regex.IsMatch(Normalize.Compact(b.Text), @"^合计(?:$|[¥￥])")).ToArray();
        if (next is null || ends is not [{ } end]) return new([]);

        var body = boxes.Where(b => b.Y >= header.Bottom && b.Bottom <= end.Y)
            .OrderBy(b => b.Y).ThenBy(b => b.X).ToArray();
        var items = body.Where(b => b.X < next.X).ToArray();
        bool complete = items.Length is > 0 and <= 24 &&
            items.All(b => b.Right < next.X && b.Score >= .85 && b.Text.Length <= 160 && !IsNonItem(b.Text)) &&
            body.Where(b => b.X >= next.X).All(b => items.Any(i => SameRow(b, i)));
        return new(items.Where(b => b.Right < next.X && b.Score >= .85 && b.Text.Length <= 160 && !IsNonItem(b.Text))
            .Take(24).Select(b => b.Text).ToArray(), CompleteItems: complete);
    }

    private record Box(string Text, double Score, int X, int Right, int Y, int Bottom);
    private static bool SameRow(Box a, Box b) =>
        Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y) > Math.Min(a.Bottom - a.Y, b.Bottom - b.Y) / 2d;
}
