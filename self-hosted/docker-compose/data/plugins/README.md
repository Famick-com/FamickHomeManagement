# Home Management Plugins

This folder contains product lookup plugins for the Home Management application.

## Quick Start

1. Copy `config.example.json` to `config.json`
2. Add your API keys to `config.json`
3. Restart the application

```bash
cp config.example.json config.json
# Edit config.json with your API keys
```

> **Note:** `config.json` is gitignored to prevent committing API keys.

## Plugin Configuration

Plugins are configured in `config.json`. Each plugin entry has the following properties:

| Property | Type | Required | Description |
|----------|------|----------|-------------|
| `id` | string | Yes | Unique plugin identifier |
| `enabled` | boolean | Yes | Whether the plugin is active |
| `builtin` | boolean | Yes | `true` for built-in plugins, `false` for external DLLs |
| `assembly` | string | No | Path to DLL (relative to plugins folder, required for external plugins) |
| `displayName` | string | Yes | Human-readable plugin name |
| `config` | object | No | Plugin-specific configuration |

## Built-in Plugins

### USDA FoodData Central (`usda`)

Searches the USDA FoodData Central database for food products and nutrition information.

**Configuration:**
```json
{
  "apiKey": "YOUR_API_KEY",
  "baseUrl": "https://api.nal.usda.gov/fdc/v1/",
  "defaultMaxResults": 20
}
```

To get an API key, register at: https://fdc.nal.usda.gov/api-key-signup.html

### Open Food Facts (`openfoodfacts`)

