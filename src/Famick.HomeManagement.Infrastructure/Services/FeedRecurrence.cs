using System.Security.Cryptography;
using System.Text;
using Ical.Net;
using Ical.Net.DataTypes;
using Microsoft.Extensions.Logging;
using ICalEvent = Ical.Net.CalendarComponents.CalendarEvent;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// One occurrence of an event from a subscribed feed, with a key that stays the same across syncs:
/// the event's UID for a single event, or UID and original start for an occurrence of a series (a
/// moved instance keeps the key of the slot it replaces).
/// </summary>
public sealed record FeedInstance(string Key, string Title, DateTime StartTimeUtc, DateTime EndTimeUtc, bool IsAllDay);

/// <summary>
/// Turns a subscribed feed's events into occurrences: series expanded by their rules and EXDATEs,
/// moved instances (RECURRENCE-ID) in place of the slots they replace, cancelled events and
/// instances left out. A feed is untrusted, and Ical.Net walks a rule from its DTSTART
/// synchronously, beyond the reach of cancellation, so a rule is only expanded when that walk is
/// known to be short (<see cref="CanExpand"/>).
/// </summary>
public static class FeedRecurrence
{
    /// <summary>The most days back a series may start and still be expanded.</summary>
    public const int MaxRecurrenceDays = 50_000;

    /// <summary>The longest key the external_calendar_events table holds.</summary>
    private const int MaxKeyLength = 500;

    /// <param name="fromUtc">Occurrences of series start on or after this.</param>
    /// <param name="beforeUtc">Occurrences start before this.</param>
    /// <param name="maxPerSeries">The most occurrences one series contributes.</param>
    /// <param name="keepSinglesOutsideWindow">Keep single events and moved instances whatever their
    /// date (sync keeps a feed's one-off events as it always has), or only those in the window.</param>
    public static IEnumerable<FeedInstance> Expand(Calendar calendar, DateTime fromUtc, DateTime beforeUtc,
        int maxPerSeries, bool keepSinglesOutsideWindow, ILogger logger)
    {
        var from = new CalDateTime(fromUtc, "UTC");
        var before = new CalDateTime(beforeUtc, "UTC");

        // Slots a sibling component replaces or cancels, by series UID and original start.
        var replaced = calendar.Events
            .Where(e => e.RecurrenceId != null && !string.IsNullOrEmpty(e.Uid))
            .Select(e => (e.Uid!, e.RecurrenceId!.AsUtc))
            .ToHashSet();

        foreach (var icalEvent in calendar.Events)
        {
            var uid = icalEvent.Uid;
            if (string.IsNullOrEmpty(uid) || icalEvent.DtStart == null || IsCancelled(icalEvent))
                continue;

            List<FeedInstance> instances;
            try
            {
                instances = InstancesOf(icalEvent, uid, from, before, fromUtc, beforeUtc, maxPerSeries,
                    keepSinglesOutsideWindow, replaced, logger);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Skipped a feed event that would not expand");
                continue;
            }

            foreach (var instance in instances)
                yield return instance;
        }
    }

    private static List<FeedInstance> InstancesOf(ICalEvent icalEvent, string uid, CalDateTime from, CalDateTime before,
        DateTime fromUtc, DateTime beforeUtc, int maxPerSeries, bool keepSinglesOutsideWindow,
        HashSet<(string, DateTime)> replaced, ILogger logger)
    {
        var title = icalEvent.Summary ?? "(No Title)";
        var length = Length(icalEvent);

        FeedInstance One(string key, DateTime start) =>
            new(key, title, start, start + length, icalEvent.IsAllDay);

        bool InWindow(DateTime start) => keepSinglesOutsideWindow || (start >= fromUtc && start < beforeUtc);

        // A moved or changed instance of a series: its own times, under the key of its slot.
        if (icalEvent.RecurrenceId != null)
        {
            var start = icalEvent.DtStart!.AsUtc;
            return InWindow(start) ? [One(InstanceKey(uid, icalEvent.RecurrenceId.AsUtc), start)] : [];
        }

        if (icalEvent.RecurrenceRules.Count == 0)
        {
            var start = icalEvent.DtStart!.AsUtc;
            return InWindow(start) ? [One(uid, start)] : [];
        }

        if (!CanExpand(icalEvent, DateTime.UtcNow))
        {
            logger.LogDebug("Skipped a repeating feed event outside the expansion budget");
            return [];
        }

        return icalEvent.GetOccurrences(from)
            .TakeWhileBefore(before)
            .Select(o => o.Period.StartTime.AsUtc)
            .Where(start => !replaced.Contains((uid, start)))
            .Take(maxPerSeries)
            .Select(start => One(InstanceKey(uid, start), start))
            .ToList();
    }

    public static bool IsCancelled(ICalEvent icalEvent) =>
        string.Equals(icalEvent.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether expanding the event's rules is cheap enough: no rule repeats more than daily or
    /// multiplies by hour, minute or second, and the series starts within
    /// <see cref="MaxRecurrenceDays"/> of now. A single event always is.
    /// </summary>
    public static bool CanExpand(ICalEvent icalEvent, DateTime nowUtc)
    {
        if (icalEvent.RecurrenceRules.Count == 0)
            return true;

        if ((nowUtc - icalEvent.DtStart!.AsUtc).TotalDays > MaxRecurrenceDays)
            return false;

        return icalEvent.RecurrenceRules.All(rule =>
            rule.Frequency >= FrequencyType.Daily
            && rule.ByHour.Count == 0
            && rule.ByMinute.Count == 0
            && rule.BySecond.Count == 0);
    }

    /// <summary>
    /// How long one occurrence lasts: to DTEND, or for DURATION, or a day for an all-day event with
    /// neither. Never negative.
    /// </summary>
    public static TimeSpan Length(ICalEvent icalEvent)
    {
        TimeSpan length;
        if (icalEvent.DtEnd != null)
            length = icalEvent.DtEnd.AsUtc - icalEvent.DtStart!.AsUtc;
        else if (icalEvent.Duration is { } duration)
            length = duration.ToTimeSpanUnspecified();
        else
            length = icalEvent.IsAllDay ? TimeSpan.FromDays(1) : TimeSpan.Zero;
        return length < TimeSpan.Zero ? TimeSpan.Zero : length;
    }

    /// <summary>
    /// UID and original start, hashing the UID when the pair wouldn't fit the column.
    /// </summary>
    public static string InstanceKey(string uid, DateTime originalStartUtc)
    {
        var suffix = $"#{originalStartUtc:yyyyMMdd'T'HHmmss'Z'}";
        if (uid.Length + suffix.Length <= MaxKeyLength)
            return uid + suffix;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uid))) + suffix;
    }
}
