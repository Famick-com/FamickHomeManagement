using Famick.HomeManagement.Core.DTOs.Contacts;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Famick.HomeManagement.Infrastructure.Services;

public partial class ContactService
{
    /// <inheritdoc />
    public async Task<MailingAddressExport> ExportMailingAddressesAsync(
        IReadOnlyCollection<Guid> tagIds, CancellationToken ct = default)
    {
        var tags = await _context.ContactTags
            .Where(t => tagIds.Contains(t.Id))
            .OrderBy(t => t.Name)
            .Select(t => new { t.Id, t.Name })
            .ToListAsync(ct);
        if (tags.Count == 0)
            throw new EntityNotFoundException(nameof(ContactTag), tagIds.FirstOrDefault());

        var selectedTagIds = tags.Select(t => t.Id).ToList();

        // A tagged member stands for its household, so the household is listed once however
        // many of its members carry the tag.
        var householdIds = await VisibleContacts()
            .Where(c => c.IsActive && c.Tags.Any(t => selectedTagIds.Contains(t.TagId)))
            .Select(c => c.ParentContactId ?? c.Id)
            .Distinct()
            .ToListAsync(ct);

        var households = await VisibleContacts()
            .AsNoTracking()
            .Include(c => c.Addresses).ThenInclude(a => a.Address)
            .Where(c => householdIds.Contains(c.Id) && c.ParentContactId == null && c.IsActive)
            .ToListAsync(ct);

        var parentIds = households.Select(h => (Guid?)h.Id).ToList();
        var members = (await VisibleContacts()
                .AsNoTracking()
                .Include(c => c.Addresses).ThenInclude(a => a.Address)
                .Where(c => c.IsActive && parentIds.Contains(c.ParentContactId))
                .ToListAsync(ct))
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToLookup(m => m.ParentContactId!.Value);

        var home = await _context.Tenants
            .AsNoTracking()
            .Include(t => t.Address)
            .FirstOrDefaultAsync(t => t.Id == _tenantProvider.TenantId, ct);
        var homeAddress = TenantAddress(home);

        // A household that never entered its own address is taken to be in the United States,
        // so its domestic labels don't all print the country.
        var (homeCountry, homeCountryCode) =
            string.IsNullOrWhiteSpace(home?.Address?.Country) && string.IsNullOrWhiteSpace(home?.Address?.CountryCode)
                ? ("United States", "US")
                : (home!.Address!.Country, home.Address.CountryCode);

        var rows = households
            .Select(h => (Household: h, Row: ToMailingRow(h, members[h.Id], homeAddress, homeCountry, homeCountryCode)))
            .OrderBy(x => x.Row.MissingAddress)
            .ThenBy(x => SortName(x.Household, members[x.Household.Id]), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(x => x.Row.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(x => x.Row)
            .ToList();

        return new MailingAddressExport
        {
            TagNames = tags.Select(t => t.Name).ToList(),
            Date = HouseholdTimeZone.LocalDate(DateTime.UtcNow, HouseholdTimeZone.Resolve(home?.TimeZoneId)),
            Rows = rows
        };
    }

    private static MailingAddressRow ToMailingRow(
        Contact household, IEnumerable<Contact> members, ContactAddress? homeAddress,
        string? homeCountry, string? homeCountryCode)
    {
        // The household's own address first; a member's only when the household has none.
        var chosen = MailingAddress(OwnAddresses(household, homeAddress))
            ?? MailingAddress(members.SelectMany(m => OwnAddresses(m, homeAddress)));

        if (chosen == null)
            return new MailingAddressRow { Name = household.DisplayName, MissingAddress = true };

        var address = chosen.Address;
        var extraLines = new[] { chosen.AddressLine2, chosen.AddressLine3, chosen.AddressLine4 }
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l!.Trim());

        return new MailingAddressRow
        {
            Name = household.DisplayName,
            AddressLine1 = address.AddressLine1?.Trim(),
            AddressLine2 = NullIfEmpty(string.Join(", ", extraLines)),
            City = address.City?.Trim(),
            StateProvince = address.StateProvince?.Trim(),
            PostalCode = address.PostalCode?.Trim(),
            Country = ForeignCountry(address, homeCountry, homeCountryCode)
        };
    }

    /// <summary>
    /// A contact's addresses. The user's own household, and a contact marked as using it, keep
    /// theirs on the tenant rather than as rows of their own, as the contact reader resolves it.
    /// </summary>
    private static IEnumerable<ContactAddress> OwnAddresses(Contact contact, ContactAddress? homeAddress) =>
        contact.Addresses.Count == 0 && homeAddress != null && (contact.IsTenantHousehold || contact.UsesTenantAddress)
            ? [homeAddress]
            : contact.Addresses;

    /// <summary>The tenant's address, shaped as a primary Home address of a contact.</summary>
    private static ContactAddress? TenantAddress(Tenant? tenant) =>
        tenant?.Address == null
            ? null
            : new ContactAddress
            {
                Address = tenant.Address,
                Tag = AddressTag.Home,
                IsPrimary = true,
                AddressLine2 = tenant.AddressLine2,
                AddressLine3 = tenant.AddressLine3,
                AddressLine4 = tenant.AddressLine4
            };

    /// <summary>
    /// The primary address, then a Home one, then any other. A previous address is never mailed
    /// to, and one without a street line can't be.
    /// </summary>
    private static ContactAddress? MailingAddress(IEnumerable<ContactAddress> addresses)
    {
        var usable = addresses
            .Where(a => a.Tag != AddressTag.Previous && !string.IsNullOrWhiteSpace(a.Address.AddressLine1))
            .OrderBy(a => a.CreatedAt)
            .ToList();

        return usable.FirstOrDefault(a => a.IsPrimary)
            ?? usable.FirstOrDefault(a => a.Tag == AddressTag.Home)
            ?? usable.FirstOrDefault();
    }

    /// <summary>
    /// The address's country, unless it is the household's own, so domestic labels don't print
    /// it. Codes are compared when both sides have one, names otherwise.
    /// </summary>
    private static string? ForeignCountry(Address address, string? homeCountry, string? homeCountryCode)
    {
        var country = NullIfEmpty(address.Country?.Trim()) ?? NullIfEmpty(address.CountryCode?.Trim());
        if (country == null)
            return null;

        var same = !string.IsNullOrWhiteSpace(address.CountryCode) && !string.IsNullOrWhiteSpace(homeCountryCode)
            ? string.Equals(address.CountryCode.Trim(), homeCountryCode.Trim(), StringComparison.OrdinalIgnoreCase)
            : string.Equals(country, homeCountry?.Trim(), StringComparison.OrdinalIgnoreCase)
              || string.Equals(country, homeCountryCode?.Trim(), StringComparison.OrdinalIgnoreCase);

        return same ? null : country;
    }

    /// <summary>
    /// A household is usually named for its family ("The Smiths"), so it sorts by its members'
    /// last name, the most common one when they differ, and by its own name when none has one.
    /// </summary>
    private static string SortName(Contact household, IEnumerable<Contact> members)
    {
        if (!string.IsNullOrWhiteSpace(household.LastName))
            return household.LastName.Trim();

        var lastName = members
            .Select(m => m.LastName?.Trim())
            .Where(n => !string.IsNullOrEmpty(n))
            .GroupBy(n => n!, StringComparer.CurrentCultureIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => g.Key)
            .FirstOrDefault();

        return lastName ?? household.CompanyName?.Trim() ?? household.DisplayName;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
