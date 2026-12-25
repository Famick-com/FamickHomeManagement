using Famick.HomeManagement.Core.DTOs.ShoppingLists;
using Famick.HomeManagement.Core.DTOs.StoreIntegrations;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Interfaces.Plugins;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Plugin.Abstractions.StoreIntegration;
using Famick.HomeManagement.Web.Shared.Controllers;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Famick.HomeManagement.Web.Shared.Authentication;

namespace Famick.HomeManagement.Web.Shared.Controllers.v1;

/// <summary>
/// API controller for managing shopping lists and their items
/// </summary>
[ApiController]
[Route("api/v1/shoppinglists")]
[Authorize]
public class ShoppingListsController : ApiControllerBase
{
    private readonly IShoppingListService _shoppingListService;
    private readonly IStoreIntegrationService _storeIntegrationService;
    private readonly IProductSearchService _productSearchService;
    private readonly IValidator<CreateShoppingListRequest> _createListValidator;
    private readonly IValidator<UpdateShoppingListRequest> _updateListValidator;
    private readonly IValidator<AddShoppingListItemRequest> _addItemValidator;
    private readonly IValidator<UpdateShoppingListItemRequest> _updateItemValidator;
    private readonly IValidator<AddToShoppingListRequest> _quickAddValidator;

    public ShoppingListsController(
        IShoppingListService shoppingListService,
        IStoreIntegrationService storeIntegrationService,
        IProductSearchService productSearchService,
        IValidator<CreateShoppingListRequest> createListValidator,
        IValidator<UpdateShoppingListRequest> updateListValidator,
        IValidator<AddShoppingListItemRequest> addItemValidator,
        IValidator<UpdateShoppingListItemRequest> updateItemValidator,
        IValidator<AddToShoppingListRequest> quickAddValidator,
        ITenantProvider tenantProvider,
        ILogger<ShoppingListsController> logger)
        : base(tenantProvider, logger)
    {
        _shoppingListService = shoppingListService;
        _storeIntegrationService = storeIntegrationService;
        _productSearchService = productSearchService;
        _createListValidator = createListValidator;
        _updateListValidator = updateListValidator;
        _addItemValidator = addItemValidator;
        _updateItemValidator = updateItemValidator;
        _quickAddValidator = quickAddValidator;
    }

    #region List Management (CRUD)

