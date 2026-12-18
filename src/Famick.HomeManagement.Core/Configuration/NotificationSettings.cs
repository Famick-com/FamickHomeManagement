namespace Famick.HomeManagement.Core.Configuration;

/// <summary>
/// Configuration settings for the notification system
/// </summary>
public class NotificationSettings
{
    /// <summary>
    /// Configuration section name
    /// </summary>
    public const string SectionName = "NotificationSettings";

    /// <summary>
    /// Default number of days before BestBeforeDate that stock counts as due soon, for the expiry
    /// summary and the stock overview alike. Can be overridden per-product via
    /// Product.ExpiryWarningDays. See <see cref="Helpers.ExpiryWarning"/>.
    /// </summary>
    public int DefaultExpiryWarningDays { get; set; } = Helpers.ExpiryWarning.DefaultDays;

    /// <summary>
    /// Household-local hour (0-23) at which the daily summary is sent and the phone schedules
    /// its morning reminders. The daily job runs hourly and acts for each household only when
    /// it is this hour there.
    /// </summary>
    public int DailyLocalHour { get; set; } = 8;

    /// <summary>
    /// Number of days to retain notifications before automatic cleanup.
    /// </summary>
    public int RetentionDays { get; set; } = 30;
}
