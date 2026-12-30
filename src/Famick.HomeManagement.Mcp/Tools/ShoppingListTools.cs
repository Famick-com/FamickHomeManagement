using System.ComponentModel;
using Famick.HomeManagement.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Famick.HomeManagement.Mcp.Tools;

[McpServerToolType]
public class ShoppingListTools
{
    [McpServerTool(
        Name = "get_shopping_lists",
        Title = "Get shopping lists",
        ReadOnly = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the household's shopping lists, with the store each is for and how many items are on it and already checked off.")]
    [Authorize(Policy = McpPolicies.Read)]
    public static async Task<ShoppingListsResult> GetShoppingLists(
        IShoppingListService shoppingLists, CancellationToken cancellationToken)
    {
        var lists = await shoppingLists.ListAllAsync(cancellationToken);
        return new ShoppingListsResult(lists
            .Select(l => new ShoppingListResult(l.Id, l.Name, l.ShoppingLocationName, l.TotalItems, l.PurchasedItems))
            .ToList());
    }

    [McpServerTool(
        Name = "get_shopping_list",
        Title = "Get a shopping list",
        ReadOnly = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Gets what's on one shopping list, left to buy first, then what's already checked off.")]
    [Authorize(Policy = McpPolicies.Read)]
    public static async Task<ShoppingListContentsResult> GetShoppingList(
        IShoppingListService shoppingLists,
        [Description("The list's id, from get_shopping_lists.")] Guid shoppingListId,
        CancellationToken cancellationToken)
    {
        var list = await shoppingLists.GetListByIdAsync(shoppingListId, includeItems: true, cancellationToken)
            ?? throw new McpException("There's no shopping list with that id. Use get_shopping_lists to find it.");

        return new ShoppingListContentsResult(
            list.Id,
            list.Name,
            list.ShoppingLocationName,
            list.Items
                .OrderBy(i => i.IsPurchased)
                .ThenBy(i => i.ProductName ?? i.Note, StringComparer.OrdinalIgnoreCase)
                .Take(ToolLimits.MaxResults)
                .Select(i => new ShoppingListItemResult(
                    i.Id, i.ProductName, ToolLimits.Tidy(i.Amount),
                    i.IsPurchased ? 0 : ToolLimits.Tidy(Math.Max(i.Amount - i.PurchasedQuantity - i.ChildPurchasedQuantity, 0)), i.QuantityUnitName, i.Note, i.Aisle, i.IsPurchased))
                .ToList(),
            list.Items.Count);
    }
}

public sealed record ShoppingListsResult(IReadOnlyList<ShoppingListResult> ShoppingLists);

public sealed record ShoppingListResult(
    Guid Id,
    string Name,
    [property: Description("The store the list is for, if it has one.")] string? Store,
    int TotalItems,
    [property: Description("How many of the items are already checked off.")] int CheckedOffItems);

public sealed record ShoppingListContentsResult(
    Guid Id,
    string Name,
    [property: Description("The store the list is for, if it has one.")] string? Store,
    IReadOnlyList<ShoppingListItemResult> Items,
    [property: Description(ToolLimits.TotalDescription)] int Total);

public sealed record ShoppingListItemResult(
    Guid ItemId,
    [property: Description("The product. Without one, the note says what to buy.")] string? Name,
    [property: Description("How much the household wants in all.")] decimal Amount,
    [property: Description("How much is still to buy, after what's already been picked up.")] decimal LeftToBuy,
    string? Unit,
    string? Note,
    [property: Description("Where it is in the store, if known.")] string? Aisle,
    bool CheckedOff);
