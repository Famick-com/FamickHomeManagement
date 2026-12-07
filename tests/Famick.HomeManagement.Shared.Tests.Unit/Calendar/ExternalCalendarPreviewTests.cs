using System.Text;
using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Shared.Calendar;
using FluentAssertions;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Calendar;

/// <summary>
/// Previewing a calendar link fetches it without saving anything and says what it would bring in,
/// or why it can't be used, in terms a person can act on.
/// </summary>
public class ExternalCalendarPreviewTests
{
    private const string GoogleSecret =
        "https://calendar.google.com/calendar/ical/alex%40example.com/private-0123456789abcdef/basic.ics";
    private const string OutlookIcs =
        "https://outlook.office365.com/owa/calendar/1b2c3d4e@example.com/a1b2c3d4e5f6/calendar.ics";

    private readonly FakeFetcher _fetcher = new();
    private readonly HomeManagementDbContext _context;
    private readonly ExternalCalendarService _service;

    public ExternalCalendarPreviewTests()
    {
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.Setup(t => t.TenantId).Returns(Guid.NewGuid());
        _context = new HomeManagementDbContext(
            new DbContextOptionsBuilder<HomeManagementDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            tenantProvider.Object);
        _service = new ExternalCalendarService(_context, _fetcher, Options.Create(new CalendarSettings()),
            NullLogger<ExternalCalendarService>.Instance);
    }

