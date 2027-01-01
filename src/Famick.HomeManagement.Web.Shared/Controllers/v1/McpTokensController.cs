using Famick.HomeManagement.Core.DTOs.Mcp;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.FeatureFlags;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Web.Shared.Authorization;
using Famick.HomeManagement.Web.Shared.OAuth;
using Microsoft.AspNetCore.Authorization;
using FlagNames = Famick.HomeManagement.FeatureFlags.FeatureFlags;

namespace Famick.HomeManagement.Web.Shared.Controllers.v1;

/// <summary>
/// The tokens members create so AI assistants can use the household through the MCP endpoint, and the
/// connections assistants made by having a member sign in.
/// </summary>
[ApiController]
[Route("api/v1/mcp-tokens")]
[Authorize]
public class McpTokensController : ApiControllerBase
{
    private readonly IMcpAccessTokenService _tokens;
    private readonly IFeatureFlagService _featureFlags;
    private readonly IMcpAccessPolicy _policy;
    private readonly OAuthServerAddress? _address;

    public McpTokensController(
        IMcpAccessTokenService tokens,
        IFeatureFlagService featureFlags,
        IMcpAccessPolicy policy,
        ITenantProvider tenantProvider,
        ILogger<McpTokensController> logger,
        // Registered only where assistants can sign in
        OAuthServerAddress? address = null)
        : base(tenantProvider, logger)
    {
        _tokens = tokens;
        _featureFlags = featureFlags;
        _policy = policy;
        _address = address;
    }

    /// <summary>
    /// Says whether AI assistants are available to the caller, and the address they connect to
    /// </summary>
    [HttpGet("setup")]
    [ProducesResponseType(typeof(McpSetupDto), 200)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> Setup(CancellationToken cancellationToken)
    {
        if (!await _featureFlags.IsEnabledAsync(FlagNames.McpServerEnabled))
        {
            return ApiResponse(new McpSetupDto());
        }

        var access = await _policy.CheckAsync(
            _tenantProvider.UserId!.Value, TenantId, writeGranted: true, cancellationToken);
        return ApiResponse(new McpSetupDto
        {
            Enabled = true,
            PlanIncluded = access.Status != McpAccessStatus.PlanNotIncluded,
            MayAllowWrite = access.CanWrite,
            PublicAddress = _address?.Resource
        });
    }

    /// <summary>
    /// Lists the caller's own tokens and connections, newest first
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<McpAccessTokenDto>), 200)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        return ApiResponse(await _tokens.ListOwnAsync(cancellationToken));
    }

    /// <summary>
    /// Lists every member's tokens and connections, newest first
    /// </summary>
    [HttpGet("household")]
    [Authorize(Policy = "RequireAdmin")]
    [ProducesResponseType(typeof(List<McpAccessTokenDto>), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(403)]
    public async Task<IActionResult> ListHousehold(CancellationToken cancellationToken)
    {
        return ApiResponse(await _tokens.ListHouseholdAsync(cancellationToken));
    }

    /// <summary>
    /// Creates a token. This response is the only time the token itself is shown
    /// </summary>
    /// <remarks>
    /// Any member may create one, since it never does more than their role allows. Needs a recent
    /// sign-in, because the token outlasts it.
    /// </remarks>
    [HttpPost]
    [NoRolePolicy("The token acts as the caller and is held to their role on every request; one that makes changes needs the Editor role, checked in the service.")]
    [StepUp]
    [ProducesResponseType(typeof(CreatedMcpAccessTokenDto), 201)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> Create(
        [FromBody] CreateMcpAccessTokenRequest request,
        CancellationToken cancellationToken)
    {
        // Only creating is switched off: a token already out there can always be found and revoked
        if (!await _featureFlags.IsEnabledAsync(FlagNames.McpServerEnabled))
        {
            return NotFoundResponse("AI assistants aren't available.");
        }

        var sessionIssuedAt = long.TryParse(User.FindFirst("iat")?.Value, out var iat) ? iat : (long?)null;
        var creation = await _tokens.CreateAsync(request, sessionIssuedAt, cancellationToken);
        return creation.Result switch
        {
            McpTokenCreationResult.Created => CreatedToken(creation.Created!),
            McpTokenCreationResult.NameRequired => ValidationErrorResponse(new()
            {
                [nameof(request.Name)] = ["A token needs a name."]
            }),
            McpTokenCreationResult.InvalidExpiry => ValidationErrorResponse(new()
            {
                [nameof(request.ExpiresInDays)] =
                    [$"Choose 1 to {McpAccessTokenService.MaxExpiryDays} days, or a token that doesn't expire."]
            }),
            McpTokenCreationResult.WriteNotAllowed =>
                ForbiddenResponse("Viewers can only create tokens that read. Ask an admin for the Editor role to make changes."),
            McpTokenCreationResult.PlanNotIncluded =>
                ForbiddenResponse("AI assistants need an active Home plan."),
            McpTokenCreationResult.TooManyTokens =>
                ErrorResponse($"You already have {McpAccessTokenService.MaxTokensPerMember} tokens. Revoke one, then create this one.", StatusCodes.Status409Conflict),
            _ => ForbiddenResponse("You can't create a token right now. Sign in again and retry.")
        };
    }

    private ObjectResult CreatedToken(CreatedMcpAccessTokenDto created)
    {
        // It holds the token itself, so nothing on the way may keep a copy
        Response.Headers.CacheControl = "no-store";
        return StatusCode(StatusCodes.Status201Created, created);
    }

    /// <summary>
    /// Lists the latest changes made with a token or connection, newest first: the caller's own, or for an admin any member's
    /// </summary>
    [HttpGet("{id}/changes")]
    [ProducesResponseType(typeof(List<McpChangeDto>), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Changes(Guid id, CancellationToken cancellationToken)
    {
        return await _tokens.ListChangesAsync(id, anyMember: User.IsInRole("Admin"), cancellationToken) is { } changes
            ? ApiResponse(changes)
            : NotFoundResponse("Token not found");
    }

    /// <summary>
    /// Revokes a token or connection: the caller's own, or for an admin any member's. Its next request is refused
    /// </summary>
    [HttpDelete("{id}")]
    [NoRolePolicy("Members end their own access; the service refuses anyone else's unless the caller is an Admin.")]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken cancellationToken)
    {
        return await _tokens.RevokeAsync(id, anyMember: User.IsInRole("Admin"), cancellationToken)
            ? EmptyApiResponse()
            : NotFoundResponse("Token not found");
    }
}
