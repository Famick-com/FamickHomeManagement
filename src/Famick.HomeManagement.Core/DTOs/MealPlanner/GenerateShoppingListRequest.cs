namespace Famick.HomeManagement.Core.DTOs.MealPlanner;

/// <summary>
/// Adds a week's meal plan to a shopping list. The preview takes no list: a body sent to it,
/// including the list id older callers send, is ignored.
/// </summary>
public class GenerateShoppingListRequest
{
    public Guid ShoppingListId { get; set; }

    /// <summary>
    /// Adds the full amount of every product the week needs, rather than only what stock is short of.
    /// </summary>
    public bool IncludeInStock { get; set; }
}
