using Famick.HomeManagement.Core.DTOs.ProductLookup;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Plugin.Abstractions;
using Famick.HomeManagement.Plugin.Abstractions.ProductLookup;
using Famick.HomeManagement.Shared.Barcodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// Resolves scans of master catalog child barcodes to the household's copy of the generic product,
/// and creates the scanned product as a child of it. See <see cref="ICatalogChildProductService"/>.
/// </summary>
public class CatalogChildProductService : ICatalogChildProductService
{
    /// <summary>
    /// The most the lookup plugins may take to fill in a new child. It runs in the background, so this
    /// only bounds how long a slow plugin can keep the work alive.
    /// </summary>
    public static readonly TimeSpan LookupLimit = TimeSpan.FromSeconds(30);

    /// <summary>The longest name a product can have (products.Name).</summary>
    private const int MaxNameLength = 300;

    private readonly HomeManagementDbContext _context;
    private readonly IProductLookupService _lookupService;
    private readonly IProductSearchService _searchService;
    private readonly ICatalogChildEnrichmentRunner _enrichmentRunner;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<CatalogChildProductService> _logger;

    public CatalogChildProductService(
        HomeManagementDbContext context,
        IProductLookupService lookupService,
        IProductSearchService searchService,
        ICatalogChildEnrichmentRunner enrichmentRunner,
        ITenantProvider tenantProvider,
        ILogger<CatalogChildProductService> logger)
    {
        _context = context;
        _lookupService = lookupService;
        _searchService = searchService;
        _enrichmentRunner = enrichmentRunner;
        _tenantProvider = tenantProvider;
        _logger = logger;
    }

    public async Task<CatalogChildMatch?> FindAsync(string barcode, CancellationToken ct = default)
    {
        var scan = CatalogScan(barcode);
        if (scan == null)
            return null;

        // The household's own barcodes come first. Any match other than a catalog child barcode
        // copied onto a generic product means the household already knows this barcode.
        var householdMatches = await MatchHouseholdBarcodesAsync(scan, ct);
        if (householdMatches.Any(m => !m.IsCatalogChild))
            return null;

        var copied = householdMatches.FirstOrDefault();
        if (copied != null)
        {
            var parent = await _context.Products
                .Where(p => p.Id == copied.ProductId && p.ParentProductId == null)
                .Select(p => new { p.Id, p.Name, p.MasterProductId, MasterName = p.MasterProduct != null ? p.MasterProduct.Name : null })
                .FirstOrDefaultAsync(ct);

            if (parent?.MasterProductId != null)
                return new CatalogChildMatch(barcode, parent.MasterProductId.Value, parent.MasterName ?? parent.Name,
                    copied.Note, parent.Id);

            // A copied child barcode whose product lost its catalog link is just one of its barcodes.
            return null;
        }

        var catalogMatch = await MatchCatalogChildBarcodeAsync(scan, ct);
        if (catalogMatch == null)
            return null;

        // The household's copy of the generic product: the oldest active one that can take children.
        var parentId = await _context.Products
            .Where(p => p.MasterProductId == catalogMatch.MasterProductId && p.IsActive && p.ParentProductId == null)
            .OrderBy(p => p.CreatedAt)
            .Select(p => (Guid?)p.Id)
            .FirstOrDefaultAsync(ct);

        return catalogMatch with { Barcode = barcode, ParentProductId = parentId };
    }

