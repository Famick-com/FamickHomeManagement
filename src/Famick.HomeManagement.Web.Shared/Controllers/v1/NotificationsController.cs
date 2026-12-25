using Famick.HomeManagement.Core.DTOs.Notifications;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Services;
using Famick.HomeManagement.Web.Shared.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Famick.HomeManagement.Web.Shared.Authorization;

namespace Famick.HomeManagement.Web.Shared.Controllers.v1;

/// <summary>
/// API controller for managing notifications, preferences, and device tokens
/// </summary>
[ApiController]
[Route("api/v1/notifications")]
[Authorize]
public class NotificationsController : ApiControllerBase
{
    private readonly INotificationService _notificationService;
    private readonly IUnsubscribeTokenService _unsubscribeTokenService;
    private readonly IUpcomingReminderService _upcomingReminderService;

    public NotificationsController(
        INotificationService notificationService,
        IUnsubscribeTokenService unsubscribeTokenService,
        IUpcomingReminderService upcomingReminderService,
        ITenantProvider tenantProvider,
        ILogger<NotificationsController> logger)
        : base(tenantProvider, logger)
    {
        _notificationService = notificationService;
        _unsubscribeTokenService = unsubscribeTokenService;
        _upcomingReminderService = upcomingReminderService;
    }

    #region Notifications

