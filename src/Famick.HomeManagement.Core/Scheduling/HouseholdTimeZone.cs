namespace Famick.HomeManagement.Core.Scheduling;

/// <summary>
/// Resolves a household's stored time zone id.
/// </summary>
public static class HouseholdTimeZone
{
    /// <summary>
    /// The household's time zone, or UTC when it isn't set or the system doesn't know it.
    /// </summary>
    /// <remarks>
    /// The id comes from household settings, so it can be absent, stale, or simply wrong.
    /// <see cref="TimeZoneInfo.FindSystemTimeZoneById"/> throws on all three, and a throw while
    /// building reminders loses every reminder for the household rather than just mis-stating
    /// a time, so this falls back instead.
    /// </remarks>
    public static TimeZoneInfo Resolve(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
            return TimeZoneInfo.Utc;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    /// <summary>
    /// The UTC instant for a wall-clock time in <paramref name="timeZone"/>. A time that falls
    /// in a daylight-saving gap doesn't exist, so it moves forward to the first minute after the gap.
    /// </summary>
    /// <remarks>
    /// Minute steps rather than half hours: some gaps don't end on the half hour (Chatham's
    /// runs from 02:45 to 03:45), and a coarser step would land past the first valid time.
    /// </remarks>
    public static DateTime ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo timeZone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        while (timeZone.IsInvalidTime(local))
            local = local.AddMinutes(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, timeZone);
    }

    /// <summary>
    /// The household-local date of a UTC instant.
    /// </summary>
    public static DateOnly LocalDate(DateTime utc, TimeZoneInfo timeZone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(AsUtc(utc), timeZone));

    /// <summary>
    /// Values read back from the database come out as <see cref="DateTimeKind.Unspecified"/>
    /// on some providers; they are stored as UTC.
    /// </summary>
    internal static DateTime AsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
