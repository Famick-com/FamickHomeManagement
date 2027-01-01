using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.DTOs.Recipes;
using Famick.HomeManagement.Core.DTOs.Stock;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Helpers;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Famick.HomeManagement.Infrastructure.Services;

public class StockService : IStockService
{
    private readonly HomeManagementDbContext _context;
    private readonly ITenantProvider _tenantProvider;
    private readonly IFileUrlService _fileUrlService;
    private readonly int _defaultExpiryWarningDays;

    public StockService(
        HomeManagementDbContext context,
        ITenantProvider tenantProvider,
        IFileUrlService fileUrlService,
        IOptions<NotificationSettings> notificationSettings)
    {
        _context = context;
        _tenantProvider = tenantProvider;
        _fileUrlService = fileUrlService;
        _defaultExpiryWarningDays = notificationSettings.Value.DefaultExpiryWarningDays;
    }

    /// <summary>
    /// How many days ahead counts as due soon for <paramref name="product"/>, the same number the
    /// expiry summary uses (#296).
    /// </summary>
    private int ExpiryWarningDays(Product? product) =>
        ExpiryWarning.DaysFor(product?.ExpiryWarningDays, _defaultExpiryWarningDays);

    public async Task<StockEntryDto> AddStockAsync(AddStockRequest request, CancellationToken cancellationToken = default)
    {
        // Requests are checked against this already; an amount derived here (moving a shopping
        // purchase to stock multiplies it by the product's unit factor) may not be.
        if (request.Amount > StockAmounts.MaxValue || request.Price > StockAmounts.MaxValue)
        {
            throw new BusinessRuleViolationException("StockAmountTooLarge",
                StockAmounts.TooLargeMessage);
        }

        // Validate product exists
        var product = await _context.Products
            .Include(p => p.QuantityUnitStock)
            .Include(p => p.Barcodes)
            .FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);

        if (product == null)
        {
            throw new EntityNotFoundException(nameof(Product), request.ProductId);
        }

        // Validate location if provided
        if (request.LocationId.HasValue)
        {
            var locationExists = await _context.Locations
                .AnyAsync(l => l.Id == request.LocationId.Value, cancellationToken);
            if (!locationExists)
            {
                throw new EntityNotFoundException(nameof(Location), request.LocationId.Value);
            }
        }

