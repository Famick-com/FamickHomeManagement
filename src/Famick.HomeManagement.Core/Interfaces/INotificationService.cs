using Famick.HomeManagement.Core.DTOs.Notifications;
using Famick.HomeManagement.Domain.Enums;

namespace Famick.HomeManagement.Core.Interfaces;

/// <summary>
/// CRUD operations for notifications, preferences, and device tokens
/// </summary>
public interface INotificationService
{
    #region Notifications

    /// <summary>
    /// Lists notifications for a user with optional read/unread filtering and pagination
    /// </summary>
    Task<NotificationListResponse> GetNotificationsAsync(
        Guid userId,
        NotificationListRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the count of unread notifications for a user
    /// </summary>
    Task<int> GetUnreadCountAsync(
        Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks a single notification as read
    /// </summary>
    Task MarkAsReadAsync(
        Guid userId,
        Guid notificationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks all notifications for a user as read
    /// </summary>
    Task MarkAllAsReadAsync(
        Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Dismisses (soft-deletes) a notification
    /// </summary>
    Task DismissAsync(
        Guid userId,
        Guid notificationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new in-app notification
    /// </summary>
    /// <summary>
    /// Creates an in-app notification and returns its id (so callers such as the push transport can
    /// reference the exact notification, e.g. to mark it read when the OS notification is dismissed).
    /// </summary>
    Task<Guid> CreateNotificationAsync(
        Guid userId,
        Guid tenantId,
        MessageType type,
        string title,
        string summary,
        string? deepLinkUrl = null,
        string? contentHash = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes notifications older than the retention period
    /// </summary>
    Task CleanupOldNotificationsAsync(
        int retentionDays,
        CancellationToken cancellationToken = default);

    #endregion

    #region Preferences

    /// <summary>
    /// Gets notification preferences for a user, creating defaults if they don't exist
    /// </summary>
    Task<List<NotificationPreferenceDto>> GetPreferencesAsync(
        Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates notification preferences for a user
    /// </summary>
    Task UpdatePreferencesAsync(
        Guid userId,
        UpdateNotificationPreferencesRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Disables email for a specific notification type (used by unsubscribe flow)
    /// </summary>
    Task DisableEmailForTypeAsync(
        Guid userId,
        Guid tenantId,
        MessageType type,
        CancellationToken cancellationToken = default);

    #endregion

    #region Device Tokens

    /// <summary>
    /// Registers a push notification device token for <paramref name="userId"/>, taking it from
    /// anyone else it was registered for, in any household.
    /// </summary>
    /// <param name="userId">The user signed in on the device.</param>
    /// <param name="sessionId">
    /// The sign-in session registering it, from the access token's <c>sid</c> claim; null when the
    /// token carries none. Signing that session out removes the registration.
    /// </param>
    /// <param name="request">The device token and platform.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="Exceptions.SessionEndedException">The session has been signed out.</exception>
    Task<DeviceTokenDto> RegisterDeviceTokenAsync(
        Guid userId,
        Guid? sessionId,
        RegisterDeviceTokenRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Unregisters a push notification device token
    /// </summary>
    Task UnregisterDeviceTokenAsync(
        Guid userId,
        Guid tokenId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all device tokens for a user (used by push notification dispatcher)
    /// </summary>
    Task<List<Domain.Entities.UserDeviceToken>> GetDeviceTokensAsync(
        Guid userId,
        CancellationToken cancellationToken = default);

    #endregion
}
