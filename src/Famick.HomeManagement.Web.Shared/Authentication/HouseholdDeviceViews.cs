using Famick.HomeManagement.Core.DTOs.Contacts;

namespace Famick.HomeManagement.Web.Shared.Authentication;

/// <summary>
/// What a household device sees of the records it may read: enough for a dashboard on the wall
/// (names, birthdays, groups), without the ways to reach anyone (emails, phones, addresses, social
/// accounts) or their notes. The shapes are the members' own, so the API stays one API; the fields
/// a device has no use for are left empty.
/// </summary>
/// <remarks>
/// A device credential lives on a screen anyone in the room can use, and outlasts the sign-in of
/// the member who approved it. If it were taken, this is what it would carry away.
/// </remarks>
public static class HouseholdDeviceViews
{
    public static ContactSummaryDto ForDevice(this ContactSummaryDto contact)
    {
        contact.PrimaryEmail = null;
        contact.PrimaryPhone = null;
        contact.PrimaryAddress = null;
        return contact;
    }

    public static ContactDto ForDevice(this ContactDto contact)
    {
        contact.Addresses = [];
        contact.PhoneNumbers = [];
        contact.EmailAddresses = [];
        contact.SocialMedia = [];
        contact.SharedWithUsers = [];
        contact.Notes = null;
        contact.Website = null;
        contact.Members?.ForEach(member => member.ForDevice());
        return contact;
    }

    public static ContactGroupSummaryDto ForDevice(this ContactGroupSummaryDto group)
    {
        group.PrimaryAddress = null;
        group.Website = null;
        return group;
    }
}
