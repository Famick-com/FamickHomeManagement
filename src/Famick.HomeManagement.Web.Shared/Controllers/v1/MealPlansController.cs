using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.MealPlanner;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Infrastructure.Services;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Famick.HomeManagement.FeatureFlags;
using FlagNames = Famick.HomeManagement.FeatureFlags.FeatureFlags;
using Famick.HomeManagement.Web.Shared.Authorization;

namespace Famick.HomeManagement.Web.Shared.Controllers.v1;

[ApiController]
[Route("api/v1/meal-plans")]
[Authorize]
public class MealPlansController : ApiControllerBase
{
    private readonly IMealPlanService _service;
    private readonly IValidator<CreateMealPlanEntryRequest> _createEntryValidator;
    private readonly IValidator<UpdateMealPlanEntryRequest> _updateEntryValidator;
    private readonly IValidator<GenerateShoppingListRequest> _generateShoppingListValidator;
    private readonly IValidator<CreateBatchCookItemRequest> _createBatchCookItemValidator;
    private readonly IValidator<LinkBatchCookItemRequest> _linkBatchCookItemValidator;
    private readonly IFeatureFlagService _featureFlags;

    public MealPlansController(
        IMealPlanService service,
        IValidator<CreateMealPlanEntryRequest> createEntryValidator,
        IValidator<UpdateMealPlanEntryRequest> updateEntryValidator,
        IValidator<GenerateShoppingListRequest> generateShoppingListValidator,
        IValidator<CreateBatchCookItemRequest> createBatchCookItemValidator,
        IValidator<LinkBatchCookItemRequest> linkBatchCookItemValidator,
        IFeatureFlagService featureFlags,
        ITenantProvider tenantProvider,
        ILogger<MealPlansController> logger)
        : base(tenantProvider, logger)
    {
        _service = service;
        _featureFlags = featureFlags;
        _createEntryValidator = createEntryValidator;
        _updateEntryValidator = updateEntryValidator;
        _generateShoppingListValidator = generateShoppingListValidator;
        _createBatchCookItemValidator = createBatchCookItemValidator;
        _linkBatchCookItemValidator = linkBatchCookItemValidator;
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var result = await _service.ListAsync(ct);
        return ApiResponse(result);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        var result = await _service.GetByIdAsync(id, ct);
        return result == null ? NotFoundResponse() : ApiResponse(result);
    }

    [HttpPost]
    [NoRolePolicy("How every client reads a week; the only write is an empty plan shell, and everything that fills it is Editor-gated.")]
    public async Task<IActionResult> GetOrCreateForWeek([FromQuery] DateOnly weekStartDate, CancellationToken ct)
    {
        var result = await _service.GetOrCreateForWeekAsync(weekStartDate, ct);
        return ApiResponse(result);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = "RequireEditor")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        try
        {
            await _service.DeleteAsync(id, ct);
            return EmptyApiResponse();
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
    }

