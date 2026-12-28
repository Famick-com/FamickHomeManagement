using Famick.HomeManagement.UI.Services;
using FluentAssertions;

namespace Famick.HomeManagement.Shared.Tests.Unit.UI;

public class CalendarDayTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeZoneInfo Honolulu = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Honolulu");
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    [Fact]
    public void ASubscribedAllDayEvent_ShowsOnItsDate_NotTheEveningBefore()
    {
        // New Year's Day from a feed is stored at UTC midnight: 7 PM on Dec 31 in New York.
        var newYearsDay = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        CalendarDay.Of(newYearsDay, isAllDay: true, isExternal: true, NewYork).Should().Be(new DateTime(2027, 1, 1));
        CalendarDay.Of(newYearsDay, isAllDay: true, isExternal: true, Honolulu).Should().Be(new DateTime(2027, 1, 1));
        CalendarDay.Of(newYearsDay, isAllDay: true, isExternal: true, Berlin).Should().Be(new DateTime(2027, 1, 1));
    }

    [Fact]
    public void AnAllDayEventMadeInFamick_ShowsOnItsDate()
    {
        // Local midnight, sent as UTC
        var localMidnight = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 1, 18, 0, 0, 0), NewYork);

        CalendarDay.Of(localMidnight, isAllDay: true, isExternal: false, NewYork).Should().Be(new DateTime(2027, 1, 18));
    }

    [Fact]
    public void AnAllDayEventMadeAtAnEasternMidnight_ShowsOnItsDateInAPacificBrowser()
    {
        var losAngeles = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var easternMidnight = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 1, 18, 0, 0, 0), NewYork);

        CalendarDay.Of(easternMidnight, isAllDay: true, isExternal: false, losAngeles).Should().Be(new DateTime(2027, 1, 18));
    }

    [Fact]
    public void AnAllDayEventSavedWithAnAfternoonTimeLeftOver_StaysOnItsDate()
    {
        // Saved at 2 PM on the 18th, before the dialog dropped the hidden time
        var afternoon = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 1, 18, 14, 0, 0), NewYork);

        CalendarDay.Of(afternoon, isAllDay: true, isExternal: false, NewYork).Should().Be(new DateTime(2027, 1, 18));
    }

    [Fact]
    public void AnAllDayEventOnTheDayTheClocksChange_ShowsOnThatDay()
    {
        // 1 November 2026, local midnight while still on daylight time
        var fallBack = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 11, 1, 0, 0, 0), NewYork);

        CalendarDay.Of(fallBack, isAllDay: true, isExternal: false, NewYork).Should().Be(new DateTime(2026, 11, 1));
    }

    [Fact]
    public void ATimedEvent_ShowsOnTheLocalDateItStarts()
    {
        // 8 PM on Dec 31 in New York is already Jan 1 in UTC.
        var newYearsEve = new DateTime(2027, 1, 1, 1, 0, 0, DateTimeKind.Utc);

        CalendarDay.Of(newYearsEve, isAllDay: false, isExternal: true, NewYork).Should().Be(new DateTime(2026, 12, 31));
        CalendarDay.Of(newYearsEve, isAllDay: false, isExternal: false, NewYork).Should().Be(new DateTime(2026, 12, 31));
    }

    [Fact]
    public void AStartReadWithoutAKind_IsTakenAsUtc()
    {
        var unspecified = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

        CalendarDay.Of(unspecified, isAllDay: true, isExternal: true, NewYork).Should().Be(new DateTime(2027, 1, 1));
        CalendarDay.Of(unspecified, isAllDay: false, isExternal: false, NewYork).Should().Be(new DateTime(2026, 12, 31));
    }
}
