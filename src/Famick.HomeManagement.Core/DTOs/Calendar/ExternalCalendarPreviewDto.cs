using Famick.HomeManagement.Shared.Calendar;

namespace Famick.HomeManagement.Core.DTOs.Calendar;

/// <summary>
/// What a calendar link would bring in, worked out without saving anything: the cleaned-up link,
/// the feed's own name and its next events, or why it can't be used.
/// </summary>
public class ExternalCalendarPreviewDto
{
    /// <summary>True when the link fetched and parsed as a calendar.</summary>
    public bool IsUsable { get; set; }

    /// <summary>The link to subscribe to, after clean-up (webcal made https, Outlook's HTML link
    /// swapped for its ICS link). Null when the text wasn't a usable link.</summary>
    public string? IcsUrl { get; set; }

    /// <summary>True when <see cref="IcsUrl"/> differs from what was pasted in more than spacing.</summary>
    public bool LinkWasRewritten { get; set; }

    public CalendarFeedProvider Provider { get; set; }

    /// <summary>The feed's own name (X-WR-CALNAME), to suggest as the subscription's name.</summary>
    public string? CalendarName { get; set; }

    /// <summary>A name to offer when the feed has none, from the provider.</summary>
    public string SuggestedName { get; set; } = string.Empty;

    public int EventCount { get; set; }

    /// <summary>The next few occurrences, soonest first, so the person can see it's the right calendar.</summary>
    public List<ExternalCalendarPreviewEventDto> UpcomingEvents { get; set; } = new();

    public CalendarFeedProblem? Problem { get; set; }

    public CalendarFeedLinkNote? Note { get; set; }

    /// <summary>What to do about <see cref="Problem"/> or <see cref="Note"/>, in plain words.</summary>
    public string? Message { get; set; }
}

public class ExternalCalendarPreviewEventDto
{
    public string Title { get; set; } = string.Empty;
    public DateTime StartTimeUtc { get; set; }
    public DateTime EndTimeUtc { get; set; }
    public bool IsAllDay { get; set; }
}
