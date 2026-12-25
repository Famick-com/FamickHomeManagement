using Famick.HomeManagement.Core.DTOs.Notifications;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// A device registered for push belongs to one user at a time, in any household, and to the session
/// that registered it.
/// </summary>
public class DeviceTokenRegistrationTests : IDisposable
{
    private const string Phone = "apns-token-for-one-phone";

    private readonly Guid _household = Guid.NewGuid();
    private readonly Guid _otherHousehold = Guid.NewGuid();
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly Mock<ITenantProvider> _tenantProvider = new();
    private readonly Mock<IUserAdvisoryLockService> _locks = new();
    private readonly Mock<IAsyncDisposable> _userLock = new();
    private readonly HomeManagementDbContext _context;

    public DeviceTokenRegistrationTests()
    {
        // Filtered to the caller's household, the way a request is: a registration that only looked
        // in its own household would pass against an unfiltered context.
        _tenantProvider.Setup(t => t.TenantId).Returns(_household);
        _locks.Setup(l => l.AcquireAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_userLock.Object);
        _context = OpenContext(_tenantProvider.Object);
    }

    public void Dispose() => _context.Dispose();

    private HomeManagementDbContext OpenContext(ITenantProvider? tenant) => new(
        new DbContextOptionsBuilder<HomeManagementDbContext>().UseInMemoryDatabase(_databaseName).Options,
        tenant,
        new MultiTenancyOptions { IsMultiTenantEnabled = true });

    private NotificationService Service() =>
        new(_context, NullLogger<NotificationService>.Instance, userLocks: _locks.Object);

    private static RegisterDeviceTokenRequest Request(string token = Phone) =>
        new() { Token = token, Platform = DevicePlatform.iOS };

    private async Task<UserDeviceToken> RegisteredAsync(Guid household, Guid userId, Guid? session = null)
    {
        await using var db = OpenContext(null);
        var token = new UserDeviceToken
        {
            Id = Guid.NewGuid(), TenantId = household, UserId = userId, Token = Phone,
            Platform = DevicePlatform.iOS, SessionId = session, LastUsedAt = DateTime.UtcNow.AddDays(-3)
        };
        db.UserDeviceTokens.Add(token);
        await db.SaveChangesAsync();
        return token;
    }

    private async Task<Guid> SignedInAsync(Guid userId, bool revoked = false, bool expired = false)
    {
        var session = Guid.NewGuid();
        await using var db = OpenContext(null);
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(), TenantId = _household, UserId = userId, TokenHash = Guid.NewGuid().ToString(),
            FamilyId = session, AuthTime = DateTime.UtcNow, IsRevoked = revoked,
            ExpiresAt = expired ? DateTime.UtcNow.AddDays(-1) : DateTime.UtcNow.AddDays(7)
        });
        await db.SaveChangesAsync();
        return session;
    }

    private async Task<List<UserDeviceToken>> PhoneRegistrationsAsync()
    {
        await using var db = OpenContext(null);
        return await db.UserDeviceTokens.Where(t => t.Token == Phone).ToListAsync();
    }

    [Fact]
    public async Task A_phone_moves_to_whoever_signs_in_on_it_from_another_household()
    {
        await RegisteredAsync(_otherHousehold, Guid.NewGuid());
        var bob = Guid.NewGuid();

        await Service().RegisterDeviceTokenAsync(bob, await SignedInAsync(bob), Request());

        var registrations = await PhoneRegistrationsAsync();
        registrations.Should().ContainSingle();
        registrations[0].UserId.Should().Be(bob);
        registrations[0].TenantId.Should().Be(_household);
    }

    [Fact]
    public async Task A_phone_moves_to_whoever_signs_in_on_it_from_the_same_household()
    {
        await RegisteredAsync(_household, Guid.NewGuid());
        var bob = Guid.NewGuid();

        await Service().RegisterDeviceTokenAsync(bob, await SignedInAsync(bob), Request());

        (await PhoneRegistrationsAsync()).Should().ContainSingle().Which.UserId.Should().Be(bob);
    }

    [Fact]
    public async Task The_same_user_signing_back_in_renews_their_registration()
    {
        var ann = Guid.NewGuid();
        var before = await RegisteredAsync(_household, ann, session: Guid.NewGuid());
        var session = await SignedInAsync(ann);

        var renewed = await Service().RegisterDeviceTokenAsync(ann, session, Request());

        renewed.Id.Should().Be(before.Id);
        var registration = (await PhoneRegistrationsAsync()).Should().ContainSingle().Subject;
        registration.SessionId.Should().Be(session);
        registration.LastUsedAt.Should().BeAfter(before.LastUsedAt!.Value);
    }

    [Fact]
    public async Task Other_devices_are_left_alone()
    {
        await RegisteredAsync(_otherHousehold, Guid.NewGuid());
        var ann = Guid.NewGuid();

        await Service().RegisterDeviceTokenAsync(ann, await SignedInAsync(ann), Request("another-phone"));

        (await PhoneRegistrationsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_registration_records_the_session_that_made_it()
    {
        var ann = Guid.NewGuid();
        var session = await SignedInAsync(ann);

        await Service().RegisterDeviceTokenAsync(ann, session, Request());

        (await PhoneRegistrationsAsync()).Should().ContainSingle().Which.SessionId.Should().Be(session);
    }

    [Fact]
    public async Task A_session_that_has_signed_out_cannot_register()
    {
        var ann = Guid.NewGuid();
        var session = await SignedInAsync(ann, revoked: true);

        var register = () => Service().RegisterDeviceTokenAsync(ann, session, Request());

        await register.Should().ThrowAsync<SessionEndedException>();
        (await PhoneRegistrationsAsync()).Should().BeEmpty();
        _userLock.Verify(l => l.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task Another_users_session_does_not_count()
    {
        var session = await SignedInAsync(Guid.NewGuid());

        var register = () => Service().RegisterDeviceTokenAsync(Guid.NewGuid(), session, Request());

        await register.Should().ThrowAsync<SessionEndedException>();
    }

    [Fact]
    public async Task An_expired_session_that_was_never_signed_out_can_register()
    {
        var ann = Guid.NewGuid();
        var session = await SignedInAsync(ann, expired: true);

        await Service().RegisterDeviceTokenAsync(ann, session, Request());

        (await PhoneRegistrationsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_registration_holds_the_users_lock_until_it_is_saved()
    {
        var ann = Guid.NewGuid();
        var savedWhileHeld = false;
        _userLock.Setup(l => l.DisposeAsync())
            .Callback(() => savedWhileHeld = OpenContext(null).UserDeviceTokens.Any(t => t.Token == Phone))
            .Returns(ValueTask.CompletedTask);

        await Service().RegisterDeviceTokenAsync(ann, await SignedInAsync(ann), Request());

        _locks.Verify(l => l.AcquireAsync(ann, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Once);
        savedWhileHeld.Should().BeTrue();
    }
}
