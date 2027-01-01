using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.Mapping;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Core.Validators.Calendar;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

public class CalendarEventService : ICalendarEventService
{
    private readonly HomeManagementDbContext _context;
    private readonly IFileUrlService _fileUrlService;
    private readonly IReminderSyncPushService _reminderSyncPush;
    private readonly ILogger<CalendarEventService> _logger;
    private readonly TimeProvider _time;

    // For DI; the other takes a clock
    public CalendarEventService(
        HomeManagementDbContext context,
        IFileUrlService fileUrlService,
        IReminderSyncPushService reminderSyncPush,
        ILogger<CalendarEventService> logger)
        : this(context, fileUrlService, reminderSyncPush, logger, TimeProvider.System)
    {
    }

    public CalendarEventService(
        HomeManagementDbContext context,
        IFileUrlService fileUrlService,
        IReminderSyncPushService reminderSyncPush,
        ILogger<CalendarEventService> logger,
        TimeProvider time)
    {
        _context = context;
        _fileUrlService = fileUrlService;
        _reminderSyncPush = reminderSyncPush;
        _logger = logger;
        _time = time;
    }

    public Task<List<CalendarOccurrenceDto>> GetCalendarEventsAsync(
        CalendarEventFilterRequest filter,
        CancellationToken cancellationToken = default)
        => GetOccurrencesAsync(filter, subscriberId: null, cancellationToken);

