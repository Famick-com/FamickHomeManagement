using Famick.HomeManagement.Messaging.DTOs;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Core.Validators.Calendar;
using Famick.HomeManagement.Messaging.Interfaces;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// Evaluates upcoming calendar events and produces reminder notifications
/// for "Involved" members within the event's reminder window.
/// Runs on a 5-minute polling interval (separate from the daily notification service).
/// It returns every reminder whose window is open; the job sends each one once by claiming its
/// <see cref="NotificationItem.DedupeKey"/> in the send ledger.
/// </summary>
public class CalendarEventEvaluator : INotificationEvaluator
{
    private readonly HomeManagementDbContext _db;
    private readonly ILogger<CalendarEventEvaluator> _logger;
    private readonly TimeProvider _time;

    public MessageType Type => MessageType.CalendarReminder;

    public NotificationCadence Cadence => NotificationCadence.Polling;

    public CalendarEventEvaluator(
        HomeManagementDbContext db,
        ILogger<CalendarEventEvaluator> logger)
        : this(db, logger, TimeProvider.System)
    {
    }

    public CalendarEventEvaluator(
        HomeManagementDbContext db,
        ILogger<CalendarEventEvaluator> logger,
        TimeProvider time)
    {
        _db = db;
        _logger = logger;
        _time = time;
    }

    public async Task<IReadOnlyList<NotificationItem>> EvaluateAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var notifications = new List<NotificationItem>();

