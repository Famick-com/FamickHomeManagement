using System.Net.Http.Json;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Famick.HomeManagement.Core.Interfaces.Plugins;
using Famick.HomeManagement.Core.Platform;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Plugin.Abstractions;
using Famick.HomeManagement.Plugin.Abstractions.ProductLookup;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
namespace Famick.HomeManagement.Infrastructure.Plugins.OpenFoodFacts;

/// <summary>
/// Built-in plugin for Open Food Facts API.
/// Primarily enriches existing results with product images.
/// Should run after USDA in the pipeline to add images to results.
/// https://world.openfoodfacts.org/data
/// </summary>
public class OpenFoodFactsPlugin : IProductLookupPlugin
{
    private readonly HttpClient _httpClient;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IPlatformInfo _platform;
    private readonly ILogger<OpenFoodFactsPlugin> _logger;
    private string _baseUrl = "https://world.openfoodfacts.org";
    // Full-text search is a separate service, Search-a-licious (#312).
    private string _searchUrl = "https://search.openfoodfacts.org";

    // The fields the result mapping reads; everything else is left out of the response.
    private const string SearchFields =
        "code,product_name,product_name_en,brands,categories_tags,image_url,image_front_url,"
        + "image_front_small_url,image_front_thumb_url,image_small_url,ingredients_text,"
        + "ingredients_text_en,serving_size,serving_quantity,nutriscore_grade,nova_group,nutriments";
    private bool _isInitialized;

    // Open Food Facts asks every app to say who it is and how to reach whoever runs it:
    // "AppName/Version (contact email)". The email is the plugin's `contactEmail` setting; a
    // self-hosted server without one gives its administrator's.
    private const string UserAgentProduct = "FamickHomeManagement/1.0";
    private const string FallbackContact = "https://github.com/Famick-com";
    // Set when the settings name a contact at all: the administrator is then never sent, even
    // when the value isn't a usable address.
    private bool _contactConfigured;
    private string? _configuredContact;
    // The administrator's email as last read, re-read after an hour (a minute when there was none),
    // so a changed or removed address stops being sent.
    private sealed record CachedContact(string? Email, DateTime ReadUntil);
    private CachedContact? _adminContact;

    public string PluginId => "openfoodfacts";
    public string DisplayName => "Open Food Facts";
    public string Version => "1.0.0";
    public string? HelpUrl => "https://world.openfoodfacts.org/data";
    public Guid SourceId => new("3f9b7c21-8a4e-4d6f-9b2c-5e1a0d8c7b6a");
    public bool IsAvailable => _isInitialized;

    public PluginAttribution? Attribution => new()
    {
        Url = "https://openfoodfacts.org",
        LicenseText = "Database: ODbL, Images: CC BY-SA",
        Description = "A free, open, collaborative database of food products from around the world. "
            + "Database contents are available under the Open Database License (ODbL). "
            + "Product images are available under the Creative Commons Attribution-ShareAlike (CC BY-SA) license.",
        ProductUrlTemplate = $"{_baseUrl.TrimEnd('/')}/product/{{barcode}}"
    };

    public OpenFoodFactsPlugin(
        IHttpClientFactory httpClientFactory,
        IServiceScopeFactory scopeFactory,
        IPlatformInfo platform,
        ILogger<OpenFoodFactsPlugin> logger)
    {
        _httpClient = httpClientFactory.CreateClient();
        _scopeFactory = scopeFactory;
        _platform = platform;
        _logger = logger;
    }

    public Task InitAsync(JsonElement? pluginConfig, CancellationToken ct = default)
    {
        // A reload starts from no contact, so a setting that's been removed stops being sent.
        _contactConfigured = false;
        _configuredContact = null;

        if (pluginConfig.HasValue)
        {
            var config = pluginConfig.Value;

            if (config.TryGetProperty("baseUrl", out var baseUrl))
            {
                _baseUrl = baseUrl.GetString() ?? _baseUrl;
            }

            if (config.TryGetProperty("searchUrl", out var searchUrl))
            {
                _searchUrl = searchUrl.GetString() ?? _searchUrl;
            }

            if (config.TryGetProperty("contactEmail", out var contactEmail)
                && contactEmail.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                _contactConfigured = true;
                _configuredContact = contactEmail.ValueKind == JsonValueKind.String
                    ? UsableEmail(contactEmail.GetString())
                    : null;
                if (_configuredContact == null)
                    _logger.LogWarning("Open Food Facts contactEmail is not a plain email address; sending the project URL instead");
            }
        }

        _logger.LogInformation("OpenFoodFacts plugin initialized with base URL {BaseUrl}, search URL {SearchUrl}",
            _baseUrl, _searchUrl);
        _isInitialized = true;
        return Task.CompletedTask;
    }

