using System.Text;
using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Calendar;

/// <summary>
/// A subscribed feed's repeating events are stored as their occurrences, honouring EXDATE, moved
/// and cancelled instances and the event's own time zone, so they show on the days they happen.
/// </summary>
public class ExternalCalendarSyncTests
{
    private const string FeedUrl = "https://calendar.example.org/work.ics";

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly string _databaseName = $"calendar-sync-{Guid.NewGuid()}";
    private readonly Mock<IOutboundHttpFetcher> _fetcher = new();
    private readonly CalendarSettings _settings = new();
    private Guid _subscriptionId;

    public ExternalCalendarSyncTests()
    {
        using var db = Context();
        var subscription = new ExternalCalendarSubscription
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, UserId = _userId, Name = "Work", IcsUrl = FeedUrl
        };
        db.ExternalCalendarSubscriptions.Add(subscription);
        db.SaveChanges();
        _subscriptionId = subscription.Id;
    }

    [Fact]
    public async Task A_daily_series_is_stored_as_its_occurrences()
    {
        var start = DateTime.UtcNow.Date.AddDays(-10).AddHours(14);
        Serve(Feed(Event("standup", "Standup", start, TimeSpan.FromMinutes(15), "RRULE:FREQ=DAILY")));

        await SyncAsync();

        var week = await EventsBetween(DateTime.UtcNow.Date, DateTime.UtcNow.Date.AddDays(7));
        week.Should().HaveCount(7).And.OnlyContain(e => e.Title == "Standup");
        week.Should().OnlyContain(e => e.StartTimeUtc.TimeOfDay == TimeSpan.FromHours(14)
                                       && e.EndTimeUtc - e.StartTimeUtc == TimeSpan.FromMinutes(15));
        week.Select(e => e.ExternalUid).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task EXDATE_moved_and_cancelled_instances_are_honoured()
    {
        var monday = DateTime.UtcNow.Date.AddDays(7 + (((int)DayOfWeek.Monday - (int)DateTime.UtcNow.DayOfWeek + 7) % 7));
        var series = monday.AddDays(-14).AddHours(15);
        var skipped = monday.AddDays(1).AddHours(15);   // Tuesday: EXDATE
        var moved = monday.AddDays(2).AddHours(15);     // Wednesday: moved to 17:00
        var cancelled = monday.AddDays(3).AddHours(15); // Thursday: cancelled instance
        Serve(Feed(
            Event("daily", "Sync", series, TimeSpan.FromMinutes(30),
                $"RRULE:FREQ=DAILY\r\nEXDATE:{skipped:yyyyMMdd'T'HHmmss'Z'}"),
            Event("daily", "Sync (moved)", moved.AddHours(2), TimeSpan.FromMinutes(30),
                $"RECURRENCE-ID:{moved:yyyyMMdd'T'HHmmss'Z'}"),
            Event("daily", "Sync", cancelled, TimeSpan.FromMinutes(30),
                $"RECURRENCE-ID:{cancelled:yyyyMMdd'T'HHmmss'Z'}\r\nSTATUS:CANCELLED")));

        await SyncAsync();

        var week = await EventsBetween(monday, monday.AddDays(5));
        week.Select(e => (e.Title, e.StartTimeUtc)).Should().Equal(
            ("Sync", monday.AddHours(15)),
            ("Sync (moved)", moved.AddHours(2)),
            ("Sync", monday.AddDays(4).AddHours(15)));
    }

    [Fact]
    public async Task A_series_keeps_its_local_time_in_its_own_zone()
    {
        // 9am New York every Monday from July: 13:00Z in summer, 14:00Z in winter.
        Serve(Feed(
            "BEGIN:VEVENT\r\nUID:weekly-tz\r\nSUMMARY:Planning\r\n" +
            "DTSTART;TZID=America/New_York:20260706T090000\r\nDTEND;TZID=America/New_York:20260706T100000\r\n" +
            "RRULE:FREQ=WEEKLY\r\nEND:VEVENT\r\n"));

        await SyncAsync();

        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var stored = await EventsBetween(DateTime.UtcNow.AddDays(-90), DateTime.UtcNow.AddDays(365));
        stored.Should().NotBeEmpty()
            .And.OnlyContain(e => TimeZoneInfo.ConvertTimeFromUtc(e.StartTimeUtc, newYork).TimeOfDay == TimeSpan.FromHours(9));
    }

    [Fact]
    public async Task Syncing_again_keeps_the_same_rows()
    {
        var start = DateTime.UtcNow.Date.AddDays(-3).AddHours(9);
        Serve(Feed(Event("daily", "Standup", start, TimeSpan.FromMinutes(15), "RRULE:FREQ=DAILY"),
            Event("once", "Offsite", DateTime.UtcNow.AddDays(-200), TimeSpan.FromHours(8))));

        await SyncAsync();
        var first = await AllEvents();
        await SyncAsync();
        var second = await AllEvents();

        second.Select(e => (e.Id, e.ExternalUid)).Should().BeEquivalentTo(first.Select(e => (e.Id, e.ExternalUid)));
        // A one-off event is kept whatever its date, as before.
        second.Should().Contain(e => e.ExternalUid == "once");
    }

    [Fact]
    public async Task An_emptied_feed_removes_its_events()
    {
        Serve(Feed(Event("once", "Offsite", DateTime.UtcNow.AddDays(2), TimeSpan.FromHours(8))));
        await SyncAsync();

        Serve(Feed());
        await SyncAsync();

        (await AllEvents()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_subscription_keeps_at_most_its_cap()
    {
        _settings.MaxEventsPerSubscription = 50;
        var start = DateTime.UtcNow.Date.AddDays(-3).AddHours(9);
        Serve(Feed(Event("a", "A", start, TimeSpan.FromMinutes(15), "RRULE:FREQ=DAILY"),
            Event("b", "B", start.AddHours(1), TimeSpan.FromMinutes(15), "RRULE:FREQ=DAILY")));

        await SyncAsync();

        (await AllEvents()).Should().HaveCount(50);
        await using var db = Context();
        (await db.ExternalCalendarSubscriptions.SingleAsync()).LastSyncStatus.Should().Contain("limited to 50");
    }

    [Fact]
    public async Task A_rule_too_costly_to_expand_is_skipped_and_the_rest_sync()
    {
        Serve(Feed(
            Event("costly", "Costly", new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), TimeSpan.FromMinutes(1),
                "RRULE:FREQ=SECONDLY;COUNT=2000000000"),
            Event("once", "Offsite", DateTime.UtcNow.AddDays(2), TimeSpan.FromHours(8))));

        var started = System.Diagnostics.Stopwatch.StartNew();
        await SyncAsync();

        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        (await AllEvents()).Select(e => e.Title).Should().Equal("Offsite");
    }

    // ---- What a sync tells the phone -----------------------------------------------------------

    [Fact]
    public async Task A_sync_reports_a_reminder_change_only_with_reminders_on()
    {
        Serve(Feed(Event("once", "Review", DateTime.UtcNow.AddDays(2), TimeSpan.FromHours(1))));

        (await SyncAsync()).Should().BeFalse("reminders are off, so the phone has nothing to reschedule");

        await SetReminderAsync(15);
        Serve(Feed(Event("once", "Review", DateTime.UtcNow.Date.AddDays(3).AddHours(15), TimeSpan.FromHours(1))));
        (await SyncAsync()).Should().BeTrue("the event moved and reminders are on");
    }

    [Fact]
    public async Task An_unchanged_feed_or_a_change_outside_the_reminder_window_reports_nothing()
    {
        await SetReminderAsync(15);
        var upcoming = Event("once", "Review", DateTime.UtcNow.Date.AddDays(2).AddHours(15), TimeSpan.FromHours(1));
        Serve(Feed(upcoming));
        (await SyncAsync()).Should().BeTrue("a new upcoming event is a new reminder");

        (await SyncAsync()).Should().BeFalse("nothing changed");

        Serve(Feed(upcoming,
            Event("past", "Retro", DateTime.UtcNow.AddDays(-5), TimeSpan.FromHours(1)),
            Event("far", "Offsite", DateTime.UtcNow.AddDays(200), TimeSpan.FromHours(8)),
            "BEGIN:VEVENT\r\nUID:allday\r\nSUMMARY:Holiday\r\n" +
            $"DTSTART;VALUE=DATE:{DateTime.UtcNow.AddDays(3):yyyyMMdd}\r\nDTEND;VALUE=DATE:{DateTime.UtcNow.AddDays(4):yyyyMMdd}\r\n" +
            "END:VEVENT\r\n"));
        (await SyncAsync()).Should().BeFalse("past, far-off and all-day events have no reminder on the phone");
    }

    [Fact]
    public async Task A_long_lead_counts_an_event_by_when_its_reminder_fires()
    {
        // A week's lead puts the reminder for an event 35 days out inside the feed's 31 days.
        await SetReminderAsync(10080);
        Serve(Feed(Event("once", "Conference", DateTime.UtcNow.Date.AddDays(35).AddHours(15), TimeSpan.FromHours(8))));
        await SyncAsync();

        Serve(Feed(Event("once", "Conference", DateTime.UtcNow.Date.AddDays(35).AddHours(17), TimeSpan.FromHours(8))));

        (await SyncAsync()).Should().BeTrue("the phone has that reminder scheduled already");
    }

    [Fact]
    public async Task A_failed_save_keeps_no_event_changes_so_the_next_sync_still_nudges()
    {
        await SetReminderAsync(15);
        Serve(Feed(Event("once", "Review", DateTime.UtcNow.Date.AddDays(2).AddHours(15), TimeSpan.FromHours(1))));

        (await SyncAsync(new FailFirstSave())).Should().BeFalse();
        (await AllEvents()).Should().BeEmpty("the failed sync's events weren't committed with its status");
        await using (var db = Context())
            (await db.ExternalCalendarSubscriptions.SingleAsync()).LastSyncStatus.Should().StartWith("Error");

        (await SyncAsync()).Should().BeTrue("the change is made, and reported, by the next sync");
    }

    [Fact]
    public async Task An_event_dated_in_year_one_does_not_break_the_sync()
    {
        await SetReminderAsync(10080);
        Serve(Feed(Event("ancient", "Ancient", new DateTime(1, 1, 2, 0, 0, 0, DateTimeKind.Utc), TimeSpan.FromHours(1)),
            Event("once", "Review", DateTime.UtcNow.Date.AddDays(10).AddHours(15), TimeSpan.FromHours(1))));

        (await SyncAsync()).Should().BeTrue("the review's reminder, a week ahead of it, is still to come");
        (await AllEvents()).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_removed_upcoming_event_reports_a_change()
    {
        await SetReminderAsync(15);
        Serve(Feed(Event("once", "Review", DateTime.UtcNow.Date.AddDays(2).AddHours(15), TimeSpan.FromHours(1))));
        await SyncAsync();

        Serve(Feed());

        (await SyncAsync()).Should().BeTrue("the phone still has the reminder scheduled");
    }

    [Fact]
    public void A_very_long_UID_still_gets_a_key_that_fits()
    {
        var key = FeedRecurrence.InstanceKey(new string('x', 600), new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc));

        key.Length.Should().BeLessThanOrEqualTo(500);
        key.Should().EndWith("#20261207T150000Z");
    }

    private async Task<bool> SyncAsync(params IInterceptor[] interceptors)
    {
        await using var db = Context(interceptors);
        return await new ExternalCalendarService(db, _fetcher.Object, Options.Create(_settings),
            NullLogger<ExternalCalendarService>.Instance).SyncSubscriptionAsync(_subscriptionId, _userId);
    }

    private async Task SetReminderAsync(int? minutes)
    {
        await using var db = Context();
        (await db.ExternalCalendarSubscriptions.SingleAsync()).ReminderMinutesBefore = minutes;
        await db.SaveChangesAsync();
    }

    private void Serve(string feed) =>
        _fetcher.Setup(f => f.GetAsync(It.IsAny<Uri>(), It.IsAny<long>(), It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundFetchResult(Encoding.UTF8.GetBytes(feed), "text/calendar", new Uri(FeedUrl)));

    private async Task<List<ExternalCalendarEvent>> EventsBetween(DateTime from, DateTime before)
    {
        await using var db = Context();
        return await db.ExternalCalendarEvents
            .Where(e => e.StartTimeUtc >= from && e.StartTimeUtc < before)
            .OrderBy(e => e.StartTimeUtc)
            .ToListAsync();
    }

    private async Task<List<ExternalCalendarEvent>> AllEvents()
    {
        await using var db = Context();
        return await db.ExternalCalendarEvents.OrderBy(e => e.StartTimeUtc).ToListAsync();
    }

    private HomeManagementDbContext Context(params IInterceptor[] interceptors)
    {
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.Setup(t => t.TenantId).Returns(_tenantId);
        return new HomeManagementDbContext(
            new DbContextOptionsBuilder<HomeManagementDbContext>()
                .UseInMemoryDatabase(_databaseName)
                .AddInterceptors(interceptors)
                .Options,
            tenantProvider.Object);
    }

    /// <summary>Fails the first save, as a database that drops and recovers would.</summary>
    private sealed class FailFirstSave : SaveChangesInterceptor
    {
        private bool _failed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_failed)
                return ValueTask.FromResult(result);
            _failed = true;
            throw new DbUpdateException("connection lost");
        }
    }

    private static string Feed(params string[] events) =>
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Test//EN\r\n" + string.Concat(events) + "END:VCALENDAR\r\n";

    private static string Event(string uid, string title, DateTime startUtc, TimeSpan length, string? extra = null) =>
        "BEGIN:VEVENT\r\n" +
        $"UID:{uid}\r\n" +
        $"SUMMARY:{title}\r\n" +
        $"DTSTART:{startUtc:yyyyMMdd'T'HHmmss'Z'}\r\n" +
        $"DTEND:{startUtc + length:yyyyMMdd'T'HHmmss'Z'}\r\n" +
        (extra != null ? extra + "\r\n" : "") +
        "END:VEVENT\r\n";
}
