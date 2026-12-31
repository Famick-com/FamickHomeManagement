using System.ComponentModel;
using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.MealPlanner;
using Famick.HomeManagement.Core.DTOs.Recipes;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Mcp.Authentication;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Famick.HomeManagement.Mcp.Tools;

[McpServerToolType]
public class MealTools
{
    [McpServerTool(
        Name = "get_meal_plan",
        Title = "Get meal plan",
        ReadOnly = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Gets the meals the household has planned for a week, Monday to Sunday.")]
    [Authorize(Policy = McpPolicies.Read)]
    public static async Task<MealPlanResult> GetMealPlan(
        IMealPlanService mealPlans,
        IMealTypeService mealTypes,
        HouseholdCalendar calendar,
        [Description("Any date in the week wanted, as YYYY-MM-DD. This week if left out.")] DateOnly? date = null,
        CancellationToken cancellationToken = default)
    {
        var today = (await calendar.TodayAsync(cancellationToken)).Today;
        var monday = MondayOf(date ?? today);
        // Opening a week in the app creates its plan, so the week is looked up instead
        var plan = await mealPlans.GetForWeekAsync(monday, cancellationToken);
        if (plan is null)
        {
            return new MealPlanResult(today, monday, []);
        }

        var order = (await mealTypes.ListAsync(cancellationToken)).Select((t, i) => (t.Id, i)).ToDictionary(t => t.Id, t => t.i);
        return new MealPlanResult(today, monday, plan.Entries
            .OrderBy(e => e.DayOfWeek)
            .ThenBy(e => order.GetValueOrDefault(e.MealTypeId, int.MaxValue))
            .ThenBy(e => e.SortOrder)
            .Select(e => ToResult(e, monday))
            .ToList());
    }

    [McpServerTool(
        Name = "find_recipes",
        Title = "Find recipes",
        ReadOnly = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Finds the household's own recipes by name, or lists them all by name when no search is given.")]
    [Authorize(Policy = McpPolicies.Read)]
    public static async Task<RecipesResult> FindRecipes(
        IRecipeService recipes,
        ClaimsPrincipal user,
        [Description("Part of the recipe's name. Ingredients aren't searched.")] string? query = null,
        [Description("Only recipes the household rates at least this many stars on average: from 1 to 5, in half stars.")] decimal? minimumRating = null,
        CancellationToken cancellationToken = default)
    {
        if (minimumRating is { } stars && (stars is < 1 or > 5 || stars * 2 % 1 != 0))
        {
            throw new McpException("minimumRating goes from 1 to 5 in half stars, such as 3.5.");
        }

        var found = await recipes.SearchAsync(
            new RecipeFilterRequest { SearchTerm = ToolLimits.Query(query), MinRating = minimumRating },
            user.MemberId(), ToolLimits.MaxResults, cancellationToken);
        return new RecipesResult(
            found.Recipes
                .Select(r => new RecipeResult(r.Id, r.Name, r.Servings, r.AverageRating, r.MyRating))
                .ToList(),
            found.Total);
    }

    [McpServerTool(
        Name = "add_meal_to_plan",
        Title = "Add to the meal plan",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Adds something to eat to the household's meal plan for a day, beside whatever is already planned. A name that's exactly one of the household's saved meals plans that meal; anything else is written in as a note, such as \"Leftovers\".")]
    [Authorize(Policy = McpPolicies.Write)]
    public static async Task<PlannedMealResult> AddMealToPlan(
        IMealPlanService mealPlans,
        IMealTypeService mealTypes,
        IMealService meals,
        HouseholdCalendar calendar,
        IValidator<CreateMealPlanEntryRequest> validator,
        McpChangeLog changes,
        ClaimsPrincipal user,
        [Description("The day, as YYYY-MM-DD, within a year of today.")] DateOnly date,
        [Description("When in the day it's for, such as Breakfast or Dinner.")] string mealType,
        [Description("What to eat.")] string meal,
        CancellationToken cancellationToken = default)
    {
        var today = (await calendar.TodayAsync(cancellationToken)).Today;
        if (date < today.AddYears(-1) || date > today.AddYears(1))
        {
            throw new McpException("Give a date within a year of today.");
        }

        var name = ToolInput.Text(meal, "meal", 200) ?? throw new McpException("Say what to eat.");
        var types = await mealTypes.ListAsync(cancellationToken);
        var type = types.FirstOrDefault(t => string.Equals(t.Name, mealType.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException(types.Count == 0
                ? "The household has no meal types yet. A member can add them in the app's meal planner."
                : $"mealType has to be one of: {string.Join(", ", types.Select(t => t.Name))}.");
        var saved = (await meals.ListAsync(new MealFilterRequest { SearchTerm = name }, cancellationToken))
            .FirstOrDefault(m => string.Equals(m.Name.Trim(), name, StringComparison.OrdinalIgnoreCase));

        var monday = MondayOf(date);
        var request = new CreateMealPlanEntryRequest
        {
            MealId = saved?.Id,
            InlineNote = saved is null ? name : null,
            MealTypeId = type.Id,
            DayOfWeek = date.DayNumber - monday.DayNumber
        };
        await ToolInput.CheckAsync(validator, request, cancellationToken);

        var plan = await mealPlans.GetOrCreateForWeekAsync(monday, CancellationToken.None);
        MealPlanEntryDto entry;
        try
        {
            entry = await mealPlans.AddEntryAsync(plan.Id, request, plan.Version, user.MemberId(), CancellationToken.None);
        }
        catch (MealPlanConcurrencyException)
        {
            throw new McpException("Someone else changed the meal plan at the same moment, so nothing was added. Try again.");
        }
        await changes.RecordAsync(user, "add_meal_to_plan", nameof(MealPlanEntry), entry.Id);
        return ToResult(entry, monday);
    }

    private static PlannedMealResult ToResult(MealPlanEntryDto e, DateOnly monday) =>
        new(monday.AddDays(e.DayOfWeek), e.MealTypeName, e.MealId, e.MealName, e.InlineNote);

    private static DateOnly MondayOf(DateOnly date)
    {
        var daysIn = ((int)date.DayOfWeek + 6) % 7;
        return date.DayNumber < daysIn ? DateOnly.MinValue : date.AddDays(-daysIn);
    }
}

public sealed record MealPlanResult(
    DateOnly Today,
    [property: Description("The Monday the week starts on.")] DateOnly WeekStart,
    [property: Description("Empty when nothing is planned.")] IReadOnlyList<PlannedMealResult> Meals);

public sealed record PlannedMealResult(
    DateOnly Date,
    [property: Description("When in the day it's for, such as Breakfast or Dinner.")] string MealType,
    Guid? MealId,
    string? Meal,
    [property: Description("What was written in the plan instead of picking a meal, such as \"Leftovers\".")] string? Note);

public sealed record RecipesResult(
    IReadOnlyList<RecipeResult> Recipes,
    [property: Description(ToolLimits.TotalDescription)] int Total);

public sealed record RecipeResult(
    Guid RecipeId,
    string Name,
    int Servings,
    [property: Description("Out of 5 stars, across the members who rated it.")] decimal? AverageRating,
    [property: Description("Out of 5 stars, from the member who connected this assistant.")] decimal? MyRating);
