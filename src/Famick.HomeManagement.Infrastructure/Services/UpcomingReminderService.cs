using System.Security.Cryptography;
using System.Text;
using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.DTOs.Notifications;
using Famick.HomeManagement.Core.Helpers;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Core.Validators.Calendar;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// Builds the "upcoming reminders" feed consumed by the mobile app's offline notification engine
/// (self-hosted mode). Projects domain state forward in time, giving each reminder an explicit
/// <c>FireAtUtc</c> so the device can schedule a local OS notification that fires without network.
///
/// The per-category query predicates deliberately MIRROR the existing daily-run evaluators
/// (<see cref="CalendarEventEvaluator"/>, <see cref="ExpiryEvaluator"/>, <see cref="LowStockEvaluator"/>,
/// <see cref="TaskSummaryEvaluator"/>) so cloud push and self-hosted local reminders stay consistent.
/// They are copied (not refactored out of the evaluators) so changing this feed never risks altering
/// the live cloud digest behaviour. Chore due dates are the exception: both sides take them from
/// <see cref="ChoreSchedule"/>, the same calculation the chore list uses.
/// </summary>
public class UpcomingReminderService : IUpcomingReminderService
{
    private readonly HomeManagementDbContext _db;
    private readonly NotificationSettings _settings;
    private readonly ILogger<UpcomingReminderService> _logger;
    private readonly TimeProvider _time;

    public UpcomingReminderService(
        HomeManagementDbContext db,
        IOptions<NotificationSettings> settings,
        ILogger<UpcomingReminderService> logger)
        : this(db, settings, logger, TimeProvider.System)
    {
    }

    public UpcomingReminderService(
        HomeManagementDbContext db,
        IOptions<NotificationSettings> settings,
        ILogger<UpcomingReminderService> logger,
        TimeProvider time)
    {
        _db = db;
        _settings = settings.Value;
        _logger = logger;
        _time = time;
    }

    public async Task<IReadOnlyList<UpcomingReminderDto>> GetUpcomingAsync(
        Guid tenantId,
        Guid userId,
        int days,
        CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var windowEnd = now.AddDays(days);

        var tenant = await _db.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId, cancellationToken);
        var timeZone = HouseholdTimeZone.Resolve(tenant?.TimeZoneId);

