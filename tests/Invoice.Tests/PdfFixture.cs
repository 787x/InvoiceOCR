using System.Globalization;
using System.Text;
using Invoice.Core;

namespace Invoice.Tests;

internal static class PdfFixture
{
    public const string Buyer = "91300000123456789Z";
    public const string Seller = "91300000987654321X";
    public static string Number(int n) => n.ToString("D20", CultureInfo.InvariantCulture);

    public static byte[] Invoice(int number = 123, string buyer = Buyer, string total = "68.90",
        string net = "65.00", string tax = "3.90", bool missingDate = false, bool ambiguous = false,
        bool hidden = false, int rotation = 0, int pages = 1, string seller = Seller,
        bool reversed = true, bool badTransfer = false, string date = "2026年12月1日",
        int numberSpaces = 0, int totalSpaces = 0, int dateSpaces = 0, string? unrelatedBuyerText = null,
        string numberSuffix = "", string? cropBox = null, bool neighboringAmount = false, bool separateNumberSuffix = false,
        string upperAmount = "", string? printedNumber = null, string[]? items = null,
        string buyerName = "测试购买方", string sellerName = "测试销售方", string? remark = null, bool imageInItemRegion = false)
    {
        var text = new List<string>();
        Add(190, 365, "电子发票（普通发票）", 15);
        Add(386, 348, "发票号码：" + new string(' ', numberSpaces) + (printedNumber ?? Number(number)) + (separateNumberSuffix ? "" : numberSuffix));
        if (separateNumberSuffix) Add(636, 348, numberSuffix);
        if (!missingDate) Add(386, 327, "开票日期：" + new string(' ', dateSpaces) + date);
        Add(15, 306, "购");
        Add(15, 294, "买");
        Add(320, 306, "销");
        Add(320, 294, "售");
        Add(30, 300, "名称：" + buyerName);
        Add(335, 300, "名称：" + sellerName);
        Add(30, 263, "统一社会信用代码/纳税人识别号：" + buyer, 8);
        if (unrelatedBuyerText is not null) Add(185, 263, unrelatedBuyerText, 7);
        Add(335, 263, "统一社会信用代码/纳税人识别号：" + seller, 8);
        if (items is not null)
        {
            Add(55, 235, "项目名称");
            Add(270, 235, "规格型号");
            Add(405, 235, "金额");
            Add(520, 235, "税额");
            for (int i = 0; i < items.Length; i++)
            {
                Add(55, 210 - i * 20, items[i]);
                Add(405, 210 - i * 20, net);
            }
        }
        Add(55, 112, "合计");
        Add(405, 112, "￥" + net);
        Add(520, 112, "￥" + tax);
        Add(55, 85, "价税合计（大写）" + upperAmount);
        Add(385, 85, "（小写）" + new string(' ', totalSpaces) + "￥" + (badTransfer ? total + "X" : total));
        if (neighboringAmount) Add(580, 85, "123.45");
        Add(60, 48, "订单号：" + Number(number + 1) + " 2020年1月2日");
        if (remark is not null) Add(60, 32, "备注：" + remark);
        if (imageInItemRegion) text.Add("q 100 0 0 30 55 170 cm BI /W 1 /H 1 /CS /DeviceGray /BPC 8 ID X EI Q");
        if (ambiguous) Add(386, 311, "开票日期：2024年1月2日");
        if (hidden) Add(386, 25, "不可见内容", mode: 3);
        if (reversed) text.Reverse();
        return Create(string.Join("\n", text), rotation, pages, cropBox);

        void Add(int x, int y, string value, int size = 10, int mode = 0)
        {
            string hex = Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(value));
            text.Add($"BT /F1 {size} Tf {mode} Tr {x} {y} Td <{hex}> Tj ET");
        }
    }

    public static byte[] Empty() => Create("10 10 200 100 re S");

    private static byte[] Create(string body, int rotation = 0, int pages = 1, string? cropBox = null)
    {
        const int pageStart = 6;
        var children = string.Join(" ", Enumerable.Range(pageStart, pages).Select(x => $"{x} 0 R"));
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Count {pages} /Kids [{children}] >>",
            "<< /Type /Font /Subtype /Type0 /BaseFont /STSong-Light /Encoding /UniGB-UCS2-H /DescendantFonts [4 0 R] >>",
            "<< /Type /Font /Subtype /CIDFontType0 /BaseFont /STSong-Light /CIDSystemInfo << /Registry (Adobe) /Ordering (GB1) /Supplement 4 >> /DW 1000 >>",
            $"<< /Length {body.Length} >>\nstream\n{body}\nendstream"
        };
        for (int i = 0; i < pages; i++)
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 740 405] /Rotate {rotation} "
                + (cropBox is null ? "" : $"/CropBox [{cropBox}] ")
                + "/Resources << /Font << /F1 3 0 R >> >> /Contents 5 0 R >>");
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        foreach (string item in objects)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{offsets.Count} 0 obj\n{item}\nendobj\n");
        }
        int xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}

internal sealed class TestFolder : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"InvoiceDesk-测试-{Guid.NewGuid():N}");
    public string Files => Path.Combine(Root, "发票");
    public string Database => Path.Combine(Root, "测试.db");
    public TestFolder() => Directory.CreateDirectory(Files);
    public string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(Files, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }
    public void Dispose() => Directory.Delete(Root, recursive: true);
}

internal sealed class CountingRecognizer(IInvoiceRecognizer inner, string? version = null) : IInvoiceRecognizer
{
    public string Version => version ?? inner.Version;
    public int Calls { get; private set; }
    public Recognition Recognize(ReadOnlyMemory<byte> document, CancellationToken token)
    {
        Calls++;
        return inner.Recognize(document, token) with { Version = Version };
    }
}
