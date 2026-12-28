namespace Famick.HomeManagement.Core.DTOs.MealPlanner;

/// <summary>
/// What adding a week's meal plan to a shopping list did.
/// </summary>
public class MealPlanShoppingListResultDto
{
    public Guid ShoppingListId { get; set; }

    /// <summary>
    /// Products added to the list, or topped up where the list already had them.
    /// </summary>
    public int AddedCount { get; set; }

    /// <summary>
    /// Products left alone because the list already had enough of them still to buy.
    /// </summary>
    public int AlreadyOnListCount { get; set; }
}
