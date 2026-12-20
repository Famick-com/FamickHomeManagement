using System.Globalization;
using System.Text;
using System.Text.Json;
using Famick.HomeManagement.Core.DTOs.Common;
using Famick.HomeManagement.Core.DTOs.Products;
using Famick.HomeManagement.Core.Mapping;
using Famick.HomeManagement.Core.DTOs.TodoItems;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Interfaces.Plugins;
using Famick.HomeManagement.Core.Validators.Common;
using Famick.HomeManagement.Plugin.Abstractions;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Shared.Barcodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

public class ProductsService : IProductsService
{
    private readonly HomeManagementDbContext _context;
    private readonly IFileStorageService _fileStorage;
    private readonly IFileUrlService _fileUrlService;
    private readonly IOutboundHttpFetcher _fetcher;
    private readonly IMasterProductImageResolver _imageResolver;
    private readonly IProductSearchService _searchService;
    private readonly ICatalogChildProductService _catalogChildren;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<ProductsService> _logger;

    /// <summary>Largest image <see cref="AddImageFromUrlAsync"/> will download.</summary>
    public const long MaxImageFromUrlBytes = 5 * 1024 * 1024;

    public ProductsService(
        HomeManagementDbContext context,
        IFileStorageService fileStorage,
        IFileUrlService fileUrlService,
        IOutboundHttpFetcher fetcher,
        IMasterProductImageResolver imageResolver,
        IProductSearchService searchService,
        ICatalogChildProductService catalogChildren,
        ITenantProvider tenantProvider,
        ILogger<ProductsService> logger)
    {
        _logger = logger;
        _context = context;
        _fileStorage = fileStorage;
        _fileUrlService = fileUrlService;
        _fetcher = fetcher;
        _imageResolver = imageResolver;
        _searchService = searchService;
        _catalogChildren = catalogChildren;
        _tenantProvider = tenantProvider;
    }

    public async Task<ProductDto> CreateAsync(CreateProductRequest request, CancellationToken cancellationToken = default)
    {
        // Check for duplicate name among active products only
        // Inactive products don't block new product creation with the same name
        var exists = await _context.Products
            .AnyAsync(p => p.Name == request.Name && p.IsActive, cancellationToken);
        if (exists)
        {
            throw new DuplicateEntityException(nameof(Product), "Name", request.Name);
        }

        // Validate foreign keys
        await ValidateForeignKeysAsync(
            request.LocationId,
            request.QuantityUnitIdPurchase,
            request.QuantityUnitIdStock,
            request.ProductGroupId,
            request.ShoppingLocationId,
            cancellationToken);

        var product = ProductMapper.FromCreateRequest(request);
        product.Id = Guid.NewGuid();

        // A child keeps its stock in its parent's stock unit; a new product holds no stock to reinterpret.
        if (request.ParentProductId is { } parentId)
        {
            await ProductHierarchy.EnsureValidParentAsync(_context, null, parentId, cancellationToken);
            product.QuantityUnitIdStock = await GetStockUnitIdAsync(parentId, cancellationToken);
        }

        _context.Products.Add(product);
        await _context.SaveChangesAsync(cancellationToken);
        _searchService.InvalidateCache();

        return await GetByIdAsync(product.Id, cancellationToken)
            ?? throw new InvalidOperationException("Failed to retrieve created product");
    }

    public async Task<ProductDto?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var product = await _context.Products
            .Include(p => p.Location)
            .Include(p => p.QuantityUnitPurchase)
            .Include(p => p.QuantityUnitStock)
            .Include(p => p.ProductGroup)
            .Include(p => p.ShoppingLocation)
            .Include(p => p.ParentProduct)
            .Include(p => p.ChildProducts)
            .Include(p => p.MasterProduct)
                .ThenInclude(mp => mp!.Images)
            .Include(p => p.Barcodes)
            .Include(p => p.Images.OrderBy(i => i.SortOrder))
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (product == null) return null;

        var dto = ProductMapper.ToDto(product);

        // Set computed URLs for images with access tokens
        SetImageUrls(dto.Images, product.Images.ToList(), product.Id);

        // Set master product image URL as fallback when tenant product has no images
        if (dto.Images.Count == 0 && product.MasterProduct != null)
        {
            var mp = product.MasterProduct;
            var primaryImage = mp.Images?.FirstOrDefault(i => i.IsPrimary);
            dto.MasterProductImageUrl = _imageResolver.GetImageUrl(
                mp.ImageSlug,
                primaryImage != null,
                mp.Id,
                primaryImage?.Id);
        }

