using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using ICalEvent = Ical.Net.CalendarComponents.CalendarEvent;
using Ical.Net.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

public class CalendarFeedService : ICalendarFeedService
{
    private readonly HomeManagementDbContext _context;
    private readonly ILogger<CalendarFeedService> _logger;

    // Feed includes events from 30 days ago to 90 days ahead
    private const int PastDays = 30;
    private const int FutureDays = 90;

    public CalendarFeedService(
        HomeManagementDbContext context,
        ILogger<CalendarFeedService> logger)
    {
        _context = context;
        _logger = logger;
    }

    public async Task<List<UserCalendarIcsTokenDto>> GetTokensAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var tokens = await _context.UserCalendarIcsTokens
            .Where(t => t.UserId == userId)
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync(cancellationToken);

        return tokens.Select(MapToDto).ToList();
    }

    public async Task<UserCalendarIcsTokenDto> CreateTokenAsync(
        CreateIcsTokenRequest request,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var secret = FeedTokens.Generate();
        var token = new UserCalendarIcsToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TokenHash = FeedTokens.Hash(secret),
            IsRevoked = false,
            Label = request.Label
        };

        _context.UserCalendarIcsTokens.Add(token);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created ICS token {TokenId} for user {UserId}", token.Id, userId);

        // The only time the token is available: only its hash is kept.
        var dto = MapToDto(token);
        dto.Token = secret;
        return dto;
    }

    public async Task RevokeTokenAsync(
        Guid tokenId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        // A token belongs to the person who made it; anyone else gets the same answer as for a
        // token that doesn't exist.
        var token = await _context.UserCalendarIcsTokens
            .FirstOrDefaultAsync(t => t.Id == tokenId && t.UserId == userId, cancellationToken);

        if (token == null)
            throw new EntityNotFoundException(nameof(UserCalendarIcsToken), tokenId);

        token.IsRevoked = true;
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Revoked ICS token {TokenId}", tokenId);
    }

    public async Task DeleteTokenAsync(
        Guid tokenId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        // A token belongs to the person who made it; anyone else gets the same answer as for a
        // token that doesn't exist.
        var token = await _context.UserCalendarIcsTokens
            .FirstOrDefaultAsync(t => t.Id == tokenId && t.UserId == userId, cancellationToken);

        if (token == null)
            throw new EntityNotFoundException(nameof(UserCalendarIcsToken), tokenId);

        _context.UserCalendarIcsTokens.Remove(token);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Deleted ICS token {TokenId}", tokenId);
    }

    public async Task<string?> GenerateIcsFeedAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        // Look up token WITHOUT tenant query filter (unauthenticated request). The feed stops when
        // its owner is deactivated or the household is, not only when the token is revoked.
        var tokenHash = FeedTokens.Hash(token);
        var tokenEntity = await _context.UserCalendarIcsTokens
            .IgnoreQueryFilters()
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash
                && !t.IsRevoked
                && t.User!.IsActive
                && _context.Tenants.IgnoreQueryFilters().Any(h => h.Id == t.TenantId && h.IsActive),
                cancellationToken);

        if (tokenEntity == null)
        {
            _logger.LogWarning("ICS feed requested with invalid or revoked token");
            return null;
        }

        var userId = tokenEntity.UserId;
        var tenantId = tokenEntity.TenantId;
        var now = DateTime.UtcNow;
        var rangeStart = now.AddDays(-PastDays);
        var rangeEnd = now.AddDays(FutureDays);

        // Build the iCalendar
        var calendar = new Calendar();
        calendar.Properties.Add(new CalendarProperty("X-WR-CALNAME", "Famick Home Calendar"));
        calendar.Properties.Add(new CalendarProperty("X-WR-TIMEZONE", "UTC"));
        calendar.ProductId = "-//Famick//Home Management//EN";

        // Add calendar events where user is a member
        await AddCalendarEventsAsync(calendar, tenantId, userId, rangeStart, rangeEnd, cancellationToken);

        // Serialize to ICS string
        var serializer = new CalendarSerializer();
        return serializer.SerializeToString(calendar);
    }

    #region Private Methods

    /// <summary>
    /// An all-day event's date in the household's zone: the local midnight nearest its stored
    /// start. Its stored start is midnight where it was made, so the UTC date is a day early east
    /// of UTC.
    /// </summary>
    private static DateOnly AllDayDate(DateTime startUtc, TimeZoneInfo timeZone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(startUtc, DateTimeKind.Utc), timeZone).AddHours(12));

    private static int AllDayLength(Domain.Entities.CalendarEvent evt) =>
        Math.Max(1, (int)Math.Round((evt.EndTimeUtc - evt.StartTimeUtc).TotalDays));

    /// <summary>
    /// The start of the occurrence a deleted exception belongs to, as the series now expands.
    /// </summary>
    private DateTime OccurrenceFor(Domain.Entities.CalendarEvent evt, CalendarEventException exception, TimeZoneInfo timeZone)
    {
        var around = exception.OriginalStartTimeUtc;
        var tolerance = RecurrenceExpander.ExceptionTolerance;
        var match = RecurrenceExpander
            .OccurrenceStarts(evt, around - tolerance - tolerance, around + tolerance + tolerance, _logger, timeZone)
            .Where(start => (start - around).Duration() <= tolerance)
            .OrderBy(start => (start - around).Duration())
            .Select(start => (DateTime?)start)
            .FirstOrDefault();
        return match ?? around;
    }

    private async Task AddCalendarEventsAsync(
        Calendar calendar,
        Guid tenantId,
        Guid userId,
        DateTime rangeStart,
        DateTime rangeEnd,
        CancellationToken cancellationToken)
    {
        var events = await _context.CalendarEvents
            .IgnoreQueryFilters()
            .Include(e => e.Members).ThenInclude(m => m.User)
            .Include(e => e.Exceptions)
            .Where(e => e.TenantId == tenantId)
            .Where(e => e.Members.Any(m => m.UserId == userId))
            .Where(e =>
                // Non-recurring: overlaps range
                (string.IsNullOrEmpty(e.RecurrenceRule) && e.StartTimeUtc < rangeEnd && e.EndTimeUtc > rangeStart) ||
                // Recurring: series starts before range end
                (!string.IsNullOrEmpty(e.RecurrenceRule) && e.StartTimeUtc < rangeEnd &&
                 (!e.RecurrenceEndDate.HasValue || e.RecurrenceEndDate.Value > rangeStart)))
            .ToListAsync(cancellationToken);

        // Dates and series follow the household's clock: an all-day event is its local date, and a
        // series carries the household's TZID so subscribers repeat it by local time and a 6pm
        // practice stays at 6pm when the clocks change.
        var timeZoneId = await _context.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => t.TimeZoneId)
            .FirstOrDefaultAsync(cancellationToken);
        var timeZone = RecurrenceExpander.ResolveTimeZone(timeZoneId);
        var zoneAdded = false;

        foreach (var evt in events)
        {
            var isSeries = !string.IsNullOrEmpty(evt.RecurrenceRule);
            var localTimes = isSeries && !evt.IsAllDay && timeZone != TimeZoneInfo.Utc;
            if (localTimes && !zoneAdded)
            {
                calendar.AddTimeZone(timeZone.Id);
                zoneAdded = true;
            }

            var icalEvent = new ICalEvent
            {
                Uid = evt.Id.ToString(),
                Summary = evt.Title,
                Description = evt.Description,
                Location = evt.Location,
                DtStart = evt.IsAllDay
                    ? new CalDateTime(AllDayDate(evt.StartTimeUtc, timeZone))
                    : localTimes
                        ? RecurrenceExpander.InZone(evt.StartTimeUtc, timeZone)
                        : new CalDateTime(evt.StartTimeUtc, "UTC"),
                DtEnd = evt.IsAllDay
                    ? new CalDateTime(AllDayDate(evt.StartTimeUtc, timeZone).AddDays(AllDayLength(evt)))
                    : localTimes
                        ? RecurrenceExpander.InZone(evt.EndTimeUtc, timeZone)
                        : new CalDateTime(evt.EndTimeUtc, "UTC"),
                Created = new CalDateTime(evt.CreatedAt, "UTC"),
                LastModified = new CalDateTime(evt.UpdatedAt ?? evt.CreatedAt, "UTC")
            };

            // A refused or malformed rule leaves just the first occurrence in the feed.
            var pattern = string.IsNullOrEmpty(evt.RecurrenceRule) ? null : RecurrenceExpander.TryParse(evt, _logger);
            if (pattern != null)
            {
                icalEvent.RecurrenceRules.Add(pattern);

                // Add UNTIL if there's a recurrence end date
                if (evt.RecurrenceEndDate.HasValue)
                {
                    var rule = icalEvent.RecurrenceRules[0];
                    rule.Until = new CalDateTime(evt.RecurrenceEndDate.Value, "UTC");
                }
            }

            // Add exceptions as EXDATE entries for deleted occurrences, in the same form as DTSTART
            // and at the occurrence's start as now expanded (an exception saved while series were
            // expanded in UTC can sit an hour off it).
            if (pattern != null)
            {
                foreach (var exception in evt.Exceptions.Where(ex => ex.IsDeleted))
                {
                    var occurrence = OccurrenceFor(evt, exception, timeZone);
                    icalEvent.ExceptionDates.Add(evt.IsAllDay
                        ? new CalDateTime(AllDayDate(occurrence, timeZone))
                        : localTimes
                            ? RecurrenceExpander.InZone(occurrence, timeZone)
                            : new CalDateTime(occurrence, "UTC"));
                }
            }

            // Add reminder as VALARM
            if (evt.ReminderMinutesBefore.HasValue)
            {
                var alarm = new Alarm
                {
                    Action = AlarmAction.Display,
                    Description = evt.Title,
                    Trigger = new Trigger(-Duration.FromMinutes(evt.ReminderMinutesBefore.Value))
                };
                icalEvent.Alarms.Add(alarm);
            }

            // Add members as ATTENDEE entries with email addresses
            foreach (var member in evt.Members)
            {
                if (member.User == null || string.IsNullOrEmpty(member.User.Email))
                    continue;

                var attendee = new Attendee
                {
                    CommonName = $"{member.User.FirstName} {member.User.LastName}".Trim(),
                    Value = new Uri($"mailto:{member.User.Email}"),
                    Rsvp = member.ParticipationType == ParticipationType.Involved
                };
                icalEvent.Attendees.Add(attendee);
            }

            calendar.Events.Add(icalEvent);
        }

        _logger.LogDebug("Added {Count} calendar events to ICS feed for user {UserId}", events.Count, userId);
    }

    private static UserCalendarIcsTokenDto MapToDto(UserCalendarIcsToken token)
    {
        return new UserCalendarIcsTokenDto
        {
            Id = token.Id,
            Label = token.Label,
            IsRevoked = token.IsRevoked,
            CreatedAt = token.CreatedAt
        };
    }

    #endregion
}
