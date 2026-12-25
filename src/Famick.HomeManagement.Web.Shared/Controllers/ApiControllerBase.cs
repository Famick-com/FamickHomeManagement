using System.Globalization;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Plugin.Abstractions.StoreIntegration;
using Famick.HomeManagement.Web.Shared.Http;
using Microsoft.AspNetCore.Mvc;

namespace Famick.HomeManagement.Web.Shared.Controllers;

/// <summary>
/// Base class for all API controllers with common functionality
/// </summary>
[ApiController]
[Route("api/[controller]")]
public abstract class ApiControllerBase : ControllerBase
{
    protected readonly ITenantProvider _tenantProvider;
    protected readonly ILogger _logger;

    protected ApiControllerBase(ITenantProvider tenantProvider, ILogger logger)
    {
        _tenantProvider = tenantProvider;
        _logger = logger;
    }

    /// <summary>
    /// Gets the current tenant ID
    /// </summary>
    protected Guid TenantId
    {
        get
        {
            if (!_tenantProvider.TenantId.HasValue)
            {
                throw new InvalidOperationException("Tenant context not set");
            }
            return _tenantProvider.TenantId.Value;
        }
    }

    /// <summary>
    /// Validates access for anonymous file download endpoints.
    /// Returns the expected tenant ID if the user is authenticated or has a valid token.
    /// Returns null if access should be denied.
    /// </summary>
    /// <param name="tokenService">The file access token service</param>
    /// <param name="token">The access token from query string (may be null)</param>
    /// <param name="expectedResourceType">Expected resource type in the token (e.g., "product-image", "equipment-document")</param>
    /// <param name="expectedResourceId">Expected resource ID in the token</param>
    /// <returns>The expected tenant ID, or null if unauthorized</returns>
    protected Guid? ValidateFileAccess(
        IFileAccessTokenService tokenService,
        string? token,
        string expectedResourceType,
        Guid expectedResourceId)
    {
        // Authenticated users get tenant ID from provider
        if (User.Identity?.IsAuthenticated == true)
        {
            return TenantId;
        }

        // Anonymous users must have a valid token
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        if (!tokenService.TryParseToken(token, out var claims))
        {
            _logger.LogWarning("Invalid file access token");
            return null;
        }

        // Validate token is for the expected resource
        if (claims!.ResourceType != expectedResourceType || claims.ResourceId != expectedResourceId)
        {
            _logger.LogWarning("Token resource mismatch: expected {ExpectedType}/{ExpectedId}, got {ActualType}/{ActualId}",
                expectedResourceType, expectedResourceId, claims.ResourceType, claims.ResourceId);
            return null;
        }

        // Set tenant context so downstream services (e.g., S3FileStorageService) can resolve the tenant
        _tenantProvider.SetTenantId(claims.TenantId);

        return claims.TenantId;
    }

