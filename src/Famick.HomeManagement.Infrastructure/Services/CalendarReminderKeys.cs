namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// Keys for calendar reminders, shared by the reminder emails (as the send-ledger key) and the
/// phone's reminder feed (as the local notification's identity), so both treat the same
/// reminder as the same one.
/// </summary>
internal static class CalendarReminderKeys
{
    /// <summary>A one-off event. Moving it changes the key, so it is reminded again.</summary>
    public static string Event(Guid eventId, DateTime startUtc) => $"cal:{eventId}:{startUtc:o}";

    /// <summary>
    /// One occurrence of a recurring event, identified by its original start. An occurrence
    /// moved by an exception also carries its new start, so moving it reminds again; an
    /// unmoved one keeps the same key it always had.
    /// </summary>
    public static string Occurrence(Guid eventId, DateTime occurrenceStartUtc, DateTime actualStartUtc) =>
        actualStartUtc == occurrenceStartUtc
            ? $"cal:{eventId}:{occurrenceStartUtc:o}"
            : $"cal:{eventId}:{occurrenceStartUtc:o}:{actualStartUtc:o}";

    /// <summary>
    /// An event from a subscribed calendar. Keyed by the imported event's row, not the feed's UID:
    /// UIDs run to hundreds of characters (Outlook's do), and the row is kept for as long as the
    /// UID is. A moved event changes the key, so it is reminded again.
    /// </summary>
    public static string External(Guid subscriptionId, Guid externalEventId, DateTime startUtc) =>
        $"ext:{subscriptionId}:{externalEventId}:{startUtc:o}";
}
