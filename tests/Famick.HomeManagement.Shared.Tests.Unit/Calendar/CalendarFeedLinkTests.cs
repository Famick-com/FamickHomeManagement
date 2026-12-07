using Famick.HomeManagement.Shared.Calendar;
using FluentAssertions;

namespace Famick.HomeManagement.Shared.Tests.Unit.Calendar;

/// <summary>
/// Pasted calendar links are cleaned up the same way everywhere: webcal made https, Outlook's HTML
/// link swapped for its ICS link, and links that can't be a feed caught before anything is fetched.
/// </summary>
public class CalendarFeedLinkTests
{
    private const string GoogleSecret =
        "https://calendar.google.com/calendar/ical/alex%40example.com/private-0123456789abcdef/basic.ics";
    private const string OutlookIcs =
        "https://outlook.office365.com/owa/calendar/1b2c3d4e@example.com/a1b2c3d4e5f6/calendar.ics";

    [Fact]
    public void A_Google_secret_address_is_used_as_it_is()
    {
        var link = CalendarFeedLink.Parse(GoogleSecret);

        link.IsUsable.Should().BeTrue();
        link.Url.Should().Be(GoogleSecret);
        link.Provider.Should().Be(CalendarFeedProvider.Google);
        link.Note.Should().BeNull();
        link.WasRewritten.Should().BeFalse();
    }

    [Fact]
    public void A_Google_public_address_is_usable_but_noted()
    {
        var link = CalendarFeedLink.Parse(
            "https://calendar.google.com/calendar/ical/alex%40example.com/public/basic.ics");

        link.IsUsable.Should().BeTrue();
        link.Note.Should().Be(CalendarFeedLinkNote.GooglePublicAddress);
    }

    [Theory]
    [InlineData("https://calendar.google.com/calendar/u/0/r")]
    [InlineData("https://calendar.google.com/calendar/u/0/r/settings/calendar/YWxleA")]
    [InlineData("https://calendar.google.com/calendar/embed?src=alex%40example.com&ctz=America%2FNew_York")]
    [InlineData("https://calendar.google.com/calendar/u/0?cid=YWxleEBleGFtcGxlLmNvbQ")]
    public void A_Google_Calendar_page_is_not_a_feed(string url)
    {
        var link = CalendarFeedLink.Parse(url);

        link.IsUsable.Should().BeFalse();
        link.Problem.Should().Be(CalendarFeedProblem.PageNotFeed);
        link.Provider.Should().Be(CalendarFeedProvider.Google);
    }

    [Fact]
    public void An_Outlook_HTML_link_becomes_its_ICS_link()
    {
        var link = CalendarFeedLink.Parse(OutlookIcs.Replace("calendar.ics", "calendar.html"));

        link.IsUsable.Should().BeTrue();
        link.Url.Should().Be(OutlookIcs);
        link.Provider.Should().Be(CalendarFeedProvider.Microsoft);
        link.WasRewritten.Should().BeTrue();
    }

    [Theory]
    [InlineData(OutlookIcs)]
    [InlineData("https://outlook.live.com/owa/calendar/00000000-0000-0000-0000-000000000000/a1b2c3/cid-ABC/calendar.ics")]
    public void An_Outlook_ICS_link_is_used_as_it_is(string url)
    {
        var link = CalendarFeedLink.Parse(url);

        link.IsUsable.Should().BeTrue();
        link.Url.Should().Be(url);
        link.Provider.Should().Be(CalendarFeedProvider.Microsoft);
    }

    [Theory]
    [InlineData("https://outlook.office.com/calendar/view/week")]
    [InlineData("https://outlook.office.com/calendar/options/calendar/SharedCalendars")]
    [InlineData("https://outlook.live.com/mail/0/")]
    public void An_Outlook_page_is_not_a_feed(string url)
    {
        CalendarFeedLink.Parse(url).Problem.Should().Be(CalendarFeedProblem.PageNotFeed);
    }

    [Fact]
    public void Webcal_becomes_https()
    {
        var link = CalendarFeedLink.Parse("webcal://p42-caldav.icloud.com/published/2/MTIzNDU2");

        link.Url.Should().Be("https://p42-caldav.icloud.com/published/2/MTIzNDU2");
        link.Provider.Should().Be(CalendarFeedProvider.ICloud);
        link.WasRewritten.Should().BeTrue();
    }

    [Fact]
    public void The_iCloud_web_app_is_not_a_feed()
    {
        CalendarFeedLink.Parse("https://www.icloud.com/calendar/").Problem
            .Should().Be(CalendarFeedProblem.PageNotFeed);
    }

    [Theory]
    [InlineData("  " + GoogleSecret + "\n")]
    [InlineData("<" + GoogleSecret + ">")]
    [InlineData("\"" + GoogleSecret + "\"")]
    public void Spaces_and_wrapping_are_trimmed(string pasted)
    {
        CalendarFeedLink.Parse(pasted).Url.Should().Be(GoogleSecret);
    }

    [Fact]
    public void A_provider_link_without_its_scheme_gets_https()
    {
        var link = CalendarFeedLink.Parse(OutlookIcs["https://".Length..]);

        link.Url.Should().Be(OutlookIcs);
        link.WasRewritten.Should().BeTrue();
    }

    [Fact]
    public void Any_other_https_feed_is_used_as_it_is()
    {
        var link = CalendarFeedLink.Parse("https://school.example.org/calendar/events.ics");

        link.IsUsable.Should().BeTrue();
        link.Provider.Should().Be(CalendarFeedProvider.Other);
    }

    [Theory]
    [InlineData(null, CalendarFeedProblem.Empty)]
    [InlineData("   ", CalendarFeedProblem.Empty)]
    [InlineData("my work calendar", CalendarFeedProblem.NotALink)]
    [InlineData("ftp://example.org/cal.ics", CalendarFeedProblem.UnsupportedScheme)]
    [InlineData("mailto:alex@example.com", CalendarFeedProblem.UnsupportedScheme)]
    public void Text_that_is_not_a_feed_link_says_why(string? pasted, CalendarFeedProblem problem)
    {
        var link = CalendarFeedLink.Parse(pasted);

        link.IsUsable.Should().BeFalse();
        link.Problem.Should().Be(problem);
    }

    [Fact]
    public void Every_problem_has_advice()
    {
        foreach (var problem in Enum.GetValues<CalendarFeedProblem>())
        foreach (var provider in Enum.GetValues<CalendarFeedProvider>())
            CalendarFeedAdvice.Describe(problem, provider).Should().NotBeNullOrWhiteSpace();
    }
}