    /// <summary>
    /// Validates that a resource belongs to the expected tenant.
    /// Use after loading a resource with IgnoreQueryFilters.
    /// </summary>
    /// <param name="resourceTenantId">The tenant ID from the loaded resource</param>
    /// <param name="expectedTenantId">The expected tenant ID (from ValidateFileAccess)</param>
    /// <returns>True if the resource belongs to the expected tenant</returns>
    protected bool ValidateTenantAccess(Guid resourceTenantId, Guid expectedTenantId)
    {
        if (resourceTenantId != expectedTenantId)
        {
            _logger.LogWarning("Resource tenant mismatch: resource belongs to {ResourceTenant}, not {ExpectedTenant}",
                resourceTenantId, expectedTenantId);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Returns a stored file with cache validators attached, so clients stop
    /// refetching it on every render. See <see cref="StoredFileCache"/>. The file
    /// is also sandboxed: see <see cref="SecurityHeaders.SandboxStoredFile"/>.
    /// </summary>
    /// <param name="stream">The file content</param>
    /// <param name="contentType">MIME type to serve</param>
    /// <param name="versionKey">Stable identifier for this exact content (the stored filename)</param>
    protected FileStreamResult StoredFile(Stream stream, string contentType, string versionKey)
    {
        var etag = StoredFileCache.Apply(Response, versionKey);
        SecurityHeaders.SandboxStoredFile(Response, contentType);

        return File(stream, contentType, fileDownloadName: null, lastModified: null,
            entityTag: etag, enableRangeProcessing: true);
    }

    /// <summary>
    /// Returns a successful API response with data
    /// </summary>
    protected IActionResult ApiResponse<T>(T data, bool cache = false)
    {
        if (!cache)
        {
            Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            Response.Headers["Pragma"] = "no-cache";
            Response.Headers["Expires"] = "0";
        }

        return Ok(data);
    }

    /// <summary>
    /// Returns an empty successful API response (204 No Content)
    /// </summary>
    protected IActionResult EmptyApiResponse()
    {
        return NoContent();
    }

    /// <summary>
    /// Returns a generic error response
    /// </summary>
    protected IActionResult ErrorResponse(string message, int statusCode = 400)
    {
        return StatusCode(statusCode, new { error_message = message });
    }

    /// <summary>
    /// Returns a validation error response
    /// </summary>
    protected IActionResult ValidationErrorResponse(Dictionary<string, string[]> errors)
    {
        // The apps show error_message, so it carries the reasons rather than only "Validation failed".
        var messages = errors.SelectMany(e => e.Value).Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
        return BadRequest(new
        {
            error_message = messages.Count > 0 ? string.Join("; ", messages) : "Validation failed",
            errors
        });
    }

    /// <summary>
    /// Returns a not found error response
    /// </summary>
    protected IActionResult NotFoundResponse(string message = "Resource not found")
    {
        return NotFound(new { error_message = message });
    }

    /// <summary>
    /// Returns an unauthorized error response
    /// </summary>
    protected IActionResult UnauthorizedResponse(string message = "Unauthorized")
    {
        return Unauthorized(new { error_message = message });
    }

    /// <summary>
    /// Returns a forbidden error response
    /// </summary>
    protected IActionResult ForbiddenResponse(string message = "Forbidden")
    {
        return StatusCode(403, new { error_message = message });
    }

    /// <summary>
    /// The longest Retry-After passed on from a store. The value comes from outside, so it is
    /// bounded; a caller told to wait longer just asks again and is told again.
    /// </summary>
    private const int MaxStoreRetryAfterSeconds = 3600;

    /// <summary>
    /// A store throttling us is temporary and says nothing about whether the integration is set
    /// up: 429, with the store's Retry-After rounded up (so a retry never comes early) and bounded.
    /// </summary>
    protected IActionResult StoreThrottledResponse(StoreRateLimitException ex)
    {
        if (ex.RetryAfter is { } retryAfter)
        {
            var seconds = Math.Clamp(Math.Ceiling(retryAfter.TotalSeconds), 1, MaxStoreRetryAfterSeconds);
            Response.Headers.RetryAfter = ((int)seconds).ToString(CultureInfo.InvariantCulture);
        }

        return ErrorResponse("The store is busy right now. Try again shortly.", StatusCodes.Status429TooManyRequests);
    }

    /// <summary>
    /// A store that didn't answer in time: 504.
    /// </summary>
    protected IActionResult StoreTimedOutResponse() =>
        ErrorResponse("The store did not respond in time. Try again shortly.", StatusCodes.Status504GatewayTimeout);

    /// <summary>
    /// A store that couldn't be reached, or failed on its side: 502.
    /// </summary>
    protected IActionResult StoreUnreachableResponse() =>
        ErrorResponse("The store couldn't be reached. Try again shortly.", StatusCodes.Status502BadGateway);

    /// <summary>
    /// Whether a store call failed by running out of time. A plugin reports that as a
    /// <see cref="TimeoutException"/>, but an HttpClient timeout it didn't translate arrives as a
    /// cancellation nobody asked for: the request's own token is still live.
    /// </summary>
    protected static bool IsStoreTimeout(Exception ex, CancellationToken requestToken) =>
        ex is TimeoutException || (ex is OperationCanceledException && !requestToken.IsCancellationRequested);
}