    public async Task<Product> CreateChildAsync(
        Guid parentProductId,
        string barcode,
        string? label,
        Guid? childProductId = null,
        ProductLookupLocation? location = null,
        CancellationToken ct = default)
    {
        var scan = CatalogScan(barcode)
            ?? throw new DomainException($"'{barcode}' is not a product barcode");

        // A scan that got here first already created the child.
        var owner = await FindHouseholdOwnerAsync(scan, ct);
        if (owner != null)
            return owner;

        var parent = await _context.Products.FirstOrDefaultAsync(p => p.Id == parentProductId, ct)
            ?? throw new EntityNotFoundException(nameof(Product), parentProductId);
        await ProductHierarchy.EnsureValidParentAsync(_context, null, parent.Id, ct);

        var name = string.IsNullOrWhiteSpace(label)
            ? WithBarcode(parent.Name, barcode)
            : await UniqueNameAsync(label.Trim(), null, barcode, ct);

        // The catalog's label for the barcode is curated, so the lookup fills in the rest but keeps it.
        // Any other label (a pending child's made-up name, say) gives way to the lookup's name.
        var catalogLabel = (await MatchCatalogChildBarcodeAsync(scan, ct))?.Label?.Trim();
        var keepName = !string.IsNullOrEmpty(catalogLabel) && label?.Trim() == catalogLabel;

        // The child is stocked and bought like its parent until someone says otherwise.
        var child = new Product
        {
            Id = childProductId ?? Guid.NewGuid(),
            Name = name,
            ParentProductId = parent.Id,
            LocationId = parent.LocationId,
            QuantityUnitIdPurchase = parent.QuantityUnitIdPurchase,
            QuantityUnitIdStock = parent.QuantityUnitIdStock,
            QuantityUnitFactorPurchaseToStock = parent.QuantityUnitFactorPurchaseToStock,
            TracksBestBeforeDate = parent.TracksBestBeforeDate,
            DefaultBestBeforeDays = parent.DefaultBestBeforeDays,
            ExpiryWarningDays = parent.ExpiryWarningDays,
            ProductGroupId = parent.ProductGroupId,
            SaleType = parent.SaleType,
            IsActive = true
        };
        _context.Products.Add(child);

        // A child barcode copied onto the parent moves to the child; otherwise the scan is attached.
        var copied = (await _context.ProductBarcodes
                .Where(pb => pb.ProductId == parent.Id && pb.IsCatalogChild)
                .ToListAsync(ct))
            .Where(pb => scan.Matches(pb.Barcode))
            .ToList();

        ProductBarcode? added = null;
        if (copied.Count > 0)
        {
            foreach (var row in copied)
            {
                row.ProductId = child.Id;
                row.IsCatalogChild = false;
            }
        }
        else
        {
            added = new ProductBarcode
            {
                Id = Guid.NewGuid(),
                ProductId = child.Id,
                Barcode = barcode,
                Note = label
            };
            _context.ProductBarcodes.Add(added);
        }

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            // Two scans of the same barcode raced. An added barcode is unique per household, and a copied
            // one can only be claimed while it is still marked a catalog child barcode (a concurrency
            // token), so the second save fails and nothing of it is kept.
            _context.Entry(child).State = EntityState.Detached;
            if (added != null)
                _context.Entry(added).State = EntityState.Detached;
            foreach (var row in copied)
                await _context.Entry(row).ReloadAsync(ct);

            owner = await FindHouseholdOwnerAsync(scan, ct);
            if (owner == null)
                throw;

            _logger.LogInformation(ex, "Barcode {Barcode} was claimed by product {ProductId} meanwhile", barcode, owner.Id);
            return owner;
        }

        _searchService.InvalidateCache();
        _logger.LogInformation("Created child product {ProductId} '{Name}' under {ParentId} for barcode {Barcode}",
            child.Id, child.Name, parent.Id, barcode);

        if (_tenantProvider.TenantId is { } tenantId)
            _enrichmentRunner.Start(tenantId, child.Id, barcode, child.Name, location, keepName);

