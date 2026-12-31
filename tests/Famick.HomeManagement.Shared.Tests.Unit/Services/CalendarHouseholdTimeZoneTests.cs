using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// A series repeats at its wall-clock time in the household's time zone, so a 6pm practice stays at
/// 6pm across a clock change; exceptions saved under the old UTC expansion still apply; and the ICS
/// feed carries all-day dates and series in the household's zone.
/// </summary>
public class CalendarHouseholdTimeZoneTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Member = Guid.NewGuid();
    private readonly string _databaseName = $"calendar-zone-{Guid.NewGuid()}";

    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // Monday 6 July 2026, 6pm EDT.
    private static readonly DateTime SummerSixPm = new(2026, 7, 6, 22, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_series_keeps_its_local_time_after_the_clocks_go_back()
    {
        var evt = Event("Practice", SummerSixPm, "FREQ=WEEKLY");

        var starts = RecurrenceExpander.OccurrenceStarts(evt,
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc),
            NullLogger.Instance, NewYork);

        // Monday 7 December, 6pm EST.
        starts.Should().Equal(new DateTime(2026, 12, 7, 23, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void Without_a_time_zone_a_series_repeats_in_UTC()
    {
        var evt = Event("Practice", SummerSixPm, "FREQ=WEEKLY");

        var starts = RecurrenceExpander.OccurrenceStarts(evt,
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc),
            NullLogger.Instance);

        starts.Should().Equal(new DateTime(2026, 12, 7, 22, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void An_exception_is_found_at_its_occurrence_or_within_an_hour_of_it()
    {
        var occurrence = new DateTime(2026, 12, 7, 23, 0, 0, DateTimeKind.Utc);
        var exact = Exception(occurrence);
        var oldStyle = Exception(occurrence.AddHours(-1));
        var dayBefore = Exception(occurrence.AddDays(-1));

        RecurrenceExpander.FindException([oldStyle, exact, dayBefore], occurrence).Should().BeSameAs(exact);
        RecurrenceExpander.FindException([oldStyle, dayBefore], occurrence).Should().BeSameAs(oldStyle);
        RecurrenceExpander.FindException([dayBefore], occurrence).Should().BeNull();
    }

    [Fact]
    public void An_unknown_time_zone_falls_back_to_UTC()
    {
        RecurrenceExpander.ResolveTimeZone("Not/AZone").Should().Be(TimeZoneInfo.Utc);
        RecurrenceExpander.ResolveTimeZone(null).Should().Be(TimeZoneInfo.Utc);
    }

    [Fact]
    public async Task The_calendar_shows_a_series_at_the_households_local_time_across_a_clock_change()
    {
        SeedHousehold("America/New_York", Event("Practice", SummerSixPm, "FREQ=WEEKLY"));

        var occurrences = await EventService().GetCalendarEventsAsync(new CalendarEventFilterRequest
        {
            StartDate = new DateTime(2026, 10, 26, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc),
            IncludeExternalEvents = false
        });

        // 26 October and 2 November are either side of the change on 1 November; both are 6pm local.
        occurrences.Select(o => TimeZoneInfo.ConvertTimeFromUtc(o.StartTimeUtc, NewYork).TimeOfDay)
            .Should().AllBeEquivalentTo(TimeSpan.FromHours(18));
        occurrences.Should().HaveCount(3);
    }

    [Fact]
    public async Task An_occurrence_deleted_under_the_old_UTC_expansion_stays_deleted()
    {
        var practice = Event("Practice", SummerSixPm, "FREQ=WEEKLY");
        // Deleted while series were expanded in UTC: 7 December came out at 22:00Z then.
        practice.Exceptions.Add(new CalendarEventException
        {
            Id = Guid.NewGuid(), CalendarEventId = practice.Id, IsDeleted = true,
            OriginalStartTimeUtc = new DateTime(2026, 12, 7, 22, 0, 0, DateTimeKind.Utc)
        });
        SeedHousehold("America/New_York", practice);

        var occurrences = await EventService().GetCalendarEventsAsync(new CalendarEventFilterRequest
        {
            StartDate = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc),
            IncludeExternalEvents = false
        });

        occurrences.Select(o => o.StartTimeUtc).Should().Equal(
            new DateTime(2026, 11, 30, 23, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 14, 23, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task An_occurrence_moved_under_the_old_UTC_expansion_keeps_its_change()
    {
        var practice = Event("Practice", SummerSixPm, "FREQ=WEEKLY");
        practice.Exceptions.Add(new CalendarEventException
        {
            Id = Guid.NewGuid(), CalendarEventId = practice.Id,
            OriginalStartTimeUtc = new DateTime(2026, 12, 7, 22, 0, 0, DateTimeKind.Utc),
            OverrideTitle = "Practice (gym)"
        });
        SeedHousehold("America/New_York", practice);

        var occurrences = await EventService().GetCalendarEventsAsync(new CalendarEventFilterRequest
        {
            StartDate = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc),
            IncludeExternalEvents = false
        });

        occurrences.Should().ContainSingle().Which.Title.Should().Be("Practice (gym)");
    }

    [Fact]
    public async Task The_feed_gives_an_all_day_event_its_local_date_east_of_UTC()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var localDay = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(10), DateTimeKind.Unspecified);
        var startUtc = TimeZoneInfo.ConvertTimeToUtc(localDay, berlin);
        var holiday = Event("Holiday", startUtc);
        holiday.IsAllDay = true;
        holiday.EndTimeUtc = TimeZoneInfo.ConvertTimeToUtc(localDay.AddDays(1), berlin);

        var ics = await FeedAsync("Europe/Berlin", holiday);

        ics.Should().Contain($"DTSTART;VALUE=DATE:{localDay:yyyyMMdd}");
        ics.Should().Contain($"DTEND;VALUE=DATE:{localDay.AddDays(1):yyyyMMdd}");
    }

    private static readonly DateTime TenDaysOut = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(10), DateTimeKind.Unspecified);

    private static CalendarEvent AllDay(string title, DateTime localStart, DateTime localEnd, string? rule = null)
    {
        var evt = Event(title, TimeZoneInfo.ConvertTimeToUtc(localStart, NewYork), rule);
        evt.IsAllDay = true;
        evt.EndTimeUtc = TimeZoneInfo.ConvertTimeToUtc(localEnd, NewYork);
        return evt;
    }

    [Fact]
    public async Task The_feed_keeps_an_all_day_event_saved_with_a_time_left_over_on_its_date()
    {
        var ics = await FeedAsync("America/New_York", AllDay("Errands", TenDaysOut.AddHours(14), TenDaysOut.AddHours(15)));

        ics.Should().Contain($"DTSTART;VALUE=DATE:{TenDaysOut:yyyyMMdd}");
        ics.Should().Contain($"DTEND;VALUE=DATE:{TenDaysOut.AddDays(1):yyyyMMdd}");
    }

    [Fact]
    public async Task The_feed_ends_a_multi_day_all_day_event_the_day_after_its_last()
    {
        var ics = await FeedAsync("America/New_York", AllDay("Trip", TenDaysOut, TenDaysOut.AddDays(3)));

        ics.Should().Contain($"DTSTART;VALUE=DATE:{TenDaysOut:yyyyMMdd}");
        ics.Should().Contain($"DTEND;VALUE=DATE:{TenDaysOut.AddDays(3):yyyyMMdd}");
    }

    [Fact]
    public async Task The_feed_sends_an_all_day_series_as_dates()
    {
        var ics = await FeedAsync("America/New_York", AllDay("Bin day", TenDaysOut, TenDaysOut.AddDays(1), "FREQ=WEEKLY"));

        ics.Should().Contain($"DTSTART;VALUE=DATE:{TenDaysOut:yyyyMMdd}");
        ics.Should().Contain($"DTEND;VALUE=DATE:{TenDaysOut.AddDays(1):yyyyMMdd}");
        ics.Should().Contain("RRULE:FREQ=WEEKLY");
    }

    [Fact]
    public async Task The_feed_sends_a_series_in_the_households_zone_with_its_deleted_occurrences()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        // A weekly 6pm series that started well over six months ago, so it crosses a clock change.
        var firstDay = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(-200), DateTimeKind.Unspecified);
        var startUtc = TimeZoneInfo.ConvertTimeToUtc(firstDay.AddHours(18), berlin);
        var practice = Event("Practice", startUtc, "FREQ=WEEKLY");

        // Delete next week's occurrence the way it was saved under the UTC expansion: the series' UTC
        // time of day on that date.
        var next = RecurrenceExpander.OccurrenceStarts(practice, DateTime.UtcNow.AddDays(7),
            DateTime.UtcNow.AddDays(14), NullLogger.Instance, berlin).First();
        var oldStyle = next.Date + startUtc.TimeOfDay;
        practice.Exceptions.Add(new CalendarEventException
        {
            Id = Guid.NewGuid(), CalendarEventId = practice.Id, IsDeleted = true,
            OriginalStartTimeUtc = DateTime.SpecifyKind(oldStyle, DateTimeKind.Utc)
        });

        var ics = await FeedAsync("Europe/Berlin", practice);

        ics.Should().Contain("BEGIN:VTIMEZONE");
        ics.Should().Contain($"DTSTART;TZID=Europe/Berlin:{firstDay:yyyyMMdd}T180000");
        var nextLocal = TimeZoneInfo.ConvertTimeFromUtc(next, berlin);
        ics.Should().Contain($"EXDATE;TZID=Europe/Berlin:{nextLocal:yyyyMMdd}T180000");
    }

    [Fact]
    public async Task A_range_of_dates_without_times_is_those_days_where_the_household_is()
    {
        // 11:30pm on 1 December in New York is 04:30Z on the 2nd; 8pm on 30 November is 01:00Z on the 1st.
        var lateOnTheFirst = Event("Late", new DateTime(2026, 12, 2, 4, 30, 0, DateTimeKind.Utc));
        var eveningBefore = Event("Before", new DateTime(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc));
        SeedHousehold("America/New_York", lateOnTheFirst, eveningBefore);

        var occurrences = await EventService().GetCalendarEventsAsync(new CalendarEventFilterRequest
        {
            StartDate = new DateTime(2026, 12, 1),
            EndDate = new DateTime(2026, 12, 2),
            IncludeExternalEvents = false
        });

        occurrences.Select(o => o.Title).Should().Equal("Late");
    }

    [Fact]
    public void A_time_is_taken_to_UTC_by_what_it_says_about_its_zone()
    {
        var utc = new DateTime(2026, 12, 1, 5, 0, 0, DateTimeKind.Utc);

        CalendarEventService.ToUtc(utc, NewYork).Should().Be(utc);
        CalendarEventService.ToUtc(new DateTime(2026, 12, 1), NewYork).Should().Be(utc);
        CalendarEventService.ToUtc(utc.ToLocalTime(), NewYork).Should().Be(utc);
        CalendarEventService.ToUtc(new DateTime(2026, 12, 1), TimeZoneInfo.Utc)
            .Should().Be(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void A_time_the_clocks_skip_reads_as_the_hour_after()
    {
        // The clocks go from 2am to 3am in New York on 8 March 2026: 2:30 doesn't happen, 3:30 EDT does.
        CalendarEventService.ToUtc(new DateTime(2026, 3, 8, 2, 30, 0), NewYork)
            .Should().Be(new DateTime(2026, 3, 8, 7, 30, 0, DateTimeKind.Utc));
    }

    private async Task<string> FeedAsync(string timeZoneId, params CalendarEvent[] events)
    {
        SeedHousehold(timeZoneId, events);
        await using (var db = Context())
        {
            db.Users.Add(new User
            {
                Id = Member, TenantId = Tenant, Email = "member@example.com", Username = "member@example.com",
                FirstName = "Member", LastName = "One", PasswordHash = "hashed", IsActive = true
            });
            await db.SaveChangesAsync();
        }

        await using var context = Context();
        var feed = new CalendarFeedService(context, Mock.Of<ILogger<CalendarFeedService>>());
        var token = await feed.CreateTokenAsync(new CreateIcsTokenRequest(), Member);
        var ics = await feed.GenerateIcsFeedAsync(token.Token!);
        ics.Should().NotBeNull();
        return ics!;
    }

    private CalendarEventService EventService() =>
        new(Context(), Mock.Of<IFileUrlService>(), Mock.Of<IReminderSyncPushService>(), NullLogger<CalendarEventService>.Instance);

    private HomeManagementDbContext Context()
    {
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.Setup(t => t.TenantId).Returns(Tenant);
        tenantProvider.Setup(t => t.UserId).Returns(Member);
        var options = new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase(_databaseName)
            .Options;
        return new HomeManagementDbContext(options, tenantProvider.Object);
    }

    private void SeedHousehold(string timeZoneId, params CalendarEvent[] events)
    {
        using var db = Context();
        db.Tenants.Add(new Tenant { Id = Tenant, Name = "Household", TimeZoneId = timeZoneId });
        db.CalendarEvents.AddRange(events);
        db.SaveChanges();
    }

    private static CalendarEventException Exception(DateTime originalStartUtc) => new()
    {
        Id = Guid.NewGuid(), OriginalStartTimeUtc = originalStartUtc, IsDeleted = true
    };

    private static CalendarEvent Event(string title, DateTime start, string? rule = null)
    {
        var id = Guid.NewGuid();
        return new CalendarEvent
        {
            Id = id,
            TenantId = Tenant,
            Title = title,
            StartTimeUtc = start,
            EndTimeUtc = start.AddHours(1),
            RecurrenceRule = rule,
            Members =
            [
                new CalendarEventMember
                {
                    Id = Guid.NewGuid(), CalendarEventId = id, UserId = Member,
                    ParticipationType = ParticipationType.Involved
                }
            ]
        };
    }
}
