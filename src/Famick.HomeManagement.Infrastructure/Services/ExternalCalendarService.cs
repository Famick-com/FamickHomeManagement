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
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var subscription = await _context.ExternalCalendarSubscriptions
            .Include(s => s.Events)
            .FirstOrDefaultAsync(s => s.Id == subscriptionId && s.UserId == userId, cancellationToken);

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
            SyncIntervalMinutes = request.SyncIntervalMinutes,
            ReminderMinutesBefore = request.ReminderMinutesBefore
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
            ReminderMinutesBefore = request.ReminderMinutesBefore > 0 ? request.ReminderMinutesBefore : null,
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
        Guid userId,
        UpdateExternalCalendarSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        var subscription = await FindOwnedAsync(subscriptionId, userId, cancellationToken);

        if (request.ReminderMinutesBefore is < 0 or > CreateExternalCalendarSubscriptionRequestValidator.MaxReminderMinutes)
        {
            throw new ValidationException(new[]
            {
                new ValidationFailure(nameof(request.ReminderMinutesBefore),
                    "Reminder cannot be more than 7 days (10080 minutes) before the event")
            });
        }

        subscription.Name = request.Name;
        subscription.Color = NormalizeColor(request.Color);
        subscription.IsActive = request.IsActive;
        subscription.SyncIntervalMinutes = request.SyncIntervalMinutes;
        if (request.ReminderMinutesBefore.HasValue)
            subscription.ReminderMinutesBefore = request.ReminderMinutesBefore > 0 ? request.ReminderMinutesBefore : null;

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Updated external calendar subscription {Id}", subscriptionId);

        return MapToDto(subscription);
    }

    public async Task DeleteSubscriptionAsync(
        Guid subscriptionId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var subscription = await FindOwnedAsync(subscriptionId, userId, cancellationToken);

        // EF Cascade delete will handle the events
        _context.ExternalCalendarSubscriptions.Remove(subscription);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Deleted external calendar subscription {Id} with {EventCount} events",
            subscriptionId, subscription.Events.Count);
    }

    public async Task<bool> SyncSubscriptionAsync(
        Guid subscriptionId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var subscription = await FindOwnedAsync(subscriptionId, userId, cancellationToken);

        return await SyncSingleSubscriptionAsync(subscription, cancellationToken);
    }

    /// <summary>
    /// A subscription is its owner's alone: the link can carry a private token, and the reminder
    /// setting is personal. Someone else's is reported as not found rather than forbidden, so it
    /// says nothing about what exists.
    /// </summary>
    private async Task<ExternalCalendarSubscription> FindOwnedAsync(
        Guid subscriptionId, Guid userId, CancellationToken cancellationToken)
    {
        return await _context.ExternalCalendarSubscriptions
            .Include(s => s.Events)
            .FirstOrDefaultAsync(s => s.Id == subscriptionId && s.UserId == userId, cancellationToken)
            ?? throw new EntityNotFoundException(nameof(ExternalCalendarSubscription), subscriptionId);
    }

    public async Task<bool> SyncDueSubscriptionsAsync(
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

        var remindersChanged = false;
        foreach (var subscription in dueSubscriptions)
        {
            if (cancellationToken.IsCancellationRequested) break;

            try
            {
                remindersChanged |= await SyncSingleSubscriptionAsync(subscription, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to sync subscription {Id}: {Name}",
                    subscription.Id, subscription.Name);
            }
        }

        return remindersChanged;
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

    /// <remarks>
    /// A server error stays Unreachable for every provider. Outlook answers an unpublished or reset link
    /// with a 500, but also sometimes a published one, so a 500 alone doesn't establish that the link no
    /// longer works; the Outlook wording for Unreachable covers both (<see cref="CalendarFeedAdvice"/>).
    /// </remarks>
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
    /// The window a sync stores a repeating event's occurrences for, around now. It rolls forward
    /// with each sync.
    /// </summary>
    private static readonly TimeSpan SyncWindowBack = TimeSpan.FromDays(90);
    private static readonly TimeSpan SyncWindowAhead = TimeSpan.FromDays(365);

    /// <summary>
    /// How far ahead a reminder's fire time matters to the phone: the longest window the upcoming
    /// reminder feed serves. Past occurrences leaving the sync window, or ones arriving at its far
    /// end, change nothing the phone has scheduled.
    /// </summary>
    private static readonly TimeSpan ReminderHorizon = TimeSpan.FromDays(31);

    /// <summary>
    /// The next occurrences across the feed, soonest first. Each series contributes its next
    /// occurrence; see <see cref="FeedRecurrence"/> for how series, moved and cancelled instances,
    /// and costly rules are handled.
    /// </summary>
    private List<ExternalCalendarPreviewEventDto> UpcomingOccurrences(Calendar calendar, DateTime nowUtc) =>
        FeedRecurrence.Expand(calendar, nowUtc, nowUtc + PreviewWindow, maxPerSeries: 1,
                keepSinglesOutsideWindow: false, _logger)
            .OrderBy(i => i.StartTimeUtc)
            .Take(PreviewEventCount)
            .Select(i => new ExternalCalendarPreviewEventDto
            {
                Title = i.Title,
                StartTimeUtc = i.StartTimeUtc,
                EndTimeUtc = i.EndTimeUtc,
                IsAllDay = i.IsAllDay
            })
            .ToList();

    /// <summary>
    /// Fetches the feed and upserts its events. Returns true when the subscription has reminders
    /// on and its events changed, so the owner's phone needs to reschedule them.
    /// </summary>
    private async Task<bool> SyncSingleSubscriptionAsync(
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

            if (calendar == null)
                throw new InvalidOperationException("The feed did not parse as a calendar");

            // Build a lookup of existing events by ExternalUid
            var existingEvents = subscription.Events
                .GroupBy(e => e.ExternalUid)
                .ToDictionary(g => g.Key, g => g.First());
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

            // Repeating events are stored as their occurrences over a window that rolls forward
            // with each sync, so every reader (the calendar, free/busy, "My calendar") sees them
            // without expanding anything itself. One-off events are kept whatever their date.
            var now = DateTime.UtcNow;
            var instances = FeedRecurrence.Expand(calendar, now - SyncWindowBack, now + SyncWindowAhead,
                CalendarLimits.MaxOccurrencesPerEvent, keepSinglesOutsideWindow: true, _logger);

            var capped = false;
            var eventsChanged = false;
            // Judged by when the reminder fires, as the feed does: with a long lead, an event starting
            // beyond the horizon can have its reminder inside it.
            var lead = TimeSpan.FromMinutes(subscription.ReminderMinutesBefore ?? 0);
            // Compared without subtracting from the start, which a feed can date as early as year 1.
            bool AffectsReminders(DateTime startUtc, bool isAllDay) =>
                !isAllDay && startUtc > now + lead && startUtc <= now + ReminderHorizon + lead;
            foreach (var instance in instances)
            {
                if (processedUids.Contains(instance.Key))
                    continue;
                if (processedUids.Count >= _settings.MaxEventsPerSubscription)
                {
                    capped = true;
                    break;
                }

                processedUids.Add(instance.Key);

                if (existingEvents.TryGetValue(instance.Key, out var existing))
                {
                    // Update existing event
                    eventsChanged |= (existing.Title != instance.Title
                            || existing.StartTimeUtc != instance.StartTimeUtc
                            || existing.IsAllDay != instance.IsAllDay)
                        && (AffectsReminders(existing.StartTimeUtc, existing.IsAllDay)
                            || AffectsReminders(instance.StartTimeUtc, instance.IsAllDay));
                    existing.Title = instance.Title;
                    existing.StartTimeUtc = instance.StartTimeUtc;
                    existing.EndTimeUtc = instance.EndTimeUtc;
                    existing.IsAllDay = instance.IsAllDay;
                }
                else
                {
                    // Create new event
                    eventsChanged |= AffectsReminders(instance.StartTimeUtc, instance.IsAllDay);
                    _context.ExternalCalendarEvents.Add(new ExternalCalendarEvent
                    {
                        Id = Guid.NewGuid(),
                        SubscriptionId = subscription.Id,
                        ExternalUid = instance.Key,
                        Title = instance.Title,
                        StartTimeUtc = instance.StartTimeUtc,
                        EndTimeUtc = instance.EndTimeUtc,
                        IsAllDay = instance.IsAllDay
                    });
                }
            }

            if (capped)
            {
                _logger.LogWarning("Subscription {Id} has more than {Max} events; kept the first {Max}",
                    subscription.Id, _settings.MaxEventsPerSubscription);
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
            subscription.LastSyncStatus = capped
                ? $"Success ({processedUids.Count} events; limited to {_settings.MaxEventsPerSubscription})"
                : $"Success ({processedUids.Count} events)";

            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Synced subscription {Id}: {EventCount} events kept, {RemovedCount} removed",
                subscription.Id, processedUids.Count, toRemove.Count);

            eventsChanged |= toRemove.Any(e => AffectsReminders(e.StartTimeUtc, e.IsAllDay));
            return eventsChanged && subscription.ReminderMinutesBefore > 0;
        }
        catch (OutboundFetchException ex)
        {
            _logger.LogWarning(ex, "Could not fetch subscription {Id}: {Failure}", subscription.Id, ex.Failure);
            subscription.LastSyncStatus = DescribeFetchFailure(ex);
            subscription.LastSyncedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The exception text stays in the log. It can carry internal detail, and the
            // status goes back to the caller (issue #107).
            _logger.LogError(ex, "Error syncing subscription {Id}: {Message}", subscription.Id, ex.Message);
            // A failed save leaves the event changes tracked. Saving the status would commit them
            // after all, with no reminder nudge; dropped, the next sync makes them again and nudges.
            DiscardEventChanges(subscription);
            subscription.LastSyncStatus = "Error: the calendar feed could not be read";
            subscription.LastSyncedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
            return false;
        }
    }

    private void DiscardEventChanges(ExternalCalendarSubscription subscription)
    {
        foreach (var entry in _context.ChangeTracker.Entries<ExternalCalendarEvent>().ToList())
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    entry.State = EntityState.Detached;
                    // Still in the navigation, it would be found and added again on the next save.
                    subscription.Events.Remove(entry.Entity);
                    break;
                case EntityState.Modified:
                case EntityState.Deleted:
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                    entry.State = EntityState.Unchanged;
                    break;
            }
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
            ReminderMinutesBefore = subscription.ReminderMinutesBefore,
            EventCount = subscription.Events.Count
        };
    }

    #endregion
}
