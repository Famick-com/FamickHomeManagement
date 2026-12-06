using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Validators.Calendar;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using FluentValidation;
using FluentValidation.Results;
using Famick.HomeManagement.Shared.Calendar;
using Ical.Net;
using Ical.Net.DataTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Famick.HomeManagement.Infrastructure.Services;

public class ExternalCalendarService : IExternalCalendarService
{
    private readonly HomeManagementDbContext _context;
    private static readonly CreateExternalCalendarSubscriptionRequestValidator CreateValidator = new();

    private readonly IOutboundHttpFetcher _fetcher;
    private readonly ILogger<ExternalCalendarService> _logger;
    private readonly CalendarSettings _settings;

    public ExternalCalendarService(
        HomeManagementDbContext context,
        IOutboundHttpFetcher fetcher,
        IOptions<CalendarSettings> settings,
        ILogger<ExternalCalendarService> logger)
    {
        _context = context;
        _fetcher = fetcher;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<List<ExternalCalendarSubscriptionDto>> GetSubscriptionsAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var subscriptions = await _context.ExternalCalendarSubscriptions
            .Where(s => s.UserId == userId)
            .Include(s => s.Events)
            .OrderBy(s => s.Name)
            .ToListAsync(cancellationToken);

        return subscriptions.Select(MapToDto).ToList();
    }

    public async Task<ExternalCalendarSubscriptionDto?> GetSubscriptionAsync(
        Guid subscriptionId,
        CancellationToken cancellationToken = default)
    {
        var subscription = await _context.ExternalCalendarSubscriptions
            .Include(s => s.Events)
            .FirstOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken);

