using System.Text.Json;
using System.Text.Json.Serialization;

namespace Famick.HomeManagement.Infrastructure.Plugins.OpenFoodFacts;

/// <summary>
/// Response from Open Food Facts product lookup by barcode
/// GET /api/v2/product/{barcode}.json
/// </summary>
public class OpenFoodFactsProductResponse
{
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("status")]
    public int Status { get; set; }

    [JsonPropertyName("status_verbose")]
    public string? StatusVerbose { get; set; }

    [JsonPropertyName("product")]
    public OpenFoodFactsProduct? Product { get; set; }
}

/// <summary>
/// Response from Open Food Facts' full-text search, Search-a-licious:
/// GET https://search.openfoodfacts.org/search?q={query}
/// </summary>
/// <remarks>
/// The product API has no full-text search, and the legacy <c>/cgi/search.pl</c> is limited to a
/// few requests a minute and answers 503 past that, so name searches use Search-a-licious (#312).
/// </remarks>
public class OpenFoodFactsSearchResponse
{
    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("hits")]
    public List<OpenFoodFactsSearchHit>? Hits { get; set; }
}

/// <summary>
/// One product in a Search-a-licious response. Mostly the product API's fields, but brands come
/// as tags with a language prefix (<c>"xx:General Mills"</c>) rather than one string.
/// </summary>
public class OpenFoodFactsSearchHit
{
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("product_name")]
    public string? ProductName { get; set; }

    [JsonPropertyName("product_name_en")]
    public string? ProductNameEn { get; set; }

    [JsonPropertyName("brands")]
    [JsonConverter(typeof(StringOrStringListConverter))]
    public List<string>? Brands { get; set; }

    [JsonPropertyName("categories_tags")]
    public List<string>? CategoriesTags { get; set; }

    [JsonPropertyName("image_url")]
    public string? ImageUrl { get; set; }

    [JsonPropertyName("image_front_thumb_url")]
    public string? ImageFrontThumbUrl { get; set; }

    [JsonPropertyName("image_front_url")]
    public string? ImageFrontUrl { get; set; }

    [JsonPropertyName("image_front_small_url")]
    public string? ImageFrontSmallUrl { get; set; }

    [JsonPropertyName("image_small_url")]
    public string? ImageSmallUrl { get; set; }

    [JsonPropertyName("ingredients_text")]
    public string? IngredientsText { get; set; }

    [JsonPropertyName("ingredients_text_en")]
    public string? IngredientsTextEn { get; set; }

    [JsonPropertyName("serving_size")]
    public string? ServingSize { get; set; }

    [JsonPropertyName("serving_quantity")]
    public decimal? ServingQuantity { get; set; }

    [JsonPropertyName("nutriscore_grade")]
    public string? NutriscoreGrade { get; set; }

    [JsonPropertyName("nova_group")]
    public decimal? NovaGroup { get; set; }

    [JsonPropertyName("nutriments")]
    public OpenFoodFactsNutriments? Nutriments { get; set; }

    /// <summary>The hit as the product API's shape, which the rest of the plugin maps.</summary>
    public OpenFoodFactsProduct ToProduct() => new()
    {
        Code = Code,
        ProductName = ProductName,
        ProductNameEn = ProductNameEn,
        Brands = Brands is { Count: > 0 }
            ? string.Join(", ", Brands.Select(b => b.Contains(':') ? b[(b.IndexOf(':') + 1)..] : b))
            : null,
        CategoriesTags = CategoriesTags,
        ImageUrl = ImageUrl,
        ImageFrontUrl = ImageFrontUrl,
        ImageFrontSmallUrl = ImageFrontSmallUrl,
        ImageSmallUrl = ImageSmallUrl,
        ImageFrontThumbUrl = ImageFrontThumbUrl,
        IngredientsText = IngredientsText,
        IngredientsTextEn = IngredientsTextEn,
        ServingSize = ServingSize,
        ServingQuantity = ServingQuantity,
        NutriscoreGrade = NutriscoreGrade,
        NovaGroup = NovaGroup is { } nova ? (int)nova : null,
        Nutriments = Nutriments,
    };
}

