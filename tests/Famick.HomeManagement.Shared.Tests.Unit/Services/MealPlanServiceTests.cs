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

    // ---- Batch cooking a recipe meal ---------------------------------------------------------

    private readonly Guid _beans = Guid.NewGuid();

    /// <summary>
    /// A week with a meal that's only a recipe (chili: 2 beans, none in stock) planned on Monday
    /// and again on Wednesday, the Wednesday one linked to Monday's batch when
    /// <paramref name="linked"/>.
    /// </summary>
    private async Task<(MealPlan Plan, MealPlanEntry Monday, MealPlanEntry Wednesday)> SeedChiliTwice(bool linked)
    {
        var (plan, mealType, _) = await SeedPlanWithMealTypeAndMeal();

        _context.Products.Add(new Product { Id = _beans, TenantId = _tenantId, Name = "Beans", IsActive = true });
        var recipe = new Recipe { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Chili" };
        var step = new RecipeStep { Id = Guid.NewGuid(), TenantId = _tenantId, RecipeId = recipe.Id, StepOrder = 1, Instructions = "Simmer" };
        _context.Set<Recipe>().Add(recipe);
        _context.Set<RecipeStep>().Add(step);
        _context.Set<RecipePosition>().AddRange(
            new RecipePosition { Id = Guid.NewGuid(), TenantId = _tenantId, RecipeStepId = step.Id, ProductId = _beans, Amount = 2 },
            new RecipePosition { Id = Guid.NewGuid(), TenantId = _tenantId, RecipeStepId = step.Id, OriginalText = "A pinch of salt", Amount = 1 });

        var chili = new Meal { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Chili" };
        _context.Meals.Add(chili);
        _context.Set<MealItem>().Add(new MealItem
        {
            Id = Guid.NewGuid(), MealId = chili.Id, ItemType = MealItemType.Recipe, RecipeId = recipe.Id, SortOrder = 0
        });

        var monday = new MealPlanEntry
        {
            Id = Guid.NewGuid(), MealPlanId = plan.Id, MealId = chili.Id, MealTypeId = mealType.Id, DayOfWeek = 0,
            IsBatchSource = linked
        };
        var wednesday = new MealPlanEntry
        {
            Id = Guid.NewGuid(), MealPlanId = plan.Id, MealId = chili.Id, MealTypeId = mealType.Id, DayOfWeek = 2,
            BatchSourceEntryId = linked ? monday.Id : null
        };
        _context.Set<MealPlanEntry>().AddRange(monday, wednesday);
        await _context.SaveChangesAsync();
        return (plan, monday, wednesday);
    }

    [Fact]
    public async Task GenerateShoppingListAsync_ARecipeMealLinkedToItsBatch_CountsItsIngredientsOnce()
    {
        var (plan, _, _) = await SeedChiliTwice(linked: true);

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.NeededItems.Should().ContainSingle(i => i.ProductId == _beans)
            .Which.Should().Match<ShoppingListPreviewItemDto>(i =>
                i.Quantity == 2 && i.BatchCoveredQuantity == 2 && i.BatchSourceDescription == "Mon's Chili");
    }

    [Fact]
    public async Task GenerateShoppingListAsync_ARecipeMealPlannedTwiceWithoutALink_CountsItsIngredientsTwice()
    {
        var (plan, _, _) = await SeedChiliTwice(linked: false);

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.NeededItems.Should().ContainSingle(i => i.ProductId == _beans)
            .Which.Should().Match<ShoppingListPreviewItemDto>(i => i.Quantity == 4 && i.BatchCoveredQuantity == null);
    }

    [Fact]
    public async Task GenerateShoppingListAsync_ABatchCookedIngredient_CoversARecipesIngredientByItsAmount()
    {
        // Monday's beans marked as batch-cooked and used by Wednesday, with no amount given: the
        // amount Wednesday's recipe calls for is covered.
        var (plan, monday, wednesday) = await SeedChiliTwice(linked: false);
        var batchItem = new BatchCookItem { Id = Guid.NewGuid(), SourceEntryId = monday.Id, ProductId = _beans };
        _context.Set<BatchCookItem>().Add(batchItem);
        _context.Set<BatchCookItemUsage>().Add(new BatchCookItemUsage
        {
            Id = Guid.NewGuid(), BatchCookItemId = batchItem.Id, DependentEntryId = wednesday.Id
        });
        await _context.SaveChangesAsync();

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.NeededItems.Should().ContainSingle(i => i.ProductId == _beans)
            .Which.Should().Match<ShoppingListPreviewItemDto>(i => i.Quantity == 2 && i.BatchCoveredQuantity == 2);
    }

    [Fact]
    public async Task AddToShoppingListAsync_ARecipeMealLinkedToItsBatch_AddsItsIngredientsOnce()
    {
        var (plan, _, _) = await SeedChiliTwice(linked: true);
        var listId = Guid.NewGuid();
        GivenShoppingList(listId);

        var result = await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        result.AddedCount.Should().Be(1);
        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _beans && r.Amount == 2),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GenerateShoppingListAsync_ALinkedMealUsingAnIngredientBatchToo_IsCoveredOnlyOnce()
    {
        // Wednesday is linked to Monday's whole meal and also uses Monday's batch-cooked beans:
        // Wednesday's 2 beans are covered, not 4, so Monday's 2 are still bought.
        var (plan, monday, wednesday) = await SeedChiliTwice(linked: true);
        var batchItem = new BatchCookItem { Id = Guid.NewGuid(), SourceEntryId = monday.Id, ProductId = _beans };
        _context.Set<BatchCookItem>().Add(batchItem);
        _context.Set<BatchCookItemUsage>().Add(new BatchCookItemUsage
        {
            Id = Guid.NewGuid(), BatchCookItemId = batchItem.Id, DependentEntryId = wednesday.Id
        });
        await _context.SaveChangesAsync();

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.BatchCoveredItems.Should().BeEmpty();
        preview.NeededItems.Should().ContainSingle(i => i.ProductId == _beans)
            .Which.Should().Match<ShoppingListPreviewItemDto>(i => i.Quantity == 2 && i.BatchCoveredQuantity == 2);
    }

    // ---- Units ---------------------------------------------------------------------------------

    private readonly Guid _rice = Guid.NewGuid();

    /// <summary>
    /// A week with one meal using rice (none in stock, counted in <paramref name="stockUnit"/>) as
    /// a product item and as a recipe ingredient.
    /// </summary>
    private async Task<MealPlan> SeedRiceTwiceInOneMeal(
        QuantityUnit stockUnit, (decimal Amount, QuantityUnit Unit) item, (decimal Amount, QuantityUnit Unit) ingredient,
        decimal stock = 0, QuantityUnit? purchaseUnit = null, decimal purchaseToStock = 1)
    {
        var (plan, mealType, _) = await SeedPlanWithMealTypeAndMeal();
        foreach (var unit in new[] { stockUnit, item.Unit, ingredient.Unit, purchaseUnit ?? stockUnit }.DistinctBy(u => u.Id))
            _context.QuantityUnits.Add(unit);
        _context.Products.Add(new Product
        {
            Id = _rice, TenantId = _tenantId, Name = "Rice", IsActive = true,
            QuantityUnitIdStock = stockUnit.Id, QuantityUnitIdPurchase = (purchaseUnit ?? stockUnit).Id,
            QuantityUnitFactorPurchaseToStock = purchaseToStock
        });
        if (stock > 0)
            _context.Stock.Add(new StockEntry { Id = Guid.NewGuid(), TenantId = _tenantId, ProductId = _rice, Amount = stock, StockId = "s-rice" });

        var recipe = new Recipe { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Rice pudding" };
        var step = new RecipeStep { Id = Guid.NewGuid(), TenantId = _tenantId, RecipeId = recipe.Id, StepOrder = 1, Instructions = "Stir" };
        _context.Set<Recipe>().Add(recipe);
        _context.Set<RecipeStep>().Add(step);
        _context.Set<RecipePosition>().Add(new RecipePosition
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, RecipeStepId = step.Id, ProductId = _rice,
            Amount = ingredient.Amount, QuantityUnitId = ingredient.Unit.Id
        });

        var meal = new Meal { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Rice night" };
        _context.Meals.Add(meal);
        _context.Set<MealItem>().AddRange(
            new MealItem
            {
                Id = Guid.NewGuid(), MealId = meal.Id, ItemType = MealItemType.Product, ProductId = _rice,
                ProductQuantity = item.Amount, ProductQuantityUnitId = item.Unit.Id, SortOrder = 0
            },
            new MealItem { Id = Guid.NewGuid(), MealId = meal.Id, ItemType = MealItemType.Recipe, RecipeId = recipe.Id, SortOrder = 1 });
        _context.Set<MealPlanEntry>().Add(new MealPlanEntry
        {
            Id = Guid.NewGuid(), MealPlanId = plan.Id, MealId = meal.Id, MealTypeId = mealType.Id, DayOfWeek = 0
        });
        await _context.SaveChangesAsync();
        return plan;
    }

    private QuantityUnit Unit(string name, StandardUnit? standard = null) =>
        new() { Id = Guid.NewGuid(), TenantId = _tenantId, Name = name, NamePlural = name + "s", StandardUnit = standard };

    [Fact]
    public async Task GenerateShoppingListAsync_AnItemAndAnIngredientInTheSameUnit_AreOneLine()
    {
        var bag = Unit("Bag");
        var plan = await SeedRiceTwiceInOneMeal(bag, (1, bag), (2, bag));

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.NeededItems.Should().ContainSingle(i => i.ProductId == _rice)
            .Which.Should().Match<ShoppingListPreviewItemDto>(i => i.Quantity == 3 && i.QuantityUnitName == "Bag");
    }

    [Fact]
    public async Task GenerateShoppingListAsync_UnitsThatConvert_AddUpInTheStockUnit()
    {
        var cup = Unit("Cup", StandardUnit.Cup);
        var tablespoon = Unit("Tablespoon", StandardUnit.Tablespoon);
        var plan = await SeedRiceTwiceInOneMeal(cup, (1, cup), (8, tablespoon));

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.NeededItems.Should().ContainSingle(i => i.ProductId == _rice)
            .Which.Should().Match<ShoppingListPreviewItemDto>(i => i.Quantity == 1.5m && i.QuantityUnitName == "Cup");
    }

    [Fact]
    public async Task GenerateShoppingListAsync_UnitsThatDontConvert_StaySeparateLines()
    {
        var bag = Unit("Bag");
        var cup = Unit("Cup", StandardUnit.Cup);
        var plan = await SeedRiceTwiceInOneMeal(bag, (1, bag), (2, cup));

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.NeededItems.Where(i => i.ProductId == _rice)
            .Select(i => (i.Quantity, i.QuantityUnitName))
            .Should().BeEquivalentTo(new[] { (1m, "Bag"), (2m, "Cup") });
    }

    [Fact]
    public async Task AddToShoppingListAsync_ALineThatDoesntConvert_IsNamedInTheNoteNotAddedToTheAmount()
    {
        var bag = Unit("Bag");
        var cup = Unit("Cup", StandardUnit.Cup);
        var plan = await SeedRiceTwiceInOneMeal(bag, (1, bag), (2, cup));
        var listId = Guid.NewGuid();
        GivenShoppingList(listId);

        var result = await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        result.AddedCount.Should().Be(1);
        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _rice && r.Amount == 1 && r.Note == "also 2 Cup"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_ToppingUpAddsTheNoteAfterTheItemsOwn()
    {
        var bag = Unit("Bag");
        var cup = Unit("Cup", StandardUnit.Cup);
        var plan = await SeedRiceTwiceInOneMeal(bag, (2, bag), (2, cup));
        var listId = Guid.NewGuid();
        var onList = new ShoppingListItemDto { Id = Guid.NewGuid(), ProductId = _rice, Amount = 1, Note = "Organic" };
        GivenShoppingList(listId, onList);

        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        _shoppingLists.Verify(s => s.UpdateItemAsync(onList.Id,
            It.Is<UpdateShoppingListItemRequest>(r => r.Amount == 2 && r.Note == "Organic; also 2 Cup"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_AddingTheWeekAgain_DoesntRepeatTheNote()
    {
        var bag = Unit("Bag");
        var cup = Unit("Cup", StandardUnit.Cup);
        var plan = await SeedRiceTwiceInOneMeal(bag, (2, bag), (2, cup));
        var listId = Guid.NewGuid();
        var onList = new ShoppingListItemDto { Id = Guid.NewGuid(), ProductId = _rice, Amount = 2, Note = "Organic; also 2 Cup" };
        GivenShoppingList(listId, onList);

        var result = await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        result.AlreadyOnListCount.Should().Be(1);
        _shoppingLists.Verify(s => s.UpdateItemAsync(It.IsAny<Guid>(), It.IsAny<UpdateShoppingListItemRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _shoppingLists.Verify(s => s.AddItemAsync(It.IsAny<Guid>(), It.IsAny<AddShoppingListItemRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    // The amount that doesn't convert changed: the old one is replaced, not kept beside it
    [InlineData("Organic; also 3 Cup", 1, "Organic; also 2 Cup")]
    // A whole part is compared: 12 cups isn't 2 cups
    [InlineData("Organic; also 12 Cup", 2, "Organic; also 2 Cup")]
    // Someone's own note that starts with a number is theirs
    [InlineData("2 bags of basmati", 1, "2 bags of basmati; also 2 Cup")]
    // Nor is a bare quantity in the same unit: only "also " or "needs " and quantities is Famick's
    [InlineData("3 Cup", 1, "3 Cup; also 2 Cup")]
    // Or one that starts as Famick's do but isn't in the household's units
    [InlineData("needs 2 more days", 1, "needs 2 more days; also 2 Cup")]
    [InlineData("needs 3 eggs", 1, "needs 3 eggs; also 2 Cup")]
    [InlineData("also 2 bags of basmati", 1, "also 2 bags of basmati; also 2 Cup")]
    // A "needs" note becomes "also" once there's an amount to buy beside it
    [InlineData("Organic; needs 2 Cup", 1, "Organic; also 2 Cup")]
    public async Task AddToShoppingListAsync_ReplacesOnlyTheNoteItWroteBefore(string note, decimal amountOnList, string expected)
    {
        var bag = Unit("Bag");
        var cup = Unit("Cup", StandardUnit.Cup);
        var plan = await SeedRiceTwiceInOneMeal(bag, (2, bag), (2, cup));
        var listId = Guid.NewGuid();
        var onList = new ShoppingListItemDto { Id = Guid.NewGuid(), ProductId = _rice, Amount = amountOnList, Note = note };
        GivenShoppingList(listId, onList);

        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        _shoppingLists.Verify(s => s.UpdateItemAsync(onList.Id,
            It.Is<UpdateShoppingListItemRequest>(r => r.Note == expected),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_DropsTheNoteItWroteOnceNoLongerNeeded()
    {
        // The meal no longer calls for cups: "also 2 Cup" goes, "Organic" stays
        var bag = Unit("Bag");
        _context.QuantityUnits.Add(Unit("Cup", StandardUnit.Cup)); // the household's, so "also 2 Cup" is Famick's
        var plan = await SeedRiceTwiceInOneMeal(bag, (1, bag), (1, bag));
        var listId = Guid.NewGuid();
        var onList = new ShoppingListItemDto { Id = Guid.NewGuid(), ProductId = _rice, Amount = 1, Note = "Organic; also 2 Cup" };
        GivenShoppingList(listId, onList);

        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        _shoppingLists.Verify(s => s.UpdateItemAsync(onList.Id,
            It.Is<UpdateShoppingListItemRequest>(r => r.Amount == 2 && r.Note == "Organic"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_KeepsAQuantityTheNoteGivesToFourPlaces()
    {
        var bag = Unit("Bag");
        var kilogram = Unit("Kilogram", StandardUnit.Kilogram);
        var plan = await SeedRiceTwiceInOneMeal(bag, (1, bag), (0.004m, kilogram));
        var listId = Guid.NewGuid();
        GivenShoppingList(listId);

        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _rice && r.Note == "also 0.004 Kilogram"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_tiny_amount_no_batch_covers_is_still_needed_and_bought()
    {
        // Half a gram, in a product kept in kilograms
        var kilogram = Unit("Kilogram", StandardUnit.Kilogram);
        var plan = await SeedRiceTwiceInOneMeal(kilogram, (0.0002m, kilogram), (0.0003m, kilogram));
        var listId = Guid.NewGuid();
        GivenShoppingList(listId);

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());
        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        preview.BatchCoveredItems.Should().BeEmpty();
        preview.NeededItems.Should().ContainSingle(i => i.ProductId == _rice && i.Quantity == 0.0005m);
        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _rice && r.Amount == 0.0005m),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_OneStockUnitOverAPackageBuysAnother()
    {
        // 1001 grams in 1000-gram boxes: two boxes, whatever the factor
        var gram = Unit("Gram", StandardUnit.Gram);
        var box = Unit("Box");
        var plan = await SeedRiceTwiceInOneMeal(gram, (1000, gram), (1, gram), purchaseUnit: box, purchaseToStock: 1000);
        var listId = Guid.NewGuid();
        GivenShoppingList(listId);

        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _rice && r.Amount == 2),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_AnAlsoNoteBecomesNeedsWhenStockCoversTheRest()
    {
        var bag = Unit("Bag");
        var cup = Unit("Cup", StandardUnit.Cup);
        var plan = await SeedRiceTwiceInOneMeal(bag, (1, bag), (2, cup), stock: 10);
        var listId = Guid.NewGuid();
        var onList = new ShoppingListItemDto { Id = Guid.NewGuid(), ProductId = _rice, Amount = 1, Note = "Organic; also 2 Cup" };
        GivenShoppingList(listId, onList);

        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        _shoppingLists.Verify(s => s.UpdateItemAsync(onList.Id,
            It.Is<UpdateShoppingListItemRequest>(r => r.Amount == 1 && r.Note == "Organic; needs 2 Cup"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_NothingNeededAnyMore_StillDropsTheNoteItWrote()
    {
        var bag = Unit("Bag");
        _context.QuantityUnits.Add(Unit("Cup", StandardUnit.Cup)); // the household's, so "also 2 Cup" is Famick's
        var plan = await SeedRiceTwiceInOneMeal(bag, (1, bag), (1, bag), stock: 10);
        var listId = Guid.NewGuid();
        var onList = new ShoppingListItemDto { Id = Guid.NewGuid(), ProductId = _rice, Amount = 1, Note = "Organic; also 2 Cup" };
        GivenShoppingList(listId, onList);

        var result = await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        result.AddedCount.Should().Be(0);
        _shoppingLists.Verify(s => s.UpdateItemAsync(onList.Id,
            It.Is<UpdateShoppingListItemRequest>(r => r.Amount == 1 && r.Note == "Organic"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_ABlankNoteWithNothingToAdd_IsLeftAlone()
    {
        var bag = Unit("Bag");
        var plan = await SeedRiceTwiceInOneMeal(bag, (1, bag), (1, bag), stock: 10);
        var listId = Guid.NewGuid();
        GivenShoppingList(listId, new ShoppingListItemDto { Id = Guid.NewGuid(), ProductId = _rice, Amount = 1, Note = "   " });

        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        _shoppingLists.Verify(s => s.UpdateItemAsync(It.IsAny<Guid>(), It.IsAny<UpdateShoppingListItemRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_shortfall_no_bigger_than_rounding_from_earlier_use_buys_nothing()
    {
        // 1.9995 kg left after earlier use, 2 kg needed
        var kilogram = Unit("Kilogram", StandardUnit.Kilogram);
        var plan = await SeedRiceTwiceInOneMeal(kilogram, (1, kilogram), (1, kilogram), stock: 1.9995m);
        var listId = Guid.NewGuid();
        GivenShoppingList(listId);

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());
        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        preview.InStockItems.Should().ContainSingle(i => i.ProductId == _rice);
        _shoppingLists.Verify(s => s.AddItemAsync(It.IsAny<Guid>(), It.IsAny<AddShoppingListItemRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GenerateShoppingListAsync_AnAmountThatRoundsToNothing_IsNotListedAtAll()
    {
        var kilogram = Unit("Kilogram", StandardUnit.Kilogram);
        var plan = await SeedRiceTwiceInOneMeal(kilogram, (0.00001m, kilogram), (0.00002m, kilogram));

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.NeededItems.Concat(preview.InStockItems).Concat(preview.BatchCoveredItems)
            .Should().NotContain(i => i.ProductId == _rice);
    }

    [Fact]
    public async Task AddToShoppingListAsync_AUnitNamedWithACommaIsWrittenWithoutIt_AndStillReplaced()
    {
        var bag = Unit("Bag");
        var heaping = Unit("Cup, heaping");
        var plan = await SeedRiceTwiceInOneMeal(bag, (2, bag), (2, heaping));
        var listId = Guid.NewGuid();
        var onList = new ShoppingListItemDto { Id = Guid.NewGuid(), ProductId = _rice, Amount = 1, Note = "Organic; also 3 Cup heaping" };
        GivenShoppingList(listId, onList);

        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        _shoppingLists.Verify(s => s.UpdateItemAsync(onList.Id,
            It.Is<UpdateShoppingListItemRequest>(r => r.Note == "Organic; also 2 Cup heaping"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_RoundsAHairOverAWholePurchaseUnitDown()
    {
        // 24.0004 cups in 12-cup bags is 2 bags, not 3
        var cup = Unit("Cup", StandardUnit.Cup);
        var bag = Unit("Bag");
        var plan = await SeedRiceTwiceInOneMeal(cup, (24, cup), (0.0004m, cup), purchaseUnit: bag, purchaseToStock: 12);
        var listId = Guid.NewGuid();
        GivenShoppingList(listId);

        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _rice && r.Amount == 2),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GenerateShoppingListAsync_ConvertedAmounts_AreRoundedOnceSummed()
    {
        // A third of a cup twice: 0.6667, where rounding each line first would make 0.6666
        var cup = Unit("Cup", StandardUnit.Cup);
        var teaspoon = Unit("Teaspoon", StandardUnit.Teaspoon);
        var plan = await SeedRiceTwiceInOneMeal(cup, (16, teaspoon), (16, teaspoon));

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.NeededItems.Should().ContainSingle(i => i.ProductId == _rice).Which.Quantity.Should().Be(0.6667m);
    }

    [Fact]
    public async Task GenerateShoppingListAsync_ALineInAUnitThatDoesntConvert_IsNeededWhateverTheStock()
    {
        var bag = Unit("Bag");
        var cup = Unit("Cup", StandardUnit.Cup);
        var plan = await SeedRiceTwiceInOneMeal(bag, (1, bag), (2, cup), stock: 10);

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.InStockItems.Should().ContainSingle(i => i.ProductId == _rice && i.QuantityUnitName == "Bag" && i.CurrentStock == 10);
        preview.NeededItems.Should().ContainSingle(i => i.ProductId == _rice)
            .Which.Should().Match<ShoppingListPreviewItemDto>(i => i.QuantityUnitName == "Cup" && i.Quantity == 2 && i.CurrentStock == null);
    }

    [Fact]
    public async Task AddToShoppingListAsync_WithTheStockUnitLineInStock_AddsOneForTheLineThatDoesntConvert()
    {
        var bag = Unit("Bag");
        var cup = Unit("Cup", StandardUnit.Cup);
        var plan = await SeedRiceTwiceInOneMeal(bag, (1, bag), (2, cup), stock: 10);
        var listId = Guid.NewGuid();
        GivenShoppingList(listId);

        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _rice && r.Amount == 1 && r.Note == "needs 2 Cup"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddToShoppingListAsync_RoundsUpToWholePurchaseUnits()
    {
        // 1.5 cups, bought in 4-cup bags: one bag
        var cup = Unit("Cup", StandardUnit.Cup);
        var bag = Unit("Bag");
        var plan = await SeedRiceTwiceInOneMeal(cup, (1, cup), (0.5m, cup), purchaseUnit: bag, purchaseToStock: 4);
        var listId = Guid.NewGuid();
        GivenShoppingList(listId);

        await _service.AddToShoppingListAsync(plan.Id, new GenerateShoppingListRequest { ShoppingListId = listId });

        _shoppingLists.Verify(s => s.AddItemAsync(listId,
            It.Is<AddShoppingListItemRequest>(r => r.ProductId == _rice && r.Amount == 1 && r.Note == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GenerateShoppingListAsync_ABatchAmountInAUnitTheMealDoesntUse_CoversNothing()
    {
        var bag = Unit("Bag");
        var cup = Unit("Cup", StandardUnit.Cup);
        var handful = Unit("Handful");
        _context.QuantityUnits.Add(handful);
        var plan = await SeedRiceTwiceInOneMeal(bag, (1, bag), (2, cup));
        var entry = await _context.Set<MealPlanEntry>().SingleAsync(e => e.MealPlanId == plan.Id);
        var batchItem = new BatchCookItem { Id = Guid.NewGuid(), SourceEntryId = entry.Id, ProductId = _rice, QuantityUnitId = handful.Id };
        _context.Set<BatchCookItem>().Add(batchItem);
        _context.Set<BatchCookItemUsage>().Add(new BatchCookItemUsage
        {
            Id = Guid.NewGuid(), BatchCookItemId = batchItem.Id, DependentEntryId = entry.Id, QuantityUsed = 5
        });
        await _context.SaveChangesAsync();

        var preview = await _service.GenerateShoppingListAsync(plan.Id, new GenerateShoppingListRequest());

        preview.NeededItems.Where(i => i.ProductId == _rice).Should().OnlyContain(i => i.BatchCoveredQuantity == null);
        preview.BatchCoveredItems.Should().BeEmpty();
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
