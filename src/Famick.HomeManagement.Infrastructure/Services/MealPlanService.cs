using System.Globalization;
using Famick.HomeManagement.Core.DTOs.MealPlanner;
using Famick.HomeManagement.Core.DTOs.ShoppingLists;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Mapping;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

public class MealPlanService : IMealPlanService
{
    private readonly HomeManagementDbContext _context;
    private readonly IAllergenWarningService _allergenWarningService;
    private readonly IShoppingListService _shoppingListService;
    private readonly ILogger<MealPlanService> _logger;
    private readonly TimeProvider _time;

    // DI uses this one, since no TimeProvider is registered; tests pass a clock to the other.
    public MealPlanService(
        HomeManagementDbContext context,
        IAllergenWarningService allergenWarningService,
        IShoppingListService shoppingListService,
        ILogger<MealPlanService> logger)
        : this(context, allergenWarningService, shoppingListService, logger, TimeProvider.System)
    {
    }

    // A clock to read today from; DI would pick this one only if a TimeProvider were registered.
    public MealPlanService(
        HomeManagementDbContext context,
        IAllergenWarningService allergenWarningService,
        IShoppingListService shoppingListService,
        ILogger<MealPlanService> logger,
        TimeProvider time)
    {
        _context = context;
        _allergenWarningService = allergenWarningService;
        _shoppingListService = shoppingListService;
        _logger = logger;
        _time = time;
    }

    public async Task<MealPlanDto> GetOrCreateForWeekAsync(DateOnly weekStartDate, CancellationToken ct = default)
    {
        var plan = await GetPlanWithIncludes()
            .FirstOrDefaultAsync(mp => mp.WeekStartDate == weekStartDate, ct);

        if (plan == null)
        {
            plan = new MealPlan { WeekStartDate = weekStartDate };
            _context.MealPlans.Add(plan);
            await _context.SaveChangesAsync(ct);

            plan = await GetPlanWithIncludes()
                .FirstAsync(mp => mp.Id == plan.Id, ct);

            _logger.LogInformation("Created meal plan for week starting {WeekStartDate}", weekStartDate);
        }

        return MapToDto(plan);
    }

    public async Task<MealPlanDto?> GetForWeekAsync(DateOnly weekStartDate, CancellationToken ct = default)
    {
        var plan = await GetPlanWithIncludes()
            .FirstOrDefaultAsync(mp => mp.WeekStartDate == weekStartDate, ct);

        return plan == null ? null : MapToDto(plan);
    }

    public async Task<MealPlanDto?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        var plan = await GetPlanWithIncludes()
            .FirstOrDefaultAsync(mp => mp.Id == id, ct);

