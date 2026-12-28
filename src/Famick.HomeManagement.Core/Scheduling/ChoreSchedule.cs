using Famick.HomeManagement.Domain.Entities;

namespace Famick.HomeManagement.Core.Scheduling;

/// <summary>
/// The schedule fields of a chore, as the next-due calculation reads them.
/// </summary>
/// <param name="PeriodType">'manually', 'daily', 'weekly', 'monthly' or 'dynamic-regular'.</param>
/// <param name="PeriodDays">
/// Means something different per period type: the weekday for weekly (0 = Sunday), the day of
/// the month for monthly, and the number of days between runs for dynamic-regular.
/// </param>
/// <param name="StartDateUtc">The first scheduled run, if the chore has one.</param>
/// <param name="Rollover">A missed chore moves to today rather than staying on its old date.</param>
/// <param name="DueTime">The household-local time of day the chore is due, if it has one.</param>
/// <param name="IsEquipmentReminder">
/// The chore is the reminder an equipment maintenance record asked for, due on its start date.
/// </param>
public sealed record ChoreScheduleInput(
    string PeriodType,
    int? PeriodDays,
    DateTime? StartDateUtc,
    bool Rollover,
    TimeOnly? DueTime,
    bool IsEquipmentReminder = false)
{
    /// <summary>
    /// Reads the schedule from a chore.
    /// </summary>
    public static ChoreScheduleInput From(Chore chore) =>
        new(chore.PeriodType, chore.PeriodDays, chore.StartDate, chore.Rollover, chore.DueTime,
            chore.EquipmentId.HasValue);
}

/// <summary>
/// When a chore is next due.
/// </summary>
/// <param name="DueDate">The household-local date it is due on.</param>
/// <param name="DueTime">The household-local time it is due at, or null when it is due for the whole day.</param>
/// <param name="DueAtUtc">The start of the due date, or the due time when there is one.</param>
/// <param name="OverdueAtUtc">
/// When it becomes overdue: the due time, or the end of the due date for a chore without one.
/// </param>
public sealed record ChoreDue(DateOnly DueDate, TimeOnly? DueTime, DateTime DueAtUtc, DateTime OverdueAtUtc)
{
    public bool IsOverdue(DateTime nowUtc) => nowUtc >= OverdueAtUtc;
}

/// <summary>
/// The one place a chore's next due date is worked out. The chore list, the daily summary and
/// the phone's reminder feed all use it, so they can't disagree about when a chore is due.
/// </summary>
/// <remarks>
/// Everything is computed on the household's local dates. A chore done at 9 PM in New York on a
/// Tuesday was done on Tuesday, even though it was already Wednesday in UTC.
/// </remarks>
public static class ChoreSchedule
{
    /// <summary>
    /// The latest occurrence that counts toward the schedule, done or skipped: a completion's
    /// recorded time, or the occurrence a skip was for. Undone entries don't count.
    /// </summary>
    /// <remarks>
    /// A skip handles the occurrence it was for just as a completion would, so the next due date
    /// moves on from it. Skips recorded before skips kept their occurrence have none, and are
    /// left out as they always were.
    /// </remarks>
    public static DateTime? LastOccurrenceUtc(IEnumerable<ChoreLog>? log) =>
        log?.Where(l => !l.Undone)
            .Select(OccurrenceUtc)
            .Max();

    /// <summary>
    /// When a log entry says the chore was handled: the completion time, or the occurrence a
    /// skip was for. Null when it has neither.
    /// </summary>
    public static DateTime? OccurrenceUtc(ChoreLog entry) =>
        entry.Skipped ? entry.ScheduledExecutionTime : entry.TrackedTime;

    /// <summary>
    /// Keeps a chore's start date and due time consistent as they are saved.
    /// </summary>
    /// <remarks>
    /// Apps that predate <see cref="Chore.DueTime"/> store a chore's time of day in its start
    /// date and don't send a due time. So with no due time, a start date whose household-local
    /// time isn't midnight supplies one. With a due time, the start date moves to that time on
    /// the same local date, so an older app reading it back shows the same time.
    /// </remarks>
    public static (DateTime? StartDateUtc, TimeOnly? DueTime) AlignStartDateAndDueTime(
        DateTime? startDateUtc,
        TimeOnly? dueTime,
        TimeZoneInfo timeZone)
    {
        if (startDateUtc is not { } start)
            return (null, dueTime);

        var local = TimeZoneInfo.ConvertTimeFromUtc(HouseholdTimeZone.AsUtc(start), timeZone);
        if (dueTime is { } time)
            return (HouseholdTimeZone.ToUtc(DateOnly.FromDateTime(local), time, timeZone), time);

        var startTime = TimeOnly.FromDateTime(local);
        return (start, startTime == TimeOnly.MinValue ? null : startTime);
    }

    /// <summary>
    /// When <paramref name="chore"/> is next due, or null when it has no due date.
    /// </summary>
    /// <remarks>
    /// A manual chore has no schedule, so it has no due date unless it's a one-off that hasn't
    /// been done yet. See <see cref="IsOneOff"/>.
    /// A date at the edge of the calendar has no next occurrence to step to, and is treated as no
    /// due date rather than thrown on: one bad chore would otherwise break the chore list, the
    /// daily summary and the reminder feed for the whole household.
    /// </remarks>
    public static ChoreDue? Next(
        ChoreScheduleInput chore,
        DateTime? lastCompletionUtc,
        DateTime nowUtc,
        TimeZoneInfo timeZone)
    {
        try
        {
            return NextOrThrow(chore, lastCompletionUtc, nowUtc, timeZone);
        }
        catch (ArgumentException)
        {
            // Out-of-range dates throw ArgumentOutOfRangeException, and converting a time the
            // zone can't represent throws ArgumentException.
            return null;
        }
    }

