namespace Famick.HomeManagement.Core.Scheduling;

/// <summary>
/// The dates an all-day event covers in a time zone. An all-day event is a set of dates, not an
/// instant, and its stored times depend on where it came from.
/// </summary>
/// <remarks>
/// <para>
/// One from a subscribed calendar is a DATE value, which the import always stores at UTC midnight of
/// that date, series occurrences included. So its UTC date is its date wherever it's seen (in the US,
/// UTC midnight is the evening before), and it lasts as many days as its length rounds to.
/// </para>
/// <para>
/// One made in Famick runs from local midnight of its first day to the midnight after its last,
/// where it was made. Seen from another zone those midnights are a few hours off, so a start or
/// end within <see cref="MidnightTolerance"/> of a local midnight is taken as that midnight. One
/// saved with a time left over (an afternoon start) is further from midnight than that, and is on
/// the local date it starts, its last day the date it ends. A series' occurrences keep the first
/// one's length, which a clock change can stretch by an hour, so they last the days that length
/// rounds to.
/// </para>
/// </remarks>
public static class AllDaySpan
{
    /// <summary>How far from a local midnight a household event's start or end can be and still be that midnight.</summary>
    public static readonly TimeSpan MidnightTolerance = TimeSpan.FromHours(4);

    /// <summary>The first and last dates the event covers in <paramref name="zone"/>.</summary>
    public static (DateOnly First, DateOnly Last) Of(
        DateTime startUtc, DateTime endUtc, bool isExternal, bool isRecurring, TimeZoneInfo zone)
    {
        var first = FirstDate(startUtc, isExternal, zone);
        if (isExternal || isRecurring)
        {
            var days = Math.Max(1, (int)Math.Round((AsUtc(endUtc) - AsUtc(startUtc)).TotalDays));
            return (first, first.AddDays(days - 1));
        }

        var end = Local(endUtc, zone);
        var dayAfter = IsNearMidnight(end) ? NearestMidnight(end) : DateOnly.FromDateTime(end).AddDays(1);
        var last = dayAfter.AddDays(-1);
        return (first, last < first ? first : last);
    }

    /// <summary>The date the event starts on in <paramref name="zone"/>.</summary>
    public static DateOnly FirstDate(DateTime startUtc, bool isExternal, TimeZoneInfo zone)
    {
        if (isExternal)
            return DateOnly.FromDateTime(AsUtc(startUtc));

        var start = Local(startUtc, zone);
        return IsNearMidnight(start) ? NearestMidnight(start) : DateOnly.FromDateTime(start);
    }

    private static bool IsNearMidnight(DateTime local) =>
        local.TimeOfDay <= MidnightTolerance || local.TimeOfDay >= TimeSpan.FromDays(1) - MidnightTolerance;

    private static DateOnly NearestMidnight(DateTime local) => DateOnly.FromDateTime(local.AddHours(12));

    private static DateTime Local(DateTime utc, TimeZoneInfo zone) => TimeZoneInfo.ConvertTimeFromUtc(AsUtc(utc), zone);

    // Read back without a kind, the value is still UTC; one read as local is converted back.
    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
