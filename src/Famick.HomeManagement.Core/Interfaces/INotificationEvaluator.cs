using Famick.HomeManagement.Domain.Enums;

namespace Famick.HomeManagement.Core.Interfaces;

/// <summary>
/// Evaluates tenant data and produces notification items for the daily background service.
/// Each notification type has its own evaluator implementation.
/// </summary>
public interface INotificationEvaluator
{
    /// <summary>
    /// The notification type this evaluator produces
    /// </summary>
    MessageType Type { get; }

    /// <summary>
    /// How often this evaluator runs. Daily evaluators run once a day at the household's local
    /// morning; polling evaluators run every few minutes from their own job.
    /// </summary>
    NotificationCadence Cadence => NotificationCadence.Daily;

    /// <summary>
    /// Evaluates a tenant's data and returns notification items to dispatch
    /// </summary>
    Task<IReadOnlyList<NotificationItem>> EvaluateAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default);
}

public enum NotificationCadence
{
    Daily,
    Polling
}

/// <summary>
/// A notification item produced by an evaluator, targeting a specific user.
/// Contains a data model for template rendering instead of pre-rendered HTML.
/// </summary>
public record NotificationItem(
    Guid UserId,
    MessageType Type,
    string Title,
    string Summary,
    string? DeepLinkUrl,
    IMessageData Data)
{
    /// <summary>
    /// Identifies this item for the send ledger, so a polling job sends it once however many runs
    /// produce it. Daily items leave it null; the daily job keys them by the household's date.
    /// </summary>
    /// <remarks>Not positional, so existing six-value deconstruction keeps compiling.</remarks>
    public string? DedupeKey { get; init; }
}
