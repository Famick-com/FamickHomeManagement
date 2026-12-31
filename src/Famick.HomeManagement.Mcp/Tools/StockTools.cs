using System.ComponentModel;
using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.Products;
using Famick.HomeManagement.Core.DTOs.Stock;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Famick.HomeManagement.Mcp.Tools;

[McpServerToolType]
public class StockTools
{
    internal const string NoSuchProduct = "There's no product with that id. Use search_products to find it.";

    [McpServerTool(
        Name = "search_products",
        Title = "Search products",
        ReadOnly = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Finds the household's products by name or description, with how much of each is at home and where. Use it to answer whether the household has something.")]
    [Authorize(Policy = McpPolicies.Read)]
    public static async Task<ProductSearchResult> SearchProducts(
        IProductsService products,
        IStockService stock,
        [Description("Part of the product's name, such as \"flour\".")] string query,
        CancellationToken cancellationToken)
    {
        var search = ToolLimits.Query(query)
            ?? throw new McpException("Give part of a product's name to search for.");

        var page = await products.ListPagedAsync(
            new ProductFilterRequest
            {
                SearchTerm = search,
                IsActive = true,
                GenericFirst = true,
                PageSize = ToolLimits.MaxSearchResults
            },
            cancellationToken);

        // A product with variants (Milk, over two brands of it) has little or no stock of its own, so
        // it's given what its variants hold together, as the stock overview counts it, and each
        // variant at home, whose own name may not have matched the search
        var hasVariants = page.Items.Any(p => p.IsParentProduct);
        var overview = hasVariants
            ? (await stock.GetOverviewAsync(null, cancellationToken)).Where(i => i.IsParentProduct).ToDictionary(i => i.ProductId)
            : [];
        var entries = hasVariants
            ? (await stock.ListAsync(null, cancellationToken)).ToLookup(e => e.ProductId)
            : Enumerable.Empty<StockEntryDto>().ToLookup(e => e.ProductId);

        return new ProductSearchResult(
            page.Items.Select(p => new ProductResult(
                    p.Id,
                    p.Name,
                    p.Brand,
                    p.ProductGroupName,
                    ToolLimits.Tidy(overview.GetValueOrDefault(p.Id)?.TotalAmount ?? p.TotalStockAmount),
                    p.QuantityUnitStockName,
                    p.ParentProductName,
                    p.StockByLocation.Select(l => new ProductLocationResult(l.LocationName, ToolLimits.Tidy(l.Amount))).ToList(),
                    p.ChildProducts
                        .Where(c => entries.Contains(c.Id))
                        .Select(c => ToVariant(c, entries[c.Id].ToList()))
                        .ToList()))
                .ToList(),
            page.TotalCount);
    }

    private static ProductVariantResult ToVariant(ProductChildSummaryDto variant, List<StockEntryDto> entries) => new(
        variant.Id,
        variant.Name,
        ToolLimits.Tidy(entries.Sum(e => e.Amount)),
        entries[0].QuantityUnitName,
        entries
            .GroupBy(e => e.LocationName ?? "Unknown")
            .Select(g => new ProductLocationResult(g.Key, ToolLimits.Tidy(g.Sum(e => e.Amount))))
            .ToList());

    [McpServerTool(
        Name = "get_stock_overview",
        Title = "Get stock overview",
        ReadOnly = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists what the household has at home, with how much of each product. Products running low, including any that have run out, come first. Use search_products to look for one product, and expiring_soon for best-before dates.")]
    [Authorize(Policy = McpPolicies.Read)]
    public static async Task<StockOverviewResult> GetStockOverview(
        IStockService stock,
        IProductsService products,
        [Description("Only products below the minimum the household wants to keep at home.")] bool onlyRunningLow = false,
        CancellationToken cancellationToken = default)
    {
        var overview = await stock.GetOverviewAsync(null, cancellationToken);
        var listed = overview.Select(i => i.ProductId).ToHashSet();
        var variants = overview.SelectMany(i => i.ChildProducts ?? []).ToLookup(c => c.ProductId);

        // The overview folds variants into their product. One counted in another unit is listed too,
        // because the product's amount leaves it out when the units don't convert.
        var inOtherUnits = overview
            .SelectMany(i => (i.ChildProducts ?? [])
                .Where(c => c.ProductId != i.ProductId && c.QuantityUnitName != i.QuantityUnitName)
                .Select(c => new StockResult(
                    c.ProductId, c.ProductName, i.ProductGroupName, ToolLimits.Tidy(c.TotalAmount), c.QuantityUnitName,
                    Minimum: null, RunningLow: false, i.ProductName)));

        // It also has only what's in stock. So a product that has run out, or a variant with its own
        // minimum, comes from the low-stock list.
        var alsoLow = (await products.GetLowStockProductsAsync(cancellationToken))
            .Where(p => p.IsActive && !listed.Contains(p.Id))
            .Select(p => new StockResult(
                p.Id, p.Name, p.ProductGroupName, ToolLimits.Tidy(variants[p.Id].Sum(c => c.TotalAmount)), p.QuantityUnitStockName,
                ToolLimits.Tidy(p.MinStockAmount), RunningLow: true, p.ParentProductName));

        var results = overview
            .Select(i => new StockResult(
                i.ProductId, i.ProductName, i.ProductGroupName, ToolLimits.Tidy(i.TotalAmount), i.QuantityUnitName,
                i.MinStockAmount > 0 ? ToolLimits.Tidy(i.MinStockAmount) : null, i.IsBelowMinStock, VariantOf: null))
            .Concat(alsoLow)
            .Concat(inOtherUnits)
            .DistinctBy(r => r.ProductId)
            .Where(r => r.RunningLow || !onlyRunningLow)
            .OrderByDescending(r => r.RunningLow)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new StockOverviewResult(results.Take(ToolLimits.MaxResults).ToList(), results.Count);
    }

    [McpServerTool(
        Name = "expiring_soon",
        Title = "Get what expires soon",
        ReadOnly = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists food and other products at home whose best-before date is near or already past, the earliest first.")]
    [Authorize(Policy = McpPolicies.Read)]
    public static async Task<ExpiringResult> ExpiringSoon(
        IStockService stock,
        HouseholdCalendar calendar,
        [Description(ToolLimits.DaysDescription)] int days = 7,
        CancellationToken cancellationToken = default)
    {
        var today = (await calendar.TodayAsync(cancellationToken)).Today;
        var until = today.AddDays(ToolLimits.Days(days));

        // The service counts from this moment in UTC, which can be a day off the household's date, so
        // it's asked for a day more. A best-before date is stored as midnight UTC of that date.
        var entries = await stock.ListAsync(
            new StockFilterRequest { ExpiringWithinDays = ToolLimits.Days(days) + 1 }, cancellationToken);
        var results = entries
            .Select(e => (Entry: e, BestBefore: DateOnly.FromDateTime(e.BestBeforeDate!.Value)))
            .Where(e => e.BestBefore <= until)
            .OrderBy(e => e.BestBefore)
            .ThenBy(e => e.Entry.ProductName, StringComparer.OrdinalIgnoreCase)
            .Select(e => new ExpiringItemResult(
                e.Entry.ProductId, e.Entry.ProductName, ToolLimits.Tidy(e.Entry.Amount), e.Entry.QuantityUnitName,
                e.BestBefore, e.BestBefore.DayNumber - today.DayNumber, e.Entry.LocationName))
            .ToList();
        return new ExpiringResult(today, until, results.Take(ToolLimits.MaxResults).ToList(), results.Count);
    }

    [McpServerTool(
        Name = "add_stock",
        Title = "Add to what's at home",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Adds some of a product to what the household has at home, in the product's usual place. Each call adds more.")]
    [Authorize(Policy = McpPolicies.Write)]
    public static async Task<StockChangeResult> AddStock(
        IStockService stock,
        IProductsService products,
        McpChangeLog changes,
        ClaimsPrincipal user,
        [Description("The product's id, from search_products.")] Guid productId,
        [Description("How much to add, in the unit search_products gives for it.")] decimal amount = 1,
        [Description("The best-before date on it, as YYYY-MM-DD. If left out, it's worked out from how long the product usually keeps, when the household has set that.")] DateOnly? bestBefore = null,
        CancellationToken cancellationToken = default)
    {
        ToolInput.Amount(amount);
        var product = await products.GetByIdAsync(productId, cancellationToken) ?? throw new McpException(NoSuchProduct);

        await stock.QuickAddAsync(
            productId, amount, bestBefore?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), cancellationToken: CancellationToken.None);
        await changes.RecordAsync(user, "add_stock", nameof(Product), productId);
        return await ChangeAsync(stock, product);
    }

    [McpServerTool(
        Name = "consume_stock",
        Title = "Use up what's at home",
        ReadOnly = false,
        Destructive = true,
        Idempotent = false,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Takes some of a product out of what the household has at home, because it was used up or thrown away. What's open goes first, then what expires first. For a product with variants, it takes from any of them: give the variant's id to take from just that one. Each call takes more.")]
    [Authorize(Policy = McpPolicies.Write)]
    public static async Task<StockChangeResult> ConsumeStock(
        IStockService stock,
        IProductsService products,
        McpChangeLog changes,
        ClaimsPrincipal user,
        [Description("The product's id, from search_products.")] Guid productId,
        [Description("How much to take out, in the unit search_products gives for it. 1 if left out.")] decimal? amount = null,
        [Description("Take out all of it, instead of an amount.")] bool all = false,
        [Description("Whether it had spoiled, rather than been used.")] bool spoiled = false,
        CancellationToken cancellationToken = default)
    {
        if (all && amount is not null)
        {
            throw new McpException("Give either an amount or all, not both.");
        }
        var product = await products.GetByIdAsync(productId, cancellationToken) ?? throw new McpException(NoSuchProduct);

        // An amount is taken from each variant in the variant's own unit, so it can't be in the product's
        if (!all && (await EntriesAsync(stock, product, cancellationToken)).Any(e => e.QuantityUnitName != product.QuantityUnitStockName))
        {
            throw new McpException(
                $"Some {product.Name} at home isn't counted in {product.QuantityUnitStockName}. Give the id of the variant to take from, which search_products lists. If it isn't one of the variants, it has to be used up in the app.");
        }

        try
        {
            await stock.QuickConsumeAsync(
                new QuickConsumeRequest
                {
                    ProductId = productId, Amount = ToolInput.Amount(amount ?? 1), ConsumeAll = all, Spoiled = spoiled
                },
                cancellationToken: CancellationToken.None);
        }
        catch (EntityNotFoundException)
        {
            // The product is there, so what wasn't found is any of it at home
            throw new McpException($"There's no {product.Name} at home.");
        }
        catch (InsufficientStockException ex)
        {
            throw new McpException(
                $"There's only {ToolLimits.Tidy(ex.Available)} {product.QuantityUnitStockName} of {product.Name} at home, so nothing was taken out.");
        }
        await changes.RecordAsync(user, "consume_stock", nameof(Product), productId);
        return await ChangeAsync(stock, product);
    }

    [McpServerTool(
        Name = "mark_opened",
        Title = "Mark a product opened",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Marks a product at home as opened: the one that expires first of those not open yet. Everything added to the household's stock together is opened together, and the answer says how much that was. It takes nothing out: use consume_stock for what has been used. Each call opens another.")]
    [Authorize(Policy = McpPolicies.Write)]
    public static async Task<OpenedResult> MarkOpened(
        IStockService stock,
        IProductsService products,
        McpChangeLog changes,
        ClaimsPrincipal user,
        [Description("The product's id, from search_products.")] Guid productId,
        CancellationToken cancellationToken = default)
    {
        var product = await products.GetByIdAsync(productId, cancellationToken) ?? throw new McpException(NoSuchProduct);

        var entries = await EntriesAsync(stock, product, cancellationToken);
        var entry = entries
            .Where(e => !e.Open)
            .OrderBy(e => e.BestBeforeDate ?? DateTime.MaxValue)
            .ThenBy(e => e.PurchasedDate)
            .FirstOrDefault()
            ?? throw new McpException(entries.Count == 0
                ? $"There's no {product.Name} at home."
                : $"All the {product.Name} at home is already open.");

        var opened = await stock.OpenProductAsync(
            entry.Id, new OpenProductRequest { TrackingMode = OpenTrackingMode.Count, RemainingAmount = entry.Amount }, CancellationToken.None);
        await changes.RecordAsync(user, "mark_opened", nameof(Product), opened.ProductId);
        return new OpenedResult(
            opened.ProductId, opened.ProductName, ToolLimits.Tidy(opened.Amount), opened.QuantityUnitName,
            opened.BestBeforeDate is { } bestBefore ? DateOnly.FromDateTime(bestBefore) : null, opened.LocationName);
    }

    /// <summary>What's at home of a product and its variants, which may hold all of it.</summary>
    private static async Task<List<StockEntryDto>> EntriesAsync(
        IStockService stock, ProductDto product, CancellationToken cancellationToken)
    {
        var entries = new List<StockEntryDto>();
        foreach (var id in product.ChildProducts.Select(c => c.Id).Prepend(product.Id))
        {
            entries.AddRange(await stock.GetByProductAsync(id, cancellationToken));
        }
        return entries;
    }

    /// <summary>What's at home now, counted as search_products counts it.</summary>
    private static async Task<StockChangeResult> ChangeAsync(IStockService stock, ProductDto product)
    {
        var inStock = product.ChildProducts.Count > 0
            ? (await stock.GetOverviewItemAsync(product.Id, cancellationToken: CancellationToken.None))?.TotalAmount ?? 0
            : (await stock.GetByProductAsync(product.Id, CancellationToken.None)).Sum(e => e.Amount);
        return new StockChangeResult(product.Id, product.Name, ToolLimits.Tidy(inStock), product.QuantityUnitStockName);
    }
}

public sealed record ProductSearchResult(
    IReadOnlyList<ProductResult> Products,
    [property: Description(ToolLimits.TotalDescription)] int Total);

public sealed record ProductResult(
    Guid ProductId,
    string Name,
    string? Brand,
    string? Group,
    [property: Description("How much is at home, its variants included when their units convert.")] decimal InStock,
    string Unit,
    [property: Description("The general product this is a variant of, if it is one.")] string? VariantOf,
    [property: Description("Where it's kept, not counting its variants.")] IReadOnlyList<ProductLocationResult> Locations,
    [property: Description("Its variants, such as brands of it, that are at home, and where each is kept.")] IReadOnlyList<ProductVariantResult> Variants);

public sealed record ProductVariantResult(
    Guid ProductId,
    string Name,
    decimal InStock,
    string Unit,
    IReadOnlyList<ProductLocationResult> Locations);

public sealed record ProductLocationResult(string Location, decimal Amount);

public sealed record StockOverviewResult(
    IReadOnlyList<StockResult> Products,
    [property: Description(ToolLimits.TotalDescription)] int Total);

public sealed record StockResult(
    Guid ProductId,
    string Name,
    string? Group,
    decimal InStock,
    string Unit,
    [property: Description("The least the household wants to keep at home, if it has set one. Not given for a variant that isn't running low.")] decimal? Minimum,
    bool RunningLow,
    [property: Description("The general product this is a variant of. That product's amount already includes this one's when their units convert.")] string? VariantOf);

public sealed record ExpiringResult(
    DateOnly Today,
    DateOnly Until,
    IReadOnlyList<ExpiringItemResult> Items,
    [property: Description(ToolLimits.TotalDescription)] int Total);

public sealed record ExpiringItemResult(
    Guid ProductId,
    string Name,
    decimal Amount,
    string Unit,
    DateOnly BestBefore,
    [property: Description("Days from today to the best-before date. Below 0, the date has passed.")] int DaysLeft,
    string? Location);

public sealed record StockChangeResult(
    Guid ProductId,
    string Name,
    [property: Description("How much is at home now, its variants included when their units convert.")] decimal InStock,
    string Unit);

public sealed record OpenedResult(
    [property: Description("The product opened, which may be a variant of the one asked for.")] Guid ProductId,
    string Name,
    [property: Description("How much was opened.")] decimal Amount,
    string Unit,
    DateOnly? BestBefore,
    string? Location);
