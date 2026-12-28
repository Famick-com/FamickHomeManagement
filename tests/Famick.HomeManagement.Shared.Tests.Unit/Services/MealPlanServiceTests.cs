using Famick.HomeManagement.Core.DTOs.MealPlanner;
using Famick.HomeManagement.Core.DTOs.ShoppingLists;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

public class MealPlanServiceTests : IDisposable
{
    private readonly HomeManagementDbContext _context;
    private readonly MealPlanService _service;
    private readonly Mock<IAllergenWarningService> _allergenService = new();
    private readonly Mock<IShoppingListService> _shoppingLists = new();
    private readonly Guid _tenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private readonly Guid _userId = Guid.Parse("00000000-0000-0000-0000-000000000099");

    public MealPlanServiceTests()
    {
        var options = new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.Setup(t => t.TenantId).Returns(_tenantId);

        _context = new HomeManagementDbContext(options, tenantProvider.Object);

        _allergenService
            .Setup(s => s.CheckMealPlanAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MealPlanAllergenWarningsDto
            {
                MealPlanId = Guid.Empty,
                HasWarnings = false,
                Warnings = new List<AllergenWarningDto>()
            });

        var logger = new Mock<ILogger<MealPlanService>>();

        _service = new MealPlanService(_context, _allergenService.Object, _shoppingLists.Object, logger.Object);
    }

    public void Dispose()
    {
        _context.Dispose();
    }

