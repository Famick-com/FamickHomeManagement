namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// Normalizes client-supplied dates before they reach the database.
/// </summary>
public static class DateNormalization
{
    /// <summary>
    /// Normalizes a calendar date (best-before, expiry, and similar) for storage.
    /// <para>
    /// Clients pick a <em>calendar date</em>, not an instant, and should send it as that day at UTC
    /// midnight (<c>2027-03-01T00:00:00Z</c>), which reads as the same day on any server. Taking
    /// the date part and stamping it UTC keeps that day, as it does for a date sent with no time
    /// zone, and matches the <c>DateTime.UtcNow.Date.AddDays(...)</c> convention already used for
    /// dates derived on the server. Npgsql rejects any non-UTC <c>DateTime</c> written to
    /// <c>timestamp with time zone</c>, which surfaces as a <c>DbUpdateException</c> at save time
    /// rather than anywhere near the cause.
    /// </para>
    /// <para>
    /// This deliberately does <b>not</b> call <c>ToUniversalTime()</c>, which would move a date
    /// with no time zone by the server's offset. A date sent with a local offset
    /// (<c>2027-03-01T00:00:00+10:00</c>, as earlier mobile releases did) has already been
    /// converted to the server's time zone by the time it gets here, so from a client east of
    /// the server its date part is the day before the one picked. Nothing here can recover it.
    /// </para>
    /// </summary>
    public static DateTime? ToUtcCalendarDate(DateTime? value)
        => value.HasValue ? DateTime.SpecifyKind(value.Value.Date, DateTimeKind.Utc) : null;
}
