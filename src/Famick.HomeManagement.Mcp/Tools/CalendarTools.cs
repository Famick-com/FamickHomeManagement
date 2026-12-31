using System.ComponentModel;
using System.Globalization;
using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Mcp.Authentication;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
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

    [McpServerTool(
        Name = "create_calendar_event",
        Title = "Create a calendar event",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Puts an event on the household's calendar, which every member sees. The member who connected this assistant is the one taking part: other members, and events that repeat, have to be added in the app.")]
    [Authorize(Policy = McpPolicies.Write)]
    public static async Task<CreatedEventResult> CreateCalendarEvent(
        ICalendarEventService events,
        HouseholdCalendar calendar,
        IValidator<CreateCalendarEventRequest> validator,
        McpChangeLog changes,
        ClaimsPrincipal user,
        [Description("What the event is.")] string title,
        [Description("When it starts, in the household's own time: YYYY-MM-DDTHH:MM, such as 2026-03-14T18:30. For an all-day event, just the date.")] string start,
        [Description("When it ends, written the same way as start. For an all-day event, its last day. If left out, it lasts an hour, or the one day.")] string? end = null,
        [Description("Where it is, such as an address.")] string? location = null,
        [Description("Anything else to know about it.")] string? description = null,
        [Description("How many minutes before it starts to remind the member, up to 10080 (a week). No reminder if left out.")] int? reminderMinutesBefore = null,
        CancellationToken cancellationToken = default)
    {
        var day = await calendar.TodayAsync(cancellationToken);
        var (startUtc, endUtc, allDay) = Span(start, end, day);

        var request = new CreateCalendarEventRequest
        {
            Title = title.Trim(),
            Description = ToolInput.Text(description, "description", 5000),
            Location = ToolInput.Text(location, "location", 500),
            StartTimeUtc = startUtc,
            EndTimeUtc = endUtc,
            IsAllDay = allDay,
            ReminderMinutesBefore = reminderMinutesBefore
        };
        await ToolInput.CheckAsync(validator, request, cancellationToken);

        var created = await events.CreateCalendarEventAsync(request, user.MemberId(), CancellationToken.None);
        await changes.RecordAsync(user, "create_calendar_event", nameof(CalendarEvent), created.Id);

        // The event ends just as its last day does, or at a time on it
        var lastDay = DateOnly.FromDateTime(day.Local(created.EndTimeUtc).AddTicks(-1).DateTime);
        var startsAt = day.Local(created.StartTimeUtc);
        return new CreatedEventResult(
            created.Id, created.Title, created.IsAllDay, DateOnly.FromDateTime(startsAt.DateTime), lastDay,
            created.IsAllDay ? null : startsAt, created.IsAllDay ? null : day.Local(created.EndTimeUtc),
            created.Location, created.ReminderMinutesBefore);
    }

    private static (DateTime StartUtc, DateTime EndUtc, bool AllDay) Span(string start, string? end, HouseholdDay day)
    {
        if (Date(start) is { } firstDay)
        {
            var lastDay = string.IsNullOrWhiteSpace(end)
                ? firstDay
                : Date(end) ?? throw new McpException("start is a date, so end has to be one too, as YYYY-MM-DD.");
            if (lastDay < firstDay)
            {
                throw new McpException("The event ends before it starts.");
            }
            // As the apps keep one: from midnight on its first day to the midnight after its last
            return (
                HouseholdTimeZone.ToUtc(Near(firstDay, day), TimeOnly.MinValue, day.Zone),
                HouseholdTimeZone.ToUtc(Near(lastDay, day).AddDays(1), TimeOnly.MinValue, day.Zone),
                true);
        }

        var startUtc = Time(start, nameof(start), day);
        return (startUtc, string.IsNullOrWhiteSpace(end) ? startUtc.AddHours(1) : Time(end, nameof(end), day), false);
    }

    private static DateOnly? Date(string text) =>
        DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    /// <summary>
    /// A time is the household's, however it's written, unless it says how far it is from UTC. An
    /// assistant that was told otherwise may still send that, and then it means the instant it names.
    /// </summary>
    private static DateTime Time(string text, string name, HouseholdDay day)
    {
        if (DateTime.TryParseExact(
                text.Trim(), ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return HouseholdTimeZone.ToUtc(Near(DateOnly.FromDateTime(local), day), TimeOnly.FromDateTime(local), day.Zone);
        }
        if (DateTimeOffset.TryParseExact(
                text.Trim(), ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant))
        {
            Near(DateOnly.FromDateTime(instant.UtcDateTime), day);
            return instant.UtcDateTime;
        }
        throw new McpException($"{name} has to be written as YYYY-MM-DDTHH:MM, or as YYYY-MM-DD for an all-day event.");
    }

    private static DateOnly Near(DateOnly date, HouseholdDay day) =>
        date >= day.Today.AddYears(-10) && date <= day.Today.AddYears(10)
            ? date
            : throw new McpException("Give a date within ten years of today.");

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

public sealed record CreatedEventResult(
    Guid EventId,
    string Title,
    bool AllDay,
    DateOnly FirstDay,
    DateOnly LastDay,
    [property: Description("When it starts, in the household's time. Empty for an all-day event.")] DateTimeOffset? Start,
    [property: Description("When it ends, in the household's time. Empty for an all-day event.")] DateTimeOffset? End,
    string? Location,
    int? ReminderMinutesBefore);
