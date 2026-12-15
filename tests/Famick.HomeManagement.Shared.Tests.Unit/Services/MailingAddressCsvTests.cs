using System.Text;
using Famick.HomeManagement.Core.DTOs.Contacts;
using Famick.HomeManagement.Core.Helpers;
using FluentAssertions;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

public class MailingAddressCsvTests
{
    [Theory]
    [InlineData("Plain", "Plain")]
    [InlineData("Smith, Jane", "\"Smith, Jane\"")]
    [InlineData("The \"Smiths\"", "\"The \"\"Smiths\"\"\"")]
    [InlineData("Line one\nLine two", "\"Line one\nLine two\"")]
    [InlineData("Line one\r\nLine two", "\"Line one\r\nLine two\"")]
    [InlineData("=HYPERLINK(\"x\")", "\"'=HYPERLINK(\"\"x\"\")\"")]
    [InlineData("+1 555 0100", "'+1 555 0100")]
    [InlineData("-5", "'-5")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void FieldsAreQuotedAndDefusedAsNeeded(string? value, string expected)
    {
        MailingAddressCsv.Field(value).Should().Be(expected);
    }

    [Fact]
    public void TheFileHasAByteOrderMarkAHeaderAndOneRecordPerRow()
    {
        var bytes = MailingAddressCsv.Write(
        [
            new MailingAddressRow
            {
                Name = "The Müllers", AddressLine1 = "12 Oak St", AddressLine2 = "Apt 4, c/o Jane",
                City = "Springfield", StateProvince = "IL", PostalCode = "62701", Country = "Germany",
            },
            new MailingAddressRow { Name = "The Adams", MissingAddress = true },
        ]);

        bytes.Take(3).Should().Equal(Encoding.UTF8.GetPreamble());
        Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Should().Be(
            "Name,Address Line 1,Address Line 2,City,State,Postal Code,Country,Missing Address\r\n" +
            "The Müllers,12 Oak St,\"Apt 4, c/o Jane\",Springfield,IL,62701,Germany,false\r\n" +
            "The Adams,,,,,,,true\r\n");
    }

    [Theory]
    [InlineData(new[] { "Christmas List" }, "addresses-christmas-list-2026-12-14.csv")]
    [InlineData(new[] { "Christmas List", "Neighbors" }, "addresses-christmas-list-neighbors-2026-12-14.csv")]
    [InlineData(new[] { "  Café & Friends! " }, "addresses-caf-friends-2026-12-14.csv")]
    [InlineData(new[] { "🎄" }, "addresses-2026-12-14.csv")]
    public void TheFileNameCarriesTheTagsAndTheDate(string[] tagNames, string expected)
    {
        MailingAddressCsv.FileName(tagNames, new DateOnly(2026, 12, 14)).Should().Be(expected);
    }

    [Fact]
    public void ALongFileNameIsCut()
    {
        var name = MailingAddressCsv.FileName([new string('a', 200)], new DateOnly(2026, 12, 14));

        name.Should().Be($"addresses-{new string('a', 60)}-2026-12-14.csv");
    }
}