    /// <summary>
    /// Lists notifications for the current user with optional filtering and pagination
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(NotificationListResponse), 200)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> List(
        [FromQuery] NotificationListRequest request,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        if (userId is null) return UnauthorizedResponse();

        var result = await _notificationService.GetNotificationsAsync(
            userId.Value, request, cancellationToken);
        return ApiResponse(result);
    }

    /// <summary>
    /// Gets the count of unread notifications for the current user
    /// </summary>
    [HttpGet("unread-count")]
    [ProducesResponseType(typeof(int), 200)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> GetUnreadCount(CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        if (userId is null) return UnauthorizedResponse();

        var count = await _notificationService.GetUnreadCountAsync(userId.Value, cancellationToken);
        return ApiResponse(new { count });
    }

    /// <summary>
    /// Marks a specific notification as read
    /// </summary>
    [HttpPut("{id}/read")]
    [NoRolePolicy("Notifications and devices belong to the caller.")]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> MarkAsRead(Guid id, CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        if (userId is null) return UnauthorizedResponse();

        await _notificationService.MarkAsReadAsync(userId.Value, id, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Marks all notifications as read for the current user
    /// </summary>
    [HttpPut("read-all")]
    [NoRolePolicy("Notifications and devices belong to the caller.")]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> MarkAllAsRead(CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        if (userId is null) return UnauthorizedResponse();

        await _notificationService.MarkAllAsReadAsync(userId.Value, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Dismisses (soft-deletes) a notification
    /// </summary>
    [HttpDelete("{id}")]
    [NoRolePolicy("Notifications and devices belong to the caller.")]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Dismiss(Guid id, CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        if (userId is null) return UnauthorizedResponse();

        await _notificationService.DismissAsync(userId.Value, id, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Returns future-dated reminders for the current user so a client can pre-schedule them as
    /// local OS notifications. Used by the mobile app's offline notification engine on self-hosted
    /// servers (which have no push transport): the app fetches this while online and hands each
    /// item to the device to fire locally at its scheduled time.
    /// </summary>
    [HttpGet("upcoming")]
    [ProducesResponseType(typeof(List<UpcomingReminderDto>), 200)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> GetUpcoming(
        [FromQuery] int days = 14,
        CancellationToken cancellationToken = default)
    {
        var userId = GetCurrentUserId();
        if (userId is null) return UnauthorizedResponse();
        if (_tenantProvider.TenantId is null) return UnauthorizedResponse();

        days = Math.Clamp(days, 1, 31);

        var result = await _upcomingReminderService.GetUpcomingAsync(
            _tenantProvider.TenantId.Value, userId.Value, days, cancellationToken);
        return ApiResponse(result);
    }

    #endregion

    #region Preferences

    /// <summary>
    /// Gets notification preferences for the current user
    /// </summary>
    [HttpGet("preferences")]
    [ProducesResponseType(typeof(List<NotificationPreferenceDto>), 200)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> GetPreferences(CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        if (userId is null) return UnauthorizedResponse();

        var preferences = await _notificationService.GetPreferencesAsync(
            userId.Value, cancellationToken);
        return ApiResponse(preferences);
    }

    /// <summary>
    /// Updates notification preferences for the current user
    /// </summary>
    [HttpPut("preferences")]
    [NoRolePolicy("Notifications and devices belong to the caller.")]
    [ProducesResponseType(204)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> UpdatePreferences(
        [FromBody] UpdateNotificationPreferencesRequest request,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        if (userId is null) return UnauthorizedResponse();

        await _notificationService.UpdatePreferencesAsync(
            userId.Value, request, cancellationToken);
        return NoContent();
    }

    #endregion

    #region Device Tokens

    /// <summary>
    /// Registers a push notification device token
    /// </summary>
    [HttpPost("device")]
    [NoRolePolicy("Notifications and devices belong to the caller.")]
    [ProducesResponseType(typeof(DeviceTokenDto), 201)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(503)]
    public async Task<IActionResult> RegisterDevice(
        [FromBody] RegisterDeviceTokenRequest request,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        if (userId is null) return UnauthorizedResponse();

        // A registration belongs to a session, which signing out removes it with. A token that names
        // none is refused like one whose session has ended; refreshing it issues one that does.
        if (TokenService.ReadSessionId(User) is not { } sessionId)
            return Unauthorized(new { error_message = new SessionEndedException().Message });

        try
        {
            var result = await _notificationService.RegisterDeviceTokenAsync(
                userId.Value, sessionId, request, cancellationToken);
            return StatusCode(201, result);
        }
        catch (SessionEndedException ex)
        {
            return Unauthorized(new { error_message = ex.Message });
        }
        catch (LockAcquisitionTimeoutException)
        {
            return StatusCode(503, new { error_message = "Server busy, please retry" });
        }
    }

    /// <summary>
    /// Unregisters a push notification device token
    /// </summary>
    [HttpDelete("device/{id}")]
    [NoRolePolicy("Notifications and devices belong to the caller.")]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> UnregisterDevice(
        Guid id,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        if (userId is null) return UnauthorizedResponse();

        await _notificationService.UnregisterDeviceTokenAsync(userId.Value, id, cancellationToken);
        return NoContent();
    }

    #endregion

    #region Unsubscribe

    /// <summary>
    /// Processes an email unsubscribe request using a signed token (RFC 8058).
    /// This endpoint is anonymous - authentication is via the signed token.
    /// </summary>
    [HttpPost("unsubscribe")]
    [AllowAnonymous]
    [ProducesResponseType(200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Unsubscribe(
        [FromQuery] string token,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token))
        {
            return ErrorResponse("Missing unsubscribe token");
        }

        if (!_unsubscribeTokenService.TryParseToken(token, out var claims))
        {
            return ErrorResponse("Invalid or expired unsubscribe token");
        }

        await _notificationService.DisableEmailForTypeAsync(
            claims!.UserId, claims.TenantId, claims.MessageType, cancellationToken);

        _logger.LogInformation(
            "User {UserId} unsubscribed from {MessageType} emails via token",
            claims.UserId, claims.MessageType);

        return Ok(new { message = "Successfully unsubscribed", notificationType = claims.MessageType.ToString() });
    }

    /// <summary>
    /// GET endpoint for email unsubscribe - redirects to notification center with unsubscribe query param.
    /// Email clients may use GET for one-click unsubscribe preview.
    /// </summary>
    [HttpGet("unsubscribe")]
    [AllowAnonymous]
    [ProducesResponseType(302)]
    [ProducesResponseType(400)]
    public IActionResult UnsubscribeGet([FromQuery] string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return ErrorResponse("Missing unsubscribe token");
        }

        if (!_unsubscribeTokenService.TryParseToken(token, out var claims))
        {
            return ErrorResponse("Invalid or expired unsubscribe token");
        }

        // Redirect to the notification center with unsubscribe confirmation
        return Redirect($"/notifications?unsubscribe={claims!.MessageType}");
    }

    #endregion

    /// <summary>
    /// Gets the current user ID from the tenant provider
    /// </summary>
    private Guid? GetCurrentUserId()
    {
        return _tenantProvider.UserId;
    }
}
