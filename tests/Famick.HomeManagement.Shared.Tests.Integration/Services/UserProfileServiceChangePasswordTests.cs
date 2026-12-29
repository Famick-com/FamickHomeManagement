using Famick.HomeManagement.Core.DTOs.Users;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Services;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.OAuth;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Famick.HomeManagement.Shared.Tests.Integration.Services;

/// <summary>
/// Phase 1 — verifies <see cref="UserProfileService.ChangePasswordAsync"/> bumps
/// <c>jwt_min_iat</c> after a successful password change. Without this, "I changed
/// my password" would not actually invalidate already-issued access tokens.
/// </summary>
public class UserProfileServiceChangePasswordTests : IClassFixture<PostgresContainerFixture>
{
    private readonly PostgresContainerFixture _fixture;

    public UserProfileServiceChangePasswordTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed record TestHarness(
        UserProfileService Service,
        IJwtMinIatService MinIatService,
        Guid UserId,
        string OldPassword,
        string NewPassword);

    private async Task<TestHarness> SeedAsync(Func<Guid, Guid, Task>? beforeSessionsEnd = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        var passwordHasher = new PasswordHasher(configuration);

        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var oldPassword = "Old-Password-1!";
        var newPassword = "New-Password-2!";

        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Users.Add(new User
            {
                Id = userId,
                Email = $"changepw-{userId:N}@example.com",
                FirstName = "Test",
                LastName = "User",
                PasswordHash = passwordHasher.HashPassword(oldPassword),
                TenantId = tenantId,
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        var db = _fixture.CreateDbContext();
        IJwtMinIatService minIatService = new JwtMinIatService(db, NullLogger<JwtMinIatService>.Instance);
        if (beforeSessionsEnd is not null)
            minIatService = new HookedMinIat(minIatService, userId => beforeSessionsEnd(userId, tenantId));
        var lockService = new PostgresUserAdvisoryLockService(
            db, NullLogger<PostgresUserAdvisoryLockService>.Instance);
        var fileUrlService = new Mock<IFileUrlService>().Object;

        var service = new UserProfileService(
            db,
            passwordHasher,
            fileUrlService,
            minIatService,
            lockService,
            NullLogger<UserProfileService>.Instance);

        return new TestHarness(service, minIatService, userId, oldPassword, newPassword);
    }

    [Fact]
    public async Task ChangePasswordAsync_bumps_jwt_min_iat_to_at_least_now()
    {
        var harness = await SeedAsync();

        var beforeSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await harness.Service.ChangePasswordAsync(
            harness.UserId,
            new ChangePasswordRequest
            {
                CurrentPassword = harness.OldPassword,
                NewPassword = harness.NewPassword,
                ConfirmPassword = harness.NewPassword
            });

        var minIat = await harness.MinIatService.GetMinIatAsync(harness.UserId);

        minIat.Should().BeGreaterThanOrEqualTo(beforeSeconds,
            "ChangePasswordAsync must bump jwt_min_iat to at least 'now' so already-issued tokens are rejected");
    }

    [Fact]
    public async Task ChangePasswordAsync_revokes_existing_refresh_tokens()
    {
        var harness = await SeedAsync();

        // Seed an existing refresh token directly so we can verify it's revoked
        // by ChangePasswordAsync (the existing behavior, preserved alongside the
        // new jwt_min_iat bump).
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(),
                UserId = harness.UserId,
                TenantId = (await seed.Users.FindAsync(harness.UserId))!.TenantId,
                TokenHash = "hash-" + Guid.NewGuid(),
                ExpiresAt = DateTime.UtcNow.AddDays(7),
                FamilyId = Guid.NewGuid(),
                AuthTime = DateTime.UtcNow,
                IsRevoked = false,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        await harness.Service.ChangePasswordAsync(
            harness.UserId,
            new ChangePasswordRequest
            {
                CurrentPassword = harness.OldPassword,
                NewPassword = harness.NewPassword,
                ConfirmPassword = harness.NewPassword
            });

        await using var verify = _fixture.CreateDbContext();
        var unrevoked = verify.RefreshTokens
            .IgnoreQueryFilters()
            .Count(rt => rt.UserId == harness.UserId && !rt.IsRevoked);
        unrevoked.Should().Be(0, "all refresh tokens must be revoked after password change");
    }

    [Fact]
    public async Task ChangePasswordAsync_removes_the_devices_and_ends_the_apps_the_member_approved()
    {
        var harness = await SeedAsync();
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.HouseholdDevices.Add(new HouseholdDevice
            {
                Id = Guid.NewGuid(),
                TenantId = (await seed.Users.FindAsync(harness.UserId))!.TenantId,
                Name = "TV",
                TokenHash = Guid.NewGuid().ToString("N"),
                ApprovedByUserId = harness.UserId
            });
            var tenantId = (await seed.Users.FindAsync(harness.UserId))!.TenantId;
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Household" });
            seed.OAuthConnections.Add(new OAuthConnection
            {
                TenantId = tenantId, UserId = harness.UserId, Status = "valid"
            });
            await seed.SaveChangesAsync();
        }

        await harness.Service.ChangePasswordAsync(
            harness.UserId,
            new ChangePasswordRequest
            {
                CurrentPassword = harness.OldPassword,
                NewPassword = harness.NewPassword,
                ConfirmPassword = harness.NewPassword
            });

        await using var verify = _fixture.CreateDbContext();
        (await verify.HouseholdDevices.IgnoreQueryFilters().AnyAsync(d => d.ApprovedByUserId == harness.UserId))
            .Should().BeFalse("a device approved with a password that has since changed may not have been the member's doing");
        (await verify.OAuthConnections.SingleAsync(c => c.UserId == harness.UserId)).Status.Should().Be("revoked");
    }

    [Fact]
    public async Task ChangePasswordAsync_revokes_the_members_assistant_tokens()
    {
        async Task AddTokenAsync(Guid userId, Guid tenantId)
        {
            await using var db = _fixture.CreateDbContext();
            db.McpAccessTokens.Add(new McpAccessToken
            {
                Id = Guid.NewGuid(), TenantId = tenantId, UserId = userId, Name = "Assistant",
                TokenHash = Guid.NewGuid().ToString("N"), DisplayPrefix = "fmcp_abcd"
            });
            await db.SaveChangesAsync();
        }

        // One from before, and one created after the change saved, before the sessions ended
        var harness = await SeedAsync(AddTokenAsync);
        await using (var seed = _fixture.CreateDbContext())
        {
            await AddTokenAsync(harness.UserId, (await seed.Users.FindAsync(harness.UserId))!.TenantId);
        }

        await harness.Service.ChangePasswordAsync(
            harness.UserId,
            new ChangePasswordRequest
            {
                CurrentPassword = harness.OldPassword,
                NewPassword = harness.NewPassword,
                ConfirmPassword = harness.NewPassword
            });

        await using var verify = _fixture.CreateDbContext();
        (await verify.McpAccessTokens.IgnoreQueryFilters().Where(t => t.UserId == harness.UserId).ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(t => t.RevokedAt != null);
    }

    [Fact]
    public async Task ChangePasswordAsync_unregisters_the_members_phones_from_push()
    {
        // Every session ends with the change, so nothing they registered keeps receiving the member's
        // notifications.
        var harness = await SeedAsync();
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.UserDeviceTokens.Add(new UserDeviceToken
            {
                Id = Guid.NewGuid(),
                TenantId = (await seed.Users.FindAsync(harness.UserId))!.TenantId,
                UserId = harness.UserId,
                Token = Guid.NewGuid().ToString("N"),
                Platform = Famick.HomeManagement.Domain.Enums.DevicePlatform.iOS,
                SessionId = Guid.NewGuid()
            });
            await seed.SaveChangesAsync();
        }

        await harness.Service.ChangePasswordAsync(
            harness.UserId,
            new ChangePasswordRequest
            {
                CurrentPassword = harness.OldPassword,
                NewPassword = harness.NewPassword,
                ConfirmPassword = harness.NewPassword
            });

        await using var verify = _fixture.CreateDbContext();
        (await verify.UserDeviceTokens.IgnoreQueryFilters().AnyAsync(t => t.UserId == harness.UserId))
            .Should().BeFalse();
    }

    [Fact]
    public async Task ChangePasswordAsync_removes_a_device_redeemed_while_the_change_was_saving()
    {
        // A device redeemed after the change saved its removals, but before the sessions ended,
        // sees the old cutoff. The sweep after the sessions end is what catches it.
        var harness = await SeedAsync(async (userId, tenantId) =>
        {
            await using var redeemer = _fixture.CreateDbContext();
            redeemer.HouseholdDevices.Add(new HouseholdDevice
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Name = "TV", TokenHash = Guid.NewGuid().ToString("N"),
                ApprovedByUserId = userId
            });
            await redeemer.SaveChangesAsync();
        });

        await harness.Service.ChangePasswordAsync(
            harness.UserId,
            new ChangePasswordRequest
            {
                CurrentPassword = harness.OldPassword,
                NewPassword = harness.NewPassword,
                ConfirmPassword = harness.NewPassword
            });

        await using var verify = _fixture.CreateDbContext();
        (await verify.HouseholdDevices.IgnoreQueryFilters().AnyAsync(d => d.ApprovedByUserId == harness.UserId)).Should().BeFalse();
    }