    public Task EnrichPipelineAsync(
        ProductLookupPipelineContext context,
        List<ProductLookupResult> lookupResults,
        CancellationToken ct = default)
    {
        int enrichedCount = 0;
        int addedCount = 0;

        foreach (var result in lookupResults)
        {
            // Try to find existing result to enrich by barcode
            var existingResult = result.Barcodes
                .Select(barcode => context.FindMatchingResult(barcode))
                .FirstOrDefault(r => r != null);

            if (existingResult != null)
            {
                // Enrich existing result with OpenFoodFacts data (first plugin wins via ??=)
                existingResult.ImageUrl ??= result.ImageUrl;
                existingResult.ThumbnailUrl ??= result.ThumbnailUrl;
                existingResult.BrandName ??= result.BrandName;
                existingResult.ProductUrl ??= result.ProductUrl;
                existingResult.Nutrition ??= result.Nutrition;
                existingResult.Ingredients ??= result.Ingredients;
                existingResult.ServingSizeDescription ??= result.ServingSizeDescription;
                existingResult.DataSources.TryAdd(result.DataSources.First().Key, result.DataSources.First().Value);

                // Merge attribution markdown
                if (!string.IsNullOrEmpty(result.AttributionMarkdown))
                {
                    existingResult.AttributionMarkdown = existingResult.AttributionMarkdown != null
                        ? existingResult.AttributionMarkdown + "\n\n" + result.AttributionMarkdown
                        : result.AttributionMarkdown;
                }

                // Merge additional data (Nutriscore, NOVA)
                if (result.AdditionalData != null)
                {
                    existingResult.AdditionalData ??= new Dictionary<string, object>();
                    foreach (var kvp in result.AdditionalData)
                    {
                        existingResult.AdditionalData.TryAdd(kvp.Key, kvp.Value);
                    }
                }

                enrichedCount++;
            }
            else
            {
                // Only add new results if we have room
                if (context.Results.Count < context.MaxResults)
                {
                    context.AddResult(result);
                    addedCount++;
                }
            }
        }

        _logger.LogDebug("OpenFoodFacts: enriched {Enriched} results, added {Added} new results",
            enrichedCount, addedCount);
        return Task.CompletedTask;
    }

    private async Task<OpenFoodFactsProduct?> GetProductByBarcodeAsync(Barcode barcode, CancellationToken ct)
    {
        try
        {
            var barcodeString = barcode.Data + barcode.CheckDigit.ToString();

            var url = $"{_baseUrl.TrimEnd('/')}/api/v2/product/{barcodeString}.json";
            var response = await GetJsonAsync<OpenFoodFactsProductResponse>(url, ct);

            if (response?.Status == 1 && response.Product != null)
            {
                return response.Product;
            }

            return null;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Failed to fetch product from OpenFoodFacts: {Barcode}", barcode);
            return null;
        }
    }

    private async Task<List<OpenFoodFactsProduct>?> SearchProductsAsync(string query, int maxResults, CancellationToken ct)
    {
        try
        {
            // Search-a-licious: the product API has no full-text search, and the legacy
            // /cgi/search.pl answers 503 past a few requests a minute (#312).
            // Nothing to search for once it's made plain: no request, rather than `q=` (all products).
            var terms = PlainTextQuery(query);
            if (terms.Length == 0) return [];

            var url = $"{_searchUrl.TrimEnd('/')}/search?q={Uri.EscapeDataString(terms)}&page_size={maxResults}"
                + $"&langs=en&boost_phrase=true&fields={SearchFields}";
            var response = await GetJsonAsync<OpenFoodFactsSearchResponse>(url, ct);

            return response?.Hits?.Select(hit => hit.ToProduct()).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            _logger.LogWarning(ex, "Failed to search OpenFoodFacts: {Query}", query);
            return null;
        }
    }

    private async Task<T?> GetJsonAsync<T>(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd($"{UserAgentProduct} ({await ContactAsync(ct) ?? FallbackContact})");
        using var response = await _httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(ct);
    }