/// <summary>
/// Product data from Open Food Facts API
/// </summary>
public class OpenFoodFactsProduct
{
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("product_name")]
    public string? ProductName { get; set; }

    [JsonPropertyName("product_name_en")]
    public string? ProductNameEn { get; set; }

    [JsonPropertyName("brands")]
    public string? Brands { get; set; }

    [JsonPropertyName("brands_tags")]
    public List<string>? BrandsTags { get; set; }

    [JsonPropertyName("categories")]
    public string? Categories { get; set; }

    [JsonPropertyName("categories_tags")]
    public List<string>? CategoriesTags { get; set; }

    [JsonPropertyName("image_url")]
    public string? ImageUrl { get; set; }

    [JsonPropertyName("image_front_url")]
    public string? ImageFrontUrl { get; set; }

    [JsonPropertyName("image_front_small_url")]
    public string? ImageFrontSmallUrl { get; set; }

    [JsonPropertyName("image_front_thumb_url")]
    public string? ImageFrontThumbUrl { get; set; }

    [JsonPropertyName("image_small_url")]
    public string? ImageSmallUrl { get; set; }

    [JsonPropertyName("image_thumb_url")]
    public string? ImageThumbUrl { get; set; }

    [JsonPropertyName("ingredients_text")]
    public string? IngredientsText { get; set; }

    [JsonPropertyName("ingredients_text_en")]
    public string? IngredientsTextEn { get; set; }

    [JsonPropertyName("serving_size")]
    public string? ServingSize { get; set; }

    [JsonPropertyName("serving_quantity")]
    public decimal? ServingQuantity { get; set; }

    [JsonPropertyName("nutriscore_grade")]
    public string? NutriscoreGrade { get; set; }

    [JsonPropertyName("nova_group")]
    public int? NovaGroup { get; set; }

    [JsonPropertyName("nutriments")]
    public OpenFoodFactsNutriments? Nutriments { get; set; }
}

/// <summary>
/// Nutrition data from Open Food Facts
/// All values are per 100g unless noted otherwise
/// </summary>
public class OpenFoodFactsNutriments
{
    [JsonPropertyName("energy-kcal_serving")]
    public decimal? EnergyKcalServing { get; set; }

    [JsonPropertyName("energy-kcal_100g")]
    public decimal? EnergyKcal100g { get; set; }

    [JsonPropertyName("proteins_serving")]
    public decimal? ProteinsServing { get; set; }

    [JsonPropertyName("proteins_100g")]
    public decimal? Proteins100g { get; set; }

    [JsonPropertyName("fat_serving")]
    public decimal? FatServing { get; set; }

    [JsonPropertyName("fat_100g")]
    public decimal? Fat100g { get; set; }

    [JsonPropertyName("saturated-fat_serving")]
    public decimal? SaturatedFatServing { get; set; }

    [JsonPropertyName("saturated-fat_100g")]
    public decimal? SaturatedFat100g { get; set; }

    [JsonPropertyName("carbohydrates_serving")]
    public decimal? CarbohydratesServing { get; set; }

    [JsonPropertyName("carbohydrates_100g")]
    public decimal? Carbohydrates100g { get; set; }

    [JsonPropertyName("sugars_serving")]
    public decimal? SugarsServing { get; set; }

    [JsonPropertyName("sugars_100g")]
    public decimal? Sugars100g { get; set; }

    [JsonPropertyName("fiber_serving")]
    public decimal? FiberServing { get; set; }

    [JsonPropertyName("fiber_100g")]
    public decimal? Fiber100g { get; set; }

    [JsonPropertyName("salt_serving")]
    public decimal? SaltServing { get; set; }

    [JsonPropertyName("salt_100g")]
    public decimal? Salt100g { get; set; }

    [JsonPropertyName("sodium_serving")]
    public decimal? SodiumServing { get; set; }

    [JsonPropertyName("sodium_100g")]
    public decimal? Sodium100g { get; set; }
}

/// <summary>
/// Reads a field Search-a-licious sends as a list of tags, accepting a plain string too, so one
/// product stored the other way doesn't fail the whole response.
/// </summary>
public sealed class StringOrStringListConverter : JsonConverter<List<string>?>
{
    public override List<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return reader.GetString() is { Length: > 0 } text ? [text] : [];
            case JsonTokenType.StartArray:
                // Keep the strings; skip anything else, so an odd entry doesn't fail the response.
                var values = new List<string>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: > 0 } item)
                        values.Add(item);
                    else
                        reader.Skip();
                }
                return values;
            default:
                // A number, object or boolean: not a brand list, so ignore it.
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, List<string>? value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}

/// <summary>
/// Brands as people write them. Open Food Facts often has a brand only in its tag form
/// ("general-mills", "kellogg-s"), which would otherwise land in a product as is.
/// </summary>
public static class OpenFoodFactsBrands
{
    /// <summary>
    /// Each comma-separated brand in tag form (no capital letters) made readable: "general-mills"
    /// becomes "General Mills", "kellogg-s" "Kellogg's". Brands with capitals are kept as written,
    /// and a brand listed twice is kept once.
    /// </summary>
    public static string? Readable(string? brands)
    {
        if (string.IsNullOrWhiteSpace(brands)) return null;

        var names = brands.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(brand => brand.Any(char.IsUpper) ? brand : FromTag(brand))
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return names.Count > 0 ? string.Join(", ", names) : null;
    }

    private static string FromTag(string tag)
    {
        var words = new List<string>();
        foreach (var part in tag.Split(['-', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            // A tag drops the apostrophe: "kellogg-s" is "Kellogg's".
            if (part == "s" && words.Count > 0)
                words[^1] += "'s";
            else
                words.Add(char.ToUpperInvariant(part[0]) + part[1..]);
        }
        return string.Join(' ', words);
    }
}
