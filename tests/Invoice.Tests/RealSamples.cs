using System.Text.Json;
using ClosedXML.Excel;
using Invoice.Core;

namespace Invoice.Tests;

public sealed class RealSamples
{
    [LocalSamples]
    public void ReadsFourPrivateSamplesAndCompletesTheTwoInvoiceAcceptanceWorkflow()
    {
        string manifest = Environment.GetEnvironmentVariable("INVOICE_SAMPLE_MANIFEST")!;
        var expected = JsonSerializer.Deserialize<SampleSet>(File.ReadAllText(manifest))!;
        Assert.True(expected.Files.Length >= 2);
        var pdf = new Pdfium();
        var parser = new NativeRecognizer(pdf);
        using var temp = new TestFolder();
        foreach (var (sample, index) in expected.Files.Select((file, index) => (file, index)))
        {
            var bytes = File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(manifest)!, sample.Path));
            var recognition = parser.Recognize(bytes, default);
            Assert.True(recognition.State == RecognitionState.Native, $"样本 {index + 1}：{string.Join(" ", recognition.Reasons)}");
            Assert.Equal(sample.Number, recognition.Fields.InvoiceNumber);
            Assert.Equal(sample.Date, recognition.Fields.InvoiceDate);
            Assert.Equal(sample.Total, recognition.Fields.TotalAmount);
            Assert.Equal(sample.Buyer, recognition.Fields.BuyerTaxId);
            Assert.Equal(sample.Net, recognition.Fields.NetAmount);
            Assert.Equal(sample.Tax, recognition.Fields.TaxAmount);
            Assert.NotEqual(recognition.Fields.BuyerTaxId, recognition.Fields.SellerTaxId);
            var (_, page) = pdf.Read(bytes, default);
            Assert.Contains(page.Glyphs, g => g.Text == "发" && g.Right > g.Left && g.Top > g.Bottom);
            var image = pdf.Render(bytes, 0, 800);
            Assert.Contains(image.Bgra, x => x < 128);
            if (sample.Acceptance) temp.Write($"{index:D2}.pdf", bytes);
        }
        using var store = new Store(temp.Database);
        var batch = new Batch(store, parser);
        var job = store.AddJob(temp.Files, new(expected.Target, false, false, ""));
        job = batch.Run(job, null, default).Job;
        var rows = store.Rows(job.Id);
        Assert.Equal(2, rows.Count);
        var qualified = Assert.Single(rows, r => r.Validation == ValidationState.Qualified);
        var mismatch = Assert.Single(rows, r => r.Validation == ValidationState.TaxMismatch);
        Assert.Equal(17, mismatch.Fields.BuyerTaxId!.Length);
        Assert.Equal(RecognitionState.Native, mismatch.Automatic!.State);
        string excel = Path.Combine(temp.Root, "验收.xlsx");
        var renaming = new Renaming(store);
        var plan = renaming.Plan(job);
        Assert.Equal("668.90.pdf", Path.GetFileName(Assert.Single(plan).Target));
        renaming.Execute(job, plan);
        var moved = store.GetRow(qualified.Id);
        Assert.Equal(MoveState.Renamed, moved.Move);
        Assert.Equal(qualified.Hash, Batch.HashFile(moved.CurrentPath));
        Assert.True(File.Exists(mismatch.CurrentPath));
        new ExcelExport(store).Save(job, excel);
        using var book = new XLWorkbook(excel);
        var table = book.Worksheet("合格发票");
        Assert.Single(table.Table("QualifiedInvoices").DataRange.RowsUsed());
        Assert.Equal(qualified.Fields.InvoiceNumber, table.Cell("A2").GetString());
        Assert.Equal(XLDataType.Text, table.Cell("A2").DataType);
        Assert.Equal(XLDataType.DateTime, table.Cell("B2").DataType);
        Assert.Equal(XLDataType.Number, table.Cell("C2").DataType);
        Assert.Equal(668.90m, table.Cell("C2").GetValue<decimal>());
        var taxExceptions = book.Worksheet("税号异常");
        Assert.Equal(mismatch.Fields.BuyerTaxId, taxExceptions.Cell("D2").GetString());
        Assert.Equal(XLDataType.DateTime, taxExceptions.Cell("H2").DataType);
        Assert.Equal(mismatch.Fields.InvoiceDate, DateOnly.FromDateTime(taxExceptions.Cell("H2").GetDateTime()));
        Assert.Equal(XLDataType.Number, taxExceptions.Cell("I2").DataType);
        Assert.Equal(mismatch.Fields.TotalAmount, taxExceptions.Cell("I2").GetValue<decimal>());
    }

    private sealed record SampleSet(string Target, Sample[] Files);
    private sealed record Sample(string Path, string Number, DateOnly Date, decimal Total, string Buyer, decimal Net,
        decimal Tax, bool Acceptance);

    private sealed class LocalSamplesAttribute : FactAttribute
    {
        public LocalSamplesAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("INVOICE_SAMPLE_MANIFEST")))
                Skip = "未提供可选的私有样本目录清单。";
        }
    }
}