        return plan == null ? null : MapToDto(plan);
    }

    public async Task<List<MealPlanSummaryDto>> ListAsync(CancellationToken ct = default)
    {
        return await _context.MealPlans
            .Include(mp => mp.Entries)
            .OrderByDescending(mp => mp.WeekStartDate)
            .Select(mp => new MealPlanSummaryDto
            {
                Id = mp.Id,
                WeekStartDate = mp.WeekStartDate,
                EntryCount = mp.Entries.Count,
                UpdatedAt = mp.UpdatedAt
            })
            .ToListAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var plan = await _context.MealPlans.FindAsync([id], ct)
            ?? throw new KeyNotFoundException($"Meal plan with ID {id} not found");

        _context.MealPlans.Remove(plan);
        await _context.SaveChangesAsync(ct);

        _logger.LogInformation("Deleted meal plan {MealPlanId}", id);
    }

    public async Task<MealPlanEntryDto> AddEntryAsync(
        Guid planId, CreateMealPlanEntryRequest request, uint expectedVersion, Guid userId,
        CancellationToken ct = default)
    {
        var plan = await _context.MealPlans
            .Include(mp => mp.Entries)
            .FirstOrDefaultAsync(mp => mp.Id == planId, ct)
            ?? throw new KeyNotFoundException($"Meal plan with ID {planId} not found");

        VerifyVersion(plan, expectedVersion);

        var entry = MealPlannerMapper.FromCreateMealPlanEntryRequest(request);
        entry.MealPlanId = planId;
        plan.UpdatedByUserId = userId;

        plan.Entries.Add(entry);

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new MealPlanConcurrencyException(plan.UpdatedByUserId);
        }

        _logger.LogInformation("Added entry {EntryId} to meal plan {MealPlanId}", entry.Id, planId);
        return await ReloadEntryAsync(entry.Id, ct);
    }

    public async Task<MealPlanEntryDto> UpdateEntryAsync(
        Guid planId, Guid entryId, UpdateMealPlanEntryRequest request, uint expectedVersion, Guid userId,
        CancellationToken ct = default)
    {
        var plan = await _context.MealPlans.FindAsync([planId], ct)
            ?? throw new KeyNotFoundException($"Meal plan with ID {planId} not found");

        VerifyVersion(plan, expectedVersion);

        var entry = await _context.MealPlanEntries
            .FirstOrDefaultAsync(e => e.Id == entryId && e.MealPlanId == planId, ct)
            ?? throw new KeyNotFoundException($"Meal plan entry with ID {entryId} not found");

        MealPlannerMapper.UpdateMealPlanEntry(request, entry);
        plan.UpdatedByUserId = userId;

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new MealPlanConcurrencyException(plan.UpdatedByUserId);
        }

        _logger.LogInformation("Updated entry {EntryId} in meal plan {MealPlanId}", entryId, planId);
        return await ReloadEntryAsync(entryId, ct);
    }

    public async Task DeleteEntryAsync(
        Guid planId, Guid entryId, uint expectedVersion, Guid userId,
        string? batchAction = null, CancellationToken ct = default)
    {
        var plan = await _context.MealPlans.FindAsync([planId], ct)
            ?? throw new KeyNotFoundException($"Meal plan with ID {planId} not found");

        VerifyVersion(plan, expectedVersion);

        var entry = await _context.MealPlanEntries
            .FirstOrDefaultAsync(e => e.Id == entryId && e.MealPlanId == planId, ct)
            ?? throw new KeyNotFoundException($"Meal plan entry with ID {entryId} not found");

        if (entry.IsBatchSource)
        {
            var wholeMealDependents = await _context.MealPlanEntries
                .Where(e => e.BatchSourceEntryId == entryId)
                .ToListAsync(ct);

            var ingredientUsageCount = await _context.BatchCookItemUsages
                .CountAsync(u => u.BatchCookItem.SourceEntryId == entryId, ct);

            var totalDependentCount = wholeMealDependents.Count + ingredientUsageCount;

            if (totalDependentCount > 0)
            {
                if (batchAction == null)
                    throw new BatchSourceHasDependentsException(totalDependentCount);

                if (batchAction == "convert")
                {
                    foreach (var dep in wholeMealDependents)
                        dep.BatchSourceEntryId = null;

                    // Remove ingredient-level usages (keep batch cook items, they'll cascade on entry delete)
                    var usages = await _context.BatchCookItemUsages
                        .Where(u => u.BatchCookItem.SourceEntryId == entryId)
                        .ToListAsync(ct);
                    _context.BatchCookItemUsages.RemoveRange(usages);
                }
                else if (batchAction == "cascade")
                {
                    _context.MealPlanEntries.RemoveRange(wholeMealDependents);
                    // BatchCookItems and their Usages cascade-delete via DB FK
                }
            }
        }

        plan.UpdatedByUserId = userId;
        _context.MealPlanEntries.Remove(entry);

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new MealPlanConcurrencyException(plan.UpdatedByUserId);
        }

        _logger.LogInformation("Deleted entry {EntryId} from meal plan {MealPlanId} (batchAction={BatchAction})", entryId, planId, batchAction);
    }

    /// <summary>
    /// What the week's meals need, split into what to buy, what's in stock and what can't be
    /// checked. Nothing is added to a list, so the request's list id isn't needed or read.
    /// </summary>
    public async Task<ShoppingListPreviewDto> GenerateShoppingListAsync(
        Guid planId, GenerateShoppingListRequest request, CancellationToken ct = default) =>
        (await BuildShoppingListAsync(planId, ct)).Preview;

    // A batch that leaves less than this of a line has covered it: the rest is rounding from
    // converting units. A line no batch covers is needed however small it is.
    private const decimal AmountTolerance = 0.001m;

    /// <summary>
    /// A product line of the week's shopping, after batch coverage: in the product's stock unit, or
    /// in a unit that doesn't convert to it.
    /// </summary>
    private sealed record ShoppingLine(Guid ProductId, Product Product, bool InStockUnit, decimal Quantity, string? UnitName);

    private async Task<(ShoppingListPreviewDto Preview, List<ShoppingLine> Lines, Dictionary<Guid, decimal> Stock, HashSet<string> UnitNames)> BuildShoppingListAsync(
        Guid planId, CancellationToken ct)
    {
        // Load plan with entries, meals, items, products, batch cook data
        var plan = await _context.MealPlans
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.Meal)
                    .ThenInclude(m => m!.Items)
                        .ThenInclude(i => i.Product)
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.Meal)
                    .ThenInclude(m => m!.Items)
                        .ThenInclude(i => i.ProductQuantityUnit)
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.Meal)
                    .ThenInclude(m => m!.Items)
                        .ThenInclude(i => i.Recipe)
                            .ThenInclude(r => r!.Steps)
                                .ThenInclude(s => s.Ingredients)
                                    .ThenInclude(p => p.Product)
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.Meal)
                    .ThenInclude(m => m!.Items)
                        .ThenInclude(i => i.Recipe)
                            .ThenInclude(r => r!.Steps)
                                .ThenInclude(s => s.Ingredients)
                                    .ThenInclude(p => p.QuantityUnit)
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.BatchCookItems)
                    .ThenInclude(bci => bci.Usages)
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.BatchCookItems)
                    .ThenInclude(bci => bci.Product)
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.BatchCookItemUsages)
                    .ThenInclude(u => u.BatchCookItem)
                        .ThenInclude(bci => bci.Product)
            .FirstOrDefaultAsync(mp => mp.Id == planId, ct)
            ?? throw new KeyNotFoundException($"Meal plan with ID {planId} not found");

        var preview = new ShoppingListPreviewDto();

        // A product's amounts are counted in its stock unit where they convert, so a recipe's cups
        // and a meal's grams of flour add up. One in a unit that doesn't convert is a line of its
        // own: two units with no conversion between them can't be added.
        var units = await _context.QuantityUnits
            .AsNoTracking()
            .ToDictionaryAsync(u => u.Id, ct);
        IEnumerable<(Guid ProductId, decimal Quantity, Guid? UnitId, Product? Product, string? UnitName)> Lines(Meal meal) =>
            MealProductLines(meal).Select(l => InStockUnit(l, units));

        // 1. Calculate total demand from ALL entries with meals (including from-batch entries)
        var demand = new Dictionary<(Guid ProductId, Guid? UnitId), (decimal Quantity, Product Product, string? UnitName)>();
        var untrackedItems = new HashSet<string>();

        foreach (var entry in plan.Entries.Where(e => e.MealId.HasValue && e.Meal != null))
        {
            foreach (var line in Lines(entry.Meal!))
            {
                if (line.Product == null) continue;

                var key = (line.ProductId, line.UnitId);
                if (demand.TryGetValue(key, out var existing))
                    demand[key] = (existing.Quantity + line.Quantity, existing.Product, existing.UnitName);
                else
                    demand[key] = (line.Quantity, line.Product, line.UnitName);
            }

            foreach (var item in entry.Meal!.Items)
            {
                if (item.ItemType == Domain.Enums.MealItemType.Freetext && !string.IsNullOrEmpty(item.FreetextDescription))
                {
                    untrackedItems.Add(item.FreetextDescription);
                }
            }
        }

        // 2. Calculate batch coverage, entry by entry: what a batch covers for an entry is capped at
        // what that entry needs, so a whole-meal link and an ingredient-level link to the same
        // product don't cover it twice.
        var coverage = new Dictionary<(Guid ProductId, Guid? UnitId), (decimal Quantity, string SourceDescription)>();

        foreach (var entry in plan.Entries.Where(e => e.Meal != null))
        {
            var needs = Lines(entry.Meal!)
                .GroupBy(l => (l.ProductId, l.UnitId))
                .ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
            if (needs.Count == 0) continue;

            var covered = new Dictionary<(Guid ProductId, Guid? UnitId), (decimal Quantity, string SourceDescription)>();
            void Cover((Guid ProductId, Guid? UnitId) key, decimal qty, string desc)
            {
                if (qty <= 0 || !needs.TryGetValue(key, out var need)) return;
                covered[key] = covered.TryGetValue(key, out var already)
                    ? (Math.Min(need, already.Quantity + qty), already.SourceDescription)
                    : (Math.Min(need, qty), desc);
            }

            // 2a. OLD whole-meal links (BatchSourceEntryId): what this meal shares with the source
            // meal is covered, whether a product item or a recipe's ingredient
            var sourceEntry = entry.BatchSourceEntryId.HasValue
                ? plan.Entries.FirstOrDefault(e => e.Id == entry.BatchSourceEntryId)
                : null;
            if (sourceEntry?.Meal != null)
            {
                var sourceProductIds = Lines(sourceEntry.Meal)
                    .Select(l => l.ProductId)
                    .ToHashSet();
                var desc = $"{GetDayName(sourceEntry.DayOfWeek)}'s {sourceEntry.Meal.Name}";

                foreach (var (key, need) in needs.Where(n => sourceProductIds.Contains(n.Key.ProductId)))
                    Cover(key, need, desc);
            }

            // 2b. NEW ingredient-level links (BatchCookItemUsage)
            foreach (var usage in entry.BatchCookItemUsages)
            {
                var bci = usage.BatchCookItem;
                if (bci?.Product == null) continue;

                var batchSource = plan.Entries.FirstOrDefault(e => e.Id == bci.SourceEntryId);
                var desc = $"{GetDayName(batchSource?.DayOfWeek ?? 0)}'s {batchSource?.Meal?.Name ?? "batch"}";
                var productNeeds = needs.Keys.Where(k => k.ProductId == bci.ProductId).ToList();

                if (usage.QuantityUsed.HasValue)
                {
                    // An amount given is in the batch's unit, converted as the meal's lines are, and
                    // covers the line in that unit. With no such line it covers nothing: an amount in
                    // one unit can't be taken off a line in another it doesn't convert to.
                    var used = InStockUnit((bci.ProductId, usage.QuantityUsed.Value, bci.QuantityUnitId, bci.Product, null), units);
                    var key = (bci.ProductId, used.UnitId);
                    if (needs.ContainsKey(key))
                        Cover(key, used.Quantity, desc);
                }
                else
                {
                    // Auto: what the meal calls for, as an item or an ingredient
                    foreach (var key in productNeeds)
                        Cover(key, needs[key], desc);
                }
            }

            foreach (var (key, (qty, desc)) in covered)
            {
                coverage[key] = coverage.TryGetValue(key, out var existing)
                    ? (existing.Quantity + qty, existing.SourceDescription)
                    : (qty, desc);
            }
        }

        // 3. Effective demand = demand - coverage (floor at 0), rounded once summed so converted
        // amounts don't leave a ten-thousandth to buy
        var stockByProduct = new Dictionary<Guid, decimal>();
        var lines = new List<ShoppingLine>();

        foreach (var ((productId, unitId), (summed, product, unitName)) in demand)
        {
            var key = (productId, unitId);
            var totalQty = ProductUnits.Tidy(summed);
            var covered = coverage.TryGetValue(key, out var cov);
            var coveredQty = covered ? ProductUnits.Tidy(cov.Quantity) : 0m;
            var effectiveQty = ProductUnits.Tidy(Math.Max(0, totalQty - coveredQty));

            // Too little to show once rounded: nothing is needed
            if (totalQty <= 0) continue;

            if (effectiveQty <= 0 || (coveredQty > 0 && effectiveQty < AmountTolerance))
            {
                // Fully covered by batch
                preview.BatchCoveredItems.Add(new ShoppingListPreviewItemDto
                {
                    ProductId = productId,
                    ProductName = product.Name,
                    Quantity = totalQty,
                    QuantityUnitName = unitName,
                    BatchCoveredQuantity = coveredQty,
                    BatchSourceDescription = covered ? cov.SourceDescription : null
                });
                continue;
            }

            // Stock is kept in the stock unit, so only a line in that unit can be checked against
            // it. A line in a unit that doesn't convert is needed in full.
            var inStockUnit = unitId == product.QuantityUnitIdStock;
            decimal? stock = null;
            if (inStockUnit)
            {
                if (!stockByProduct.TryGetValue(productId, out var amount))
                {
                    amount = await _context.Stock
                        .Where(s => s.ProductId == productId)
                        .SumAsync(s => s.Amount, ct);
                    stockByProduct[productId] = amount;
                }
                stock = amount;
            }

            var previewItem = new ShoppingListPreviewItemDto
            {
                ProductId = productId,
                ProductName = product.Name,
                Quantity = effectiveQty,
                QuantityUnitName = unitName,
                CurrentStock = stock,
                BatchCoveredQuantity = coveredQty > 0 ? coveredQty : null,
                BatchSourceDescription = coveredQty > 0 ? cov.SourceDescription : null
            };

            // What stock falls short by no more than rounding left from earlier use isn't short
            if (stock >= effectiveQty || (stock > 0 && effectiveQty - stock <= AmountTolerance))
                preview.InStockItems.Add(previewItem);
            else
                preview.NeededItems.Add(previewItem);

            lines.Add(new ShoppingLine(productId, product, inStockUnit, effectiveQty, NoteUnit(unitName)));
        }

        preview.UntrackedItems = untrackedItems.ToList();

        var unitNames = units.Values
            .Select(u => NoteUnit(u.Name))
            .Where(name => name.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        return (preview, lines, stockByProduct, unitNames);
    }

    /// <summary>
    /// Adds what the week's meals need to a shopping list: what stock is short of, or the full
    /// amount with <see cref="GenerateShoppingListRequest.IncludeInStock"/>. Untracked items have
    /// no product to add, and batch-covered ones aren't needed.
    /// </summary>
    public async Task<MealPlanShoppingListResultDto> AddToShoppingListAsync(
        Guid planId, GenerateShoppingListRequest request, CancellationToken ct = default)
    {
        var list = await _shoppingListService.GetListByIdAsync(request.ShoppingListId, includeItems: true, ct)
            ?? throw new KeyNotFoundException($"Shopping list with ID {request.ShoppingListId} not found");

        var (_, lines, stockByProduct, unitNames) = await BuildShoppingListAsync(planId, ct);

        // One list item per product, in its purchase unit and rounded up to whole ones, as a
        // recipe's missing ingredients are added; stock comes off the stock-unit line. A line in a
        // unit that doesn't convert can't be counted in purchase units, so the item's note names
        // it instead, and a product with only such lines is one to buy.
        var toBuy = lines
            .GroupBy(l => l.ProductId)
            .Select(g =>
            {
                var product = g.First().Product;
                var stockNeed = g.Where(l => l.InStockUnit).Sum(l => l.Quantity);
                var stock = stockByProduct.GetValueOrDefault(g.Key);
                if (!request.IncludeInStock && stock > 0)
                {
                    // A shortfall no bigger than rounding left from earlier use buys nothing
                    stockNeed -= stock;
                    if (stockNeed <= AmountTolerance)
                        stockNeed = 0;
                }
                var purchase = stockNeed > 0 ? ProductUnits.ToPurchaseToBuy(product, stockNeed) : 0m;

                var others = g.Where(l => !l.InStockUnit)
                    .Select(l => $"{l.Quantity.ToString("0.####", CultureInfo.InvariantCulture)} {l.UnitName}".TrimEnd())
                    .ToList();
                var note = others.Count == 0 ? null
                    : (purchase > 0 ? AlsoNote : NeedsNote) + string.Join(", ", others);
                var amount = purchase > 0 ? purchase : others.Count > 0 ? 1m : 0m;
                return (Id: g.Key, Amount: ProductUnits.Tidy(amount), Note: note);
            });

        var result = new MealPlanShoppingListResultDto { ShoppingListId = list.Id };
        foreach (var (id, amount, note) in toBuy)
        {
            var openItems = list.Items.Where(i => i.ProductId == id && !i.IsPurchased).ToList();
            var openItem = openItems.FirstOrDefault();
            var itemNote = WithNote(openItem?.Note, note, unitNames);

            if (amount <= 0)
            {
                // Nothing to buy any more, but a note Famick wrote for it earlier no longer holds
                if (openItem != null && itemNote != openItem.Note)
                    await UpdateNoteAsync(openItem, itemNote, ct);
                continue;
            }

            // What is on the list and not yet bought already covers part of it, so adding the same
            // week twice adds nothing the second time. What's left is read as the list shows it, so
            // a parent product's child check-offs count as bought.
            var onList = openItems.Sum(i => Math.Max(i.RemainingQuantity, 0m));
            var toAdd = amount - onList;

            if (toAdd <= 0)
            {
                // Enough is on the list; only a note that changed is updated
                if (openItem != null && itemNote != openItem.Note)
                    await UpdateNoteAsync(openItem, itemNote, ct);
                result.AlreadyOnListCount++;
                continue;
            }

            if (openItem != null)
            {
                // From what was bought, if more than the amount, so an over-bought item's extra
                // doesn't eat the top-up.
                var bought = openItem.Amount - openItem.RemainingQuantity;
                await _shoppingListService.UpdateItemAsync(openItem.Id, new UpdateShoppingListItemRequest
                {
                    Amount = Math.Max(openItem.Amount, bought) + toAdd,
                    Note = itemNote
                }, ct);
            }
            else
            {
                await _shoppingListService.AddItemAsync(list.Id, new AddShoppingListItemRequest
                {
                    ProductId = id,
                    Amount = toAdd,
                    Note = note
                }, ct);
            }

            result.AddedCount++;
        }

        _logger.LogInformation("Added meal plan {MealPlanId} to shopping list {ShoppingListId}: {Added} added, {AlreadyOnList} already on the list",
            planId, list.Id, result.AddedCount, result.AlreadyOnListCount);

        return result;
    }

    private Task UpdateNoteAsync(ShoppingListItemDto item, string? note, CancellationToken ct) =>
        _shoppingListService.UpdateItemAsync(item.Id, new UpdateShoppingListItemRequest
        {
            Amount = item.Amount,
            Note = note
        }, ct);

    public async Task<MealPlanNutritionDto> GetNutritionAsync(Guid planId, CancellationToken ct = default)
    {
        var plan = await GetPlanWithIncludes()
            .FirstOrDefaultAsync(mp => mp.Id == planId, ct)
            ?? throw new KeyNotFoundException($"Meal plan with ID {planId} not found");

        var result = new MealPlanNutritionDto
        {
            MealPlanId = planId,
            WeekStartDate = plan.WeekStartDate
        };

        for (int day = 0; day <= 6; day++)
        {
            var dailyNutrition = new DailyNutritionDto { DayOfWeek = day };
            var dayEntries = plan.Entries.Where(e => e.DayOfWeek == day && e.Meal != null);

            foreach (var entry in dayEntries)
            {
                foreach (var item in entry.Meal!.Items)
                {
                    if (item.Product?.Nutrition != null)
                    {
                        var n = item.Product.Nutrition;
                        var qty = item.ProductQuantity ?? 1;
                        dailyNutrition.Calories += (n.Calories ?? 0) * qty;
                        dailyNutrition.ProteinGrams += (n.Protein ?? 0) * qty;
                        dailyNutrition.CarbsGrams += (n.TotalCarbohydrates ?? 0) * qty;
                        dailyNutrition.FatGrams += (n.TotalFat ?? 0) * qty;
                    }
                }
            }

            result.DailyBreakdown.Add(dailyNutrition);
            result.WeeklyCalories += dailyNutrition.Calories;
            result.WeeklyProteinGrams += dailyNutrition.ProteinGrams;
            result.WeeklyCarbsGrams += dailyNutrition.CarbsGrams;
            result.WeeklyFatGrams += dailyNutrition.FatGrams;
        }

        return result;
    }

    public async Task<TodaysMealsDto> GetTodaysMealsAsync(CancellationToken ct = default)
    {
        // The household's date, not UTC's: a US evening is already tomorrow in UTC.
        var timeZoneId = await _context.Tenants
            .Where(t => t.Id == _context.EffectiveTenantId)
            .Select(t => t.TimeZoneId)
            .FirstOrDefaultAsync(ct);
        var today = HouseholdTimeZone.LocalDate(_time.GetUtcNow().UtcDateTime, HouseholdTimeZone.Resolve(timeZoneId));
        var dayOfWeek = ((int)today.DayOfWeek + 6) % 7; // Convert to Monday=0
        var weekStart = today.AddDays(-dayOfWeek);

        var plan = await GetPlanWithIncludes()
            .FirstOrDefaultAsync(mp => mp.WeekStartDate == weekStart, ct);

        var result = new TodaysMealsDto { Date = today };

        if (plan == null)
            return result;

        var todaysEntries = plan.Entries
            .Where(e => e.DayOfWeek == dayOfWeek)
            .GroupBy(e => e.MealType);

        foreach (var group in todaysEntries.OrderBy(g => g.Key.SortOrder))
        {
            var mealGroup = new TodaysMealGroupDto
            {
                MealTypeId = group.Key.Id,
                MealTypeName = group.Key.Name,
                MealTypeColor = group.Key.Color,
                Entries = group.OrderBy(e => e.SortOrder).Select(e => new MealPlanEntryDto
                {
                    Id = e.Id,
                    MealId = e.MealId,
                    MealName = e.Meal?.Name,
                    InlineNote = e.InlineNote,
                    MealTypeId = e.MealTypeId,
                    MealTypeName = e.MealType.Name,
                    DayOfWeek = e.DayOfWeek,
                    SortOrder = e.SortOrder,
                    IsBatchSource = e.IsBatchSource,
                    BatchSourceEntryId = e.BatchSourceEntryId
                }).ToList()
            };

            result.MealGroups.Add(mealGroup);
        }

        return result;
    }

    public async Task<MealPlanAllergenWarningsDto> GetAllergenWarningsAsync(Guid planId, CancellationToken ct = default)
    {
        return await _allergenWarningService.CheckMealPlanAsync(planId, ct);
    }

    #region Ingredient-Level Batch Cooking

    public async Task<BatchCookItemDto> AddBatchCookItemAsync(
        Guid planId, Guid entryId, CreateBatchCookItemRequest request, uint expectedVersion, Guid userId,
        CancellationToken ct = default)
    {
        var plan = await _context.MealPlans.FindAsync([planId], ct)
            ?? throw new KeyNotFoundException($"Meal plan with ID {planId} not found");

        VerifyVersion(plan, expectedVersion);

        var entry = await _context.MealPlanEntries
            .Include(e => e.Meal)
                .ThenInclude(m => m!.Items)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.MealPlanId == planId, ct)
            ?? throw new KeyNotFoundException($"Meal plan entry with ID {entryId} not found");

        if (entry.Meal == null)
            throw new InvalidOperationException("Cannot add batch cook items to an inline note entry");

        // Validate product is in the meal (direct product items)
        var mealProductIds = entry.Meal.Items
            .Where(i => i.ItemType == Domain.Enums.MealItemType.Product && i.ProductId.HasValue)
            .Select(i => i.ProductId!.Value)
            .ToHashSet();

        // Also check recipe ingredients
        if (!mealProductIds.Contains(request.ProductId))
        {
            var recipeItems = entry.Meal.Items
                .Where(i => i.ItemType == Domain.Enums.MealItemType.Recipe && i.RecipeId.HasValue)
                .Select(i => i.RecipeId!.Value)
                .ToList();

            if (recipeItems.Count > 0)
            {
                var recipeProductIds = await _context.Set<RecipePosition>()
                    .Where(rp => recipeItems.Contains(rp.RecipeStep.RecipeId) && rp.ProductId != null)
                    .Select(rp => rp.ProductId!.Value)
                    .ToListAsync(ct);

                mealProductIds.UnionWith(recipeProductIds);
            }
        }

        if (!mealProductIds.Contains(request.ProductId))
            throw new InvalidOperationException("Product is not an ingredient in this meal");

        // Check for duplicate
        var exists = await _context.BatchCookItems
            .AnyAsync(bci => bci.SourceEntryId == entryId && bci.ProductId == request.ProductId, ct);
        if (exists)
            throw new InvalidOperationException("This product is already marked as batch-cooked for this entry");

        var batchItem = new BatchCookItem
        {
            SourceEntryId = entryId,
            ProductId = request.ProductId,
            TotalQuantity = request.TotalQuantity,
            QuantityUnitId = request.QuantityUnitId
        };

        _context.BatchCookItems.Add(batchItem);

        // Auto-set IsBatchSource on the entry
        if (!entry.IsBatchSource)
        {
            entry.IsBatchSource = true;
        }

        plan.UpdatedByUserId = userId;

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new MealPlanConcurrencyException(plan.UpdatedByUserId);
        }

        _logger.LogInformation("Added batch cook item {BatchCookItemId} for product {ProductId} on entry {EntryId}", batchItem.Id, request.ProductId, entryId);
        return await ReloadBatchCookItemAsync(batchItem.Id, ct);
    }

    public async Task RemoveBatchCookItemAsync(
        Guid planId, Guid entryId, Guid batchCookItemId, uint expectedVersion, Guid userId,
        CancellationToken ct = default)
    {
        var plan = await _context.MealPlans.FindAsync([planId], ct)
            ?? throw new KeyNotFoundException($"Meal plan with ID {planId} not found");

        VerifyVersion(plan, expectedVersion);

        var batchItem = await _context.BatchCookItems
            .FirstOrDefaultAsync(bci => bci.Id == batchCookItemId && bci.SourceEntryId == entryId, ct)
            ?? throw new KeyNotFoundException($"Batch cook item with ID {batchCookItemId} not found");

        // Verify entry belongs to plan
        var entry = await _context.MealPlanEntries
            .FirstOrDefaultAsync(e => e.Id == entryId && e.MealPlanId == planId, ct)
            ?? throw new KeyNotFoundException($"Meal plan entry with ID {entryId} not found");

        _context.BatchCookItems.Remove(batchItem); // Usages cascade-delete

        plan.UpdatedByUserId = userId;

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new MealPlanConcurrencyException(plan.UpdatedByUserId);
        }

        _logger.LogInformation("Removed batch cook item {BatchCookItemId} from entry {EntryId}", batchCookItemId, entryId);
    }

    public async Task<List<BatchCookItemDto>> GetBatchCookItemsAsync(Guid planId, Guid entryId, CancellationToken ct = default)
    {
        // Verify entry belongs to plan
        var entryExists = await _context.MealPlanEntries
            .AnyAsync(e => e.Id == entryId && e.MealPlanId == planId, ct);
        if (!entryExists)
            throw new KeyNotFoundException($"Meal plan entry with ID {entryId} not found");

        var items = await _context.BatchCookItems
            .Include(bci => bci.Product)
            .Include(bci => bci.QuantityUnit)
            .Include(bci => bci.Usages)
                .ThenInclude(u => u.DependentEntry)
                    .ThenInclude(e => e.Meal)
            .Where(bci => bci.SourceEntryId == entryId)
            .ToListAsync(ct);

        return items.Select(MapBatchCookItemToDto).ToList();
    }

    public async Task<BatchCookItemUsageDto> LinkBatchCookItemAsync(
        Guid planId, Guid entryId, LinkBatchCookItemRequest request, uint expectedVersion, Guid userId,
        CancellationToken ct = default)
    {
        var plan = await _context.MealPlans.FindAsync([planId], ct)
            ?? throw new KeyNotFoundException($"Meal plan with ID {planId} not found");

        VerifyVersion(plan, expectedVersion);

        // Verify the dependent entry belongs to this plan
        var entry = await _context.MealPlanEntries
            .FirstOrDefaultAsync(e => e.Id == entryId && e.MealPlanId == planId, ct)
            ?? throw new KeyNotFoundException($"Meal plan entry with ID {entryId} not found");

        // Verify batch cook item exists and belongs to the same plan
        var batchItem = await _context.BatchCookItems
            .Include(bci => bci.SourceEntry)
            .FirstOrDefaultAsync(bci => bci.Id == request.BatchCookItemId, ct)
            ?? throw new KeyNotFoundException($"Batch cook item with ID {request.BatchCookItemId} not found");

        if (batchItem.SourceEntry.MealPlanId != planId)
            throw new InvalidOperationException("Batch cook item does not belong to this meal plan");

        if (batchItem.SourceEntryId == entryId)
            throw new InvalidOperationException("Cannot link a batch cook item to its own source entry");

        // Check for duplicate
        var exists = await _context.BatchCookItemUsages
            .AnyAsync(u => u.BatchCookItemId == request.BatchCookItemId && u.DependentEntryId == entryId, ct);
        if (exists)
            throw new InvalidOperationException("This batch cook item is already linked to this entry");

        var usage = new BatchCookItemUsage
        {
            BatchCookItemId = request.BatchCookItemId,
            DependentEntryId = entryId,
            QuantityUsed = request.QuantityUsed
        };

        _context.BatchCookItemUsages.Add(usage);
        plan.UpdatedByUserId = userId;

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new MealPlanConcurrencyException(plan.UpdatedByUserId);
        }

        _logger.LogInformation("Linked batch cook item {BatchCookItemId} to entry {EntryId}", request.BatchCookItemId, entryId);

        // Reload with navigation
        var saved = await _context.BatchCookItemUsages
            .Include(u => u.DependentEntry)
                .ThenInclude(e => e.Meal)
            .FirstAsync(u => u.Id == usage.Id, ct);

        return new BatchCookItemUsageDto
        {
            Id = saved.Id,
            BatchCookItemId = saved.BatchCookItemId,
            DependentEntryId = saved.DependentEntryId,
            DependentEntryMealName = saved.DependentEntry.Meal?.Name,
            DependentEntryDayOfWeek = saved.DependentEntry.DayOfWeek,
            QuantityUsed = saved.QuantityUsed
        };
    }

    public async Task UnlinkBatchCookItemAsync(
        Guid planId, Guid entryId, Guid usageId, uint expectedVersion, Guid userId,
        CancellationToken ct = default)
    {
        var plan = await _context.MealPlans.FindAsync([planId], ct)
            ?? throw new KeyNotFoundException($"Meal plan with ID {planId} not found");

        VerifyVersion(plan, expectedVersion);

        var usage = await _context.BatchCookItemUsages
            .FirstOrDefaultAsync(u => u.Id == usageId && u.DependentEntryId == entryId, ct)
            ?? throw new KeyNotFoundException($"Batch cook item usage with ID {usageId} not found");

        // Verify entry belongs to plan
        var entryExists = await _context.MealPlanEntries
            .AnyAsync(e => e.Id == entryId && e.MealPlanId == planId, ct);
        if (!entryExists)
            throw new KeyNotFoundException($"Meal plan entry with ID {entryId} not found");

        _context.BatchCookItemUsages.Remove(usage);
        plan.UpdatedByUserId = userId;

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new MealPlanConcurrencyException(plan.UpdatedByUserId);
        }

        _logger.LogInformation("Unlinked batch cook item usage {UsageId} from entry {EntryId}", usageId, entryId);
    }

    public async Task<List<BatchCookSuggestionDto>> GetBatchCookSuggestionsAsync(Guid planId, Guid entryId, CancellationToken ct = default)
    {
        // Load the entry's meal items to get product IDs
        var entry = await _context.MealPlanEntries
            .Include(e => e.Meal)
                .ThenInclude(m => m!.Items)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.MealPlanId == planId, ct)
            ?? throw new KeyNotFoundException($"Meal plan entry with ID {entryId} not found");

        if (entry.Meal == null)
            return new List<BatchCookSuggestionDto>();

        // Collect all product IDs from this entry's meal (direct products)
        var entryProductIds = entry.Meal.Items
            .Where(i => i.ItemType == Domain.Enums.MealItemType.Product && i.ProductId.HasValue)
            .Select(i => i.ProductId!.Value)
            .ToHashSet();

        // Also include recipe ingredients
        var recipeIds = entry.Meal.Items
            .Where(i => i.ItemType == Domain.Enums.MealItemType.Recipe && i.RecipeId.HasValue)
            .Select(i => i.RecipeId!.Value)
            .ToList();

        if (recipeIds.Count > 0)
        {
            var recipeProductIds = await _context.Set<RecipePosition>()
                .Where(rp => recipeIds.Contains(rp.RecipeStep.RecipeId) && rp.ProductId != null)
                .Select(rp => rp.ProductId!.Value)
                .ToListAsync(ct);
            entryProductIds.UnionWith(recipeProductIds);
        }

        if (entryProductIds.Count == 0)
            return new List<BatchCookSuggestionDto>();

        // Get IDs of batch cook items already linked to this entry
        var alreadyLinkedItemIds = await _context.BatchCookItemUsages
            .Where(u => u.DependentEntryId == entryId)
            .Select(u => u.BatchCookItemId)
            .ToListAsync(ct);

        // Find matching batch cook items in the same plan
        var suggestions = await _context.BatchCookItems
            .Include(bci => bci.Product)
            .Include(bci => bci.QuantityUnit)
            .Include(bci => bci.SourceEntry)
                .ThenInclude(e => e.Meal)
            .Include(bci => bci.Usages)
            .Where(bci =>
                bci.SourceEntry.MealPlanId == planId &&
                bci.SourceEntryId != entryId &&
                entryProductIds.Contains(bci.ProductId) &&
                !alreadyLinkedItemIds.Contains(bci.Id))
            .ToListAsync(ct);

        return suggestions.Select(bci =>
        {
            decimal? remaining = null;
            if (bci.TotalQuantity.HasValue)
            {
                var used = bci.Usages.Sum(u => u.QuantityUsed ?? 0);
                remaining = Math.Max(0, bci.TotalQuantity.Value - used);
            }

            return new BatchCookSuggestionDto
            {
                BatchCookItemId = bci.Id,
                ProductId = bci.ProductId,
                ProductName = bci.Product.Name,
                SourceEntryId = bci.SourceEntryId,
                SourceMealName = bci.SourceEntry.Meal?.Name,
                SourceDayOfWeek = bci.SourceEntry.DayOfWeek,
                RemainingQuantity = remaining,
                QuantityUnitName = bci.QuantityUnit?.Name
            };
        }).ToList();
    }

    #endregion

    #region Private Helpers

    // What starts a note Famick writes for lines it can't count in purchase units: "also 2 Cup"
    // beside an amount to buy, or "needs 2 Cup" when those lines are all there is
    private const string AlsoNote = "also ";
    private const string NeedsNote = "needs ";

    /// <summary>
    /// A list item's note with <paramref name="addition"/>, the quantities Famick writes for lines
    /// it can't count in purchase units, in place of any it wrote before: adding the week again
    /// after a change doesn't leave two, and one no longer needed goes. The note's own
    /// "; "-separated parts are kept as they are.
    /// </summary>
    private static string? WithNote(string? existing, string? addition, HashSet<string> unitNames)
    {
        if (string.IsNullOrWhiteSpace(existing)) return addition ?? existing;

        var segments = existing.Split("; ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool Generated(string segment) => IsGeneratedNote(segment, unitNames);
        if (addition == null && !segments.Any(Generated)) return existing;

        var kept = segments.Where(segment => !Generated(segment)).ToList();
        if (addition != null) kept.Add(addition);
        return kept.Count == 0 ? null : string.Join("; ", kept);
    }

    /// <summary>
    /// Whether a note segment is one Famick wrote: <see cref="AlsoNote"/> or <see cref="NeedsNote"/>
    /// and then only quantities in the household's own units, as "also 2 Cup, 1 Handful".
    /// Anything else, "3 Cup", "needs 3 eggs" or "also 2 bags of basmati" included, is someone's own.
    /// </summary>
    private static bool IsGeneratedNote(string segment, HashSet<string> unitNames)
    {
        var prefix = segment.StartsWith(AlsoNote, StringComparison.Ordinal) ? AlsoNote
            : segment.StartsWith(NeedsNote, StringComparison.Ordinal) ? NeedsNote
            : null;
        if (prefix == null) return false;

        return segment[prefix.Length..].Split(", ").All(part =>
        {
            var space = part.IndexOf(' ');
            return space > 0
                && decimal.TryParse(part[..space], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)
                && unitNames.Contains(part[(space + 1)..]);
        });
    }

    /// <summary>
    /// A unit's name as a note gives it: without the commas and semicolons that separate a note's
    /// parts.
    /// </summary>
    private static string NoteUnit(string? name) =>
        (name ?? string.Empty).Replace(",", string.Empty).Replace(";", string.Empty).Trim();

    /// <summary>
    /// A meal line in its product's stock unit, when its own unit converts to it. One that doesn't
    /// convert, or whose product isn't loaded, is left as it is.
    /// </summary>
    private static (Guid ProductId, decimal Quantity, Guid? UnitId, Product? Product, string? UnitName) InStockUnit(
        (Guid ProductId, decimal Quantity, Guid? UnitId, Product? Product, string? UnitName) line,
        IReadOnlyDictionary<Guid, QuantityUnit> units)
    {
        if (line.Product is not { } product || line.UnitId == product.QuantityUnitIdStock)
            return line;
        if (ProductUnits.ToStock(product, line.UnitId, line.Quantity, units) is not { } inStock)
            return line;

        var stockUnitName = units.TryGetValue(product.QuantityUnitIdStock, out var stockUnit) ? stockUnit.Name : line.UnitName;
        return (line.ProductId, inStock, product.QuantityUnitIdStock, product, stockUnitName);
    }

    /// <summary>
    /// The products a meal uses and how much of each: its product items, and the ingredients of
    /// its recipes. A recipe line that isn't linked to a product has nothing to shop for, so it
    /// isn't one. Reads the meal's items with their products and units, and their recipes' steps
    /// and ingredients, as loaded.
    /// </summary>
    private static IEnumerable<(Guid ProductId, decimal Quantity, Guid? UnitId, Product? Product, string? UnitName)> MealProductLines(Meal meal)
    {
        foreach (var item in meal.Items)
        {
            if (item.ItemType == Domain.Enums.MealItemType.Product && item.ProductId is { } productId)
            {
                yield return (productId, item.ProductQuantity ?? 1, item.ProductQuantityUnitId, item.Product, item.ProductQuantityUnit?.Name);
            }
            else if (item.ItemType == Domain.Enums.MealItemType.Recipe && item.Recipe != null)
            {
                // RecipeStep -> RecipePosition (Ingredients)
                foreach (var ingredient in item.Recipe.Steps.SelectMany(s => s.Ingredients))
                {
                    if (ingredient.ProductId is { } ingredientProductId)
                        yield return (ingredientProductId, ingredient.Amount, ingredient.QuantityUnitId, ingredient.Product, ingredient.QuantityUnit?.Name);
                }
            }
        }
    }

    private IQueryable<MealPlan> GetPlanWithIncludes()
    {
        return _context.MealPlans
            .Include(mp => mp.UpdatedByUser)
            .Include(mp => mp.Entries.OrderBy(e => e.DayOfWeek).ThenBy(e => e.SortOrder))
                .ThenInclude(e => e.Meal)
                    .ThenInclude(m => m!.Items.OrderBy(i => i.SortOrder))
                        .ThenInclude(i => i.Product)
                            .ThenInclude(p => p!.Nutrition)
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.MealType)
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.BatchCookItems)
                    .ThenInclude(bci => bci.Product)
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.BatchCookItems)
                    .ThenInclude(bci => bci.QuantityUnit)
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.BatchCookItems)
                    .ThenInclude(bci => bci.Usages)
                        .ThenInclude(u => u.DependentEntry)
                            .ThenInclude(de => de.Meal)
            .Include(mp => mp.Entries)
                .ThenInclude(e => e.BatchCookItemUsages)
                    .ThenInclude(u => u.BatchCookItem)
                        .ThenInclude(bci => bci.Product);
    }

    private MealPlanDto MapToDto(MealPlan plan)
    {
        return new MealPlanDto
        {
            Id = plan.Id,
            WeekStartDate = plan.WeekStartDate,
            UpdatedByUserId = plan.UpdatedByUserId,
            UpdatedByUserName = plan.UpdatedByUser != null ? $"{plan.UpdatedByUser.FirstName} {plan.UpdatedByUser.LastName}".Trim() : null,
            Version = plan.Version,
            CreatedAt = plan.CreatedAt,
            UpdatedAt = plan.UpdatedAt,
            Entries = plan.Entries.OrderBy(e => e.DayOfWeek).ThenBy(e => e.SortOrder).Select(e => new MealPlanEntryDto
            {
                Id = e.Id,
                MealId = e.MealId,
                MealName = e.Meal?.Name,
                InlineNote = e.InlineNote,
                MealTypeId = e.MealTypeId,
                MealTypeName = e.MealType.Name,
                DayOfWeek = e.DayOfWeek,
                SortOrder = e.SortOrder,
                IsBatchSource = e.IsBatchSource,
                BatchSourceEntryId = e.BatchSourceEntryId,
                BatchCookItems = e.BatchCookItems.Select(MapBatchCookItemToDto).ToList(),
                BatchCookItemUsages = e.BatchCookItemUsages.Select(u => new BatchCookItemUsageDto
                {
                    Id = u.Id,
                    BatchCookItemId = u.BatchCookItemId,
                    DependentEntryId = u.DependentEntryId,
                    DependentEntryMealName = u.DependentEntry?.Meal?.Name,
                    DependentEntryDayOfWeek = u.DependentEntry?.DayOfWeek ?? 0,
                    QuantityUsed = u.QuantityUsed
                }).ToList()
            }).ToList()
        };
    }

    private async Task<MealPlanEntryDto> ReloadEntryAsync(Guid entryId, CancellationToken ct)
    {
        var entry = await _context.MealPlanEntries
            .Include(e => e.Meal)
            .Include(e => e.MealType)
            .Include(e => e.BatchCookItems)
                .ThenInclude(bci => bci.Product)
            .Include(e => e.BatchCookItems)
                .ThenInclude(bci => bci.QuantityUnit)
            .Include(e => e.BatchCookItems)
                .ThenInclude(bci => bci.Usages)
                    .ThenInclude(u => u.DependentEntry)
                        .ThenInclude(de => de.Meal)
            .Include(e => e.BatchCookItemUsages)
                .ThenInclude(u => u.BatchCookItem)
                    .ThenInclude(bci => bci.Product)
            .FirstOrDefaultAsync(e => e.Id == entryId, ct)
            ?? throw new KeyNotFoundException($"Entry {entryId} not found");

        return new MealPlanEntryDto
        {
            Id = entry.Id,
            MealId = entry.MealId,
            MealName = entry.Meal?.Name,
            InlineNote = entry.InlineNote,
            MealTypeId = entry.MealTypeId,
            MealTypeName = entry.MealType.Name,
            DayOfWeek = entry.DayOfWeek,
            SortOrder = entry.SortOrder,
            IsBatchSource = entry.IsBatchSource,
            BatchSourceEntryId = entry.BatchSourceEntryId,
            BatchCookItems = entry.BatchCookItems.Select(MapBatchCookItemToDto).ToList(),
            BatchCookItemUsages = entry.BatchCookItemUsages.Select(u => new BatchCookItemUsageDto
            {
                Id = u.Id,
                BatchCookItemId = u.BatchCookItemId,
                DependentEntryId = u.DependentEntryId,
                DependentEntryMealName = u.DependentEntry?.Meal?.Name,
                DependentEntryDayOfWeek = u.DependentEntry?.DayOfWeek ?? 0,
                QuantityUsed = u.QuantityUsed
            }).ToList()
        };
    }

    private static void VerifyVersion(MealPlan plan, uint expectedVersion)
    {
        if (plan.Version != expectedVersion)
            throw new MealPlanConcurrencyException(plan.UpdatedByUserId);
    }

    private async Task<BatchCookItemDto> ReloadBatchCookItemAsync(Guid batchCookItemId, CancellationToken ct)
    {
        var item = await _context.BatchCookItems
            .Include(bci => bci.Product)
            .Include(bci => bci.QuantityUnit)
            .Include(bci => bci.Usages)
                .ThenInclude(u => u.DependentEntry)
                    .ThenInclude(e => e.Meal)
            .FirstAsync(bci => bci.Id == batchCookItemId, ct);

        return MapBatchCookItemToDto(item);
    }

    private static BatchCookItemDto MapBatchCookItemToDto(BatchCookItem bci)
    {
        return new BatchCookItemDto
        {
            Id = bci.Id,
            SourceEntryId = bci.SourceEntryId,
            ProductId = bci.ProductId,
            ProductName = bci.Product?.Name ?? string.Empty,
            TotalQuantity = bci.TotalQuantity,
            QuantityUnitId = bci.QuantityUnitId,
            QuantityUnitName = bci.QuantityUnit?.Name,
            Usages = bci.Usages?.Select(u => new BatchCookItemUsageDto
            {
                Id = u.Id,
                BatchCookItemId = u.BatchCookItemId,
                DependentEntryId = u.DependentEntryId,
                DependentEntryMealName = u.DependentEntry?.Meal?.Name,
                DependentEntryDayOfWeek = u.DependentEntry?.DayOfWeek ?? 0,
                QuantityUsed = u.QuantityUsed
            }).ToList() ?? new()
        };
    }

    private static string GetDayName(int dayOfWeek) => dayOfWeek switch
    {
        0 => "Mon",
        1 => "Tue",
        2 => "Wed",
        3 => "Thu",
        4 => "Fri",
        5 => "Sat",
        6 => "Sun",
        _ => ""
    };

    #endregion
}

/// <summary>
/// Thrown when a concurrent edit is detected on a meal plan.
/// </summary>
public class MealPlanConcurrencyException : Exception
{
    public Guid? UpdatedByUserId { get; }

    public MealPlanConcurrencyException(Guid? updatedByUserId)
        : base("The meal plan was modified by another user")
    {
        UpdatedByUserId = updatedByUserId;
    }
}

/// <summary>
/// Thrown when attempting to delete a batch source entry that has linked dependents
/// without specifying a batch action (convert or cascade).
/// </summary>
public class BatchSourceHasDependentsException : Exception
{
    public int DependentCount { get; }

    public BatchSourceHasDependentsException(int dependentCount)
        : base($"This batch source has {dependentCount} linked entries") =>
        DependentCount = dependentCount;
}
