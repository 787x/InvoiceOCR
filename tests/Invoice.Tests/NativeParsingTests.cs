using Invoice.Core;

namespace Invoice.Tests;

public class NativeParsingTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void PdfiumReadsChineseAndCoordinatesAndRendersRotation(int rotation)
    {
        var bytes = PdfFixture.Invoice(rotation: rotation);
        var pdf = new Pdfium();
        var document = pdf.Read(bytes, default);
        Assert.Equal(rotation / 90, document.FirstPage.Rotation);
        Assert.Contains(document.FirstPage.Glyphs, g => g.Text == "购" && g.Right > g.Left && g.Top > g.Bottom);
        var preview = pdf.Render(bytes, 0, 750);
        Assert.Equal(rotation % 180 == 0, preview.Width > preview.Height);
        Assert.Contains(preview.Bgra, b => b < 100);
        var result = new NativeRecognizer(pdf).Recognize(bytes, default);
        Assert.True(result.State == RecognitionState.Native, string.Join(" ", result.Reasons));
        Assert.Equal(PdfFixture.Number(123), result.Fields.InvoiceNumber);
        Assert.Equal(new DateOnly(2026, 12, 1), result.Fields.InvoiceDate);
        Assert.Equal(PdfFixture.Buyer, result.Fields.BuyerTaxId);
        Assert.Equal(PdfFixture.Seller, result.Fields.SellerTaxId);
        Assert.Equal(68.90m, result.Fields.TotalAmount);
        Assert.Equal(65.00m, result.Fields.NetAmount);
        Assert.Equal(3.90m, result.Fields.TaxAmount);
        Assert.Contains(result.Evidence, proof => proof.Field == "购买方税号" && proof.Page == 1 && proof.Right > proof.Left);
    }

    [Fact]
    public void MakesConservativeDecisionsOnUnreliableLayers()
    {
        var parser = new NativeRecognizer(new Pdfium());
        Assert.Equal(RecognitionState.NeedsOcr, parser.Recognize(PdfFixture.Empty(), default).State);
        Assert.Equal(RecognitionState.Error, parser.Recognize(new byte[] { 1, 2, 3 }, default).State);
        Assert.Equal(RecognitionState.Review, parser.Recognize(PdfFixture.Invoice(missingDate: true), default).State);
        Assert.Equal(RecognitionState.Review, parser.Recognize(PdfFixture.Invoice(ambiguous: true), default).State);
        Assert.Equal(RecognitionState.Review, parser.Recognize(PdfFixture.Invoice(hidden: true), default).State);
        Assert.Equal(RecognitionState.Review, parser.Recognize(PdfFixture.Invoice(net: "64.00"), default).State);
        Assert.Equal(RecognitionState.Review, parser.Recognize(PdfFixture.Invoice(badTransfer: true), default).State);
        var multiple = parser.Recognize(PdfFixture.Invoice(pages: 2), default);
        Assert.Equal(Cardinality.Multiple, multiple.Cardinality);
        Assert.Equal(RecognitionState.Review, multiple.State);
    }

    [Fact]
    public void PreservesIncompleteTaxIdAndNegativeAmount()
    {
        var parser = new NativeRecognizer(new Pdfium());
        var result = parser.Recognize(PdfFixture.Invoice(buyer: PdfFixture.Buyer[..^1], seller: PdfFixture.Buyer,
            total: "-68.90", net: "-65.00", tax: "-3.90"), default);
        Assert.True(result.State == RecognitionState.Native, string.Join(" ", result.Reasons));
        Assert.Equal(PdfFixture.Buyer[..^1], result.Fields.BuyerTaxId);
        Assert.Equal(PdfFixture.Buyer, result.Fields.SellerTaxId);
        Assert.Equal(-68.90m, result.Fields.TotalAmount);
    }

    [Fact]
    public void RequiredValuesMustBeAttachedToTheirOwnLabels()
    {
        var parser = new NativeRecognizer(new Pdfium());
        var number = parser.Recognize(PdfFixture.Invoice(numberSpaces: 5), default);
        Assert.Equal(RecognitionState.Review, number.State);
        Assert.Null(number.Fields.InvoiceNumber);
        Assert.False(number.HasConfirmed(ConfirmedFields.Identity));
        Assert.Contains(number.Evidence, proof => proof.Field == "发票号码" && proof.Raw == PdfFixture.Number(123));

        var total = parser.Recognize(PdfFixture.Invoice(totalSpaces: 7), default);
        Assert.Equal(RecognitionState.Review, total.State);
        Assert.Null(total.Fields.TotalAmount);
        Assert.True(total.HasConfirmed(ConfirmedFields.Identity));

        var date = parser.Recognize(PdfFixture.Invoice(dateSpaces: 5), default);
        Assert.Equal(RecognitionState.Review, date.State);
        Assert.Null(date.Fields.InvoiceDate);

        Assert.Equal(RecognitionState.Native, parser.Recognize(PdfFixture.Invoice(numberSpaces: 1, totalSpaces: 1, dateSpaces: 1), default).State);
    }

    [Fact]
    public void MissingBuyerValueDoesNotBorrowSellerOrSameRowText()
    {
        var parser = new NativeRecognizer(new Pdfium());
        var result = parser.Recognize(PdfFixture.Invoice(buyer: "", unrelatedBuyerText: PdfFixture.Buyer), default);
        Assert.Equal(RecognitionState.Review, result.State);
        Assert.Null(result.Fields.BuyerTaxId);
        Assert.Equal(PdfFixture.Seller, result.Fields.SellerTaxId);
        Assert.False(result.HasConfirmed(ConfirmedFields.BuyerTaxId));
        Assert.Contains(result.Evidence, proof => proof.Field == "购买方税号" && proof.Raw == PdfFixture.Buyer);
    }

    [Fact]
    public void BuyerTokenThatReachesTheSellerColumnIsNotTrimmedIntoAValue()
    {
        var parser = new NativeRecognizer(new Pdfium());
        var result = parser.Recognize(PdfFixture.Invoice(buyer: new string('9', 22)), default);
        Assert.Equal(RecognitionState.Review, result.State);
        Assert.Null(result.Fields.BuyerTaxId);
        Assert.Contains(result.Evidence, proof => proof.Field == "购买方税号" && proof.Raw == new string('9', 22));
    }

    [Theory]
    [InlineData("/1")]
    [InlineData("＠1")]
    [InlineData("附")]
    public void IllegalAttachedSuffixIsPreservedAndInvalidatesTheFullField(string suffix)
    {
        var parser = new NativeRecognizer(new Pdfium());
        var buyer = parser.Recognize(PdfFixture.Invoice(buyer: PdfFixture.Buyer + suffix), default);
        Assert.Equal(RecognitionState.Review, buyer.State);
        Assert.Null(buyer.Fields.BuyerTaxId);
        Assert.Contains(buyer.Evidence, item => item.Field == "购买方税号" && item.Raw == PdfFixture.Buyer + suffix);

        var number = parser.Recognize(PdfFixture.Invoice(numberSuffix: suffix), default);
        Assert.Equal(RecognitionState.Review, number.State);
        Assert.Null(number.Fields.InvoiceNumber);
        Assert.Contains(number.Evidence, item => item.Field == "发票号码" && item.Raw == PdfFixture.Number(123) + suffix);

        var amount = parser.Recognize(PdfFixture.Invoice(total: "68.90" + suffix), default);
        Assert.Equal(RecognitionState.Review, amount.State);
        Assert.Null(amount.Fields.TotalAmount);
        Assert.Contains(amount.Evidence, item => item.Field == "价税合计（小写）" && item.Raw == "￥68.90" + suffix);
    }

    [Fact]
    public void IndependentDigitsAfterASpacingBreakAreNotPartOfTheAmount()
    {
        var result = new NativeRecognizer(new Pdfium()).Recognize(PdfFixture.Invoice(neighboringAmount: true), default);
        Assert.Equal(RecognitionState.Native, result.State);
        Assert.Equal(68.90m, result.Fields.TotalAmount);
    }

    [Fact]
    public void LowPunctuationFromASeparateTextObjectStillBelongsToTheNumber()
    {
        var result = new NativeRecognizer(new Pdfium()).Recognize(
            PdfFixture.Invoice(numberSuffix: "_", separateNumberSuffix: true), default);
        Assert.Equal(RecognitionState.Review, result.State);
        Assert.Null(result.Fields.InvoiceNumber);
        Assert.Contains(result.Evidence, item => item.Field == "发票号码" && item.Raw == PdfFixture.Number(123) + "_");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void PdfiumVisibleBoundsRejectClippedNumbersInUnrotatedPageCoordinates(int rotation)
    {
        var pdf = new Pdfium();
        var parser = new NativeRecognizer(pdf);
        var visible = PdfFixture.Invoice(rotation: rotation, cropBox: "5 12 720 392");
        Assert.Equal(new PageBounds(5, 12, 720, 392), pdf.Read(visible, default).FirstPage.VisibleBounds);
        Assert.Equal(RecognitionState.Native, parser.Recognize(visible, default).State);

        var clipped = PdfFixture.Invoice(rotation: rotation, cropBox: "5 12 515 392");
        var result = parser.Recognize(clipped, default);
        Assert.Equal(RecognitionState.Review, result.State);
        Assert.Null(result.Fields.InvoiceNumber);
        Assert.False(result.HasConfirmed(ConfirmedFields.Identity));
        Assert.Contains(result.Reasons, reason => reason.Contains("发票号码") && reason.Contains("裁切"));
    }

    [Fact]
    public void FullyOffPageAmountDoesNotBecomeConfirmedEvidence()
    {
        var result = new NativeRecognizer(new Pdfium()).Recognize(PdfFixture.Invoice(cropBox: "5 100 720 392"), default);
        Assert.Equal(RecognitionState.Review, result.State);
        Assert.Null(result.Fields.TotalAmount);
        Assert.False(result.HasConfirmed(ConfirmedFields.Amount));
        Assert.Contains(result.Reasons, reason => reason.Contains("价税合计") && reason.Contains("可见范围"));
    }

    [Theory]
    [InlineData("65.00/1", "3.90", "陆拾捌元玖角", "不含税金额", "￥65.00/1")]
    [InlineData("65.00", "3.90X", "陆拾捌元玖角", "税额", "￥3.90X")]
    [InlineData("65.00", "3.90", "陆拾捌元玖角/1", "价税合计（大写）", "陆拾捌元玖角/1")]
    public void MalformedAuxiliaryAmountsCannotContributeTheirValidPrefixes(string net, string tax, string upper,
        string field, string raw)
    {
        var result = new NativeRecognizer(new Pdfium()).Recognize(PdfFixture.Invoice(net: net, tax: tax, upperAmount: upper), default);
        Assert.Equal(RecognitionState.Review, result.State);
        Assert.Equal(68.90m, result.Fields.TotalAmount);
        Assert.Contains(result.Evidence, item => item.Field == field && item.Raw == raw);
        Assert.Null(field switch
        {
            "不含税金额" => (object?)result.Fields.NetAmount,
            "税额" => result.Fields.TaxAmount,
            _ => result.Fields.UpperTotal
        });
    }

    [Theory]
    [InlineData("91300000123456789", null)]
    [InlineData(" ９１３０００００１２３４５６７８９ｚ ", PdfFixture.Buyer)]
    [InlineData("123456789012345", "123456789012345")]
    [InlineData("000000000000000000", null)]
    [InlineData("ABCDEFGHIJKLMNOPQR", null)]
    [InlineData("12345678901234X", null)]
    public void TargetTaxIdHasItsOwnInputPolicy(string value, string? expected)
    {
        Assert.Equal(expected, Normalize.TargetTaxId(value));
        Assert.NotNull(Normalize.TaxId(value));
    }

    [Theory]
    [InlineData(" ￥−１，２３４．５０ ", "-1234.50")]
    [InlineData("0", "0.00")]
    [InlineData("21,92", null)]
    [InlineData("1.231", null)]
    [InlineData("1O.00", null)]
    public void NormalizesWithoutRepair(string input, string? expected)
    {
        var amount = Normalize.Amount(input);
        Assert.Equal(expected, amount.HasValue ? Normalize.Money(amount.Value) : null);
        Assert.Equal("OOII", Normalize.TaxId(" ｏ ｏ ｉ ｉ "));
        Assert.Null(Normalize.Date("2026-02-29"));
        Assert.Equal(new DateOnly(2024, 2, 29), Normalize.Date("２０２４年２月２９日"));
    }
}
