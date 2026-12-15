using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// The mailing list exported from the Contacts page: which households it lists, which of their
/// addresses it prints, and that it lists nobody the reader can't see.
/// </summary>
public class ContactMailingAddressExportTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();

    private Guid _currentUser;

    private readonly HomeManagementDbContext _context;
    private readonly ContactService _service;
    private readonly ContactTag _christmas;
    private readonly ContactTag _neighbors;

    public ContactMailingAddressExportTests()
    {
        _currentUser = _owner;

        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.Setup(t => t.TenantId).Returns(_tenantId);
        tenantProvider.Setup(t => t.UserId).Returns(() => _currentUser);

        _context = new HomeManagementDbContext(
            new DbContextOptionsBuilder<HomeManagementDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            tenantProvider.Object);

        _service = new ContactService(
            _context,
            tenantProvider.Object,
            Mock.Of<IFileStorageService>(),
            Mock.Of<IFileUrlService>(),
            new AddressHasher(new PassThroughAddressCanonicalizer()),
            Mock.Of<ILogger<ContactService>>());

        _context.Tenants.Add(new Tenant
        {
            Id = _tenantId,
            Name = "Household",
            TimeZoneId = "America/New_York",
            Address = new Address { Id = Guid.NewGuid(), AddressLine1 = "1 Home St", Country = "United States", CountryCode = "US" },
        });
        _christmas = AddTag("Christmas List");
        _neighbors = AddTag("Neighbors");
    }

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task ATaggedHouseholdIsListedWithItsAddress()
    {
        var smiths = AddHousehold("The Smiths");
        Tag(smiths, _christmas);
        AddAddress(smiths, "12 Oak St", isPrimary: true, city: "Springfield", state: "IL", postalCode: "62701");
        AddHousehold("Untagged");

        var export = await ExportAsync(_christmas);

        export.TagNames.Should().Equal("Christmas List");
        var row = export.Rows.Should().ContainSingle().Subject;
        row.Name.Should().Be("The Smiths");
        row.AddressLine1.Should().Be("12 Oak St");
        row.City.Should().Be("Springfield");
        row.StateProvince.Should().Be("IL");
        row.PostalCode.Should().Be("62701");
        row.MissingAddress.Should().BeFalse();
    }

    [Fact]
    public async Task ATaggedMemberBringsInItsHousehold()
    {
        var smiths = AddHousehold("The Smiths");
        var jane = AddMember(smiths, "Jane", "Smith");
        Tag(jane, _christmas);

        var export = await ExportAsync(_christmas);

        export.Rows.Should().ContainSingle().Which.Name.Should().Be("The Smiths");
    }

    [Fact]
    public async Task AHouseholdTaggedSeveralWaysIsListedOnce()
    {
        var smiths = AddHousehold("The Smiths");
        Tag(smiths, _christmas);
        Tag(smiths, _neighbors);
        Tag(AddMember(smiths, "Jane", "Smith"), _christmas);
        Tag(AddMember(smiths, "John", "Smith"), _christmas);

        var export = await ExportAsync(_christmas, _neighbors);

        export.Rows.Should().ContainSingle();
        export.TagNames.Should().Equal("Christmas List", "Neighbors");
    }

    [Fact]
    public async Task InactiveContactsAreLeftOut()
    {
        var smiths = AddHousehold("The Smiths");
        var retired = AddMember(smiths, "Old", "Smith");
        retired.IsActive = false;
        Tag(retired, _christmas);

        var gone = AddHousehold("Moved Away");
        gone.IsActive = false;
        Tag(AddMember(gone, "Still", "Tagged"), _christmas);

        var export = await ExportAsync(_christmas);

        export.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task TheHouseholdsOwnAddressComesBeforeAMembers()
    {
        var smiths = AddHousehold("The Smiths");
        Tag(smiths, _christmas);
        AddAddress(AddMember(smiths, "Jane", "Smith"), "99 Member Rd", isPrimary: true);
        AddAddress(smiths, "12 Oak St", tag: AddressTag.Home);

        var row = (await ExportAsync(_christmas)).Rows.Single();

        row.AddressLine1.Should().Be("12 Oak St");
    }

    [Fact]
    public async Task AMembersAddressIsUsedWhenTheHouseholdHasNone()
    {
        var smiths = AddHousehold("The Smiths");
        Tag(smiths, _christmas);
        var jane = AddMember(smiths, "Jane", "Smith");
        AddAddress(jane, "99 Member Rd", tag: AddressTag.Home, line2: "Apt 4", line3: "c/o Jane");

        var row = (await ExportAsync(_christmas)).Rows.Single();

        row.AddressLine1.Should().Be("99 Member Rd");
        row.AddressLine2.Should().Be("Apt 4, c/o Jane");
        row.MissingAddress.Should().BeFalse();
    }

    [Fact]
    public async Task ThePrimaryAddressComesBeforeHome()
    {
        var smiths = AddHousehold("The Smiths");
        Tag(smiths, _christmas);
        AddAddress(smiths, "12 Oak St", tag: AddressTag.Home);
        AddAddress(smiths, "500 Lake House Dr", tag: AddressTag.Vacation, isPrimary: true);

        var row = (await ExportAsync(_christmas)).Rows.Single();

        row.AddressLine1.Should().Be("500 Lake House Dr");
    }

    [Fact]
    public async Task AnotherAddressIsUsedWhenThereIsNoPrimaryOrHome()
    {
        var acme = AddHousehold("Acme Hardware", ContactType.Business);
        Tag(acme, _christmas);
        AddAddress(acme, "1 Old Rd", tag: AddressTag.Previous);
        AddAddress(acme, "200 Industrial Pkwy", tag: AddressTag.Work);

        var smiths = AddHousehold("The Smiths");
        Tag(smiths, _christmas);
        AddAddress(smiths, "9 Office Blvd", tag: AddressTag.Work);
        AddAddress(smiths, "12 Oak St", tag: AddressTag.Home);

        var rows = (await ExportAsync(_christmas)).Rows.ToDictionary(r => r.Name);

        rows["Acme Hardware"].AddressLine1.Should().Be("200 Industrial Pkwy");
        rows["The Smiths"].AddressLine1.Should().Be("12 Oak St");
    }

    [Fact]
    public async Task TheUsersOwnHouseholdUsesTheAddressKeptOnTheTenant()
    {
        var mine = AddHousehold("Our Family");
        mine.IsTenantHousehold = true;
        Tag(mine, _christmas);
        _context.Tenants.Local.Single().AddressLine2 = "Unit 3";

        var row = (await ExportAsync(_christmas)).Rows.Single();

        row.AddressLine1.Should().Be("1 Home St");
        row.AddressLine2.Should().Be("Unit 3");
        row.MissingAddress.Should().BeFalse();
    }

    [Fact]
    public async Task AMemberUsingTheTenantAddressSuppliesIt()
    {
        var relatives = AddHousehold("Live-in Relatives");
        AddMember(relatives, "Gran", "Smith").UsesTenantAddress = true;
        Tag(relatives, _christmas);

        var row = (await ExportAsync(_christmas)).Rows.Single();

        row.AddressLine1.Should().Be("1 Home St");
    }

    [Fact]
    public async Task APreviousAddressIsNeverUsed()
    {
        var smiths = AddHousehold("The Smiths");
        Tag(smiths, _christmas);
        AddAddress(smiths, "1 Old Rd", tag: AddressTag.Previous, isPrimary: true);

        var row = (await ExportAsync(_christmas)).Rows.Single();

        row.MissingAddress.Should().BeTrue();
        row.AddressLine1.Should().BeNull();
    }

    [Fact]
    public async Task AHouseholdWithNoAddressIsFlaggedAndListedLast()
    {
        var adams = AddHousehold("The Adams");
        AddMember(adams, "Al", "Adams");
        Tag(adams, _christmas);

        var smiths = AddHousehold("The Smiths");
        AddMember(smiths, "Jane", "Smith");
        Tag(smiths, _christmas);
        AddAddress(smiths, "12 Oak St", isPrimary: true);

        var rows = (await ExportAsync(_christmas)).Rows;

        rows.Select(r => r.Name).Should().Equal("The Smiths", "The Adams");
        rows[1].MissingAddress.Should().BeTrue();
    }

    [Fact]
    public async Task RowsAreSortedByTheMembersLastNameThenTheHouseholdsName()
    {
        var zed = AddHousehold("The Zeds");
        AddMember(zed, "Zoe", "Zed");
        var brown = AddHousehold("Grandma and Grandpa");
        AddMember(brown, "Bea", "Brown");
        var acme = AddHousehold("Acme Hardware", ContactType.Business);
        foreach (var household in new[] { zed, brown, acme })
        {
            Tag(household, _christmas);
            AddAddress(household, "1 Main St", isPrimary: true);
        }

        var rows = (await ExportAsync(_christmas)).Rows;

        rows.Select(r => r.Name).Should().Equal("Acme Hardware", "Grandma and Grandpa", "The Zeds");
    }

    [Fact]
    public async Task TheCountryIsPrintedOnlyWhenItIsNotTheHouseholdsOwn()
    {
        var domestic = AddHousehold("Domestic");
        AddAddress(domestic, "1 Main St", isPrimary: true, country: "United States", countryCode: "US");
        var abroad = AddHousehold("Abroad");
        AddAddress(abroad, "1 Rue de Paris", isPrimary: true, country: "France", countryCode: "FR");
        var unstated = AddHousehold("Unstated");
        AddAddress(unstated, "2 Main St", isPrimary: true, country: null, countryCode: null);
        foreach (var household in new[] { domestic, abroad, unstated })
            Tag(household, _christmas);

        var rows = (await ExportAsync(_christmas)).Rows.ToDictionary(r => r.Name);

        rows["Domestic"].Country.Should().BeNull();
        rows["Abroad"].Country.Should().Be("France");
        rows["Unstated"].Country.Should().BeNull();
    }

    [Fact]
    public async Task AHouseholdWithNoCountryOfItsOwnIsTakenToBeInTheUnitedStates()
    {
        _context.Tenants.Local.Single().Address = null;
        var domestic = AddHousehold("Domestic");
        AddAddress(domestic, "1 Main St", isPrimary: true, country: "United States", countryCode: "US");
        var namedOnly = AddHousehold("Named Only");
        AddAddress(namedOnly, "2 Main St", isPrimary: true, country: "United States", countryCode: null);
        var abroad = AddHousehold("Abroad");
        AddAddress(abroad, "1 Maple Ave", isPrimary: true, country: "Canada", countryCode: "CA");
        foreach (var household in new[] { domestic, namedOnly, abroad })
            Tag(household, _christmas);

        var rows = (await ExportAsync(_christmas)).Rows.ToDictionary(r => r.Name);

        rows["Domestic"].Country.Should().BeNull();
        rows["Named Only"].Country.Should().BeNull();
        rows["Abroad"].Country.Should().Be("Canada");
    }

    [Fact]
    public async Task AnotherMembersPrivateContactIsNotExported()
    {
        var secret = AddHousehold("Secret Friends");
        var friend = AddMember(secret, "Secret", "Friend", ContactVisibilityLevel.UserPrivate);
        Tag(friend, _christmas);
        AddAddress(friend, "7 Hidden Ln", isPrimary: true);

        var shared = AddHousehold("Shared Household");
        Tag(shared, _christmas);
        AddAddress(AddMember(shared, "Kept", "Private", ContactVisibilityLevel.UserPrivate), "8 Hidden Ln", isPrimary: true);

        _currentUser = _other;
        var rows = (await ExportAsync(_christmas)).Rows;

        rows.Should().ContainSingle().Which.Name.Should().Be("Shared Household");
        rows[0].MissingAddress.Should().BeTrue("the only address belongs to a contact this member can't see");

        _currentUser = _owner;
        (await ExportAsync(_christmas)).Rows.Select(r => r.AddressLine1)
            .Should().BeEquivalentTo("7 Hidden Ln", "8 Hidden Ln");
    }

    [Fact]
    public async Task UnknownTagsAreNotFound()
    {
        await _context.SaveChangesAsync();

        await FluentActions.Awaiting(() => _service.ExportMailingAddressesAsync([Guid.NewGuid()]))
            .Should().ThrowAsync<EntityNotFoundException>();
    }

    [Fact]
    public async Task TheDateIsTodayInTheHouseholdsTimeZone()
    {
        var export = await ExportAsync(_christmas);

        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        export.Date.Should().Be(DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, newYork)));
    }

    private async Task<Core.DTOs.Contacts.MailingAddressExport> ExportAsync(params ContactTag[] tags)
    {
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return await _service.ExportMailingAddressesAsync(tags.Select(t => t.Id).ToList());
    }

    private ContactTag AddTag(string name)
    {
        var tag = new ContactTag { Id = Guid.NewGuid(), TenantId = _tenantId, Name = name };
        _context.ContactTags.Add(tag);
        return tag;
    }

    private Contact AddHousehold(string name, ContactType type = ContactType.Household)
    {
        var household = new Contact
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            CompanyName = name,
            ContactType = type,
            CreatedByUserId = _owner,
            Visibility = ContactVisibilityLevel.TenantShared,
            IsActive = true,
        };
        _context.Contacts.Add(household);
        return household;
    }

    private Contact AddMember(
        Contact household, string firstName, string lastName,
        ContactVisibilityLevel visibility = ContactVisibilityLevel.TenantShared)
    {
        var member = new Contact
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            FirstName = firstName,
            LastName = lastName,
            ParentContactId = household.Id,
            CreatedByUserId = _owner,
            Visibility = visibility,
            IsActive = true,
        };
        _context.Contacts.Add(member);
        return member;
    }

    private void Tag(Contact contact, ContactTag tag) =>
        _context.ContactTagLinks.Add(new ContactTagLink
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, ContactId = contact.Id, TagId = tag.Id,
        });

    private void AddAddress(
        Contact contact, string line1,
        AddressTag tag = AddressTag.Home, bool isPrimary = false,
        string? city = "Springfield", string? state = "IL", string? postalCode = "62701",
        string? country = "United States", string? countryCode = "US",
        string? line2 = null, string? line3 = null)
    {
        var address = new Address
        {
            Id = Guid.NewGuid(),
            AddressLine1 = line1,
            City = city,
            StateProvince = state,
            PostalCode = postalCode,
            Country = country,
            CountryCode = countryCode,
        };
        _context.Addresses.Add(address);
        _context.ContactAddresses.Add(new ContactAddress
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            ContactId = contact.Id,
            AddressId = address.Id,
            Tag = tag,
            IsPrimary = isPrimary,
            AddressLine2 = line2,
            AddressLine3 = line3,
        });
    }
}