    [HttpPost("{id:guid}/entries")]
    [Authorize(Policy = "RequireEditor")]
    public async Task<IActionResult> AddEntry(
        Guid id,
        [FromBody] CreateMealPlanEntryRequest request,
        [FromQuery] uint version,
        CancellationToken ct)
    {
        var validation = await _createEntryValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return ValidationErrorResponse(new Dictionary<string, string[]>(validation.ToDictionary()));

        var userId = GetCurrentUserId();
        if (userId == null)
            return UnauthorizedResponse();

        try
        {
            var result = await _service.AddEntryAsync(id, request, version, userId.Value, ct);
            return ApiResponse(result);
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
        catch (MealPlanConcurrencyException ex)
        {
            return StatusCode(409, new
            {
                error_message = ex.Message,
                updatedBy = ex.UpdatedByUserId
            });
        }
    }

    [HttpPut("{id:guid}/entries/{entryId:guid}")]
    [Authorize(Policy = "RequireEditor")]
    public async Task<IActionResult> UpdateEntry(
        Guid id, Guid entryId,
        [FromBody] UpdateMealPlanEntryRequest request,
        [FromQuery] uint version,
        CancellationToken ct)
    {
        var validation = await _updateEntryValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return ValidationErrorResponse(new Dictionary<string, string[]>(validation.ToDictionary()));

        var userId = GetCurrentUserId();
        if (userId == null)
            return UnauthorizedResponse();

        try
        {
            var result = await _service.UpdateEntryAsync(id, entryId, request, version, userId.Value, ct);
            return ApiResponse(result);
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
        catch (MealPlanConcurrencyException ex)
        {
            return StatusCode(409, new
            {
                error_message = ex.Message,
                updatedBy = ex.UpdatedByUserId
            });
        }
    }

    [HttpDelete("{id:guid}/entries/{entryId:guid}")]
    [Authorize(Policy = "RequireEditor")]
    public async Task<IActionResult> DeleteEntry(
        Guid id, Guid entryId,
        [FromQuery] uint version,
        [FromQuery] string? batchAction = null,
        CancellationToken ct = default)
    {
        var userId = GetCurrentUserId();
        if (userId == null)
            return UnauthorizedResponse();

        try
        {
            await _service.DeleteEntryAsync(id, entryId, version, userId.Value, batchAction, ct);
            return EmptyApiResponse();
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
        catch (MealPlanConcurrencyException ex)
        {
            return StatusCode(409, new
            {
                error_message = ex.Message,
                updatedBy = ex.UpdatedByUserId
            });
        }
        catch (BatchSourceHasDependentsException ex)
        {
            return StatusCode(409, new
            {
                error_type = "batch_source_has_dependents",
                dependent_count = ex.DependentCount
            });
        }
    }

    /// <summary>
    /// Previews what the week's meals need. No list is involved, so the body is optional and a
    /// list id in it, as older callers send, is ignored.
    /// </summary>
    [HttpPost("{id:guid}/generate-shopping-list")]
    [Authorize(Policy = "RequireEditor")]
    public async Task<IActionResult> GenerateShoppingList(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] GenerateShoppingListRequest? request,
        CancellationToken ct)
    {
        try
        {
            var result = await _service.GenerateShoppingListAsync(id, request ?? new GenerateShoppingListRequest(), ct);
            return ApiResponse(result);
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
    }

    /// <summary>
    /// Adds what the week's meals need to a shopping list.
    /// </summary>
    [HttpPost("{id:guid}/add-to-shopping-list")]
    [Authorize(Policy = "RequireEditor")]
    public async Task<IActionResult> AddToShoppingList(
        Guid id,
        [FromBody] GenerateShoppingListRequest request,
        CancellationToken ct)
    {
        var validation = await _generateShoppingListValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return ValidationErrorResponse(new Dictionary<string, string[]>(validation.ToDictionary()));

        try
        {
            var result = await _service.AddToShoppingListAsync(id, request, ct);
            return ApiResponse(result);
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
    }

    [HttpGet("{id:guid}/nutrition")]
    public async Task<IActionResult> GetNutrition(Guid id, CancellationToken ct)
    {
        try
        {
            var result = await _service.GetNutritionAsync(id, ct);
            return ApiResponse(result);
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
    }

    [HttpGet("today")]
    public async Task<IActionResult> GetTodaysMeals(CancellationToken ct)
    {
        var result = await _service.GetTodaysMealsAsync(ct);
        return ApiResponse(result);
    }

    [HttpGet("{id:guid}/allergen-warnings")]
    public async Task<IActionResult> GetAllergenWarnings(Guid id, CancellationToken ct)
    {
        // Warnings are derived from allergies recorded against household members. While
        // that collection is switched off the feature reports nothing rather than serving
        // health data the app has stopped maintaining. Empty rather than refused, so the
        // page renders without warnings instead of showing an error.
        if (!await _featureFlags.IsEnabledAsync(FlagNames.DietaryProfilesEnabled, ct))
            return ApiResponse(new MealPlanAllergenWarningsDto { MealPlanId = id });

        try
        {
            var result = await _service.GetAllergenWarningsAsync(id, ct);
            return ApiResponse(result);
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
    }

    // Ingredient-level batch cook item endpoints

    [HttpPost("{id:guid}/entries/{entryId:guid}/batch-cook-items")]
    [Authorize(Policy = "RequireEditor")]
    public async Task<IActionResult> AddBatchCookItem(
        Guid id, Guid entryId,
        [FromBody] CreateBatchCookItemRequest request,
        [FromQuery] uint version,
        CancellationToken ct)
    {
        var validation = await _createBatchCookItemValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return ValidationErrorResponse(new Dictionary<string, string[]>(validation.ToDictionary()));

        var userId = GetCurrentUserId();
        if (userId == null)
            return UnauthorizedResponse();

        try
        {
            var result = await _service.AddBatchCookItemAsync(id, entryId, request, version, userId.Value, ct);
            return ApiResponse(result);
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error_message = ex.Message });
        }
        catch (MealPlanConcurrencyException ex)
        {
            return StatusCode(409, new { error_message = ex.Message, updatedBy = ex.UpdatedByUserId });
        }
    }

    [HttpDelete("{id:guid}/entries/{entryId:guid}/batch-cook-items/{itemId:guid}")]
    [Authorize(Policy = "RequireEditor")]
    public async Task<IActionResult> RemoveBatchCookItem(
        Guid id, Guid entryId, Guid itemId,
        [FromQuery] uint version,
        CancellationToken ct)
    {
        var userId = GetCurrentUserId();
        if (userId == null)
            return UnauthorizedResponse();

        try
        {
            await _service.RemoveBatchCookItemAsync(id, entryId, itemId, version, userId.Value, ct);
            return EmptyApiResponse();
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
        catch (MealPlanConcurrencyException ex)
        {
            return StatusCode(409, new { error_message = ex.Message, updatedBy = ex.UpdatedByUserId });
        }
    }

    [HttpGet("{id:guid}/entries/{entryId:guid}/batch-cook-items")]
    public async Task<IActionResult> GetBatchCookItems(Guid id, Guid entryId, CancellationToken ct)
    {
        try
        {
            var result = await _service.GetBatchCookItemsAsync(id, entryId, ct);
            return ApiResponse(result);
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
    }

    [HttpPost("{id:guid}/entries/{entryId:guid}/batch-cook-usages")]
    [Authorize(Policy = "RequireEditor")]
    public async Task<IActionResult> LinkBatchCookItem(
        Guid id, Guid entryId,
        [FromBody] LinkBatchCookItemRequest request,
        [FromQuery] uint version,
        CancellationToken ct)
    {
        var validation = await _linkBatchCookItemValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return ValidationErrorResponse(new Dictionary<string, string[]>(validation.ToDictionary()));

        var userId = GetCurrentUserId();
        if (userId == null)
            return UnauthorizedResponse();

        try
        {
            var result = await _service.LinkBatchCookItemAsync(id, entryId, request, version, userId.Value, ct);
            return ApiResponse(result);
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error_message = ex.Message });
        }
        catch (MealPlanConcurrencyException ex)
        {
            return StatusCode(409, new { error_message = ex.Message, updatedBy = ex.UpdatedByUserId });
        }
    }

    [HttpDelete("{id:guid}/entries/{entryId:guid}/batch-cook-usages/{usageId:guid}")]
    [Authorize(Policy = "RequireEditor")]
    public async Task<IActionResult> UnlinkBatchCookItem(
        Guid id, Guid entryId, Guid usageId,
        [FromQuery] uint version,
        CancellationToken ct)
    {
        var userId = GetCurrentUserId();
        if (userId == null)
            return UnauthorizedResponse();

        try
        {
            await _service.UnlinkBatchCookItemAsync(id, entryId, usageId, version, userId.Value, ct);
            return EmptyApiResponse();
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
        catch (MealPlanConcurrencyException ex)
        {
            return StatusCode(409, new { error_message = ex.Message, updatedBy = ex.UpdatedByUserId });
        }
    }

    [HttpGet("{id:guid}/entries/{entryId:guid}/batch-cook-suggestions")]
    public async Task<IActionResult> GetBatchCookSuggestions(Guid id, Guid entryId, CancellationToken ct)
    {
        try
        {
            var result = await _service.GetBatchCookSuggestionsAsync(id, entryId, ct);
            return ApiResponse(result);
        }
        catch (KeyNotFoundException)
        {
            return NotFoundResponse();
        }
    }

    private Guid? GetCurrentUserId()
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                       ?? User.FindFirst("sub")?.Value;
        return Guid.TryParse(userIdClaim, out var userId) ? userId : null;
    }
}