    [Fact]
    public async Task A_working_feed_gives_its_name_count_and_next_events_including_repeats()
    {
        var now = DateTime.UtcNow;
        _fetcher.Serve(GoogleSecret, Feed("Alex (work)",
            Event("standup", "Standup", now.AddDays(-30).Date.AddHours(14), TimeSpan.FromMinutes(15), "FREQ=DAILY"),
            Event("review", "Quarterly review", now.AddDays(10), TimeSpan.FromHours(1)),
            Event("old", "Last year's offsite", now.AddDays(-400), TimeSpan.FromHours(8))));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = GoogleSecret });

        preview.IsUsable.Should().BeTrue();
        preview.Problem.Should().BeNull();
        preview.Provider.Should().Be(CalendarFeedProvider.Google);
        preview.CalendarName.Should().Be("Alex (work)");
        preview.EventCount.Should().Be(3);
        // The daily standup shows its next occurrence, not the day it was first scheduled.
        preview.UpcomingEvents.Select(e => e.Title).Should().Equal("Standup", "Quarterly review");
        preview.UpcomingEvents[0].StartTimeUtc.Should().BeOnOrAfter(now).And.BeBefore(now.AddDays(1).AddHours(1));
        preview.UpcomingEvents[0].EndTimeUtc.Should().Be(preview.UpcomingEvents[0].StartTimeUtc.AddMinutes(15));
        (await _context.ExternalCalendarSubscriptions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_Outlook_HTML_link_is_fetched_as_its_ICS_link()
    {
        _fetcher.Serve(OutlookIcs, Feed("Calendar"));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest
        {
            IcsUrl = OutlookIcs.Replace("calendar.ics", "calendar.html")
        });

        preview.IsUsable.Should().BeTrue();
        preview.IcsUrl.Should().Be(OutlookIcs);
        preview.LinkWasRewritten.Should().BeTrue();
        _fetcher.Requested.Should().Equal(OutlookIcs);
    }

    [Fact]
    public async Task A_page_link_is_refused_without_fetching()
    {
        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest
        {
            IcsUrl = "https://calendar.google.com/calendar/u/0/r"
        });

        preview.IsUsable.Should().BeFalse();
        preview.Problem.Should().Be(CalendarFeedProblem.PageNotFeed);
        preview.Message.Should().Contain("Secret address in iCal format");
        _fetcher.Requested.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sign_in_page_means_the_calendar_is_not_published()
    {
        _fetcher.Serve(OutlookIcs, "<!DOCTYPE html><html><body>Sign in to your account</body></html>", "text/html");

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = OutlookIcs });

        preview.Problem.Should().Be(CalendarFeedProblem.NotPublished);
        preview.Message.Should().Contain("Publish");
    }

    [Theory]
    [InlineData(401, CalendarFeedProblem.NotPublished)]
    [InlineData(403, CalendarFeedProblem.NotPublished)]
    [InlineData(404, CalendarFeedProblem.NotFound)]
    [InlineData(410, CalendarFeedProblem.NotFound)]
    [InlineData(500, CalendarFeedProblem.Unreachable)]
    public async Task An_HTTP_error_maps_to_a_reason(int status, CalendarFeedProblem problem)
    {
        _fetcher.Fail(GoogleSecret, new OutboundFetchException(OutboundFetchFailure.HttpError, status));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = GoogleSecret });

        preview.Problem.Should().Be(problem);
    }

    [Fact]
    public async Task An_Outlook_link_that_answers_with_a_server_error_no_longer_works()
    {
        // Outlook answers an unpublished or reset publish link with a 500, not a 404.
        _fetcher.Fail(OutlookIcs, new OutboundFetchException(OutboundFetchFailure.HttpError, 500));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = OutlookIcs });

        preview.Problem.Should().Be(CalendarFeedProblem.NotFound);
        preview.Message.Should().Contain("no longer works");
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task An_Outlook_outage_still_reads_as_unreachable(int status)
    {
        _fetcher.Fail(OutlookIcs, new OutboundFetchException(OutboundFetchFailure.HttpError, status));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = OutlookIcs });

        preview.Problem.Should().Be(CalendarFeedProblem.Unreachable);
    }

    [Theory]
    [InlineData(OutboundFetchFailure.TimedOut, CalendarFeedProblem.TimedOut)]
    [InlineData(OutboundFetchFailure.Unreachable, CalendarFeedProblem.Unreachable)]
    [InlineData(OutboundFetchFailure.TooLarge, CalendarFeedProblem.TooLarge)]
    [InlineData(OutboundFetchFailure.AddressNotAllowed, CalendarFeedProblem.NotAllowed)]
    public async Task A_fetch_failure_maps_to_a_reason(OutboundFetchFailure failure, CalendarFeedProblem problem)
    {
        _fetcher.Fail(GoogleSecret, new OutboundFetchException(failure));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = GoogleSecret });

        preview.Problem.Should().Be(problem);
    }

    [Fact]
    public async Task Something_that_is_not_a_calendar_says_so()
    {
        _fetcher.Serve(GoogleSecret, "{\"events\": []}", "application/json");

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = GoogleSecret });

        preview.Problem.Should().Be(CalendarFeedProblem.NotACalendar);
    }

    [Fact]
    public async Task A_Google_public_address_that_works_carries_its_note()
    {
        const string publicAddress = "https://calendar.google.com/calendar/ical/en.usa%23holiday%40group.v.calendar.google.com/public/basic.ics";
        _fetcher.Serve(publicAddress, Feed("Holidays in United States"));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = publicAddress });

        preview.IsUsable.Should().BeTrue();
        preview.Note.Should().Be(CalendarFeedLinkNote.GooglePublicAddress);
        preview.Message.Should().Contain("public address");
    }

    [Fact]
    public async Task A_feed_without_a_name_gets_the_providers()
    {
        _fetcher.Serve(OutlookIcs, Feed(name: null));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = OutlookIcs });

        preview.CalendarName.Should().BeNull();
        preview.SuggestedName.Should().Be("Outlook Calendar");
    }

    [Fact]
    public async Task Creating_a_subscription_cleans_up_its_link_too()
    {
        var created = await _service.CreateSubscriptionAsync(new CreateExternalCalendarSubscriptionRequest
        {
            Name = "Work",
            IcsUrl = "  " + OutlookIcs.Replace("calendar.ics", "calendar.html")
        }, Guid.NewGuid());

        created.IcsUrl.Should().Be(OutlookIcs);
    }

    [Fact]
    public async Task Creating_a_subscription_from_a_page_link_is_refused_with_advice()
    {
        var create = () => _service.CreateSubscriptionAsync(new CreateExternalCalendarSubscriptionRequest
        {
            Name = "Work",
            IcsUrl = "https://outlook.office.com/calendar/view/week"
        }, Guid.NewGuid());

        (await create.Should().ThrowAsync<ValidationException>())
            .Which.Errors.Should().ContainSingle().Which.ErrorMessage.Should().Contain("Shared calendars");
    }

    [Fact]
    public async Task A_cancelled_event_is_left_out()
    {
        var soon = DateTime.UtcNow.AddDays(2);
        _fetcher.Serve(GoogleSecret, Feed("Work",
            Event("cancelled", "Cancelled offsite", soon, TimeSpan.FromHours(1), extra: "STATUS:CANCELLED\r\n"),
            Event("kept", "Planning", soon.AddHours(2), TimeSpan.FromHours(1))));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = GoogleSecret });

        preview.UpcomingEvents.Select(e => e.Title).Should().Equal("Planning");
    }

    [Fact]
    public async Task A_moved_instance_replaces_its_slot_instead_of_showing_twice()
    {
        var (first, next) = WeeklySlots();
        var moved = next.AddHours(2);
        _fetcher.Serve(GoogleSecret, Feed("Work",
            Event("weekly", "1:1", first, TimeSpan.FromMinutes(30), "FREQ=WEEKLY"),
            Event("weekly", "1:1 (moved)", moved, TimeSpan.FromMinutes(30),
                extra: $"RECURRENCE-ID:{next:yyyyMMdd'T'HHmmss'Z'}\r\n")));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = GoogleSecret });

        preview.UpcomingEvents.Should().NotContain(e => e.StartTimeUtc == next);
        preview.UpcomingEvents.Should().Contain(e => e.Title == "1:1 (moved)" && e.StartTimeUtc == moved);
        preview.UpcomingEvents.Should().Contain(e => e.Title == "1:1" && e.StartTimeUtc == next.AddDays(7));
    }

    [Fact]
    public async Task A_cancelled_instance_removes_its_slot()
    {
        var (first, next) = WeeklySlots();
        _fetcher.Serve(GoogleSecret, Feed("Work",
            Event("weekly", "1:1", first, TimeSpan.FromMinutes(30), "FREQ=WEEKLY"),
            Event("weekly", "1:1", next, TimeSpan.FromMinutes(30),
                extra: $"RECURRENCE-ID:{next:yyyyMMdd'T'HHmmss'Z'}\r\nSTATUS:CANCELLED\r\n")));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = GoogleSecret });

        preview.UpcomingEvents.Select(e => e.StartTimeUtc).Should().Equal(next.AddDays(7));
    }

    [Fact]
    public async Task An_event_with_a_DURATION_keeps_its_length()
    {
        var soon = DateTime.UtcNow.AddDays(3);
        _fetcher.Serve(GoogleSecret, Feed("Work",
            "BEGIN:VEVENT\r\nUID:duration\r\nSUMMARY:Workshop\r\n" +
            $"DTSTART:{soon:yyyyMMdd'T'HHmmss'Z'}\r\nDURATION:PT1H30M\r\nEND:VEVENT\r\n"));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = GoogleSecret });

        var workshop = preview.UpcomingEvents.Should().ContainSingle().Subject;
        (workshop.EndTimeUtc - workshop.StartTimeUtc).Should().Be(TimeSpan.FromMinutes(90));
    }

    [Theory]
    [InlineData("FREQ=SECONDLY;COUNT=2000000000")]
    [InlineData("FREQ=DAILY;BYHOUR=0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23;BYMINUTE=0,15,30,45")]
    public async Task A_rule_too_costly_to_expand_is_skipped_quickly(string rule)
    {
        var soon = DateTime.UtcNow.AddDays(1);
        _fetcher.Serve(GoogleSecret, Feed("Work",
            Event("costly", "Costly", new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), TimeSpan.FromMinutes(1), rule),
            Event("normal", "Planning", soon, TimeSpan.FromHours(1))));

        var started = System.Diagnostics.Stopwatch.StartNew();
        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = GoogleSecret });

        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        preview.IsUsable.Should().BeTrue();
        preview.UpcomingEvents.Select(e => e.Title).Should().Equal("Planning");
    }

    [Fact]
    public async Task A_long_running_daily_series_still_expands()
    {
        var started20YearsAgo = DateTime.UtcNow.Date.AddYears(-20).AddHours(9);
        _fetcher.Serve(GoogleSecret, Feed("Work",
            Event("daily", "Standup", started20YearsAgo, TimeSpan.FromMinutes(15), "FREQ=DAILY")));

        var preview = await _service.PreviewSubscriptionAsync(new PreviewExternalCalendarRequest { IcsUrl = GoogleSecret });

        preview.UpcomingEvents.Should().ContainSingle()
            .Which.StartTimeUtc.Should().BeAfter(DateTime.UtcNow).And.BeBefore(DateTime.UtcNow.AddDays(1).AddHours(1));
    }

    [Theory]
    [InlineData("webcals://outlook.office365.com/owa/calendar/1b2c3d4e@example.com/a1b2c3d4e5f6/calendar.ics")]
    [InlineData("<" + OutlookIcs + ">")]
    [InlineData("outlook.office365.com/owa/calendar/1b2c3d4e@example.com/a1b2c3d4e5f6/calendar.ics")]
    public async Task Creating_a_subscription_accepts_links_the_clean_up_fixes(string pasted)
    {
        var created = await _service.CreateSubscriptionAsync(new CreateExternalCalendarSubscriptionRequest
        {
            Name = "Work",
            IcsUrl = pasted
        }, Guid.NewGuid());

        created.IcsUrl.Should().Be(OutlookIcs);
    }

    /// <summary>A weekly series that began four weeks ago, and its next occurrence after now.</summary>
    private static (DateTime First, DateTime Next) WeeklySlots()
    {
        var first = DateTime.UtcNow.Date.AddDays(-27).AddHours(15);
        var next = first;
        while (next <= DateTime.UtcNow) next = next.AddDays(7);
        return (first, next);
    }

    private static string Feed(string? name, params string[] events)
    {
        var sb = new StringBuilder("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Test//EN\r\n");
        if (name != null) sb.Append($"X-WR-CALNAME:{name}\r\n");
        foreach (var e in events) sb.Append(e);
        sb.Append("END:VCALENDAR\r\n");
        return sb.ToString();
    }

    private static string Event(string uid, string title, DateTime startUtc, TimeSpan length, string? rule = null,
        string extra = "") =>
        "BEGIN:VEVENT\r\n" +
        $"UID:{uid}\r\n" +
        $"SUMMARY:{title}\r\n" +
        $"DTSTART:{startUtc:yyyyMMdd'T'HHmmss'Z'}\r\n" +
        $"DTEND:{startUtc + length:yyyyMMdd'T'HHmmss'Z'}\r\n" +
        (rule != null ? $"RRULE:{rule}\r\n" : "") +
        extra +
        "END:VEVENT\r\n";

    /// <summary>Serves set answers by URL and records what was asked for; anything unknown is a 404.</summary>
    private sealed class FakeFetcher : IOutboundHttpFetcher
    {
        private readonly Dictionary<string, Func<OutboundFetchResult>> _answers = new();

        public List<string> Requested { get; } = new();

        public void Serve(string url, string body, string contentType = "text/calendar") =>
            _answers[url] = () => new OutboundFetchResult(Encoding.UTF8.GetBytes(body), contentType, new Uri(url));

        public void Fail(string url, OutboundFetchException failure) => _answers[url] = () => throw failure;

        public OutboundFetchFailure? CheckUrl(Uri url) => null;

        public Task<OutboundFetchResult> GetAsync(Uri url, long maxBytes, IReadOnlyDictionary<string, string>? headers = null,
            TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Requested.Add(url.AbsoluteUri);
            return _answers.TryGetValue(url.AbsoluteUri, out var answer)
                ? Task.FromResult(answer())
                : throw new OutboundFetchException(OutboundFetchFailure.HttpError, 404);
        }
    }
}