    /// <summary>Runs <paramref name="before"/> as the sessions are about to end.</summary>
    private sealed class HookedMinIat(IJwtMinIatService inner, Func<Guid, Task> before) : IJwtMinIatService
    {
        public Task<long> GetMinIatAsync(Guid userId, CancellationToken ct = default) => inner.GetMinIatAsync(userId, ct);

        public async Task BumpAsync(Guid userId, long newMinIat, CancellationToken ct = default)
        {
            await before(userId);
            await inner.BumpAsync(userId, newMinIat, ct);
        }
    }

    [Fact]
    public async Task ChangePasswordAsync_with_wrong_current_password_does_not_bump()
    {
        var harness = await SeedAsync();

        var beforeMinIat = await harness.MinIatService.GetMinIatAsync(harness.UserId);

        var act = async () => await harness.Service.ChangePasswordAsync(
            harness.UserId,
            new ChangePasswordRequest
            {
                CurrentPassword = "wrong-password",
                NewPassword = harness.NewPassword,
                ConfirmPassword = harness.NewPassword
            });

        await act.Should().ThrowAsync<Exception>(
            "wrong current password must reject before any state change");

        var afterMinIat = await harness.MinIatService.GetMinIatAsync(harness.UserId);
        afterMinIat.Should().Be(beforeMinIat,
            "a failed password change must not bump jwt_min_iat — bumping happens only after the password actually changes");
    }
}
