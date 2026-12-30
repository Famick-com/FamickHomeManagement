using System.ComponentModel;
using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Mcp.Authentication;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace Famick.HomeManagement.Mcp.Tools;

[McpServerToolType]
public class CalendarTools
{
    /// <remarks>
    /// A member's subscribed calendars are often from work. The app shows them to the household, but
    /// an assistant passes what it reads to another company, so it gets only those its own member
    /// subscribed to, and none when asked to leave them out, as on a speaker the household shares.
    /// </remarks>
    [McpServerTool(
        Name = "calendar_upcoming",
        Title = "Get upcoming events",
        ReadOnly = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists upcoming events on the household's calendar, and on calendars the member who connected this assistant has subscribed to. Other members' subscribed calendars are left out, so don't take a gap to mean another member is free.")]
    [Authorize(Policy = McpPolicies.Read)]
    public static async Task<CalendarResult> CalendarUpcoming(
        ICalendarEventService events,
        HouseholdCalendar calendar,
        ClaimsPrincipal user,
        [Description(ToolLimits.DaysDescription)] int days = 7,
        [Description("Set to false to leave out the member's subscribed calendars, for example when others may hear or see the answer.")] bool includeSubscribedCalendars = true,
        CancellationToken cancellationToken = default)
    {
        var day = await calendar.TodayAsync(cancellationToken);
        var until = day.Today.AddDays(ToolLimits.Days(days));

        // The service's range ends at this time of day, and a day is an hour longer when the clocks go
        // back, so it's asked for more than the days wanted
        var upcoming = await events.GetUpcomingEventsForMemberAsync(
            user.MemberId(), ToolLimits.Days(days) + 2, includeSubscribedCalendars, cancellationToken);
        var results = upcoming.Select(e => ToResult(e, day)).Where(e => e.FirstDay <= until).ToList();
        return new CalendarResult(day.Today, until, results.Take(ToolLimits.MaxResults).ToList(), results.Count);
    }

    private static CalendarEventResult ToResult(CalendarOccurrenceDto e, HouseholdDay day)
    {
        var members = Names(e, ParticipationType.Involved);
        var aware = Names(e, ParticipationType.Aware);
        if (e.IsAllDay)
        {
            var (first, last) = AllDaySpan.Of(
                e.StartTimeUtc, e.EndTimeUtc, e.IsExternal, isRecurring: e.OriginalStartTimeUtc.HasValue, day.Zone);
            return new CalendarEventResult(e.EventId, e.Title, true, first, last, null, null, e.Location, members, aware, e.IsExternal);
        }

        var start = day.Local(e.StartTimeUtc);
        var end = day.Local(e.EndTimeUtc);
        // One that ends at midnight is over with the day before
        var lastDay = end > start ? end.AddTicks(-1) : end;
        return new CalendarEventResult(
            e.EventId, e.Title, false, DateOnly.FromDateTime(start.DateTime), DateOnly.FromDateTime(lastDay.DateTime),
            start, end, e.Location, members, aware, e.IsExternal);
    }

    private static List<string> Names(CalendarOccurrenceDto e, ParticipationType participation) =>
        e.Members.Where(m => m.ParticipationType == participation).Select(m => m.UserDisplayName).ToList();
}

public sealed record CalendarResult(
    DateOnly Today,
    DateOnly Until,
    IReadOnlyList<CalendarEventResult> Events,
    [property: Description(ToolLimits.TotalDescription)] int Total);

public sealed record CalendarEventResult(
    Guid EventId,
    string Title,
    bool AllDay,
    DateOnly FirstDay,
    DateOnly LastDay,
    [property: Description("When it starts, in the household's time. Empty for an all-day event.")] DateTimeOffset? Start,
    [property: Description("When it ends, in the household's time. Empty for an all-day event.")] DateTimeOffset? End,
    string? Location,
    [property: Description("The members taking part.")] IReadOnlyList<string> Members,
    [property: Description("Members it's shown to who aren't taking part, so it doesn't make them busy.")] IReadOnlyList<string> AlsoAware,
    [property: Description("Whether it's from a calendar the member subscribed to. Such an event can't be changed here.")] bool FromSubscribedCalendar);
