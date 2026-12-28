using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Famick.HomeManagement.Shared.Tests.Unit.Calendar;

/// <summary>
/// A subscribed calendar's all-day events are DATE values, stored at UTC midnight of their date,
/// which is what lets the calendars place them by their UTC date.
/// </summary>
public class FeedRecurrenceAllDayTests
{
    private static readonly DateTime From = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Before = new(2027, 7, 1, 0, 0, 0, DateTimeKind.Utc);

    private static List<FeedInstance> Expand(string events)
    {
        var calendar = Ical.Net.Calendar.Load(
            "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//test//EN\r\n" + events + "END:VCALENDAR\r\n")!;
        return FeedRecurrence.Expand(calendar, From, Before, 100, keepSinglesOutsideWindow: false, NullLogger.Instance).ToList();
    }

    [Fact]
    public void Every_occurrence_of_a_weekly_all_day_series_is_at_UTC_midnight_across_the_clock_change()
    {
        // Sundays from 7 March 2027, across the US change on the 14th
        var instances = Expand(
            "BEGIN:VEVENT\r\nUID:bins\r\nSUMMARY:Bins\r\nDTSTART;VALUE=DATE:20270307\r\nDTEND;VALUE=DATE:20270308\r\n" +
            "RRULE:FREQ=WEEKLY;COUNT=6\r\nEND:VEVENT\r\n");

        instances.Should().HaveCount(6);
        instances.Should().OnlyContain(i => i.IsAllDay
            && i.StartTimeUtc.Kind == DateTimeKind.Utc
            && i.StartTimeUtc.TimeOfDay == TimeSpan.Zero
            && i.EndTimeUtc == i.StartTimeUtc.AddDays(1));
        instances.Select(i => i.StartTimeUtc.Day).Should().Equal(7, 14, 21, 28, 4, 11);
    }

    [Fact]
    public void A_moved_occurrence_of_an_all_day_series_is_at_UTC_midnight_of_its_new_date()
    {
        // The 14th moved to Monday the 15th
        var instances = Expand(
            "BEGIN:VEVENT\r\nUID:bins\r\nSUMMARY:Bins\r\nDTSTART;VALUE=DATE:20270307\r\nDTEND;VALUE=DATE:20270308\r\n" +
            "RRULE:FREQ=WEEKLY;COUNT=3\r\nEND:VEVENT\r\n" +
            "BEGIN:VEVENT\r\nUID:bins\r\nSUMMARY:Bins (moved)\r\nRECURRENCE-ID;VALUE=DATE:20270314\r\n" +
            "DTSTART;VALUE=DATE:20270315\r\nDTEND;VALUE=DATE:20270316\r\nEND:VEVENT\r\n");

        instances.Should().OnlyContain(i => i.StartTimeUtc.Kind == DateTimeKind.Utc && i.StartTimeUtc.TimeOfDay == TimeSpan.Zero);
        instances.Select(i => (i.Title, i.StartTimeUtc.Day)).Should().BeEquivalentTo(new[]
        {
            ("Bins", 7), ("Bins (moved)", 15), ("Bins", 21)
        });
    }
}