    private async Task<(MealPlan Plan, MealType MealType, Meal Meal)> SeedPlanWithMealTypeAndMeal()
    {
        var mealType = new MealType
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Breakfast", SortOrder = 0
        };
        var meal = new Meal
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Pancakes",
            Items = new List<MealItem>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ItemType = MealItemType.Freetext,
                    FreetextDescription = "Pancake batter",
                    SortOrder = 0
                }
            }
        };
        var plan = new MealPlan
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            WeekStartDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-(int)DateTime.UtcNow.DayOfWeek + 1),
            Version = 1
        };

        _context.MealTypes.Add(mealType);
        _context.Meals.Add(meal);
        _context.MealPlans.Add(plan);
        await _context.SaveChangesAsync();

        return (plan, mealType, meal);
    }

    [Fact]
    public async Task GetOrCreateForWeekAsync_NoPlanExists_CreatesNewPlan()
    {
        var weekStart = new DateOnly(2026, 3, 2); // A Monday

        var result = await _service.GetOrCreateForWeekAsync(weekStart);

        result.Should().NotBeNull();
        result.WeekStartDate.Should().Be(weekStart);
        result.Entries.Should().BeEmpty();

        var saved = await _context.MealPlans.FirstOrDefaultAsync(p => p.WeekStartDate == weekStart);
        saved.Should().NotBeNull();
    }

    [Fact]
    public async Task GetOrCreateForWeekAsync_PlanExists_ReturnsExisting()
    {
        var weekStart = new DateOnly(2026, 3, 2);
        var planId = Guid.NewGuid();
        _context.MealPlans.Add(new MealPlan
        {
            Id = planId, TenantId = _tenantId, WeekStartDate = weekStart
        });
        await _context.SaveChangesAsync();

        var result = await _service.GetOrCreateForWeekAsync(weekStart);

        result.Should().NotBeNull();
        result.Id.Should().Be(planId);
    }

    [Fact]
    public async Task GetByIdAsync_ExistingPlan_ReturnsPlan()
    {
        var planId = Guid.NewGuid();
        _context.MealPlans.Add(new MealPlan
        {
            Id = planId, TenantId = _tenantId, WeekStartDate = new DateOnly(2026, 3, 2)
        });
        await _context.SaveChangesAsync();

        var result = await _service.GetByIdAsync(planId);

        result.Should().NotBeNull();
        result!.Id.Should().Be(planId);
    }

    [Fact]
    public async Task GetByIdAsync_NonExistent_ReturnsNull()
    {
        var result = await _service.GetByIdAsync(Guid.NewGuid());

        result.Should().BeNull();
    }

    [Fact]
    public async Task ListAsync_ReturnsAllPlans()
    {
        _context.MealPlans.AddRange(
            new MealPlan { Id = Guid.NewGuid(), TenantId = _tenantId, WeekStartDate = new DateOnly(2026, 3, 2) },
            new MealPlan { Id = Guid.NewGuid(), TenantId = _tenantId, WeekStartDate = new DateOnly(2026, 3, 9) }
        );
        await _context.SaveChangesAsync();

        var result = await _service.ListAsync();

        result.Should().HaveCount(2);
    }

    [Fact]
    public async Task DeleteAsync_ExistingPlan_DeletesSuccessfully()
    {
        var planId = Guid.NewGuid();
        _context.MealPlans.Add(new MealPlan
        {
            Id = planId, TenantId = _tenantId, WeekStartDate = new DateOnly(2026, 3, 2)
        });
        await _context.SaveChangesAsync();

        await _service.DeleteAsync(planId);

        var deleted = await _context.MealPlans.FindAsync(planId);
        deleted.Should().BeNull();
    }

    [Fact]
    public async Task DeleteAsync_NonExistent_ThrowsKeyNotFoundException()
    {
        var act = () => _service.DeleteAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task AddEntryAsync_ValidMealEntry_CreatesEntry()
    {
        var (plan, mealType, meal) = await SeedPlanWithMealTypeAndMeal();

        var request = new CreateMealPlanEntryRequest
        {
            MealId = meal.Id,
            MealTypeId = mealType.Id,
            DayOfWeek = 0,
            SortOrder = 0
        };

        var result = await _service.AddEntryAsync(plan.Id, request, plan.Version, _userId);

        result.Should().NotBeNull();
        result.MealId.Should().Be(meal.Id);
        result.MealTypeId.Should().Be(mealType.Id);
        result.DayOfWeek.Should().Be(0);
    }

    [Fact]
    public async Task AddEntryAsync_InlineNote_CreatesEntry()
    {
        var (plan, mealType, _) = await SeedPlanWithMealTypeAndMeal();

        var request = new CreateMealPlanEntryRequest
        {
            InlineNote = "Leftovers from yesterday",
            MealTypeId = mealType.Id,
            DayOfWeek = 1,
            SortOrder = 0
        };

        var result = await _service.AddEntryAsync(plan.Id, request, plan.Version, _userId);

        result.Should().NotBeNull();
        result.InlineNote.Should().Be("Leftovers from yesterday");
        result.MealId.Should().BeNull();
    }

    [Fact]
    public async Task AddEntryAsync_NonExistentPlan_ThrowsKeyNotFoundException()
    {
        var request = new CreateMealPlanEntryRequest
        {
            InlineNote = "Test",
            MealTypeId = Guid.NewGuid(),
            DayOfWeek = 0,
            SortOrder = 0
        };

        var act = () => _service.AddEntryAsync(Guid.NewGuid(), request, 0, _userId);

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task AddEntryAsync_WrongVersion_ThrowsMealPlanConcurrencyException()
    {
        var (plan, mealType, meal) = await SeedPlanWithMealTypeAndMeal();

        var request = new CreateMealPlanEntryRequest
        {
            MealId = meal.Id,
            MealTypeId = mealType.Id,
            DayOfWeek = 0,
            SortOrder = 0
        };

        var act = () => _service.AddEntryAsync(plan.Id, request, 999, _userId);

        await act.Should().ThrowAsync<MealPlanConcurrencyException>();
    }

    [Fact]
    public async Task DeleteEntryAsync_ExistingEntry_DeletesSuccessfully()
    {
        var (plan, mealType, meal) = await SeedPlanWithMealTypeAndMeal();
        var entryId = Guid.NewGuid();
        _context.Set<MealPlanEntry>().Add(new MealPlanEntry
        {
            Id = entryId,
            MealPlanId = plan.Id,
            MealId = meal.Id,
            MealTypeId = mealType.Id,
            DayOfWeek = 0,
            SortOrder = 0
        });
        await _context.SaveChangesAsync();

        await _service.DeleteEntryAsync(plan.Id, entryId, plan.Version, _userId);

        var deleted = await _context.Set<MealPlanEntry>().FindAsync(entryId);
        deleted.Should().BeNull();
    }

    [Fact]
    public async Task GetTodaysMealsAsync_NoPlan_ReturnsEmptyResult()
    {
        var result = await _service.GetTodaysMealsAsync();

        result.Should().NotBeNull();
        result.MealGroups.Should().BeEmpty();
    }

    [Fact]
    public async Task GetNutritionAsync_NonExistent_ThrowsKeyNotFoundException()
    {
        var act = () => _service.GetNutritionAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task GenerateShoppingListAsync_NonExistent_ThrowsKeyNotFoundException()
    {
        var request = new GenerateShoppingListRequest { ShoppingListId = Guid.NewGuid() };

        var act = () => _service.GenerateShoppingListAsync(Guid.NewGuid(), request);

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    // ---- Shopping list from the week's meals -------------------------------------------------

    private readonly Guid _flour = Guid.NewGuid();
    private readonly Guid _eggs = Guid.NewGuid();

    /// <summary>
    /// A week whose one meal needs 3 flour (1 in stock), 2 eggs (5 in stock) and some untracked
    /// pancake batter.
    /// </summary>
    private async Task<MealPlan> SeedWeekNeedingFlourAndEggs()
    {
        var (plan, mealType, meal) = await SeedPlanWithMealTypeAndMeal();

        foreach (var (id, name, stock) in new[] { (_flour, "Flour", 1m), (_eggs, "Eggs", 5m) })
        {
            _context.Products.Add(new Product { Id = id, TenantId = _tenantId, Name = name, IsActive = true });
            _context.Stock.Add(new StockEntry
            {
                Id = Guid.NewGuid(), TenantId = _tenantId, ProductId = id, Amount = stock, StockId = $"s-{name}"
            });
        }

        _context.Set<MealItem>().AddRange(
            new MealItem { Id = Guid.NewGuid(), MealId = meal.Id, ItemType = MealItemType.Product, ProductId = _flour, ProductQuantity = 3, SortOrder = 1 },
            new MealItem { Id = Guid.NewGuid(), MealId = meal.Id, ItemType = MealItemType.Product, ProductId = _eggs, ProductQuantity = 2, SortOrder = 2 });
        _context.Set<MealPlanEntry>().Add(new MealPlanEntry
        {
            Id = Guid.NewGuid(), MealPlanId = plan.Id, MealId = meal.Id, MealTypeId = mealType.Id, DayOfWeek = 0, SortOrder = 0
        });
        await _context.SaveChangesAsync();
        return plan;
    }

    private void GivenShoppingList(Guid listId, params ShoppingListItemDto[] items) =>
        _shoppingLists
            .Setup(s => s.GetListByIdAsync(listId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShoppingListDto { Id = listId, Items = items.ToList() });

    [Fact]
    public async Task GenerateShoppingListAsync_PreviewsTheWeekWithoutAList()
    {
        var plan = await SeedWeekNeedingFlourAndEggs();

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.NeededItems.Should().ContainSingle(i => i.ProductId == _flour && i.Quantity == 3 && i.CurrentStock == 1);
        preview.InStockItems.Should().ContainSingle(i => i.ProductId == _eggs && i.Quantity == 2);
        preview.UntrackedItems.Should().Equal("Pancake batter");
        _shoppingLists.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AddToShoppingListAsync_AddsWhatStockIsShortOf()
    {
        var plan = await SeedWeekNeedingFlourAndEggs();
        var listId = Guid.NewGuid();
        GivenShoppingList(listId);

        var result = await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        result.ShoppingListId.Should().Be(listId);
        result.AddedCount.Should().Be(1);
        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _flour && r.Amount == 2),
            It.IsAny<CancellationToken>()), Times.Once);
        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _eggs), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddToShoppingListAsync_IncludeInStock_AddsTheFullAmountOfEverything()
    {
        var plan = await SeedWeekNeedingFlourAndEggs();
        var listId = Guid.NewGuid();
        GivenShoppingList(listId);

        var result = await _service.AddToShoppingListAsync(plan.Id,
            new GenerateShoppingListRequest { ShoppingListId = listId, IncludeInStock = true });

        result.AddedCount.Should().Be(2);
        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _flour && r.Amount == 3), It.IsAny<CancellationToken>()), Times.Once);
        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _eggs && r.Amount == 2), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_TopsUpAnItemAlreadyOnTheList()
    {
        var plan = await SeedWeekNeedingFlourAndEggs();
        var listId = Guid.NewGuid();
        var onList = new ShoppingListItemDto { Id = Guid.NewGuid(), ProductId = _flour, Amount = 1, Note = "the good kind" };
        GivenShoppingList(listId, onList);

        var result = await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        result.AddedCount.Should().Be(1);
        _shoppingLists.Verify(s => s.UpdateItemAsync(onList.Id,
            It.Is<UpdateShoppingListItemRequest>(r => r.Amount == 2 && r.Note == "the good kind"),
            It.IsAny<CancellationToken>()), Times.Once);
        _shoppingLists.Verify(s => s.AddItemAsync(It.IsAny<Guid>(), It.IsAny<AddShoppingListItemRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddToShoppingListAsync_CountsAParentItemsChildCheckOffsAsBought()
    {
        // Flour is short by 2. The list has 3, of which 2 were checked off as a child product, so
        // only 1 is still to buy and the item is topped up by 1 from its 3.
        var plan = await SeedWeekNeedingFlourAndEggs();
        var listId = Guid.NewGuid();
        var parent = new ShoppingListItemDto
        {
            Id = Guid.NewGuid(), ProductId = _flour, Amount = 3, IsParentProduct = true, ChildPurchasedQuantity = 2
        };
        GivenShoppingList(listId, parent);

        var result = await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        result.AddedCount.Should().Be(1);
        _shoppingLists.Verify(s => s.UpdateItemAsync(parent.Id,
            It.Is<UpdateShoppingListItemRequest>(r => r.Amount == 4), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_AParentItemWithEnoughStillToBuyIsLeftAlone()
    {
        var plan = await SeedWeekNeedingFlourAndEggs();
        var listId = Guid.NewGuid();
        GivenShoppingList(listId, new ShoppingListItemDto
        {
            Id = Guid.NewGuid(), ProductId = _flour, Amount = 4, IsParentProduct = true, ChildPurchasedQuantity = 1,
            // Not what counts for a parent: its own purchases are its children's.
            PurchasedQuantity = 4
        });

        var result = await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        result.AlreadyOnListCount.Should().Be(1);
        _shoppingLists.Verify(s => s.UpdateItemAsync(It.IsAny<Guid>(), It.IsAny<UpdateShoppingListItemRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddToShoppingListAsync_AddsNothingTheListAlreadyHasEnoughOf()
    {
        var plan = await SeedWeekNeedingFlourAndEggs();
        var listId = Guid.NewGuid();
        GivenShoppingList(listId,
            new ShoppingListItemDto { Id = Guid.NewGuid(), ProductId = _flour, Amount = 2 },
            // A bought item doesn't count toward what is still to buy.
            new ShoppingListItemDto { Id = Guid.NewGuid(), ProductId = _flour, Amount = 5, IsPurchased = true });

        var result = await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        result.AddedCount.Should().Be(0);
        result.AlreadyOnListCount.Should().Be(1);
        _shoppingLists.Verify(s => s.AddItemAsync(It.IsAny<Guid>(), It.IsAny<AddShoppingListItemRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _shoppingLists.Verify(s => s.UpdateItemAsync(It.IsAny<Guid>(), It.IsAny<UpdateShoppingListItemRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddToShoppingListAsync_MissingList_ThrowsKeyNotFoundException()
    {
        var plan = await SeedWeekNeedingFlourAndEggs();

        var act = () => _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = Guid.NewGuid() });

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task AddToShoppingListAsync_MissingList_IsFoundOutBeforeThePlanIsRead()
    {
        // No plan with this id either: the list is looked up first, so that's what's reported.
        var listId = Guid.NewGuid();

        var act = () => _service.AddToShoppingListAsync(Guid.NewGuid(), new GenerateShoppingListRequest { ShoppingListId = listId });

        (await act.Should().ThrowAsync<KeyNotFoundException>()).WithMessage($"*{listId}*");
    }

    // ---- Today -------------------------------------------------------------------------------

    [Fact]
    public async Task GetTodaysMealsAsync_UsesTheHouseholdsDateNotUtcs()
    {
        // Sunday 13 December, 10 PM in New York: already Monday the 14th, a new week, in UTC.
        _context.Tenants.Add(new Tenant { Id = _tenantId, Name = "Test Home", TimeZoneId = "America/New_York" });
        var mealType = new MealType { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Dinner", SortOrder = 0 };
        var plan = new MealPlan { Id = Guid.NewGuid(), TenantId = _tenantId, WeekStartDate = new DateOnly(2026, 12, 7) };
        _context.MealTypes.Add(mealType);
        _context.MealPlans.Add(plan);
        _context.Set<MealPlanEntry>().Add(new MealPlanEntry
        {
            Id = Guid.NewGuid(), MealPlanId = plan.Id, MealTypeId = mealType.Id, InlineNote = "Leftovers", DayOfWeek = 6, SortOrder = 0
        });
        await _context.SaveChangesAsync();

        var clock = new ManualClock(new DateTimeOffset(2026, 12, 14, 3, 0, 0, TimeSpan.Zero));
        var service = new MealPlanService(_context, _allergenService.Object, _shoppingLists.Object,
            new Mock<ILogger<MealPlanService>>().Object, clock);

        var result = await service.GetTodaysMealsAsync();

        result.Date.Should().Be(new DateOnly(2026, 12, 13));
        result.MealGroups.Should().ContainSingle()
            .Which.Entries.Should().ContainSingle(e => e.InlineNote == "Leftovers");
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
