using System.ComponentModel;
using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.Recipes;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Mcp.Authentication;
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
            .Select(e => new PlannedMealResult(monday.AddDays(e.DayOfWeek), e.MealTypeName, e.MealId, e.MealName, e.InlineNote))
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