Looks up products by barcode and searches them by name in the
[Open Food Facts](https://world.openfoodfacts.org) database. No API key is needed.

**Configuration (all optional):**
```json
{
  "baseUrl": "https://world.openfoodfacts.org",
  "searchUrl": "https://search.openfoodfacts.org",
  "contactEmail": "you@example.com"
}
```

Open Food Facts asks every app to identify itself with a contact address, so it can reach the
person running a server before blocking its traffic. **Unless you set `contactEmail`, your server
sends its first administrator's email address to Open Food Facts with every request**, in the
`User-Agent` header. Set `contactEmail` to send a different address instead, such as a shared
mailbox. A `contactEmail` that isn't a plain address is ignored and the project's URL is sent
instead, never the administrator's.

## External Plugins

External plugins are DLL files dropped into `data/plugins/`. The loader supports two layouts depending on which field you set in `config.json`:

- **`type` field** — the loader parses the assembly name out of the type spec and looks for `<AssemblyName>.dll` directly in `data/plugins/`. Use this when you have a published plugin assembly. See [Kroger](#kroger-family-of-stores-kroger) below.
- **`assembly` field** — the loader loads the DLL from the explicit path you give (relative to `data/plugins/`). Use this when you want plugins isolated in their own subfolders. See [generic example](#generic-external-plugin) below.

### Kroger Family of Stores (`kroger`, `kroger-lookup`)

As of plugin v2.0.0 Kroger ships as **two** plugins that share a single Kroger Developer API app (the same Client ID / Secret). Enable either or both:

- **`kroger`** — `KrogerStoreIntegrationPlugin`: store integration — store-location search, price + availability, and cart.
- **`kroger-lookup`** — `KrogerProductLookupPlugin`: product lookup — product search + barcode resolution that feeds the product-lookup pipeline.

Both entries are already present in `config.example.json` with `enabled: false`. Source: [Famick-com/Plugin-Kroger](https://github.com/Famick-com/Plugin-Kroger) (private, Elastic License 2.0).

> Older configs referenced a single `KrogerStorePlugin` type. That class was split in v2.0.0 — replace it with the two entries below.

**Install:**

1. Obtain `Famick.HomeManagement.Plugin.Kroger.dll`:
   - **Public download (no account needed):** <https://famick.com/downloads/plugins/kroger/3.1.1/Famick.HomeManagement.Plugin.Kroger.dll>
   - Or, with access to the private repo: the [Plugin-Kroger releases](https://github.com/Famick-com/Plugin-Kroger/releases), or build from source.
2. Drop it directly into `data/plugins/` (not a subfolder — the `type`-field loader resolves it at the plugins root):

   ```bash
   cp Famick.HomeManagement.Plugin.Kroger.dll /path/to/data/plugins/
   ```

   One DLL backs both plugins — you do not download it twice.

3. Register an app at <https://developer.kroger.com/manage/apps> to get a Client ID and Client Secret. The `product.compact` scope is sufficient for price/availability and product lookups. To link a shopping cart as well, the app also needs:
   - the `cart.basic:write` scope, and
   - `https://<your-server>/settings/store-integrations/oauth-callback` registered as a redirect URI, where `<your-server>` is the address you open Home Management at. The Kroger sign-in for the cart returns there.
4. Edit `data/plugins/config.json` and update the Kroger entries — flip `enabled` to `true` on the plugin(s) you want and fill in the **same** credentials on each:

   ```json
   {
     "id": "kroger",
     "enabled": true,
     "builtin": false,
     "type": "Famick.HomeManagement.Plugin.Kroger.KrogerStoreIntegrationPlugin, Famick.HomeManagement.Plugin.Kroger",
     "displayName": "Kroger Family of Stores",
     "config": {
       "clientId": "<your-kroger-client-id>",
       "clientSecret": "<your-kroger-client-secret>"
     }
   },
   {
     "id": "kroger-lookup",
     "enabled": true,
     "builtin": false,
     "type": "Famick.HomeManagement.Plugin.Kroger.KrogerProductLookupPlugin, Famick.HomeManagement.Plugin.Kroger",
     "displayName": "Kroger Product Lookup",
     "config": {
       "clientId": "<your-kroger-client-id>",
       "clientSecret": "<your-kroger-client-secret>"
     }
   }
   ```

5. Restart the stack: `docker compose restart web`. The admin Plugins page should show the enabled Kroger plugin(s), with `clientSecret` masked as `***`.

**Recommended: keep the secret out of `config.json`.** Supply credentials via environment variables instead, per plugin id — `Plugins__kroger__clientSecret` / `Plugins__kroger__clientId` and `Plugins__kroger-lookup__clientSecret` / `Plugins__kroger-lookup__clientId`. The runtime merges environment-variable overrides into each plugin's config at startup.

### Generic external plugin

For your own plugins (or anything you'd rather keep isolated in a subfolder), use the `assembly` field:

1. Create a folder for your plugin: `external/myplugin/`
2. Place the plugin DLL: `external/myplugin/MyPlugin.dll`
3. Add an entry to `config.json`:

```json
{
  "id": "myplugin",
  "enabled": true,
  "builtin": false,
  "assembly": "external/myplugin/MyPlugin.dll",
  "displayName": "My Custom Plugin",
  "config": {
    "setting1": "value1"
  }
}
```

## Developing Plugins

To create a custom plugin, implement the `IProductLookupPlugin` interface.

### Pipeline Architecture

The plugin pipeline runs in two phases for optimal performance:

1. **Parallel Lookup** - All plugins fetch data from their external APIs concurrently via `LookupAsync`. Each plugin receives the search query and returns a list of `ProductLookupResult`. Plugins must NOT access the pipeline context during this phase.

2. **Sequential Enrichment** - After all lookups complete, each plugin's `EnrichPipelineAsync` is called in config.json order. This phase merges lookup results into the shared pipeline context using the "first plugin wins" pattern (`??=`).

### Interface

```csharp
public interface IProductLookupPlugin : IPlugin
{
    // Properties from IPlugin:
    // string PluginId { get; }
    // string DisplayName { get; }
    // string Version { get; }
    // bool IsAvailable { get; }
    // Task InitAsync(JsonElement? pluginConfig, CancellationToken ct = default);

    /// Fetch product data from the external source.
    /// Runs in parallel across all plugins.
    Task<List<ProductLookupResult>> LookupAsync(
        string query,
        ProductLookupSearchType searchType,
        int maxResults = 20,
        CancellationToken ct = default);

    /// Merge this plugin's lookup results into the shared pipeline context.
    /// Called sequentially in config.json order after all lookups complete.
    Task EnrichPipelineAsync(
        ProductLookupPipelineContext context,
        List<ProductLookupResult> lookupResults,
        CancellationToken ct = default);
}
```

### Quick Start Example

```csharp
public class MyNutritionPlugin : IProductLookupPlugin
{
    public string PluginId => "mynutrition";
    public string DisplayName => "My Nutrition API";
    public string Version => "1.0.0";
    public bool IsAvailable => true;

    public PluginAttribution? Attribution => new()
    {
        Url = "https://mynutritionapi.example.com",
        LicenseText = "CC BY 4.0"
    };

    public Task InitAsync(JsonElement? pluginConfig, CancellationToken ct = default)
        => Task.CompletedTask;

    public async Task<List<ProductLookupResult>> LookupAsync(
        string query, ProductLookupSearchType searchType,
        int maxResults = 20, CancellationToken ct = default)
    {
        // Call your external API here — this runs in parallel with other plugins
        var apiResults = await _httpClient.GetAsync($"/search?q={query}", ct);
        // Map API response to List<ProductLookupResult> and return
        // Set AttributionMarkdown on each result:
        // result.AttributionMarkdown = $"Data from [{DisplayName}]({Attribution!.Url}) ({Attribution.LicenseText}).";
        return mappedResults;
    }

    public Task EnrichPipelineAsync(
        ProductLookupPipelineContext context,
        List<ProductLookupResult> lookupResults,
        CancellationToken ct = default)
    {
        foreach (var result in lookupResults)
        {
            var existing = context.FindMatchingResult(barcode: result.Barcode);
            if (existing != null)
            {
                // Enrich existing result (first plugin wins via ??=)
                existing.Nutrition ??= result.Nutrition;
                existing.DataSources.TryAdd(DisplayName, result.Barcode ?? "");

                // Merge attribution markdown
                if (!string.IsNullOrEmpty(result.AttributionMarkdown))
                {
                    existing.AttributionMarkdown = existing.AttributionMarkdown != null
                        ? existing.AttributionMarkdown + "\n\n" + result.AttributionMarkdown
                        : result.AttributionMarkdown;
                }
            }
            else
            {
                context.AddResult(result);
            }
        }
        return Task.CompletedTask;
    }
}
```

### Plugin Requirements

1. Reference `Famick.HomeManagement.Core` to get the interface definition
2. Implement a parameterless constructor (DI is not available for external plugins)
3. Handle your own HTTP client creation and configuration
4. Return empty list from `LookupAsync` on errors (don't throw exceptions)
5. Do NOT access the pipeline context from `LookupAsync` - it runs in parallel

## Docker Mounting

To add external plugins via Docker:

```yaml
volumes:
  - ./my-plugins:/app/plugins/external:ro
```