    /// <param name="filter">The range, and whose events to include.</param>
    /// <param name="subscriberId">Leaves out calendars subscribed to by any other member.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    private async Task<List<CalendarOccurrenceDto>> GetOccurrencesAsync(
        CalendarEventFilterRequest filter,
        Guid? subscriberId,
        CancellationToken cancellationToken)
    {
        filter = await InUtcAsync(filter, cancellationToken);
        _logger.LogInformation("Getting calendar events from {Start} to {End}", filter.StartDate, filter.EndDate);

        var occurrences = new List<CalendarOccurrenceDto>();

        // 1. Get Famick events that could have occurrences in the range
        var famickEvents = await GetEventsInRangeAsync(filter, cancellationToken);
        var timeZone = await HouseholdTimeZoneAsync(famickEvents, cancellationToken);

        foreach (var evt in famickEvents)
        {
            var expanded = ExpandEventOccurrences(evt, filter.StartDate, filter.EndDate, timeZone);
            occurrences.AddRange(expanded);
        }

        if (occurrences.Count > CalendarLimits.MaxOccurrencesPerResponse)
        {
            _logger.LogWarning("Calendar range {Start} to {End} expands to {Count} occurrences; returning the first {Max}",
                filter.StartDate, filter.EndDate, occurrences.Count, CalendarLimits.MaxOccurrencesPerResponse);
            occurrences = occurrences.OrderBy(o => o.StartTimeUtc).Take(CalendarLimits.MaxOccurrencesPerResponse).ToList();
        }

        // 2. Get external calendar events if requested
        if (filter.IncludeExternalEvents)
        {
            var externalEvents = await GetExternalEventsInRangeAsync(filter, subscriberId, cancellationToken);
            var externalOccurrences = externalEvents.Select(CalendarMapper.ToOccurrenceDto).ToList();

            // Populate owner profile image URLs for external events
            foreach (var (occ, evt) in externalOccurrences.Zip(externalEvents))
            {
                var contact = evt.Subscription?.User?.Contact;
                if (contact != null && !string.IsNullOrEmpty(contact.ProfileImageFileName))
                {
                    occ.OwnerProfileImageUrl = _fileUrlService.GetContactProfileImageUrl(contact.Id, contact.TenantId, contact.ProfileImageFileName);
                }
            }

            occurrences.AddRange(externalOccurrences);
        }

        // Populate member profile image URLs for all occurrences
        PopulateMemberProfileImageUrls(occurrences, famickEvents);

        return occurrences.OrderBy(o => o.StartTimeUtc).ToList();
    }

    public async Task<CalendarEventDto?> GetCalendarEventAsync(
        Guid eventId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Getting calendar event: {EventId}", eventId);

        var evt = await _context.CalendarEvents
            .Include(e => e.CreatedByUser)
            .Include(e => e.Members).ThenInclude(m => m.User).ThenInclude(u => u!.Contact)
            .Include(e => e.Exceptions)
            .FirstOrDefaultAsync(e => e.Id == eventId, cancellationToken);

        if (evt == null)
            return null;

        var dto = CalendarMapper.ToDto(evt);

        // Populate member profile image URLs
        foreach (var memberDto in dto.Members)
        {
            var member = evt.Members.FirstOrDefault(m => m.UserId == memberDto.UserId);
            var contact = member?.User?.Contact;
            if (contact != null && !string.IsNullOrEmpty(contact.ProfileImageFileName))
            {
                memberDto.ProfileImageUrl = _fileUrlService.GetContactProfileImageUrl(contact.Id, contact.TenantId, contact.ProfileImageFileName);
            }
        }

        return dto;
    }

    public async Task<CalendarEventDto> CreateCalendarEventAsync(
        CreateCalendarEventRequest request,
        Guid createdByUserId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Creating calendar event: {Title}", request.Title);

        var evt = CalendarMapper.FromCreateRequest(request);
        evt.Id = Guid.NewGuid();
        evt.CreatedByUserId = createdByUserId;

        // Ensure the creator is included as Involved
        if (request.Members.All(m => m.UserId != createdByUserId))
        {
            request.Members.Insert(0, new CalendarEventMemberRequest
            {
                UserId = createdByUserId,
                ParticipationType = ParticipationType.Involved
            });
        }

        // Add members
        foreach (var memberReq in request.Members)
        {
            evt.Members.Add(new CalendarEventMember
            {
                Id = Guid.NewGuid(),
                CalendarEventId = evt.Id,
                UserId = memberReq.UserId,
                ParticipationType = memberReq.ParticipationType
            });
        }

        _context.CalendarEvents.Add(evt);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Calendar event created: {Id}", evt.Id);
        RefreshReminders(evt.TenantId);

        return (await GetCalendarEventAsync(evt.Id, cancellationToken))!;
    }

    public async Task<CalendarEventDto> UpdateCalendarEventAsync(
        Guid eventId,
        UpdateCalendarEventRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Updating calendar event: {EventId}, Scope: {Scope}", eventId, request.EditScope);

        var evt = await _context.CalendarEvents
            .Include(e => e.Members)
            .Include(e => e.Exceptions)
            .FirstOrDefaultAsync(e => e.Id == eventId, cancellationToken);

        if (evt == null)
            throw new EntityNotFoundException(nameof(CalendarEvent), eventId);

        var isRecurring = !string.IsNullOrEmpty(evt.RecurrenceRule);

        if (isRecurring && request.EditScope.HasValue)
        {
            switch (request.EditScope.Value)
            {
                case RecurrenceEditScope.ThisOccurrence:
                    await UpdateSingleOccurrence(evt, request, cancellationToken);
                    break;

                case RecurrenceEditScope.ThisAndFuture:
                    await UpdateThisAndFuture(evt, request, cancellationToken);
                    break;

                case RecurrenceEditScope.EntireSeries:
                    UpdateEntireSeries(evt, request);
                    break;
            }
        }
        else
        {
            // Non-recurring event: direct update
            UpdateEntireSeries(evt, request);
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Calendar event updated: {Id}", eventId);
        RefreshReminders(evt.TenantId);

        return (await GetCalendarEventAsync(eventId, cancellationToken))!;
    }

    public async Task DeleteCalendarEventAsync(
        Guid eventId,
        DeleteCalendarEventRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Deleting calendar event: {EventId}, Scope: {Scope}", eventId, request.EditScope);

        var evt = await _context.CalendarEvents
            .Include(e => e.Members)
            .Include(e => e.Exceptions)
            .FirstOrDefaultAsync(e => e.Id == eventId, cancellationToken);

        if (evt == null)
            throw new EntityNotFoundException(nameof(CalendarEvent), eventId);

        var isRecurring = !string.IsNullOrEmpty(evt.RecurrenceRule);

        if (isRecurring && request.EditScope.HasValue)
        {
            switch (request.EditScope.Value)
            {
                case RecurrenceEditScope.ThisOccurrence:
                    if (!request.OccurrenceStartTimeUtc.HasValue)
                        throw new ArgumentException("OccurrenceStartTimeUtc is required for ThisOccurrence delete");

                    evt.Exceptions.Add(new CalendarEventException
                    {
                        Id = Guid.NewGuid(),
                        CalendarEventId = eventId,
                        OriginalStartTimeUtc = request.OccurrenceStartTimeUtc.Value,
                        IsDeleted = true
                    });
                    break;

                case RecurrenceEditScope.ThisAndFuture:
                    if (!request.OccurrenceStartTimeUtc.HasValue)
                        throw new ArgumentException("OccurrenceStartTimeUtc is required for ThisAndFuture delete");

                    evt.RecurrenceEndDate = request.OccurrenceStartTimeUtc.Value.AddSeconds(-1);
                    break;

                case RecurrenceEditScope.EntireSeries:
                    _context.CalendarEvents.Remove(evt);
                    break;
            }
        }
        else
        {
            // Non-recurring or no scope: hard delete
            _context.CalendarEvents.Remove(evt);
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Calendar event deleted: {Id}", eventId);
        RefreshReminders(evt.TenantId);
    }

    /// <summary>
    /// Devices schedule event reminders for themselves, so a change to an event tells them to refresh
    /// (cloud: silent push; self-hosted: no-op). Not awaited: the change is saved, and doesn't wait
    /// on push delivery.
    /// </summary>
    private void RefreshReminders(Guid tenantId) => _ = _reminderSyncPush.NotifyRemindersChangedAsync(tenantId);

    public Task<List<CalendarOccurrenceDto>> GetUpcomingEventsAsync(
        int days = 7,
        Guid? userId = null,
        CancellationToken cancellationToken = default)
        => GetUpcomingAsync(
            days, userId is { } id ? [id] : [], subscriberId: null, includeSubscribedCalendars: true, cancellationToken);

    public Task<List<CalendarOccurrenceDto>> GetUpcomingEventsForMemberAsync(
        Guid memberId,
        int days = 7,
        bool includeSubscribedCalendars = true,
        CancellationToken cancellationToken = default)
        => GetUpcomingAsync(days, userIds: [], memberId, includeSubscribedCalendars, cancellationToken);

    private async Task<List<CalendarOccurrenceDto>> GetUpcomingAsync(
        int days,
        List<Guid> userIds,
        Guid? subscriberId,
        bool includeSubscribedCalendars,
        CancellationToken cancellationToken)
    {
        // An all-day event lasts its whole date where the household is, but one from a subscribed
        // calendar is stored at UTC midnight, so in the US it ends hours before the household's day
        // does. The range starts a day early, and what's over is dropped by the household's date.
        var now = _time.GetUtcNow().UtcDateTime;
        var filter = new CalendarEventFilterRequest
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(days),
            UserIds = userIds,
            IncludeExternalEvents = includeSubscribedCalendars
        };

        var occurrences = await GetOccurrencesAsync(filter, subscriberId, cancellationToken);
        var zone = await TenantTimeZoneAsync(cancellationToken);
        var today = HouseholdTimeZone.LocalDate(now, zone);

        // In the order of the days they fall on, so today's all-day events come with today
        return occurrences
            .Where(o => o.IsAllDay ? AllDayDates(o, zone).Last >= today : o.EndTimeUtc > now)
            .OrderBy(o => o.IsAllDay ? AllDayDates(o, zone).First : HouseholdTimeZone.LocalDate(o.StartTimeUtc, zone))
            .ThenBy(o => o.StartTimeUtc)
            .ToList();
    }

    /// <summary>
    /// The household-local dates an all-day occurrence covers. A Famick occurrence with an
    /// original start is one of a series.
    /// </summary>
    private static (DateOnly First, DateOnly Last) AllDayDates(CalendarOccurrenceDto occurrence, TimeZoneInfo zone) =>
        AllDaySpan.Of(occurrence.StartTimeUtc, occurrence.EndTimeUtc, occurrence.IsExternal,
            isRecurring: occurrence.OriginalStartTimeUtc.HasValue, zone);

    #region Private Methods - Query

    private async Task<List<CalendarEvent>> GetEventsInRangeAsync(
        CalendarEventFilterRequest filter,
        CancellationToken cancellationToken)
    {
        var query = _context.CalendarEvents
            .Include(e => e.Members).ThenInclude(m => m.User).ThenInclude(u => u!.Contact)
            .Include(e => e.Exceptions)
            .AsQueryable();

        // Non-recurring events: start time falls within range OR end time falls within range
        // Recurring events: start time is before range end (occurrences could fall within)
        query = query.Where(e =>
            // Non-recurring: overlaps with the range
            (string.IsNullOrEmpty(e.RecurrenceRule) && e.StartTimeUtc < filter.EndDate && e.EndTimeUtc > filter.StartDate) ||
            // Recurring: series starts before range end and hasn't ended before range start
            (!string.IsNullOrEmpty(e.RecurrenceRule) && e.StartTimeUtc < filter.EndDate &&
             (!e.RecurrenceEndDate.HasValue || e.RecurrenceEndDate.Value > filter.StartDate)));

        // Filter by user IDs if specified
        if (filter.UserIds.Count > 0)
        {
            query = query.Where(e => e.Members.Any(m => filter.UserIds.Contains(m.UserId)));
        }

        return await query.ToListAsync(cancellationToken);
    }

    private async Task<List<ExternalCalendarEvent>> GetExternalEventsInRangeAsync(
        CalendarEventFilterRequest filter,
        Guid? subscriberId,
        CancellationToken cancellationToken)
    {
        var query = _context.ExternalCalendarEvents
            .Include(e => e.Subscription).ThenInclude(s => s!.User).ThenInclude(u => u!.Contact)
            .Where(e => e.Subscription!.IsActive)
            .Where(e => e.StartTimeUtc < filter.EndDate && e.EndTimeUtc > filter.StartDate);

        // Filter by user IDs if specified (external subscriptions belong to specific users)
        if (filter.UserIds.Count > 0)
        {
            query = query.Where(e => filter.UserIds.Contains(e.Subscription!.UserId));
        }

        if (subscriberId is { } subscriber)
        {
            query = query.Where(e => e.Subscription!.UserId == subscriber);
        }

        return await query.OrderBy(e => e.StartTimeUtc).ToListAsync(cancellationToken);
    }

    #endregion

    #region Private Methods - Range

    /// <summary>
    /// The range in UTC. A date or time given without a zone (<c>?startDate=2026-12-01</c>) is the
    /// household's wall clock, so a date is the start of that day where the household is; the
    /// database takes only UTC for these columns.
    /// </summary>
    private async Task<CalendarEventFilterRequest> InUtcAsync(
        CalendarEventFilterRequest filter, CancellationToken cancellationToken)
    {
        if (filter.StartDate.Kind == DateTimeKind.Utc && filter.EndDate.Kind == DateTimeKind.Utc)
            return filter;

        var zone = filter.StartDate.Kind == DateTimeKind.Unspecified || filter.EndDate.Kind == DateTimeKind.Unspecified
            ? await TenantTimeZoneAsync(cancellationToken)
            : TimeZoneInfo.Utc;
        return new CalendarEventFilterRequest
        {
            StartDate = ToUtc(filter.StartDate, zone),
            EndDate = ToUtc(filter.EndDate, zone),
            UserIds = filter.UserIds,
            IncludeExternalEvents = filter.IncludeExternalEvents
        };
    }

    /// <summary>
    /// A time in UTC: as it is when it says UTC, from the server's clock when it says local, and
    /// otherwise as a wall-clock time in <paramref name="zone"/>.
    /// </summary>
    public static DateTime ToUtc(DateTime value, TimeZoneInfo zone) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        // A time the clocks skip over (the hour lost in spring) reads as the hour after it
        _ => TimeZoneInfo.ConvertTimeToUtc(zone.IsInvalidTime(value) ? value.AddHours(1) : value, zone),
    };

    private async Task<TimeZoneInfo> TenantTimeZoneAsync(CancellationToken cancellationToken)
    {
        var tenantId = _context.EffectiveTenantId;
        if (tenantId == null)
            return TimeZoneInfo.Utc;

        var timeZoneId = await _context.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => t.TimeZoneId)
            .FirstOrDefaultAsync(cancellationToken);
        return RecurrenceExpander.ResolveTimeZone(timeZoneId);
    }

    #endregion

    #region Private Methods - Recurrence Expansion

    /// <summary>
    /// The time zone a household's series repeat in. The events all belong to one household, so
    /// the first one names it; with none there is nothing to expand.
    /// </summary>
    private async Task<TimeZoneInfo> HouseholdTimeZoneAsync(
        IReadOnlyList<CalendarEvent> events, CancellationToken cancellationToken)
    {
        if (!events.Any(e => !string.IsNullOrEmpty(e.RecurrenceRule)))
            return TimeZoneInfo.Utc;

        var tenantId = events[0].TenantId;
        var timeZoneId = await _context.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => t.TimeZoneId)
            .FirstOrDefaultAsync(cancellationToken);
        return RecurrenceExpander.ResolveTimeZone(timeZoneId);
    }

    private List<CalendarOccurrenceDto> ExpandEventOccurrences(
        CalendarEvent evt,
        DateTime rangeStart,
        DateTime rangeEnd,
        TimeZoneInfo timeZone)
    {
        var occurrences = new List<CalendarOccurrenceDto>();

        if (string.IsNullOrEmpty(evt.RecurrenceRule))
        {
            // Non-recurring: single occurrence
            occurrences.Add(BuildOccurrenceDto(evt, evt.StartTimeUtc, evt.EndTimeUtc, null));
            return occurrences;
        }

        var eventDuration = evt.EndTimeUtc - evt.StartTimeUtc;

        foreach (var occurrenceStart in RecurrenceExpander.OccurrenceStarts(evt, rangeStart, rangeEnd, _logger, timeZone))
        {
            // Check for exceptions
            if (RecurrenceExpander.FindException(evt.Exceptions, occurrenceStart) is { } exception)
            {
                if (exception.IsDeleted)
                    continue; // Skip deleted occurrences

                // Apply overrides
                var overrideStart = exception.OverrideStartTimeUtc ?? occurrenceStart;
                var overrideEnd = exception.OverrideEndTimeUtc ?? overrideStart.Add(eventDuration);

                occurrences.Add(new CalendarOccurrenceDto
                {
                    EventId = evt.Id,
                    Title = exception.OverrideTitle ?? evt.Title,
                    Description = exception.OverrideDescription ?? evt.Description,
                    Location = exception.OverrideLocation ?? evt.Location,
                    StartTimeUtc = overrideStart,
                    EndTimeUtc = overrideEnd,
                    IsAllDay = exception.OverrideIsAllDay ?? evt.IsAllDay,
                    Color = evt.Color,
                    IsExternal = false,
                    OriginalStartTimeUtc = occurrenceStart,
                    Members = evt.Members.Select(CalendarMapper.ToMemberDto).ToList()
                });
            }
            else
            {
                var occurrenceEnd = occurrenceStart.Add(eventDuration);
                occurrences.Add(BuildOccurrenceDto(evt, occurrenceStart, occurrenceEnd, occurrenceStart));
            }
        }

        return occurrences;
    }

    private CalendarOccurrenceDto BuildOccurrenceDto(
        CalendarEvent evt,
        DateTime startTimeUtc,
        DateTime endTimeUtc,
        DateTime? originalStartTimeUtc)
    {
        return new CalendarOccurrenceDto
        {
            EventId = evt.Id,
            Title = evt.Title,
            Description = evt.Description,
            Location = evt.Location,
            StartTimeUtc = startTimeUtc,
            EndTimeUtc = endTimeUtc,
            IsAllDay = evt.IsAllDay,
            Color = evt.Color,
            IsExternal = false,
            OriginalStartTimeUtc = originalStartTimeUtc,
            Members = evt.Members.Select(CalendarMapper.ToMemberDto).ToList()
        };
    }

    #endregion

    #region Private Methods - Scope-Aware Updates

    private void UpdateEntireSeries(CalendarEvent evt, UpdateCalendarEventRequest request)
    {
        evt.Title = request.Title;
        evt.Description = request.Description;
        evt.Location = request.Location;
        evt.StartTimeUtc = request.StartTimeUtc;
        evt.EndTimeUtc = request.EndTimeUtc;
        evt.IsAllDay = request.IsAllDay;
        evt.RecurrenceRule = request.RecurrenceRule;
        evt.RecurrenceEndDate = request.RecurrenceEndDate;
        evt.ReminderMinutesBefore = request.ReminderMinutesBefore;
        evt.Color = request.Color;

        // Sync members: remove old, add new
        SyncMembers(evt, request.Members);
    }

    private async Task UpdateSingleOccurrence(
        CalendarEvent evt,
        UpdateCalendarEventRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.OccurrenceStartTimeUtc.HasValue)
            throw new ArgumentException("OccurrenceStartTimeUtc is required for ThisOccurrence edit");

        var originalStart = request.OccurrenceStartTimeUtc.Value;

        // Check if an exception already exists for this occurrence, including one saved under the
        // start it had when series were expanded in UTC.
        var existing = RecurrenceExpander.FindException(evt.Exceptions, originalStart);

        if (existing != null)
        {
            // Update existing exception
            existing.OverrideTitle = request.Title;
            existing.OverrideDescription = request.Description;
            existing.OverrideLocation = request.Location;
            existing.OverrideStartTimeUtc = request.StartTimeUtc;
            existing.OverrideEndTimeUtc = request.EndTimeUtc;
            existing.OverrideIsAllDay = request.IsAllDay;
            existing.IsDeleted = false;
        }
        else
        {
            // Create new exception
            evt.Exceptions.Add(new CalendarEventException
            {
                Id = Guid.NewGuid(),
                CalendarEventId = evt.Id,
                OriginalStartTimeUtc = originalStart,
                IsDeleted = false,
                OverrideTitle = request.Title,
                OverrideDescription = request.Description,
                OverrideLocation = request.Location,
                OverrideStartTimeUtc = request.StartTimeUtc,
                OverrideEndTimeUtc = request.EndTimeUtc,
                OverrideIsAllDay = request.IsAllDay
            });
        }
    }

    private async Task UpdateThisAndFuture(
        CalendarEvent evt,
        UpdateCalendarEventRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.OccurrenceStartTimeUtc.HasValue)
            throw new ArgumentException("OccurrenceStartTimeUtc is required for ThisAndFuture edit");

        // Cap the original series just before this occurrence
        evt.RecurrenceEndDate = request.OccurrenceStartTimeUtc.Value.AddSeconds(-1);

        // Remove exceptions that fall on or after the split point (one saved under the occurrence's
        // UTC-expanded start can sit up to an hour before it)
        var futureExceptions = evt.Exceptions
            .Where(ex => ex.OriginalStartTimeUtc >= request.OccurrenceStartTimeUtc.Value - RecurrenceExpander.ExceptionTolerance)
            .ToList();
        foreach (var ex in futureExceptions)
        {
            _context.CalendarEventExceptions.Remove(ex);
        }

        // Create a new event for the future portion
        var newEvent = CalendarMapper.FromUpdateRequest(request);
        newEvent.Id = Guid.NewGuid();
        newEvent.CreatedByUserId = evt.CreatedByUserId;
        newEvent.TenantId = evt.TenantId;

        // Add members to the new event
        foreach (var memberReq in request.Members)
        {
            newEvent.Members.Add(new CalendarEventMember
            {
                Id = Guid.NewGuid(),
                CalendarEventId = newEvent.Id,
                UserId = memberReq.UserId,
                ParticipationType = memberReq.ParticipationType
            });
        }

        _context.CalendarEvents.Add(newEvent);
    }

    private void SyncMembers(CalendarEvent evt, List<CalendarEventMemberRequest> requestedMembers)
    {
        var requestedUserIds = requestedMembers.Select(r => r.UserId).ToHashSet();
        var existingByUserId = evt.Members.ToDictionary(m => m.UserId);

        // Remove members no longer in the request
        var toRemove = evt.Members.Where(m => !requestedUserIds.Contains(m.UserId)).ToList();
        foreach (var member in toRemove)
        {
            evt.Members.Remove(member);
            _context.CalendarEventMembers.Remove(member);
        }

        // Update existing members or add new ones
        foreach (var memberReq in requestedMembers)
        {
            if (existingByUserId.TryGetValue(memberReq.UserId, out var existing))
            {
                existing.ParticipationType = memberReq.ParticipationType;
            }
            else
            {
                evt.Members.Add(new CalendarEventMember
                {
                    Id = Guid.NewGuid(),
                    CalendarEventId = evt.Id,
                    UserId = memberReq.UserId,
                    ParticipationType = memberReq.ParticipationType
                });
            }
        }
    }

    #endregion

    #region Private Methods - Profile Images

    private void PopulateMemberProfileImageUrls(
        List<CalendarOccurrenceDto> occurrences,
        List<CalendarEvent> famickEvents)
    {
        // Build a lookup of userId -> profile image URL to avoid duplicate token generation
        var profileImageUrls = new Dictionary<Guid, string>();

        foreach (var evt in famickEvents)
        {
            foreach (var member in evt.Members)
            {
                if (profileImageUrls.ContainsKey(member.UserId)) continue;

                var contact = member.User?.Contact;
                if (contact != null && !string.IsNullOrEmpty(contact.ProfileImageFileName))
                {
                    var url = _fileUrlService.GetContactProfileImageUrl(contact.Id, contact.TenantId, contact.ProfileImageFileName);
                    if (url != null)
                        profileImageUrls[member.UserId] = url;
                }
            }
        }

        foreach (var occ in occurrences)
        {
            foreach (var memberDto in occ.Members)
            {
                if (profileImageUrls.TryGetValue(memberDto.UserId, out var url))
                {
                    memberDto.ProfileImageUrl = url;
                }
            }
        }
    }

    #endregion
}
