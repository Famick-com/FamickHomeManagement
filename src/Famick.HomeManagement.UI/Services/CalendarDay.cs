using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.Scheduling;

namespace Famick.HomeManagement.UI.Services;

/// <summary>
/// The local day a calendar occurrence shows on: an all-day event's first date, as
/// <see cref="AllDaySpan"/> places it, and a timed event's local start date.
/// </summary>
public static class CalendarDay
{
    /// <summary>The day <paramref name="occurrence"/> shows on in the browser's time zone.</summary>
    public static DateTime Of(CalendarOccurrenceDto occurrence) =>
        Of(occurrence.StartTimeUtc, occurrence.IsAllDay, occurrence.IsExternal, TimeZoneInfo.Local);

    /// <summary>
    /// The day an occurrence starting at <paramref name="startTimeUtc"/> shows on in
    /// <paramref name="zone"/>; <paramref name="isExternal"/> for one from a subscribed calendar.
    /// </summary>
    public static DateTime Of(DateTime startTimeUtc, bool isAllDay, bool isExternal, TimeZoneInfo zone)
    {
        if (isAllDay)
            return AllDaySpan.FirstDate(startTimeUtc, isExternal, zone).ToDateTime(TimeOnly.MinValue);

        // Read back without a kind, the value is still UTC; one read as local is converted back.
        var utc = startTimeUtc.Kind == DateTimeKind.Local
            ? startTimeUtc.ToUniversalTime()
            : DateTime.SpecifyKind(startTimeUtc, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(utc, zone).Date;
    }
}