        return child;
    }

    public async Task EnrichAsync(
        Guid productId,
        string barcode,
        string provisionalName,
        ProductLookupLocation? location = null,
        bool keepName = false,
        CancellationToken ct = default)
    {
        List<ProductLookupResult> results;
        try
        {
            // Cancelled at the limit, and not waited on past it: a plugin that ignores cancellation
            // must not keep this scope alive.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(LookupLimit);
            results = await _lookupService
                .SearchAsync(barcode, 5, ProductSearchMode.ExternalSourcesOnly, location, limit.Token)
                .WaitAsync(LookupLimit, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Lookup for barcode {Barcode} failed; product {ProductId} keeps its name", barcode, productId);
            return;
        }

        var best = PickResult(results, barcode);
        if (best == null)
        {
            _logger.LogInformation("No lookup plugin knows barcode {Barcode}; product {ProductId} keeps its name", barcode, productId);
            return;
        }

        // The name is settled first, so as little as possible happens between checking that the product
        // still has its provisional name and saving over it.
        var name = keepName || string.IsNullOrWhiteSpace(best.Name)
            ? null
            : await UniqueNameAsync(best.Name.Trim(), productId, barcode, ct);

        var product = await _context.Products.FirstOrDefaultAsync(p => p.Id == productId, ct);
        if (product == null || product.Name != provisionalName)
            return;

        if (name != null)
            product.Name = name;
        if (!string.IsNullOrWhiteSpace(best.BrandName))
            product.Brand = best.BrandName.Trim();
        if (string.IsNullOrWhiteSpace(product.Description) && !string.IsNullOrWhiteSpace(best.Description))
            product.Description = best.Description.Trim();
        await _context.SaveChangesAsync(ct);

        // Nutrition, image, attribution and the plugin's own form of the barcode.
        try
        {
            await _lookupService.ApplyLookupResultAsync(productId, best, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not apply lookup details to product {ProductId}", productId);
        }

        _searchService.InvalidateCache();
    }

    /// <summary>
    /// The pipeline's top result, preferring one that carries the scanned barcode: a barcode search
    /// can still bring back near matches.
    /// </summary>
    public static ProductLookupResult? PickResult(IReadOnlyList<ProductLookupResult> results, string barcode)
    {
        if (results.Count == 0)
            return null;

        var scan = CatalogScan(barcode);
        return results.FirstOrDefault(r => scan != null && r.Barcodes.Any(b => scan.Matches(b.Data)))
            ?? results[0];
    }

    /// <summary>
    /// A name no other active product has, falling back to one qualified by the barcode. Either fits the
    /// name column.
    /// </summary>
    private async Task<string> UniqueNameAsync(string name, Guid? productId, string barcode, CancellationToken ct)
    {
        name = Truncate(name, MaxNameLength);
        var taken = await _context.Products
            .AnyAsync(p => p.IsActive && p.Id != productId && p.Name == name, ct);
        return taken && !name.Contains(barcode) ? WithBarcode(name, barcode) : name;
    }

    /// <summary>"{name} ({barcode})", shortening the name so the whole fits the name column.</summary>
    private static string WithBarcode(string name, string barcode)
    {
        var suffix = $" ({barcode})";
        return Truncate(name, MaxNameLength - suffix.Length) + suffix;
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length].TrimEnd();

    public async Task<bool> IsHouseholdBarcodeAsync(string barcode, CancellationToken ct = default)
    {
        var scan = CatalogScan(barcode);
        return scan == null
            ? await _context.ProductBarcodes.AnyAsync(pb => pb.Barcode == barcode.Trim(), ct)
            : (await MatchHouseholdBarcodesAsync(scan, ct)).Count > 0;
    }

    private async Task<Product?> FindHouseholdOwnerAsync(ScannedBarcode scan, CancellationToken ct)
    {
        var ownerId = (await MatchHouseholdBarcodesAsync(scan, ct))
            .Where(m => !m.IsCatalogChild)
            .Select(m => (Guid?)m.ProductId)
            .FirstOrDefault();

        return ownerId == null ? null : await _context.Products.FirstOrDefaultAsync(p => p.Id == ownerId, ct);
    }

    private sealed record HouseholdBarcode(Guid ProductId, string Barcode, bool IsCatalogChild, string? Note);

    /// <summary>
    /// The household's barcode rows for the scan, as products/by-barcode matches them: the scan as read
    /// or its parsed core, then any row that is the same barcode in another form.
    /// </summary>
    private async Task<List<HouseholdBarcode>> MatchHouseholdBarcodesAsync(ScannedBarcode scan, CancellationToken ct) =>
        (await _context.MatchProductBarcodesAsync(scan, ct))
            .Select(m => new HouseholdBarcode(m.ProductId, m.Barcode, m.IsCatalogChild, m.Note))
            .ToList();

    private async Task<CatalogChildMatch?> MatchCatalogChildBarcodeAsync(ScannedBarcode scan, CancellationToken ct)
    {
        var childBarcodes = _context.MasterProductBarcodes.Where(b => b.IsChildCandidate);
        var variants = scan.Variants.ToList();
        var rows = await childBarcodes
            .Where(b => variants.Contains(b.Barcode))
            .Select(b => new { b.Barcode, b.MasterProductId, MasterName = b.MasterProduct.Name, b.Note })
            .ToListAsync(ct);
        if (rows.Count == 0 && scan.HasEquivalentForms)
        {
            var coreData = scan.CoreData;
            rows = await childBarcodes
                .Where(b => b.Barcode.Contains(coreData))
                .Select(b => new { b.Barcode, b.MasterProductId, MasterName = b.MasterProduct.Name, b.Note })
                .ToListAsync(ct);
        }

        var row = rows.FirstOrDefault(r => scan.Matches(r.Barcode));
        return row == null ? null : new CatalogChildMatch(row.Barcode, row.MasterProductId, row.MasterName, row.Note, null);
    }

    /// <summary>
    /// The scan, for catalog purposes. Weight- and price-embedded barcodes and produce PLUs never name a
    /// catalog child, so they give none.
    /// </summary>
    private static ScannedBarcode? CatalogScan(string? barcode)
    {
        var raw = barcode?.Trim();
        return string.IsNullOrEmpty(raw)
            || WeightBarcodeParser.IsType2Barcode(raw)
            || WeightBarcodeParser.IsProducePlu(raw)
            ? null
            : ScannedBarcode.From(raw);
    }
}