    /// <summary>
    /// Lists all shopping lists
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of shopping lists (summary view)</returns>
    [HttpGet]
    [AllowHouseholdDevice]
    [ProducesResponseType(typeof(List<ShoppingListSummaryDto>), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        Console.WriteLine($"[ShoppingListsController] List: Request received for tenant {TenantId}");
        _logger.LogInformation("Listing shopping lists for tenant {TenantId}", TenantId);

        var shoppingLists = await _shoppingListService.ListAllAsync(cancellationToken);
        Console.WriteLine($"[ShoppingListsController] List: Returning {shoppingLists.Count} lists");
        return ApiResponse(shoppingLists);
    }

    /// <summary>
    /// Gets shopping lists for a specific store
    /// </summary>
    /// <param name="shoppingLocationId">Store ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of shopping lists for the specified store</returns>
    [HttpGet("by-store/{shoppingLocationId}")]
    [ProducesResponseType(typeof(List<ShoppingListSummaryDto>), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> ListByStore(
        Guid shoppingLocationId,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Listing shopping lists for store {StoreId} for tenant {TenantId}",
            shoppingLocationId, TenantId);

        var shoppingLists = await _shoppingListService.ListByStoreAsync(shoppingLocationId, cancellationToken);
        return ApiResponse(shoppingLists);
    }

    /// <summary>
    /// Gets dashboard summary of all shopping lists grouped by store
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Dashboard summary with lists grouped by store</returns>
    [HttpGet("dashboard")]
    [ProducesResponseType(typeof(ShoppingListDashboardDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> GetDashboard(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Getting shopping list dashboard for tenant {TenantId}", TenantId);

        var dashboard = await _shoppingListService.GetDashboardSummaryAsync(cancellationToken);
        return ApiResponse(dashboard);
    }

    /// <summary>
    /// Gets a specific shopping list by ID
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="includeItems">Include list items (default: true)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Shopping list details with items</returns>
    [HttpGet("{id}")]
    [AllowHouseholdDevice]
    [ProducesResponseType(typeof(ShoppingListDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> GetById(
        Guid id,
        [FromQuery] bool includeItems = true,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Getting shopping list {ShoppingListId} for tenant {TenantId}", id, TenantId);

        var shoppingList = await _shoppingListService.GetListByIdAsync(id, includeItems, cancellationToken);

        if (shoppingList == null)
        {
            return NotFoundResponse($"Shopping list with ID {id} not found");
        }

        return ApiResponse(shoppingList);
    }

    /// <summary>
    /// Creates a new shopping list
    /// </summary>
    /// <param name="request">Shopping list creation data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Created shopping list</returns>
    [HttpPost]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(ShoppingListDto), 201)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(409)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> Create(
        [FromBody] CreateShoppingListRequest request,
        CancellationToken cancellationToken)
    {
        var validationResult = await _createListValidator.ValidateAsync(request, cancellationToken);
        if (!validationResult.IsValid)
        {
            return ValidationErrorResponse(
                validationResult.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray())
            );
        }

        _logger.LogInformation("Creating shopping list '{Name}' for tenant {TenantId}", request.Name, TenantId);

        var shoppingList = await _shoppingListService.CreateListAsync(request, cancellationToken);

        return CreatedAtAction(
            nameof(GetById),
            new { id = shoppingList.Id },
            shoppingList
        );
    }

    /// <summary>
    /// Updates an existing shopping list
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="request">Shopping list update data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Updated shopping list</returns>
    [HttpPut("{id}")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(ShoppingListDto), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(409)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> Update(
        Guid id,
        [FromBody] UpdateShoppingListRequest request,
        CancellationToken cancellationToken)
    {
        var validationResult = await _updateListValidator.ValidateAsync(request, cancellationToken);
        if (!validationResult.IsValid)
        {
            return ValidationErrorResponse(
                validationResult.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray())
            );
        }

        _logger.LogInformation("Updating shopping list {ShoppingListId} for tenant {TenantId}", id, TenantId);

        var shoppingList = await _shoppingListService.UpdateListAsync(id, request, cancellationToken);
        return ApiResponse(shoppingList);
    }

    /// <summary>
    /// Deletes a shopping list (soft delete)
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>No content on success</returns>
    [HttpDelete("{id}")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> Delete(
        Guid id,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Deleting shopping list {ShoppingListId} for tenant {TenantId}", id, TenantId);

        await _shoppingListService.DeleteListAsync(id, cancellationToken);
        return NoContent();
    }

    #endregion

    #region Item Management

    /// <summary>
    /// Adds a new item to a shopping list
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="request">Item data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Created shopping list item</returns>
    [HttpPost("{id}/items")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(ShoppingListItemDto), 201)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> AddItem(
        Guid id,
        [FromBody] AddShoppingListItemRequest request,
        CancellationToken cancellationToken)
    {
        var validationResult = await _addItemValidator.ValidateAsync(request, cancellationToken);
        if (!validationResult.IsValid)
        {
            return ValidationErrorResponse(
                validationResult.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray())
            );
        }

        _logger.LogInformation("Adding item to shopping list {ShoppingListId} for tenant {TenantId}", id, TenantId);

        var item = await _shoppingListService.AddItemAsync(id, request, cancellationToken);

        return CreatedAtAction(
            nameof(GetById),
            new { id },
            item
        );
    }

    /// <summary>
    /// Updates an existing shopping list item
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID</param>
    /// <param name="request">Item update data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Updated shopping list item</returns>
    [HttpPut("{id}/items/{itemId}")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(ShoppingListItemDto), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> UpdateItem(
        Guid id,
        Guid itemId,
        [FromBody] UpdateShoppingListItemRequest request,
        CancellationToken cancellationToken)
    {
        var validationResult = await _updateItemValidator.ValidateAsync(request, cancellationToken);
        if (!validationResult.IsValid)
        {
            return ValidationErrorResponse(
                validationResult.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray())
            );
        }

        _logger.LogInformation("Updating item {ItemId} in shopping list {ShoppingListId} for tenant {TenantId}",
            itemId, id, TenantId);

        var item = await _shoppingListService.UpdateItemAsync(itemId, request, cancellationToken);
        return ApiResponse(item);
    }

    /// <summary>
    /// Removes an item from a shopping list
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>No content on success</returns>
    [HttpDelete("{id}/items/{itemId}")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> RemoveItem(
        Guid id,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Removing item {ItemId} from shopping list {ShoppingListId} for tenant {TenantId}",
            itemId, id, TenantId);

        await _shoppingListService.RemoveItemAsync(itemId, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Marks a shopping list item as purchased
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID</param>
    /// <param name="request">Purchase details</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>No content on success</returns>
    [HttpPost("{id}/items/{itemId}/purchase")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(204)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> MarkItemAsPurchased(
        Guid id,
        Guid itemId,
        [FromBody] MarkItemPurchasedRequest request,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Marking item {ItemId} as purchased in shopping list {ShoppingListId} for tenant {TenantId}",
            itemId, id, TenantId);

        await _shoppingListService.MarkItemAsPurchasedAsync(itemId, request, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Gets a preview of purchased items for the clear purchased dialog
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Preview data with items grouped by product status</returns>
    [HttpGet("{id}/clear-purchased-preview")]
    [ProducesResponseType(typeof(ClearPurchasedPreviewDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> GetClearPurchasedPreview(
        Guid id,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Getting clear purchased preview for shopping list {ShoppingListId} for tenant {TenantId}",
            id, TenantId);

        try
        {
            var preview = await _shoppingListService.GetClearPurchasedPreviewAsync(id, cancellationToken);
            return ApiResponse(preview);
        }
        catch (EntityNotFoundException)
        {
            return NotFoundResponse($"Shopping list {id} not found");
        }
    }

    /// <summary>
    /// Clears all purchased items from a shopping list
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>No content on success</returns>
    [HttpPost("{id}/clear-purchased")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> ClearPurchasedItems(
        Guid id,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Clearing purchased items from shopping list {ShoppingListId} for tenant {TenantId}",
            id, TenantId);

        await _shoppingListService.ClearPurchasedItemsAsync(id, cancellationToken);
        return NoContent();
    }

    #endregion

    #region Smart Features

    /// <summary>
    /// Gets product suggestions for a shopping list based on purchase history
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of suggested products</returns>
    [HttpGet("{id}/suggestions")]
    [ProducesResponseType(typeof(List<ProductSuggestionDto>), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> GetSuggestions(
        Guid id,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Getting product suggestions for shopping list {ShoppingListId} for tenant {TenantId}",
            id, TenantId);

        var suggestions = await _shoppingListService.SuggestProductsAsync(id, cancellationToken);
        return ApiResponse(suggestions);
    }

    /// <summary>
    /// Groups shopping list items by shopping location for optimized shopping
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Shopping list items grouped by location</returns>
    [HttpGet("{id}/by-location")]
    [ProducesResponseType(typeof(ShoppingListByLocationDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> GroupByLocation(
        Guid id,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Grouping shopping list {ShoppingListId} items by location for tenant {TenantId}",
            id, TenantId);

        var groupedList = await _shoppingListService.GroupItemsByLocationAsync(id, cancellationToken);
        return ApiResponse(groupedList);
    }

    #endregion

    #region Quick Add & Store Integration

    /// <summary>
    /// Quick add item from Stock Overview or barcode scan
    /// </summary>
    /// <param name="request">Quick add request with shopping list ID and product/barcode</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Created shopping list item</returns>
    [HttpPost("quick-add")]
    [AllowHouseholdDevice]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(ShoppingListItemDto), 201)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> QuickAdd(
        [FromBody] AddToShoppingListRequest request,
        CancellationToken cancellationToken)
    {
        var validationResult = await _quickAddValidator.ValidateAsync(request, cancellationToken);
        if (!validationResult.IsValid)
        {
            return ValidationErrorResponse(
                validationResult.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray())
            );
        }

        _logger.LogInformation("Quick adding item to shopping list {ListId} for tenant {TenantId}",
            request.ShoppingListId, TenantId);

        var item = await _shoppingListService.QuickAddItemAsync(request, cancellationToken);

        return CreatedAtAction(
            nameof(GetById),
            new { id = request.ShoppingListId },
            item
        );
    }

    /// <summary>
    /// Lookup item in store integration to get aisle/department info
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Updated shopping list item with store location info</returns>
    [HttpPost("{id}/items/{itemId}/lookup")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(ShoppingListItemDto), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> LookupItem(
        Guid id,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Looking up item {ItemId} in store for list {ListId} for tenant {TenantId}",
            itemId, id, TenantId);

        var item = await _shoppingListService.LookupItemInStoreAsync(itemId, cancellationToken);
        return ApiResponse(item);
    }

    /// <summary>
    /// Send shopping list items to the store's cart
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="request">Items to send (empty = all unpurchased with external product IDs)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result of cart operation</returns>
    [HttpPost("{id}/send-to-cart")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(SendToCartResult), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(500)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> SendToCart(
        Guid id,
        [FromBody] SendToCartRequest request,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Sending items to cart for list {ListId} for tenant {TenantId}",
            id, TenantId);

        try
        {
            var result = await _shoppingListService.SendToCartAsync(id, request, cancellationToken);
            return ApiResponse(result);
        }
        catch (StoreRateLimitException ex)
        {
            // Renewing the store link's token was throttled; the cart was never reached.
            _logger.LogWarning("Store throttled sending list {ListId} to the cart (retry after {RetryAfter})",
                id, ex.RetryAfter?.ToString() ?? "unspecified");
            return StoreThrottledResponse(ex);
        }
        catch (Exception ex) when (IsStoreTimeout(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Store timed out sending list {ListId} to the cart", id);
            return StoreTimedOutResponse();
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Store could not be reached sending to the cart ({Id})", id);
            return StoreUnreachableResponse();
        }
    }

    /// <summary>
    /// Increment purchased quantity by scanning (default +1).
    /// Auto-marks item as done when PurchasedQuantity >= Amount.
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID</param>
    /// <param name="request">Scan purchase request (quantity, best before date)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Scan purchase result with updated item</returns>
    [HttpPost("{id}/items/{itemId}/scan-purchase")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(ScanPurchaseResultDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> ScanPurchase(
        Guid id,
        Guid itemId,
        [FromBody] ScanPurchaseRequest request,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Scan-purchase for item {ItemId} in list {ListId} for tenant {TenantId}",
            itemId, id, TenantId);

        try
        {
            var result = await _shoppingListService.ScanPurchaseAsync(itemId, request, cancellationToken);
            return ApiResponse(result);
        }
        catch (EntityNotFoundException)
        {
            return NotFoundResponse($"Shopping list item {itemId} not found");
        }
    }

    /// <summary>
    /// Toggle item purchased status
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID</param>
    /// <param name="request">Optional request with best before date for inventory tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Updated shopping list item</returns>
    [HttpPost("{id}/items/{itemId}/toggle-purchased")]
    [AllowHouseholdDevice]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(ShoppingListItemDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> TogglePurchased(
        Guid id,
        Guid itemId,
        [FromBody] MarkItemPurchasedRequest? request,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Toggling purchased status for item {ItemId} in list {ListId} for tenant {TenantId}",
            itemId, id, TenantId);

        try
        {
            var item = await _shoppingListService.TogglePurchasedAsync(itemId, request, cancellationToken);
            return ApiResponse(item);
        }
        catch (EntityNotFoundException)
        {
            return NotFoundResponse($"Shopping list item {itemId} not found");
        }
    }

    /// <summary>
    /// Move purchased items to inventory
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="request">Items to move to inventory</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result of the operation</returns>
    [HttpPost("{id}/move-to-inventory")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(MoveToInventoryResponse), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> MoveToInventory(
        Guid id,
        [FromBody] MoveToInventoryRequest request,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Moving {Count} items to inventory from list {ListId} for tenant {TenantId}",
            request.Items.Count, id, TenantId);

        // Ensure the request's shopping list ID matches the route
        request.ShoppingListId = id;

        var result = await _shoppingListService.MoveToInventoryAsync(request, cancellationToken);
        return ApiResponse(result);
    }

    /// <summary>
    /// Search for products in the store linked to a shopping list
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="query">Search query</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of matching store products</returns>
    [HttpGet("{id}/search-products")]
    [ProducesResponseType(typeof(List<StoreProductResult>), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> SearchProducts(
        Guid id,
        [FromQuery] string query,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return ValidationErrorResponse(new Dictionary<string, string[]>
            {
                { "query", new[] { "Search query is required" } }
            });
        }

        _logger.LogInformation("Searching products for list {ListId} with query '{Query}' for tenant {TenantId}",
            id, query, TenantId);

        // Get the shopping list to find the associated store
        var list = await _shoppingListService.GetListByIdAsync(id, includeItems: false, cancellationToken);
        if (list == null)
        {
            return NotFoundResponse("Shopping list not found");
        }

        // No store linked → search local products + the global master catalog directly.
        if (list.ShoppingLocationId == Guid.Empty)
        {
            return ApiResponse(await SearchLocalAndMasterAsync(query, cancellationToken));
        }

        try
        {
            var results = await _storeIntegrationService.SearchProductsAtStoreAsync(
                list.ShoppingLocationId,
                new StoreProductSearchRequest { Query = query },
                cancellationToken);

            // Store results are primary (they carry prices/aisles). If the store found
            // nothing, fall back to local products + master catalog so the item is still
            // discoverable.
            if (results.Count == 0)
            {
                return ApiResponse(await SearchLocalAndMasterAsync(query, cancellationToken));
            }

            return ApiResponse(results.Select(ShoppingListProductSearchResult.FromStoreResult).ToList());
        }
        catch (StoreRateLimitException ex)
        {
            // Search has a local catalog to fall back on, so a throttled store degrades quietly
            // rather than failing the request.
            _logger.LogWarning(
                "Store search throttled for list {ListId} (retry after {RetryAfter}); falling back to local + master catalog",
                id, ex.RetryAfter?.ToString() ?? "unspecified");
            return ApiResponse(await SearchLocalAndMasterAsync(query, cancellationToken));
        }
        catch (Exception ex) when (IsStoreTimeout(ex, cancellationToken))
        {
            // A slow store is as temporary as a throttled one, and the local catalog is just as
            // good a fallback.
            _logger.LogWarning(ex, "Store search timed out for list {ListId}; falling back to local + master catalog", id);
            return ApiResponse(await SearchLocalAndMasterAsync(query, cancellationToken));
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Failed to search products at store for list {ListId}; falling back to local + master catalog", id);
            return ApiResponse(await SearchLocalAndMasterAsync(query, cancellationToken));
        }
    }

    /// <summary>
    /// Searches local tenant products and the global master catalog (parents ranked first).
    /// <para>
    /// Each row keeps the identity of where it came from: a master row carries its
    /// <see cref="ShoppingListProductSearchResult.MasterProductId"/> so the client can
    /// materialize it via products/from-master, and a household row carries its
    /// <see cref="ShoppingListProductSearchResult.LocalProductId"/> so the client attaches
    /// to the existing product. Dropping either one makes the client create a duplicate
    /// product that no longer deduplicates against the catalog on the next search.
    /// </para>
    /// </summary>
    private async Task<List<ShoppingListProductSearchResult>> SearchLocalAndMasterAsync(string query, CancellationToken ct)
    {
        var local = await _productSearchService.SearchLocalForLookupAsync(query, 10, ct);

        return local.Select(r =>
        {
            var result = new ShoppingListProductSearchResult
            {
                Name = r.Name,
                Brand = r.BrandName,
                Price = r.Price,
                Aisle = r.Aisle,
                Department = r.Department,
                ImageUrl = r.ImageUrl?.ImageUrl,
                Barcodes = r.Barcodes
            };

            if (r.DataSources.TryGetValue(ProductSearchService.MasterCatalogDataSource, out var masterIdStr)
                && Guid.TryParse(masterIdStr, out var masterId))
            {
                result.IsMasterProduct = true;
                result.MasterProductId = masterId;
            }
            else if (r.DataSources.TryGetValue(ProductSearchService.LocalProductsDataSource, out var localIdStr)
                && Guid.TryParse(localIdStr, out var localId))
            {
                result.IsLocalProduct = true;
                result.LocalProductId = localId;
            }

            return result;
        }).ToList();
    }

    #endregion

    #region Barcode Scanning

    /// <summary>
    /// Scan a barcode against a shopping list to find matching items.
    /// Checks direct items and child products.
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="barcode">Scanned barcode string</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Barcode scan result indicating if/how the product was found</returns>
    [HttpGet("{id}/scan-barcode")]
    [ProducesResponseType(typeof(BarcodeScanResultDto), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> ScanBarcode(
        Guid id,
        [FromQuery] string barcode,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(barcode))
        {
            return ValidationErrorResponse(new Dictionary<string, string[]>
            {
                { "barcode", new[] { "Barcode is required" } }
            });
        }

        _logger.LogInformation("Scanning barcode '{Barcode}' against list {ListId} for tenant {TenantId}",
            barcode, id, TenantId);

        var result = await _shoppingListService.ScanBarcodeAsync(id, barcode, cancellationToken);
        return ApiResponse(result);
    }

    /// <summary>
    /// Scans a barcode in a shopping session, changing the list when the master catalog lists the
    /// barcode as a child of a generic product: the generic item is added or checked off with the
    /// scanned product as a pending child, created when the item is moved to inventory, and the result
    /// has ListUpdated set. Any other barcode gets the scan-barcode result and leaves the list alone.
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="request">The scanned barcode</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Barcode scan result indicating if/how the product was found</returns>
    [HttpPost("{id}/scan")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(BarcodeScanResultDto), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> ScanToList(
        Guid id,
        [FromBody] ScanToListRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Barcode))
        {
            return ValidationErrorResponse(new Dictionary<string, string[]>
            {
                { "barcode", new[] { "Barcode is required" } }
            });
        }

        _logger.LogInformation("Scanning barcode '{Barcode}' onto list {ListId} for tenant {TenantId}",
            request.Barcode, id, TenantId);

        var result = await _shoppingListService.ScanToListAsync(id, request.Barcode.Trim(), cancellationToken);
        return ApiResponse(result);
    }

    /// <summary>
    /// Lookup a barcode via the shopping list's store integration.
    /// Returns the first matching store product with aisle, price, etc.
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="barcode">Barcode to look up</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Store product result or 404 if not found</returns>
    [HttpGet("{id}/lookup-barcode")]
    [ProducesResponseType(typeof(StoreProductResult), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(500)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> LookupBarcode(
        Guid id,
        [FromQuery] string barcode,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(barcode))
        {
            return ValidationErrorResponse(new Dictionary<string, string[]>
            {
                { "barcode", new[] { "Barcode is required" } }
            });
        }

        var list = await _shoppingListService.GetListByIdAsync(id, includeItems: false, cancellationToken);
        if (list == null)
        {
            return NotFound(new { error_message = "Shopping list not found" });
        }

        _logger.LogInformation(
            "Looking up barcode '{Barcode}' via store integration for list {ListId} (location {LocationId}) for tenant {TenantId}",
            barcode, id, list.ShoppingLocationId, TenantId);

        try
        {
            var results = await _storeIntegrationService.SearchProductsAtStoreAsync(
                list.ShoppingLocationId,
                new StoreProductSearchRequest { Query = barcode, MaxResults = 1 },
                cancellationToken);

            var match = results.FirstOrDefault();
            if (match == null)
            {
                return NotFound(new { error_message = "Product not found in store" });
            }

            return ApiResponse(match);
        }
        catch (StoreRateLimitException ex)
        {
            // Being throttled is temporary and says nothing about whether the integration is
            // set up. Reporting it as "not available" invites the user to go re-link a store
            // account that is working fine.
            _logger.LogWarning(
                "Store integration throttled looking up barcode for list {ListId} (retry after {RetryAfter})",
                id, ex.RetryAfter?.ToString() ?? "unspecified");
            return StoreThrottledResponse(ex);
        }
        catch (StoreIntegrationUnavailableException ex)
        {
            _logger.LogWarning(ex, "Store integration not configured for list {ListId}", id);
            return NotFound(new { error_message = "Store integration not available" });
        }
        catch (Exception ex) when (IsStoreTimeout(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Store integration timed out looking up barcode for list {ListId}", id);
            return StoreTimedOutResponse();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Anything left is a genuine fault — a malformed store response, an unexpected null,
            // a bug on the plugin path — so it is logged as an error and answered as 502, kept
            // apart from an unconfigured store.
            _logger.LogError(ex, "Store integration lookup failed unexpectedly for list {ListId}", id);
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                error_message = "Store lookup failed"
            });
        }
    }

    #endregion

    #region Child Product Management

    /// <summary>
    /// Gets child products for a parent product on a shopping list item.
    /// Only returns children with store metadata for the shopping list's store.
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID (must be a parent product)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of child products with store metadata</returns>
    [HttpGet("{id}/items/{itemId}/children")]
    [ProducesResponseType(typeof(List<ShoppingListItemChildDto>), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> GetChildProducts(
        Guid id,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Getting child products for item {ItemId} in list {ListId} for tenant {TenantId}",
            itemId, id, TenantId);

        try
        {
            var children = await _shoppingListService.GetChildProductsForItemAsync(itemId, cancellationToken);
            return ApiResponse(children);
        }
        catch (EntityNotFoundException)
        {
            return NotFoundResponse($"Shopping list item {itemId} not found");
        }
    }

    /// <summary>
    /// Returns every parent item on the list with its child products and their barcodes,
    /// so the mobile app can cache the index and recognize a scanned child offline.
    /// </summary>
    [HttpGet("{id}/child-index")]
    [ProducesResponseType(typeof(List<ShoppingListChildIndexEntryDto>), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> GetChildBarcodeIndex(Guid id, CancellationToken cancellationToken)
    {
        var index = await _shoppingListService.GetChildBarcodeIndexAsync(id, cancellationToken);
        return ApiResponse(index);
    }

    /// <summary>
    /// Checks off a specific child product with quantity.
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID (parent product)</param>
    /// <param name="request">Child check-off request</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Updated shopping list item</returns>
    [HttpPost("{id}/items/{itemId}/check-off-child")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(ShoppingListItemDto), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> CheckOffChild(
        Guid id,
        Guid itemId,
        [FromBody] CheckOffChildRequest request,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Checking off child {ChildId} for item {ItemId} in list {ListId} for tenant {TenantId}",
            request.ChildProductId, itemId, id, TenantId);

        try
        {
            var item = await _shoppingListService.CheckOffChildAsync(itemId, request, cancellationToken);
            return ApiResponse(item);
        }
        catch (EntityNotFoundException)
        {
            return NotFoundResponse($"Shopping list item {itemId} not found");
        }
        catch (DomainException ex)
        {
            return ValidationErrorResponse(new Dictionary<string, string[]>
            {
                { "ChildProductId", new[] { ex.Message } }
            });
        }
    }

    /// <summary>
    /// Unchecks a child product purchase entry.
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID (parent product)</param>
    /// <param name="childProductId">Child product ID to uncheck</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Updated shopping list item</returns>
    [HttpPost("{id}/items/{itemId}/uncheck-child/{childProductId}")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(ShoppingListItemDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> UncheckChild(
        Guid id,
        Guid itemId,
        Guid childProductId,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Unchecking child {ChildId} from item {ItemId} in list {ListId} for tenant {TenantId}",
            childProductId, itemId, id, TenantId);

        try
        {
            var item = await _shoppingListService.UncheckChildAsync(itemId, childProductId, cancellationToken);
            return ApiResponse(item);
        }
        catch (EntityNotFoundException)
        {
            return NotFoundResponse($"Shopping list item {itemId} not found");
        }
    }

    /// <summary>
    /// Sends a specific child product to the store's online cart.
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID (parent product)</param>
    /// <param name="request">Send to cart request</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result of cart operation</returns>
    [HttpPost("{id}/items/{itemId}/send-child-to-cart")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(SendToCartResult), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(500)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> SendChildToCart(
        Guid id,
        Guid itemId,
        [FromBody] SendChildToCartRequest request,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Sending child {ChildId} to cart for item {ItemId} in list {ListId} for tenant {TenantId}",
            request.ChildProductId, itemId, id, TenantId);

        try
        {
            var result = await _shoppingListService.SendChildToCartAsync(id, itemId, request, cancellationToken);
            return ApiResponse(result);
        }
        catch (StoreRateLimitException ex)
        {
            _logger.LogWarning("Store throttled sending a child of item {ItemId} to the cart (retry after {RetryAfter})",
                itemId, ex.RetryAfter?.ToString() ?? "unspecified");
            return StoreThrottledResponse(ex);
        }
        catch (Exception ex) when (IsStoreTimeout(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Store timed out sending a child of item {ItemId} to the cart", itemId);
            return StoreTimedOutResponse();
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Store could not be reached sending to the cart ({Id})", itemId);
            return StoreUnreachableResponse();
        }
        catch (EntityNotFoundException)
        {
            return NotFoundResponse($"Shopping list {id} not found");
        }
        catch (DomainException ex)
        {
            return ValidationErrorResponse(new Dictionary<string, string[]>
            {
                { "ChildProductId", new[] { ex.Message } }
            });
        }
    }

    /// <summary>
    /// Adds a child product to a parent item on the shopping list.
    /// Can use an existing product or create from store search results.
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID (parent product)</param>
    /// <param name="request">Add child request</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Updated shopping list item</returns>
    [HttpPost("{id}/items/{itemId}/add-child")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(ShoppingListItemDto), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> AddChild(
        Guid id,
        Guid itemId,
        [FromBody] AddChildToParentRequest request,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Adding child to item {ItemId} in list {ListId} for tenant {TenantId}",
            itemId, id, TenantId);

        try
        {
            var item = await _shoppingListService.AddChildToParentAsync(itemId, request, cancellationToken);
            return ApiResponse(item);
        }
        catch (EntityNotFoundException ex)
        {
            return NotFoundResponse(ex.Message);
        }
        catch (DomainException ex)
        {
            return ValidationErrorResponse(new Dictionary<string, string[]>
            {
                { "request", new[] { ex.Message } }
            });
        }
    }

    /// <summary>
    /// Searches the store for products that can be added as children to a parent item.
    /// </summary>
    /// <param name="id">Shopping list ID</param>
    /// <param name="itemId">Shopping list item ID (parent product)</param>
    /// <param name="query">Search query</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of store products that can be added as children</returns>
    [HttpGet("{id}/items/{itemId}/search-store-children")]
    [ProducesResponseType(typeof(List<StoreProductSearchResult>), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    public async Task<IActionResult> SearchStoreForChildren(
        Guid id,
        Guid itemId,
        [FromQuery] string query,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return ValidationErrorResponse(new Dictionary<string, string[]>
            {
                { "query", new[] { "Search query is required" } }
            });
        }

        _logger.LogInformation("Searching store for children for item {ItemId} in list {ListId} with query '{Query}' for tenant {TenantId}",
            itemId, id, query, TenantId);

        try
        {
            var results = await _shoppingListService.SearchStoreForChildAsync(itemId, query, cancellationToken);
            return ApiResponse(results);
        }
        catch (EntityNotFoundException)
        {
            return NotFoundResponse($"Shopping list item {itemId} not found");
        }
    }

    #endregion
}