    private async Task<string?> ContactAsync(CancellationToken ct)
    {
        if (_contactConfigured) return _configuredContact;
        // Only a single-household server has one administrator to name; the cloud names its
        // contact in its plugin settings.
        if (!(_platform.IsSelfHosted || _platform.IsHomeAssistant)) return null;

        var cached = _adminContact;
        if (cached != null && DateTime.UtcNow < cached.ReadUntil) return cached.Email;

        var email = await AdministratorEmailAsync(ct);
        _adminContact = new CachedContact(email, DateTime.UtcNow + (email != null ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(1)));
        return email;
    }

    private async Task<string?> AdministratorEmailAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            // The first active administrator: on a self-hosted server, whoever set it up.
            var email = await db.Users
                .IgnoreQueryFilters()
                .Where(u => u.IsActive && u.DeletionRequestedAt == null
                    && db.UserRoles.IgnoreQueryFilters().Any(r => r.UserId == u.Id && r.Role == Role.Admin))
                .OrderBy(u => u.CreatedAt)
                .Select(u => u.Email)
                .FirstOrDefaultAsync(ct);
            return UsableEmail(email);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The lookup still works without a contact; it falls back to the project's address.
            _logger.LogWarning(ex, "Could not read the administrator's email for the Open Food Facts User-Agent");
            return null;
        }
    }

    /// <summary>
    /// An address fit to sit in the User-Agent's comment: a plain email, with nothing that could
    /// close the comment or break the header.
    /// </summary>
    public static string? UsableEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        email = email.Trim();
        if (email.Any(c => c is '(' or ')' or '\\' || char.IsControl(c) || char.IsWhiteSpace(c) || c > '~')) return null;
        return MailAddress.TryCreate(email, out var address) && address.Address == email ? email : null;
    }

    /// <summary>
    /// What someone typed, as plain words for Search-a-licious, which reads its query as Lucene
    /// syntax: an unclosed quote, a colon, a bracket or a range like "> 5" would otherwise fail the
    /// search (400), and a bare AND, OR or NOT would be read as an operator.
    /// </summary>
    internal static string PlainTextQuery(string query)
    {
        var escaped = new StringBuilder(query.Length + 8);
        foreach (var c in query)
        {
            if ("+-&|!(){}[]^\"~*?:\\/<>=".Contains(c)) escaped.Append('\\');
            escaped.Append(c);
        }

        return string.Join(' ', escaped.ToString()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word is "AND" or "OR" or "NOT" ? word.ToLowerInvariant() : word));
    }

    private ProductLookupResult MapToLookupResult(OpenFoodFactsProduct product)
    {
        var name = product.ProductNameEn ?? product.ProductName ?? "Unknown Product";

        var thumbUrl = product.ImageFrontSmallUrl ?? product.ImageSmallUrl ?? product.ImageFrontThumbUrl;

        var imageUrl = product.ImageFrontUrl ?? product.ImageUrl;

        var result = new ProductLookupResult
        {
            DataSources = { { DisplayName, product.Code ?? string.Empty } },
            Name = name,
            BrandName = OpenFoodFactsBrands.Readable(product.Brands),
            Categories = product.CategoriesTags ?? new(),
            ThumbnailUrl = !string.IsNullOrEmpty(thumbUrl) ? new ResultImage { ImageUrl = thumbUrl, PluginId = DisplayName } : null,
            ImageUrl = !string.IsNullOrEmpty(imageUrl) ? new ResultImage { ImageUrl = imageUrl, PluginId = DisplayName } : null,
            Ingredients = product.IngredientsTextEn ?? product.IngredientsText,
            ServingSizeDescription = product.ServingSize,
            ProductUrl = !string.IsNullOrEmpty(product.Code)
                ? $"{_baseUrl.TrimEnd('/')}/product/{product.Code}"
                : null,
            Nutrition = MapNutrition(product),
            AdditionalData = new Dictionary<string, object>(),
            AttributionMarkdown = BuildAttributionMarkdown(product.Code)
        };

        Barcode? barcode = null;
        var hasBarcode = !string.IsNullOrEmpty(product.Code) && 
                         BarcodeParser.TryParse(product.Code, out barcode);
        if (hasBarcode && barcode is not null)
        {
            result.Barcodes = new List<Barcode> { barcode};
        }

        if (!string.IsNullOrEmpty(product.NutriscoreGrade))
        {
            result.AdditionalData["nutriscore_grade"] = product.NutriscoreGrade;
        }

        if (product.NovaGroup.HasValue)
        {
            result.AdditionalData["nova_group"] = product.NovaGroup.Value;
        }

        return result;
    }

    private static string? GetFirstCategory(List<string>? categoryTags)
    {
        if (categoryTags == null || categoryTags.Count == 0) return null;

        // Category tags are like "en:beverages", extract the readable part
        var firstTag = categoryTags.FirstOrDefault();
        if (firstTag == null) return null;

        var parts = firstTag.Split(':');
        if (parts.Length > 1)
        {
            return FormatCategoryName(parts[1]);
        }

        return FormatCategoryName(firstTag);
    }

    private static string FormatCategoryName(string category)
    {
        // Convert "plant-based-beverages" to "Plant Based Beverages"
        return string.Join(" ", category
            .Split('-')
            .Select(word => char.ToUpperInvariant(word[0]) + word.Substring(1)));
    }

    private string BuildAttributionMarkdown(string? barcode)
    {
        var sb = new StringBuilder();
        sb.Append($"Data from [{DisplayName}]({Attribution!.Url}) ({Attribution.LicenseText}).");
        if (!string.IsNullOrEmpty(barcode))
        {
            var productUrl = $"{_baseUrl.TrimEnd('/')}/product/{barcode}";
            sb.Append($" [View product]({productUrl})");
        }
        return sb.ToString();
    }

    private ProductLookupNutrition? MapNutrition(OpenFoodFactsProduct product)
    {
        var nutriments = product.Nutriments;
        if (nutriments == null) return null;

        // Prefer serving values, fall back to 100g values
        var nutrition = new ProductLookupNutrition
        {
            Source = PluginId,
            ExternalSourceId = product.Code,
            ServingSize = product.ServingQuantity,
            Calories = nutriments.EnergyKcalServing ?? nutriments.EnergyKcal100g,
            Protein = nutriments.ProteinsServing ?? nutriments.Proteins100g,
            TotalFat = nutriments.FatServing ?? nutriments.Fat100g,
            SaturatedFat = nutriments.SaturatedFatServing ?? nutriments.SaturatedFat100g,
            TotalCarbohydrates = nutriments.CarbohydratesServing ?? nutriments.Carbohydrates100g,
            TotalSugars = nutriments.SugarsServing ?? nutriments.Sugars100g,
            DietaryFiber = nutriments.FiberServing ?? nutriments.Fiber100g,
            Sodium = nutriments.SodiumServing ?? nutriments.Sodium100g
        };

        return nutrition;
    }

    public async Task<List<ProductLookupResult>> LookupAsync(Barcode barcode, int maxResults = 20, ProductLookupLocation? location = null, CancellationToken ct = default)
    {
        if (!IsAvailable)
        {
            _logger.LogWarning("OpenFoodFacts plugin is not available");
            return new List<ProductLookupResult>();
        }

        _logger.LogInformation("OpenFoodFacts plugin looking up: {barcode}", barcode.Data);

        var product = await GetProductByBarcodeAsync(barcode, ct);
        if (product == null)
        {
            _logger.LogDebug("No product found in OpenFoodFacts for barcode: {barcode}", barcode.Data);
            return new List<ProductLookupResult>();
        }

        return new List<ProductLookupResult> { MapToLookupResult(product) };
    }

    public async Task<List<ProductLookupResult>> LookupAsync(string searchTerm, int maxResults = 20, ProductLookupLocation? location = null, CancellationToken ct = default)
    {
        if (!IsAvailable)
        {
            _logger.LogWarning("OpenFoodFacts plugin is not available");
            return new List<ProductLookupResult>();
        }

        _logger.LogInformation("OpenFoodFacts plugin looking up: {searchTerm}", searchTerm);

        var products = await SearchProductsAsync(searchTerm, maxResults, ct);
        if (products == null || products.Count == 0)
        {
            _logger.LogDebug("No products found in OpenFoodFacts for query: {searchTerm}", searchTerm);
            return new List<ProductLookupResult>();
        }

        return products
            .Where(p => !string.IsNullOrEmpty(p.Code))
            .Select(MapToLookupResult)
            .ToList();
    }
}