    private static ChoreDue? NextOrThrow(
        ChoreScheduleInput chore,
        DateTime? lastCompletionUtc,
        DateTime nowUtc,
        TimeZoneInfo timeZone)
    {
        if (chore.PeriodType == "manually" && !IsOneOff(chore, lastCompletionUtc))
            return null;

        var today = HouseholdTimeZone.LocalDate(nowUtc, timeZone);
        DateOnly? startDate = chore.StartDateUtc is { } start
            ? HouseholdTimeZone.LocalDate(start, timeZone)
            : null;
        var weekday = Weekday(chore, startDate);
        var dayOfMonth = DayOfMonth(chore, startDate);

        DateOnly? due;
        if (lastCompletionUtc is not { } last)
        {
            // The first occurrence is the first chosen weekday or day of the month on or after the
            // start date, not the start date itself: the phone saves today as the start date.
            var from = startDate ?? today;
            due = chore.PeriodType switch
            {
                "weekly" when weekday.HasValue => OnOrAfter(from, weekday.Value),
                "monthly" when dayOfMonth.HasValue => MonthlyOnOrAfter(from, dayOfMonth.Value),
                _ when startDate.HasValue => startDate,
                "daily" or "weekly" or "monthly" or "dynamic-regular" => today,
                _ => null
            };
        }
        else
        {
            var lastDate = HouseholdTimeZone.LocalDate(last, timeZone);
            due = chore.PeriodType switch
            {
                "daily" => lastDate.AddDays(1),
                "weekly" when weekday.HasValue => OnOrAfter(lastDate.AddDays(1), weekday.Value),
                "weekly" => lastDate.AddDays(7),
                "monthly" when dayOfMonth.HasValue => InMonth(lastDate.AddMonths(1), dayOfMonth.Value),
                "monthly" => lastDate.AddMonths(1),
                "dynamic-regular" when chore.PeriodDays is > 0 => lastDate.AddDays(chore.PeriodDays.Value),
                _ => null
            };
        }

        if (due is not { } dueDate)
            return null;

        // A one-off stays on its date until it's done, so it becomes overdue rather than moving.
        if (chore.Rollover && chore.PeriodType != "manually" && dueDate < today)
            dueDate = today;

        if (startDate is { } first && dueDate < first)
            dueDate = first;

        return Build(dueDate, chore.DueTime, timeZone);
    }

    /// <summary>
    /// Whether a manual chore is a one-off still to do, due once on its start date. That's a
    /// dated chore with a due time, or a dated equipment maintenance reminder. A start date alone
    /// doesn't make a manual chore one, because the app saves one on every chore. A reminder
    /// without one predates reminders keeping their date.
    /// </summary>
    private static bool IsOneOff(ChoreScheduleInput chore, DateTime? lastCompletionUtc) =>
        lastCompletionUtc is null
        && chore.StartDateUtc is not null
        && (chore.DueTime is not null || chore.IsEquipmentReminder);

    private static ChoreDue Build(DateOnly dueDate, TimeOnly? dueTime, TimeZoneInfo timeZone)
    {
        var startOfDay = HouseholdTimeZone.ToUtc(dueDate, TimeOnly.MinValue, timeZone);
        if (dueTime is { } time)
        {
            var at = HouseholdTimeZone.ToUtc(dueDate, time, timeZone);
            return new ChoreDue(dueDate, time, at, at);
        }

        // The last representable date has no next day to end on.
        var endOfDay = dueDate < DateOnly.MaxValue
            ? HouseholdTimeZone.ToUtc(dueDate.AddDays(1), TimeOnly.MinValue, timeZone)
            : DateTime.MaxValue;
        return new ChoreDue(dueDate, null, startOfDay, endOfDay);
    }

    /// <summary>
    /// The weekday a weekly chore falls on: the one chosen, or the start date's when none was.
    /// </summary>
    private static DayOfWeek? Weekday(ChoreScheduleInput chore, DateOnly? startDate)
    {
        if (chore.PeriodType != "weekly")
            return null;
        if (chore.PeriodDays is >= 0 and <= 6)
            return (DayOfWeek)chore.PeriodDays.Value;
        return startDate?.DayOfWeek;
    }

    /// <summary>
    /// The day of the month a monthly chore falls on: the one chosen, or the start date's when
    /// none was.
    /// </summary>
    private static int? DayOfMonth(ChoreScheduleInput chore, DateOnly? startDate)
    {
        if (chore.PeriodType != "monthly")
            return null;
        if (chore.PeriodDays is >= 1 and <= 31)
            return chore.PeriodDays.Value;
        return startDate?.Day;
    }

    private static DateOnly OnOrAfter(DateOnly from, DayOfWeek weekday) =>
        from.AddDays(((int)weekday - (int)from.DayOfWeek + 7) % 7);

    /// <summary>
    /// The given day in <paramref name="month"/>'s month, clamped to its length, so the 31st
    /// lands on the 28th, 29th or 30th in a shorter month.
    /// </summary>
    private static DateOnly InMonth(DateOnly month, int day) =>
        new(month.Year, month.Month, Math.Min(day, DateTime.DaysInMonth(month.Year, month.Month)));

    private static DateOnly MonthlyOnOrAfter(DateOnly from, int day)
    {
        var thisMonth = InMonth(from, day);
        return thisMonth >= from ? thisMonth : InMonth(from.AddMonths(1), day);
    }
}
