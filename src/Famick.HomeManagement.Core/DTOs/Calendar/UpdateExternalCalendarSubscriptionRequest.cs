namespace Famick.HomeManagement.Core.DTOs.Calendar;

/// <summary>
/// Request to update an external calendar subscription.
/// </summary>
public class UpdateExternalCalendarSubscriptionRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Color { get; set; }
    public bool IsActive { get; set; } = true;
    public int SyncIntervalMinutes { get; set; } = 60;

    /// <summary>
    /// Minutes before each timed event to remind the owner, or 0 to turn reminders off. Null leaves
    /// the current setting alone, so a client that doesn't know the field can't switch them off.
    /// </summary>
    public int? ReminderMinutesBefore { get; set; }
}