        // Resolve tenant time zone for display
        var tenant = await _db.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId, cancellationToken);
        var timeZone = HouseholdTimeZone.Resolve(tenant?.TimeZoneId);

        // Get all events with reminders that have "Involved" members
        var events = await _db.CalendarEvents
            .Include(e => e.Members)
            .Include(e => e.Exceptions)
            .Where(e => e.TenantId == tenantId)
            .Where(e => e.ReminderMinutesBefore.HasValue && e.ReminderMinutesBefore.Value > 0)
            .Where(e => e.Members.Any(m => m.ParticipationType == ParticipationType.Involved))
            .Where(e =>
                // Non-recurring: event hasn't ended yet
                (string.IsNullOrEmpty(e.RecurrenceRule) && e.EndTimeUtc > now) ||
                // Recurring: series hasn't ended
                (!string.IsNullOrEmpty(e.RecurrenceRule) &&
                 (!e.RecurrenceEndDate.HasValue || e.RecurrenceEndDate.Value > now)))
            .ToListAsync(cancellationToken);

        foreach (var evt in events)
        {
            var reminderMinutes = evt.ReminderMinutesBefore!.Value;
            var involvedMembers = evt.Members
                .Where(m => m.ParticipationType == ParticipationType.Involved)
                .ToList();

            if (string.IsNullOrEmpty(evt.RecurrenceRule))
            {
                // Non-recurring event
                var reminderTime = evt.StartTimeUtc.AddMinutes(-reminderMinutes);

                if (now >= reminderTime && now < evt.StartTimeUtc)
                {
                    var deepLink = $"/calendar/events/{evt.Id}";
                    var dedupeKey = CalendarReminderKeys.Event(evt.Id, evt.StartTimeUtc);

                    foreach (var member in involvedMembers)
                    {
                        notifications.Add(BuildReminderNotification(
                            member.UserId, evt.Title, evt.StartTimeUtc, deepLink, dedupeKey, timeZone));
                    }
                }
            }
            else
            {
                // Recurring event - find the next occurrence within reminder window
                var lookAheadEnd = now.AddMinutes(reminderMinutes + 5);

                foreach (var occStart in RecurrenceExpander.OccurrenceStarts(
                             evt, now.AddMinutes(-reminderMinutes), lookAheadEnd, _logger, timeZone))
                {
                    var exception = RecurrenceExpander.FindException(evt.Exceptions, occStart);
                    if (exception is { IsDeleted: true })
                        continue;

                    var actualStart = occStart;
                    if (exception != null && exception.OverrideStartTimeUtc.HasValue)
                        actualStart = exception.OverrideStartTimeUtc.Value;

                    var reminderTime = actualStart.AddMinutes(-reminderMinutes);

                    if (now >= reminderTime && now < actualStart)
                    {
                        var title = exception?.OverrideTitle ?? evt.Title;
                        var deepLink = $"/calendar/events/{evt.Id}?date={occStart:yyyy-MM-ddTHH:mm:ssZ}";
                        var dedupeKey = CalendarReminderKeys.Occurrence(evt.Id, occStart, actualStart);

                        foreach (var member in involvedMembers)
                        {
                            notifications.Add(BuildReminderNotification(
                                member.UserId, title, actualStart, deepLink, dedupeKey, timeZone));
                        }
                    }
                }
            }
        }

        notifications.AddRange(await EvaluateSubscribedCalendarsAsync(tenantId, now, timeZone, cancellationToken));

        _logger.LogDebug("Calendar reminder evaluator produced {Count} notification(s) for tenant {TenantId}",
            notifications.Count, tenantId);

        return notifications;
    }

    /// <summary>
    /// Reminders for subscribed calendars that have them turned on. They go to the subscription's
    /// owner only, since it is their calendar, and skip all-day events.
    /// </summary>
    private async Task<List<NotificationItem>> EvaluateSubscribedCalendarsAsync(
        Guid tenantId, DateTime now, TimeZoneInfo timeZone, CancellationToken cancellationToken)
    {
        var latestStart = now.AddMinutes(CreateExternalCalendarSubscriptionRequestValidator.MaxReminderMinutes);
        var candidates = await _db.ExternalCalendarEvents
            .AsNoTracking()
            .Where(e => e.Subscription!.TenantId == tenantId
                && e.Subscription.IsActive
                && e.Subscription.ReminderMinutesBefore > 0)
            .Where(e => !e.IsAllDay && e.StartTimeUtc > now && e.StartTimeUtc <= latestStart)
            .Select(e => new
            {
                e.Id,
                e.SubscriptionId,
                e.Title,
                e.StartTimeUtc,
                OwnerId = e.Subscription!.UserId,
                ReminderMinutes = e.Subscription.ReminderMinutesBefore!.Value
            })
            .ToListAsync(cancellationToken);

        return candidates
            .Where(e => now >= e.StartTimeUtc.AddMinutes(-e.ReminderMinutes))
            .Select(e => BuildReminderNotification(
                e.OwnerId, e.Title, e.StartTimeUtc, "/calendar",
                CalendarReminderKeys.External(e.SubscriptionId, e.Id, e.StartTimeUtc), timeZone))
            .ToList();
    }

    private static NotificationItem BuildReminderNotification(
        Guid userId, string title, DateTime startTimeUtc, string deepLink, string dedupeKey, TimeZoneInfo timeZone)
    {
        var localStart = TimeZoneInfo.ConvertTimeFromUtc(startTimeUtc, timeZone);
        var timeStr = localStart.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        var dateStr = localStart.ToString("dddd, MMMM d", System.Globalization.CultureInfo.InvariantCulture);
        var zoneStr = FormatTimeZoneLabel(localStart, timeZone);

        return new NotificationItem(
            userId,
            MessageType.CalendarReminder,
            $"Upcoming: {title}",
            $"Starts at {timeStr} {zoneStr} on {dateStr}",
            deepLink,
            new CalendarReminderData
            {
                EventTitle = title,
                StartTime = timeStr,
                StartDate = dateStr,
                TimeZoneLabel = zoneStr,
                DeepLinkUrl = deepLink
            }
        )
        {
            DedupeKey = dedupeKey
        };
    }

    /// <summary>
    /// A short label naming the zone a reminder time is stated in, e.g. "EDT".
    /// </summary>
    /// <remarks>
    /// A bare "starts at 6:00 PM" is only unambiguous for someone sitting in the household's
    /// zone. The names come from the platform's time zone data and are not guaranteed to be
    /// multi-word English, so anything that does not reduce to initials cleanly falls back to
    /// the UTC offset, which is unambiguous even if it reads less naturally.
    /// </remarks>
    private static string FormatTimeZoneLabel(DateTime localStart, TimeZoneInfo timeZone)
    {
        var name = timeZone.IsDaylightSavingTime(localStart)
            ? timeZone.DaylightName
            : timeZone.StandardName;

        var words = (name ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2 && words.All(w => char.IsUpper(w[0])))
            return string.Concat(words.Select(w => w[0]));

        var offset = timeZone.GetUtcOffset(localStart);
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return $"UTC{sign}{Math.Abs(offset.Hours):D2}:{Math.Abs(offset.Minutes):D2}";
    }
}
