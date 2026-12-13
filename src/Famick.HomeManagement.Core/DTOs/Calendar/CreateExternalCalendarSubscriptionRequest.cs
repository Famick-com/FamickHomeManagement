namespace Famick.HomeManagement.Core.DTOs.Calendar;

/// <summary>
/// Request to create a new external calendar subscription.
/// </summary>
public class CreateExternalCalendarSubscriptionRequest
{
    public string Name { get; set; } = string.Empty;
    public string IcsUrl { get; set; } = string.Empty;
    public string? Color { get; set; }
    public int SyncIntervalMinutes { get; set; } = 60;

    /// <summary>Minutes before each timed event to remind the owner; null or 0 for no reminders.</summary>
    public int? ReminderMinutesBefore { get; set; }
}
