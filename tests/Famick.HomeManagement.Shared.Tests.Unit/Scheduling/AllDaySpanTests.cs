using Famick.HomeManagement.Core.Scheduling;
using FluentAssertions;

namespace Famick.HomeManagement.Shared.Tests.Unit.Scheduling;

public class AllDaySpanTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeZoneInfo LosAngeles = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    private static DateTime At(TimeZoneInfo zone, int year, int month, int day, int hour = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, month, day, hour, 0, 0), zone);

    [Fact]
    public void An_event_made_at_an_eastern_midnight_stays_on_its_day_in_a_Pacific_household()
    {
        // Midnight on the 18th in New York is 05:00 UTC, 9 PM on the 17th in Los Angeles
        var start = At(NewYork, 2027, 1, 18);

        AllDaySpan.Of(start, start.AddDays(1), isExternal: false, isRecurring: false, LosAngeles)
            .Should().Be((new DateOnly(2027, 1, 18), new DateOnly(2027, 1, 18)));
    }

    [Fact]
    public void An_event_saved_with_an_afternoon_time_left_over_stays_on_its_day()
    {
        var start = At(LosAngeles, 2027, 1, 18, 14);

        AllDaySpan.Of(start, start.AddHours(1), isExternal: false, isRecurring: false, LosAngeles)
            .Should().Be((new DateOnly(2027, 1, 18), new DateOnly(2027, 1, 18)));
    }

    [Fact]
    public void A_multi_day_event_ends_the_day_before_its_exclusive_end()
    {
        AllDaySpan.Of(At(NewYork, 2026, 12, 29), At(NewYork, 2027, 1, 1), isExternal: false, isRecurring: false, NewYork)
            .Should().Be((new DateOnly(2026, 12, 29), new DateOnly(2026, 12, 31)));
    }

    [Fact]
    public void An_older_multi_day_event_with_times_left_over_ends_on_its_last_date()
    {
        AllDaySpan.Of(At(NewYork, 2026, 12, 29, 14), At(NewYork, 2026, 12, 31, 15), isExternal: false, isRecurring: false, NewYork)
            .Should().Be((new DateOnly(2026, 12, 29), new DateOnly(2026, 12, 31)));
    }

    [Fact]
    public void A_series_occurrence_on_the_day_the_clocks_go_forward_lasts_one_day()
    {
        // Midnight on 14 March 2027, still standard time, plus the series' 24 hours: 1 AM on the 15th
        var start = At(NewYork, 2027, 3, 14);

        AllDaySpan.Of(start, start.AddHours(24), isExternal: false, isRecurring: true, NewYork)
            .Should().Be((new DateOnly(2027, 3, 14), new DateOnly(2027, 3, 14)));
    }

    [Theory]
    [InlineData("America/New_York")]
    [InlineData("Pacific/Honolulu")]
    [InlineData("Pacific/Auckland")]   // UTC+13 in January
    [InlineData("Pacific/Tongatapu")]  // UTC+13
    public void A_subscribed_event_is_on_its_stored_UTC_date_in_any_zone(string zoneId)
    {
        var newYearsDay = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        AllDaySpan.Of(newYearsDay, newYearsDay.AddDays(1), isExternal: true, isRecurring: false,
                TimeZoneInfo.FindSystemTimeZoneById(zoneId))
            .Should().Be((new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 1)));
    }

    [Fact]
    public void A_subscribed_event_runs_from_its_UTC_date_for_its_rounded_length()
    {
        var start = new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);

        AllDaySpan.Of(start, start.AddDays(2), isExternal: true, isRecurring: false, NewYork)
            .Should().Be((new DateOnly(2026, 12, 30), new DateOnly(2026, 12, 31)));
    }

    [Fact]
    public void A_start_exactly_four_hours_after_midnight_is_on_that_day()
    {
        var start = At(NewYork, 2027, 1, 18, 4);

        AllDaySpan.FirstDate(start, isExternal: false, NewYork).Should().Be(new DateOnly(2027, 1, 18));
    }

    [Fact]
    public void A_start_exactly_four_hours_before_midnight_is_on_the_next_day()
    {
        var start = At(NewYork, 2027, 1, 18, 20);

        AllDaySpan.FirstDate(start, isExternal: false, NewYork).Should().Be(new DateOnly(2027, 1, 19));
        AllDaySpan.FirstDate(start.AddMinutes(-1), isExternal: false, NewYork).Should().Be(new DateOnly(2027, 1, 18));
    }

    [Fact]
    public void An_end_exactly_four_hours_after_midnight_is_that_midnight()
    {
        // Ends at 4 AM on the 20th: taken as midnight, so the 18th and 19th; a minute later, the 20th too
        var start = At(NewYork, 2027, 1, 18);

        AllDaySpan.Of(start, At(NewYork, 2027, 1, 20, 4), isExternal: false, isRecurring: false, NewYork)
            .Should().Be((new DateOnly(2027, 1, 18), new DateOnly(2027, 1, 19)));
        AllDaySpan.Of(start, At(NewYork, 2027, 1, 20, 4).AddMinutes(1), isExternal: false, isRecurring: false, NewYork)
            .Should().Be((new DateOnly(2027, 1, 18), new DateOnly(2027, 1, 20)));
    }

    [Fact]
    public void An_end_exactly_at_local_midnight_ends_the_day_before()
    {
        AllDaySpan.Of(At(NewYork, 2027, 1, 18), At(NewYork, 2027, 1, 19), isExternal: false, isRecurring: false, NewYork)
            .Should().Be((new DateOnly(2027, 1, 18), new DateOnly(2027, 1, 18)));
    }

    [Fact]
    public void A_late_evening_leftover_time_is_placed_on_the_next_day()
    {
        // Saved 10 to 11 PM on the 18th: within four hours of midnight, so read as one made
        // elsewhere for the 19th. Documents the tolerance's cost for such old rows.
        AllDaySpan.Of(At(NewYork, 2027, 1, 18, 22), At(NewYork, 2027, 1, 18, 23), isExternal: false, isRecurring: false, NewYork)
            .Should().Be((new DateOnly(2027, 1, 19), new DateOnly(2027, 1, 19)));
    }
}
