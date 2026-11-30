using Famick.HomeManagement.Shared.Barcodes;
using FluentAssertions;

namespace Famick.HomeManagement.Shared.Tests.Unit.Barcodes;

/// <summary>The rules every barcode lookup follows (#48).</summary>
public class ScannedBarcodeTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Nothing_scanned_is_no_scan(string? barcode)
    {
        ScannedBarcode.From(barcode).Should().BeNull();
    }

    [Fact]
    public void A_scan_is_trimmed()
    {
        ScannedBarcode.From(" 012345678905 ")!.Raw.Should().Be("012345678905");
    }

    [Theory]
    [InlineData("0012345678905", "012345678905")]
    [InlineData("012345678905", "0012345678905")]
    [InlineData("012345678905", "012345678905")]
    public void A_UPC_A_and_its_EAN_13_form_are_the_same_barcode(string scanned, string stored)
    {
        ScannedBarcode.From(scanned)!.Matches(stored).Should().BeTrue();
    }

    [Theory]
    [InlineData("5000112637922")]
    [InlineData("9901234567890599")]
    [InlineData("")]
    public void A_different_barcode_is_not_the_scan(string stored)
    {
        ScannedBarcode.From("0012345678905")!.Matches(stored).Should().BeFalse();
    }

    [Fact]
    public void A_barcode_that_does_not_parse_matches_only_itself_in_any_case()
    {
        var scan = ScannedBarcode.From("ABC-123")!;

        scan.Matches("abc-123").Should().BeTrue();
        scan.Matches("ABC-1234").Should().BeFalse();
        scan.HasEquivalentForms.Should().BeFalse();
    }

    [Fact]
    public void A_type_2_barcode_offers_both_item_numbers_and_its_embedded_weight()
    {
        var scan = ScannedBarcode.From("281234001500")!;

        scan.Type2ItemNumbers.Should().Equal("81234", "12340");
        scan.MatchesItemNumber("12340").Should().BeTrue();
        scan.EmbeddedWeight.Should().Be(1.50m);
        scan.EmbeddedPrice.Should().BeNull();
    }

    [Fact]
    public void An_ordinary_barcode_has_no_item_numbers_or_embedded_value()
    {
        var scan = ScannedBarcode.From("012345678905")!;

        scan.Type2ItemNumbers.Should().BeEmpty();
        scan.Type2.Should().BeNull();
        scan.EmbeddedWeight.Should().BeNull();
    }
}