        var entry = new StockEntry
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantProvider.TenantId ?? throw new InvalidOperationException("Tenant ID not set"),
            ProductId = request.ProductId,
            Amount = request.Amount,
            BestBeforeDate = DateNormalization.ToUtcCalendarDate(request.BestBeforeDate),
            PurchasedDate = request.PurchasedDate ?? DateTime.UtcNow,
            StockId = Guid.NewGuid().ToString(),
            Price = request.Price,
            Open = false,
            LocationId = request.LocationId ?? product.LocationId,
            ShoppingLocationId = request.ShoppingLocationId,
            Note = request.Note
        };

        _context.Stock.Add(entry);

        // Create stock log entry
        var log = CreateStockLog(entry, "purchase", request.Amount);
        _context.StockLog.Add(log);

        await _context.SaveChangesAsync(cancellationToken);

        return await GetByIdAsync(entry.Id, cancellationToken)
            ?? throw new InvalidOperationException("Failed to retrieve created stock entry");
    }

    public async Task<List<StockEntryDto>> AddStockBatchAsync(AddStockBatchRequest request, CancellationToken cancellationToken = default)
    {
        // Validate product exists
        var product = await _context.Products
            .Include(p => p.QuantityUnitStock)
            .Include(p => p.Barcodes)
            .FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);

        if (product == null)
        {
            throw new EntityNotFoundException(nameof(Product), request.ProductId);
        }

        // Validate location if provided
        if (request.LocationId.HasValue)
        {
            var locationExists = await _context.Locations
                .AnyAsync(l => l.Id == request.LocationId.Value, cancellationToken);
            if (!locationExists)
            {
                throw new EntityNotFoundException(nameof(Location), request.LocationId.Value);
            }
        }

        var tenantId = _tenantProvider.TenantId ?? throw new InvalidOperationException("Tenant ID not set");
        // A UTC time is kept as it is: entries are used up in the order they were bought. Older
        // mobile installs send the day it was bought as a local date, which PostgreSQL won't take.
        var purchasedDate = request.PurchasedDate is { Kind: DateTimeKind.Utc } utc
            ? utc
            : DateNormalization.ToUtcCalendarDate(request.PurchasedDate) ?? DateTime.UtcNow;
        var locationId = request.LocationId ?? product.LocationId;
        var entries = new List<StockEntry>();

        // Create individual entries, each of its own amount (1 when not given)
        if (request.IndividualItems?.Count > 0)
        {
            foreach (var item in request.IndividualItems)
            {
                var amount = item.Amount ?? 1;
                var entry = new StockEntry
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    ProductId = request.ProductId,
                    Amount = amount,
                    BestBeforeDate = DateNormalization.ToUtcCalendarDate(item.BestBeforeDate),
                    PurchasedDate = purchasedDate,
                    StockId = Guid.NewGuid().ToString(),
                    Price = request.Price,
                    Open = false,
                    LocationId = locationId,
                    ShoppingLocationId = request.ShoppingLocationId,
                    Note = item.Note ?? request.Note
                };

                entries.Add(entry);
                _context.Stock.Add(entry);

                var log = CreateStockLog(entry, "purchase", amount);
                _context.StockLog.Add(log);
            }
        }

        // Create bulk entry if specified
        if (request.BulkAmount.HasValue && request.BulkAmount > 0)
        {
            var entry = new StockEntry
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                ProductId = request.ProductId,
                Amount = request.BulkAmount.Value,
                BestBeforeDate = DateNormalization.ToUtcCalendarDate(request.BulkBestBeforeDate),
                PurchasedDate = purchasedDate,
                StockId = Guid.NewGuid().ToString(),
                Price = request.Price,
                Open = false,
                LocationId = locationId,
                ShoppingLocationId = request.ShoppingLocationId,
                Note = request.Note
            };

            entries.Add(entry);
            _context.Stock.Add(entry);

            var log = CreateStockLog(entry, "purchase", request.BulkAmount.Value);
            _context.StockLog.Add(log);
        }

        await _context.SaveChangesAsync(cancellationToken);

        // Return the created entries with full product info
        var createdIds = entries.Select(e => e.Id).ToList();
        var result = new List<StockEntryDto>();
        foreach (var id in createdIds)
        {
            var dto = await GetByIdAsync(id, cancellationToken);
            if (dto != null) result.Add(dto);
        }

        return result;
    }

    public async Task<StockEntryDto?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var entry = await _context.Stock
            .Include(s => s.Product)
                .ThenInclude(p => p!.QuantityUnitStock)
            .Include(s => s.Product)
                .ThenInclude(p => p!.Barcodes)
            .Include(s => s.Location)
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (entry == null) return null;

        return MapToDto(entry);
    }

    public async Task<List<StockEntryDto>> ListAsync(StockFilterRequest? filter = null, CancellationToken cancellationToken = default)
    {
        var query = _context.Stock
            .Include(s => s.Product)
                .ThenInclude(p => p!.QuantityUnitStock)
            .Include(s => s.Product)
                .ThenInclude(p => p!.Barcodes)
            .Include(s => s.Location)
            .AsQueryable();

        if (filter != null)
        {
            if (filter.ProductId.HasValue)
                query = query.Where(s => s.ProductId == filter.ProductId.Value);

            if (filter.LocationId.HasValue)
                query = query.Where(s => s.LocationId == filter.LocationId.Value);

            if (filter.Open.HasValue)
                query = query.Where(s => s.Open == filter.Open.Value);

            if (filter.ExpiredOnly == true)
                query = query.Where(s => s.BestBeforeDate.HasValue && s.BestBeforeDate.Value < DateTime.UtcNow);

            if (filter.ExpiringWithinDays.HasValue)
            {
                var expiryDate = DateTime.UtcNow.AddDays(filter.ExpiringWithinDays.Value);
                query = query.Where(s => s.BestBeforeDate.HasValue && s.BestBeforeDate.Value <= expiryDate);
            }

            if (!string.IsNullOrWhiteSpace(filter.SearchTerm))
            {
                var term = filter.SearchTerm.ToLower();
                query = query.Where(s => s.Product != null && s.Product.Name.ToLower().Contains(term));
            }

            // Sorting
            query = filter.SortBy?.ToLower() switch
            {
                "amount" => filter.Descending ? query.OrderByDescending(s => s.Amount) : query.OrderBy(s => s.Amount),
                "bestbeforedate" => filter.Descending ? query.OrderByDescending(s => s.BestBeforeDate) : query.OrderBy(s => s.BestBeforeDate),
                "purchaseddate" => filter.Descending ? query.OrderByDescending(s => s.PurchasedDate) : query.OrderBy(s => s.PurchasedDate),
                "productname" => filter.Descending ? query.OrderByDescending(s => s.Product!.Name) : query.OrderBy(s => s.Product!.Name),
                _ => query.OrderBy(s => s.BestBeforeDate).ThenBy(s => s.PurchasedDate) // Default: FEFO then FIFO
            };
        }
        else
        {
            query = query.OrderBy(s => s.BestBeforeDate).ThenBy(s => s.PurchasedDate);
        }

        var entries = await query.ToListAsync(cancellationToken);
        return entries.Select(MapToDto).ToList();
    }

    public async Task<List<StockEntryDto>> GetByProductAsync(Guid productId, CancellationToken cancellationToken = default)
    {
        return await ListAsync(new StockFilterRequest { ProductId = productId }, cancellationToken);
    }

    public async Task<List<StockEntryDto>> GetByLocationAsync(Guid locationId, CancellationToken cancellationToken = default)
    {
        return await ListAsync(new StockFilterRequest { LocationId = locationId }, cancellationToken);
    }

    public async Task<List<StockEntryDto>> GetByProductAndLocationAsync(Guid productId, Guid locationId, CancellationToken cancellationToken = default)
    {
        return await ListAsync(new StockFilterRequest { ProductId = productId, LocationId = locationId }, cancellationToken);
    }

    public async Task<StockEntryDto> AdjustStockAsync(Guid id, AdjustStockRequest request, CancellationToken cancellationToken = default)
    {
        var entry = await _context.Stock
            .Include(s => s.Product)
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (entry == null)
        {
            throw new EntityNotFoundException(nameof(StockEntry), id);
        }

        // Log old values
        var oldLog = CreateStockLog(entry, "stock-edit-old", entry.Amount);
        _context.StockLog.Add(oldLog);

        // Update entry
        var oldAmount = entry.Amount;
        entry.Amount = request.Amount;

        // Null means unchanged; only the Clear flags remove a value (see AdjustStockRequest).
        if (request.ClearBestBeforeDate)
            entry.BestBeforeDate = null;
        else if (request.BestBeforeDate.HasValue)
            entry.BestBeforeDate = DateNormalization.ToUtcCalendarDate(request.BestBeforeDate);

        if (request.ClearLocation)
            entry.LocationId = null;
        else if (request.LocationId.HasValue)
            entry.LocationId = request.LocationId;

        if (request.Note != null)
            entry.Note = request.Note;

        entry.UpdatedAt = DateTime.UtcNow;

        // Log new values
        var newLog = CreateStockLog(entry, "stock-edit-new", entry.Amount);
        newLog.CorrelationId = oldLog.CorrelationId;
        _context.StockLog.Add(newLog);

        await _context.SaveChangesAsync(cancellationToken);

        return await GetByIdAsync(id, cancellationToken)
            ?? throw new InvalidOperationException("Failed to retrieve updated stock entry");
    }

    public Task<StockEntryDto> OpenProductAsync(Guid id, OpenProductRequest request, CancellationToken cancellationToken = default) =>
        OpenAsync(id, request.TrackingMode, request.RemainingAmount, cancellationToken);

    public Task<StockEntryDto> OpenUnusedAsync(Guid id, CancellationToken cancellationToken = default) =>
        OpenAsync(id, OpenTrackingMode.Count, null, cancellationToken);

    /// <param name="remainingAmount">What's left after opening, or null to leave the amount as it is.</param>
    private async Task<StockEntryDto> OpenAsync(
        Guid id, OpenTrackingMode trackingMode, decimal? remainingAmount, CancellationToken cancellationToken)
    {
        var entry = await _context.Stock
            .Include(s => s.Product)
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (entry != null && remainingAmount == null)
        {
            // An entry this request already read keeps the values it had then
            await _context.Entry(entry).ReloadAsync(cancellationToken);
        }

        if (entry == null || _context.Entry(entry).State == EntityState.Detached)
        {
            throw new EntityNotFoundException(nameof(StockEntry), id);
        }

        if (entry.Open)
        {
            throw new InvalidOperationException("Stock entry is already open");
        }

        // Store original amount before opening
        entry.OriginalAmount = entry.Amount;
        entry.Open = true;
        entry.OpenedDate = DateTime.UtcNow;
        entry.OpenTrackingMode = trackingMode;
        entry.Amount = remainingAmount ?? entry.Amount;
        entry.UpdatedAt = DateTime.UtcNow;

        // Create log entry
        var log = CreateStockLog(entry, "product-opened", entry.Amount);
        _context.StockLog.Add(log);

        await _context.SaveChangesAsync(cancellationToken);

        return await GetByIdAsync(id, cancellationToken)
            ?? throw new InvalidOperationException("Failed to retrieve updated stock entry");
    }

    public async Task<StockOverviewItemDto?> ConsumeStockAsync(Guid id, ConsumeStockRequest request, StockOverviewFilterRequest? filter = null, CancellationToken cancellationToken = default)
    {
        var entry = await _context.Stock
            .Include(s => s.Product)
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (entry == null)
        {
            throw new EntityNotFoundException(nameof(StockEntry), id);
        }

        var consumeAmount = request.Amount ?? entry.Amount;

        if (consumeAmount > entry.Amount)
        {
            throw new InsufficientStockException(entry.ProductId, consumeAmount, entry.Amount);
        }

        // Create log entry
        var log = CreateStockLog(entry, "consume", -consumeAmount);
        log.Spoiled = request.Spoiled ? 1 : 0;
        log.RecipeId = request.RecipeId;
        log.UsedDate = DateTime.UtcNow;
        _context.StockLog.Add(log);

        if (consumeAmount >= entry.Amount)
        {
            // Remove the entire entry
            _context.Stock.Remove(entry);
        }
        else
        {
            // Reduce the amount
            entry.Amount -= consumeAmount;
            entry.UpdatedAt = DateTime.UtcNow;
        }

        // Read the product off the entry before saving — the entry may be gone afterwards.
        var productId = entry.ProductId;

        await _context.SaveChangesAsync(cancellationToken);

        return await GetOverviewItemAsync(productId, filter, cancellationToken);
    }

    public async Task<StockOverviewItemDto?> DeleteAsync(Guid id, StockOverviewFilterRequest? filter = null, CancellationToken cancellationToken = default)
    {
        var entry = await _context.Stock.FindAsync(new object[] { id }, cancellationToken);

        if (entry == null)
        {
            throw new EntityNotFoundException(nameof(StockEntry), id);
        }

        // Create inventory correction log
        var log = CreateStockLog(entry, "inventory-correction", -entry.Amount);
        _context.StockLog.Add(log);

        // Read the product off the entry before saving — the entry is gone afterwards.
        var productId = entry.ProductId;

        _context.Stock.Remove(entry);
        await _context.SaveChangesAsync(cancellationToken);

        return await GetOverviewItemAsync(productId, filter, cancellationToken);
    }

    private StockLog CreateStockLog(StockEntry entry, string transactionType, decimal amount)
    {
        var userId = _tenantProvider.UserId;
        if (!userId.HasValue)
        {
            throw new InvalidOperationException(
                $"User ID not available from authentication context. " +
                $"TenantId={_tenantProvider.TenantId}, TransactionType={transactionType}, ProductId={entry.ProductId}. " +
                $"This may indicate an expired or invalid authentication token - try logging out and back in.");
        }

        return new StockLog
        {
            Id = Guid.NewGuid(),
            TenantId = entry.TenantId,
            ProductId = entry.ProductId,
            Amount = amount,
            BestBeforeDate = entry.BestBeforeDate,
            PurchasedDate = entry.PurchasedDate,
            StockId = entry.StockId,
            TransactionType = transactionType,
            Price = entry.Price,
            LocationId = entry.LocationId,
            ShoppingLocationId = entry.ShoppingLocationId,
            StockRowId = entry.Id,
            OpenedDate = entry.OpenedDate,
            CorrelationId = Guid.NewGuid().ToString(),
            Note = entry.Note,
            UserId = userId.Value
        };
    }

    private StockEntryDto MapToDto(StockEntry entry)
    {
        return new StockEntryDto
        {
            Id = entry.Id,
            ProductId = entry.ProductId,
            ExpiryWarningDays = ExpiryWarningDays(entry.Product),
            ProductName = entry.Product?.Name ?? string.Empty,
            ProductBarcode = entry.Product?.Barcodes?.FirstOrDefault()?.Barcode,
            Amount = entry.Amount,
            BestBeforeDate = entry.BestBeforeDate,
            PurchasedDate = entry.PurchasedDate,
            StockId = entry.StockId,
            Price = entry.Price,
            Open = entry.Open,
            OpenedDate = entry.OpenedDate,
            OpenTrackingMode = entry.OpenTrackingMode,
            OriginalAmount = entry.OriginalAmount,
            LocationId = entry.LocationId,
            LocationName = entry.Location?.Name,
            ShoppingLocationId = entry.ShoppingLocationId,
            Note = entry.Note,
            QuantityUnitName = entry.Product?.QuantityUnitStock?.Name ?? string.Empty,
            CreatedAt = entry.CreatedAt,
            UpdatedAt = entry.UpdatedAt ?? entry.CreatedAt
        };
    }

    public async Task<StockStatisticsDto> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        var today = DateTime.UtcNow.Date;

        // Get all stock entries with product info for statistics
        var stockEntries = await _context.Stock
            .Include(s => s.Product)
                .ThenInclude(p => p!.ParentProduct)
            .Include(s => s.Product)
                .ThenInclude(p => p!.QuantityUnitStock)
            .ToListAsync(cancellationToken);

        // Get all parent products (products with children)
        var parentProducts = await _context.Products
            .Include(p => p.ChildProducts)
            .Include(p => p.QuantityUnitStock)
            .Where(p => p.ChildProducts.Any())
            .ToListAsync(cancellationToken);

        var parentProductIds = parentProducts.Select(p => p.Id).ToHashSet();
        var childProductIds = stockEntries
            .Where(s => s.Product?.ParentProductId != null)
            .Select(s => s.ProductId)
            .Distinct()
            .ToHashSet();

        // Count for parent products (aggregate the stock the parent owns, children's and its own)
        var parentStats = parentProducts.Select(parent =>
        {
            var ownedStock = stockEntries.Where(s => OwnsStockOf(parent, s.ProductId)).ToList();

            if (ownedStock.Count == 0)
                return (Counted: false, HasExpired: false, IsDueSoon: false, IsBelowMin: false, TotalValue: 0m);

            var totalAmount = AmountInParentStockUnit(parent, ownedStock);
            var minStock = parent.MinStockAmount;

            return (
                Counted: true,
                HasExpired: ownedStock.Any(s => s.BestBeforeDate.HasValue && s.BestBeforeDate.Value < today),
                // Each entry by its own product's warning days, as the expiry summary judges it.
                IsDueSoon: ownedStock.Any(s => s.BestBeforeDate.HasValue
                    && ExpiryWarning.IsDueSoon(s.BestBeforeDate.Value, today, ExpiryWarningDays(s.Product))),
                IsBelowMin: minStock > 0 && totalAmount < minStock,
                TotalValue: ownedStock.Sum(s => (s.Price ?? 0) * s.Amount)
            );
        }).Where(x => x.Counted).ToList();

        // Count for standalone products (not a child, not a parent)
        var standaloneGroups = stockEntries
            .Where(s => !childProductIds.Contains(s.ProductId) && !parentProductIds.Contains(s.ProductId))
            .GroupBy(s => s.ProductId)
            .Select(g => new
            {
                ProductId = g.Key,
                TotalAmount = g.Sum(s => s.Amount),
                TotalValue = g.Sum(s => (s.Price ?? 0) * s.Amount),
                MinStockAmount = g.First().Product?.MinStockAmount ?? 0,
                HasExpired = g.Any(s => s.BestBeforeDate.HasValue && s.BestBeforeDate.Value < today),
                IsDueSoon = g.Any(s => s.BestBeforeDate.HasValue
                    && ExpiryWarning.IsDueSoon(s.BestBeforeDate.Value, today, ExpiryWarningDays(g.First().Product)))
            })
            .ToList();

        // Combine counts
        var totalProductCount = parentStats.Count + standaloneGroups.Count;
        var totalStockValue = parentStats.Sum(p => p.TotalValue) + standaloneGroups.Sum(p => p.TotalValue);
        var expiredCount = parentStats.Count(p => p.HasExpired) + standaloneGroups.Count(p => p.HasExpired);
        var dueSoonCount = parentStats.Count(p => p.IsDueSoon && !p.HasExpired) + standaloneGroups.Count(p => p.IsDueSoon && !p.HasExpired);
        var belowMinCount = parentStats.Count(p => p.IsBelowMin) + standaloneGroups.Count(p => p.MinStockAmount > 0 && p.TotalAmount < p.MinStockAmount);

        return new StockStatisticsDto
        {
            TotalProductCount = totalProductCount,
            TotalStockValue = totalStockValue,
            ExpiredCount = expiredCount,
            OverdueCount = 0, // TODO: Implement based on product's DefaultConsumeWithinDays
            DueSoonCount = dueSoonCount,
            BelowMinStockCount = belowMinCount
        };
    }

    public async Task<List<StockOverviewItemDto>> GetOverviewAsync(StockOverviewFilterRequest? filter = null, CancellationToken cancellationToken = default)
    {
        var today = DateTime.UtcNow.Date;

        var query = _context.Stock
            .Include(s => s.Product)
                .ThenInclude(p => p!.QuantityUnitStock)
            .Include(s => s.Product)
                .ThenInclude(p => p!.ProductGroup)
            .Include(s => s.Product)
                .ThenInclude(p => p!.ParentProduct)
            .Include(s => s.Product)
                .ThenInclude(p => p!.ChildProducts)
            .Include(s => s.Product)
                .ThenInclude(p => p!.Images)
            .Include(s => s.Location)
            .AsQueryable();

        // Apply location filter
        if (filter?.LocationId.HasValue == true)
            query = query.Where(s => s.LocationId == filter.LocationId.Value);

        // Apply product group filter
        if (filter?.ProductGroupId.HasValue == true)
            query = query.Where(s => s.Product != null && s.Product.ProductGroupId == filter.ProductGroupId.Value);

        // Apply search filter
        if (!string.IsNullOrWhiteSpace(filter?.SearchTerm))
        {
            var term = filter.SearchTerm.ToLower();
            query = query.Where(s => s.Product != null && s.Product.Name.ToLower().Contains(term));
        }

        var entries = await query.ToListAsync(cancellationToken);

        // Get all products that are parents (have children with stock)
        var productsWithChildren = await _context.Products
            .Include(p => p.ChildProducts)
            .Include(p => p.QuantityUnitStock)
            .Include(p => p.ProductGroup)
            .Include(p => p.Images)
            .Where(p => p.ChildProducts.Any())
            .ToListAsync(cancellationToken);

        // Get child product IDs that have a parent
        var childProductIds = entries
            .Where(s => s.Product?.ParentProductId != null)
            .Select(s => s.ProductId)
            .Distinct()
            .ToHashSet();

        // Group stock entries by product
        var stockByProduct = entries
            .GroupBy(s => s.ProductId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var result = new List<StockOverviewItemDto>();

        // Process parent products (aggregate the stock they own — their children's and their own)
        foreach (var parent in productsWithChildren)
        {
            var ownedStockEntries = entries.Where(s => OwnsStockOf(parent, s.ProductId)).ToList();

            if (ownedStockEntries.Count == 0)
                continue; // Nothing stocked anywhere under this parent, skip

            result.Add(BuildParentItem(parent, ownedStockEntries, today));
        }

        // Process standalone products (not a child of any parent)
        var standaloneProductGroups = entries
            .Where(s => !childProductIds.Contains(s.ProductId))
            .GroupBy(s => s.ProductId)
            .Select(g =>
            {
                // Skip if this product is a parent (already processed above)
                if (productsWithChildren.Any(p => p.Id == g.Key))
                    return null;

                return BuildStandaloneItem(g.Key, g.First().Product, g.ToList(), today);
            })
            .Where(x => x != null)
            .Cast<StockOverviewItemDto>()
            .ToList();

        result.AddRange(standaloneProductGroups);

        // Apply status filter
        if (!string.IsNullOrWhiteSpace(filter?.Status))
        {
            result = filter.Status.ToLower() switch
            {
                "expired" => result.Where(p => p.IsExpired).ToList(),
                "duesoon" => result.Where(p => p.IsDueSoon).ToList(),
                "belowminstock" => result.Where(p => p.IsBelowMinStock).ToList(),
                _ => result
            };
        }

        // Apply sorting
        result = filter?.SortBy?.ToLower() switch
        {
            "productname" => filter.Descending ? result.OrderByDescending(p => p.ProductName).ToList() : result.OrderBy(p => p.ProductName).ToList(),
            "amount" => filter.Descending ? result.OrderByDescending(p => p.TotalAmount).ToList() : result.OrderBy(p => p.TotalAmount).ToList(),
            "nextduedate" => filter.Descending ? result.OrderByDescending(p => p.NextDueDate).ToList() : result.OrderBy(p => p.NextDueDate).ToList(),
            "value" => filter.Descending ? result.OrderByDescending(p => p.TotalValue).ToList() : result.OrderBy(p => p.TotalValue).ToList(),
            _ => result.OrderBy(p => p.NextDueDate ?? DateTime.MaxValue).ThenBy(p => p.ProductName).ToList()
        };

        return result;
    }

    public async Task<List<StockLogDto>> GetLogAsync(int? limit = 50, CancellationToken cancellationToken = default)
    {
        var query = _context.StockLog
            .Include(l => l.Product)
            .Include(l => l.Location)
            .OrderByDescending(l => l.CreatedAt)
            .AsQueryable();

        if (limit.HasValue)
            query = query.Take(limit.Value);

        var logs = await query.ToListAsync(cancellationToken);

        var recipeIds = logs.Where(l => l.RecipeId.HasValue).Select(l => l.RecipeId!.Value).Distinct().ToList();
        var recipeNames = recipeIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _context.Recipes
                .Where(r => recipeIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.Name, cancellationToken);

        return logs.Select(l => new StockLogDto
        {
            Id = l.Id,
            ProductId = l.ProductId,
            ProductName = l.Product?.Name ?? string.Empty,
            Amount = l.Amount,
            TransactionType = l.TransactionType,
            CreatedAt = l.CreatedAt,
            LocationName = l.Location?.Name,
            Note = l.Note,
            Spoiled = l.Spoiled == 1,
            RecipeId = l.RecipeId,
            RecipeName = l.RecipeId is { } recipeId ? recipeNames.GetValueOrDefault(recipeId) : null
        }).ToList();
    }

    public async Task<StockOverviewItemDto?> QuickConsumeAsync(QuickConsumeRequest request, StockOverviewFilterRequest? filter = null, CancellationToken cancellationToken = default)
    {
        // The overview folds a variant's stock into its parent's row, so a quick action can arrive
        // carrying a parent's product id even though the parent holds no stock of its own. Consume
        // from the same entries that row was built from.
        var sourceProductIds = await ResolveStockSourceProductIdsAsync(request.ProductId, cancellationToken);

        // Get stock entries for product, ordered by FEFO (First Expire First Out)
        var entries = await _context.Stock
            .Include(s => s.Product)
            .Where(s => sourceProductIds.Contains(s.ProductId))
            .OrderBy(s => s.Open ? 0 : 1) // Opened first
            .ThenBy(s => s.BestBeforeDate ?? DateTime.MaxValue) // Then earliest expiry
            .ThenBy(s => s.PurchasedDate) // Then FIFO
            .ToListAsync(cancellationToken);

        if (entries.Count == 0)
        {
            throw new EntityNotFoundException(nameof(Product), request.ProductId);
        }

        if (request.ConsumeAll)
        {
            // Consume all entries
            foreach (var entry in entries)
            {
                var log = CreateStockLog(entry, "consume", -entry.Amount);
                if (request.Spoiled) log.Spoiled = 1;
                _context.StockLog.Add(log);
                _context.Stock.Remove(entry);
            }
        }
        else
        {
            // Consume specified amount using FEFO
            var remainingToConsume = request.Amount;
            foreach (var entry in entries)
            {
                if (remainingToConsume <= 0) break;

                var consumeFromThis = Math.Min(remainingToConsume, entry.Amount);
                var log = CreateStockLog(entry, "consume", -consumeFromThis);
                if (request.Spoiled) log.Spoiled = 1;
                _context.StockLog.Add(log);

                if (consumeFromThis >= entry.Amount)
                {
                    _context.Stock.Remove(entry);
                }
                else
                {
                    entry.Amount -= consumeFromThis;
                    entry.UpdatedAt = DateTime.UtcNow;
                }

                remainingToConsume -= consumeFromThis;
            }

            if (remainingToConsume > 0)
            {
                var totalAvailable = entries.Sum(e => e.Amount);
                throw new InsufficientStockException(request.ProductId, request.Amount, totalAvailable);
            }
        }

        await _context.SaveChangesAsync(cancellationToken);

        return await GetOverviewItemAsync(request.ProductId, filter, cancellationToken);
    }

    public async Task<StockOverviewItemDto?> QuickAddAsync(Guid productId, decimal amount = 1, DateTime? bestBeforeDate = null, StockOverviewFilterRequest? filter = null, CancellationToken cancellationToken = default)
    {
        var product = await _context.Products
            .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);

        if (product == null)
        {
            throw new EntityNotFoundException(nameof(Product), productId);
        }

        var request = new AddStockRequest
        {
            ProductId = productId,
            Amount = amount,
            LocationId = product.LocationId,
            PurchasedDate = DateTime.UtcNow,
            BestBeforeDate = bestBeforeDate.HasValue
                ? DateTime.SpecifyKind(bestBeforeDate.Value.Date, DateTimeKind.Utc)
                : (product.DefaultBestBeforeDays > 0
                    ? DateTime.UtcNow.AddDays(product.DefaultBestBeforeDays)
                    : null)
        };

        await AddStockAsync(request, cancellationToken);

        return await GetOverviewItemAsync(productId, filter, cancellationToken);
    }

    /// <summary>
    /// Builds the single stock-overview row that owns <paramref name="productId"/>.
    ///
    /// Two things make this more than a filtered GetOverviewAsync:
    ///  - A child variant has no row of its own — its stock is folded into its parent — so the
    ///    row owner is resolved first and the parent's row is returned for a child's product id.
    ///  - A row only exists while the owner holds stock. Once the last entry is gone there is no
    ///    row to show, and this returns null so callers can drop it.
    ///
    /// Unlike GetOverviewAsync this touches only the owner's own rows, so it is a couple of
    /// indexed lookups rather than a scan of the tenant's whole stock table.
    /// </summary>
    public async Task<StockOverviewItemDto?> GetOverviewItemAsync(Guid productId, StockOverviewFilterRequest? filter = null, CancellationToken cancellationToken = default)
    {
        var today = DateTime.UtcNow.Date;

        var product = await LoadProductForOverviewAsync(productId, cancellationToken);
        if (product == null)
            return null;

        // Children are folded into their parent, so the row belongs to the parent.
        var owner = product;
        if (product.ParentProductId.HasValue)
        {
            owner = await LoadProductForOverviewAsync(product.ParentProductId.Value, cancellationToken);
            if (owner == null)
                return null;
        }

        var isParent = owner.ChildProducts.Count > 0;

        // A parent's row covers its children's stock and anything held against the parent itself.
        var ownerIds = StockSourceProductIds(owner);

        // Same narrowing GetOverviewAsync applies, so a patched row agrees with a full reload.
        // Status and SearchTerm are deliberately ignored: they decide list membership, not content.
        var query = _context.Stock
            .Include(s => s.Product)
                .ThenInclude(p => p!.QuantityUnitStock)
            .Include(s => s.Product)
                .ThenInclude(p => p!.Images)
            .Where(s => ownerIds.Contains(s.ProductId));

        if (filter?.LocationId.HasValue == true)
            query = query.Where(s => s.LocationId == filter.LocationId.Value);

        if (filter?.ProductGroupId.HasValue == true)
            query = query.Where(s => s.Product != null && s.Product.ProductGroupId == filter.ProductGroupId.Value);

        var entries = await query.ToListAsync(cancellationToken);

        // No stock left means no row — the caller should remove it rather than show a zero.
        if (entries.Count == 0)
            return null;

        return isParent
            ? BuildParentItem(owner, entries, today)
            : BuildStandaloneItem(owner.Id, owner, entries, today);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A line converts to its product's stock unit first, as the recipe's stock check does. A line for a
    /// generic product draws on its children's entries too, in their own units, and a child whose unit
    /// doesn't convert is passed over. Lines for a child go first, since only that child's stock will do
    /// for them. Everything is saved at once, so the recipe is consumed whole or not at all.
    /// </remarks>
    public async Task<ConsumeRecipeResultDto> ConsumeForRecipeAsync(Guid recipeId, ConsumeRecipeRequest request, CancellationToken cancellationToken = default)
    {
        if (!await _context.Recipes.AnyAsync(r => r.Id == recipeId, cancellationToken))
        {
            throw new EntityNotFoundException(nameof(Recipe), recipeId);
        }

        var lines = request.Lines;
        var productIds = lines.Select(l => l.ProductId).Distinct().ToList();
        var products = await _context.Products
            .Where(p => productIds.Contains(p.Id) || (p.ParentProductId != null && productIds.Contains(p.ParentProductId.Value)))
            .ToDictionaryAsync(p => p.Id, cancellationToken);
        foreach (var id in productIds.Where(id => !products.ContainsKey(id)))
        {
            throw new EntityNotFoundException(nameof(Product), id);
        }

        var stockedIds = products.Keys.ToList();
        var entries = await _context.Stock
            .Where(s => stockedIds.Contains(s.ProductId))
            .OrderBy(s => s.Open ? 0 : 1)
            .ThenBy(s => s.BestBeforeDate ?? DateTime.MaxValue)
            .ThenBy(s => s.PurchasedDate)
            .ToListAsync(cancellationToken);

        var unitIds = lines.Where(l => l.QuantityUnitId.HasValue).Select(l => l.QuantityUnitId!.Value)
            .Concat(products.Values.Select(p => p.QuantityUnitIdStock))
            .Distinct()
            .ToList();
        var units = await _context.QuantityUnits
            .Where(u => unitIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, cancellationToken);

        // One correlation id for the lot, so the journal can tell which rows one meal made.
        var correlationId = Guid.NewGuid().ToString();
        var now = DateTime.UtcNow;
        var results = new ConsumedIngredientDto[lines.Count];
        var order = Enumerable.Range(0, lines.Count)
            .OrderBy(i => products[lines[i].ProductId].ParentProductId == null ? 1 : 0);
        foreach (var i in order)
        {
            var line = lines[i];
            var product = products[line.ProductId];
            var required = ProductUnits.ToStock(product, line.QuantityUnitId, line.Amount, units)
                ?? throw new BusinessRuleViolationException("RecipeConsumeUnit",
                    $"The amount for {product.Name} is in a unit that doesn't convert to its stock unit. Send it in the stock unit instead.");

            var remaining = required;
            foreach (var entry in entries)
            {
                if (remaining <= 0)
                    break;

                // How much of the product's stock unit one of the entry's units is.
                var perUnit = entry.ProductId == product.Id ? 1m
                    : products[entry.ProductId].ParentProductId == product.Id
                        ? ProductUnits.ChildToParentStock(product, products[entry.ProductId], 1m, units)
                        : null;
                if (entry.Amount <= 0 || perUnit is not > 0)
                    continue;

                var available = entry.Amount * perUnit.Value;
                var taken = Math.Min(available, remaining);
                var fromEntry = taken == available ? entry.Amount : Math.Min(ProductUnits.Tidy(taken / perUnit.Value), entry.Amount);
                if (fromEntry <= 0)
                    continue;

                var log = CreateStockLog(entry, "consume", -fromEntry);
                log.RecipeId = recipeId;
                log.UsedDate = now;
                log.CorrelationId = correlationId;
                _context.StockLog.Add(log);

                entry.Amount -= fromEntry;
                if (entry.Amount <= 0)
                {
                    _context.Stock.Remove(entry);
                }
                else
                {
                    entry.UpdatedAt = now;
                }

                remaining -= taken;
            }

            remaining = Math.Max(remaining, 0);
            var unitId = line.QuantityUnitId ?? product.QuantityUnitIdStock;
            results[i] = new ConsumedIngredientDto
            {
                ProductId = product.Id,
                ProductName = product.Name,
                QuantityUnitId = line.QuantityUnitId,
                QuantityUnitName = units.TryGetValue(unitId, out var unit) ? unit.Name : null,
                Amount = line.Amount,
                ConsumedAmount = ProductUnits.Tidy(ProductUnits.FromStock(product, line.QuantityUnitId, required - remaining, units) ?? required - remaining),
                MissingAmount = ProductUnits.Tidy(ProductUnits.FromStock(product, line.QuantityUnitId, remaining, units) ?? remaining)
            };
        }

        await _context.SaveChangesAsync(cancellationToken);

        return new ConsumeRecipeResultDto { Ingredients = results.ToList() };
    }

    /// <summary>
    /// The product ids a quick action against <paramref name="productId"/> should draw stock from.
    ///
    /// A parent's row aggregates what its children hold, so an action on that row has to reach
    /// through to those children — a parent usually holds nothing under its own id, and without
    /// this, spoiling an expired parent row reports the parent as a product that does not exist.
    /// The parent's own id stays in the set so that the action drains exactly what the row shows.
    /// </summary>
    private async Task<List<Guid>> ResolveStockSourceProductIdsAsync(Guid productId, CancellationToken cancellationToken)
    {
        var childIds = await _context.Products
            .Where(p => p.ParentProductId == productId)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);

        childIds.Add(productId);
        return childIds;
    }

    /// <summary>
    /// The product ids whose stock <paramref name="owner"/>'s overview row covers: its children's
    /// and its own. Materialised rather than a predicate so EF can translate the Contains.
    /// </summary>
    private static List<Guid> StockSourceProductIds(Product owner) =>
        [.. owner.ChildProducts.Select(c => c.Id), owner.Id];

    /// <summary>
    /// Whether <paramref name="parent"/>'s row covers the stock held against
    /// <paramref name="stockedProductId"/> — true for its children and for the parent itself.
    /// </summary>
    private static bool OwnsStockOf(Product parent, Guid stockedProductId) =>
        stockedProductId == parent.Id || parent.ChildProducts.Any(c => c.Id == stockedProductId);

    /// <summary>
    /// The total of a parent's owned stock in the parent's stock unit. A child's stock is normally kept
    /// in that unit already; one in a different unit counts when the two convert and is left out of the
    /// total when they don't, rather than added as if they matched. Its own line still shows it.
    /// </summary>
    private static decimal AmountInParentStockUnit(Product parent, IEnumerable<StockEntry> ownedStock) =>
        ownedStock.Sum(s => s.Product == null || s.ProductId == parent.Id
            ? s.Amount
            : ProductUnits.ChildToParentStock(parent, s.Product, s.Amount) ?? 0);

    /// <summary>
    /// Loads a product with exactly the graph the overview row builders read from.
    /// </summary>
    private Task<Product?> LoadProductForOverviewAsync(Guid productId, CancellationToken cancellationToken) =>
        _context.Products
            .Include(p => p.QuantityUnitStock)
            .Include(p => p.ProductGroup)
            .Include(p => p.Images)
            .Include(p => p.ChildProducts)
            .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);

    /// <summary>
    /// Builds the overview row for a parent product, aggregating the stock it owns — its children's
    /// and any held against the parent itself, which gets its own line in the expandable view.
    /// Shared by the whole-list overview and the single-row path, so both stay in step.
    /// </summary>
    private StockOverviewItemDto BuildParentItem(
        Product parent,
        List<StockEntry> ownedStockEntries,
        DateTime today)
    {
        // Aggregate owned stock
        var totalAmount = AmountInParentStockUnit(parent, ownedStockEntries);
        var earliestExpiry = ownedStockEntries.Min(s => s.BestBeforeDate);
        var hasExpired = ownedStockEntries.Any(s => s.BestBeforeDate.HasValue && s.BestBeforeDate.Value < today);
        // Each entry by its own product's warning days, as the expiry summary judges it: a child
        // with a longer window than its parent makes the parent's row due soon too.
        var isDueSoon = ownedStockEntries.Any(s => s.BestBeforeDate.HasValue
            && ExpiryWarning.IsDueSoon(s.BestBeforeDate.Value, today, ExpiryWarningDays(s.Product)));
        var minStock = parent.MinStockAmount;

        // Build the expandable view's lines — one per product that actually holds stock
        var childProducts = ownedStockEntries
            .GroupBy(s => s.ProductId)
            .Select(cg =>
            {
                var childProduct = cg.First().Product;
                var childEarliestExpiry = cg.Min(s => s.BestBeforeDate);
                var childHasExpired = cg.Any(s => s.BestBeforeDate.HasValue && s.BestBeforeDate.Value < today);
                var childWarningDays = ExpiryWarningDays(childProduct);
                var childIsDueSoon = childEarliestExpiry.HasValue
                    && ExpiryWarning.IsDueSoon(childEarliestExpiry.Value, today, childWarningDays);

                return new StockOverviewChildDto
                {
                    ProductId = cg.Key,
                    ProductName = childProduct?.Name ?? string.Empty,
                    TotalAmount = cg.Sum(s => s.Amount),
                    QuantityUnitName = childProduct?.QuantityUnitStock?.Name ?? string.Empty,
                    NextDueDate = childEarliestExpiry,
                    DaysUntilDue = childEarliestExpiry.HasValue ? (int)(childEarliestExpiry.Value - today).TotalDays : null,
                    IsExpired = childHasExpired,
                    IsDueSoon = childIsDueSoon && !childHasExpired,
                    ExpiryWarningDays = childWarningDays,
                    PrimaryImageUrl = GetPrimaryImageUrl(childProduct?.Images, cg.Key)
                };
            })
            .OrderBy(c => c.NextDueDate ?? DateTime.MaxValue)
            .ThenBy(c => c.ProductName)
            .ToList();

        return new StockOverviewItemDto
        {
            ProductId = parent.Id,
            ProductName = parent.Name,
            ProductGroupId = parent.ProductGroupId,
            ProductGroupName = parent.ProductGroup?.Name,
            TotalAmount = totalAmount,
            QuantityUnitName = parent.QuantityUnitStock?.Name ?? string.Empty,
            NextDueDate = earliestExpiry,
            DaysUntilDue = earliestExpiry.HasValue ? (int)(earliestExpiry.Value - today).TotalDays : null,
            TotalValue = ownedStockEntries.Sum(s => (s.Price ?? 0) * s.Amount),
            MinStockAmount = minStock,
            IsBelowMinStock = minStock > 0 && totalAmount < minStock,
            IsExpired = hasExpired,
            IsDueSoon = isDueSoon && !hasExpired,
            ExpiryWarningDays = ExpiryWarningDays(parent),
            StockEntryCount = ownedStockEntries.Count,
            IsParentProduct = true,
            ChildProductCount = childProducts.Count,
            ChildProducts = childProducts,
            PrimaryImageUrl = GetPrimaryImageUrl(parent.Images, parent.Id),
            TracksBestBeforeDate = parent.TracksBestBeforeDate,
            DefaultBestBeforeDays = parent.DefaultBestBeforeDays
        };
    }

    /// <summary>
    /// Builds the overview row for a product that holds its own stock (not folded into a parent).
    /// Shared by the whole-list overview and the single-row path, so both stay in step.
    /// </summary>
    private StockOverviewItemDto BuildStandaloneItem(
        Guid productId,
        Product? product,
        List<StockEntry> entries,
        DateTime today)
    {
        var totalAmount = entries.Sum(s => s.Amount);
        var minStock = product?.MinStockAmount ?? 0;
        var earliestExpiry = entries.Min(s => s.BestBeforeDate);
        var hasExpired = entries.Any(s => s.BestBeforeDate.HasValue && s.BestBeforeDate.Value < today);
        var warningDays = ExpiryWarningDays(product);
        var isDueSoon = earliestExpiry.HasValue && ExpiryWarning.IsDueSoon(earliestExpiry.Value, today, warningDays);

        return new StockOverviewItemDto
        {
            ProductId = productId,
            ProductName = product?.Name ?? string.Empty,
            ProductGroupId = product?.ProductGroupId,
            ProductGroupName = product?.ProductGroup?.Name,
            TotalAmount = totalAmount,
            QuantityUnitName = product?.QuantityUnitStock?.Name ?? string.Empty,
            NextDueDate = earliestExpiry,
            DaysUntilDue = earliestExpiry.HasValue ? (int)(earliestExpiry.Value - today).TotalDays : null,
            TotalValue = entries.Sum(s => (s.Price ?? 0) * s.Amount),
            MinStockAmount = minStock,
            IsBelowMinStock = minStock > 0 && totalAmount < minStock,
            IsExpired = hasExpired,
            IsDueSoon = isDueSoon && !hasExpired,
            ExpiryWarningDays = warningDays,
            StockEntryCount = entries.Count,
            IsParentProduct = false,
            ChildProductCount = 0,
            ChildProducts = null,
            PrimaryImageUrl = GetPrimaryImageUrl(product?.Images, productId),
            TracksBestBeforeDate = product?.TracksBestBeforeDate ?? false,
            DefaultBestBeforeDays = product?.DefaultBestBeforeDays ?? 0
        };
    }

    private string? GetPrimaryImageUrl(ICollection<ProductImage>? images, Guid productId)
    {
        if (images == null || images.Count == 0) return null;

        var primary = images.FirstOrDefault(i => i.IsPrimary) ?? images.FirstOrDefault();
        if (primary == null) return null;

        return _fileUrlService.GetProductImageUrl(
            productId, primary.Id, primary.TenantId,
            primary.ExternalThumbnailUrl, primary.ExternalUrl, primary.FileName);
    }
}
