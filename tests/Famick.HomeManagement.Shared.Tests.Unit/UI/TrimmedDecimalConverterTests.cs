using System.Globalization;
using System.Text.Json;
using Famick.HomeManagement.UI.Services;
using FluentAssertions;

namespace Famick.HomeManagement.Shared.Tests.Unit.UI;

/// <summary>
/// The web app reads decimals without trailing zeros, so a stored 1.0000 shows as 1 (#307).
/// </summary>
public class TrimmedDecimalConverterTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new TrimmedDecimalConverter() },
    };

    private sealed record Entry(decimal Amount, decimal? MinStock, decimal? Price);

    [Theory]
    [InlineData("1.0000", "1")]
    [InlineData("0.2500", "0.25")]
    [InlineData("0.3350", "0.335")]
    [InlineData("6.0000", "6")]
    [InlineData("10.0000", "10")]
    [InlineData("0.0001", "0.0001")]
    [InlineData("0.0000", "0")]
    [InlineData("-2.5000", "-2.5")]
    [InlineData("1200", "1200")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("0.0000000000000000000000000001", "0.0000000000000000000000000001")]
    public void A_decimal_reads_without_trailing_zeros(string json, string shown)
    {
        var entry = JsonSerializer.Deserialize<Entry>($$"""{ "amount": {{json}} }""", Options)!;

        entry.Amount.ToString(CultureInfo.InvariantCulture).Should().Be(shown);
        entry.Amount.Should().Be(decimal.Parse(json, CultureInfo.InvariantCulture), "only the scale changes");
    }

    [Fact]
    public void Nullable_decimals_are_trimmed_and_null_stays_null()
    {
        var entry = JsonSerializer.Deserialize<Entry>("""{ "amount": 1.0000, "minStock": 2.5000, "price": null }""", Options)!;

        entry.MinStock!.Value.ToString(CultureInfo.InvariantCulture).Should().Be("2.5");
        entry.Price.Should().BeNull();
    }

    [Fact]
    public void Lists_and_dictionaries_of_decimals_are_trimmed()
    {
        var list = JsonSerializer.Deserialize<List<decimal>>("[1.0000, 0.5000]", Options)!;
        var map = JsonSerializer.Deserialize<Dictionary<string, decimal?>>("""{ "a": 2.5000, "b": null }""", Options)!;

        list.Select(d => d.ToString(CultureInfo.InvariantCulture)).Should().Equal("1", "0.5");
        map["a"]!.Value.ToString(CultureInfo.InvariantCulture).Should().Be("2.5");
        map["b"].Should().BeNull();
    }

    [Theory]
    [InlineData("-0.0000", "0")]
    [InlineData("1E2", "100")]
    [InlineData("2.50E-1", "0.25")]
    public void Unusual_number_forms_read_as_their_value(string json, string shown) =>
        JsonSerializer.Deserialize<decimal>(json, Options).ToString(CultureInfo.InvariantCulture).Should().Be(shown);

    [Fact]
    public void A_number_sent_as_text_still_fails_as_before() =>
        FluentActions.Invoking(() => JsonSerializer.Deserialize<decimal>("\"1.0000\"", Options))
            .Should().Throw<JsonException>();

    [Fact]
    public void The_web_apps_api_client_reads_with_it() =>
        HttpApiClient.JsonOptions.Converters.Should().ContainSingle(c => c is TrimmedDecimalConverter);

    [Fact]
    public void Writing_sends_the_value_unchanged()
    {
        JsonSerializer.Serialize(new Entry(0.335m, 1m, null), Options)
            .Should().Be("""{"amount":0.335,"minStock":1,"price":null}""");
    }
}
