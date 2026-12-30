using System.ComponentModel;
using Famick.HomeManagement.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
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
}

public sealed record ShoppingListsResult(IReadOnlyList<ShoppingListResult> ShoppingLists);

public sealed record ShoppingListResult(
    Guid Id,
    string Name,
    [property: Description("The store the list is for, if it has one.")] string? Store,
    int TotalItems,
    [property: Description("How many of the items are already checked off.")] int CheckedOffItems);