        return subscription == null ? null : MapToDto(subscription);
    }

    public async Task<ExternalCalendarSubscriptionDto> CreateSubscriptionAsync(
        CreateExternalCalendarSubscriptionRequest request,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        // Same clean-up the preview does, so a link pasted from anywhere is treated alike. It runs
        // before validation: the validator only knows http, https and webcal, and would refuse a
        // webcals:// link or one wrapped in <> that the clean-up handles.
        var link = CalendarFeedLink.Parse(request.IcsUrl);
        if (!link.IsUsable)
        {
            throw new ValidationException(new[]
            {
                new ValidationFailure(nameof(request.IcsUrl), CalendarFeedAdvice.Describe(link.Problem!.Value, link.Provider))
            });
        }

        var icsUrl = link.Url!;

        // The controller does not run validators, so the service does, on the cleaned-up link.
        await CreateValidator.ValidateAndThrowAsync(new CreateExternalCalendarSubscriptionRequest
        {
            Name = request.Name,
            IcsUrl = icsUrl,
            Color = request.Color,
            SyncIntervalMinutes = request.SyncIntervalMinutes
        }, cancellationToken);
        if (_fetcher.CheckUrl(new Uri(icsUrl)) is not null)
        {
            throw new ValidationException(new[]
            {
                new ValidationFailure(nameof(request.IcsUrl),
                    "ICS URL must be an http or https address on a standard port")
            });
        }

        // Check max subscriptions per user
        var currentCount = await _context.ExternalCalendarSubscriptions
            .CountAsync(s => s.UserId == userId, cancellationToken);

        if (currentCount >= _settings.MaxExternalCalendarsPerUser)
        {
            throw new InvalidOperationException(
                $"Maximum of {_settings.MaxExternalCalendarsPerUser} external calendar subscriptions per user reached.");
        }

        var subscription = new ExternalCalendarSubscription
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Name = request.Name,
            IcsUrl = icsUrl,
            Color = NormalizeColor(request.Color),
            SyncIntervalMinutes = request.SyncIntervalMinutes,
            IsActive = true
        };

        _context.ExternalCalendarSubscriptions.Add(subscription);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created external calendar subscription {Id} for user {UserId}: {Name}",
            subscription.Id, userId, subscription.Name);

        return MapToDto(subscription);
    }

    public async Task<ExternalCalendarSubscriptionDto> UpdateSubscriptionAsync(
        Guid subscriptionId,
        UpdateExternalCalendarSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        var subscription = await _context.ExternalCalendarSubscriptions
            .Include(s => s.Events)
            .FirstOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken);

        if (subscription == null)
            throw new EntityNotFoundException(nameof(ExternalCalendarSubscription), subscriptionId);

        subscription.Name = request.Name;
        subscription.Color = NormalizeColor(request.Color);
        subscription.IsActive = request.IsActive;
        subscription.SyncIntervalMinutes = request.SyncIntervalMinutes;

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Updated external calendar subscription {Id}", subscriptionId);

        return MapToDto(subscription);
    }

    public async Task DeleteSubscriptionAsync(
        Guid subscriptionId,
        CancellationToken cancellationToken = default)
    {
        var subscription = await _context.ExternalCalendarSubscriptions
            .Include(s => s.Events)
            .FirstOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken);

        if (subscription == null)
            throw new EntityNotFoundException(nameof(ExternalCalendarSubscription), subscriptionId);

        // EF Cascade delete will handle the events
        _context.ExternalCalendarSubscriptions.Remove(subscription);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Deleted external calendar subscription {Id} with {EventCount} events",
            subscriptionId, subscription.Events.Count);
    }

    public async Task SyncSubscriptionAsync(
        Guid subscriptionId,
        CancellationToken cancellationToken = default)
    {
        var subscription = await _context.ExternalCalendarSubscriptions
            .Include(s => s.Events)
            .FirstOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken);

        if (subscription == null)
            throw new EntityNotFoundException(nameof(ExternalCalendarSubscription), subscriptionId);

        await SyncSingleSubscriptionAsync(subscription, cancellationToken);
    }

    public async Task SyncDueSubscriptionsAsync(
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;

        // Find active subscriptions that are due for sync
        var dueSubscriptions = await _context.ExternalCalendarSubscriptions
            .Include(s => s.Events)
            .Where(s => s.IsActive)
            .Where(s => !s.LastSyncedAt.HasValue ||
                        s.LastSyncedAt.Value.AddMinutes(s.SyncIntervalMinutes) <= now)
            .ToListAsync(cancellationToken);

        _logger.LogInformation("Found {Count} external calendar subscription(s) due for sync", dueSubscriptions.Count);

        foreach (var subscription in dueSubscriptions)
        {
            if (cancellationToken.IsCancellationRequested) break;

            try
            {
                await SyncSingleSubscriptionAsync(subscription, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to sync subscription {Id}: {Name}",
                    subscription.Id, subscription.Name);
            }
        }
    }

    /// <summary>How many upcoming occurrences a preview shows, and how far ahead it looks for them.</summary>
    private const int PreviewEventCount = 5;
    private static readonly TimeSpan PreviewWindow = TimeSpan.FromDays(60);

    public async Task<ExternalCalendarPreviewDto> PreviewSubscriptionAsync(
        PreviewExternalCalendarRequest request,
        CancellationToken cancellationToken = default)
    {
        var link = CalendarFeedLink.Parse(request.IcsUrl);
        var preview = new ExternalCalendarPreviewDto
        {
            IcsUrl = link.Url,
            LinkWasRewritten = link.WasRewritten,
            Provider = link.Provider,
            Note = link.Note,
            SuggestedName = CalendarFeedAdvice.SuggestedName(link.Provider)
        };

        if (!link.IsUsable)
            return Refuse(preview, link.Problem!.Value);

        var url = new Uri(link.Url!);
        if (_fetcher.CheckUrl(url) is not null)
            return Refuse(preview, CalendarFeedProblem.NotAllowed);

        OutboundFetchResult result;
        try
        {
            result = await _fetcher.GetAsync(url, _settings.MaxIcsFeedBytes, cancellationToken: cancellationToken);
        }
        catch (OutboundFetchException ex)
        {
            _logger.LogInformation("Calendar preview fetch failed: {Failure} {Status}", ex.Failure, ex.StatusCode);
            return Refuse(preview, ProblemFor(ex));
        }

        var text = Decode(result.Body);
        if (!text.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
        {
            // A provider that won't share a calendar answers with its sign-in or error page.
            var webPage = (result.ContentType?.Contains("html", StringComparison.OrdinalIgnoreCase) ?? false)
                          || text.TrimStart().StartsWith('<');
            return Refuse(preview, webPage ? CalendarFeedProblem.NotPublished : CalendarFeedProblem.NotACalendar);
        }

        Calendar? calendar;
        try
        {
            calendar = Calendar.Load(text);
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Calendar preview could not parse the feed");
            calendar = null;
        }

        if (calendar == null)
            return Refuse(preview, CalendarFeedProblem.NotACalendar);

        var name = calendar.Properties.FirstOrDefault(p => p.Name == "X-WR-CALNAME")?.Value?.ToString()?.Trim();
        preview.IsUsable = true;
        preview.CalendarName = string.IsNullOrEmpty(name) ? null : name;
        preview.EventCount = calendar.Events.Count;
        preview.UpcomingEvents = UpcomingOccurrences(calendar, DateTime.UtcNow);
        if (link.Note is { } note)
            preview.Message = CalendarFeedAdvice.Describe(note);

        return preview;
    }

    #region Private Methods

    private static ExternalCalendarPreviewDto Refuse(ExternalCalendarPreviewDto preview, CalendarFeedProblem problem)
    {
        preview.IsUsable = false;
        preview.Problem = problem;
        preview.Message = CalendarFeedAdvice.Describe(problem, preview.Provider);
        return preview;
    }

    private static CalendarFeedProblem ProblemFor(OutboundFetchException ex) => ex.Failure switch
    {
        OutboundFetchFailure.HttpError => ex.StatusCode switch
        {
            401 or 403 => CalendarFeedProblem.NotPublished,
            404 or 410 => CalendarFeedProblem.NotFound,
            _ => CalendarFeedProblem.Unreachable
        },
        OutboundFetchFailure.UrlNotAllowed or OutboundFetchFailure.AddressNotAllowed => CalendarFeedProblem.NotAllowed,
        OutboundFetchFailure.TooLarge => CalendarFeedProblem.TooLarge,
        OutboundFetchFailure.TimedOut => CalendarFeedProblem.TimedOut,
        _ => CalendarFeedProblem.Unreachable
    };

    private static string Decode(byte[] body)
    {
        // RFC 5545 makes UTF-8 the default; honour a BOM if the feed has one.
        using var reader = new StreamReader(new MemoryStream(body), System.Text.Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// The most days a feed's repeating event may run back from now before it's skipped. A feed is
    /// untrusted, and Ical.Net walks a rule from its DTSTART, synchronously and beyond the reach of
    /// cancellation, so a rule is only expanded when that walk is known to be short: at most one
    /// occurrence a day (<see cref="CanExpand"/>) for no more than this many days.
    /// </summary>
    private const int MaxRecurrenceDays = 50_000;

    /// <summary>
    /// The next occurrences across the feed, soonest first, expanding repeating events so a weekly
    /// meeting shows its next date rather than the day it was first scheduled. Each series
    /// contributes at most its next occurrence. A moved instance (an override with a RECURRENCE-ID)
    /// takes the place of the slot it replaces; cancelled events and instances are left out; and a
    /// rule that can't be expanded within a small budget is skipped.
    /// </summary>
    private List<ExternalCalendarPreviewEventDto> UpcomingOccurrences(Calendar calendar, DateTime nowUtc)
    {
        var from = new CalDateTime(nowUtc, "UTC");
        var before = new CalDateTime(nowUtc + PreviewWindow, "UTC");
        var upcoming = new List<ExternalCalendarPreviewEventDto>();

        // Slots a sibling component replaces or cancels, by series UID and original start.
        var replaced = calendar.Events
            .Where(e => e.RecurrenceId != null && !string.IsNullOrEmpty(e.Uid))
            .Select(e => (e.Uid!, e.RecurrenceId!.AsUtc))
            .ToHashSet();

        foreach (var icalEvent in calendar.Events)
        {
            if (IsCancelled(icalEvent) || icalEvent.DtStart == null)
                continue;

            try
            {
                if (!CanExpand(icalEvent, nowUtc))
                {
                    _logger.LogDebug("Calendar preview skipped a repeating event outside the expansion budget");
                    continue;
                }

                var isOverride = icalEvent.RecurrenceId != null;
                var next = icalEvent.GetOccurrences(from)
                    .TakeWhileBefore(before)
                    .FirstOrDefault(o => isOverride
                        || string.IsNullOrEmpty(icalEvent.Uid)
                        || !replaced.Contains((icalEvent.Uid, o.Period.StartTime.AsUtc)));
                if (next == null)
                    continue;

                var start = next.Period.StartTime.AsUtc;
                var length = Length(icalEvent);
                upcoming.Add(new ExternalCalendarPreviewEventDto
                {
                    Title = icalEvent.Summary ?? "(No Title)",
                    StartTimeUtc = start,
                    EndTimeUtc = start + (length < TimeSpan.Zero ? TimeSpan.Zero : length),
                    IsAllDay = icalEvent.IsAllDay
                });
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Calendar preview skipped an event that would not expand");
            }
        }

        return upcoming.OrderBy(e => e.StartTimeUtc).Take(PreviewEventCount).ToList();
    }

    private static bool IsCancelled(Ical.Net.CalendarComponents.CalendarEvent icalEvent) =>
        string.Equals(icalEvent.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether expanding the event's rules is cheap enough to do on a request: no rule repeats more
    /// than daily or multiplies by hour, minute or second, and the series starts within
    /// <see cref="MaxRecurrenceDays"/> of now. A single event always is.
    /// </summary>
    private static bool CanExpand(Ical.Net.CalendarComponents.CalendarEvent icalEvent, DateTime nowUtc)
    {
        if (icalEvent.RecurrenceRules.Count == 0)
            return true;

        if ((nowUtc - icalEvent.DtStart!.AsUtc).TotalDays > MaxRecurrenceDays)
            return false;

        return icalEvent.RecurrenceRules.All(rule =>
            rule.Frequency >= FrequencyType.Daily
            && rule.ByHour.Count == 0
            && rule.ByMinute.Count == 0
            && rule.BySecond.Count == 0);
    }

    /// <summary>
    /// How long one occurrence lasts: to DTEND, or for DURATION, or a day for an all-day event with
    /// neither.
    /// </summary>
    private static TimeSpan Length(Ical.Net.CalendarComponents.CalendarEvent icalEvent)
    {
        if (icalEvent.DtEnd != null)
            return icalEvent.DtEnd.AsUtc - icalEvent.DtStart!.AsUtc;
        if (icalEvent.Duration is { } duration)
            return duration.ToTimeSpanUnspecified();
        return icalEvent.IsAllDay ? TimeSpan.FromDays(1) : TimeSpan.Zero;
    }

    private async Task SyncSingleSubscriptionAsync(
        ExternalCalendarSubscription subscription,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Syncing external calendar: {Id} ({Name}) from {Url}",
            subscription.Id, subscription.Name, subscription.IcsUrl);

        try
        {
            // Fetch the ICS feed
            var icsContent = await FetchIcsFeedAsync(subscription.IcsUrl, cancellationToken);

            // Parse the ICS content
            var calendar = Calendar.Load(icsContent);

            if (calendar?.Events == null || calendar.Events.Count == 0)
            {
                _logger.LogWarning("No events found in ICS feed for subscription {Id}", subscription.Id);
                subscription.LastSyncedAt = DateTime.UtcNow;
                subscription.LastSyncStatus = "Success (0 events)";
                await _context.SaveChangesAsync(cancellationToken);
                return;
            }

            // Build a lookup of existing events by ExternalUid
            var existingEvents = subscription.Events.ToDictionary(e => e.ExternalUid, e => e);
            var processedUids = new HashSet<string>();

            // TODO: Attendee-to-household-member resolution for ICS subscriptions
            //
            // When this is implemented, the ICS ATTENDEE entries should be resolved
            // against household members to populate CalendarEventMember relationships.
            // This mirrors the logic already implemented in the mobile app's
            // CalendarSyncOrchestrator.ResolveAttendees() for device calendar sync.
            //
            // Implementation steps:
            //
            // 1. SCHEMA: Add a join table or fields to link ExternalCalendarEvent to household members.
            //    Option A: Add a new ExternalCalendarEventMember entity (ExternalCalendarEventId, UserId,
            //              ParticipationType) mirroring CalendarEventMember.
            //    Option B: Store resolved member data as JSON on ExternalCalendarEvent (simpler but less queryable).
            //    Option C: Promote matching external events to first-class CalendarEvent records with members
            //              (most powerful but changes the read-only contract of external events).
            //
            // 2. ATTENDEE EXTRACTION: For each icalEvent in the loop below, read attendees:
            //    - icalEvent.Attendees is a List<Attendee> (Ical.Net)
            //    - Attendee.Value is a Uri ("mailto:email@example.com") -> extract email
            //    - Attendee.CommonName is the display name (CN parameter)
            //    - Attendee.Role determines participation:
            //        "REQ-PARTICIPANT" or "CHAIR" -> Required -> ParticipationType.Involved
            //        "OPT-PARTICIPANT" -> Optional -> ParticipationType.Aware
            //        "NON-PARTICIPANT" -> skip or Aware
            //
            // 3. MATCHING: For each attendee, match against household Users by:
            //    a. Email match (primary, case-insensitive): User.Email == attendee email
            //    b. Display name fallback (case-insensitive): "{User.FirstName} {User.LastName}" == attendee.CommonName
            //    Load users once per sync cycle via _context.Users.Where(u => u.TenantId == tenantId && u.IsActive)
            //
            // 4. MATCHED MEMBERS: Add to the event's member list with the resolved ParticipationType.
            //    Deduplicate by UserId (an attendee may appear in multiple roles).
            //
            // 5. UNMATCHED ATTENDEES: Store as a text field on ExternalCalendarEvent (e.g., ExternalAttendees)
            //    formatted as "Name (required), Name (optional)" for display in the UI.
            //    This ensures all attendee information is preserved even when no household match exists.
            //
            // 6. DISPLAY: Update CalendarEventService.GetCalendarEventsAsync to include resolved members
            //    on external event occurrences (currently Members is always empty for external events).
            //    The CalendarOccurrenceDto.Members list would be populated from the join table.
            //
            // 7. AVAILABILITY: Resolved household members on external events should be included in
            //    CalendarAvailabilityService.GetFreeBusyAsync for the Involved participation type,
            //    consistent with how Famick CalendarEvent members work.
            //
            // Reference implementation: CalendarSyncOrchestrator.ResolveAttendees() in
            //   src/Famick.HomeManagement.Mobile/Services/CalendarSyncOrchestrator.cs
            //   (in the famick-mobile repository)

            foreach (var icalEvent in calendar.Events)
            {
                var uid = icalEvent.Uid;
                if (string.IsNullOrEmpty(uid)) continue;

                processedUids.Add(uid);

                var startTimeUtc = icalEvent.DtStart?.AsUtc ?? DateTime.MinValue;
                var endTimeUtc = icalEvent.DtEnd?.AsUtc ?? startTimeUtc;
                var isAllDay = icalEvent.IsAllDay;
                var title = icalEvent.Summary ?? "(No Title)";

                if (existingEvents.TryGetValue(uid, out var existing))
                {
                    // Update existing event
                    existing.Title = title;
                    existing.StartTimeUtc = startTimeUtc;
                    existing.EndTimeUtc = endTimeUtc;
                    existing.IsAllDay = isAllDay;
                }
                else
                {
                    // Create new event
                    var newEvent = new ExternalCalendarEvent
                    {
                        Id = Guid.NewGuid(),
                        SubscriptionId = subscription.Id,
                        ExternalUid = uid,
                        Title = title,
                        StartTimeUtc = startTimeUtc,
                        EndTimeUtc = endTimeUtc,
                        IsAllDay = isAllDay
                    };
                    _context.ExternalCalendarEvents.Add(newEvent);
                }
            }

            // Remove events that are no longer in the feed
            var toRemove = subscription.Events
                .Where(e => !processedUids.Contains(e.ExternalUid))
                .ToList();
            foreach (var evt in toRemove)
            {
                _context.ExternalCalendarEvents.Remove(evt);
            }

            subscription.LastSyncedAt = DateTime.UtcNow;
            subscription.LastSyncStatus = $"Success ({calendar.Events.Count} events)";

            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Synced subscription {Id}: {EventCount} events processed, {RemovedCount} removed",
                subscription.Id, calendar.Events.Count, toRemove.Count);
        }
        catch (OutboundFetchException ex)
        {
            _logger.LogWarning(ex, "Could not fetch subscription {Id}: {Failure}", subscription.Id, ex.Failure);
            subscription.LastSyncStatus = DescribeFetchFailure(ex);
            subscription.LastSyncedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The exception text stays in the log. It can carry internal detail, and the
            // status goes back to the caller (issue #107).
            _logger.LogError(ex, "Error syncing subscription {Id}: {Message}", subscription.Id, ex.Message);
            subscription.LastSyncStatus = "Error: the calendar feed could not be read";
            subscription.LastSyncedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<string> FetchIcsFeedAsync(string url, CancellationToken cancellationToken)
    {
        var result = await _fetcher.GetAsync(new Uri(url), _settings.MaxIcsFeedBytes, cancellationToken: cancellationToken);
        return Decode(result.Body);
    }

    private static string DescribeFetchFailure(OutboundFetchException ex) => ex.Failure switch
    {
        OutboundFetchFailure.HttpError => $"HTTP Error: {ex.StatusCode}",
        OutboundFetchFailure.UrlNotAllowed or OutboundFetchFailure.AddressNotAllowed =>
            "Error: this address cannot be fetched",
        OutboundFetchFailure.TooLarge => "Error: the calendar feed is too large",
        OutboundFetchFailure.TimedOut => "Error: the calendar server took too long to respond",
        OutboundFetchFailure.TooManyRedirects => "Error: too many redirects",
        _ => "Error: the calendar server could not be reached"
    };

    private static readonly Dictionary<string, string> CssColorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["red"] = "#F44336", ["blue"] = "#2196F3", ["green"] = "#4CAF50",
        ["yellow"] = "#FFEB3B", ["orange"] = "#FF9800", ["purple"] = "#9C27B0",
        ["pink"] = "#E91E63", ["teal"] = "#009688", ["cyan"] = "#00BCD4",
        ["brown"] = "#795548", ["gray"] = "#9E9E9E", ["grey"] = "#9E9E9E",
        ["indigo"] = "#3F51B5", ["amber"] = "#FFC107", ["black"] = "#000000",
        ["white"] = "#FFFFFF", ["lime"] = "#CDDC39", ["navy"] = "#1A237E",
        ["maroon"] = "#880E4F", ["olive"] = "#827717", ["aqua"] = "#00BCD4",
        ["silver"] = "#BDBDBD", ["fuchsia"] = "#E91E63", ["coral"] = "#FF7043",
        ["salmon"] = "#FF8A65", ["gold"] = "#FFD600", ["tomato"] = "#FF5722",
        ["violet"] = "#7C4DFF", ["crimson"] = "#D32F2F", ["khaki"] = "#F0E68C",
    };

    /// <summary>
    /// Converts CSS color names to hex format. Returns the value as-is if already hex.
    /// </summary>
    private static string? NormalizeColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
            return null;

        color = color.Trim();

        // Already hex
        if (color[0] == '#')
            return color;

        // Known CSS color name
        if (CssColorNames.TryGetValue(color, out var hex))
            return hex;

        // Unknown name - prepend # in case it's hex without the prefix
        return $"#{color}";
    }


    private static ExternalCalendarSubscriptionDto MapToDto(ExternalCalendarSubscription subscription)
    {
        return new ExternalCalendarSubscriptionDto
        {
            Id = subscription.Id,
            UserId = subscription.UserId,
            Name = subscription.Name,
            IcsUrl = subscription.IcsUrl,
            Color = subscription.Color,
            SyncIntervalMinutes = subscription.SyncIntervalMinutes,
            LastSyncedAt = subscription.LastSyncedAt,
            LastSyncStatus = subscription.LastSyncStatus,
            IsActive = subscription.IsActive,
            EventCount = subscription.Events.Count
        };
    }

    #endregion
}
