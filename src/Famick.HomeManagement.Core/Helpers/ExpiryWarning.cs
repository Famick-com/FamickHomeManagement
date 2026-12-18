namespace Famick.HomeManagement.Core.Helpers;

/// <summary>
/// What "due soon" means, everywhere it is shown: the stock overview and its counts, the
/// dashboard, the morning expiry summary and the phone app (#296).
/// </summary>
/// <remarks>
/// A stock entry is due soon when its best-before date is today or later and no more than its
/// product's warning days away. The warning days are the product's own
/// <c>ExpiryWarningDays</c> when set, otherwise the household-wide default,
/// <c>NotificationSettings.DefaultExpiryWarningDays</c>, which itself defaults to
/// <see cref="DefaultDays"/>. Dates are compared by day; the time of day never counts.
/// </remarks>
public static class ExpiryWarning
{
    /// <summary>The household-wide default, for products that don't set their own.</summary>
    public const int DefaultDays = 3;

    /// <summary>The warning days for a product: its own setting, else the household default.</summary>
    public static int DaysFor(int? productDays, int defaultDays) => productDays ?? defaultDays;

    /// <summary>Whether the best-before date has passed.</summary>
    public static bool IsExpired(DateTime bestBefore, DateTime today) => bestBefore.Date < today.Date;

    /// <summary>
    /// Whether the date falls inside the warning window, expired dates included. The expiry
    /// summary lists both, so this is what it selects on.
    /// </summary>
    public static bool IsWithinWarning(DateTime bestBefore, DateTime today, int warningDays) =>
        bestBefore.Date <= today.Date.AddDays(warningDays);

    /// <summary>Whether the date is coming up within the warning window and hasn't passed yet.</summary>
    public static bool IsDueSoon(DateTime bestBefore, DateTime today, int warningDays) =>
        !IsExpired(bestBefore, today) && IsWithinWarning(bestBefore, today, warningDays);
}
