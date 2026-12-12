namespace Famick.HomeManagement.Domain.Enums;

/// <summary>
/// Defines all message types that can be sent through the unified messaging service.
/// Notification types (1-99) are stored in the database and respect user channel preferences.
/// Transactional types (100+) bypass user preferences and are email-only.
/// </summary>
public enum MessageType
{
    /// <summary>
    /// Daily alert for expiring food items
    /// </summary>
    Expiry = 1,

    /// <summary>
    /// Daily summary of pending tasks (todos, overdue chores, overdue maintenance)
    /// </summary>
    TaskSummary = 2,

    /// <summary>
    /// Feature announcements from Famick (cloud only)
    /// </summary>
    NewFeatures = 3,

    /// <summary>
    /// Reminder for an upcoming calendar event (only sent to Involved members)
    /// </summary>
    CalendarReminder = 4,

    /// <summary>
    /// Daily alert for products below minimum stock level
    /// </summary>
    LowStock = 5,

    /// <summary>
    /// This household is now linked with another: each sees the other's people in its contacts.
    /// Sent to both households' admins (cloud only).
    /// </summary>
    HouseholdLinked = 6,

    /// <summary>
    /// A linked household broke the link, saying whether the copies were kept or removed. Sent
    /// to the other household's admins (cloud only).
    /// </summary>
    HouseholdLinkBroken = 7,

    /// <summary>
    /// Someone this household invited from its contacts accepted, and their household is now on
    /// Famick and linked with this one. Sent to the inviting household's admins (cloud only).
    /// </summary>
    LinkedHouseholdJoined = 8,

    /// <summary>
    /// A chore is due: at its due time, or in the morning of its due date when it has none. Goes to
    /// the member it is assigned to, or to every member when it is unassigned.
    /// </summary>
    /// <remarks>
    /// Delivered only by the upcoming-reminders feed, which the phone schedules as local
    /// notifications. It is never sent through the message pipeline, so it has no templates and no
    /// email.
    /// </remarks>
    ChoreDue = 9,

    /// <summary>
    /// Email verification for new user registration
    /// </summary>
    EmailVerification = 100,

    /// <summary>
    /// Password reset request email
    /// </summary>
    PasswordReset = 101,

    /// <summary>
    /// Password change confirmation email
    /// </summary>
    PasswordChanged = 102,

    /// <summary>
    /// Welcome email for admin-created users
    /// </summary>
    Welcome = 103,

    /// <summary>
    /// Confirms that an account or household has been scheduled for deletion, and states
    /// the date it happens and how to call it off.
    /// </summary>
    /// <remarks>
    /// Sent to everyone who loses access, not only the person who asked. For a household
    /// deletion that includes members who did not request it and cannot cancel it — being
    /// told is the only warning they get.
    /// </remarks>
    AccountDeletionScheduled = 104,

    /// <summary>
    /// Confirms that a scheduled deletion has been called off.
    /// </summary>
    /// <remarks>
    /// Signing in cancels a deletion, which means it can be cancelled without anyone
    /// deciding to. This is what makes that visible to someone who did want it to go
    /// ahead.
    /// </remarks>
    AccountDeletionCancelled = 105,

    /// <summary>
    /// Final warning, sent three days before the data is destroyed.
    /// </summary>
    AccountDeletionReminder = 106,

    /// <summary>
    /// Confirms the data has been permanently deleted.
    /// </summary>
    /// <remarks>
    /// Sent to an address captured before the account was removed — by the time this goes
    /// out there is no record left to look it up from.
    /// </remarks>
    AccountDeleted = 107,

    /// <summary>
    /// A requested data export has finished and can be downloaded.
    /// </summary>
    /// <remarks>
    /// Transactional rather than a notification: the user asked for this and the link expires,
    /// so it is not something to hold back behind a preference.
    /// </remarks>
    DataExportReady = 108,

    /// <summary>
    /// Someone started a signup with an address that already has an account.
    /// </summary>
    /// <remarks>
    /// Sent in place of the verification email so a signup attempt gets the same response
    /// whether or not the address is registered. The owner learns about the attempt and
    /// how to sign in; nobody else learns the address has an account.
    /// </remarks>
    AccountAlreadyExists = 109,

    /// <summary>
    /// An admin invited a new address to their household. Carries the link to choose a password,
    /// which creates the account.
    /// </summary>
    HouseholdInvitation = 110,

    /// <summary>
    /// An admin invited an address that already has an account.
    /// </summary>
    /// <remarks>
    /// Sent in place of <see cref="HouseholdInvitation"/>, so the admin gets the same pending
    /// invitation either way and does not learn the address is registered. It has no link to
    /// accept: belonging to several households is not available yet.
    /// </remarks>
    HouseholdInvitationExistingAccount = 111,

