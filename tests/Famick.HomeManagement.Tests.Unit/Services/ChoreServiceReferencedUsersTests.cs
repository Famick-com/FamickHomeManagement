using System.Text.Json;
using Famick.HomeManagement.Core.DTOs.Chores;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Tests.Unit.Services;

/// <summary>
/// A chore read on its own names the users it refers to, deactivated ones included, so the form
/// can show who they are after they've left the member list.
/// </summary>
public class ChoreServiceReferencedUsersTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherTenantId = Guid.Parse("00000000-0000-0000-0000-000000000002");

    private readonly HomeManagementDbContext _db;
    private readonly ChoreService _service;

    public ChoreServiceReferencedUsersTests()
    {
        var options = new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase($"chore-referenced-users-{Guid.NewGuid()}")
            .Options;
        var tenantProvider = Mock.Of<ITenantProvider>(p => p.TenantId == TenantId);
        _db = new HomeManagementDbContext(options, tenantProvider);
        _db.Tenants.Add(new Tenant { Id = TenantId, Name = "Test Home", TimeZoneId = "America/New_York" });
        _db.SaveChanges();
        _service = new ChoreService(_db, tenantProvider, Mock.Of<IReminderSyncPushService>(), NullLogger<ChoreService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private Guid AddUser(string first, string last, bool active = true, Guid? tenantId = null)
    {
        var id = Guid.NewGuid();
        _db.Users.Add(new User { Id = id, TenantId = tenantId ?? TenantId, FirstName = first, LastName = last, IsActive = active });
        _db.SaveChanges();
        return id;
    }

    [Fact]
    public async Task Active_and_deactivated_users_in_the_rotation_are_named()
    {
        var alice = AddUser("Alice", "Smith");
        var dave = AddUser("Dave", "Jones", active: false);
        var erin = AddUser("Erin", "Brown", active: false);
        var deleted = AddUser("Gone", "Away");
        var created = await _service.CreateAsync(new CreateChoreRequest
        {
            Name = "Dishes",
            PeriodType = "daily",
            AssignmentType = "round-robin",
            AssignmentConfig = JsonSerializer.Serialize(new[] { alice, dave, erin, deleted })
        });
        _db.Users.Remove(await _db.Users.SingleAsync(u => u.Id == deleted));
        await _db.SaveChangesAsync();

        var chore = (await _service.GetByIdAsync(created.Id))!;

        chore.ReferencedUsers.Should().BeEquivalentTo(new[]
        {
            new ChoreUserDto { UserId = alice, DisplayName = "Alice Smith" },
            new ChoreUserDto { UserId = dave, DisplayName = "Dave Jones" },
            new ChoreUserDto { UserId = erin, DisplayName = "Erin Brown" },
        });
    }

    [Fact]
    public async Task A_specific_assignee_is_named()
    {
        var dave = AddUser("Dave", "Jones", active: false);
        var created = await _service.CreateAsync(new CreateChoreRequest
        {
            Name = "Mow",
            PeriodType = "weekly",
            AssignmentType = "specific-user",
            AssignmentConfig = dave.ToString()
        });

        (await _service.GetByIdAsync(created.Id))!.ReferencedUsers
            .Should().ContainSingle(u => u.UserId == dave && u.DisplayName == "Dave Jones");
    }

    [Fact]
    public async Task Another_households_users_are_not_named()
    {
        var alice = AddUser("Alice", "Smith");
        var stranger = AddUser("Sam", "Stranger", tenantId: OtherTenantId);
        // A chore that already names a user outside its household.
        var chore = new Chore
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            Name = "Dishes",
            PeriodType = "daily",
            AssignmentType = "round-robin",
            AssignmentConfig = JsonSerializer.Serialize(new[] { alice, stranger }),
            NextExecutionAssignedToUserId = alice
        };
        _db.Chores.Add(chore);
        await _db.SaveChangesAsync();

        (await _service.GetByIdAsync(chore.Id))!.ReferencedUsers
            .Should().ContainSingle().Which.UserId.Should().Be(alice);
    }
}