        // Per-type push preference for this user (default enabled when no row — matches MessageService).
        var disabledTypes = await _db.NotificationPreferences
            .AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.UserId == userId && !p.PushEnabled)
            .Select(p => p.MessageType)
            .ToListAsync(cancellationToken);
        var disabled = disabledTypes.ToHashSet();

        var reminders = new List<UpcomingReminderDto>();

        if (!disabled.Contains(MessageType.CalendarReminder))
        {
            reminders.AddRange(await BuildCalendarRemindersAsync(tenantId, userId, now, windowEnd, timeZone, cancellationToken));
            reminders.AddRange(await BuildSubscribedCalendarRemindersAsync(tenantId, userId, now, windowEnd, timeZone, cancellationToken));
        }

        if (!disabled.Contains(MessageType.Expiry))
            reminders.AddRange(await BuildExpiryRemindersAsync(tenantId, now, windowEnd, timeZone, cancellationToken));

        if (!disabled.Contains(MessageType.LowStock))
            reminders.AddRange(BuildLowStockDigest(await CountLowStockAsync(tenantId, cancellationToken), now, timeZone));

        // Chore due dates feed both the task digest (its overdue count) and the chore reminders.
        var wantsTasks = !disabled.Contains(MessageType.TaskSummary);
        var wantsChores = !disabled.Contains(MessageType.ChoreDue);
        var choreDues = wantsTasks || wantsChores
            ? await LoadChoreDuesAsync(tenantId, now, timeZone, cancellationToken)
            : [];

        if (wantsTasks)
            reminders.AddRange(await BuildTaskRemindersAsync(tenantId, choreDues, now, windowEnd, timeZone, cancellationToken));

        if (wantsChores)
        {
            var activeUserIds = (await _db.Users
                .AsNoTracking()
                .Where(u => u.TenantId == tenantId && u.IsActive)
                .Select(u => u.Id)
                .ToListAsync(cancellationToken)).ToHashSet();
            reminders.AddRange(BuildChoreReminders(
                choreDues, userId, activeUserIds, now, windowEnd, _settings.DailyLocalHour, timeZone));
        }

        // Only future reminders, ordered by fire time. (Individual builders already window-filter,
        // but this is the single authoritative guard.)
        var result = reminders
            .Where(r => r.FireAtUtc > now && r.FireAtUtc <= windowEnd)
            .OrderBy(r => r.FireAtUtc)
            .ToList();

        _logger.LogDebug(
            "Upcoming reminder feed produced {Count} item(s) for user {UserId} over {Days} day(s)",
            result.Count, userId, days);

        return result;
    }

    // ---- Calendar reminders (precise-time) --------------------------------------------------

    private async Task<List<UpcomingReminderDto>> BuildCalendarRemindersAsync(
        Guid tenantId, Guid userId, DateTime now, DateTime windowEnd, TimeZoneInfo timeZone,
        CancellationToken ct)
    {
        var result = new List<UpcomingReminderDto>();

        // Same predicate as CalendarEventEvaluator, but scoped to events where THIS user is Involved.
        var events = await _db.CalendarEvents
            .Include(e => e.Members)
            .Include(e => e.Exceptions)
            .Where(e => e.TenantId == tenantId)
            .Where(e => e.ReminderMinutesBefore.HasValue && e.ReminderMinutesBefore.Value > 0)
            .Where(e => e.Members.Any(m => m.UserId == userId && m.ParticipationType == ParticipationType.Involved))
            .Where(e =>
                (string.IsNullOrEmpty(e.RecurrenceRule) && e.EndTimeUtc > now) ||
                (!string.IsNullOrEmpty(e.RecurrenceRule) &&
                 (!e.RecurrenceEndDate.HasValue || e.RecurrenceEndDate.Value > now)))
            .ToListAsync(ct);

        foreach (var evt in events)
        {
            var reminderMinutes = evt.ReminderMinutesBefore!.Value;

            if (string.IsNullOrEmpty(evt.RecurrenceRule))
            {
                var fireAt = evt.StartTimeUtc.AddMinutes(-reminderMinutes);
                if (fireAt > now && fireAt <= windowEnd && evt.StartTimeUtc > now)
                {
                    var deepLink = $"/calendar/events/{evt.Id}";
                    var key = CalendarReminderKeys.Event(evt.Id, evt.StartTimeUtc);
                    result.Add(BuildCalendarReminder(key, evt.Title, evt.StartTimeUtc, fireAt, deepLink, evt.IsAllDay, timeZone));
                }
                continue;
            }

            // Recurring — expand occurrences across the whole prefetch window (same Ical.Net usage as
            // CalendarEventEvaluator, but looking ahead `windowEnd` rather than one reminder interval).
            foreach (var occStart in RecurrenceExpander.OccurrenceStarts(evt, now, windowEnd, _logger, timeZone))
            {
                var exception = RecurrenceExpander.FindException(evt.Exceptions, occStart);
                if (exception is { IsDeleted: true })
                    continue;

                var actualStart = occStart;
                if (exception != null && exception.OverrideStartTimeUtc.HasValue)
                    actualStart = exception.OverrideStartTimeUtc.Value;

                var fireAt = actualStart.AddMinutes(-reminderMinutes);
                if (fireAt <= now || fireAt > windowEnd || actualStart <= now)
                    continue;

                var title = exception?.OverrideTitle ?? evt.Title;
                var deepLink = $"/calendar/events/{evt.Id}?date={occStart:yyyy-MM-ddTHH:mm:ssZ}";
                var key = CalendarReminderKeys.Occurrence(evt.Id, occStart, actualStart);
                result.Add(BuildCalendarReminder(key, title, actualStart, fireAt, deepLink, evt.IsAllDay, timeZone));
            }
        }

        return result;
    }

    /// <summary>
    /// The user's own subscribed calendars that have reminders on. Same keys as
    /// <see cref="CalendarEventEvaluator"/>; all-day events are skipped.
    /// </summary>
    private async Task<List<UpcomingReminderDto>> BuildSubscribedCalendarRemindersAsync(
        Guid tenantId, Guid userId, DateTime now, DateTime windowEnd, TimeZoneInfo timeZone,
        CancellationToken ct)
    {
        var latestStart = windowEnd.AddMinutes(CreateExternalCalendarSubscriptionRequestValidator.MaxReminderMinutes);
        var events = await _db.ExternalCalendarEvents
            .AsNoTracking()
            .Where(e => e.Subscription!.TenantId == tenantId
                && e.Subscription.UserId == userId
                && e.Subscription.IsActive
                && e.Subscription.ReminderMinutesBefore > 0)
            .Where(e => !e.IsAllDay && e.StartTimeUtc > now && e.StartTimeUtc <= latestStart)
            .Select(e => new
            {
                e.Id,
                e.SubscriptionId,
                e.Title,
                e.StartTimeUtc,
                ReminderMinutes = e.Subscription!.ReminderMinutesBefore!.Value
            })
            .ToListAsync(ct);

        return events
            .Select(e => (Event: e, FireAt: e.StartTimeUtc.AddMinutes(-e.ReminderMinutes)))
            .Where(x => x.FireAt > now && x.FireAt <= windowEnd)
            .Select(x => BuildCalendarReminder(
                CalendarReminderKeys.External(x.Event.SubscriptionId, x.Event.Id, x.Event.StartTimeUtc),
                x.Event.Title, x.Event.StartTimeUtc, x.FireAt, "/calendar", isAllDay: false, timeZone))
            .ToList();
    }

    private UpcomingReminderDto BuildCalendarReminder(
        string key, string title, DateTime startTimeUtc, DateTime fireAtUtc, string deepLink, bool isAllDay,
        TimeZoneInfo tz)
    {
        var localStart = TimeZoneInfo.ConvertTimeFromUtc(startTimeUtc, tz);
        var body = $"Starts at {localStart:h:mm tt} on {localStart:yyyy-MM-dd}";
        var displayTitle = $"Upcoming: {title}";
        // An all-day event has no start time to be late for.
        var timeSensitive = !isAllDay;
        return new UpcomingReminderDto(
            key, MessageType.CalendarReminder, fireAtUtc, displayTitle, body, deepLink,
            ComputeHash(MessageType.CalendarReminder, fireAtUtc, displayTitle, body, deepLink, timeSensitive))
        {
            TimeSensitive = timeSensitive
        };
    }

    // ---- Expiry (single daily digest) -------------------------------------------------------

    private async Task<List<UpcomingReminderDto>> BuildExpiryRemindersAsync(
        Guid tenantId, DateTime now, DateTime windowEnd, TimeZoneInfo timeZone, CancellationToken ct)
    {
        // The digest fires at the next morning hour, so it describes the household's date then:
        // the same date ExpiryEvaluator uses when the summary email goes out at that hour.
        var fireAt = NextLocalHourUtc(now, _settings.DailyLocalHour, timeZone);
        if (fireAt > windowEnd)
            return new List<UpcomingReminderDto>();
        var today = HouseholdTimeZone.LocalDate(fireAt, timeZone).ToDateTime(TimeOnly.MinValue);
        var defaultWarningDays = _settings.DefaultExpiryWarningDays;

        // Same base query as ExpiryEvaluator.
        var entries = await _db.Stock
            .Include(s => s.Product)
            .Where(s => s.TenantId == tenantId
                && s.Product != null
                && s.Product.IsActive
                && s.BestBeforeDate != null
                && s.Amount > 0)
            .ToListAsync(ct);

        // Items within their (per-product) expiry warning window, exactly as ExpiryEvaluator computes it.
        var expiring = entries.Where(s =>
        {
            var warningDays = ExpiryWarning.DaysFor(s.Product!.ExpiryWarningDays, defaultWarningDays);
            return ExpiryWarning.IsWithinWarning(s.BestBeforeDate!.Value, today, warningDays);
        }).ToList();

        if (expiring.Count == 0)
            return new List<UpcomingReminderDto>();

        var expiredCount = expiring.Count(s => s.BestBeforeDate!.Value.Date < today);
        var expiringSoonCount = expiring.Count - expiredCount;

        // One aggregate digest per day (mirrors ExpiryEvaluator's title/summary), refreshed on each prefetch.
        var title = $"{expiring.Count} item(s) expiring soon";
        var parts = new List<string>();
        if (expiredCount > 0) parts.Add($"{expiredCount} expired");
        if (expiringSoonCount > 0) parts.Add($"{expiringSoonCount} expiring soon");
        var body = string.Join("; ", parts);
        var deepLink = "/stock";
        var key = $"exp:{TimeZoneInfo.ConvertTimeFromUtc(fireAt, timeZone):yyyy-MM-dd}";

        return new List<UpcomingReminderDto>
        {
            new(key, MessageType.Expiry, fireAt, title, body, deepLink,
                ComputeHash(MessageType.Expiry, fireAt, title, body, deepLink))
        };
    }

    // ---- Low stock (single digest) ----------------------------------------------------------

    private async Task<int> CountLowStockAsync(Guid tenantId, CancellationToken ct)
    {
        // Same query as LowStockEvaluator, reduced to a count.
        var lowStock = await _db.Products
            .Where(p => p.TenantId == tenantId && p.IsActive && p.MinStockAmount > 0)
            .Select(p => new
            {
                CurrentStock = _db.Stock
                    .Where(s => s.ProductId == p.Id && s.Amount > 0)
                    .Sum(s => (decimal?)s.Amount) ?? 0m,
                p.MinStockAmount
            })
            .Where(p => p.CurrentStock < p.MinStockAmount)
            .CountAsync(ct);
        return lowStock;
    }

    private List<UpcomingReminderDto> BuildLowStockDigest(int lowStockCount, DateTime now, TimeZoneInfo timeZone)
    {
        if (lowStockCount == 0)
            return new List<UpcomingReminderDto>();

        var fireAt = NextLocalHourUtc(now, _settings.DailyLocalHour, timeZone);
        var title = $"{lowStockCount} item(s) low on stock";
        var body = $"{lowStockCount} below minimum stock";
        var deepLink = "/stock";
        // Key is date-stamped so a new digest is scheduled per day; content hash catches count changes.
        var key = $"low:{TimeZoneInfo.ConvertTimeFromUtc(fireAt, timeZone):yyyy-MM-dd}";
        return new List<UpcomingReminderDto>
        {
            new(key, MessageType.LowStock, fireAt, title, body, deepLink,
                ComputeHash(MessageType.LowStock, fireAt, title, body, deepLink))
        };
    }

    // ---- Tasks & maintenance (digest + date-anchored due items) -----------------------------

    private async Task<List<(Chore Chore, ChoreDue Due)>> LoadChoreDuesAsync(
        Guid tenantId, DateTime now, TimeZoneInfo timeZone, CancellationToken ct)
    {
        var chores = await _db.Chores
            .Include(c => c.LogEntries)
            .Where(c => c.TenantId == tenantId)
            .ToListAsync(ct);

        return chores
            .Select(c => (Chore: c, Due: ChoreSchedule.Next(
                ChoreScheduleInput.From(c),
                ChoreSchedule.LastOccurrenceUtc(c.LogEntries),
                now,
                timeZone)))
            .Where(x => x.Due is not null)
            .Select(x => (x.Chore, Due: x.Due!))
            .ToList();
    }

    private async Task<List<UpcomingReminderDto>> BuildTaskRemindersAsync(
        Guid tenantId, List<(Chore Chore, ChoreDue Due)> choreDues, DateTime now, DateTime windowEnd,
        TimeZoneInfo timeZone, CancellationToken ct)
    {
        var result = new List<UpcomingReminderDto>();
        var today = now.Date;

        // --- Current-state digest (mirrors TaskSummaryEvaluator counts) ---
        var incompleteTodos = await _db.TodoItems
            .Where(t => t.TenantId == tenantId && !t.IsCompleted)
            .CountAsync(ct);

        var overdueChoreCount = choreDues.Count(x => x.Due.IsOverdue(now));

        var overdueMaintenanceCount = await _db.EquipmentMaintenanceSchedules
            .Where(s => s.TenantId == tenantId && s.IsActive && s.NextDueDate != null && s.NextDueDate <= today)
            .CountAsync(ct);

        var totalTasks = incompleteTodos + overdueChoreCount + overdueMaintenanceCount;
        if (totalTasks > 0)
        {
            var parts = new List<string>();
            if (incompleteTodos > 0) parts.Add($"{incompleteTodos} todo(s)");
            if (overdueChoreCount > 0) parts.Add($"{overdueChoreCount} overdue chore(s)");
            if (overdueMaintenanceCount > 0) parts.Add($"{overdueMaintenanceCount} maintenance item(s) due");

            var fireAt = NextLocalHourUtc(now, _settings.DailyLocalHour, timeZone);
            var title = $"You have {totalTasks} pending task(s)";
            var body = string.Join(", ", parts);
            var deepLink = "/todos";
            var key = $"task:{TimeZoneInfo.ConvertTimeFromUtc(fireAt, timeZone):yyyy-MM-dd}";
            result.Add(new UpcomingReminderDto(
                key, MessageType.TaskSummary, fireAt, title, body, deepLink,
                ComputeHash(MessageType.TaskSummary, fireAt, title, body, deepLink)));
        }

        // --- Date-anchored future equipment maintenance ---
        var upcomingMaintenance = await _db.EquipmentMaintenanceSchedules
            .Include(s => s.Equipment)
            .Where(s => s.TenantId == tenantId && s.IsActive && s.NextDueDate != null && s.NextDueDate > today)
            .ToListAsync(ct);

        foreach (var m in upcomingMaintenance)
        {
            var dueDate = m.NextDueDate!.Value.Date;
            var fireAt = LocalDateAtHourUtc(dueDate, _settings.DailyLocalHour, timeZone);
            if (fireAt <= now || fireAt > windowEnd) continue;

            var title = $"Maintenance due: {m.Equipment.Name} \u2014 {m.Name}";
            var body = $"Due {dueDate:yyyy-MM-dd}";
            // Previously "/vehicles", which was not a route in any client — the reminder was
            // undeliverable to a page. Equipment detail is the real destination.
            var deepLink = $"/equipment/{m.EquipmentId}";
            var key = $"eqmaint:{m.Id}:{dueDate:yyyy-MM-dd}";
            result.Add(new UpcomingReminderDto(
                key, MessageType.TaskSummary, fireAt, title, body, deepLink,
                ComputeHash(MessageType.TaskSummary, fireAt, title, body, deepLink)));
        }

        // --- Usage-anchored maintenance that is already due on usage ---
        // Schedules with only a usage interval never produced a reminder before: next-due-date
        // stays null for them (CalculateNextDueDate needs IntervalMonths), and every query above
        // filters on NextDueDate. They are surfaced here instead, compared against the equipment's
        // latest reading. There is no due *date* to anchor to, so these fire at the next local
        // reminder hour, the same as the digest.
        var usageDue = await _db.EquipmentMaintenanceSchedules
            .Include(s => s.Equipment)
            .Where(s => s.TenantId == tenantId
                && s.IsActive
                && s.NextDueDate == null
                && s.NextDueUsage != null)
            .ToListAsync(ct);

        if (usageDue.Count > 0)
        {
            var equipmentIds = usageDue.Select(s => s.EquipmentId).Distinct().ToList();

            var latestReadings = await _db.EquipmentUsageLogs
                .Where(l => l.TenantId == tenantId && equipmentIds.Contains(l.EquipmentId))
                .GroupBy(l => l.EquipmentId)
                .Select(g => new { EquipmentId = g.Key, Reading = g.Max(l => l.Reading) })
                .ToDictionaryAsync(x => x.EquipmentId, x => x.Reading, ct);

            foreach (var m in usageDue)
            {
                if (!latestReadings.TryGetValue(m.EquipmentId, out var reading)) continue;
                if (reading < m.NextDueUsage!.Value) continue;

                var fireAt = NextLocalHourUtc(now, _settings.DailyLocalHour, timeZone);
                if (fireAt <= now || fireAt > windowEnd) continue;

                var unit = string.IsNullOrWhiteSpace(m.Equipment.UsageUnit) ? "" : $" {m.Equipment.UsageUnit}";
                var title = $"Maintenance due: {m.Equipment.Name} \u2014 {m.Name}";
                var body = $"Due at {m.NextDueUsage.Value:0.##}{unit}; now at {reading:0.##}{unit}";
                var deepLink = $"/equipment/{m.EquipmentId}";
                var key = $"eqmaintusage:{m.Id}:{m.NextDueUsage.Value:0.##}";
                result.Add(new UpcomingReminderDto(
                    key, MessageType.TaskSummary, fireAt, title, body, deepLink,
                    ComputeHash(MessageType.TaskSummary, fireAt, title, body, deepLink)));
            }
        }

        return result;
    }

    // ---- Chores due (one reminder per chore and due date) -----------------------------------

    /// <summary>
    /// A reminder for each chore coming due, for the member it is assigned to, each active member
    /// of a shared chore, or everyone when it is unassigned. See <see cref="ChoreAssignees.Reminds"/>.
    /// One with a due time fires then and is time-sensitive; one without fires in the morning of
    /// its due date.
    /// </summary>
    private static List<UpcomingReminderDto> BuildChoreReminders(
        List<(Chore Chore, ChoreDue Due)> choreDues, Guid userId, IReadOnlySet<Guid> activeUserIds,
        DateTime now, DateTime windowEnd, int digestHour, TimeZoneInfo timeZone)
    {
        var result = new List<UpcomingReminderDto>();

        foreach (var (c, due) in choreDues)
        {
            if (!ChoreAssignees.Reminds(c, userId, activeUserIds)) continue;
            if (due.IsOverdue(now)) continue; // counted in the task digest

            var dueDate = due.DueDate;
            var fireAt = due.DueTime.HasValue
                ? due.DueAtUtc
                : LocalDateAtHourUtc(dueDate.ToDateTime(TimeOnly.MinValue), digestHour, timeZone);
            if (fireAt <= now || fireAt > windowEnd) continue;

            var title = $"Chore due: {c.Name}";
            var body = due.DueTime is { } time
                ? $"Due at {time:h:mm tt} on {dueDate:yyyy-MM-dd}"
                : $"Due {dueDate:yyyy-MM-dd}";
            var deepLink = "/chores";
            // Same key as when these were task reminders, so phones replace what they have.
            var key = $"chore:{c.Id}:{dueDate:yyyy-MM-dd}";
            var timeSensitive = due.DueTime.HasValue;
            result.Add(new UpcomingReminderDto(
                key, MessageType.ChoreDue, fireAt, title, body, deepLink,
                ComputeHash(MessageType.ChoreDue, fireAt, title, body, deepLink, timeSensitive))
            {
                TimeSensitive = timeSensitive
            });
        }

        return result;
    }

    // ---- Helpers ----------------------------------------------------------------------------

    /// <summary>UTC instant for <paramref name="localDate"/> at <paramref name="hour"/> in <paramref name="tz"/>.</summary>
    /// <remarks>An hour skipped by a daylight-saving change moves forward past the gap.</remarks>
    private static DateTime LocalDateAtHourUtc(DateTime localDate, int hour, TimeZoneInfo tz) =>
        HouseholdTimeZone.ToUtc(DateOnly.FromDateTime(localDate), new TimeOnly(hour, 0), tz);

    /// <summary>The next <paramref name="hour"/> local time strictly after <paramref name="nowUtc"/>, as UTC.</summary>
    private static DateTime NextLocalHourUtc(DateTime nowUtc, int hour, TimeZoneInfo tz)
    {
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz);
        var candidate = LocalDateAtHourUtc(localNow.Date, hour, tz);
        if (candidate <= nowUtc)
            candidate = LocalDateAtHourUtc(localNow.Date.AddDays(1), hour, tz);
        return candidate;
    }

    private static string ComputeHash(
        MessageType type, DateTime fireAtUtc, string title, string body, string? deepLink, bool timeSensitive = false)
    {
        // The flag is appended only when set, so reminders that aren't time-sensitive keep the hash
        // they had before it existed and phones don't reschedule them for nothing.
        var canonical = $"{(int)type}|{fireAtUtc:o}|{title}|{body}|{deepLink}";
        if (timeSensitive)
            canonical += "|time-sensitive";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(hash);
    }
}
