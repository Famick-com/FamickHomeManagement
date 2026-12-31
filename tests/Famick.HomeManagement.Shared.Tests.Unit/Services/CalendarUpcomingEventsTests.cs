using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// Upcoming events keep today's all-day events all day where the household is, though a subscribed
/// calendar's are stored at UTC midnight and end in UTC hours before the household's day does.
/// </summary>
public class CalendarUpcomingEventsTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Member = Guid.NewGuid();
    private readonly string _databaseName = $"calendar-upcoming-{Guid.NewGuid()}";

    // Thursday 31 December 2026, 8 PM in New York: already 1 January in UTC.
    private static readonly DateTimeOffset NewYearsEveEvening = new(2027, 1, 1, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Todays_all_day_events_stay_in_the_evening_in_the_order_of_their_days()
    {
        var subscription = Guid.NewGuid();
        Seed(db =>
        {
            db.ExternalCalendarSubscriptions.Add(Subscription(subscription));
            db.ExternalCalendarEvents.AddRange(
                FeedAllDay(subscription, "New Year's Eve", Utc(2026, 12, 31, 0)),
                FeedAllDay(subscription, "New Year's Day", Utc(2027, 1, 1, 0)));
            db.CalendarEvents.AddRange(
                // Yesterday, local midnight to midnight: its end is inside the range, but it's over
                HouseholdAllDay("Yesterday", Local(2026, 12, 30), Local(2026, 12, 31)),
                // 29 to 31 December
                HouseholdAllDay("Visit", Local(2026, 12, 29), Local(2027, 1, 1)),
                // Saved at 2 PM with the hidden time left over: still the 31st, not the 1st
                HouseholdAllDay("Party prep", Local(2026, 12, 31, 14), Local(2026, 12, 31, 15)),
                // 6 to 7 PM, over an hour ago
                HouseholdTimed("Dinner", Local(2026, 12, 31, 18), TimeSpan.FromHours(1)),
                // 11 PM, after New Year's Day's UTC-midnight start but on the 31st
                HouseholdTimed("Countdown", Local(2026, 12, 31, 23), TimeSpan.FromHours(1)));
        });

        var upcoming = await Service(NewYearsEveEvening).GetUpcomingEventsAsync();

        upcoming.Select(o => o.Title).Should().Equal(
            "Visit", "New Year's Eve", "Party prep", "Countdown", "New Year's Day");
    }

    [Fact]
    public async Task Yesterdays_subscribed_all_day_event_is_dropped_though_it_overlaps_the_range()
    {
        // 9 AM on the 31st: yesterday's feed event ends at 7 PM on the 30th, inside the day-early range
        var subscription = Guid.NewGuid();
        Seed(db =>
        {
            db.ExternalCalendarSubscriptions.Add(Subscription(subscription));
            db.ExternalCalendarEvents.AddRange(
                FeedAllDay(subscription, "Yesterday", Utc(2026, 12, 30, 0)),
                FeedAllDay(subscription, "New Year's Eve", Utc(2026, 12, 31, 0)));
        });

        var upcoming = await Service(new DateTimeOffset(Local(2026, 12, 31, 9))).GetUpcomingEventsAsync();

        upcoming.Select(o => o.Title).Should().Equal("New Year's Eve");
    }

    [Fact]
    public async Task An_all_day_event_on_the_day_the_clocks_go_back_lasts_that_day()
    {
        // 1 November 2026 is 25 hours long in New York
        Seed(db => db.CalendarEvents.Add(HouseholdAllDay("Fall back", Local(2026, 11, 1), Local(2026, 11, 2))));

        var lateThatNight = await Service(new DateTimeOffset(Local(2026, 11, 1, 23, 30))).GetUpcomingEventsAsync();
        var nextEvening = await Service(new DateTimeOffset(Local(2026, 11, 2, 20))).GetUpcomingEventsAsync();

        lateThatNight.Select(o => o.Title).Should().Equal("Fall back");
        nextEvening.Should().BeEmpty();
    }

    [Fact]
    public async Task A_series_occurrence_on_the_day_the_clocks_go_forward_is_over_the_next_evening()
    {
        // A weekly all-day series from Sunday 7 March 2027: the 14th's occurrence keeps 24 hours,
        // so it ends at 1 AM on the 15th once the clocks have gone forward
        var series = HouseholdAllDay("Brunch", Local(2027, 3, 7), Local(2027, 3, 8));
        series.RecurrenceRule = "FREQ=WEEKLY";
        Seed(db => db.CalendarEvents.Add(series));

        var upcoming = await Service(new DateTimeOffset(Local(2027, 3, 15, 20))).GetUpcomingEventsAsync();

        upcoming.Should().OnlyContain(o => o.StartTimeUtc > Local(2027, 3, 15));
        upcoming.Should().ContainSingle(o => o.StartTimeUtc == Local(2027, 3, 21));
    }

    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static DateTime Utc(int year, int month, int day, int hour) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);

    /// <summary>A New York wall-clock time, in UTC.</summary>
    private static DateTime Local(int year, int month, int day, int hour = 0, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, month, day, hour, minute, 0), NewYork);

    private static ExternalCalendarSubscription Subscription(Guid id) => new()
    {
        Id = id, TenantId = Tenant, UserId = Member, Name = "Holidays", IcsUrl = "https://example.com/h.ics"
    };

    private static ExternalCalendarEvent FeedAllDay(Guid subscriptionId, string title, DateTime utcMidnight) => new()
    {
        Id = Guid.NewGuid(),
        SubscriptionId = subscriptionId,
        ExternalUid = Guid.NewGuid().ToString(),
        Title = title,
        StartTimeUtc = utcMidnight,
        EndTimeUtc = utcMidnight.AddDays(1),
        IsAllDay = true
    };

    private static CalendarEvent HouseholdAllDay(string title, DateTime startUtc, DateTime endUtc) =>
        HouseholdEvent(title, startUtc, endUtc, isAllDay: true);

    private static CalendarEvent HouseholdTimed(string title, DateTime startUtc, TimeSpan length) =>
        HouseholdEvent(title, startUtc, startUtc + length, isAllDay: false);

    private static CalendarEvent HouseholdEvent(string title, DateTime startUtc, DateTime endUtc, bool isAllDay) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Tenant,
        Title = title,
        StartTimeUtc = startUtc,
        EndTimeUtc = endUtc,
        IsAllDay = isAllDay,
        CreatedByUserId = Member
    };

    private CalendarEventService Service(DateTimeOffset now) =>
        new(Context(), Mock.Of<IFileUrlService>(), Mock.Of<IReminderSyncPushService>(), NullLogger<CalendarEventService>.Instance, new Clock(now));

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

    private void Seed(Action<HomeManagementDbContext> add)
    {
        using var db = Context();
        db.Tenants.Add(new Tenant { Id = Tenant, Name = "Household", TimeZoneId = "America/New_York" });
        db.Users.Add(new User { Id = Member, TenantId = Tenant, IsActive = true });
        add(db);
        db.SaveChanges();
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
