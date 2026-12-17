using Famick.HomeManagement.Core.DTOs.Contacts;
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
/// Editing a phone number changes the number, its type and which number is primary, in place.
/// </summary>
public class ContactPhoneUpdateTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly HomeManagementDbContext _context;
    private readonly ContactService _service;

    public ContactPhoneUpdateTests()
    {
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.Setup(t => t.TenantId).Returns(_tenantId);
        tenantProvider.Setup(t => t.UserId).Returns(_userId);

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
    }

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task ChangesTheNumberAndItsType()
    {
        var contact = await SeedContactAsync();
        var phone = await _service.AddPhoneAsync(contact.Id, new AddPhoneRequest { PhoneNumber = "555-0100" });

        var updated = await _service.UpdatePhoneAsync(phone.Id, new AddPhoneRequest
        {
            PhoneNumber = "(555) 0199",
            Tag = PhoneTag.Work,
        });

        updated.PhoneNumber.Should().Be("(555) 0199");
        updated.Tag.Should().Be(PhoneTag.Work);
        var stored = await _context.ContactPhoneNumbers.SingleAsync();
        stored.NormalizedNumber.Should().Be("5550199");
    }

    [Fact]
    public async Task MakingANumberPrimaryTakesItFromTheOther()
    {
        var contact = await SeedContactAsync();
        var first = await _service.AddPhoneAsync(contact.Id, new AddPhoneRequest { PhoneNumber = "555-0100", IsPrimary = true });
        var second = await _service.AddPhoneAsync(contact.Id, new AddPhoneRequest { PhoneNumber = "555-0101" });

        await _service.UpdatePhoneAsync(second.Id, new AddPhoneRequest { PhoneNumber = "555-0101", IsPrimary = true });

        var primaries = await _context.ContactPhoneNumbers.Where(p => p.IsPrimary).Select(p => p.Id).ToListAsync();
        primaries.Should().Equal(second.Id);
        first.Id.Should().NotBe(second.Id);
    }

    [Fact]
    public async Task AnEditIsAuditedWithTheOldAndNewNumberAndType()
    {
        var contact = await SeedContactAsync();
        var phone = await _service.AddPhoneAsync(contact.Id, new AddPhoneRequest { PhoneNumber = "555-0100", Tag = PhoneTag.Home });

        await _service.UpdatePhoneAsync(phone.Id, new AddPhoneRequest { PhoneNumber = "555-0199", Tag = PhoneTag.Work });

        var entry = await _context.ContactAuditLogs.SingleAsync(a => a.Action == ContactAuditAction.PhoneUpdated);
        entry.ContactId.Should().Be(contact.Id);

        using var oldValues = System.Text.Json.JsonDocument.Parse(entry.OldValues!);
        oldValues.RootElement.GetProperty("PhoneNumber").GetString().Should().Be("555-0100");
        oldValues.RootElement.GetProperty("Tag").GetString().Should().Be(nameof(PhoneTag.Home));

        using var newValues = System.Text.Json.JsonDocument.Parse(entry.NewValues!);
        newValues.RootElement.GetProperty("PhoneNumber").GetString().Should().Be("555-0199");
        newValues.RootElement.GetProperty("Tag").GetString().Should().Be(nameof(PhoneTag.Work));
    }

    [Fact]
    public async Task AnUnknownNumberIsNotFound()
    {
        await FluentActions.Awaiting(() => _service.UpdatePhoneAsync(Guid.NewGuid(), new AddPhoneRequest { PhoneNumber = "555-0100" }))
            .Should().ThrowAsync<EntityNotFoundException>();
    }

    private async Task<Contact> SeedContactAsync()
    {
        _context.Tenants.Add(new Tenant { Id = _tenantId, Name = "Household" });
        _context.Users.Add(new User
        {
            Id = _userId,
            TenantId = _tenantId,
            Email = "member@example.com",
            FirstName = "Member",
            LastName = "One",
            PasswordHash = "hashed",
        });
        var contact = new Contact
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            FirstName = "Ann",
            CreatedByUserId = _userId,
            Visibility = ContactVisibilityLevel.TenantShared,
            IsActive = true,
        };
        _context.Contacts.Add(contact);
        await _context.SaveChangesAsync();
        return contact;
    }
}
