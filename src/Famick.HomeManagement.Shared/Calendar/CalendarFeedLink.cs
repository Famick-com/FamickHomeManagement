using System.Text.Json.Serialization;

namespace Famick.HomeManagement.Shared.Calendar;

/// <summary>
/// Where a calendar feed link comes from, so set-up can explain its own steps and problems.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CalendarFeedProvider
{
    Other,
    Google,
    Microsoft,
    ICloud
}

/// <summary>
/// Why a calendar link can't be subscribed to. The first four come from the link itself; the rest
/// from fetching it.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CalendarFeedProblem
{
    /// <summary>Nothing was pasted.</summary>
    Empty,

    /// <summary>The text isn't a web address.</summary>
    NotALink,

    /// <summary>An address, but not http, https or webcal.</summary>
    UnsupportedScheme,

    /// <summary>A link to the provider's calendar page or settings, not to a feed.</summary>
    PageNotFeed,

    /// <summary>The provider wanted a sign-in, or answered with a web page: the calendar isn't
    /// published, or this is the wrong link.</summary>
    NotPublished,

    /// <summary>Gone: the link was reset or the calendar unpublished.</summary>
    NotFound,

    /// <summary>The address answered, but not with a calendar.</summary>
    NotACalendar,

    /// <summary>The calendar server couldn't be reached or failed.</summary>
    Unreachable,

    /// <summary>The calendar server took too long.</summary>
    TimedOut,

    /// <summary>The feed is bigger than this server accepts.</summary>
    TooLarge,

    /// <summary>The address points somewhere this server won't fetch from.</summary>
    NotAllowed
}

/// <summary>
/// Something about a usable link that may still be the wrong one.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CalendarFeedLinkNote
{
    /// <summary>Google's public address, which only works for a calendar shared with everyone. A
    /// private calendar needs the Secret address in iCal format.</summary>
    GooglePublicAddress
}

/// <summary>
/// A pasted calendar link, cleaned up: trimmed, <c>webcal://</c> made <c>https://</c>, and
/// Outlook's HTML link swapped for its ICS link. Links that can't be a feed, such as a Google or
/// Outlook calendar page, come back with a <see cref="Problem"/>. Pure string work with no network,
/// so the app can check a copied link before asking the server.
/// </summary>
public sealed record CalendarFeedLink(
    string? Url,
    CalendarFeedProvider Provider,
    CalendarFeedProblem? Problem,
    CalendarFeedLinkNote? Note = null,
    bool WasRewritten = false)
{
    public bool IsUsable => Problem is null && Url is not null;

    public static CalendarFeedLink Parse(string? input)
    {
        var text = (input ?? string.Empty).Trim().Trim('<', '>', '"', '\'').Trim();
        if (text.Length == 0)
            return new(null, CalendarFeedProvider.Other, CalendarFeedProblem.Empty);

        var rewritten = false;
        if (text.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
        {
            text = "https://" + text["webcal://".Length..];
            rewritten = true;
        }
        else if (text.StartsWith("webcals://", StringComparison.OrdinalIgnoreCase))
        {
            text = "https://" + text["webcals://".Length..];
            rewritten = true;
        }
        else if (!text.Contains("://", StringComparison.Ordinal) && LooksLikeProviderHost(text))
        {
            // Copied from an address bar that hides the scheme.
            text = "https://" + text;
            rewritten = true;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return new(null, CalendarFeedProvider.Other, CalendarFeedProblem.NotALink);

        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            return new(null, CalendarFeedProvider.Other, CalendarFeedProblem.UnsupportedScheme);

        if (string.IsNullOrEmpty(uri.Host))
            return new(null, CalendarFeedProvider.Other, CalendarFeedProblem.NotALink);

        var provider = ProviderOf(uri.Host);
        var path = uri.AbsolutePath;

        switch (provider)
        {
            case CalendarFeedProvider.Google:
                // Feeds are /calendar/ical/<id>/<private-key or public>/basic.ics; anything else on
                // calendar.google.com is the app, its settings, an embed or an "add calendar" link.
                if (!path.Contains("/ical/", StringComparison.OrdinalIgnoreCase))
                    return new(null, provider, CalendarFeedProblem.PageNotFeed);
                var note = path.Contains("/public/", StringComparison.OrdinalIgnoreCase)
                    ? CalendarFeedLinkNote.GooglePublicAddress
                    : (CalendarFeedLinkNote?)null;
                return new(uri.AbsoluteUri, provider, null, note, rewritten);

            case CalendarFeedProvider.Microsoft:
                // Publishing gives /owa/calendar/<mailbox>/<token>/calendar.html and .../calendar.ics.
                // The HTML one opens in a browser; the ICS one is the feed.
                if (!path.Contains("/owa/calendar/", StringComparison.OrdinalIgnoreCase))
                    return new(null, provider, CalendarFeedProblem.PageNotFeed);
                if (path.EndsWith("/calendar.html", StringComparison.OrdinalIgnoreCase))
                {
                    var builder = new UriBuilder(uri)
                    {
                        Path = path[..^"calendar.html".Length] + "calendar.ics"
                    };
                    return new(builder.Uri.AbsoluteUri, provider, null, null, WasRewritten: true);
                }
                return new(uri.AbsoluteUri, provider, null, null, rewritten);

            case CalendarFeedProvider.ICloud:
                // A shared iCloud calendar's feed is on a pNN-caldav host; www.icloud.com is the app.
                if (uri.Host.Equals("www.icloud.com", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.Equals("icloud.com", StringComparison.OrdinalIgnoreCase))
                    return new(null, provider, CalendarFeedProblem.PageNotFeed);
                return new(uri.AbsoluteUri, provider, null, null, rewritten);

            default:
                return new(uri.AbsoluteUri, provider, null, null, rewritten);
        }
    }

    public static CalendarFeedProvider ProviderOf(string host)
    {
        host = host.ToLowerInvariant();
        if (host == "calendar.google.com" || host == "www.google.com")
            return CalendarFeedProvider.Google;
        if (host is "outlook.office365.com" or "outlook.office.com" or "outlook.live.com" or "outlook.com"
            || host.EndsWith(".outlook.com", StringComparison.Ordinal))
            return CalendarFeedProvider.Microsoft;
        if (host == "icloud.com" || host.EndsWith(".icloud.com", StringComparison.Ordinal))
            return CalendarFeedProvider.ICloud;
        return CalendarFeedProvider.Other;
    }

    private static bool LooksLikeProviderHost(string text)
    {
        var slash = text.IndexOf('/');
        var host = slash < 0 ? text : text[..slash];
        return ProviderOf(host) != CalendarFeedProvider.Other;
    }
}
