using Famick.HomeManagement.Core.Validators.Calendar;
using Famick.HomeManagement.Domain.Entities;
using Ical.Net;
using Ical.Net.DataTypes;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// The one place a stored RRULE is parsed and expanded (issue #120). A rule outside
/// <see cref="RecurrenceRuleCheck"/>, or one Ical.Net cannot read, is logged and skipped
/// so it cannot break the rest of the household's calendar, feed or reminders, and no
/// event expands past <see cref="CalendarLimits.MaxOccurrencesPerEvent"/>.
/// </summary>
/// <remarks>
/// A series is expanded in the household's time zone, so a 6pm practice stays at 6pm when
/// the clocks change. Expanded in UTC it kept its UTC time instead and moved by an hour.
/// Exceptions saved before that change carry the UTC-expanded start;
/// <see cref="FindException"/> still finds them.
/// </remarks>
public static class RecurrenceExpander
{
    /// <summary>
    /// The event's rule as a pattern, or null (logged) when it is refused or malformed.
    /// </summary>
    public static RecurrencePattern? TryParse(CalendarEvent evt, ILogger logger)
    {
        var problem = RecurrenceRuleCheck.Problem(evt.RecurrenceRule!);
        if (problem == null)
        {
            try
            {
                return new RecurrencePattern(evt.RecurrenceRule!);
            }
            catch (Exception ex)
            {
                problem = ex.Message;
            }
        }

        logger.LogWarning("Skipping recurrence of calendar event {EventId}: {Problem}", evt.Id, problem);
        return null;
    }

    /// <summary>
    /// How far a stored exception may sit from the occurrence it belongs to: the largest
    /// daylight-saving shift. Series are at most daily, so no two occurrences are this close.
    /// </summary>
    public static readonly TimeSpan ExceptionTolerance = TimeSpan.FromHours(1);

    /// <summary>
    /// UTC start times of the event's occurrences from <paramref name="from"/> until
    /// <paramref name="before"/>, ending at its RecurrenceEndDate. Occurrences keep the
    /// series' wall-clock time in <paramref name="timeZone"/> (UTC when null). Empty when the
    /// rule is skipped; cut at <see cref="CalendarLimits.MaxOccurrencesPerEvent"/>.
    /// </summary>
    public static List<DateTime> OccurrenceStarts(
        CalendarEvent evt, DateTime from, DateTime before, ILogger logger, TimeZoneInfo? timeZone = null)
    {
        var pattern = TryParse(evt, logger);
        if (pattern == null)
            return [];

        var icalEvent = new Ical.Net.CalendarComponents.CalendarEvent
        {
            DtStart = InZone(evt.StartTimeUtc, timeZone),
            DtEnd = InZone(evt.EndTimeUtc, timeZone)
        };
        icalEvent.RecurrenceRules.Add(pattern);
        new Calendar().Events.Add(icalEvent);

        var starts = new List<DateTime>();
        try
        {
            foreach (var occurrence in icalEvent.GetOccurrences(new CalDateTime(from, "UTC"))
                         .TakeWhileBefore(new CalDateTime(before, "UTC")))
            {
                var start = occurrence.Period.StartTime.AsUtc;
                if (evt.RecurrenceEndDate.HasValue && start > evt.RecurrenceEndDate.Value)
                    break;

                if (starts.Count == CalendarLimits.MaxOccurrencesPerEvent)
                {
                    logger.LogWarning("Calendar event {EventId} has more than {Max} occurrences in range; cut there",
                        evt.Id, CalendarLimits.MaxOccurrencesPerEvent);
                    break;
                }

                starts.Add(start);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Skipping recurrence of calendar event {EventId}: expansion failed", evt.Id);
            return [];
        }

        return starts;
    }

    /// <summary>
    /// The exception saved for the occurrence starting at <paramref name="occurrenceStartUtc"/>:
    /// one saved at exactly that start, or else one within an hour of it, which is where an
    /// exception saved while series were expanded in UTC sits on the far side of a clock change.
    /// </summary>
    public static CalendarEventException? FindException(
        IEnumerable<CalendarEventException> exceptions, DateTime occurrenceStartUtc)
    {
        CalendarEventException? nearest = null;
        var nearestGap = TimeSpan.MaxValue;
        foreach (var exception in exceptions)
        {
            var gap = (exception.OriginalStartTimeUtc - occurrenceStartUtc).Duration();
            if (gap == TimeSpan.Zero)
                return exception;
            if (gap <= ExceptionTolerance && gap < nearestGap)
                (nearest, nearestGap) = (exception, gap);
        }

        return nearest;
    }

    /// <summary>
    /// The household's time zone, or UTC when it isn't set or the system doesn't know it.
    /// </summary>
    public static TimeZoneInfo ResolveTimeZone(string? timeZoneId)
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
    /// An instant as wall-clock time in <paramref name="timeZone"/>, which Ical.Net then
    /// repeats by local time, or as UTC.
    /// </summary>
    public static CalDateTime InZone(DateTime utc, TimeZoneInfo? timeZone)
    {
        if (timeZone == null || timeZone == TimeZoneInfo.Utc)
            return new CalDateTime(DateTime.SpecifyKind(utc, DateTimeKind.Utc), "UTC");

        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), timeZone);
        return new CalDateTime(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), timeZone.Id);
    }
}
