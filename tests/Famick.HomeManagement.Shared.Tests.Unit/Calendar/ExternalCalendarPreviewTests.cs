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

    private static string Feed(string? name, params string[] events)
    {
        var sb = new StringBuilder("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Test//EN\r\n");
        if (name != null) sb.Append($"X-WR-CALNAME:{name}\r\n");
        foreach (var e in events) sb.Append(e);
        sb.Append("END:VCALENDAR\r\n");
        return sb.ToString();
    }

    private static string Event(string uid, string title, DateTime startUtc, TimeSpan length, string? rule = null) =>
        "BEGIN:VEVENT\r\n" +
        $"UID:{uid}\r\n" +
        $"SUMMARY:{title}\r\n" +
        $"DTSTART:{startUtc:yyyyMMdd'T'HHmmss'Z'}\r\n" +
        $"DTEND:{startUtc + length:yyyyMMdd'T'HHmmss'Z'}\r\n" +
        (rule != null ? $"RRULE:{rule}\r\n" : "") +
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