    /// <summary>
    /// A copy of a member's own data, sent as they leave a household.
    /// </summary>
    /// <remarks>
    /// Goes to the member, never to the Admin removing them: it carries contacts the member kept
    /// private, which nobody else in the household was allowed to see. Transactional because it is
    /// sent once, at the moment the account stops existing, and there is nobody left to opt out.
    /// </remarks>
    MemberDataExportReady = 112,

    /// <summary>
    /// An admin reset a member's password. Carries the link to choose a new one.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="PasswordReset"/> because the member did not ask for it: that copy
    /// says "if you didn't request this, your password is unchanged", which is false here, since the
    /// old password stopped working when the admin reset it.
    /// </remarks>
    AdminPasswordReset = 113,

    /// <summary>
    /// A household set up a Famick household for one of its contacts. Carries the link to claim
    /// it, which creates the account and the household together.
    /// </summary>
    /// <remarks>
    /// Transactional: the address belongs to someone with no account yet, so there are no
    /// preferences to respect.
    /// </remarks>
    LinkedHouseholdInvitation = 114,

    /// <summary>
    /// A household asked to link with the household of someone who already has an account.
    /// Carries the link to sign in and accept.
    /// </summary>
    /// <remarks>
    /// Sent in place of <see cref="LinkedHouseholdInvitation"/> when the address is registered.
    /// </remarks>
    LinkedHouseholdRequest = 115,

    /// <summary>
    /// A member approved a device, such as a TV, to sign in to the household. Sent to every Admin.
    /// </summary>
    /// <remarks>
    /// Transactional: it is how an Admin learns of a device approved by mistake, or by someone using
    /// a member's account, so a preference must not be able to silence it. Carries a link to the
    /// household's devices, where it can be revoked.
    /// </remarks>
    HouseholdDeviceApproved = 116
}

/// <summary>
/// Extension methods for MessageType classification.
/// </summary>
public static class MessageTypeExtensions
{
    /// <summary>
    /// Returns true for notification types (1-99) that respect user channel preferences.
    /// </summary>
    public static bool IsNotification(this MessageType type) => (int)type < 100;

    /// <summary>
    /// Returns true for transactional types (100+) that bypass preferences and are email-only.
    /// </summary>
    public static bool IsTransactional(this MessageType type) => (int)type >= 100;

    /// <summary>
    /// Returns true for notification types the mobile app schedules as local OS notifications
    /// (future-dated / knowable in advance). These are delivered by the on-device scheduler — fed by
    /// the <c>/api/v1/notifications/upcoming</c> feed and silent <c>reminderSync</c> pushes — rather
    /// than by visible APNs/FCM push, so cloud push suppresses them to avoid double-delivery.
    /// Must stay in sync with the set produced by the upcoming-reminder service.
    /// Event-driven types (e.g. <see cref="MessageType.NewFeatures"/>) and transactional types return false.
    /// </summary>
    public static bool IsLocallySchedulable(this MessageType type) => type switch
    {
        MessageType.CalendarReminder => true,
        MessageType.Expiry => true,
        MessageType.LowStock => true,
        MessageType.TaskSummary => true,
        MessageType.ChoreDue => true,
        _ => false
    };

    /// <summary>
    /// Returns true for types delivered only by the upcoming-reminders feed, never through the
    /// message pipeline. They have no templates.
    /// </summary>
    public static bool IsFeedOnly(this MessageType type) => type == MessageType.ChoreDue;

    /// <summary>
    /// The channels a type can be delivered on, which are the ones its preferences offer.
    /// </summary>
    public static NotificationChannels SupportedChannels(this MessageType type) => type switch
    {
        _ when type.IsTransactional() => NotificationChannels.Email,
        _ when type.IsFeedOnly() => NotificationChannels.Push,
        _ => NotificationChannels.Email | NotificationChannels.Push | NotificationChannels.InApp | NotificationChannels.Sms
    };

    /// <summary>
    /// Whether <paramref name="type"/> is emailed to a user who has not saved a preference for it.
    /// </summary>
    /// <remarks>
    /// Calendar reminders are off: the phone's alert is the reminder, and an email arriving minutes
    /// before an event only repeats it.
    /// </remarks>
    public static bool DefaultEmailEnabled(this MessageType type) =>
        type != MessageType.CalendarReminder && type.SupportedChannels().HasFlag(NotificationChannels.Email);
}

/// <summary>
/// The channels a message can be delivered on.
/// </summary>
[Flags]
public enum NotificationChannels
{
    None = 0,
    Email = 1,
    Push = 2,
    InApp = 4,
    Sms = 8
}
