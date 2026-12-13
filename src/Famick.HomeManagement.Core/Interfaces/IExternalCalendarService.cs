using Famick.HomeManagement.Core.DTOs.Calendar;

namespace Famick.HomeManagement.Core.Interfaces;

/// <summary>
/// Service for managing external calendar subscriptions and syncing ICS feeds.
/// </summary>
public interface IExternalCalendarService
{
    /// <summary>
    /// Gets all external calendar subscriptions for a user.
    /// </summary>
    Task<List<ExternalCalendarSubscriptionDto>> GetSubscriptionsAsync(
        Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets one of <paramref name="userId"/>'s subscriptions, or null when it doesn't exist or
    /// belongs to someone else.
    /// </summary>
    Task<ExternalCalendarSubscriptionDto?> GetSubscriptionAsync(
        Guid subscriptionId,
        Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new external calendar subscription.
    /// </summary>
    Task<ExternalCalendarSubscriptionDto> CreateSubscriptionAsync(
        CreateExternalCalendarSubscriptionRequest request,
        Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates one of <paramref name="userId"/>'s subscriptions. A subscription belonging to
    /// someone else is reported as not found.
    /// </summary>
    Task<ExternalCalendarSubscriptionDto> UpdateSubscriptionAsync(
        Guid subscriptionId,
        Guid userId,
        UpdateExternalCalendarSubscriptionRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes one of <paramref name="userId"/>'s subscriptions and all its imported events. A
    /// subscription belonging to someone else is reported as not found.
    /// </summary>
    Task DeleteSubscriptionAsync(
        Guid subscriptionId,
        Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cleans up a pasted calendar link and fetches it without saving anything, returning the feed's
    /// name and next events, or why it can't be subscribed to.
    /// </summary>
    Task<ExternalCalendarPreviewDto> PreviewSubscriptionAsync(
        PreviewExternalCalendarRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Syncs one of <paramref name="userId"/>'s subscriptions by fetching its ICS feed and
    /// upserting events. Returns whether its reminders changed: it has reminders on and the sync
    /// changed its events.
    /// </summary>
    Task<bool> SyncSubscriptionAsync(
        Guid subscriptionId,
        Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Syncs all subscriptions that are due for sync (based on their sync interval). Returns
    /// whether any subscription with reminders on had its events changed.
    /// </summary>
    Task<bool> SyncDueSubscriptionsAsync(
        CancellationToken cancellationToken = default);
}
