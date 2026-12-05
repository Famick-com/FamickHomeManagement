using Famick.HomeManagement.Core.DTOs.Devices;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Web.Shared.Authorization;
using Famick.HomeManagement.Web.Shared.Http;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Web.Shared.Controllers;

/// <summary>
/// Device-code sign-in (RFC 8628) for devices without a keyboard, such as an Apple TV.
/// </summary>
/// <remarks>
/// The device calls <c>code</c>, shows the user code, and polls <c>token</c>. A signed-in member
/// approves the code on the web, through <c>pending</c> and <c>approve</c>. The device ends up
/// with a household credential, limited to the endpoints marked for devices.
/// </remarks>
[ApiController]
[Route("api/auth/device")]
public class DeviceAuthApiController : ControllerBase
{
    /// <summary>Where members approve a device; the page lives in the web app.</summary>
    private const string VerificationPath = "/link";

    /// <summary>
    /// The anonymous requests carry a name or a code, nothing near this size. The default limit is
    /// 30 MB, which is a lot to accept from anyone who asks.
    /// </summary>
    private const long AnonymousBodyLimit = 4 * 1024;

    private readonly IHouseholdDeviceService _devices;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<DeviceAuthApiController> _logger;

    public DeviceAuthApiController(
        IHouseholdDeviceService devices,
        ITenantProvider tenantProvider,
        ILogger<DeviceAuthApiController> logger)
    {
        _devices = devices;
        _tenantProvider = tenantProvider;
        _logger = logger;
    }

    /// <summary>
    /// Starts a device sign-in and returns the codes to show and poll with
    /// </summary>
    [HttpPost("code")]
    [AllowAnonymous]
    [RequestSizeLimit(AnonymousBodyLimit)]
    [ProducesResponseType(typeof(DeviceCodeResponse), 200)]
    [ProducesResponseType(503)]
    public async Task<IActionResult> Code(
        [FromBody] DeviceCodeRequest? request,
        CancellationToken cancellationToken)
    {
        try
        {
            var verificationUri = PublicBaseUrl.Resolve(Request) + VerificationPath;
            var codes = await _devices.StartAsync(
                request?.ClientName, verificationUri, HttpContext.Connection.RemoteIpAddress, cancellationToken);
            NoStore();
            return Ok(codes);
        }
        catch (InvalidOperationException ex)
        {
            // Refusals come in floods when they come at all; the message is enough
            _logger.LogWarning("Refused to start a device sign-in: {Reason}", ex.Message);
            return StatusCode(503, new { error_message = "Too many device sign-ins are in progress. Try again in a few minutes." });
        }
    }

    /// <summary>
    /// Polled by the device until a member answers. Returns the device's credential once approved
    /// </summary>
    /// <remarks>
    /// Until then it answers 400 with an RFC 8628 error: <c>authorization_pending</c> or
    /// <c>slow_down</c> to keep polling, <c>access_denied</c> or <c>expired_token</c> to stop.
    /// </remarks>
    [HttpPost("token")]
    [AllowAnonymous]
    [RequestSizeLimit(AnonymousBodyLimit)]
    [ProducesResponseType(typeof(DeviceTokenResponse), 200)]
    [ProducesResponseType(typeof(DeviceTokenError), 400)]
    public async Task<IActionResult> Token(
        [FromBody] DeviceTokenRequest request,
        CancellationToken cancellationToken)
    {
        var result = await _devices.RedeemAsync(request.DeviceCode, cancellationToken);
        NoStore();
        return result.Token is { } token
            ? Ok(token)
            : BadRequest(new DeviceTokenError { Error = result.Error! });
    }

    /// <summary>
    /// The device waiting on a user code, so the member can see what they are approving
    /// </summary>
    [HttpGet("pending/{userCode}")]
    [Authorize]
    [ProducesResponseType(typeof(PendingDeviceDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Pending(string userCode, CancellationToken cancellationToken)
    {
        var pending = await _devices.GetPendingAsync(userCode, HttpContext.Connection.RemoteIpAddress, cancellationToken);
        return pending is null ? CodeNotFound() : Ok(pending);
    }

    /// <summary>
    /// Approves a device for the caller's household
    /// </summary>
    /// <remarks>
    /// Editors and admins only: the device can make changes, so a viewer approving one would give
    /// themselves access they don't have. Needs a recent sign-in, since the credential outlasts it.
    /// </remarks>
    [HttpPost("approve")]
    [Authorize(Policy = "RequireEditor")]
    [StepUp]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> Approve(
        [FromBody] ApproveDeviceRequest request,
        CancellationToken cancellationToken)
    {
        if (_tenantProvider.TenantId is not { } tenantId || _tenantProvider.UserId is not { } userId)
        {
            return Unauthorized(new { error_message = "Sign in to approve a device." });
        }

        var approval = await _devices.ApproveAsync(
            request.UserCode, tenantId, userId, request.Name, PublicBaseUrl.Resolve(Request), cancellationToken);
        return approval switch
        {
            DeviceApprovalResult.Approved => NoContent(),
            DeviceApprovalResult.HouseholdFull => Conflict(new
            {
                error_message = $"This household already has {HouseholdDeviceService.MaxDevicesPerHousehold} devices. Remove one in Settings, Devices, then approve this one."
            }),
            _ => CodeNotFound()
        };
    }

    /// <summary>
    /// Refuses a device; its next poll is told so
    /// </summary>
    [HttpPost("deny")]
    [Authorize]
    [NoRolePolicy("Refusing a device grants nothing and changes no household data.")]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Deny(
        [FromBody] DenyDeviceRequest request,
        CancellationToken cancellationToken)
    {
        return await _devices.DenyAsync(request.UserCode, cancellationToken)
            ? NoContent()
            : CodeNotFound();
    }

    /// <summary>RFC 8628 §3.2 and §3.5: responses carrying codes or credentials are not cached.</summary>
    private void NoStore()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
    }

    private NotFoundObjectResult CodeNotFound() =>
        NotFound(new { error_message = "That code isn't waiting for approval. It may have expired; start again on the device." });
}
