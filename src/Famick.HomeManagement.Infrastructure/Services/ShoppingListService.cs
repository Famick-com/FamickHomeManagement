using System.Text.Json;
using System.Text.RegularExpressions;
using Famick.HomeManagement.Core.DTOs.Products;
using Famick.HomeManagement.Core.DTOs.ShoppingLists;
using Famick.HomeManagement.Core.Mapping;
using Famick.HomeManagement.Core.DTOs.Stock;
using Famick.HomeManagement.Core.DTOs.StoreIntegrations;
using Famick.HomeManagement.Core.DTOs.TodoItems;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Interfaces.Plugins;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Plugins;
using Famick.HomeManagement.Plugin.Abstractions;
using Famick.HomeManagement.Plugin.Abstractions.StoreIntegration;
using Famick.HomeManagement.Shared.Barcodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

public partial class ShoppingListService : IShoppingListService
{
    private readonly HomeManagementDbContext _context;
    private readonly ILogger<ShoppingListService> _logger;
    private readonly IStoreIntegrationService _storeIntegrationService;
    private readonly IPluginLoader _pluginLoader;
    private readonly IStockService _stockService;
    private readonly ITodoItemService _todoItemService;
    private readonly IProductsService _productsService;
    private readonly IFileUrlService _fileUrlService;
    private readonly ICatalogChildProductService _catalogChildren;

    public ShoppingListService(
        HomeManagementDbContext context,
        ILogger<ShoppingListService> logger,
        IStoreIntegrationService storeIntegrationService,
        IPluginLoader pluginLoader,
        IStockService stockService,
        ITodoItemService todoItemService,
        IProductsService productsService,
        IFileUrlService fileUrlService,
        ICatalogChildProductService catalogChildren)
    {
        _context = context;
        _logger = logger;
        _storeIntegrationService = storeIntegrationService;
        _pluginLoader = pluginLoader;
        _stockService = stockService;
        _todoItemService = todoItemService;
        _productsService = productsService;
        _fileUrlService = fileUrlService;
        _catalogChildren = catalogChildren;
    }

    [GeneratedRegex(@"aisle\s*[-:]?\s*(\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex AisleRegex();

    // List management
    public async Task<ShoppingListDto> CreateListAsync(
        CreateShoppingListRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Creating shopping list: {Name}", request.Name);

        var shoppingList = ShoppingListMapper.FromCreateRequest(request);
        shoppingList.Id = Guid.NewGuid();

        _context.ShoppingLists.Add(shoppingList);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created shopping list: {Id} - {Name}", shoppingList.Id, shoppingList.Name);

        return ShoppingListMapper.ToDto(shoppingList);
    }

    public async Task<ShoppingListDto?> GetListByIdAsync(
        Guid id,
        bool includeItems = true,
        CancellationToken cancellationToken = default)
    {
        var query = _context.ShoppingLists
            .Include(sl => sl.ShoppingLocation)
            .AsQueryable();

        if (includeItems)
        {
            query = query
                .Include(sl => sl.Items!)
                    .ThenInclude(i => i.Product)
                        .ThenInclude(p => p!.QuantityUnitPurchase)
                .Include(sl => sl.Items!)
                    .ThenInclude(i => i.Product)
                        .ThenInclude(p => p!.Images)
                .Include(sl => sl.Items!)
                    .ThenInclude(i => i.Product)
                        .ThenInclude(p => p!.ChildProducts)
                            .ThenInclude(cp => cp.StoreMetadata);
        }

        var shoppingList = await query.FirstOrDefaultAsync(sl => sl.Id == id, cancellationToken);

        if (shoppingList == null)
            return null;

        var dto = ShoppingListMapper.ToDto(shoppingList);

        // Populate ImageUrl from product images for items that don't already have one
        if (includeItems && dto.Items != null && shoppingList.Items != null)
        {
            var entityLookup = shoppingList.Items.ToDictionary(i => i.Id);
            foreach (var item in dto.Items.Where(i => string.IsNullOrEmpty(i.ImageUrl) && i.ProductId.HasValue))
            {
                if (entityLookup.TryGetValue(item.Id, out var entity) && entity.Product?.Images != null)
                {
                    var primaryImage = entity.Product.Images
                        .OrderByDescending(img => img.IsPrimary)
                        .ThenBy(img => img.SortOrder)
                        .FirstOrDefault();

                    if (primaryImage != null)
                    {
                        item.ImageUrl = _fileUrlService.GetProductImageUrl(
                            item.ProductId.Value, primaryImage.Id, primaryImage.TenantId,
                            primaryImage.ExternalThumbnailUrl, primaryImage.ExternalUrl,
                            primaryImage.FileName);
                    }
                }
            }
        }

        // Populate child product info using eagerly-loaded navigation properties
        if (includeItems && dto.Items != null && shoppingList.Items != null)
        {
            var storeId = shoppingList.ShoppingLocationId;
            var entityLookup = shoppingList.Items.ToDictionary(i => i.Id);

            // Build a lookup for free-text items: resolve product by exact name match
            // (Items added without a ProductId link need to be matched to products)
            var freeTextNames = dto.Items
                .Where(i => !i.ProductId.HasValue && !i.MasterProductId.HasValue && !string.IsNullOrEmpty(i.ProductName))
                .Select(i => i.ProductName!)
                .Distinct()
                .ToList();

            Dictionary<string, Product> nameToProduct = new();
            if (freeTextNames.Count > 0)
            {
                var matchedProducts = await _context.Products
                    .Include(p => p.ChildProducts)
                        .ThenInclude(cp => cp.StoreMetadata)
                    .Where(p => freeTextNames.Contains(p.Name))
                    .ToListAsync(cancellationToken);

                foreach (var mp in matchedProducts)
                    nameToProduct.TryAdd(mp.Name, mp);
            }

            foreach (var itemDto in dto.Items)
            {
                // Get the product entity: from the eager-loaded item, or from name lookup
                Product? product = null;
                if (entityLookup.TryGetValue(itemDto.Id, out var itemEntity))
                    product = itemEntity.Product;

                if (product == null && itemDto.ProductName != null && !itemDto.MasterProductId.HasValue)
                    nameToProduct.TryGetValue(itemDto.ProductName, out product);

                // Children a catalog child scan recorded show before the products exist, under an item
                // whose product has no children yet or which has no product at all.
                if (product == null || product.ChildProducts.Count == 0)
                {
                    if (itemEntity != null && ApplyChildPurchases(itemDto, itemEntity))
                        itemDto.IsParentProduct = true;
                    continue;
                }

                // Link ProductId on the DTO if it was resolved by name
                if (!itemDto.ProductId.HasValue)
                    itemDto.ProductId = product.Id;

                itemDto.IsParentProduct = true;
                itemDto.HasChildren = true;
                itemDto.ChildProductCount = product.ChildProducts.Count;
                itemDto.HasChildrenAtStore = storeId != Guid.Empty
                    && product.ChildProducts.Any(cp =>
                        cp.StoreMetadata.Any(m => m.ShoppingLocationId == storeId));

                // Parse child purchases from entity
                if (itemEntity != null)
                    ApplyChildPurchases(itemDto, itemEntity);
            }
        }

        // Every barcode of each item's linked product. The mobile app caches these and matches
        // a scanned barcode against them on-device, so a shopper checking off something already
        // on the list never waits on the network. Without this the cached list carries no
        // barcodes at all and that match silently always misses — the scan still resolves, just
        // via a round-trip it did not need.
        //
        // Runs after the child-product pass above, which back-fills ProductId on free-text items
        // it resolved by name, so those pick up their barcodes too. Deliberately one set-based
        // query rather than the per-item lookup MapItemToDtoWithChildInfo does — this is on the
        // session-load path, where that would be an N+1 over the whole list.
        if (includeItems && dto.Items is { Count: > 0 })
        {
            var productIds = dto.Items
                .Where(i => i.ProductId.HasValue)
                .Select(i => i.ProductId!.Value)
                .Distinct()
                .ToList();

            if (productIds.Count > 0)
            {
                var barcodesByProduct = await _context.ProductBarcodes
                    .Where(pb => productIds.Contains(pb.ProductId))
                    .Select(pb => new { pb.ProductId, pb.Barcode, pb.IsCatalogChild })
                    .ToListAsync(cancellationToken);

                var lookup = barcodesByProduct
                    .GroupBy(pb => pb.ProductId)
                    .ToDictionary(g => g.Key, g => g.ToList());

                foreach (var itemDto in dto.Items.Where(i => i.ProductId.HasValue))
                {
                    if (lookup.TryGetValue(itemDto.ProductId!.Value, out var barcodes))
                    {
                        itemDto.Barcodes = barcodes.Where(pb => !pb.IsCatalogChild).Select(pb => pb.Barcode).ToList();
                        itemDto.CatalogChildBarcodes = barcodes.Where(pb => pb.IsCatalogChild).Select(pb => pb.Barcode).ToList();
                    }
                }
            }
        }

        // Apply custom aisle ordering if items exist
        if (dto.Items != null && dto.Items.Count > 0 && shoppingList.ShoppingLocationId != Guid.Empty)
        {
            dto.Items = await SortItemsByAisleOrderAsync(
                dto.Items,
                shoppingList.ShoppingLocationId,
                cancellationToken);
        }

        return dto;
    }

    public async Task<List<ShoppingListSummaryDto>> ListAllAsync(
        CancellationToken cancellationToken = default)
    {
        Console.WriteLine("[ShoppingListService] ListAllAsync: Starting query...");
        var shoppingLists = await _context.ShoppingLists
            .Include(sl => sl.ShoppingLocation)
            .Include(sl => sl.Items)
            .OrderByDescending(sl => sl.UpdatedAt)
            .ToListAsync(cancellationToken);

        Console.WriteLine($"[ShoppingListService] ListAllAsync: Query returned {shoppingLists.Count} lists, mapping...");
        var result = shoppingLists.Select(ShoppingListMapper.ToSummaryDto).ToList();
        Console.WriteLine("[ShoppingListService] ListAllAsync: Mapping complete.");
        return result;
    }

    public async Task<List<ShoppingListSummaryDto>> ListByStoreAsync(
        Guid shoppingLocationId,
        CancellationToken cancellationToken = default)
    {
        var shoppingLists = await _context.ShoppingLists
            .Include(sl => sl.ShoppingLocation)
            .Include(sl => sl.Items)
            .Where(sl => sl.ShoppingLocationId == shoppingLocationId)
            .OrderByDescending(sl => sl.UpdatedAt)
            .ToListAsync(cancellationToken);

        return shoppingLists.Select(ShoppingListMapper.ToSummaryDto).ToList();
    }

    public async Task<ShoppingListDashboardDto> GetDashboardSummaryAsync(
        CancellationToken cancellationToken = default)
    {
            var shoppingLists = await _context.ShoppingLists
            .Include(sl => sl.ShoppingLocation)
            .Include(sl => sl.Items)
            .OrderBy(sl => sl.ShoppingLocation!.Name)
            .ThenByDescending(sl => sl.UpdatedAt)
            .ToListAsync(cancellationToken);

        var grouped = shoppingLists
            .GroupBy(sl => new
            {
                sl.ShoppingLocationId,
                LocationName = sl.ShoppingLocation?.Name ?? "Unknown",
                HasIntegration = sl.ShoppingLocation != null && !string.IsNullOrEmpty(sl.ShoppingLocation.IntegrationType)
            })
            .Select(g => new StoreShoppingListSummary
            {
                ShoppingLocationId = g.Key.ShoppingLocationId,
                ShoppingLocationName = g.Key.LocationName,
                HasIntegration = g.Key.HasIntegration,
                Lists = g.ToList().Select(ShoppingListMapper.ToSummaryDto).ToList(),
                TotalItems = g.Sum(sl => sl.Items?.Count ?? 0)
            })
            .ToList();

        var totalUnpurchased = shoppingLists.Sum(sl => sl.Items?.Count(i => !i.IsPurchased) ?? 0);

        return new ShoppingListDashboardDto
        {
            StoresSummary = grouped,
            TotalItems = grouped.Sum(g => g.TotalItems),
            UnpurchasedItems = totalUnpurchased,
            TotalLists = shoppingLists.Count
        };
    }

    public async Task<ShoppingListDto> UpdateListAsync(
        Guid id,
        UpdateShoppingListRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Updating shopping list: {Id}", id);

        var shoppingList = await _context.ShoppingLists.FindAsync(new object[] { id }, cancellationToken);
        if (shoppingList == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingList), id);
        }

        var storeChanged = request.ShoppingLocationId.HasValue
            && request.ShoppingLocationId.Value != shoppingList.ShoppingLocationId;

        if (storeChanged)
        {
            var newLocation = await _context.ShoppingLocations
                .FirstOrDefaultAsync(sl => sl.Id == request.ShoppingLocationId!.Value, cancellationToken)
                ?? throw new EntityNotFoundException(nameof(ShoppingLocation), request.ShoppingLocationId!.Value);

            _logger.LogInformation("Switching shopping list {Id} from store {OldStoreId} to {NewStoreId}",
                id, shoppingList.ShoppingLocationId, newLocation.Id);

            shoppingList.ShoppingLocationId = newLocation.Id;

            // Re-lookup all items at the new store
            var items = await _context.ShoppingListItems
                .Include(i => i.Product)
                .Where(i => i.ShoppingListId == id)
                .ToListAsync(cancellationToken);

            foreach (var item in items)
            {
                // Clear old store-specific data
                item.Aisle = null;
                item.Shelf = null;
                item.Department = null;
                item.ExternalProductId = null;

                // Re-lookup at new store
                await TryPopulateStoreInfoAsync(item, newLocation, cancellationToken);
            }
        }

        ShoppingListMapper.ApplyUpdateRequest(request, shoppingList);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Updated shopping list: {Id} - {Name}", id, request.Name);

        // Reload with items for DTO mapping
        shoppingList = await _context.ShoppingLists
            .Include(sl => sl.ShoppingLocation)
            .Include(sl => sl.Items!)
                .ThenInclude(i => i.Product)
                    .ThenInclude(p => p!.ShoppingLocation)
            .FirstAsync(sl => sl.Id == id, cancellationToken);

        return ShoppingListMapper.ToDto(shoppingList);
    }

