using System.Text.Json;
using System.Text.Json.Serialization;

namespace Famick.HomeManagement.UI.Services;

/// <summary>
/// Reads decimals without their trailing zeros. Amounts are stored with four places, so the API
/// sends one gallon as <c>1.0000</c>, and a decimal keeps that scale: every field and label would
/// show "1.0000" (#307). The value is unchanged, only its scale; nullable decimals use this too.
/// </summary>
public sealed class TrimmedDecimalConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Trim(reader.GetDecimal());

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value);

    /// <summary>The same value at the smallest scale that holds it: 1.0000 → 1, 0.2500 → 0.25.</summary>
    public static decimal Trim(decimal value) => value / 1.0000000000000000000000000000m;
}
