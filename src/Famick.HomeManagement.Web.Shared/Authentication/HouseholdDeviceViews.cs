using Famick.HomeManagement.Core.DTOs.Contacts;
using Famick.HomeManagement.Core.DTOs.Home;
using Famick.HomeManagement.Core.DTOs.Stock;

namespace Famick.HomeManagement.Web.Shared.Authentication;

/// <summary>
/// What a household device sees of the records it may read: enough for a dashboard on the wall
/// (names, birthdays, groups, the home and its upkeep, what's in the pantry), without the ways to
/// reach anyone (emails, phones, addresses, social accounts), their notes, or the household's
/// finances and accounts. A household's own record, shown above its members, keeps its address,
/// phone numbers and website; its members' stay off. The shapes are the members' own, so the API stays one API; the fields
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
        // A household's record is the one with members under it; a person never has any
        if (contact.Members is not { Count: > 0 })
        {
            contact.Addresses = [];
            contact.PhoneNumbers = [];
            contact.Website = null;
        }
        contact.EmailAddresses = [];
        contact.SocialMedia = [];
        contact.SharedWithUsers = [];
        contact.Notes = null;
        contact.Members?.ForEach(member => member.ForDevice());
        return contact;
    }

    public static ContactGroupSummaryDto ForDevice(this ContactGroupSummaryDto group)
    {
        group.PrimaryAddress = null;
        group.Website = null;
        return group;
    }

    /// <summary>
    /// The home and its upkeep, without insurance, mortgage, property tax or appraisal details.
    /// </summary>
    public static HomeDto ForDevice(this HomeDto home)
    {
        home.InsuranceType = null;
        home.InsurancePolicyNumber = null;
        home.InsuranceAgentName = null;
        home.InsuranceAgentPhone = null;
        home.InsuranceAgentEmail = null;
        home.MortgageInfo = null;
        home.PropertyTaxAccountNumber = null;
        home.EscrowDetails = null;
        home.AppraisalValue = null;
        home.AppraisalDate = null;
        home.Utilities.ForEach(utility => utility.ForDevice());
        return home;
    }

    /// <summary>Who supplies what, without the account behind it.</summary>
    public static HomeUtilityDto ForDevice(this HomeUtilityDto utility)
    {
        utility.AccountNumber = null;
        utility.LoginEmail = null;
        utility.Notes = null;
        return utility;
    }

    public static StockEntryDto ForDevice(this StockEntryDto entry)
    {
        entry.Price = null;
        entry.Note = null;
        return entry;
    }
}