    public async Task DeleteListAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Deleting shopping list: {Id}", id);

        var shoppingList = await _context.ShoppingLists.FindAsync(new object[] { id }, cancellationToken);
        if (shoppingList == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingList), id);
        }

        _context.ShoppingLists.Remove(shoppingList);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Deleted shopping list: {Id}", id);
    }

    // Item management
    public async Task<ShoppingListItemDto> AddItemAsync(
        Guid listId,
        AddShoppingListItemRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Adding item to shopping list: {ListId}", listId);

        // Verify list exists
        var list = await _context.ShoppingLists.FindAsync(new object[] { listId }, cancellationToken);
        if (list == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingList), listId);
        }

        // Verify product exists if provided
        if (request.ProductId.HasValue)
        {
            var product = await _context.Products.FindAsync(new object[] { request.ProductId.Value }, cancellationToken);
            if (product == null)
            {
                throw new EntityNotFoundException(nameof(Product), request.ProductId.Value);
            }
        }
        else if (!string.IsNullOrWhiteSpace(request.ProductName))
        {
            // Auto-create product from free-text name
            var createdProduct = await _productsService.CreateFromFreeTextAsync(request.ProductName, cancellationToken);
            request.ProductId = createdProduct.Id;
        }

        var item = ShoppingListMapper.FromAddItemRequest(request);
        item.Id = Guid.NewGuid();
        item.ShoppingListId = listId;

        _context.ShoppingListItems.Add(item);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Added item: {Id} to shopping list: {ListId}", item.Id, listId);

        // Reload with navigation properties
        item = await _context.ShoppingListItems
            .Include(i => i.Product)
                .ThenInclude(p => p!.ShoppingLocation)
            .FirstAsync(i => i.Id == item.Id, cancellationToken);

        return ShoppingListMapper.ToItemDto(item);
    }

    public async Task<ShoppingListItemDto> UpdateItemAsync(
        Guid itemId,
        UpdateShoppingListItemRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Updating shopping list item: {ItemId}", itemId);

        var item = await _context.ShoppingListItems.FindAsync(new object[] { itemId }, cancellationToken);
        if (item == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingListItem), itemId);
        }

        item.Amount = request.Amount;
        item.Note = request.Note;
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Updated shopping list item: {ItemId}", itemId);

        // Reload with navigation properties
        item = await _context.ShoppingListItems
            .Include(i => i.Product)
                .ThenInclude(p => p!.ShoppingLocation)
            .FirstAsync(i => i.Id == itemId, cancellationToken);

        return ShoppingListMapper.ToItemDto(item);
    }

    public async Task RemoveItemAsync(
        Guid itemId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Removing shopping list item: {ItemId}", itemId);

        var item = await _context.ShoppingListItems.FindAsync(new object[] { itemId }, cancellationToken);
        if (item == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingListItem), itemId);
        }

        _context.ShoppingListItems.Remove(item);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Removed shopping list item: {ItemId}", itemId);
    }

    public async Task MarkItemAsPurchasedAsync(
        Guid itemId,
        MarkItemPurchasedRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Marking item as purchased: {ItemId}", itemId);

        var item = await _context.ShoppingListItems.FindAsync(new object[] { itemId }, cancellationToken);
        if (item == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingListItem), itemId);
        }

        // TODO: Future enhancement - create stock entry when StockService is available
        // For now, just remove the item from the list
        _context.ShoppingListItems.Remove(item);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Marked item as purchased (removed): {ItemId}", itemId);
    }

    public async Task ClearPurchasedItemsAsync(
        Guid listId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Clearing purchased items from shopping list: {ListId}", listId);

        // Verify list exists
        var list = await _context.ShoppingLists.FindAsync(new object[] { listId }, cancellationToken);
        if (list == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingList), listId);
        }

        // Remove all purchased items from the list
        var purchasedItems = await _context.ShoppingListItems
            .Where(i => i.ShoppingListId == listId && i.IsPurchased)
            .ToListAsync(cancellationToken);

        _context.ShoppingListItems.RemoveRange(purchasedItems);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Cleared {Count} purchased items from shopping list: {ListId}",
            purchasedItems.Count, listId);
    }

    public async Task<ClearPurchasedPreviewDto> GetClearPurchasedPreviewAsync(
        Guid listId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Getting clear purchased preview for shopping list: {ListId}", listId);

        // Verify list exists
        var list = await _context.ShoppingLists.FindAsync(new object[] { listId }, cancellationToken);
        if (list == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingList), listId);
        }

        // Get all purchased items with product info
        var purchasedItems = await _context.ShoppingListItems
            .Include(i => i.Product)
                .ThenInclude(p => p!.QuantityUnitPurchase)
            .Include(i => i.Product)
                .ThenInclude(p => p!.Location)
            .Where(i => i.ShoppingListId == listId && i.IsPurchased)
            .ToListAsync(cancellationToken);

        var result = new ClearPurchasedPreviewDto();

        foreach (var item in purchasedItems)
        {
            var previewItem = new ClearPurchasedItemDto
            {
                Id = item.Id,
                ProductId = item.ProductId,
                ProductName = item.Product?.Name ?? item.ProductName ?? "Unknown",
                Amount = item.Amount,
                QuantityUnitName = item.Product?.QuantityUnitPurchase?.Name,
                TracksBestBeforeDate = item.Product?.TracksBestBeforeDate ?? false,
                DefaultBestBeforeDays = item.Product?.DefaultBestBeforeDays ?? 0,
                DefaultLocationId = item.Product?.LocationId,
                DefaultLocationName = item.Product?.Location?.Name,
                BestBeforeDate = item.BestBeforeDate,
                ImageUrl = item.ImageUrl,
                Barcode = item.Barcode,
                // Pre-fill UI binding properties
                SelectedLocationId = item.Product?.LocationId,
                SelectedBestBeforeDate = item.BestBeforeDate
            };

            // Calculate default best before date if not already set
            if (previewItem.TracksBestBeforeDate && previewItem.SelectedBestBeforeDate == null && previewItem.DefaultBestBeforeDays > 0)
            {
                previewItem.SelectedBestBeforeDate = DateTime.UtcNow.Date.AddDays(previewItem.DefaultBestBeforeDays);
            }

            if (item.ProductId.HasValue)
            {
                result.ItemsWithProducts.Add(previewItem);
            }
            else
            {
                result.ItemsWithoutProducts.Add(previewItem);
            }
        }

        _logger.LogInformation("Found {WithProducts} items with products and {WithoutProducts} items without products",
            result.InventoryItemCount, result.TodoItemCount);

        return result;
    }

    // Smart features
    public async Task<List<ProductSuggestionDto>> SuggestProductsAsync(
        Guid listId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suggesting products for shopping list: {ListId}", listId);

        // Verify list exists
        var list = await _context.ShoppingLists.FindAsync(new object[] { listId }, cancellationToken);
        if (list == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingList), listId);
        }

        // Get current stock levels
        var stockLevels = await _context.Stock
            .GroupBy(s => s.ProductId)
            .Select(g => new
            {
                ProductId = g.Key,
                CurrentStock = g.Sum(s => s.Amount)
            })
            .ToListAsync(cancellationToken);

        // Get products with MinStockAmount threshold
        var products = await _context.Products
            .Where(p => p.MinStockAmount > 0)
            .ToListAsync(cancellationToken);

        var suggestions = new List<ProductSuggestionDto>();

        foreach (var product in products)
        {
            var stock = stockLevels.FirstOrDefault(s => s.ProductId == product.Id);
            var currentStock = stock?.CurrentStock ?? 0;

            // Suggest if below minimum
            if (currentStock < product.MinStockAmount)
            {
                var suggestedAmount = product.MinStockAmount - currentStock;
                var reason = currentStock == 0 ? "Out of stock" : "Below minimum";

                suggestions.Add(new ProductSuggestionDto
                {
                    ProductId = product.Id,
                    ProductName = product.Name,
                    CurrentStock = currentStock,
                    MinStockAmount = product.MinStockAmount,
                    SuggestedAmount = suggestedAmount,
                    Reason = reason
                });
            }
        }

        _logger.LogInformation("Found {Count} product suggestions for shopping list: {ListId}",
            suggestions.Count, listId);

        return suggestions.OrderBy(s => s.CurrentStock).ToList();
    }

    public async Task<ShoppingListByLocationDto> GroupItemsByLocationAsync(
        Guid listId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Grouping items by location for shopping list: {ListId}", listId);

        var shoppingList = await _context.ShoppingLists
            .Include(sl => sl.Items!)
                .ThenInclude(i => i.Product)
                    .ThenInclude(p => p!.ShoppingLocation)
            .FirstOrDefaultAsync(sl => sl.Id == listId, cancellationToken);

        if (shoppingList == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingList), listId);
        }

        var items = shoppingList.Items ?? new List<ShoppingListItem>();

        // Group items by shopping location
        var grouped = items
            .GroupBy(i => new
            {
                LocationId = i.Product?.ShoppingLocationId,
                LocationName = i.Product?.ShoppingLocation?.Name ?? "Unassigned"
            })
            .Select(g => new LocationItemGroup
            {
                ShoppingLocationId = g.Key.LocationId,
                ShoppingLocationName = g.Key.LocationName,
                Items = g.ToList().Select(ShoppingListMapper.ToItemDto).ToList()
            })
            .OrderBy(g => g.ShoppingLocationName)
            .ToList();

        var result = new ShoppingListByLocationDto
        {
            ShoppingListId = listId,
            ShoppingListName = shoppingList.Name,
            ItemsByLocation = grouped
        };

        _logger.LogInformation("Grouped {ItemCount} items into {GroupCount} location groups",
            items.Count, grouped.Count);

        return result;
    }

    // Quick add from Stock Overview or barcode scan
    public async Task<ShoppingListItemDto> QuickAddItemAsync(
        AddToShoppingListRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Quick adding item to shopping list: {ListId}", request.ShoppingListId);

        // Verify list exists and get its ShoppingLocation
        var list = await _context.ShoppingLists
            .Include(sl => sl.ShoppingLocation)
            .FirstOrDefaultAsync(sl => sl.Id == request.ShoppingListId, cancellationToken);

        if (list == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingList), request.ShoppingListId);
        }

        Guid? productId = request.ProductId;
        var attachBarcodeToNewProduct = false;

        // If barcode provided, try to look up an existing product
        if (!productId.HasValue && !string.IsNullOrWhiteSpace(request.Barcode))
        {
            var productByBarcode = await _context.ProductBarcodes
                .Include(pb => pb.Product)
                .FirstOrDefaultAsync(pb => pb.Barcode == request.Barcode, cancellationToken);

            if (productByBarcode != null)
            {
                productId = productByBarcode.ProductId;
            }
            else if (string.IsNullOrWhiteSpace(request.ProductName))
            {
                // Unknown barcode and no name to create a product from — can't add.
                _logger.LogWarning("Product not found for barcode: {Barcode}", request.Barcode);
                throw new DomainException($"No product found with barcode: {request.Barcode}");
            }
            else
            {
                // Unknown barcode, but a name was supplied (e.g. from a store/plugin
                // lookup or the user prompt): create the product below and attach the
                // scanned barcode to it so future scans match.
                attachBarcodeToNewProduct = true;
            }
        }

        // If no product resolved but a name was provided, auto-create the product
        if (!productId.HasValue && !string.IsNullOrWhiteSpace(request.ProductName))
        {
            var createdProduct = await _productsService.CreateFromFreeTextAsync(request.ProductName, cancellationToken);
            productId = createdProduct.Id;

            if (attachBarcodeToNewProduct)
            {
                _context.ProductBarcodes.Add(new ProductBarcode
                {
                    Id = Guid.NewGuid(),
                    ProductId = createdProduct.Id,
                    Barcode = request.Barcode!
                });
            }
        }

        if (!productId.HasValue && string.IsNullOrWhiteSpace(request.ProductName))
        {
            throw new DomainException("Either ProductId, valid Barcode, or ProductName must be provided");
        }

        // Create the item
        var item = new ShoppingListItem
        {
            Id = Guid.NewGuid(),
            ShoppingListId = request.ShoppingListId,
            ProductId = productId,
            ProductName = request.ProductName,
            Amount = request.Amount,
            Note = request.Note,
            IsPurchased = request.IsPurchased,
            PurchasedAt = request.IsPurchased ? DateTime.UtcNow : null,
            // Record the expiration captured at scan time (only meaningful when purchased).
            BestBeforeDate = request.IsPurchased ? NormalizeBestBeforeDate(request.BestBeforeDate) : null,
            // Use provided store info if available
            Aisle = request.Aisle,
            Department = request.Department,
            ExternalProductId = request.ExternalProductId,
            ImageUrl = request.ImageUrl,
            Price = request.Price
        };

        // If store info not provided and lookup is requested, look up product in store
        var hasStoreInfo = !string.IsNullOrEmpty(request.Aisle) ||
                           !string.IsNullOrEmpty(request.Department) ||
                           !string.IsNullOrEmpty(request.ExternalProductId);

        if (!hasStoreInfo && request.LookupInStore && list.ShoppingLocation?.IntegrationType != null)
        {
            await TryPopulateStoreInfoAsync(item, list.ShoppingLocation, cancellationToken);
        }

        _context.ShoppingListItems.Add(item);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Quick added item: {Id} to shopping list: {ListId}", item.Id, request.ShoppingListId);

        // Reload with navigation properties
        item = await _context.ShoppingListItems
            .Include(i => i.Product)
                .ThenInclude(p => p!.QuantityUnitPurchase)
            .FirstAsync(i => i.Id == item.Id, cancellationToken);

        return ShoppingListMapper.ToItemDto(item);
    }

    public async Task<ShoppingListItemDto> LookupItemInStoreAsync(
        Guid itemId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Looking up item in store: {ItemId}", itemId);

        var item = await _context.ShoppingListItems
            .Include(i => i.ShoppingList)
                .ThenInclude(sl => sl!.ShoppingLocation)
            .Include(i => i.Product)
                .ThenInclude(p => p!.QuantityUnitPurchase)
            .FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);

        if (item == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingListItem), itemId);
        }

        var shoppingLocation = item.ShoppingList?.ShoppingLocation;
        if (shoppingLocation?.IntegrationType == null)
        {
            throw new DomainException("Shopping list is not associated with a store integration");
        }

        await TryPopulateStoreInfoAsync(item, shoppingLocation, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);

        return ShoppingListMapper.ToItemDto(item);
    }

    public async Task<SendToCartResult> SendToCartAsync(
        Guid listId,
        SendToCartRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Sending items to cart for list: {ListId}", listId);

        var list = await _context.ShoppingLists
            .Include(sl => sl.ShoppingLocation)
            .Include(sl => sl.Items!)
                .ThenInclude(i => i.Product)
            .FirstOrDefaultAsync(sl => sl.Id == listId, cancellationToken);

        if (list == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingList), listId);
        }

        var shoppingLocation = list.ShoppingLocation;
        if (shoppingLocation?.IntegrationType == null)
        {
            throw new DomainException("Shopping list is not associated with a store integration");
        }

        // Get the plugin
        var plugin = _pluginLoader.GetPlugin<IStoreIntegrationPlugin>(shoppingLocation.IntegrationType);
        if (plugin == null || !plugin.Capabilities.HasShoppingCart)
        {
            throw new DomainException("Store integration does not support shopping cart");
        }

        // Determine which items to send
        var itemsToSend = list.Items?
            .Where(i => !i.IsPurchased && !string.IsNullOrEmpty(i.ExternalProductId))
            .ToList() ?? new List<ShoppingListItem>();

        if (request.ItemIds.Count > 0)
        {
            itemsToSend = itemsToSend.Where(i => request.ItemIds.Contains(i.Id)).ToList();
        }

        var result = new SendToCartResult
        {
            Success = true,
            Details = new List<SendToCartItemResult>()
        };

        // Get access token
        var accessToken = await _storeIntegrationService.GetAccessTokenAsync(
            shoppingLocation.IntegrationType, cancellationToken);

        if (string.IsNullOrEmpty(accessToken))
        {
            return new SendToCartResult
            {
                Success = false,
                ItemsFailed = itemsToSend.Count,
                Details = itemsToSend.Select(i => new SendToCartItemResult
                {
                    ItemId = i.Id,
                    ProductName = i.Product?.Name ?? "Unknown",
                    Success = false,
                    ErrorMessage = "Failed to get access token for store integration"
                }).ToList()
            };
        }

        // Build the cart items list
        var cartItems = itemsToSend.Select(i => new CartItemRequest
        {
            ExternalProductId = i.ExternalProductId!,
            Quantity = (int)Math.Ceiling(i.Amount)
        }).ToList();

        try
        {
            var cartResult = await plugin.AddToCartAsync(
                accessToken,
                shoppingLocation.ExternalLocationId!,
                cartItems,
                cancellationToken);

            if (cartResult != null)
            {
                // All items were sent successfully
                foreach (var item in itemsToSend)
                {
                    result.ItemsSent++;
                    result.Details.Add(new SendToCartItemResult
                    {
                        ItemId = item.Id,
                        ProductName = item.Product?.Name ?? "Unknown",
                        Success = true
                    });
                }
            }
            else
            {
                // Failed to add to cart
                foreach (var item in itemsToSend)
                {
                    result.ItemsFailed++;
                    result.Details.Add(new SendToCartItemResult
                    {
                        ItemId = item.Id,
                        ProductName = item.Product?.Name ?? "Unknown",
                        Success = false,
                        ErrorMessage = "Failed to add to cart"
                    });
                }
                result.Success = false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error adding items to cart");
            foreach (var item in itemsToSend)
            {
                result.ItemsFailed++;
                result.Details.Add(new SendToCartItemResult
                {
                    ItemId = item.Id,
                    ProductName = item.Product?.Name ?? "Unknown",
                    Success = false,
                    ErrorMessage = ex.Message
                });
            }
            result.Success = false;
        }

        _logger.LogInformation("Sent {Sent} items to cart, {Failed} failed", result.ItemsSent, result.ItemsFailed);

        return result;
    }

    public async Task<ScanPurchaseResultDto> ScanPurchaseAsync(
        Guid itemId,
        ScanPurchaseRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Scan-purchase for item: {ItemId}, quantity: {Quantity}", itemId, request.Quantity);

        var item = await _context.ShoppingListItems
            .Include(i => i.Product)
                .ThenInclude(p => p!.QuantityUnitPurchase)
            .FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);

        if (item == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingListItem), itemId);
        }

        // For a by-weight item (SaleType.Weight or a barcode-embedded weight), a scan
        // represents a single weighed package: the purchased amount is the weight itself,
        // and the item is complete in one scan rather than counted in whole units.
        var isByWeight = item.Product?.SaleType == ProductSaleType.Weight || request.EmbeddedWeight.HasValue;

        if (request.EmbeddedWeight is > 0)
        {
            item.PurchasedQuantity += request.EmbeddedWeight.Value;
        }
        else
        {
            var quantity = request.Quantity > 0 ? request.Quantity : 1;
            item.PurchasedQuantity += quantity;
        }

        // Record the price from a price-embedded barcode so it flows through to inventory.
        if (request.EmbeddedPrice is > 0)
        {
            item.Price = request.EmbeddedPrice;
        }

        // Treat Amount <= 0 as 1 for completion logic. A weighed package completes the
        // item on the scan regardless of the planned amount.
        var effectiveAmount = item.Amount > 0 ? item.Amount : 1;
        var isCompleted = isByWeight || item.PurchasedQuantity >= effectiveAmount;

        if (isCompleted && !item.IsPurchased)
        {
            item.IsPurchased = true;
            item.PurchasedAt = DateTime.UtcNow;

            // Handle best before date
            if (request.BestBeforeDate != null)
            {
                item.BestBeforeDate = NormalizeBestBeforeDate(request.BestBeforeDate);
            }
            else if (item.Product?.TracksBestBeforeDate == true && item.Product.DefaultBestBeforeDays > 0)
            {
                item.BestBeforeDate = DateTime.UtcNow.Date.AddDays(item.Product.DefaultBestBeforeDays);
            }
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Scan-purchase completed for item: {ItemId}, PurchasedQuantity: {PurchasedQuantity}, IsCompleted: {IsCompleted}",
            itemId, item.PurchasedQuantity, isCompleted);

        var dto = ShoppingListMapper.ToItemDto(item);
        return new ScanPurchaseResultDto
        {
            Item = dto,
            IsCompleted = isCompleted,
            RemainingQuantity = effectiveAmount - item.PurchasedQuantity
        };
    }

    public async Task<ShoppingListItemDto> TogglePurchasedAsync(
        Guid itemId,
        MarkItemPurchasedRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Toggling purchased status for item: {ItemId}", itemId);

        var item = await FindItemToCheckOffAsync(itemId, cancellationToken);
        return await SavePurchasedAsync(item, !item.IsPurchased, request, cancellationToken);
    }

    public async Task<(ShoppingListItemDto Item, bool Changed)> SetPurchasedAsync(
        Guid itemId,
        bool purchased,
        CancellationToken cancellationToken = default)
    {
        var item = await FindItemToCheckOffAsync(itemId, cancellationToken);
        var changed = item.IsPurchased != purchased;
        var dto = changed
            ? await SavePurchasedAsync(item, purchased, null, cancellationToken)
            : ShoppingListMapper.ToItemDto(item);
        ApplyChildPurchases(dto, item);
        return (dto, changed);
    }

    private async Task<ShoppingListItem> FindItemToCheckOffAsync(Guid itemId, CancellationToken cancellationToken) =>
        await _context.ShoppingListItems
            .Include(i => i.Product)
                .ThenInclude(p => p!.QuantityUnitPurchase)
            .FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken)
        ?? throw new EntityNotFoundException(nameof(ShoppingListItem), itemId);

    private async Task<ShoppingListItemDto> SavePurchasedAsync(
        ShoppingListItem item,
        bool purchased,
        MarkItemPurchasedRequest? request,
        CancellationToken cancellationToken)
    {
        item.IsPurchased = purchased;
        item.PurchasedAt = item.IsPurchased ? DateTime.UtcNow : null;

        // Sync PurchasedQuantity with toggle state
        if (item.IsPurchased)
        {
            // When manually toggling ON, set PurchasedQuantity to match Amount
            item.PurchasedQuantity = Math.Max(item.Amount, 1);

            if (request?.BestBeforeDate != null)
            {
                item.BestBeforeDate = NormalizeBestBeforeDate(request.BestBeforeDate);
            }
            else if (item.Product?.TracksBestBeforeDate == true && item.Product.DefaultBestBeforeDays > 0)
            {
                item.BestBeforeDate = DateTime.UtcNow.Date.AddDays(item.Product.DefaultBestBeforeDays);
            }
        }
        else
        {
            // When toggling OFF, reset PurchasedQuantity
            item.PurchasedQuantity = 0;
            item.BestBeforeDate = null;
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Toggled purchased status for item: {ItemId} to {IsPurchased}",
            item.Id, item.IsPurchased);

        return ShoppingListMapper.ToItemDto(item);
    }

    private async Task TryPopulateStoreInfoAsync(
        ShoppingListItem item,
        ShoppingLocation shoppingLocation,
        CancellationToken cancellationToken)
    {
        // Only require store integration, not a local product
        if (shoppingLocation.IntegrationType == null)
        {
            return;
        }

        try
        {
            // First check if we already have metadata for this product/store combo (only if we have a ProductId)
            if (item.ProductId.HasValue)
            {
                var existingMetadata = await _context.Set<ProductStoreMetadata>()
                    .FirstOrDefaultAsync(m =>
                        m.ProductId == item.ProductId &&
                        m.ShoppingLocationId == shoppingLocation.Id,
                        cancellationToken);

                if (existingMetadata != null)
                {
                    item.Aisle = NormalizeAisle(existingMetadata.Aisle);
                    item.Shelf = existingMetadata.Shelf;
                    item.Department = existingMetadata.Department;
                    item.ExternalProductId = existingMetadata.ExternalProductId;
                    return;
                }

                // A parent/generic product usually has no store metadata of its own —
                // only its child variants do. Roll up the in-store location from a child
                // that has metadata at this store so the parent sorts into the right aisle
                // instead of the "unknown aisle" bucket.
                var childMetadata = await _context.Set<ProductStoreMetadata>()
                    .Where(m =>
                        m.ShoppingLocationId == shoppingLocation.Id &&
                        m.Product.ParentProductId == item.ProductId)
                    .ToListAsync(cancellationToken);

                if (childMetadata.Count > 0)
                {
                    // Prefer the most common aisle among children (ties broken by first seen).
                    var best = childMetadata
                        .Where(m => !string.IsNullOrWhiteSpace(m.Aisle))
                        .GroupBy(m => m.Aisle)
                        .OrderByDescending(g => g.Count())
                        .Select(g => g.First())
                        .FirstOrDefault() ?? childMetadata[0];

                    item.Aisle = NormalizeAisle(best.Aisle);
                    item.Shelf = best.Shelf;
                    item.Department = best.Department;
                    // Deliberately do NOT copy ExternalProductId — that is child-specific,
                    // not the parent's identity at the store.

                    _logger.LogInformation(
                        "Rolled up store info for parent product {ProductId} from {ChildCount} child variant(s): Aisle={Aisle}, Dept={Department}",
                        item.ProductId, childMetadata.Count, item.Aisle, item.Department);
                    return;
                }
            }

            // If item already has an ExternalProductId, use it directly to get updated store info
            if (!string.IsNullOrEmpty(item.ExternalProductId))
            {
                var productInfo = await _storeIntegrationService.GetProductAtStoreAsync(
                    shoppingLocation.Id,
                    item.ExternalProductId,
                    cancellationToken);

                if (productInfo != null)
                {
                    item.Aisle = NormalizeAisle(productInfo.Aisle);
                    item.Shelf = productInfo.Shelf;
                    item.Department = productInfo.Department;
                    item.ImageUrl = productInfo.ImageUrl;
                    item.Barcode = productInfo.Barcodes.FirstOrDefault()?.Data;

                    _logger.LogInformation(
                        "Found store info for item via ExternalProductId {ExternalProductId}: Aisle={Aisle}, Dept={Department}, ImageUrl={ImageUrl}",
                        item.ExternalProductId, item.Aisle, item.Department, item.ImageUrl);
                    return;
                }
            }

            // Fall back to search by barcode/name only if we have a local product
            if (item.ProductId.HasValue)
            {
                var product = await _context.Products
                    .Include(p => p.Barcodes)
                    .FirstOrDefaultAsync(p => p.Id == item.ProductId, cancellationToken);

                if (product == null) return;

                var searchQuery = product.Barcodes?.FirstOrDefault()?.Barcode ?? product.Name;

                var searchRequest = new StoreProductSearchRequest
                {
                    Query = searchQuery,
                    MaxResults = 5
                };

                var searchResults = await _storeIntegrationService.SearchProductsAtStoreAsync(
                    shoppingLocation.Id,
                    searchRequest,
                    cancellationToken);

                if (searchResults.Count > 0)
                {
                    var bestMatch = searchResults.First();
                    item.Aisle = NormalizeAisle(bestMatch.Aisle);
                    item.Shelf = bestMatch.Shelf;
                    item.Department = bestMatch.Department;
                    item.ExternalProductId = bestMatch.ExternalProductId;
                    item.ImageUrl = bestMatch.ImageUrl;
                    item.Barcode = bestMatch.Barcodes.FirstOrDefault()?.Data;

                    _logger.LogInformation(
                        "Found store info for product {ProductId}: Aisle={Aisle}, Dept={Department}, ImageUrl={ImageUrl}",
                        item.ProductId, item.Aisle, item.Department, item.ImageUrl);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to look up store info for item: ProductId={ProductId}, ExternalProductId={ExternalProductId}",
                item.ProductId, item.ExternalProductId);
        }
    }

    private static DateTime? NormalizeBestBeforeDate(DateTime? value)
        => DateNormalization.ToUtcCalendarDate(value);

    private static string? NormalizeAisle(string? rawAisle)
    {
        if (string.IsNullOrWhiteSpace(rawAisle)) return null;

        // If aisle contains "aisle", extract just the number/identifier
        var match = AisleRegex().Match(rawAisle);
        return match.Success ? match.Groups[1].Value : rawAisle;
    }

    /// <summary>
    /// Sorts shopping list items by the store's custom aisle order, or default order if not configured.
    /// </summary>
    private async Task<List<ShoppingListItemDto>> SortItemsByAisleOrderAsync(
        List<ShoppingListItemDto> items,
        Guid shoppingLocationId,
        CancellationToken cancellationToken)
    {
        var location = await _context.ShoppingLocations
            .FirstOrDefaultAsync(sl => sl.Id == shoppingLocationId, cancellationToken);

        if (location?.AisleOrder == null || location.AisleOrder.Count == 0)
        {
            // Default sorting: numeric then alphabetical, unknown last
            return items
                .OrderBy(i => GetDefaultAisleSortKey(i.Aisle))
                .ThenBy(i => i.Department)
                .ThenBy(i => i.ProductName)
                .ToList();
        }

        // Custom sorting based on AisleOrder
        var aisleOrderMap = location.AisleOrder
            .Select((aisle, index) => new { aisle, index })
            .ToDictionary(x => x.aisle, x => x.index);

        return items
            .OrderBy(i => GetCustomAisleSortKey(i.Aisle, aisleOrderMap))
            .ThenBy(i => i.Department)
            .ThenBy(i => i.ProductName)
            .ToList();
    }

    /// <summary>
    /// Returns a sort key for default aisle ordering: numeric first (by value), then named, then unknown.
    /// </summary>
    private static (int priority, int numericValue, string text) GetDefaultAisleSortKey(string? aisle)
    {
        if (string.IsNullOrEmpty(aisle))
            return (2, 0, ""); // Unknown aisles last

        if (int.TryParse(aisle, out int num))
            return (0, num, ""); // Numeric aisles first

        return (1, 0, aisle); // Named aisles second
    }

    /// <summary>
    /// Returns a sort key for custom aisle ordering based on the configured order map.
    /// </summary>
    private static int GetCustomAisleSortKey(string? aisle, Dictionary<string, int> aisleOrderMap)
    {
        if (string.IsNullOrEmpty(aisle))
            return int.MaxValue; // Unknown aisles last

        if (aisleOrderMap.TryGetValue(aisle, out int order))
            return order;

        // Aisles not in custom order go after ordered ones
        return int.MaxValue - 1;
    }

    public async Task<MoveToInventoryResponse> MoveToInventoryAsync(
        MoveToInventoryRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Moving {Count} items to inventory from shopping list {ListId}",
            request.Items.Count, request.ShoppingListId);

        var response = new MoveToInventoryResponse();
        var itemIdsToRemove = new List<Guid>();

        foreach (var item in request.Items)
        {
            try
            {
                var listItem = await _context.ShoppingListItems
                    .AsNoTracking()
                    .FirstOrDefaultAsync(i => i.Id == item.ShoppingListItemId, cancellationToken);

                // The item's own product when the request doesn't name one: a catalog child scan may have
                // linked it since the client loaded the list. An item a catalog child scan added for a
                // generic product the household has no copy of yet: copy it in now, and the item's
                // purchases go to that copy.
                var productId = item.ProductId ?? listItem?.ProductId;
                if (productId == null && listItem?.MasterProductId is { } masterProductId)
                    productId = (await _productsService.EnsureProductFromMasterAsync(masterProductId, cancellationToken)).Id;

                if (productId.HasValue)
                {
                    // Item has a product - add to stock, converted from what was bought to the unit stock is
                    // kept in. Specific products checked off against a generic item are what went into the
                    // cupboard, so they are stocked, each with its own factor to the parent's stock unit. The
                    // item's price is per unit bought: with one of them it is that one's, with several there is
                    // no telling which cost what.
                    var childPurchases = ParseChildPurchases(listItem?.ChildPurchasesJson)
                        .Where(p => p.Quantity > 0)
                        .ToList();
                    await CreatePendingChildrenAsync(productId.Value, childPurchases, item.ShoppingLocationId, cancellationToken);

                    var purchases = childPurchases.Count > 0
                        ? childPurchases.Select(p => (ProductId: p.ChildProductId, Amount: p.Quantity, Price: childPurchases.Count == 1 ? item.Price : null)).ToList()
                        : [(ProductId: productId.Value, Amount: item.Amount, Price: item.Price)];

                    var addStockRequests = new List<AddStockRequest>();
                    foreach (var purchase in purchases)
                    {
                        var factor = await _context.Products
                            .Where(p => p.Id == purchase.ProductId)
                            .Select(p => p.QuantityUnitFactorPurchaseToStock)
                            .FirstOrDefaultAsync(cancellationToken);
                        if (factor <= 0)
                            factor = 1m;

                        addStockRequests.Add(new AddStockRequest
                        {
                            ProductId = purchase.ProductId,
                            Amount = purchase.Amount * factor,
                            // The price is per purchase unit; a stock entry's is per stock unit.
                            Price = purchase.Price / factor,
                            PurchasedDate = DateTime.UtcNow,
                            BestBeforeDate = item.BestBeforeDate,
                            LocationId = item.LocationId
                        });
                    }

                    // Each purchase is saved as it is stocked, so one too large to stock is found before
                    // any is: the item then stays on the list whole, and moving it again stocks it once.
                    if (addStockRequests.Any(r => r.Amount > StockAmounts.MaxValue || r.Price > StockAmounts.MaxValue))
                    {
                        throw new BusinessRuleViolationException("StockAmountTooLarge",
                            StockAmounts.TooLargeMessage);
                    }

                    foreach (var addStockRequest in addStockRequests)
                    {
                        var stockEntry = await _stockService.AddStockAsync(addStockRequest, cancellationToken);
                        response.StockEntryIds.Add(stockEntry.Id);

                        _logger.LogInformation("Added stock entry {StockEntryId} for product {ProductId}",
                            stockEntry.Id, addStockRequest.ProductId);
                    }
                    response.ItemsAddedToStock++;

                    // Update existing product with additional metadata if available
                    await UpdateProductWithShoppingMetadataAsync(
                        productId.Value,
                        item.Barcode,
                        item.ImageUrl,
                        item.ExternalProductId,
                        item.ShoppingLocationId,
                        item.Aisle,
                        item.Shelf,
                        item.Department,
                        item.Price,
                        cancellationToken);
                }
                else
                {
                    // Item has no product - create a basic product and a TODO to review it
                    // Get "Kitchen" location (or first available as fallback)
                    var defaultLocation = await _context.Locations
                        .FirstOrDefaultAsync(l => l.Name == "Kitchen", cancellationToken)
                        ?? await _context.Locations
                            .OrderBy(l => l.Name)
                            .FirstOrDefaultAsync(cancellationToken);

                    var defaultQuantityUnit = await _context.QuantityUnits
                        .OrderBy(q => q.Name)
                        .FirstOrDefaultAsync(cancellationToken);

                    if (defaultLocation == null || defaultQuantityUnit == null)
                    {
                        _logger.LogWarning("Cannot create product - no default location or quantity unit exists");
                        response.Errors.Add($"Cannot create product '{item.ProductName}': No default location or quantity unit configured");
                        continue;
                    }

                    // Create the product with basic info - assume all new products track expiration dates
                    var createProductRequest = new CreateProductRequest
                    {
                        Name = item.ProductName ?? "Unknown product",
                        LocationId = defaultLocation.Id,
                        QuantityUnitIdPurchase = defaultQuantityUnit.Id,
                        QuantityUnitIdStock = defaultQuantityUnit.Id,
                        QuantityUnitFactorPurchaseToStock = 1.0m,
                        TracksBestBeforeDate = true,
                        IsActive = true
                    };

                    var newProduct = await _productsService.CreateAsync(createProductRequest, cancellationToken);

                    _logger.LogInformation("Created product {ProductId} '{ProductName}' from shopping item",
                        newProduct.Id, newProduct.Name);

                    // Add barcode if available
                    if (!string.IsNullOrEmpty(item.Barcode))
                    {
                        await _productsService.AddBarcodeAsync(newProduct.Id, item.Barcode, "Added from shopping", cancellationToken);
                        _logger.LogInformation("Added barcode {Barcode} to product {ProductId}", item.Barcode, newProduct.Id);
                    }

                    // Add image if available (download from URL)
                    if (!string.IsNullOrEmpty(item.ImageUrl))
                    {
                        var imageResult = await _productsService.AddImageFromUrlAsync(newProduct.Id, item.ImageUrl, cancellationToken);
                        if (imageResult != null)
                        {
                            _logger.LogInformation("Added image from URL to product {ProductId}", newProduct.Id);
                        }
                    }

                    // Link product to store if external product ID is available
                    if (!string.IsNullOrEmpty(item.ExternalProductId) && item.ShoppingLocationId.HasValue)
                    {
                        try
                        {
                            var linkRequest = new LinkProductToStoreRequest
                            {
                                ExternalProductId = item.ExternalProductId,
                                Price = item.Price,
                                Aisle = item.Aisle,
                                Shelf = item.Shelf,
                                Department = item.Department
                            };
                            await _storeIntegrationService.LinkProductToStoreAsync(
                                newProduct.Id,
                                item.ShoppingLocationId.Value,
                                linkRequest,
                                cancellationToken);
                            _logger.LogInformation("Linked product {ProductId} to store {StoreId} with external ID {ExternalId}",
                                newProduct.Id, item.ShoppingLocationId.Value, item.ExternalProductId);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to link product {ProductId} to store: {Message}",
                                newProduct.Id, ex.Message);
                            // Don't fail the whole operation for store linking failure
                        }
                    }

                    // Add to inventory
                    var addStockRequest = new AddStockRequest
                    {
                        ProductId = newProduct.Id,
                        Amount = item.Amount,
                        Price = item.Price,
                        PurchasedDate = DateTime.UtcNow,
                        BestBeforeDate = item.BestBeforeDate,
                        LocationId = item.LocationId ?? defaultLocation.Id
                    };

                    var stockEntry = await _stockService.AddStockAsync(addStockRequest, cancellationToken);
                    response.StockEntryIds.Add(stockEntry.Id);
                    response.ItemsAddedToStock++;

                    _logger.LogInformation("Added stock entry {StockEntryId} for new product {ProductId}",
                        stockEntry.Id, newProduct.Id);

                    // Create a TODO item to review/complete the product setup
                    var additionalData = JsonSerializer.Serialize(new
                    {
                        Amount = item.Amount,
                        Price = item.Price,
                        Barcode = item.Barcode,
                        ImageUrl = item.ImageUrl,
                        ExternalProductId = item.ExternalProductId,
                        ShoppingLocationId = item.ShoppingLocationId,
                        Aisle = item.Aisle,
                        Shelf = item.Shelf,
                        Department = item.Department,
                        ShoppingListId = request.ShoppingListId,
                        ShoppingListItemId = item.ShoppingListItemId
                    });

                    var todoRequest = new CreateTodoItemRequest
                    {
                        TaskType = TaskType.Product,
                        RelatedEntityId = newProduct.Id,
                        Reason = "New product from shopping - review and complete setup",
                        Description = newProduct.Name,
                        AdditionalData = additionalData
                    };

                    var todoItem = await _todoItemService.CreateAsync(todoRequest, cancellationToken);
                    response.TodoItemIds.Add(todoItem.Id);
                    response.TodoItemsCreated++;

                    _logger.LogInformation("Created TODO item {TodoItemId} for product {ProductId} '{ProductName}'",
                        todoItem.Id, newProduct.Id, newProduct.Name);
                }

                // Mark item for removal from shopping list
                itemIdsToRemove.Add(item.ShoppingListItemId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing item {ShoppingListItemId}: {ProductName}",
                    item.ShoppingListItemId, item.ProductName);
                response.Errors.Add($"Failed to process '{item.ProductName}': {ex.Message}");
            }
        }

        // Remove processed items from the shopping list
        if (itemIdsToRemove.Count > 0)
        {
            var itemsToRemove = await _context.ShoppingListItems
                .Where(i => itemIdsToRemove.Contains(i.Id))
                .ToListAsync(cancellationToken);

            _context.ShoppingListItems.RemoveRange(itemsToRemove);
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Removed {Count} items from shopping list {ListId}",
                itemsToRemove.Count, request.ShoppingListId);
        }

        _logger.LogInformation("Move to inventory complete: {StockCount} added to stock, {TodoCount} TODO items created, {ErrorCount} errors",
            response.ItemsAddedToStock, response.TodoItemsCreated, response.Errors.Count);

        return response;
    }

    /// <summary>
    /// Creates the child products a catalog child scan recorded as pending under the item's generic
    /// product, and points each purchase at its product. The products take the ids the scans gave
    /// them, unless another scan has created a product for the barcode since.
    /// </summary>
    private async Task CreatePendingChildrenAsync(
        Guid parentProductId,
        List<ChildPurchaseEntry> purchases,
        Guid? shoppingLocationId,
        CancellationToken cancellationToken)
    {
        var pending = purchases.Where(p => p.IsPending && !string.IsNullOrEmpty(p.Barcode)).ToList();
        if (pending.Count == 0)
            return;

        var location = shoppingLocationId is { } storeId
            ? await _storeIntegrationService.ResolveLookupLocationAsync(storeId, cancellationToken)
            : null;

        foreach (var purchase in pending)
        {
            var child = await _catalogChildren.CreateChildAsync(
                parentProductId, purchase.Barcode!, purchase.ChildProductName, purchase.ChildProductId, location,
                cancellationToken);
            purchase.ChildProductId = child.Id;
            purchase.IsPending = false;
        }
    }

    /// <summary>
    /// Updates an existing product with metadata from shopping (barcode, image, store linking)
    /// </summary>
    private async Task UpdateProductWithShoppingMetadataAsync(
        Guid productId,
        string? barcode,
        string? imageUrl,
        string? externalProductId,
        Guid? shoppingLocationId,
        string? aisle,
        string? shelf,
        string? department,
        decimal? price,
        CancellationToken cancellationToken)
    {
        // Add barcode if provided and product doesn't already have this barcode
        if (!string.IsNullOrEmpty(barcode))
        {
            var existingBarcodes = await _context.ProductBarcodes
                .Where(pb => pb.ProductId == productId)
                .Select(pb => pb.Barcode)
                .ToListAsync(cancellationToken);

            if (!existingBarcodes.Contains(barcode, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    await _productsService.AddBarcodeAsync(productId, barcode, "Added from shopping", cancellationToken);
                    _logger.LogInformation("Added barcode {Barcode} to existing product {ProductId}", barcode, productId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to add barcode {Barcode} to product {ProductId}: {Message}",
                        barcode, productId, ex.Message);
                }
            }
        }

        // Add image if provided and product doesn't already have images
        if (!string.IsNullOrEmpty(imageUrl))
        {
            var hasImages = await _context.ProductImages
                .AnyAsync(pi => pi.ProductId == productId, cancellationToken);

            if (!hasImages)
            {
                try
                {
                    var imageResult = await _productsService.AddImageFromUrlAsync(productId, imageUrl, cancellationToken);
                    if (imageResult != null)
                    {
                        _logger.LogInformation("Added image from URL to existing product {ProductId}", productId);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to add image to product {ProductId}: {Message}",
                        productId, ex.Message);
                }
            }
        }

        // Link product to store if external product ID is available
        if (!string.IsNullOrEmpty(externalProductId) && shoppingLocationId.HasValue)
        {
            try
            {
                var linkRequest = new LinkProductToStoreRequest
                {
                    ExternalProductId = externalProductId,
                    Price = price,
                    Aisle = aisle,
                    Shelf = shelf,
                    Department = department
                };
                await _storeIntegrationService.LinkProductToStoreAsync(
                    productId,
                    shoppingLocationId.Value,
                    linkRequest,
                    cancellationToken);
                _logger.LogInformation("Linked existing product {ProductId} to store {StoreId} with external ID {ExternalId}",
                    productId, shoppingLocationId.Value, externalProductId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to link product {ProductId} to store: {Message}",
                    productId, ex.Message);
            }
        }
    }

    #region Barcode Scanning

    public async Task<BarcodeScanResultDto> ScanBarcodeAsync(
        Guid listId,
        string barcode,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Scanning barcode {Barcode} against shopping list {ListId}", barcode, listId);

        // The same rules as products/by-barcode: the barcode in any form, then a Type 2 item number.
        var scan = ScannedBarcode.From(barcode);
        if (scan == null)
            return new BarcodeScanResultDto { Found = false };

        var type2Parsed = scan.Type2;
        var matchingProductIds = (await _context.MatchProductBarcodesAsync(scan, cancellationToken))
            .Select(m => m.ProductId)
            .Distinct()
            .ToList();

        if (matchingProductIds.Count == 0)
        {
            return new BarcodeScanResultDto { Found = false };
        }

        // Check if any matching product is a direct item on the shopping list
        var directItem = await _context.ShoppingListItems
            .Include(sli => sli.Product)
                .ThenInclude(p => p!.ChildProducts)
            .Where(sli => sli.ShoppingListId == listId && sli.ProductId != null
                && matchingProductIds.Contains(sli.ProductId.Value))
            .FirstOrDefaultAsync(cancellationToken);

        if (directItem != null)
        {
            // The parent's own barcode is ambiguous when any of its children is sold at the list's store,
            // as the list's HasChildrenAtStore says.
            var needsChildSelection = false;
            if (directItem.Product?.ChildProducts.Count > 0)
            {
                var childIds = directItem.Product.ChildProducts.Select(cp => cp.Id).ToList();
                var storeId = await _context.ShoppingLists
                    .Where(l => l.Id == listId)
                    .Select(l => l.ShoppingLocationId)
                    .FirstOrDefaultAsync(cancellationToken);
                needsChildSelection = storeId != Guid.Empty
                    && await _context.ProductStoreMetadata.AnyAsync(
                        psm => childIds.Contains(psm.ProductId) && psm.ShoppingLocationId == storeId,
                        cancellationToken);
            }

            // A matched product marked SaleType.Weight, an embedded-weight Type-2 barcode,
            // or a bare produce PLU all indicate a by-weight item.
            var isSoldByWeight = directItem.Product?.SaleType == ProductSaleType.Weight
                || type2Parsed?.EmbeddingType == Type2EmbeddingType.Weight
                || WeightBarcodeParser.IsProducePlu(barcode);
            return new BarcodeScanResultDto
            {
                Found = true,
                ItemId = directItem.Id,
                ProductName = directItem.ProductName ?? directItem.Product?.Name,
                IsChildProduct = false,
                NeedsChildSelection = needsChildSelection,
                IsSoldByWeight = isSoldByWeight,
                EmbeddedPrice = scan.EmbeddedPrice,
                EmbeddedWeight = scan.EmbeddedWeight
            };
        }

        // Check if any matching product is a child of an item on the shopping list
        var matchingChildProducts = await _context.Products
            .Where(p => matchingProductIds.Contains(p.Id) && p.ParentProductId != null)
            .Select(p => new { ChildId = p.Id, ChildName = p.Name, ChildSaleType = p.SaleType, ParentId = p.ParentProductId!.Value })
            .ToListAsync(cancellationToken);

        // The parents' items, in one query.
        var parentIds = matchingChildProducts.Select(c => c.ParentId).Distinct().ToList();
        var parentItems = parentIds.Count == 0
            ? []
            : await _context.ShoppingListItems
                .Where(sli => sli.ShoppingListId == listId && sli.ProductId != null
                    && parentIds.Contains(sli.ProductId.Value))
                .ToListAsync(cancellationToken);

        foreach (var child in matchingChildProducts)
        {
            var parentItem = parentItems.FirstOrDefault(sli => sli.ProductId == child.ParentId);

            if (parentItem != null)
            {
                // Scanning a child's own barcode resolves to exactly one specific child,
                // so the purchase is unambiguous — record it directly without opening the
                // child-selection picker. (The picker is only needed when the parent's own
                // barcode is scanned and multiple children exist at the store — see the
                // directItem branch above.)
                return new BarcodeScanResultDto
                {
                    Found = true,
                    ItemId = parentItem.Id,
                    ProductName = parentItem.ProductName,
                    IsChildProduct = true,
                    ChildProductId = child.ChildId,
                    ChildProductName = child.ChildName,
                    NeedsChildSelection = false,
                    IsSoldByWeight = child.ChildSaleType == ProductSaleType.Weight
                        || type2Parsed?.EmbeddingType == Type2EmbeddingType.Weight
                        || WeightBarcodeParser.IsProducePlu(barcode),
                    EmbeddedPrice = scan.EmbeddedPrice,
                    EmbeddedWeight = scan.EmbeddedWeight
                };
            }
        }

        // The barcode is a known product, just not on this list. Report the product so the
        // caller can prompt to add it without a second round-trip to products/by-barcode.
        // Deliberately a flat projection: the caller needs four fields, and the full product
        // read pulls a large include graph plus a tenant-wide stock aggregate it never uses.
        var resolvedProduct = await _context.Products
            .Where(p => matchingProductIds.Contains(p.Id))
            // Prefer a parent over one of its children so the add-item prompt offers the
            // parent, which is what the child-selection flow downstream expects.
            .OrderBy(p => p.ParentProductId == null ? 0 : 1)
            .ThenBy(p => p.Name)
            .Select(p => new
            {
                p.Id,
                p.Name,
                p.TracksBestBeforeDate,
                p.DefaultBestBeforeDays
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (resolvedProduct == null)
        {
            return new BarcodeScanResultDto { Found = false };
        }

        return new BarcodeScanResultDto
        {
            Found = false,
            ResolvedProductId = resolvedProduct.Id,
            ResolvedProductName = resolvedProduct.Name,
            ResolvedTracksBestBeforeDate = resolvedProduct.TracksBestBeforeDate,
            ResolvedDefaultBestBeforeDays = resolvedProduct.DefaultBestBeforeDays
        };
    }

    public async Task<BarcodeScanResultDto> ScanToListAsync(
        Guid listId,
        string barcode,
        CancellationToken cancellationToken = default)
    {
        var match = await _catalogChildren.FindAsync(barcode, cancellationToken);
        if (match == null)
            return await ScanBarcodeAsync(listId, barcode, cancellationToken);

        _logger.LogInformation("Barcode {Barcode} is a catalog child of master product {MasterProductId}; recording it on list {ListId}",
            barcode, match.MasterProductId, listId);

        if (!await _context.ShoppingLists.AnyAsync(l => l.Id == listId, cancellationToken))
            throw new EntityNotFoundException(nameof(ShoppingList), listId);

        // The generic item: the household's copy of the catalog product when it has one, otherwise the
        // catalog product itself, copied in at the move to inventory. Creating no products here keeps
        // the scan as quick as any other.
        var generic = match.ParentProductId is { } parentId
            ? await _context.Products
                .Where(p => p.Id == parentId)
                .Select(p => new { ProductId = (Guid?)p.Id, MasterProductId = (Guid?)null, p.Name, p.TracksBestBeforeDate, p.DefaultBestBeforeDays })
                .FirstAsync(cancellationToken)
            : await _context.MasterProducts
                .Where(m => m.Id == match.MasterProductId)
                .Select(m => new { ProductId = (Guid?)null, MasterProductId = (Guid?)m.Id, m.Name, m.TracksBestBeforeDate, m.DefaultBestBeforeDays })
                .FirstAsync(cancellationToken);

        // An unpurchased item for it if there is one, then a purchased one, so a second scan of the same
        // product adds to the first. That includes an item still standing for the catalog product, added
        // before the household had its copy (an inventory scan can create one meanwhile).
        var item = await _context.ShoppingListItems
            .Where(i => i.ShoppingListId == listId
                && ((generic.ProductId != null && i.ProductId == generic.ProductId)
                    || (i.ProductId == null && i.MasterProductId == match.MasterProductId)))
            .OrderBy(i => i.IsPurchased)
            .ThenBy(i => i.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (item != null && item.ProductId == null && generic.ProductId != null)
        {
            // The household has its copy now, so the item stands for that.
            item.ProductId = generic.ProductId;
            item.MasterProductId = null;
        }

        if (item == null)
        {
            item = new ShoppingListItem
            {
                Id = Guid.NewGuid(),
                ShoppingListId = listId,
                ProductId = generic.ProductId,
                MasterProductId = generic.MasterProductId,
                ProductName = generic.Name,
                Amount = 1
            };
            _context.ShoppingListItems.Add(item);
        }

        // The scanned product, as a child still to be created. Its id is settled now, so the app can
        // refer to it (to uncheck it, say) before the product exists.
        var purchases = ParseChildPurchases(item.ChildPurchasesJson);
        var entry = purchases.FirstOrDefault(p => p.IsPending && p.Barcode == barcode);
        if (entry != null)
        {
            entry.Quantity += 1;
            entry.PurchasedAt = DateTime.UtcNow;
        }
        else
        {
            entry = new ChildPurchaseEntry
            {
                ChildProductId = Guid.NewGuid(),
                ChildProductName = string.IsNullOrWhiteSpace(match.Label) ? $"{generic.Name} ({barcode})" : match.Label.Trim(),
                Quantity = 1,
                PurchasedAt = DateTime.UtcNow,
                IsPending = true,
                Barcode = barcode
            };
            purchases.Add(entry);
        }
        item.ChildPurchasesJson = JsonSerializer.Serialize(purchases);

        var effectiveAmount = item.Amount > 0 ? item.Amount : 1;
        if (!item.IsPurchased && purchases.Sum(p => p.Quantity) >= effectiveAmount)
        {
            item.IsPurchased = true;
            item.PurchasedAt = DateTime.UtcNow;
            if (generic.TracksBestBeforeDate && generic.DefaultBestBeforeDays > 0)
                item.BestBeforeDate = DateTime.UtcNow.Date.AddDays(generic.DefaultBestBeforeDays);
        }

        await _context.SaveChangesAsync(cancellationToken);

        return new BarcodeScanResultDto
        {
            Found = true,
            ItemId = item.Id,
            ProductName = item.ProductName,
            IsChildProduct = true,
            ChildProductId = entry.ChildProductId,
            ChildProductName = entry.ChildProductName,
            ListUpdated = true
        };
    }

    #endregion

    #region Child Product Management

    public async Task<List<ShoppingListItemChildDto>> GetChildProductsForItemAsync(
        Guid itemId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Getting child products for shopping list item: {ItemId}", itemId);

        var item = await _context.ShoppingListItems
            .Include(i => i.ShoppingList)
            .Include(i => i.Product)
                .ThenInclude(p => p!.ChildProducts)
            .FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);

        if (item == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingListItem), itemId);
        }

        if (item.Product == null)
        {
            return new List<ShoppingListItemChildDto>();
        }

        // Check if this is a parent product
        if (!item.Product.ChildProducts.Any())
        {
            return new List<ShoppingListItemChildDto>();
        }

        var storeId = item.ShoppingList?.ShoppingLocationId ?? Guid.Empty;
        if (storeId == Guid.Empty)
        {
            // No store linked, return all children without store metadata
            return item.Product.ChildProducts
                .Select(c => new ShoppingListItemChildDto
                {
                    ProductId = c.Id,
                    ProductName = c.Name,
                    Description = c.Description,
                    HasStoreMetadata = false
                })
                .ToList();
        }

        // Get child product IDs
        var childProductIds = item.Product.ChildProducts.Select(c => c.Id).ToList();

        // Get store metadata for children at this store
        var storeMetadata = await _context.Set<ProductStoreMetadata>()
            .Where(m => childProductIds.Contains(m.ProductId) && m.ShoppingLocationId == storeId)
            .ToListAsync(cancellationToken);

        var metadataLookup = storeMetadata.ToDictionary(m => m.ProductId);

        // Parse existing purchases
        var childPurchases = ParseChildPurchases(item.ChildPurchasesJson);
        var purchaseLookup = childPurchases
            .GroupBy(p => p.ChildProductId)
            .ToDictionary(g => g.Key, g => g.Sum(p => p.Quantity));

        // Build result - only children with store metadata at this store
        var result = new List<ShoppingListItemChildDto>();
        foreach (var child in item.Product.ChildProducts)
        {
            if (!metadataLookup.TryGetValue(child.Id, out var metadata))
            {
                continue; // Skip children without store metadata
            }

            purchaseLookup.TryGetValue(child.Id, out var purchasedQty);

            result.Add(new ShoppingListItemChildDto
            {
                ProductId = child.Id,
                ProductName = child.Name,
                Description = child.Description,
                ExternalProductId = metadata.ExternalProductId,
                LastKnownPrice = metadata.LastKnownPrice,
                PriceUnit = metadata.PriceUnit,
                Aisle = metadata.Aisle,
                Shelf = metadata.Shelf,
                Department = metadata.Department,
                InStock = metadata.InStock,
                ImageUrl = await GetProductImageUrlAsync(child, cancellationToken),
                HasStoreMetadata = true,
                PurchasedQuantity = purchasedQty
            });
        }

        _logger.LogInformation("Found {Count} child products with store metadata for item {ItemId}",
            result.Count, itemId);

        return result;
    }

    public async Task<List<ShoppingListChildIndexEntryDto>> GetChildBarcodeIndexAsync(
        Guid listId,
        CancellationToken cancellationToken = default)
    {
        var items = await _context.ShoppingListItems
            .Where(i => i.ShoppingListId == listId && i.ProductId != null)
            .Include(i => i.Product)
                .ThenInclude(p => p!.ChildProducts)
                    .ThenInclude(c => c.Barcodes)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var index = new List<ShoppingListChildIndexEntryDto>();
        foreach (var item in items)
        {
            if (item.Product == null || item.Product.ChildProducts.Count == 0)
            {
                continue;
            }

            index.Add(new ShoppingListChildIndexEntryDto
            {
                ItemId = item.Id,
                Children = item.Product.ChildProducts
                    .Select(c => new ShoppingListItemChildDto
                    {
                        ProductId = c.Id,
                        ProductName = c.Name,
                        Barcodes = c.Barcodes.Select(b => b.Barcode).ToList()
                    })
                    .ToList()
            });
        }

        _logger.LogInformation("Child barcode index for list {ListId}: {Count} parent items with children",
            listId, index.Count);

        return index;
    }

    public async Task<ShoppingListItemDto> CheckOffChildAsync(
        Guid itemId,
        CheckOffChildRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Checking off child product {ChildId} for item {ItemId} with quantity {Quantity}",
            request.ChildProductId, itemId, request.Quantity);

        var item = await _context.ShoppingListItems
            .Include(i => i.Product)
                .ThenInclude(p => p!.ChildProducts)
            .Include(i => i.Product)
                .ThenInclude(p => p!.QuantityUnitPurchase)
            .FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);

        if (item == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingListItem), itemId);
        }

        if (item.Product == null)
        {
            throw new DomainException("Shopping list item does not have a linked product");
        }

        // Validate that the child is actually a child of this parent
        var childProduct = item.Product.ChildProducts.FirstOrDefault(c => c.Id == request.ChildProductId);
        if (childProduct == null)
        {
            throw new DomainException($"Product {request.ChildProductId} is not a child of product {item.Product.Id}");
        }

        // Parse existing purchases and add new entry
        var purchases = ParseChildPurchases(item.ChildPurchasesJson);

        // Check if there's already an entry for this child - update it
        var existingEntry = purchases.FirstOrDefault(p => p.ChildProductId == request.ChildProductId);
        if (existingEntry != null)
        {
            existingEntry.Quantity += request.Quantity;
            existingEntry.PurchasedAt = DateTime.UtcNow;
        }
        else
        {
            purchases.Add(new ChildPurchaseEntry
            {
                ChildProductId = request.ChildProductId,
                ChildProductName = childProduct.Name,
                Quantity = request.Quantity,
                PurchasedAt = DateTime.UtcNow
            });
        }

        // Serialize back to JSON
        item.ChildPurchasesJson = JsonSerializer.Serialize(purchases);

        // Calculate total purchased quantity
        var totalPurchased = purchases.Sum(p => p.Quantity);

        // Update parent purchased status if we've met or exceeded the amount
        if (totalPurchased >= item.Amount && !item.IsPurchased)
        {
            item.IsPurchased = true;
            item.PurchasedAt = DateTime.UtcNow;
            item.BestBeforeDate = NormalizeBestBeforeDate(request.BestBeforeDate);
            _logger.LogInformation("Parent item {ItemId} marked as purchased (child total: {Total} >= amount: {Amount})",
                itemId, totalPurchased, item.Amount);
        }

        await _context.SaveChangesAsync(cancellationToken);

        return await MapItemToDtoWithChildInfo(item, cancellationToken);
    }

    public async Task<ShoppingListItemDto> UncheckChildAsync(
        Guid itemId,
        Guid childProductId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Unchecking child product {ChildId} from item {ItemId}",
            childProductId, itemId);

        var item = await _context.ShoppingListItems
            .Include(i => i.Product)
                .ThenInclude(p => p!.QuantityUnitPurchase)
            .FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);

        if (item == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingListItem), itemId);
        }

        // Parse purchases and remove the child entry
        var purchases = ParseChildPurchases(item.ChildPurchasesJson);
        var removed = purchases.RemoveAll(p => p.ChildProductId == childProductId);

        if (removed == 0)
        {
            _logger.LogWarning("No purchase entry found for child {ChildId} in item {ItemId}",
                childProductId, itemId);
        }

        item.ChildPurchasesJson = purchases.Any() ? JsonSerializer.Serialize(purchases) : null;

        // Recalculate parent purchased status
        var totalPurchased = purchases.Sum(p => p.Quantity);
        if (item.IsPurchased && totalPurchased < item.Amount)
        {
            item.IsPurchased = false;
            item.PurchasedAt = null;
            _logger.LogInformation("Parent item {ItemId} unmarked as purchased (child total: {Total} < amount: {Amount})",
                itemId, totalPurchased, item.Amount);
        }

        await _context.SaveChangesAsync(cancellationToken);

        return await MapItemToDtoWithChildInfo(item, cancellationToken);
    }

    public async Task<SendToCartResult> SendChildToCartAsync(
        Guid listId,
        Guid itemId,
        SendChildToCartRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Sending child product {ChildId} to cart for item {ItemId} in list {ListId}",
            request.ChildProductId, itemId, listId);

        var list = await _context.ShoppingLists
            .Include(l => l.ShoppingLocation)
            .FirstOrDefaultAsync(l => l.Id == listId, cancellationToken);

        if (list == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingList), listId);
        }

        var shoppingLocation = list.ShoppingLocation;
        if (shoppingLocation?.IntegrationType == null)
        {
            throw new DomainException("Shopping list is not associated with a store integration");
        }

        // Get the child product's store metadata
        var childMetadata = await _context.Set<ProductStoreMetadata>()
            .Include(m => m.Product)
            .FirstOrDefaultAsync(m =>
                m.ProductId == request.ChildProductId &&
                m.ShoppingLocationId == shoppingLocation.Id,
                cancellationToken);

        if (childMetadata == null || string.IsNullOrEmpty(childMetadata.ExternalProductId))
        {
            return new SendToCartResult
            {
                Success = false,
                ItemsFailed = 1,
                Details = new List<SendToCartItemResult>
                {
                    new()
                    {
                        ItemId = itemId,
                        ProductName = "Unknown",
                        Success = false,
                        ErrorMessage = "Child product does not have an external product ID for this store"
                    }
                }
            };
        }

        // Get the plugin
        var plugin = _pluginLoader.GetPlugin<IStoreIntegrationPlugin>(shoppingLocation.IntegrationType);
        if (plugin == null || !plugin.Capabilities.HasShoppingCart)
        {
            throw new DomainException("Store integration does not support shopping cart");
        }

        // Get access token
        var accessToken = await _storeIntegrationService.GetAccessTokenAsync(
            shoppingLocation.IntegrationType, cancellationToken);

        if (string.IsNullOrEmpty(accessToken))
        {
            return new SendToCartResult
            {
                Success = false,
                ItemsFailed = 1,
                Details = new List<SendToCartItemResult>
                {
                    new()
                    {
                        ItemId = itemId,
                        ProductName = childMetadata.Product?.Name ?? "Unknown",
                        Success = false,
                        ErrorMessage = "Failed to get access token for store integration"
                    }
                }
            };
        }

        try
        {
            var cartItems = new List<CartItemRequest>
            {
                new()
                {
                    ExternalProductId = childMetadata.ExternalProductId,
                    Quantity = request.Quantity
                }
            };

            var cartResult = await plugin.AddToCartAsync(
                accessToken,
                shoppingLocation.ExternalLocationId!,
                cartItems,
                cancellationToken);

            if (cartResult != null)
            {
                return new SendToCartResult
                {
                    Success = true,
                    ItemsSent = 1,
                    Details = new List<SendToCartItemResult>
                    {
                        new()
                        {
                            ItemId = itemId,
                            ProductName = childMetadata.Product?.Name ?? "Unknown",
                            Success = true
                        }
                    }
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error adding child product to cart");
            return new SendToCartResult
            {
                Success = false,
                ItemsFailed = 1,
                Details = new List<SendToCartItemResult>
                {
                    new()
                    {
                        ItemId = itemId,
                        ProductName = childMetadata.Product?.Name ?? "Unknown",
                        Success = false,
                        ErrorMessage = ex.Message
                    }
                }
            };
        }

        return new SendToCartResult
        {
            Success = false,
            ItemsFailed = 1,
            Details = new List<SendToCartItemResult>
            {
                new()
                {
                    ItemId = itemId,
                    ProductName = childMetadata.Product?.Name ?? "Unknown",
                    Success = false,
                    ErrorMessage = "Failed to add to cart"
                }
            }
        };
    }

    public async Task<ShoppingListItemDto> AddChildToParentAsync(
        Guid itemId,
        AddChildToParentRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Adding child to parent item {ItemId}", itemId);

        var item = await _context.ShoppingListItems
            .Include(i => i.ShoppingList)
                .ThenInclude(sl => sl!.ShoppingLocation)
            .Include(i => i.Product)
                .ThenInclude(p => p!.ChildProducts)
            .Include(i => i.Product)
                .ThenInclude(p => p!.QuantityUnitPurchase)
            .FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);

        if (item == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingListItem), itemId);
        }

        if (item.Product == null)
        {
            throw new DomainException("Shopping list item does not have a linked parent product");
        }

        Product? childProduct = null;
        var storeId = item.ShoppingList?.ShoppingLocationId ?? Guid.Empty;

        if (request.ProductId.HasValue)
        {
            // Link existing product as child
            childProduct = await _context.Products.FindAsync(new object[] { request.ProductId.Value }, cancellationToken);
            if (childProduct == null)
            {
                throw new EntityNotFoundException(nameof(Product), request.ProductId.Value);
            }

            // Set parent if not already set. A child keeps its stock in its parent's stock unit, so it takes
            // that unit too, unless it already holds stock in another: that would change what the stock
            // means without converting it, so it is left for the household to fix from the product page.
            if (childProduct.ParentProductId == null)
            {
                await ProductHierarchy.EnsureValidParentAsync(_context, childProduct.Id, item.Product.Id, cancellationToken);
                childProduct.ParentProductId = item.Product.Id;

                var holdsStock = await _context.Stock.AnyAsync(s => s.ProductId == childProduct.Id, cancellationToken);
                if (!holdsStock)
                {
                    childProduct.QuantityUnitIdStock = item.Product.QuantityUnitIdStock;
                }
            }
            else if (childProduct.ParentProductId != item.Product.Id)
            {
                throw new DomainException("Product is already a child of a different parent product");
            }

            // Create store metadata if we have store info
            if (!string.IsNullOrEmpty(request.ExternalProductId) && storeId != Guid.Empty)
            {
                var existingMetadata = await _context.Set<ProductStoreMetadata>()
                    .FirstOrDefaultAsync(m => m.ProductId == childProduct.Id && m.ShoppingLocationId == storeId,
                        cancellationToken);

                if (existingMetadata == null)
                {
                    var metadata = new ProductStoreMetadata
                    {
                        Id = Guid.NewGuid(),
                        ProductId = childProduct.Id,
                        ShoppingLocationId = storeId,
                        ExternalProductId = request.ExternalProductId,
                        TenantId = item.TenantId
                    };
                    _context.Set<ProductStoreMetadata>().Add(metadata);
                }
            }
        }
        else if (!string.IsNullOrEmpty(request.ProductName))
        {
            // Create ad-hoc child product
            await ProductHierarchy.EnsureValidParentAsync(_context, null, item.Product.Id, cancellationToken);

            var defaultLocation = await _context.Locations
                .FirstOrDefaultAsync(l => l.Name == "Kitchen", cancellationToken)
                ?? await _context.Locations
                    .OrderBy(l => l.Name)
                    .FirstOrDefaultAsync(cancellationToken);

            if (defaultLocation == null)
            {
                throw new DomainException("Cannot create product: No default location configured");
            }

            // The parent's units: its stock unit, which a child's stock is kept in, and by default the
            // parent's purchase unit and factor, which a brand bought the same way usually shares.
            childProduct = new Product
            {
                Id = Guid.NewGuid(),
                Name = request.ProductName,
                ParentProductId = item.Product.Id,
                LocationId = defaultLocation.Id,
                QuantityUnitIdPurchase = item.Product.QuantityUnitIdPurchase,
                QuantityUnitIdStock = item.Product.QuantityUnitIdStock,
                QuantityUnitFactorPurchaseToStock = item.Product.QuantityUnitFactorPurchaseToStock,
                IsActive = true,
                TenantId = item.TenantId
            };
            _context.Products.Add(childProduct);

            // Create store metadata if we have store info
            if (!string.IsNullOrEmpty(request.ExternalProductId) && storeId != Guid.Empty)
            {
                var metadata = new ProductStoreMetadata
                {
                    Id = Guid.NewGuid(),
                    ProductId = childProduct.Id,
                    ShoppingLocationId = storeId,
                    ExternalProductId = request.ExternalProductId,
                    TenantId = item.TenantId
                };
                _context.Set<ProductStoreMetadata>().Add(metadata);
            }
        }
        else
        {
            throw new DomainException("Either ProductId or ProductName must be provided");
        }

        // Attach the scanned barcode to the child product so future scans recognize it.
        if (!string.IsNullOrWhiteSpace(request.Barcode))
        {
            var barcodeExists = await _context.ProductBarcodes
                .AnyAsync(b => b.Barcode == request.Barcode, cancellationToken);
            if (!barcodeExists)
            {
                _context.ProductBarcodes.Add(new ProductBarcode
                {
                    Id = Guid.NewGuid(),
                    ProductId = childProduct.Id,
                    Barcode = request.Barcode!
                });
            }
        }

        // Add to child purchases
        var purchases = ParseChildPurchases(item.ChildPurchasesJson);
        var existingEntry = purchases.FirstOrDefault(p => p.ChildProductId == childProduct.Id);
        if (existingEntry != null)
        {
            existingEntry.Quantity += request.Quantity;
            existingEntry.PurchasedAt = DateTime.UtcNow;
        }
        else
        {
            purchases.Add(new ChildPurchaseEntry
            {
                ChildProductId = childProduct.Id,
                ChildProductName = childProduct.Name,
                Quantity = request.Quantity,
                ExternalProductId = request.ExternalProductId,
                PurchasedAt = DateTime.UtcNow
            });
        }

        item.ChildPurchasesJson = JsonSerializer.Serialize(purchases);

        // Update parent purchased status
        var totalPurchased = purchases.Sum(p => p.Quantity);
        if (totalPurchased >= item.Amount && !item.IsPurchased)
        {
            item.IsPurchased = true;
            item.PurchasedAt = DateTime.UtcNow;
            item.BestBeforeDate = NormalizeBestBeforeDate(request.BestBeforeDate);
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Added child {ChildId} to parent item {ItemId}",
            childProduct.Id, itemId);

        return await MapItemToDtoWithChildInfo(item, cancellationToken);
    }

    public async Task<List<StoreProductSearchResult>> SearchStoreForChildAsync(
        Guid itemId,
        string query,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Searching store for child products for item {ItemId} with query '{Query}'",
            itemId, query);

        var item = await _context.ShoppingListItems
            .Include(i => i.ShoppingList)
                .ThenInclude(sl => sl!.ShoppingLocation)
            .FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);

        if (item == null)
        {
            throw new EntityNotFoundException(nameof(ShoppingListItem), itemId);
        }

        var shoppingLocation = item.ShoppingList?.ShoppingLocation;
        if (shoppingLocation?.IntegrationType == null)
        {
            return new List<StoreProductSearchResult>();
        }

        try
        {
            var searchRequest = new StoreProductSearchRequest
            {
                Query = query,
                MaxResults = 20
            };

            var storeResults = await _storeIntegrationService.SearchProductsAtStoreAsync(
                shoppingLocation.Id,
                searchRequest,
                cancellationToken);

            // Check if any results are already linked to local products
            var externalIds = storeResults
                .Where(r => !string.IsNullOrEmpty(r.ExternalProductId))
                .Select(r => r.ExternalProductId!)
                .ToList();

            var linkedProducts = await _context.Set<ProductStoreMetadata>()
                .Where(m => m.ShoppingLocationId == shoppingLocation.Id && externalIds.Contains(m.ExternalProductId!))
                .ToDictionaryAsync(m => m.ExternalProductId!, m => m.ProductId, cancellationToken);

            return storeResults.Select(r => new StoreProductSearchResult
            {
                ExternalProductId = r.ExternalProductId ?? string.Empty,
                ProductName = r.Name ?? "Unknown",
                Description = r.Description,
                Price = r.Price,
                PriceUnit = r.PriceUnit,
                Aisle = r.Aisle,
                Department = r.Department,
                ImageUrl = r.ImageUrl,
                Barcode = r.Barcodes.FirstOrDefault()?.Data,
                InStock = r.InStock,
                LinkedProductId = !string.IsNullOrEmpty(r.ExternalProductId) && linkedProducts.TryGetValue(r.ExternalProductId, out var pid)
                    ? pid
                    : null
            }).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to search store for child products");
            return new List<StoreProductSearchResult>();
        }
    }

    #endregion

    #region Child Product Helpers

    private static List<ChildPurchaseEntry> ParseChildPurchases(string? json) =>
        ShoppingListItemQuantities.ParseChildPurchases(json);

    private async Task<string?> GetProductImageUrlAsync(Product product, CancellationToken cancellationToken)
    {
        var image = await _context.ProductImages
            .Where(pi => pi.ProductId == product.Id)
            .OrderByDescending(pi => pi.IsPrimary)
            .ThenBy(pi => pi.SortOrder)
            .FirstOrDefaultAsync(cancellationToken);

        if (image == null)
        {
            return null;
        }

        return _fileUrlService.GetProductImageUrl(
            product.Id, image.Id, image.TenantId,
            image.ExternalThumbnailUrl, image.ExternalUrl, image.FileName);
    }

    private async Task<ShoppingListItemDto> MapItemToDtoWithChildInfo(
        ShoppingListItem item,
        CancellationToken cancellationToken)
    {
        var dto = ShoppingListMapper.ToItemDto(item);

        if (item.ProductId.HasValue)
        {
            // Load all barcodes for this product
            var barcodes = await _context.ProductBarcodes
                .Where(pb => pb.ProductId == item.ProductId.Value)
                .Select(pb => new { pb.Barcode, pb.IsCatalogChild })
                .ToListAsync(cancellationToken);
            dto.Barcodes = barcodes.Where(pb => !pb.IsCatalogChild).Select(pb => pb.Barcode).ToList();
            dto.CatalogChildBarcodes = barcodes.Where(pb => pb.IsCatalogChild).Select(pb => pb.Barcode).ToList();
        }

        if (item.Product != null)
        {
            // Count child products
            var childCount = await _context.Products
                .CountAsync(p => p.ParentProductId == item.ProductId, cancellationToken);

            dto.IsParentProduct = childCount > 0;
            dto.HasChildren = childCount > 0;
            dto.ChildProductCount = childCount;

            // Check if any children have store metadata
            if (childCount > 0 && item.ShoppingList?.ShoppingLocationId != Guid.Empty)
            {
                var storeId = item.ShoppingList?.ShoppingLocationId ?? Guid.Empty;
                if (storeId != Guid.Empty)
                {
                    var childIds = await _context.Products
                        .Where(p => p.ParentProductId == item.ProductId)
                        .Select(p => p.Id)
                        .ToListAsync(cancellationToken);

                    dto.HasChildrenAtStore = await _context.Set<ProductStoreMetadata>()
                        .AnyAsync(m => childIds.Contains(m.ProductId) && m.ShoppingLocationId == storeId,
                            cancellationToken);
                }
            }

            // Parse child purchases; pending ones make it a parent before its children exist.
            if (ApplyChildPurchases(dto, item))
                dto.IsParentProduct = true;
        }
        else if (ApplyChildPurchases(dto, item))
        {
            // An item for a catalog product the household has no copy of yet, with pending children.
            dto.IsParentProduct = true;
        }

        return dto;
    }

    /// <summary>Copies an item's child purchases onto its DTO; false when it has none.</summary>
    private static bool ApplyChildPurchases(ShoppingListItemDto dto, ShoppingListItem item)
    {
        var purchases = ParseChildPurchases(item.ChildPurchasesJson);
        dto.ChildPurchases = purchases;
        dto.ChildPurchasedQuantity = purchases.Sum(p => p.Quantity);
        return purchases.Count > 0;
    }

    #endregion
}