        return dto;
    }

    public async Task<List<ProductDto>> ListAsync(ProductFilterRequest? filter = null, CancellationToken cancellationToken = default)
    {
        var query = await _searchService.BuildProductQueryAsync(filter, cancellationToken);

        var products = await query.ToListAsync(cancellationToken);
        var dtos = products.Select(ProductMapper.ToDto).ToList();

        var stockByProduct = await GetStockByProductAndLocationAsync(cancellationToken);
        EnrichProductDtos(dtos, products, stockByProduct);

        // A generic-first search, as a recipe ingredient's, also offers the catalog's products: after
        // the household's generic ones, so those are still picked first. Only when nothing else is asked
        // of the list that a catalog product, which isn't the household's, couldn't answer.
        if (filter is { GenericFirst: true, IsActive: not false, LocationId: null, ProductGroupId: null,
                ShoppingLocationId: null, LowStock: not true }
            && !string.IsNullOrWhiteSpace(filter.SearchTerm))
        {
            var catalog = await _searchService.SearchCatalogAsync(filter.SearchTerm, CatalogResultsInSearch, cancellationToken) ?? [];
            dtos = dtos.Where(d => d.IsGeneric)
                .Concat(catalog.Where(c => c.IsGeneric))
                .Concat(dtos.Where(d => !d.IsGeneric))
                .Concat(catalog.Where(c => !c.IsGeneric))
                .ToList();
        }

        return dtos;
    }

    /// <summary>The most catalog products a generic-first search adds to the household's.</summary>
    public const int CatalogResultsInSearch = 10;

    public async Task<PagedResult<ProductDto>> ListPagedAsync(ProductFilterRequest filter, CancellationToken cancellationToken = default)
    {
        var page = QueryLimits.Page(filter.Page);
        var pageSize = QueryLimits.PageSize(filter.PageSize, 25);

        var query = await _searchService.BuildProductQueryAsync(filter, cancellationToken);

        var totalCount = await query.CountAsync(cancellationToken);

        var products = await query
            .Skip(QueryLimits.Skip(page, pageSize))
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var dtos = products.Select(ProductMapper.ToDto).ToList();

        var productIds = products.Select(p => p.Id).ToHashSet();
        var stockByProduct = await GetStockByProductAndLocationAsync(productIds, cancellationToken);
        EnrichProductDtos(dtos, products, stockByProduct);

        return new PagedResult<ProductDto>
        {
            Items = dtos,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }



    private void EnrichProductDtos(List<ProductDto> dtos, List<Product> products, Dictionary<Guid, List<ProductStockLocationDto>> stockByProduct)
    {
        var productLookup = products.ToDictionary(p => p.Id);

        foreach (var dto in dtos)
        {
            if (productLookup.TryGetValue(dto.Id, out var product))
            {
                if (dto.Images != null)
                {
                    SetImageUrls(dto.Images, product.Images.ToList(), dto.Id);
                }

                // Set master product image URL as fallback when tenant product has no images
                if ((dto.Images == null || dto.Images.Count == 0) && product.MasterProduct != null)
                {
                    var mp = product.MasterProduct;
                    var primaryImage = mp.Images?.FirstOrDefault(i => i.IsPrimary);
                    dto.MasterProductImageUrl = _imageResolver.GetImageUrl(
                        mp.ImageSlug,
                        primaryImage != null,
                        mp.Id,
                        primaryImage?.Id);
                }
            }

            if (stockByProduct.TryGetValue(dto.Id, out var stockLocations))
            {
                dto.StockByLocation = stockLocations;
                dto.TotalStockAmount = stockLocations.Sum(s => s.Amount);
            }
        }
    }

    private Task<Dictionary<Guid, List<ProductStockLocationDto>>> GetStockByProductAndLocationAsync(CancellationToken cancellationToken)
    {
        return GetStockByProductAndLocationAsync(null, cancellationToken);
    }

    private async Task<Dictionary<Guid, List<ProductStockLocationDto>>> GetStockByProductAndLocationAsync(IReadOnlyCollection<Guid>? productIds, CancellationToken cancellationToken)
    {
        var stockQuery = _context.Stock
            .Include(s => s.Location)
            .AsQueryable();

        if (productIds != null)
        {
            stockQuery = stockQuery.Where(s => productIds.Contains(s.ProductId));
        }

        var stockData = await stockQuery
            .GroupBy(s => new { s.ProductId, s.LocationId, LocationName = s.Location != null ? s.Location.Name : "Unknown" })
            .Select(g => new
            {
                g.Key.ProductId,
                g.Key.LocationId,
                g.Key.LocationName,
                Amount = g.Sum(s => s.Amount),
                EntryCount = g.Count()
            })
            .ToListAsync(cancellationToken);

        return stockData
            .GroupBy(s => s.ProductId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(s => new ProductStockLocationDto
                {
                    LocationId = s.LocationId ?? Guid.Empty,
                    LocationName = s.LocationName,
                    Amount = s.Amount,
                    EntryCount = s.EntryCount
                }).ToList()
            );
    }

    public async Task<ProductDto> UpdateAsync(Guid id, UpdateProductRequest request, CancellationToken cancellationToken = default)
    {
        var product = await _context.Products
            .Include(p => p.MasterProduct)
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (product == null)
        {
            throw new EntityNotFoundException(nameof(Product), id);
        }

        // Check for duplicate name among active products (excluding current product)
        // Inactive products don't block renaming to that name
        var duplicateExists = await _context.Products
            .AnyAsync(p => p.Name == request.Name && p.Id != id && p.IsActive, cancellationToken);
        if (duplicateExists)
        {
            throw new DuplicateEntityException(nameof(Product), "Name", request.Name);
        }

        // Validate foreign keys
        await ValidateForeignKeysAsync(
            request.LocationId,
            request.QuantityUnitIdPurchase,
            request.QuantityUnitIdStock,
            request.ProductGroupId,
            request.ShoppingLocationId,
            cancellationToken);

        if (request.ParentProductId is { } newParentId && newParentId != product.ParentProductId)
        {
            await ProductHierarchy.EnsureValidParentAsync(_context, product.Id, newParentId, cancellationToken);
        }

        var stockUnitId = await ResolveStockUnitIdAsync(product, request, cancellationToken);
        var stockUnitChanged = stockUnitId != product.QuantityUnitIdStock;

        product.Name = request.Name;
        product.Description = request.Description;
        product.LocationId = request.LocationId;
        product.QuantityUnitIdPurchase = request.QuantityUnitIdPurchase;
        product.QuantityUnitIdStock = stockUnitId;
        product.QuantityUnitFactorPurchaseToStock = request.QuantityUnitFactorPurchaseToStock;
        product.MinStockAmount = request.MinStockAmount;
        product.DefaultBestBeforeDays = request.DefaultBestBeforeDays;
        product.TracksBestBeforeDate = request.TracksBestBeforeDate;
        product.IsActive = request.IsActive;
        product.ExpiryWarningDays = request.ExpiryWarningDays;
        product.ServingSize = request.ServingSize;
        product.ServingUnit = request.ServingUnit;
        product.ServingsPerContainer = request.ServingsPerContainer;
        product.ProductGroupId = request.ProductGroupId;
        product.ShoppingLocationId = request.ShoppingLocationId;
        product.ParentProductId = request.ParentProductId;
        product.Brand = request.Brand;
        product.SaleType = request.SaleType;

        // Track overridden fields when linked to a master product
        if (product.MasterProductId.HasValue && product.MasterProduct != null)
        {
            product.OverriddenFields = BuildOverriddenFields(product, product.MasterProduct);
        }

        // Children keep their stock in this product's stock unit, so they follow it. One that holds stock
        // keeps its unit, as its amounts would otherwise change meaning; it is flagged on its product page.
        if (stockUnitChanged)
        {
            var children = await _context.Products
                .Where(p => p.ParentProductId == id && !_context.Stock.Any(s => s.ProductId == p.Id))
                .ToListAsync(cancellationToken);
            foreach (var child in children)
            {
                child.QuantityUnitIdStock = stockUnitId;
            }
        }

        await _context.SaveChangesAsync(cancellationToken);
        _searchService.InvalidateCache();

        return await GetByIdAsync(id, cancellationToken)
            ?? throw new InvalidOperationException("Failed to retrieve updated product");
    }

    /// <summary>
    /// The stock unit an update leaves a product with. Without a parent it is the one asked for. With one
    /// it is the parent's, since a child's stock is added to its parent's; but a product already holding
    /// stock keeps its current unit unless the parent's is asked for explicitly, so its amounts never
    /// change meaning behind someone's back. That leaves it flagged as differing from its parent.
    /// </summary>
    private async Task<Guid> ResolveStockUnitIdAsync(Product product, UpdateProductRequest request, CancellationToken cancellationToken)
    {
        if (request.ParentProductId is not { } parentId)
            return request.QuantityUnitIdStock;

        var parentStockUnitId = await GetStockUnitIdAsync(parentId, cancellationToken);
        if (request.QuantityUnitIdStock == parentStockUnitId)
            return parentStockUnitId;

        var holdsStock = await _context.Stock.AnyAsync(s => s.ProductId == product.Id, cancellationToken);
        return holdsStock ? product.QuantityUnitIdStock : parentStockUnitId;
    }

    private async Task<Guid> GetStockUnitIdAsync(Guid productId, CancellationToken cancellationToken) =>
        await _context.Products
            .Where(p => p.Id == productId)
            .Select(p => (Guid?)p.QuantityUnitIdStock)
            .FirstOrDefaultAsync(cancellationToken)
        ?? throw new EntityNotFoundException(nameof(Product), productId);

    /// <summary>
    /// Compares tenant product values against the linked master product to determine
    /// which shared fields the tenant has overridden. Fields matching master values
    /// are NOT considered overridden.
    /// </summary>
    private static string BuildOverriddenFields(Product product, MasterProduct master)
    {
        var overridden = new List<string>();

        if (!string.Equals(product.Name, master.Name, StringComparison.Ordinal))
            overridden.Add("Name");
        if (!string.Equals(product.Description ?? "", master.Description ?? "", StringComparison.Ordinal))
            overridden.Add("Description");
        if (product.DefaultBestBeforeDays != master.DefaultBestBeforeDays)
            overridden.Add("DefaultBestBeforeDays");
        if (product.TracksBestBeforeDate != master.TracksBestBeforeDate)
            overridden.Add("TracksBestBeforeDate");
        if (product.ServingSize != master.ServingSize)
            overridden.Add("ServingSize");
        if (!string.Equals(product.ServingUnit ?? "", master.ServingUnit ?? "", StringComparison.Ordinal))
            overridden.Add("ServingUnit");
        if (product.ServingsPerContainer != master.ServingsPerContainer)
            overridden.Add("ServingsPerContainer");
        if (!string.Equals(product.DataSourceAttribution ?? "", master.DataSourceAttribution ?? "", StringComparison.Ordinal))
            overridden.Add("DataSourceAttribution");

        return JsonSerializer.Serialize(overridden);
    }

    public async Task<ProductDependenciesDto> GetDependenciesAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var product = await _context.Products.FindAsync(new object[] { id }, cancellationToken);
        if (product == null)
        {
            throw new EntityNotFoundException(nameof(Product), id);
        }

        var stockCount = await _context.Stock.CountAsync(s => s.ProductId == id, cancellationToken);
        var recipeCount = await _context.RecipePositions.CountAsync(rp => rp.ProductId == id, cancellationToken);

        var shoppingListItems = await _context.ShoppingListItems
            .Where(sli => sli.ProductId == id)
            .Select(sli => sli.ShoppingList.Name)
            .Distinct()
            .ToListAsync(cancellationToken);

        return new ProductDependenciesDto
        {
            StockEntryCount = stockCount,
            ShoppingListItemCount = shoppingListItems.Count > 0
                ? await _context.ShoppingListItems.CountAsync(sli => sli.ProductId == id, cancellationToken)
                : 0,
            RecipeCount = recipeCount,
            ShoppingListNames = shoppingListItems
        };
    }

    public async Task DeleteAsync(Guid id, bool force = false, CancellationToken cancellationToken = default)
    {
        var product = await _context.Products.FindAsync(new object[] { id }, cancellationToken);
        if (product == null)
        {
            throw new EntityNotFoundException(nameof(Product), id);
        }

        // Recipes always block deletion — cannot auto-remove recipe ingredients
        var usedInRecipes = await _context.RecipePositions.AnyAsync(rp => rp.ProductId == id, cancellationToken);
        if (usedInRecipes)
        {
            throw new BusinessRuleViolationException(
                "ProductInUse",
                $"Cannot delete product '{product.Name}' because it is used in recipes");
        }

        var hasStock = await _context.Stock.AnyAsync(s => s.ProductId == id, cancellationToken);
        var hasShoppingListItems = await _context.ShoppingListItems.AnyAsync(sli => sli.ProductId == id, cancellationToken);

        if ((hasStock || hasShoppingListItems) && !force)
        {
            throw new BusinessRuleViolationException(
                "ProductHasDependencies",
                $"Product '{product.Name}' has dependencies. Use force delete to remove stock entries and shopping list items.");
        }

        // Force delete: remove stock entries
        if (hasStock)
        {
            var stockEntries = await _context.Stock
                .Where(s => s.ProductId == id)
                .ToListAsync(cancellationToken);
            _context.Stock.RemoveRange(stockEntries);
        }

        // Force delete: remove shopping list items
        if (hasShoppingListItems)
        {
            var shoppingListItems = await _context.ShoppingListItems
                .Where(sli => sli.ProductId == id)
                .ToListAsync(cancellationToken);
            _context.ShoppingListItems.RemoveRange(shoppingListItems);
        }

        // Delete associated stock log records
        var stockLogs = await _context.StockLog
            .Where(sl => sl.ProductId == id)
            .ToListAsync(cancellationToken);
        if (stockLogs.Count > 0)
        {
            _context.StockLog.RemoveRange(stockLogs);
        }

        _context.Products.Remove(product);
        await _context.SaveChangesAsync(cancellationToken);
        _searchService.InvalidateCache();
    }

    // Barcode management
    public async Task<ProductBarcodeDto> AddBarcodeAsync(Guid productId, string barcode, string? note = null, CancellationToken cancellationToken = default)
    {
        var product = await _context.Products.FindAsync(new object[] { productId }, cancellationToken);
        if (product == null)
        {
            throw new EntityNotFoundException(nameof(Product), productId);
        }

        var trimmedBarcode = barcode.Trim();

        // Detect Type 2 (weight/price-embedded) barcodes and extract item number
        if (WeightBarcodeParser.IsType2Barcode(trimmedBarcode))
        {
            // Determine item number position from the product's shopping location, if available
            var itemNumberStart = 1; // US standard default
            if (product.ShoppingLocationId.HasValue)
            {
                var shoppingLocation = await _context.Set<ShoppingLocation>()
                    .FirstOrDefaultAsync(sl => sl.Id == product.ShoppingLocationId.Value, cancellationToken);
                if (shoppingLocation != null)
                    itemNumberStart = shoppingLocation.Type2ItemNumberStart;
            }

            var parsed = WeightBarcodeParser.ParseType2Barcode(trimmedBarcode, itemNumberStart);
            if (parsed != null)
            {
                // Check for duplicate
                var existingType2 = await _context.ProductBarcodes
                    .AnyAsync(pb => pb.Barcode == parsed.ItemNumber && pb.Type2Prefix != null, cancellationToken);
                if (existingType2)
                    throw new DuplicateEntityException(nameof(ProductBarcode), "Barcode", trimmedBarcode);

                var type2Barcode = new ProductBarcode
                {
                    Id = Guid.NewGuid(),
                    ProductId = productId,
                    Barcode = parsed.ItemNumber,
                    Type2Prefix = parsed.Prefix,
                    Note = note ?? $"Type 2 item number (prefix {parsed.Prefix})"
                };
                _context.ProductBarcodes.Add(type2Barcode);

                // Auto-set SaleType to Weight if currently Unit
                if (product.SaleType == ProductSaleType.Unit)
                {
                    product.SaleType = ProductSaleType.Weight;
                }

                await _context.SaveChangesAsync(cancellationToken);
                _searchService.InvalidateCache();
                return ProductMapper.ToBarcodeDto(type2Barcode);
            }
        }

        // Store the raw barcode (BarcodeParser normalizes on read, not on write)
        var barcodesToAdd = new List<string> { trimmedBarcode };

        // Filter out barcodes that already exist
        var existingBarcodes = await _context.ProductBarcodes
            .Where(pb => barcodesToAdd.Contains(pb.Barcode))
            .Select(pb => pb.Barcode)
            .ToListAsync(cancellationToken);

        var newBarcodes = barcodesToAdd.Where(b => !existingBarcodes.Contains(b)).ToList();

        if (newBarcodes.Count == 0)
        {
            throw new DuplicateEntityException(nameof(ProductBarcode), "Barcode", trimmedBarcode);
        }

        ProductBarcode? firstBarcode = null;
        foreach (var bc in newBarcodes)
        {
            var variantNote = note;
            var productBarcode = new ProductBarcode
            {
                Id = Guid.NewGuid(),
                ProductId = productId,
                Barcode = bc,
                Note = variantNote
            };
            _context.ProductBarcodes.Add(productBarcode);
            firstBarcode ??= productBarcode;

            // A bare produce PLU (4-5 digits) implies a by-weight product — flip the
            // sale type so subsequent scans/lookups treat it as weight-sold (mirrors the
            // Type 2 branch above).
            if (product.SaleType == ProductSaleType.Unit && WeightBarcodeParser.IsProducePlu(bc))
            {
                product.SaleType = ProductSaleType.Weight;
            }
        }

        await _context.SaveChangesAsync(cancellationToken);
        _searchService.InvalidateCache();

        return ProductMapper.ToBarcodeDto(firstBarcode!);
    }

    public async Task<ProductDto?> GetByBarcodeAsync(string barcode, bool createCatalogChild, CancellationToken cancellationToken = default)
    {
        // A master catalog child barcode: stock is about to be added against it, so the specific product
        // is created now, under the household's copy of the generic product (copied in first if need be).
        // Its details are filled in afterwards, so the scan doesn't wait on the lookup plugins.
        var match = createCatalogChild ? await _catalogChildren.FindAsync(barcode, cancellationToken) : null;
        if (match != null)
        {
            var parentId = match.ParentProductId
                ?? (await EnsureProductFromMasterAsync(match.MasterProductId, cancellationToken)).Id;
            await _catalogChildren.CreateChildAsync(parentId, barcode, match.Label, ct: cancellationToken);
        }

        return await _searchService.GetByBarcodeAsync(barcode, cancellationToken);
    }

    public async Task DeleteBarcodeAsync(Guid barcodeId, CancellationToken cancellationToken = default)
    {
        var barcode = await _context.ProductBarcodes.FindAsync(new object[] { barcodeId }, cancellationToken);
        if (barcode == null)
        {
            throw new EntityNotFoundException(nameof(ProductBarcode), barcodeId);
        }

        _context.ProductBarcodes.Remove(barcode);
        await _context.SaveChangesAsync(cancellationToken);
    }

    // Image management
    public async Task<ProductImageDto> AddImageAsync(
        Guid productId,
        Stream imageStream,
        string fileName,
        string contentType,
        long fileSize,
        CancellationToken cancellationToken = default)
    {
        var product = await _context.Products.FindAsync(new object[] { productId }, cancellationToken);
        if (product == null)
        {
            throw new EntityNotFoundException(nameof(Product), productId);
        }

        // Save file to storage
        var storedFileName = await _fileStorage.SaveProductImageAsync(productId, imageStream, fileName, cancellationToken);

        // Determine sort order (add at end)
        var maxSortOrder = await _context.ProductImages
            .Where(pi => pi.ProductId == productId)
            .MaxAsync(pi => (int?)pi.SortOrder, cancellationToken) ?? -1;

        // Check if this should be primary (first image)
        var isPrimary = !await _context.ProductImages
            .AnyAsync(pi => pi.ProductId == productId, cancellationToken);

        var productImage = new ProductImage
        {
            Id = Guid.NewGuid(),
            ProductId = productId,
            FileName = storedFileName,
            OriginalFileName = fileName,
            ContentType = contentType,
            FileSize = fileSize,
            SortOrder = maxSortOrder + 1,
            IsPrimary = isPrimary
        };

        _context.ProductImages.Add(productImage);
        await _context.SaveChangesAsync(cancellationToken);

        var dto = ProductMapper.ToImageDto(productImage);
        dto.Url = _fileUrlService.GetProductImageUrl(
            productId, productImage.Id, productImage.TenantId,
            null, null, productImage.FileName) ?? string.Empty;
        return dto;
    }

    public async Task<ProductImageDto?> AddImageFromUrlAsync(
        Guid productId,
        string imageUrl,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(imageUrl))
            return null;

        try
        {
            // Through the guarded fetcher (issue #108): internal addresses refused at
            // connect time, redirects re-checked, bounded in time and size.
            var fetched = await _fetcher.GetAsync(new Uri(imageUrl), MaxImageFromUrlBytes, cancellationToken: cancellationToken);

            // Trust the bytes, not the remote Content-Type or the URL's file name.
            var format = ImageSignature.Detect(fetched.Body);
            if (format == null)
            {
                _logger.LogWarning(
                    "Refused image from URL for product {ProductId}: not JPEG, PNG, GIF or WebP (claimed {ContentType})",
                    productId, fetched.ContentType);
                return null;
            }

            using var memoryStream = new MemoryStream(fetched.Body, writable: false);
            return await AddImageAsync(productId, memoryStream, $"product-image{format.Extension}",
                format.ContentType, fetched.Body.Length, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to add image from URL for product {ProductId}", productId);
            return null;
        }
    }

    public async Task<List<ProductImageDto>> GetImagesAsync(Guid productId, CancellationToken cancellationToken = default)
    {
        var images = await _context.ProductImages
            .Where(pi => pi.ProductId == productId)
            .OrderBy(pi => pi.SortOrder)
            .ToListAsync(cancellationToken);

        var dtos = images.Select(ProductMapper.ToImageDto).ToList();

        // Add URLs with access tokens
        SetImageUrls(dtos, images, productId);

        return dtos;
    }

    public async Task<ProductImageDto?> GetImageByIdAsync(Guid productId, Guid imageId, CancellationToken cancellationToken = default)
    {
        // Uses IgnoreQueryFilters since this is used for download endpoints where
        // access is validated via token or authenticated user context
        var image = await _context.ProductImages
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(pi => pi.ProductId == productId && pi.Id == imageId, cancellationToken);

        if (image == null) return null;

        var dto = ProductMapper.ToImageDto(image);
        dto.Url = _fileUrlService.GetProductImageUrl(
            productId, image.Id, image.TenantId,
            null, null, image.FileName) ?? string.Empty;
        return dto;
    }

    public async Task DeleteImageAsync(Guid imageId, CancellationToken cancellationToken = default)
    {
        var image = await _context.ProductImages.FindAsync(new object[] { imageId }, cancellationToken);
        if (image == null)
        {
            throw new EntityNotFoundException(nameof(ProductImage), imageId);
        }

        // Delete file from storage
        await _fileStorage.DeleteProductImageAsync(image.ProductId, image.FileName, cancellationToken);

        // If this was primary, make the next image primary
        if (image.IsPrimary)
        {
            var nextImage = await _context.ProductImages
                .Where(pi => pi.ProductId == image.ProductId && pi.Id != imageId)
                .OrderBy(pi => pi.SortOrder)
                .FirstOrDefaultAsync(cancellationToken);

            if (nextImage != null)
            {
                nextImage.IsPrimary = true;
            }
        }

        _context.ProductImages.Remove(image);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task SetPrimaryImageAsync(Guid imageId, CancellationToken cancellationToken = default)
    {
        var image = await _context.ProductImages.FindAsync(new object[] { imageId }, cancellationToken);
        if (image == null)
        {
            throw new EntityNotFoundException(nameof(ProductImage), imageId);
        }

        // Clear existing primary
        var existingPrimary = await _context.ProductImages
            .Where(pi => pi.ProductId == image.ProductId && pi.IsPrimary)
            .ToListAsync(cancellationToken);

        foreach (var existing in existingPrimary)
        {
            existing.IsPrimary = false;
        }

        // Set new primary
        image.IsPrimary = true;
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task ReorderImagesAsync(Guid productId, List<Guid> imageIds, CancellationToken cancellationToken = default)
    {
        var images = await _context.ProductImages
            .Where(pi => pi.ProductId == productId)
            .ToListAsync(cancellationToken);

        for (var i = 0; i < imageIds.Count; i++)
        {
            var image = images.FirstOrDefault(img => img.Id == imageIds[i]);
            if (image != null)
            {
                image.SortOrder = i;
            }
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    // Stock level indicators (Phase 2)
    public async Task<List<ProductStockLevelDto>> GetStockLevelsAsync(ProductFilterRequest? filter = null, CancellationToken cancellationToken = default)
    {
        // Only the household's products have stock; a generic-first list can carry the catalog's too.
        var products = (await ListAsync(filter, cancellationToken)).Where(p => !p.IsCatalogProduct).ToList();
        var stockLevels = await GetCurrentStockLevelsAsync(cancellationToken);

        var result = new List<ProductStockLevelDto>();

        foreach (var product in products)
        {
            var stockLevel = stockLevels.FirstOrDefault(s => s.ProductId == product.Id);
            var currentStock = stockLevel.ProductId != Guid.Empty ? stockLevel.CurrentStock : 0;

            var status = DetermineStockStatus(currentStock, product.MinStockAmount);

            result.Add(new ProductStockLevelDto
            {
                ProductId = product.Id,
                ProductName = product.Name,
                CurrentStock = currentStock,
                MinStockAmount = product.MinStockAmount,
                QuantityUnitName = product.QuantityUnitStockName,
                ProductGroupName = product.ProductGroupName,
                ShoppingLocationName = product.ShoppingLocationName,
                Status = status,
                DaysUntilEmpty = null  // Future: Calculate based on consumption patterns
            });
        }

        return result.OrderBy(r => r.Status).ThenBy(r => r.ProductName).ToList();
    }

    public async Task<List<ProductDto>> GetLowStockProductsAsync(CancellationToken cancellationToken = default)
    {
        var stockLevels = await GetCurrentStockLevelsAsync(cancellationToken);
        var lowStockProductIds = stockLevels
            .Where(s => s.CurrentStock < s.MinStockAmount && s.MinStockAmount > 0)
            .Select(s => s.ProductId)
            .ToHashSet();

        var products = await _context.Products
            .Include(p => p.Location)
            .Include(p => p.QuantityUnitPurchase)
            .Include(p => p.QuantityUnitStock)
            .Include(p => p.ProductGroup)
            .Include(p => p.ShoppingLocation)
            .Include(p => p.ParentProduct)
            .Include(p => p.ChildProducts)
            .Include(p => p.Barcodes)
            .Where(p => lowStockProductIds.Contains(p.Id))
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);

        return products.Select(ProductMapper.ToDto).ToList();
    }

    // Search enhancement (Phase 2)
    public Task<List<ProductDto>> SearchAsync(string searchTerm, CancellationToken cancellationToken = default)
        => _searchService.SearchAsync(searchTerm, cancellationToken);

    public Task<List<ProductAutocompleteDto>> AutocompleteAsync(string searchTerm, int maxResults = 10, CancellationToken cancellationToken = default)
        => _searchService.AutocompleteAsync(searchTerm, maxResults, cancellationToken);

    // Create product from external lookup data
    public async Task<ProductDto> CreateFromLookupAsync(CreateProductFromLookupRequest request, CancellationToken cancellationToken = default)
    {
        // The barcodes to look for, the one searched for first: it is the one in the household's hands.
        var candidates = new[] { request.OriginalSearchBarcode }
            .Concat(request.Barcodes.Select(b => b.Data))
            .Select(b => b?.Trim())
            .Where(b => !string.IsNullOrEmpty(b) && b.Length <= MaxBarcodeLength && !b.Any(char.IsControl))
            .Select(b => b!)
            .Distinct()
            .Take(MaxLookupBarcodes)
            .ToList();

        // A product the household already has under one of them, found as a scan of it would find it:
        // in any of its forms (a UPC-A and its EAN-13), a catalog child as its specific product, and a
        // barcode typed in by hand as it was typed.
        foreach (var barcode in candidates)
        {
            // Only a barcode a new product could keep may create a catalog child, which keeps it.
            var existing = await GetByBarcodeAsync(barcode, createCatalogChild: IsStorableBarcode(barcode), cancellationToken);
            if (existing != null)
            {
                _logger.LogInformation("Lookup product matched existing product {ProductId} by barcode", existing.Id);
                return await GetByIdAsync(existing.Id, cancellationToken) ?? existing;
            }
        }

        // The caller's location and units, else the household's defaults. A single unit given is used
        // for both purchase and stock. Checked before anything is saved, so a rejected request leaves
        // nothing behind, and the caller's own first, so one the household doesn't have is reported as
        // such whatever its defaults.
        if (request.LocationId is { } namedLocation
            && !await _context.Locations.AnyAsync(l => l.Id == namedLocation, cancellationToken))
            throw new EntityNotFoundException(nameof(Location), namedLocation);
        foreach (var namedUnit in new[] { request.QuantityUnitIdPurchase, request.QuantityUnitIdStock }.OfType<Guid>().Distinct())
        {
            if (!await _context.QuantityUnits.AnyAsync(u => u.Id == namedUnit, cancellationToken))
                throw new EntityNotFoundException(nameof(QuantityUnit), namedUnit);
        }

        var locationId = request.LocationId ?? (await DefaultLocationAsync(null, cancellationToken)).Id;
        var purchaseUnitId = request.QuantityUnitIdPurchase ?? request.QuantityUnitIdStock
            ?? (await DefaultQuantityUnitAsync(null, cancellationToken)).Id;
        var stockUnitId = request.QuantityUnitIdStock ?? purchaseUnitId;

        // A new product gets only the barcodes the app keeps: lookup data arrives unchecked.
        var barcodeStrings = candidates.Where(IsStorableBarcode).ToList();

        // Look up or create ProductGroup by category name
        Guid? productGroupId = null;
        if (UsableGroupName(request.Category) is { } groupName)
        {
            // Compared tidied, as groups made before names were tidied may hold a double space. A
            // household has a handful, so they're read rather than matched in the query.
            productGroupId = (await _context.ProductGroups.AsNoTracking()
                    .OrderBy(pg => pg.CreatedAt)
                    .Select(pg => new { pg.Id, pg.Name })
                    .ToListAsync(cancellationToken))
                .FirstOrDefault(pg => string.Equals(TidyGroupName(pg.Name), groupName, StringComparison.OrdinalIgnoreCase))?.Id;

            if (productGroupId == null)
            {
                var productGroup = new ProductGroup
                {
                    Id = Guid.NewGuid(),
                    Name = groupName
                };
                _context.ProductGroups.Add(productGroup);
                await _context.SaveChangesAsync(cancellationToken);
                productGroupId = productGroup.Id;
            }
        }

        // Build description with brand
        var description = request.Description;
        if (!string.IsNullOrWhiteSpace(request.Brand) && string.IsNullOrWhiteSpace(description))
        {
            description = request.Brand;
        }

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = request.Name,
            Description = description,
            LocationId = locationId,
            QuantityUnitIdPurchase = purchaseUnitId,
            QuantityUnitIdStock = stockUnitId,
            QuantityUnitFactorPurchaseToStock = 1.0m,
            IsActive = true,
            ProductGroupId = productGroupId,
            ShoppingLocationId = request.ShoppingLocationId
        };

        _context.Products.Add(product);
        await _context.SaveChangesAsync(cancellationToken);

        // Add barcodes
        if (barcodeStrings.Count > 0)
        {
            foreach (var barcodeString in barcodeStrings)
            {
                _context.ProductBarcodes.Add(new ProductBarcode
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.Id,
                    Barcode = barcodeString
                });
            }
            await _context.SaveChangesAsync(cancellationToken);
        }

        // Add image from URL if provided
        if (!string.IsNullOrWhiteSpace(request.ImageUrl))
        {
            await AddImageFromUrlAsync(product.Id, request.ImageUrl, cancellationToken);
        }

        // Add store metadata if shopping location and store info provided
        if (request.ShoppingLocationId.HasValue &&
            (!string.IsNullOrEmpty(request.Aisle) || !string.IsNullOrEmpty(request.Department) || request.Price.HasValue))
        {
            _context.ProductStoreMetadata.Add(new ProductStoreMetadata
            {
                Id = Guid.NewGuid(),
                ProductId = product.Id,
                ShoppingLocationId = request.ShoppingLocationId.Value,
                ExternalProductId = request.ExternalId,
                LastKnownPrice = request.Price,
                PriceUpdatedAt = request.Price.HasValue ? DateTime.UtcNow : null,
                Aisle = request.Aisle,
                Shelf = request.Shelf,
                Department = request.Department
            });
            await _context.SaveChangesAsync(cancellationToken);
        }

        // Create review TodoItem
        var sourceLabel = !string.IsNullOrWhiteSpace(request.SourceType) ? request.SourceType : "external lookup";
        _context.TodoItems.Add(new TodoItem
        {
            Id = Guid.NewGuid(),
            TaskType = TaskType.Product,
            DateEntered = DateTime.UtcNow,
            Reason = $"Review product: {request.Name} (added from {sourceLabel})",
            RelatedEntityId = product.Id,
            RelatedEntityType = "Product"
        });
        await _context.SaveChangesAsync(cancellationToken);
        _searchService.InvalidateCache();

        return await GetByIdAsync(product.Id, cancellationToken)
            ?? throw new InvalidOperationException("Failed to retrieve created product");
    }

    // ProductBarcodeConfiguration's column.
    private const int MaxBarcodeLength = 200;
    // A lookup result carries one to three; each costs a scan's search.
    private const int MaxLookupBarcodes = 10;
    // A category longer than this is a description, not a group.
    private const int MaxLookupGroupNameLength = 100;

    /// <summary>
    /// Whether a barcode from lookup data is one to keep on a new product: printable ASCII only. Spaces,
    /// line breaks, invisible or non-Latin characters are what a scanner never sends.
    /// </summary>
    private static bool IsStorableBarcode(string barcode) => barcode.All(c => c is > ' ' and <= '~');

    /// <summary>
    /// A lookup category as a product group name: control and invisible formatting characters dropped,
    /// whitespace runs made one space, trimmed. Null when nothing is left or it is too long to be a
    /// group's name.
    /// </summary>
    private static string? UsableGroupName(string? category)
    {
        var name = TidyGroupName(category);
        return name.Length is > 0 and <= MaxLookupGroupNameLength ? name : null;
    }

    private static string TidyGroupName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;
        // By whole characters, not UTF-16 units: a hidden character beyond the first 65,536 (a tag
        // character, say) is two units that each read as a surrogate. A broken pair reads as U+FFFD.
        var visible = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || !IsHidden(rune))
                visible.Append(rune.ToString());
        }
        return string.Join(' ', visible.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        static bool IsHidden(Rune rune) => rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) is
            UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned;
    }

    // Create product from free-text name
    public async Task<ProductDto> CreateFromFreeTextAsync(string name, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new DomainException("Product name is required");

        // Check for existing active product by exact name match
        var existingProduct = await _context.Products
            .FirstOrDefaultAsync(p => p.Name.ToLower() == name.ToLower().Trim() && p.IsActive, cancellationToken);

        if (existingProduct != null)
        {
            return await GetByIdAsync(existingProduct.Id, cancellationToken)
                ?? throw new InvalidOperationException("Failed to retrieve existing product");
        }

        var defaultLocation = await DefaultLocationAsync(null, cancellationToken);
        var defaultUnit = await DefaultQuantityUnitAsync(null, cancellationToken);

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = name.Trim(),
            LocationId = defaultLocation.Id,
            QuantityUnitIdPurchase = defaultUnit.Id,
            QuantityUnitIdStock = defaultUnit.Id,
            QuantityUnitFactorPurchaseToStock = 1.0m,
            IsActive = true
        };

        _context.Products.Add(product);
        await _context.SaveChangesAsync(cancellationToken);
        _searchService.InvalidateCache();

        return await GetByIdAsync(product.Id, cancellationToken)
            ?? throw new InvalidOperationException("Failed to retrieve created product");
    }

    // Private helper methods

    /// <summary>
    /// Sets URLs with access tokens for product images.
    /// Matches DTOs with entities to get TenantId for token generation.
    /// </summary>
    private void SetImageUrls(List<ProductImageDto> dtos, List<ProductImage> entities, Guid productId)
    {
        var entityLookup = entities.ToDictionary(e => e.Id);

        foreach (var dto in dtos)
        {
            if (!string.IsNullOrEmpty(dto.FileName) && entityLookup.TryGetValue(dto.Id, out var entity))
            {
                dto.Url = _fileUrlService.GetProductImageUrl(
                    productId, dto.Id, entity.TenantId,
                    null, null, dto.FileName) ?? string.Empty;
            }
        }
    }

    /// <summary>The unit a new product is counted in unless something says otherwise.</summary>
    private const string DefaultQuantityUnitName = "Piece";

    /// <summary>
    /// The location a new product is kept in when the caller names none: the active one called
    /// <paramref name="name"/>, else the first active one in the household's order. The same each time.
    /// </summary>
    private async Task<Location> DefaultLocationAsync(string? name, CancellationToken cancellationToken)
    {
        var active = _context.Locations
            .Where(l => l.IsActive)
            .OrderBy(l => l.SortOrder).ThenBy(l => l.Name).ThenBy(l => l.Id);
        return (name == null ? null : await active.FirstOrDefaultAsync(l => l.Name == name, cancellationToken))
            ?? await active.FirstOrDefaultAsync(cancellationToken)
            ?? throw new DomainException("No locations configured. Please create at least one location first.");
    }

    /// <summary>
    /// The unit a new product is bought and stocked in when the caller names none: the active one called
    /// <paramref name="hint"/>, else the active "Piece" unit, else the first active one by name. The same
    /// each time.
    /// </summary>
    private async Task<QuantityUnit> DefaultQuantityUnitAsync(string? hint, CancellationToken cancellationToken)
    {
        var active = _context.QuantityUnits
            .Where(u => u.IsActive)
            .OrderBy(u => u.Name).ThenBy(u => u.Id);
        return (hint == null ? null : await active.FirstOrDefaultAsync(u => u.Name == hint, cancellationToken))
            ?? await active.FirstOrDefaultAsync(u => u.Name == DefaultQuantityUnitName, cancellationToken)
            ?? await active.FirstOrDefaultAsync(cancellationToken)
            ?? throw new DomainException("No quantity units configured. Please create at least one quantity unit first.");
    }

    private async Task ValidateForeignKeysAsync(
        Guid locationId,
        Guid quantityUnitIdPurchase,
        Guid quantityUnitIdStock,
        Guid? productGroupId,
        Guid? shoppingLocationId,
        CancellationToken cancellationToken)
    {
        var locationExists = await _context.Locations.AnyAsync(l => l.Id == locationId, cancellationToken);
        if (!locationExists)
        {
            throw new EntityNotFoundException(nameof(Location), locationId);
        }

        var purchaseUnitExists = await _context.QuantityUnits.AnyAsync(qu => qu.Id == quantityUnitIdPurchase, cancellationToken);
        if (!purchaseUnitExists)
        {
            throw new EntityNotFoundException(nameof(QuantityUnit), quantityUnitIdPurchase);
        }

        var stockUnitExists = await _context.QuantityUnits.AnyAsync(qu => qu.Id == quantityUnitIdStock, cancellationToken);
        if (!stockUnitExists)
        {
            throw new EntityNotFoundException(nameof(QuantityUnit), quantityUnitIdStock);
        }

        if (productGroupId.HasValue)
        {
            var productGroupExists = await _context.ProductGroups.AnyAsync(pg => pg.Id == productGroupId.Value, cancellationToken);
            if (!productGroupExists)
            {
                throw new EntityNotFoundException(nameof(ProductGroup), productGroupId.Value);
            }
        }

        if (shoppingLocationId.HasValue)
        {
            var shoppingLocationExists = await _context.ShoppingLocations.AnyAsync(sl => sl.Id == shoppingLocationId.Value, cancellationToken);
            if (!shoppingLocationExists)
            {
                throw new EntityNotFoundException(nameof(ShoppingLocation), shoppingLocationId.Value);
            }
        }
    }

    private async Task<List<(Guid ProductId, decimal CurrentStock, decimal MinStockAmount)>> GetCurrentStockLevelsAsync(CancellationToken cancellationToken)
    {
        var stockLevels = await _context.Stock
            .GroupBy(s => s.ProductId)
            .Select(g => new
            {
                ProductId = g.Key,
                CurrentStock = g.Sum(s => s.Amount)
            })
            .ToListAsync(cancellationToken);

        var products = await _context.Products
            .Select(p => new { p.Id, p.MinStockAmount })
            .ToListAsync(cancellationToken);

        return products
            .Select(p => (
                ProductId: p.Id,
                CurrentStock: stockLevels.FirstOrDefault(s => s.ProductId == p.Id)?.CurrentStock ?? 0,
                MinStockAmount: p.MinStockAmount))
            .ToList();
    }

    public Task<List<ParentProductSearchResultDto>> SearchParentProductsAsync(
        string searchTerm, CancellationToken cancellationToken = default)
        => _searchService.SearchParentProductsAsync(searchTerm, cancellationToken);

    public async Task<ProductDto> EnsureProductFromMasterAsync(
        Guid masterProductId, CancellationToken cancellationToken = default)
    {
        // Check if tenant already has a product linked to this master product
        var existing = await FindProductFromMasterAsync(masterProductId, cancellationToken);
        if (existing != null)
            return ProductMapper.ToDto(existing);

        // Load master product
        var master = await _context.MasterProducts
            .FirstOrDefaultAsync(mp => mp.Id == masterProductId, cancellationToken)
            ?? throw new KeyNotFoundException($"Master product {masterProductId} not found");

        var defaultLocation = await DefaultLocationAsync(master.DefaultLocationHint ?? "Pantry", cancellationToken);
        var defaultUnit = await DefaultQuantityUnitAsync(master.DefaultQuantityUnitHint, cancellationToken);

        // Find or create product group
        Guid? productGroupId = null;
        ProductGroup? addedGroup = null;
        if (!string.IsNullOrEmpty(master.Category))
        {
            var group = await _context.ProductGroups
                .FirstOrDefaultAsync(g => g.Name == master.Category, cancellationToken);
            if (group == null)
            {
                group = new ProductGroup
                {
                    Id = Guid.NewGuid(),
                    Name = master.Category
                };
                _context.ProductGroups.Add(group);
                addedGroup = group;
            }
            productGroupId = group.Id;
        }

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = master.Name,
            Description = master.Description,
            MasterProductId = master.Id,
            OverriddenFields = "[]",
            LocationId = defaultLocation.Id,
            QuantityUnitIdPurchase = defaultUnit.Id,
            QuantityUnitIdStock = defaultUnit.Id,
            QuantityUnitFactorPurchaseToStock = 1.0m,
            MinStockAmount = 0,
            DefaultBestBeforeDays = master.DefaultBestBeforeDays,
            TracksBestBeforeDate = master.TracksBestBeforeDate,
            ServingSize = master.ServingSize,
            ServingUnit = master.ServingUnit,
            ServingsPerContainer = master.ServingsPerContainer,
            DataSourceAttribution = master.DataSourceAttribution,
            SaleType = master.SaleType,
            IsActive = true,
            ProductGroupId = productGroupId
        };

        _context.Products.Add(product);
        var copied = await AddCatalogChildBarcodesAsync(product.Id, master.Id, cancellationToken);

        void DiscardCopy()
        {
            _context.Entry(product).State = EntityState.Detached;
            foreach (var row in copied)
                _context.Entry(row).State = EntityState.Detached;
            if (addedGroup != null)
                _context.Entry(addedGroup).State = EntityState.Detached;
        }

        // Two first scans of the catalog's child barcodes can race to copy the product in. One that saved
        // while these barcodes were checked took them, so they were skipped here and nothing below would
        // conflict: look for its copy again now.
        if (await FindProductFromMasterAsync(masterProductId, cancellationToken) is { } meanwhile)
        {
            DiscardCopy();
            return ProductMapper.ToDto(meanwhile);
        }

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // One that saves after that, with the same barcodes, makes this save fail, as barcodes are
            // unique per household. Nothing of it is kept, and the other copy is used.
            DiscardCopy();
            var winner = await FindProductFromMasterAsync(masterProductId, cancellationToken);
            if (winner == null)
                throw;

            _logger.LogInformation(ex, "Master product {MasterProductId} was copied in as {ProductId} meanwhile",
                masterProductId, winner.Id);
            return ProductMapper.ToDto(winner);
        }
        _searchService.InvalidateCache();

        return ProductMapper.ToDto(product);
    }

    private Task<Product?> FindProductFromMasterAsync(Guid masterProductId, CancellationToken cancellationToken) =>
        _context.Products
            .Include(p => p.Location)
            .Include(p => p.QuantityUnitPurchase)
            .Include(p => p.QuantityUnitStock)
            .Include(p => p.ProductGroup)
            .Include(p => p.ParentProduct)
            .Include(p => p.ChildProducts)
            .Include(p => p.Barcodes)
            .Include(p => p.Images)
            .FirstOrDefaultAsync(p => p.MasterProductId == masterProductId && p.IsActive, cancellationToken);

    /// <summary>
    /// Copies the master product's child barcodes onto the household's new copy of it, marked so that a
    /// scan of one creates the specific product as a child rather than counting as the generic one.
    /// Barcodes the household already has on a product of its own, in any form a scan would match, are
    /// left there: a copy would make which product a scan finds depend on the form scanned.
    /// </summary>
    private async Task<List<ProductBarcode>> AddCatalogChildBarcodesAsync(Guid productId, Guid masterProductId, CancellationToken cancellationToken)
    {
        var childBarcodes = await _context.MasterProductBarcodes
            .Where(b => b.MasterProductId == masterProductId && b.IsChildCandidate)
            .Select(b => new { b.Barcode, b.Note })
            .ToListAsync(cancellationToken);
        if (childBarcodes.Count == 0)
            return [];

        var added = new List<ProductBarcode>();
        foreach (var child in childBarcodes.DistinctBy(b => b.Barcode))
        {
            if (await _catalogChildren.IsHouseholdBarcodeAsync(child.Barcode, cancellationToken))
                continue;

            added.Add(new ProductBarcode
            {
                Id = Guid.NewGuid(),
                ProductId = productId,
                Barcode = child.Barcode,
                Note = child.Note,
                IsCatalogChild = true
            });
        }
        _context.ProductBarcodes.AddRange(added);
        return added;
    }

    public async Task<ProductDto> ShareAsync(Guid productId, CancellationToken cancellationToken = default)
    {
        var product = await _context.Products
            .Include(p => p.Barcodes)
            .Include(p => p.Nutrition)
            .Include(p => p.ProductGroup)
            .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken)
            ?? throw new EntityNotFoundException(nameof(Product), productId);

        // Already shared - return current product
        if (product.MasterProductId.HasValue)
        {
            return await GetByIdAsync(productId, cancellationToken)
                ?? throw new InvalidOperationException("Failed to retrieve product");
        }

        var categoryName = product.ProductGroup?.Name ?? "Uncategorized";

        // Check if a matching MasterProduct already exists. The (Name, Category, Brand) key is
        // unique across every review status, so look past the catalog filter.
        var existingMasterId = await _context.MasterProducts
            .IgnoreQueryFilters()
            .Where(mp =>
                mp.Name == product.Name &&
                mp.Category == categoryName &&
                mp.Brand == product.Brand)
            .Select(mp => (Guid?)mp.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (existingMasterId.HasValue)
        {
            // Link only. A share never changes a master another tenant may already rely on.
            product.MasterProductId = existingMasterId.Value;
            product.OverriddenFields = "[]";

            await _context.SaveChangesAsync(cancellationToken);

            return await GetByIdAsync(productId, cancellationToken)
                ?? throw new InvalidOperationException("Failed to retrieve shared product");
        }

        // Create a new MasterProduct from the tenant product. It is pending review, so only
        // this tenant sees it until a platform admin approves it. External image URLs are not
        // carried over; catalog images are added during review.
        var masterProduct = new MasterProduct
        {
            Id = Guid.NewGuid(),
            Name = product.Name,
            Description = product.Description,
            Brand = product.Brand,
            Category = categoryName,
            DefaultBestBeforeDays = product.DefaultBestBeforeDays,
            TracksBestBeforeDate = product.TracksBestBeforeDate,
            ServingSize = product.ServingSize,
            ServingUnit = product.ServingUnit,
            ServingsPerContainer = product.ServingsPerContainer,
            DataSourceAttribution = product.DataSourceAttribution,
            Popularity = 3,
            IsStaple = false,
            LifestyleTags = "[]",
            AllergenFlags = "[]",
            DietaryConflictFlags = "[]",
            OrganicScore = 3,
            ConvenienceScore = 3,
            HealthScore = 3,
            Source = MasterProductSource.TenantContributed,
            ContributedByTenantId = _tenantProvider.TenantId,
            ReviewStatus = MasterProductReviewStatus.Pending,
            SaleType = product.SaleType
        };

        _context.MasterProducts.Add(masterProduct);

        // Copy barcodes onto the new master; they stay hidden until it is approved
        foreach (var barcode in product.Barcodes)
        {
            _context.MasterProductBarcodes.Add(new MasterProductBarcode
            {
                Id = Guid.NewGuid(),
                MasterProductId = masterProduct.Id,
                Barcode = barcode.Barcode,
                Note = barcode.Note,
                Type2Prefix = barcode.Type2Prefix
            });
        }

        // Copy nutrition onto the new master
        if (product.Nutrition != null)
        {
            var nutrition = product.Nutrition;
            _context.MasterProductNutrition.Add(new MasterProductNutrition
            {
                Id = Guid.NewGuid(),
                MasterProductId = masterProduct.Id,
                ExternalId = nutrition.ExternalId,
                DataSource = nutrition.DataSource,
                ServingSize = nutrition.ServingSize,
                ServingUnit = nutrition.ServingUnit,
                ServingsPerContainer = nutrition.ServingsPerContainer,
                Calories = nutrition.Calories,
                TotalFat = nutrition.TotalFat,
                SaturatedFat = nutrition.SaturatedFat,
                TransFat = nutrition.TransFat,
                Cholesterol = nutrition.Cholesterol,
                Sodium = nutrition.Sodium,
                TotalCarbohydrates = nutrition.TotalCarbohydrates,
                DietaryFiber = nutrition.DietaryFiber,
                TotalSugars = nutrition.TotalSugars,
                AddedSugars = nutrition.AddedSugars,
                Protein = nutrition.Protein,
                VitaminA = nutrition.VitaminA,
                VitaminC = nutrition.VitaminC,
                VitaminD = nutrition.VitaminD,
                VitaminE = nutrition.VitaminE,
                VitaminK = nutrition.VitaminK,
                Thiamin = nutrition.Thiamin,
                Riboflavin = nutrition.Riboflavin,
                Niacin = nutrition.Niacin,
                VitaminB6 = nutrition.VitaminB6,
                Folate = nutrition.Folate,
                VitaminB12 = nutrition.VitaminB12,
                Calcium = nutrition.Calcium,
                Iron = nutrition.Iron,
                Magnesium = nutrition.Magnesium,
                Phosphorus = nutrition.Phosphorus,
                Potassium = nutrition.Potassium,
                Zinc = nutrition.Zinc,
                BrandOwner = nutrition.BrandOwner,
                BrandName = nutrition.BrandName,
                Ingredients = nutrition.Ingredients,
                ServingSizeDescription = nutrition.ServingSizeDescription,
                LastUpdatedFromSource = nutrition.LastUpdatedFromSource
            });
        }

        // Try to match parent product to an existing master product
        if (product.ParentProductId.HasValue)
        {
            var parentProduct = await _context.Products
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == product.ParentProductId.Value, cancellationToken);

            if (parentProduct?.MasterProductId != null)
            {
                // Parent product is already linked to a master product — use that
                masterProduct.ParentMasterProductId = parentProduct.MasterProductId;
            }
            else if (parentProduct != null)
            {
                // Check if a matching master product exists for the parent
                var parentGroup = await _context.ProductGroups
                    .AsNoTracking()
                    .FirstOrDefaultAsync(g => g.Id == parentProduct.ProductGroupId, cancellationToken);

                // Only masters this tenant can see: approved ones, or its own pending ones
                var parentMaster = await _context.MasterProducts
                    .AsNoTracking()
                    .FirstOrDefaultAsync(mp =>
                        mp.Name == parentProduct.Name &&
                        mp.Category == (parentGroup != null ? parentGroup.Name : "Uncategorized") &&
                        mp.Brand == parentProduct.Brand,
                        cancellationToken);

                if (parentMaster != null)
                {
                    masterProduct.ParentMasterProductId = parentMaster.Id;
                }
            }
        }

        // Link the tenant product to the master product
        product.MasterProductId = masterProduct.Id;
        product.OverriddenFields = "[]";

        await _context.SaveChangesAsync(cancellationToken);

        return await GetByIdAsync(productId, cancellationToken)
            ?? throw new InvalidOperationException("Failed to retrieve shared product");
    }

    private static StockStatus DetermineStockStatus(decimal currentStock, decimal minStockAmount)
    {
        if (currentStock == 0)
        {
            return StockStatus.OutOfStock;
        }

        if (minStockAmount > 0 && currentStock < minStockAmount)
        {
            return StockStatus.Low;
        }

        return StockStatus.OK;
    }
}
