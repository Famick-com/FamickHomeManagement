using Famick.HomeManagement.Core.DTOs.Users;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.OAuth;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Famick.HomeManagement.Shared.Tests.Integration.Services;

/// <summary>
/// Issue #99: removing a member who has used the app. Against Postgres because the failure is a
/// foreign key — the in-memory provider does not enforce <c>Restrict</c>, which is how deleting
/// any real member came to fail without a test noticing.
/// </summary>
public class MemberDeparturePostgresTests(PostgresContainerFixture fixture)
    : IClassFixture<PostgresContainerFixture>
{
    [Fact]
    public async Task AnAdminCanRemoveAMemberWhoCreatedContactsEventsAndStock()
    {
        var seed = await SeedAsync();

        await using (var db = fixture.CreateDbContext())
        {
            await UserManagement(db, seed.TenantId).DeleteUserAsync(seed.MemberId, seed.AdminId);
        }

        await AssertDepartedAsync(seed, successorId: seed.AdminId);
    }

    [Fact]
    public async Task TwoAdminsSteppingDownAtOnceLeaveOneAdmin()
    {
        // Each change is checked and saved under the household's lock, so the second sees the first.
        var tenantId = Guid.NewGuid();
        var ann = Guid.NewGuid();
        var bob = Guid.NewGuid();
        await using (var db = fixture.CreateDbContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Household" });
            db.Users.AddRange(NewUser(tenantId, ann, DateTime.UtcNow), NewUser(tenantId, bob, DateTime.UtcNow));
            db.UserRoles.AddRange(
                new UserRole { Id = Guid.NewGuid(), TenantId = tenantId, UserId = ann, Role = Role.Admin },
                new UserRole { Id = Guid.NewGuid(), TenantId = tenantId, UserId = bob, Role = Role.Admin });
            await db.SaveChangesAsync();
        }

        async Task<bool> StepDown(Guid userId)
        {
            await using var db = fixture.CreateDbContext();
            try
            {
                await UserManagement(db, tenantId).UpdateUserAsync(userId, new UpdateUserRequest
                {
                    FirstName = "Admin", LastName = "Example", Roles = [Role.Editor], IsActive = true
                });
                return true;
            }
            catch (BusinessRuleViolationException)
            {
                return false;
            }
        }

        var results = await Task.WhenAll(StepDown(ann), StepDown(bob));

        results.Should().ContainSingle(saved => saved);
        await using (var db = fixture.CreateDbContext())
        {
            (await db.UserRoles.CountAsync(r => r.TenantId == tenantId && r.Role == Role.Admin)).Should().Be(1);
        }
    }

    [Fact]
    public async Task AnUpdateGoesThroughWhileTheRequestAlreadyHoldsTheHouseholdLock()
    {
        // As a service wrapping this one does: it holds the household lock around its own check and calls in.
        var tenantId = Guid.NewGuid();
        var ann = Guid.NewGuid();
        var bob = Guid.NewGuid();
        await using (var db = fixture.CreateDbContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Household" });
            var inactive = NewUser(tenantId, ann, DateTime.UtcNow);
            inactive.IsActive = false;
            db.Users.AddRange(inactive, NewUser(tenantId, bob, DateTime.UtcNow));
            db.UserRoles.AddRange(
                new UserRole { Id = Guid.NewGuid(), TenantId = tenantId, UserId = ann, Role = Role.Admin },
                new UserRole { Id = Guid.NewGuid(), TenantId = tenantId, UserId = bob, Role = Role.Admin });
            await db.SaveChangesAsync();
        }

        await using (var db = fixture.CreateDbContext())
        {
            var locks = new PostgresUserAdvisoryLockService(db, NullLogger<PostgresUserAdvisoryLockService>.Instance);
            await using var seatCheck = await locks.AcquireTenantLockAsync(tenantId, TimeSpan.FromSeconds(2));

            var updated = await UserManagement(db, tenantId, locks: locks).UpdateUserAsync(ann, new UpdateUserRequest
            {
                FirstName = "Admin", LastName = "Example", Roles = [Role.Editor], IsActive = true
            });

            updated.IsActive.Should().BeTrue();
            updated.Roles.Should().Equal(Role.Editor);
        }
    }

    [Fact]
    public async Task ARemovedMembersTokensAreRefusedFromThenOn()
    {
        var seed = await SeedAsync();

        await using (var db = fixture.CreateDbContext())
        {
            var minIat = new JwtMinIatService(db, NullLogger<JwtMinIatService>.Instance);
            await UserManagement(db, seed.TenantId, minIat).DeleteUserAsync(seed.MemberId, seed.AdminId);
        }

        await using (var db = fixture.CreateDbContext())
        {
            (await new JwtMinIatService(db, NullLogger<JwtMinIatService>.Instance).GetMinIatAsync(seed.MemberId))
                .Should().Be(long.MaxValue);
        }
    }

    [Fact]
    public async Task TheMinimumIsSetWhileTheMemberStillExists()
    {
        // A cached store replaces its copy when the minimum is set. Set after the delete, an older
        // value read in between would stay cached until it expired.
        var seed = await SeedAsync();
        bool? existedWhenSet = null;
        var minIat = new Mock<IJwtMinIatService>();
        minIat.Setup(m => m.BumpAsync(seed.MemberId, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await using var check = fixture.CreateDbContext();
                existedWhenSet = await check.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == seed.MemberId);
            });

        await using var db = fixture.CreateDbContext();
        await UserManagement(db, seed.TenantId, minIat.Object).DeleteUserAsync(seed.MemberId, seed.AdminId);

        existedWhenSet.Should().BeTrue();
    }

    [Fact]
    public async Task AMembersOwnDeletionCompletesWhenItComesDue()
    {
        var seed = await SeedAsync();

        await using (var db = fixture.CreateDbContext())
        {
            var member = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == seed.MemberId);
            member.DeletionRequestedAt = DateTime.UtcNow.AddDays(-31);
            member.DeletionPurgeAfter = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        await using (var db = fixture.CreateDbContext())
        {
            var deletion = new AccountDeletionService(
                db, Mock.Of<IJwtMinIatService>(), NullLogger<AccountDeletionService>.Instance);

            var summary = await deletion.PurgeDueAsync(DateTime.UtcNow);
            summary.UsersPurged.Should().BeGreaterThanOrEqualTo(1);
        }

        // Nobody is removing them, so the household's Admin inherits what was shared.
        await AssertDepartedAsync(seed, successorId: seed.AdminId);
    }

    private async Task AssertDepartedAsync(Seed seed, Guid successorId)
    {
        await using var db = fixture.CreateDbContext();

        (await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == seed.MemberId)).Should().BeFalse();

        // A device acts on its approver's standing, so the member's go with them
        (await db.HouseholdDevices.IgnoreQueryFilters().Where(d => d.TenantId == seed.TenantId).Select(d => d.Name).ToListAsync())
            .Should().Equal("Admin's");
        (await db.OAuthConnections.Where(c => c.TenantId == seed.TenantId).Select(c => c.UserId).ToListAsync())
            .Should().Equal(seed.AdminId);

        var contacts = await db.Contacts.IgnoreQueryFilters()
            .Where(c => c.TenantId == seed.TenantId)
            .ToDictionaryAsync(c => c.Id);

        // What only the member could see goes with them.
        contacts.Should().NotContainKey(seed.PrivateContactId);
        contacts.Should().NotContainKey(seed.NamedShareContactId);
        contacts.Should().NotContainKey(seed.PrivateGroupId);
        (await db.ContactPhoneNumbers.IgnoreQueryFilters().AnyAsync(p => p.ContactId == seed.PrivateContactId))
            .Should().BeFalse();

        // What the household could see stays, under someone who can still edit it.
        contacts[seed.MemberCardId].CreatedByUserId.Should().Be(successorId);
        contacts[seed.MemberCardId].LinkedUserId.Should().BeNull();

        // A household contact filed under the member's private group is not lost with the group.
        contacts[seed.SharedChildId].ParentContactId.Should().Be(seed.HouseholdGroupId);

        (await db.CalendarEvents.IgnoreQueryFilters().SingleAsync(e => e.Id == seed.EventId))
            .CreatedByUserId.Should().Be(successorId);

        // History keeps the row and stops naming the member, rather than blaming someone else.
        (await db.StockLog.IgnoreQueryFilters().SingleAsync(l => l.Id == seed.StockLogId))
            .UserId.Should().BeNull();
        (await db.ContactAuditLogs.IgnoreQueryFilters().SingleAsync(l => l.Id == seed.AuditLogId))
            .UserId.Should().BeNull();
    }

    private static UserManagementService UserManagement(
        HomeManagementDbContext db, Guid tenantId, IJwtMinIatService? jwtMinIat = null,
        IUserAdvisoryLockService? locks = null)
    {
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.SetupGet(p => p.TenantId).Returns(tenantId);

        return new UserManagementService(
            db,
            Mock.Of<IPasswordHasher>(),
            tenantProvider.Object,
            Mock.Of<IHouseholdInvitationService>(),
            Mock.Of<IPasswordResetService>(),
            new HouseholdMemberFactory(db, Mock.Of<IContactService>(), NullLogger<HouseholdMemberFactory>.Instance),
            jwtMinIat ?? Mock.Of<IJwtMinIatService>(),
            locks ?? new PostgresUserAdvisoryLockService(db, NullLogger<PostgresUserAdvisoryLockService>.Instance),
            NullLogger<UserManagementService>.Instance);
    }

    private sealed record Seed(
        Guid TenantId, Guid AdminId, Guid MemberId,
        Guid HouseholdGroupId, Guid MemberCardId, Guid PrivateContactId, Guid NamedShareContactId,
        Guid PrivateGroupId, Guid SharedChildId, Guid EventId, Guid StockLogId, Guid AuditLogId);

    private async Task<Seed> SeedAsync()
    {
        var tenantId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var memberId = Guid.NewGuid();

        await using var db = fixture.CreateDbContext();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Household" });
        db.Users.AddRange(NewUser(tenantId, adminId, DateTime.UtcNow.AddYears(-1)), NewUser(tenantId, memberId, DateTime.UtcNow));
        db.UserRoles.AddRange(
            new UserRole { Id = Guid.NewGuid(), TenantId = tenantId, UserId = adminId, Role = Role.Admin },
            new UserRole { Id = Guid.NewGuid(), TenantId = tenantId, UserId = memberId, Role = Role.Editor });
        await db.SaveChangesAsync();

        var household = NewContact(tenantId, adminId, ContactVisibilityLevel.TenantShared, "Household");
        household.IsTenantHousehold = true;

        var memberCard = NewContact(tenantId, memberId, ContactVisibilityLevel.TenantShared, "Member", household.Id);
        memberCard.LinkedUserId = memberId;

        var privateContact = NewContact(tenantId, memberId, ContactVisibilityLevel.UserPrivate, "Secret", household.Id);
        var namedShare = NewContact(tenantId, memberId, ContactVisibilityLevel.SharedWithUsers, "Named", household.Id);
        var privateGroup = NewContact(tenantId, memberId, ContactVisibilityLevel.UserPrivate, "Private Group");
        var sharedChild = NewContact(tenantId, adminId, ContactVisibilityLevel.TenantShared, "Child", privateGroup.Id);

        db.Contacts.Add(household);
        await db.SaveChangesAsync();
        db.Contacts.Add(privateGroup);
        await db.SaveChangesAsync();
        db.Contacts.AddRange(memberCard, privateContact, namedShare, sharedChild);
        await db.SaveChangesAsync();

        db.ContactPhoneNumbers.Add(new ContactPhoneNumber
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ContactId = privateContact.Id, PhoneNumber = "555-0100",
        });
        db.ContactUserShares.Add(new ContactUserShare
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ContactId = namedShare.Id, SharedWithUserId = adminId,
        });

        var auditLog = new ContactAuditLog
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ContactId = memberCard.Id, UserId = memberId,
            Action = ContactAuditAction.Created,
        };
        db.ContactAuditLogs.Add(auditLog);

        var calendarEvent = new CalendarEvent
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Title = "Dentist", CreatedByUserId = memberId,
            StartTimeUtc = DateTime.UtcNow, EndTimeUtc = DateTime.UtcNow.AddHours(1),
        };
        db.CalendarEvents.Add(calendarEvent);

        var location = new Location { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Pantry" };
        var unit = new QuantityUnit { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Piece", NamePlural = "Pieces" };
        var product = new Product
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Name = "Rice", LocationId = location.Id,
            QuantityUnitIdPurchase = unit.Id, QuantityUnitIdStock = unit.Id,
        };
        db.Locations.Add(location);
        db.QuantityUnits.Add(unit);
        db.Products.Add(product);

        var stockLog = new StockLog
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ProductId = product.Id, Amount = 1,
            StockId = Guid.NewGuid().ToString(), TransactionType = "purchase", UserId = memberId,
        };
        db.StockLog.Add(stockLog);

        db.HouseholdDevices.AddRange(
            new HouseholdDevice { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Member's", TokenHash = Guid.NewGuid().ToString("N"), ApprovedByUserId = memberId },
            new HouseholdDevice { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Admin's", TokenHash = Guid.NewGuid().ToString("N"), ApprovedByUserId = adminId });
        db.OAuthConnections.AddRange(
            new OAuthConnection { TenantId = tenantId, UserId = memberId, Status = "valid" },
            new OAuthConnection { TenantId = tenantId, UserId = adminId, Status = "valid" });

        await db.SaveChangesAsync();

        return new Seed(
            tenantId, adminId, memberId, household.Id, memberCard.Id, privateContact.Id, namedShare.Id,
            privateGroup.Id, sharedChild.Id, calendarEvent.Id, stockLog.Id, auditLog.Id);
    }

    private static User NewUser(Guid tenantId, Guid id, DateTime createdAt) => new()
    {
        Id = id, TenantId = tenantId, Username = $"u-{id:N}", Email = $"{id:N}@example.com",
        FirstName = "Test", LastName = "User", PasswordHash = "x", IsActive = true, CreatedAt = createdAt,
    };

    private static Contact NewContact(
        Guid tenantId, Guid createdBy, ContactVisibilityLevel visibility, string name, Guid? parentId = null) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenantId, FirstName = name, CreatedByUserId = createdBy,
        Visibility = visibility, ParentContactId = parentId,
    };
}
