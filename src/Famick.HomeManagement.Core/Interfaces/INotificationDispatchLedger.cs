using Famick.HomeManagement.Domain.Enums;

namespace Famick.HomeManagement.Core.Interfaces;

/// <summary>
/// Tracks which scheduled notifications have been sent, independent of the channels a user
/// has turned on.
/// </summary>
public interface INotificationDispatchLedger
{
    /// <summary>
    /// Records that <paramref name="dedupeKey"/> is being sent to the user. Returns false when it
    /// was already recorded, in which case the caller must not send it.
    /// </summary>
    /// <remarks>Call this before sending, so a failed or concurrent send is never repeated.</remarks>
    Task<bool> TryClaimAsync(
        Guid tenantId,
        Guid userId,
        MessageType type,
        string dedupeKey,
        string? contentHash = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The content hash of the most recent send of <paramref name="type"/> to the user whose key
    /// starts with <paramref name="keyPrefix"/>, or null when there is none.
    /// </summary>
    Task<string?> GetLastContentHashAsync(
        Guid userId,
        MessageType type,
        string keyPrefix,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// When <paramref name="type"/> was last sent to the user under a key that starts with
    /// <paramref name="keyPrefix"/>, or null when there is no record of it.
    /// </summary>
    /// <remarks>
    /// A send is recorded whichever channels delivered it, unlike a user's in-app notifications.
    /// Records older than <c>NotificationSettings.RetentionDays</c> are deleted, so null also means
    /// "not within that time".
    /// </remarks>
    Task<DateTime?> GetLastSentAtAsync(
        Guid userId,
        MessageType type,
        string keyPrefix,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes records sent before <paramref name="cutoffUtc"/>.
    /// </summary>
    Task<int> CleanupAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default);
}
