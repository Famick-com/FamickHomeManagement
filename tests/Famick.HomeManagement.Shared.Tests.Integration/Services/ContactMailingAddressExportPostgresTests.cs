using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Integration.Services;

/// <summary>
/// The mailing-address export's queries translate and run on Postgres. The selection rules
/// themselves are covered in the unit tests; the in-memory provider those use runs any LINQ.
/// </summary>
public class ContactMailingAddressExportPostgresTests(PostgresContainerFixture fixture)
    : IClassFixture<PostgresContainerFixture>
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();

    private HomeManagementDbContext Context(Mock<ITenantProvider> tenant) =>
        new(new DbContextOptionsBuilder<HomeManagementDbContext>().UseNpgsql(fixture.ConnectionString).Options,
            tenant.Object);

    [Fact]
    public async Task A_tagged_member_brings_in_its_household_with_an_address()
    {
        var tenant = new Mock<ITenantProvider>();
        tenant.SetupGet(t => t.TenantId).Returns(_tenantId);
        tenant.SetupGet(t => t.UserId).Returns(_userId);

        var tag = new ContactTag { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Christmas List" };
        var household = new Contact
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, CompanyName = "The Smiths", ContactType = ContactType.Household,
            CreatedByUserId = _userId, IsActive = true,
        };
        var member = new Contact
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, FirstName = "Jane", LastName = "Smith",
            ParentContactId = household.Id, CreatedByUserId = _userId, IsActive = true,
        };
        var address = new Address
        {
            Id = Guid.NewGuid(), AddressLine1 = "12 Oak St", City = "Springfield", StateProvince = "IL",
            PostalCode = "62701", Country = "France", CountryCode = "FR",
        };

        await using (var db = Context(tenant))
        {
            db.Tenants.Add(new Tenant
            {
                Id = _tenantId, Name = "Household",
                Address = new Address { Id = Guid.NewGuid(), AddressLine1 = "1 Home St", Country = "United States", CountryCode = "US" },
            });
            db.Users.Add(new User
            {
                Id = _userId, TenantId = _tenantId, Username = $"u-{_userId:N}", Email = $"{_userId:N}@example.com",
                FirstName = "Test", LastName = "User", PasswordHash = "x", IsActive = true,
            });
            db.ContactTags.Add(tag);
            db.Contacts.AddRange(household, member);
            db.Addresses.Add(address);
            db.ContactAddresses.Add(new ContactAddress
            {
                Id = Guid.NewGuid(), TenantId = _tenantId, ContactId = member.Id, AddressId = address.Id,
                Tag = AddressTag.Home, AddressLine2 = "Apt 4",
            });
            db.ContactTagLinks.Add(new ContactTagLink
            {
                Id = Guid.NewGuid(), TenantId = _tenantId, ContactId = member.Id, TagId = tag.Id,
            });
            await db.SaveChangesAsync();
        }

        await using var read = Context(tenant);
        var service = new ContactService(read, tenant.Object, Mock.Of<IFileStorageService>(), Mock.Of<IFileUrlService>(),
            new AddressHasher(new PassThroughAddressCanonicalizer()), NullLogger<ContactService>.Instance);

        var export = await service.ExportMailingAddressesAsync([tag.Id]);

        var row = export.Rows.Should().ContainSingle().Subject;
        row.Name.Should().Be("The Smiths");
        row.AddressLine1.Should().Be("12 Oak St");
        row.AddressLine2.Should().Be("Apt 4");
        row.Country.Should().Be("France");
        row.MissingAddress.Should().BeFalse();
    }
}
