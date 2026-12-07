namespace Famick.HomeManagement.Shared.Calendar;

/// <summary>
/// What to tell someone setting up a calendar subscription, in plain words: what went wrong and
/// what to copy instead, in the provider's own terms.
/// </summary>
public static class CalendarFeedAdvice
{
    public static string Describe(CalendarFeedProblem problem, CalendarFeedProvider provider) => problem switch
    {
        CalendarFeedProblem.Empty => "Paste the calendar's link.",
        CalendarFeedProblem.NotALink =>
            "That doesn't look like a web address. Copy the whole link, starting with https:// or webcal://.",
        CalendarFeedProblem.UnsupportedScheme => "Calendar links start with https:// or webcal://.",
        CalendarFeedProblem.PageNotFeed => provider switch
        {
            CalendarFeedProvider.Google =>
                "That's a link to Google Calendar itself, not to a calendar feed. In Google Calendar's settings, " +
                "open your calendar, go to Integrate calendar, and copy the Secret address in iCal format.",
            CalendarFeedProvider.Microsoft =>
                "That's a link to Outlook itself, not to a calendar feed. In Outlook on the web, go to Settings > " +
                "Calendar > Shared calendars, publish the calendar, and copy the ICS link.",
            CalendarFeedProvider.ICloud =>
                "That's a link to iCloud Calendar itself. Share the calendar as a Public Calendar and copy its link.",
            _ => "That's a web page, not a calendar feed. Look for a link labelled iCal or ICS."
        },
        CalendarFeedProblem.NotPublished => provider switch
        {
            CalendarFeedProvider.Google =>
                "Google wouldn't share this calendar without a sign-in. Copy the Secret address in iCal format, " +
                "not the public address.",
            CalendarFeedProvider.Microsoft =>
                "Outlook wouldn't share this calendar. Publish it under Settings > Calendar > Shared calendars and " +
                "copy the ICS link.",
            _ => "The calendar asked for a sign-in. Use a link that's been published or shared publicly."
        },
        CalendarFeedProblem.NotFound => provider == CalendarFeedProvider.Google
            ? "That link no longer works. If the Secret address was reset, copy the new one."
            : "That link no longer works. The calendar may have been unpublished or its link reset; copy a fresh one.",
        CalendarFeedProblem.NotACalendar => "That address didn't return a calendar. Check you copied the iCal or ICS link.",
        CalendarFeedProblem.Unreachable => provider == CalendarFeedProvider.Microsoft
            ? "Outlook answered with an error. If you only just published the calendar or reset its links, copy " +
              "the ICS link again; otherwise Outlook may be having trouble, so try again later."
            : "The calendar's server couldn't be reached. Check the link, or try again in a moment.",
        CalendarFeedProblem.TimedOut => "The calendar's server took too long to answer. Try again in a moment.",
        CalendarFeedProblem.TooLarge => "This calendar is too big to import.",
        CalendarFeedProblem.NotAllowed => "This address can't be used for a calendar.",
        _ => "This calendar link can't be used."
    };

    public static string Describe(CalendarFeedLinkNote note) => note switch
    {
        CalendarFeedLinkNote.GooglePublicAddress =>
            "This is Google's public address, which only works for calendars shared with everyone. For a private " +
            "calendar, use the Secret address in iCal format.",
        _ => string.Empty
    };

    /// <summary>A name to offer for a feed that doesn't name itself.</summary>
    public static string SuggestedName(CalendarFeedProvider provider) => provider switch
    {
        CalendarFeedProvider.Google => "Google Calendar",
        CalendarFeedProvider.Microsoft => "Outlook Calendar",
        CalendarFeedProvider.ICloud => "iCloud Calendar",
        _ => "Calendar"
    };
}
