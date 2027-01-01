using System.ComponentModel;
using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.ShoppingLists;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using FluentValidation;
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
                .Select(ToResult)
                .ToList(),
            list.Items.Count);
    }

    [McpServerTool(
        Name = "add_to_shopping_list",
        Title = "Add to a shopping list",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Adds one thing to buy to a shopping list. Each call adds another line, even for something already on the list, so check get_shopping_list first if it may be there. A name that matches none of the household's products adds it as a new product.")]
    [Authorize(Policy = McpPolicies.Write)]
    public static async Task<ShoppingListItemResult> AddToShoppingList(
        IShoppingListService shoppingLists,
        IProductsService products,
        IValidator<AddToShoppingListRequest> validator,
        McpChangeLog changes,
        ClaimsPrincipal user,
        [Description("The list's id, from get_shopping_lists.")] Guid shoppingListId,
        [Description("What to buy, such as \"Oat milk\". Leave it out when giving a productId.")] string? name = null,
        [Description("The id of one of the household's products, from search_products, instead of a name.")] Guid? productId = null,
        [Description("How much to buy.")] decimal amount = 1,
        [Description("A note for whoever shops, such as a brand or size.")] string? note = null,
        CancellationToken cancellationToken = default)
    {
        var product = ToolInput.Text(name, "name", 200);
        if (product is null == productId is null)
        {
            throw new McpException("Give either a name or a productId.");
        }

        var request = new AddToShoppingListRequest
        {
            ShoppingListId = shoppingListId,
            ProductId = productId,
            ProductName = product,
            Amount = ToolInput.Amount(amount),
            Note = ToolInput.Text(note, "note", 500)
        };
        await ToolInput.CheckAsync(validator, request, cancellationToken);
        if (productId is { } id && await products.GetByIdAsync(id, cancellationToken) is null)
        {
            throw new McpException(StockTools.NoSuchProduct);
        }

        var item = await shoppingLists.QuickAddItemAsync(request, CancellationToken.None);
        await changes.RecordAsync(user, "add_to_shopping_list", nameof(ShoppingListItem), item.Id);
        return ToResult(item);
    }

    [McpServerTool(
        Name = "check_off_shopping_item",
        Title = "Check off a shopping list item",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Checks an item off a shopping list, or puts it back. It stays on the list. This doesn't add it to what's at home: use add_stock for that.")]
    [Authorize(Policy = McpPolicies.Write)]
    public static async Task<ShoppingListItemResult> CheckOffShoppingItem(
        IShoppingListService shoppingLists,
        McpChangeLog changes,
        ClaimsPrincipal user,
        [Description("The item's id, from get_shopping_list.")] Guid itemId,
        [Description("Set to false to put back an item that was checked off.")] bool checkedOff = true)
    {
        var (item, changed) = await shoppingLists.SetPurchasedAsync(itemId, checkedOff, CancellationToken.None);
        if (changed)
        {
            await changes.RecordAsync(user, "check_off_shopping_item", nameof(ShoppingListItem), item.Id);
        }
        return ToResult(item);
    }

    private static ShoppingListItemResult ToResult(ShoppingListItemDto i) => new(
        i.Id, i.ProductName, ToolLimits.Tidy(i.Amount),
        i.IsPurchased ? 0 : ToolLimits.Tidy(Math.Max(i.Amount - i.PurchasedQuantity - i.ChildPurchasedQuantity, 0)),
        i.QuantityUnitName, i.Note, i.Aisle, i.IsPurchased);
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
