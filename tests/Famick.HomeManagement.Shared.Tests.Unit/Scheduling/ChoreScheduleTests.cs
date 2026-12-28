using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Domain.Entities;
using FluentAssertions;

namespace Famick.HomeManagement.Shared.Tests.Unit.Scheduling;

/// <summary>
/// A chore's next due date, worked out on the household's local calendar. The chore list, the
/// daily summary and the phone's reminder feed all take it from here.
/// </summary>
public class ChoreScheduleTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeZoneInfo Auckland = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Auckland");
    private static readonly TimeZoneInfo Kolkata = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

    // December 2026: Monday the 7th, Wednesday the 9th, Thursday the 10th.
    private static DateTime NewYorkTime(int month, int day, int hour, int minute = 0, int year = 2026) =>
        TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified), NewYork);

    private static ChoreScheduleInput Chore(
        string periodType, int? periodDays = null, DateTime? startUtc = null, bool rollover = false, TimeOnly? dueTime = null) =>
        new(periodType, periodDays, startUtc, rollover, dueTime);

    private static ChoreDue? Next(ChoreScheduleInput chore, DateTime? lastUtc, DateTime nowUtc, TimeZoneInfo? zone = null) =>
        ChoreSchedule.Next(chore, lastUtc, nowUtc, zone ?? NewYork);

    [Fact]
    public void A_weekly_chore_stays_on_its_weekday_when_it_is_done_late()
    {
        // Every Wednesday, done on Thursday.
        var due = Next(Chore("weekly", (int)DayOfWeek.Wednesday), NewYorkTime(12, 10, 18), NewYorkTime(12, 10, 19));

        due!.DueDate.Should().Be(new DateOnly(2026, 12, 16));
        due.DueDate.DayOfWeek.Should().Be(DayOfWeek.Wednesday);
    }

    [Fact]
    public void A_weekly_chore_without_a_weekday_uses_the_start_dates_weekday()
    {
        var chore = Chore("weekly", startUtc: NewYorkTime(12, 2, 0));

        Next(chore, NewYorkTime(12, 10, 18), NewYorkTime(12, 10, 19))!
            .DueDate.Should().Be(new DateOnly(2026, 12, 16));
    }

    [Fact]
    public void A_weekly_chore_with_no_weekday_or_start_date_repeats_a_week_after_it_was_done()
    {
        Next(Chore("weekly"), NewYorkTime(12, 10, 18), NewYorkTime(12, 10, 19))!
            .DueDate.Should().Be(new DateOnly(2026, 12, 17));
    }

    [Fact]
    public void A_weekly_chore_never_done_is_due_on_its_next_weekday_including_today()
    {
        var wednesdays = Chore("weekly", (int)DayOfWeek.Wednesday);

        Next(wednesdays, null, NewYorkTime(12, 9, 8))!.DueDate.Should().Be(new DateOnly(2026, 12, 9));
        Next(wednesdays, null, NewYorkTime(12, 10, 8))!.DueDate.Should().Be(new DateOnly(2026, 12, 16));
    }

    [Fact]
    public void A_daily_chore_is_due_the_day_after_it_was_done_and_today_when_never_done()
    {
        Next(Chore("daily"), NewYorkTime(12, 9, 18), NewYorkTime(12, 9, 19))!.DueDate.Should().Be(new DateOnly(2026, 12, 10));
        Next(Chore("daily"), null, NewYorkTime(12, 9, 19))!.DueDate.Should().Be(new DateOnly(2026, 12, 9));
    }

    [Fact]
    public void A_monthly_chore_falls_on_its_day_of_the_month_not_every_that_many_days()
    {
        Next(Chore("monthly", 15), NewYorkTime(12, 15, 10), NewYorkTime(12, 16, 10))!
            .DueDate.Should().Be(new DateOnly(2027, 1, 15));
    }

    [Fact]
    public void A_monthly_chore_on_the_31st_lands_on_the_last_day_of_a_shorter_month()
    {
        Next(Chore("monthly", 31), NewYorkTime(1, 31, 10, year: 2027), NewYorkTime(2, 1, 10, year: 2027))!
            .DueDate.Should().Be(new DateOnly(2027, 2, 28));
    }

    [Fact]
    public void A_monthly_chore_never_done_is_due_on_its_next_day_of_the_month()
    {
        Next(Chore("monthly", 15), null, NewYorkTime(12, 9, 10))!.DueDate.Should().Be(new DateOnly(2026, 12, 15));
        Next(Chore("monthly", 15), null, NewYorkTime(12, 20, 10))!.DueDate.Should().Be(new DateOnly(2027, 1, 15));
    }

    [Fact]
    public void A_custom_interval_counts_days_from_when_it_was_done()
    {
        Next(Chore("dynamic-regular", 3), NewYorkTime(12, 9, 18), NewYorkTime(12, 9, 19))!
            .DueDate.Should().Be(new DateOnly(2026, 12, 12));
    }

    [Fact]
    public void A_manual_chore_has_no_due_date()
    {
        Next(Chore("manually"), NewYorkTime(12, 9, 18), NewYorkTime(12, 9, 19)).Should().BeNull();
    }

    [Fact]
    public void A_manual_chore_with_only_a_start_date_has_no_due_date()
    {
        // The app saves a start date on every chore, so a date alone doesn't make one due.
        Next(Chore("manually", startUtc: NewYorkTime(12, 14, 0)), null, NewYorkTime(12, 14, 8)).Should().BeNull();
    }

    [Fact]
    public void A_manual_chore_with_a_due_time_is_due_once_at_that_time_on_its_start_date()
    {
        var chore = Chore("manually", startUtc: NewYorkTime(12, 14, 11, 32), dueTime: new TimeOnly(11, 32));

        var due = Next(chore, null, NewYorkTime(12, 14, 11, 13))!;

        due.DueDate.Should().Be(new DateOnly(2026, 12, 14));
        due.DueAtUtc.Should().Be(NewYorkTime(12, 14, 11, 32));
        due.IsOverdue(NewYorkTime(12, 14, 11, 13)).Should().BeFalse();
        due.IsOverdue(NewYorkTime(12, 14, 11, 32)).Should().BeTrue();
    }

    [Fact]
    public void A_manual_chore_with_a_due_time_and_no_start_date_has_no_due_date()
    {
        // Saving one gives it today's date, so an undated one would only move forward each day.
        Next(Chore("manually", dueTime: new TimeOnly(17, 0)), null, NewYorkTime(12, 14, 9)).Should().BeNull();
    }

    [Fact]
    public void A_missed_one_off_stays_overdue_on_its_date_even_with_rollover()
    {
        var chore = Chore("manually", startUtc: NewYorkTime(12, 14, 17), rollover: true, dueTime: new TimeOnly(17, 0));

        var due = Next(chore, null, NewYorkTime(12, 15, 9))!;

        due.DueDate.Should().Be(new DateOnly(2026, 12, 14));
        due.IsOverdue(NewYorkTime(12, 15, 9)).Should().BeTrue();
    }

    [Fact]
    public void A_missed_equipment_reminder_stays_overdue_on_its_date_even_with_rollover()
    {
        var reminder = Chore("manually", startUtc: NewYorkTime(12, 10, 0), rollover: true) with { IsEquipmentReminder = true };

        var due = Next(reminder, null, NewYorkTime(12, 14, 9))!;

        due.DueDate.Should().Be(new DateOnly(2026, 12, 10));
        due.IsOverdue(NewYorkTime(12, 14, 9)).Should().BeTrue();
    }

    [Fact]
    public void An_equipment_reminder_is_due_all_day_on_its_start_date()
    {
        var reminder = Chore("manually", startUtc: NewYorkTime(3, 15, 0, year: 2027)) with { IsEquipmentReminder = true };

        var due = Next(reminder, null, NewYorkTime(12, 14, 9))!;

        due.DueDate.Should().Be(new DateOnly(2027, 3, 15));
        due.DueTime.Should().BeNull();
    }

    [Fact]
    public void An_equipment_reminder_without_a_start_date_has_no_due_date()
    {
        // Reminders made before they kept their date.
        var reminder = Chore("manually") with { IsEquipmentReminder = true };

        Next(reminder, null, NewYorkTime(12, 14, 9)).Should().BeNull();
    }

    [Fact]
    public void An_equipment_reminder_is_not_due_once_it_is_done()
    {
        var reminder = Chore("manually", startUtc: NewYorkTime(12, 10, 0)) with { IsEquipmentReminder = true };

        Next(reminder, NewYorkTime(12, 11, 9), NewYorkTime(12, 14, 9)).Should().BeNull();
    }

    [Fact]
    public void A_manual_chore_with_a_due_time_is_not_due_once_it_is_done()
    {
        var chore = Chore("manually", startUtc: NewYorkTime(12, 14, 11, 32), dueTime: new TimeOnly(11, 32));

        Next(chore, NewYorkTime(12, 14, 12), NewYorkTime(12, 14, 13)).Should().BeNull();
    }

    [Fact]
    public void Done_late_in_the_evening_counts_as_done_on_that_local_day()
    {
        // 9 PM Tuesday in New York is already Wednesday in UTC.
        var tuesdayNight = NewYorkTime(12, 8, 21);
        tuesdayNight.Day.Should().Be(9);

        Next(Chore("daily"), tuesdayNight, NewYorkTime(12, 8, 22))!.DueDate.Should().Be(new DateOnly(2026, 12, 9));
    }

    [Fact]
    public void A_chore_without_a_time_is_due_all_day_and_overdue_once_the_day_ends()
    {
        var due = Next(Chore("daily"), NewYorkTime(12, 8, 18), NewYorkTime(12, 9, 8))!;

        due.DueTime.Should().BeNull();
        due.DueAtUtc.Should().Be(NewYorkTime(12, 9, 0));
        due.IsOverdue(NewYorkTime(12, 9, 23, 59)).Should().BeFalse();
        due.IsOverdue(NewYorkTime(12, 10, 0)).Should().BeTrue();
    }

    [Fact]
    public void A_due_time_makes_the_chore_due_and_overdue_at_that_time()
    {
        var entity = new Chore { PeriodType = "daily", DueTime = new TimeOnly(9, 0) };
        var chore = ChoreScheduleInput.From(entity);

        var due = Next(chore, NewYorkTime(12, 9, 10), NewYorkTime(12, 9, 11))!;
        due.DueTime.Should().Be(new TimeOnly(9, 0));
        due.DueAtUtc.Should().Be(NewYorkTime(12, 10, 9));
        due.IsOverdue(NewYorkTime(12, 10, 8, 59)).Should().BeFalse();
        due.IsOverdue(NewYorkTime(12, 10, 9)).Should().BeTrue();
    }

    [Fact]
    public void A_start_dates_time_of_day_does_not_make_a_due_time_on_its_own()
    {
        var entity = new Chore { PeriodType = "daily", StartDate = NewYorkTime(12, 1, 9) };

        ChoreScheduleInput.From(entity).DueTime.Should().BeNull();
    }

    [Fact]
    public void Without_a_due_time_a_start_date_with_a_time_supplies_one()
    {
        // How the phone's "specific time" switch has always saved a chore.
        var start = NewYorkTime(12, 1, 9, 30);

        var (startUtc, dueTime) = ChoreSchedule.AlignStartDateAndDueTime(start, null, NewYork);

        startUtc.Should().Be(start);
        dueTime.Should().Be(new TimeOnly(9, 30));
    }

    [Fact]
    public void Without_a_due_time_a_start_date_at_local_midnight_stays_all_day()
    {
        var start = NewYorkTime(12, 1, 0);

        ChoreSchedule.AlignStartDateAndDueTime(start, null, NewYork)
            .Should().Be((start, (TimeOnly?)null));
    }

    [Fact]
    public void A_due_time_moves_the_start_date_to_that_time_on_the_same_local_day()
    {
        // 9 PM on 1 December in New York is already the 2nd in UTC.
        var (startUtc, dueTime) = ChoreSchedule.AlignStartDateAndDueTime(
            NewYorkTime(12, 1, 21), new TimeOnly(7, 15), NewYork);

        startUtc.Should().Be(NewYorkTime(12, 1, 7, 15));
        dueTime.Should().Be(new TimeOnly(7, 15));
    }

    [Fact]
    public void A_due_time_without_a_start_date_is_kept()
    {
        ChoreSchedule.AlignStartDateAndDueTime(null, new TimeOnly(8, 0), NewYork)
            .Should().Be(((DateTime?)null, (TimeOnly?)new TimeOnly(8, 0)));
    }

    [Fact]
    public void Rollover_moves_a_missed_chore_to_today()
    {
        var lastWeek = NewYorkTime(12, 1, 18);
        var now = NewYorkTime(12, 9, 10);

        var kept = Next(Chore("daily"), lastWeek, now)!;
        kept.DueDate.Should().Be(new DateOnly(2026, 12, 2));
        kept.IsOverdue(now).Should().BeTrue();

        var rolled = Next(Chore("daily", rollover: true), lastWeek, now)!;
        rolled.DueDate.Should().Be(new DateOnly(2026, 12, 9));
        rolled.IsOverdue(now).Should().BeFalse();
    }

    [Fact]
    public void A_future_start_date_is_the_first_due_date_and_is_not_overdue()
    {
        var due = Next(Chore("weekly", (int)DayOfWeek.Monday, startUtc: NewYorkTime(12, 21, 0)), null, NewYorkTime(12, 9, 10))!;

        due.DueDate.Should().Be(new DateOnly(2026, 12, 21));
        due.IsOverdue(NewYorkTime(12, 9, 10)).Should().BeFalse();
    }

    // How each app saves a new chore: the phone fills the start date with today, the web leaves it empty.
    public static TheoryData<string> NewChoreShapes => new() { "phone", "web" };

    private static DateTime? StartAsSavedBy(string app, DateTime nowUtc) => app == "phone" ? nowUtc : null;

    [Theory]
    [MemberData(nameof(NewChoreShapes))]
    public void A_new_weekly_chore_is_first_due_on_its_weekday_not_its_start_date(string app)
    {
        // Made on Sunday 6 December for Saturdays.
        var now = NewYorkTime(12, 6, 10);
        var chore = Chore("weekly", (int)DayOfWeek.Saturday, startUtc: StartAsSavedBy(app, now));

        var due = Next(chore, null, now)!;

        due.DueDate.Should().Be(new DateOnly(2026, 12, 12));
        due.IsOverdue(now).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(NewChoreShapes))]
    public void A_new_monthly_chore_is_first_due_on_its_day_of_the_month_not_its_start_date(string app)
    {
        var before = NewYorkTime(12, 9, 10);
        Next(Chore("monthly", 15, startUtc: StartAsSavedBy(app, before)), null, before)!
            .DueDate.Should().Be(new DateOnly(2026, 12, 15));

        var after = NewYorkTime(12, 20, 10);
        Next(Chore("monthly", 15, startUtc: StartAsSavedBy(app, after)), null, after)!
            .DueDate.Should().Be(new DateOnly(2027, 1, 15));
    }

    [Theory]
    [MemberData(nameof(NewChoreShapes))]
    public void A_new_chore_on_its_chosen_day_is_due_that_day(string app)
    {
        var wednesday = NewYorkTime(12, 9, 10);
        Next(Chore("weekly", (int)DayOfWeek.Wednesday, startUtc: StartAsSavedBy(app, wednesday)), null, wednesday)!
            .DueDate.Should().Be(new DateOnly(2026, 12, 9));

        Next(Chore("monthly", 9, startUtc: StartAsSavedBy(app, wednesday)), null, wednesday)!
            .DueDate.Should().Be(new DateOnly(2026, 12, 9));
    }

    [Fact]
    public void A_new_monthly_chore_on_the_31st_is_first_due_on_the_last_day_of_a_shorter_month()
    {
        var now = NewYorkTime(2, 5, 10, year: 2027);

        Next(Chore("monthly", 31, startUtc: now), null, now)!.DueDate.Should().Be(new DateOnly(2027, 2, 28));
    }

    [Fact]
    public void A_future_start_date_is_followed_to_the_first_chosen_day_on_or_after_it()
    {
        // Saturdays from Monday the 14th, and the 1st of the month from 2 January.
        Next(Chore("weekly", (int)DayOfWeek.Saturday, startUtc: NewYorkTime(12, 14, 0)), null, NewYorkTime(12, 9, 10))!
            .DueDate.Should().Be(new DateOnly(2026, 12, 19));
        Next(Chore("monthly", 1, startUtc: NewYorkTime(1, 2, 0, year: 2027)), null, NewYorkTime(12, 9, 10))!
            .DueDate.Should().Be(new DateOnly(2027, 2, 1));
    }

    [Fact]
    public void A_new_rollover_chore_waits_for_its_weekday_rather_than_rolling_to_today()
    {
        // Saturdays, saved on Sunday by the phone and looked at on Wednesday.
        var chore = Chore("weekly", (int)DayOfWeek.Saturday, startUtc: NewYorkTime(12, 6, 10), rollover: true);

        Next(chore, null, NewYorkTime(12, 9, 10))!.DueDate.Should().Be(new DateOnly(2026, 12, 12));
    }

    [Fact]
    public void A_never_done_chore_whose_first_occurrence_has_passed_is_overdue_on_it()
    {
        // Saturdays from Sunday the 6th, not done by the following Monday.
        var chore = Chore("weekly", (int)DayOfWeek.Saturday, startUtc: NewYorkTime(12, 6, 0));
        var now = NewYorkTime(12, 14, 10);

        var due = Next(chore, null, now)!;

        due.DueDate.Should().Be(new DateOnly(2026, 12, 12));
        due.IsOverdue(now).Should().BeTrue();
    }

    [Fact]
    public void A_chore_is_never_due_before_its_start_date()
    {
        Next(Chore("daily", startUtc: NewYorkTime(12, 20, 0)), NewYorkTime(12, 9, 10), NewYorkTime(12, 9, 11))!
            .DueDate.Should().Be(new DateOnly(2026, 12, 20));
    }

    [Fact]
    public void East_of_UTC_the_local_date_is_already_tomorrow()
    {
        // 8 PM UTC on the 9th is 9 AM on the 10th in Auckland.
        var done = new DateTime(2026, 12, 9, 20, 0, 0, DateTimeKind.Utc);

        Next(Chore("daily"), done, done.AddHours(1), Auckland)!.DueDate.Should().Be(new DateOnly(2026, 12, 11));
    }

    [Fact]
    public void A_half_hour_zone_starts_the_due_day_at_its_own_midnight()
    {
        var due = Next(Chore("daily"), null, new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc), Kolkata)!;

        due.DueDate.Should().Be(new DateOnly(2026, 12, 9));
        due.DueAtUtc.Should().Be(new DateTime(2026, 12, 8, 18, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void A_due_time_inside_the_spring_forward_gap_moves_past_it()
    {
        // 2:30 AM doesn't exist in New York on 8 March 2026; the clocks jump from 2:00 to 3:00 EDT.
        var chore = Chore("daily", dueTime: new TimeOnly(2, 30));

        var due = Next(chore, NewYorkTime(3, 7, 10), NewYorkTime(3, 7, 11))!;

        due.DueDate.Should().Be(new DateOnly(2026, 3, 8));
        due.DueAtUtc.Should().Be(new DateTime(2026, 3, 8, 7, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void A_time_in_a_gap_that_ends_off_the_half_hour_moves_to_the_first_valid_minute()
    {
        // Chatham's clocks jump from 02:45 to 03:45 on 27 September 2026, so 03:00 becomes 03:45
        // (UTC+13:45), not 04:00.
        var chatham = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Chatham");

        HouseholdTimeZone.ToUtc(new DateOnly(2026, 9, 27), new TimeOnly(3, 0), chatham)
            .Should().Be(new DateTime(2026, 9, 26, 14, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void A_start_date_on_the_last_representable_day_still_has_a_schedule()
    {
        var lastDay = new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

        foreach (var zone in new[] { TimeZoneInfo.Utc, NewYork, Auckland })
        {
            var start = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(lastDay, DateTimeKind.Unspecified), zone);
            var due = Next(Chore("daily", startUtc: start), null, now, zone)!;

            due.DueDate.Should().Be(DateOnly.MaxValue);
            due.IsOverdue(now).Should().BeFalse();
        }

        Next(Chore("daily", startUtc: lastDay, dueTime: new TimeOnly(23, 0)), null, now, NewYork)!
            .IsOverdue(now).Should().BeFalse();
    }

    [Fact]
    public void An_out_of_range_weekday_is_treated_as_no_weekday()
    {
        Next(Chore("weekly", 9), NewYorkTime(12, 10, 18), NewYorkTime(12, 10, 19))!
            .DueDate.Should().Be(new DateOnly(2026, 12, 17));
    }

    [Fact]
    public void Undone_entries_and_entries_without_a_time_do_not_count_as_the_last_occurrence()
    {
        var done = NewYorkTime(12, 3, 10);
        var log = new[]
        {
            new ChoreLog { TrackedTime = done },
            new ChoreLog { TrackedTime = NewYorkTime(12, 5, 10), Undone = true },
            new ChoreLog { ScheduledExecutionTime = NewYorkTime(12, 6, 0), Skipped = true, Undone = true },
            // A skip from before skips kept their occurrence, and a skip's own tracked time isn't one.
            new ChoreLog { TrackedTime = NewYorkTime(12, 7, 10), Skipped = true },
            new ChoreLog { TrackedTime = null },
        };

        ChoreSchedule.LastOccurrenceUtc(log).Should().Be(done);
        ChoreSchedule.LastOccurrenceUtc([]).Should().BeNull();
        ChoreSchedule.LastOccurrenceUtc(null).Should().BeNull();
    }

    [Fact]
    public void A_skip_counts_as_the_last_occurrence_from_the_occurrence_it_was_for()
    {
        var skipped = NewYorkTime(12, 9, 0);
        var log = new[]
        {
            new ChoreLog { TrackedTime = NewYorkTime(12, 8, 10) },
            new ChoreLog { ScheduledExecutionTime = skipped, Skipped = true },
        };

        ChoreSchedule.LastOccurrenceUtc(log).Should().Be(skipped);
    }

    public static TheoryData<string, int?, DateOnly, DateOnly> SkippedOccurrences => new()
    {
        // Period type, period days, the occurrence skipped, and when it's due next.
        { "daily", null, new DateOnly(2026, 12, 9), new DateOnly(2026, 12, 10) },
        { "weekly", (int)DayOfWeek.Wednesday, new DateOnly(2026, 12, 9), new DateOnly(2026, 12, 16) },
        { "monthly", 9, new DateOnly(2026, 12, 9), new DateOnly(2027, 1, 9) },
        { "dynamic-regular", 3, new DateOnly(2026, 12, 9), new DateOnly(2026, 12, 12) },
    };

    [Theory]
    [MemberData(nameof(SkippedOccurrences))]
    public void A_skipped_occurrence_moves_the_due_date_on_as_a_completion_would(
        string periodType, int? periodDays, DateOnly skipped, DateOnly expected)
    {
        var chore = Chore(periodType, periodDays);
        var skip = new ChoreLog
        {
            Skipped = true,
            ScheduledExecutionTime = NewYorkTime(skipped.Month, skipped.Day, 0, year: skipped.Year)
        };
        var now = NewYorkTime(12, 9, 12);

        var afterSkip = Next(chore, ChoreSchedule.LastOccurrenceUtc([skip]), now)!;
        var afterCompletion = Next(chore, NewYorkTime(skipped.Month, skipped.Day, 12, year: skipped.Year), now)!;

        afterSkip.DueDate.Should().Be(expected);
        afterSkip.DueDate.Should().Be(afterCompletion.DueDate);
        afterSkip.IsOverdue(now).Should().BeFalse();
    }

    [Fact]
    public void Undoing_a_skip_puts_the_due_date_back()
    {
        var chore = Chore("daily");
        var undoneSkip = new ChoreLog { Skipped = true, Undone = true, ScheduledExecutionTime = NewYorkTime(12, 9, 0) };
        var now = NewYorkTime(12, 9, 12);

        Next(chore, ChoreSchedule.LastOccurrenceUtc([undoneSkip]), now)!
            .DueDate.Should().Be(new DateOnly(2026, 12, 9));
    }

    [Fact]
    public void A_date_at_the_edge_of_the_calendar_has_no_due_date_rather_than_throwing()
    {
        var now = NewYorkTime(12, 9, 12);

        foreach (var periodType in new[] { "daily", "weekly", "monthly", "dynamic-regular" })
        {
            var chore = Chore(periodType, periodType == "dynamic-regular" ? 3 : null);

            Next(chore, DateTime.MaxValue, now).Should().BeNull();
            Next(chore, DateTime.MaxValue, now, Auckland).Should().BeNull();
        }

        Next(Chore("daily", startUtc: DateTime.MinValue, rollover: true), null, now, Auckland)!
            .DueDate.Should().Be(new DateOnly(2026, 12, 10), "a start date long past rolls over to today");

        // The first day of the calendar is before UTC's in New York: there's no instant to be due at.
        foreach (var zone in new[] { NewYork, Auckland })
        {
            var act = () => Next(Chore("daily", startUtc: DateTime.MinValue), null, now, zone);
            act.Should().NotThrow();
            var withTime = () => Next(Chore("manually", startUtc: DateTime.MinValue, dueTime: new TimeOnly(0, 30)), null, now, zone);
            withTime.Should().NotThrow();
        }
    }

    [Fact]
    public void A_skipped_one_off_has_nothing_left_to_do()
    {
        var chore = Chore("manually", startUtc: NewYorkTime(12, 9, 18), dueTime: new TimeOnly(18, 0));
        var skip = new ChoreLog { Skipped = true, ScheduledExecutionTime = NewYorkTime(12, 9, 18) };

        Next(chore, ChoreSchedule.LastOccurrenceUtc([skip]), NewYorkTime(12, 9, 12)).Should().BeNull();
    }
}
