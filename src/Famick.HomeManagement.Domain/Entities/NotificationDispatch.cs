using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Domain.Interfaces;

namespace Famick.HomeManagement.Domain.Entities;

/// <summary>
/// Records that a scheduled notification was sent, so the jobs that send them can tell
/// whether a send already happened regardless of which channels the user has turned on.
/// </summary>
/// <remarks>
/// One row per (user, type, <see cref="DedupeKey"/>). The row is written before the send, so
/// a send that fails partway is not retried: a missed reminder is preferred to a repeated one.
/// </remarks>
public class NotificationDispatch : BaseEntity, ITenantEntity
{
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public MessageType Type { get; set; }

    /// <summary>
    /// Identifies what was sent within the type, e.g. <c>daily:2026-12-12</c> for a daily
    /// summary or <c>cal:{eventId}:{start}</c> for a calendar reminder.
    /// </summary>
    public string DedupeKey { get; set; } = string.Empty;

    /// <summary>
    /// SHA256 hash of the content sent, used by the daily summary to skip a summary that
    /// hasn't changed since the last one.
    /// </summary>
    public string? ContentHash { get; set; }

    public DateTime SentAtUtc { get; set; }
}
