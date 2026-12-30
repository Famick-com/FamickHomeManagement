using System.IdentityModel.Tokens.Jwt;
using Famick.HomeManagement.Core.DTOs.Authentication;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Services;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.OAuth;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Famick.HomeManagement.Shared.Tests.Integration.Services;

/// <summary>
/// Phase 1 — end-to-end integration tests for the security-load-bearing pieces of
/// <see cref="AuthenticationService"/>: refresh-token family poisoning on reuse,
/// <c>auth_time</c> preservation across rotation, and <c>jwt_min_iat</c> bumps on
/// reuse-detection and logout-all.
///
/// Each test wires the real <see cref="AuthenticationService"/> against a real
/// Postgres container (no mocks for the data path) so EF query filters, advisory
/// locks, and the bulk-revoke <c>ExecuteUpdateAsync</c> all run their production
/// SQL paths.
/// </summary>
public class AuthenticationServiceFamilyPoisonTests : IClassFixture<PostgresContainerFixture>
{
    private readonly PostgresContainerFixture _fixture;

    public AuthenticationServiceFamilyPoisonTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed record TestHarness(
        Func<AuthenticationService> ServiceFactory,
        Func<IJwtMinIatService> MinIatFactory,
        Guid UserId,
        string Email,
        string PlaintextPassword,
        Func<IJwtMinIatService?, AuthenticationService> ServiceWith);

    private async Task<TestHarness> SeedAsync()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var email = $"poison-{userId:N}@example.com";
        var password = "Test-Password-1!";

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:Issuer"] = "https://test.famick.com",
                ["JwtSettings:Audience"] = "https://test.famick.com",
                ["JwtSettings:ExpirationMinutes"] = "60",
                ["JwtSettings:RefreshTokenExpirationDays"] = "7",
                ["JwtSettings:RefreshTokenExtendedExpirationDays"] = "30"
            })
            .Build();
        var passwordHasher = new PasswordHasher(configuration);

        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Users.Add(new User
            {
                Id = userId,
                Email = email,
                FirstName = "Test",
                LastName = "User",
                PasswordHash = passwordHasher.HashPassword(password),
                TenantId = tenantId,
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        // Each call to ServiceFactory() returns a fresh service graph with its own
        // DbContext. In production each HTTP request gets a scoped DbContext, so the
        // EF first-level cache is empty per request. Reusing one DbContext across
        // calls in tests would serve stale tracked entities (e.g. a refresh token
        // whose IsRevoked was updated via ExecuteUpdateAsync in a prior call).
        var signingKeyService = new JwtSigningKeyService(
            configuration, NullLogger<JwtSigningKeyService>.Instance);
        var tokenService = new TokenService(configuration, signingKeyService);
        var contactService = new Mock<IContactService>().Object;
        var multiTenancyOptions = new MultiTenancyOptions { IsMultiTenantEnabled = true };

        AuthenticationService BuildService() => BuildServiceWith(null);

        AuthenticationService BuildServiceWith(IJwtMinIatService? minIat)
        {
            var db = _fixture.CreateDbContext();
            var minIatService = minIat ?? new JwtMinIatService(db, NullLogger<JwtMinIatService>.Instance);
            var lockService = new PostgresUserAdvisoryLockService(
                db, NullLogger<PostgresUserAdvisoryLockService>.Instance);
            return new AuthenticationService(
                db, passwordHasher, tokenService, configuration, contactService,
                minIatService, lockService, new MemoryLoginThrottle(),
                NullLogger<AuthenticationService>.Instance, multiTenancyOptions);
        }

        IJwtMinIatService BuildMinIat() =>
            new JwtMinIatService(_fixture.CreateDbContext(), NullLogger<JwtMinIatService>.Instance);

        return new TestHarness(BuildService, BuildMinIat, userId, email, password, BuildServiceWith);
    }

    /// <summary>
    /// Moves this user's rotations back past <see cref="AuthenticationService.RotationGracePeriod"/>,
    /// so presenting a rotated token again is a replay rather than a concurrent refresh.
    /// </summary>
    private async Task AgePastRotationGraceAsync(Guid userId)
    {
        await using var db = _fixture.CreateDbContext();
        var past = DateTime.UtcNow - AuthenticationService.RotationGracePeriod - TimeSpan.FromSeconds(5);
        await db.RefreshTokens.IgnoreQueryFilters()
            .Where(rt => rt.UserId == userId && rt.ReplacedByTokenId != null)
            .ExecuteUpdateAsync(s => s.SetProperty(rt => rt.RevokedAt, past));
    }

    private Task<LoginResponse> LoginAsync(TestHarness harness) =>
        harness.ServiceFactory().LoginAsync(
            new LoginRequest { Email = harness.Email, Password = harness.PlaintextPassword },
            "127.0.0.1", "test", default);

    private static Task<RefreshTokenResponse> RefreshAsync(TestHarness harness, string token, string? retryKey = null) =>
        harness.ServiceFactory().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = token, RetryKey = retryKey }, "127.0.0.1", "test", default);

    [Fact]
    public async Task A_refresh_whose_answer_was_lost_can_be_retried_with_its_key_after_the_grace_period()
    {
        // The client never received `lost`, so it still holds the login's token and its key.
        var harness = await SeedAsync();
        var login = await LoginAsync(harness);
        var lost = await RefreshAsync(harness, login.RefreshToken, "key-1");
        await AgePastRotationGraceAsync(harness.UserId);

        var retried = await RefreshAsync(harness, login.RefreshToken, "key-1");

        (await harness.MinIatFactory().GetMinIatAsync(harness.UserId)).Should().Be(0L, "nothing was poisoned");
        (await RefreshAsync(harness, retried.RefreshToken, "key-2")).AccessToken.Should().NotBeNullOrEmpty();

        var lostHash = HashOf(lost.RefreshToken);
        await using var db = _fixture.CreateDbContext();
        var lostToken = await db.RefreshTokens.IgnoreQueryFilters()
            .SingleAsync(rt => rt.TokenHash == lostHash);
        lostToken.IsRevoked.Should().BeTrue("the replacement the client never received is retired");
    }

    [Fact]
    public async Task A_lost_answer_can_be_retried_more_than_once()
    {
        var harness = await SeedAsync();
        var login = await LoginAsync(harness);
        await RefreshAsync(harness, login.RefreshToken, "key-1");
        await AgePastRotationGraceAsync(harness.UserId);

        await RefreshAsync(harness, login.RefreshToken, "key-1");
        var third = await RefreshAsync(harness, login.RefreshToken, "key-1");

        (await RefreshAsync(harness, third.RefreshToken, "key-2")).AccessToken.Should().NotBeNullOrEmpty();
        (await harness.MinIatFactory().GetMinIatAsync(harness.UserId)).Should().Be(0L);
    }

    [Theory]
    [InlineData("another-key")]
    [InlineData(null)]
    public async Task A_rotated_token_without_its_retry_key_is_a_replay(string? presentedKey)
    {
        var harness = await SeedAsync();
        var login = await LoginAsync(harness);
        await RefreshAsync(harness, login.RefreshToken, "key-1");
        await AgePastRotationGraceAsync(harness.UserId);

        await FluentActions.Awaiting(() => RefreshAsync(harness, login.RefreshToken, presentedKey))
            .Should().ThrowAsync<InvalidCredentialsException>();
        (await harness.MinIatFactory().GetMinIatAsync(harness.UserId)).Should().BeGreaterThan(0L);
    }

    [Fact]
    public async Task A_rotated_token_is_a_replay_once_its_replacement_has_been_used()
    {
        // The client did receive the replacement, and used it, so the old token coming back with
        // its key is not a lost answer.
        var harness = await SeedAsync();
        var login = await LoginAsync(harness);
        var received = await RefreshAsync(harness, login.RefreshToken, "key-1");
        await RefreshAsync(harness, received.RefreshToken, "key-2");
        await AgePastRotationGraceAsync(harness.UserId);

        await FluentActions.Awaiting(() => RefreshAsync(harness, login.RefreshToken, "key-1"))
            .Should().ThrowAsync<InvalidCredentialsException>();
        (await harness.MinIatFactory().GetMinIatAsync(harness.UserId)).Should().BeGreaterThan(0L);
    }

    private static string HashOf(string token) =>
        Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    [Fact]
    public async Task A_token_presented_again_within_the_grace_period_gets_a_sibling_and_the_family_lives()
    {
        // Two tabs refreshing with the same cookie: the second presents a token the first has
        // just rotated.
        var harness = await SeedAsync();
        var login = await LoginAsync(harness);

        var first = await RefreshAsync(harness, login.RefreshToken);
        var second = await RefreshAsync(harness, login.RefreshToken);

        second.RefreshToken.Should().NotBe(first.RefreshToken);
        (await harness.MinIatFactory().GetMinIatAsync(harness.UserId)).Should().Be(0L, "nothing was poisoned");

        // Both descendants stay usable.
        (await RefreshAsync(harness, first.RefreshToken)).AccessToken.Should().NotBeNullOrEmpty();
        (await RefreshAsync(harness, second.RefreshToken)).AccessToken.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task The_grace_period_runs_from_the_first_rotation_and_is_not_extended()
    {
        var harness = await SeedAsync();
        var login = await LoginAsync(harness);
        await RefreshAsync(harness, login.RefreshToken);

        await using (var db = _fixture.CreateDbContext())
        {
            var revokedAt = await db.RefreshTokens.IgnoreQueryFilters()
                .Where(rt => rt.UserId == harness.UserId && rt.ReplacedByTokenId != null)
                .Select(rt => rt.RevokedAt).SingleAsync();

            await RefreshAsync(harness, login.RefreshToken);

            await using var after = _fixture.CreateDbContext();
            (await after.RefreshTokens.IgnoreQueryFilters()
                    .Where(rt => rt.UserId == harness.UserId && rt.ReplacedByTokenId != null)
                    .Select(rt => rt.RevokedAt).SingleAsync())
                .Should().Be(revokedAt);
        }
    }

    [Fact]
    public async Task A_logged_out_token_gets_no_grace()
    {
        var harness = await SeedAsync();
        var login = await LoginAsync(harness);

        await harness.ServiceFactory().RevokeRefreshTokenAsync(login.RefreshToken, default);

        await FluentActions.Awaiting(() => RefreshAsync(harness, login.RefreshToken))
            .Should().ThrowAsync<InvalidCredentialsException>();
    }

    [Fact]
    public async Task A_recently_rotated_token_gets_no_grace_once_every_session_has_been_ended()
    {
        var harness = await SeedAsync();
        var login = await LoginAsync(harness);
        await RefreshAsync(harness, login.RefreshToken);

        await harness.ServiceFactory().RevokeAllUserTokensAsync(harness.UserId, default);

        await FluentActions.Awaiting(() => RefreshAsync(harness, login.RefreshToken))
            .Should().ThrowAsync<InvalidCredentialsException>();
    }

    private static long GetClaim(string token, string claimType) =>
        long.Parse(new JwtSecurityTokenHandler()
            .ReadJwtToken(token)
            .Claims.Single(c => c.Type == claimType).Value);

    [Fact]
    public async Task Login_then_refresh_rotates_and_preserves_auth_time()
    {
        var harness = await SeedAsync();

        var loginResult = await harness.ServiceFactory().LoginAsync(
            new LoginRequest { Email = harness.Email, Password = harness.PlaintextPassword },
            "127.0.0.1", "test", default);

        var loginAuthTime = GetClaim(loginResult.AccessToken, "auth_time");

        // Wait a moment so the refresh path's "now" diverges from the login's "now".
        await Task.Delay(1100);

        var refreshResult = await harness.ServiceFactory().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = loginResult.RefreshToken },
            "127.0.0.1", "test", default);

        var refreshAuthTime = GetClaim(refreshResult.AccessToken, "auth_time");
        var refreshIat = GetClaim(refreshResult.AccessToken, "iat");

        refreshAuthTime.Should().Be(loginAuthTime,
            "auth_time must reflect the original first-factor authentication, not the rotation time");
        refreshIat.Should().BeGreaterThan(loginAuthTime,
            "iat is the new token's issuance time and should be later than the original auth_time");
    }

    [Fact]
    public async Task Refresh_token_reuse_poisons_entire_family()
    {
        var harness = await SeedAsync();

        var login = await harness.ServiceFactory().LoginAsync(
            new LoginRequest { Email = harness.Email, Password = harness.PlaintextPassword },
            "127.0.0.1", "test", default);

        // First rotation succeeds: A -> B. A is now revoked.
        var rotation1 = await harness.ServiceFactory().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken },
            "127.0.0.1", "test", default);

        await AgePastRotationGraceAsync(harness.UserId);

        // Replay A. This is the canonical reuse-detection signal: a revoked
        // refresh token is being presented again. Family must be poisoned.
        var replay = async () => await harness.ServiceFactory().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken },
            "127.0.0.1", "test", default);

        await replay.Should().ThrowAsync<InvalidCredentialsException>(
            "reuse of a rotated refresh token must be rejected");

        // Verify: every refresh token in the family is revoked, including B
        // (the legitimate descendant the attacker hadn't seen yet).
        await using var verify = _fixture.CreateDbContext();
        var familyTokens = await verify.RefreshTokens
            .IgnoreQueryFilters()
            .Where(rt => rt.UserId == harness.UserId)
            .ToListAsync();

        familyTokens.Should().AllSatisfy(rt =>
            rt.IsRevoked.Should().BeTrue(
                $"every token in the family must be poisoned; token {rt.Id} was not"));

        // Verify: jwt_min_iat was bumped, so any access tokens already issued
        // from this family also fail validation.
        var minIat = await harness.MinIatFactory().GetMinIatAsync(harness.UserId);
        minIat.Should().BeGreaterThan(0L,
            "reuse-detection must bump jwt_min_iat so issued access tokens also fail");

        // Replaying B (the legitimate-but-now-poisoned descendant) also fails.
        var replayB = async () => await harness.ServiceFactory().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = rotation1.RefreshToken },
            "127.0.0.1", "test", default);
        await replayB.Should().ThrowAsync<InvalidCredentialsException>(
            "B was poisoned alongside A — replaying it must also fail");
    }

    [Fact]
    public async Task LogoutAll_bumps_jwt_min_iat_so_access_tokens_are_rejected()
    {
        var harness = await SeedAsync();

        var login = await harness.ServiceFactory().LoginAsync(
            new LoginRequest { Email = harness.Email, Password = harness.PlaintextPassword },
            "127.0.0.1", "test", default);

        var loginIat = GetClaim(login.AccessToken, "iat");

        // Sleep so the bump's now_seconds is at least 1 second after login's iat.
        await Task.Delay(1100);

        await harness.ServiceFactory().RevokeAllUserTokensAsync(harness.UserId, default);

        var minIat = await harness.MinIatFactory().GetMinIatAsync(harness.UserId);

        minIat.Should().BeGreaterThan(loginIat,
            "RevokeAllUserTokensAsync must bump jwt_min_iat past the existing access token's iat");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogoutAll_ends_the_apps_the_member_connected_even_when_cut_short(bool cutShort)
    {
        var harness = await SeedAsync();
        await using (var seed = _fixture.CreateDbContext())
        {
            var tenantId = (await seed.Users.FindAsync(harness.UserId))!.TenantId;
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Household" });
            seed.OAuthConnections.Add(new OAuthConnection
            {
                TenantId = tenantId, UserId = harness.UserId, Status = "valid"
            });
            await seed.SaveChangesAsync();
        }

        if (cutShort)
        {
            var failing = new Mock<IJwtMinIatService>();
            failing.Setup(m => m.BumpAsync(It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException());
            var logout = () => harness.ServiceWith(failing.Object).RevokeAllUserTokensAsync(harness.UserId, default);
            await logout.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await harness.ServiceFactory().RevokeAllUserTokensAsync(harness.UserId, default);
        }

        await using var verify = _fixture.CreateDbContext();
        (await verify.OAuthConnections.SingleAsync(c => c.UserId == harness.UserId)).Status.Should().Be("revoked");
    }

    [Fact]
    public async Task AuthTime_persists_across_two_consecutive_rotations()
    {
        var harness = await SeedAsync();

        var login = await harness.ServiceFactory().LoginAsync(
            new LoginRequest { Email = harness.Email, Password = harness.PlaintextPassword },
            "127.0.0.1", "test", default);
        var loginAuthTime = GetClaim(login.AccessToken, "auth_time");

        await Task.Delay(1100);
        var rot1 = await harness.ServiceFactory().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken },
            "127.0.0.1", "test", default);

        await Task.Delay(1100);
        var rot2 = await harness.ServiceFactory().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = rot1.RefreshToken },
            "127.0.0.1", "test", default);

        GetClaim(rot1.AccessToken, "auth_time").Should().Be(loginAuthTime);
        GetClaim(rot2.AccessToken, "auth_time").Should().Be(loginAuthTime,
            "auth_time must be carried forward through every rotation in the family");
    }

    [Fact]
    public async Task Replay_revokes_only_the_replaying_users_tokens_even_when_another_user_shares_the_family()
    {
        // Issue #106: passkey, social, signup and accept-terms sessions all carried
        // FamilyId = Guid.Empty, so one replay revoked every one of them platform-wide.
        // Recreate a shared family id across two users and replay one user's token.
        var alice = await SeedAsync();
        var bob = await SeedAsync();

        var aliceLogin = await alice.ServiceFactory().LoginAsync(
            new LoginRequest { Email = alice.Email, Password = alice.PlaintextPassword },
            "127.0.0.1", "test", default);
        var bobLogin = await bob.ServiceFactory().LoginAsync(
            new LoginRequest { Email = bob.Email, Password = bob.PlaintextPassword },
            "127.0.0.1", "test", default);

        await using (var db = _fixture.CreateDbContext())
        {
            var aliceFamily = await db.RefreshTokens.IgnoreQueryFilters()
                .Where(rt => rt.UserId == alice.UserId)
                .Select(rt => rt.FamilyId)
                .SingleAsync();
            await db.RefreshTokens.IgnoreQueryFilters()
                .Where(rt => rt.UserId == bob.UserId)
                .ExecuteUpdateAsync(s => s.SetProperty(rt => rt.FamilyId, aliceFamily));
        }

        await alice.ServiceFactory().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = aliceLogin.RefreshToken },
            "127.0.0.1", "test", default);
        await AgePastRotationGraceAsync(alice.UserId);
        var replay = async () => await alice.ServiceFactory().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = aliceLogin.RefreshToken },
            "127.0.0.1", "test", default);
        await replay.Should().ThrowAsync<InvalidCredentialsException>();

        await using (var verify = _fixture.CreateDbContext())
        {
            var aliceTokens = await verify.RefreshTokens.IgnoreQueryFilters()
                .Where(rt => rt.UserId == alice.UserId).ToListAsync();
            aliceTokens.Should().AllSatisfy(rt => rt.IsRevoked.Should().BeTrue());

            var bobToken = await verify.RefreshTokens.IgnoreQueryFilters()
                .SingleAsync(rt => rt.UserId == bob.UserId);
            bobToken.IsRevoked.Should().BeFalse(
                "another user's replay must never end this user's session");
        }

        var bobRefresh = await bob.ServiceFactory().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = bobLogin.RefreshToken },
            "127.0.0.1", "test", default);
        bobRefresh.RefreshToken.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Database_rejects_a_refresh_token_with_an_empty_family()
    {
        var harness = await SeedAsync();

        await using var db = _fixture.CreateDbContext();
        var token = RefreshToken.StartFamily(
            harness.UserId, Guid.NewGuid(), $"hash-{Guid.NewGuid():N}",
            expiresAt: DateTime.UtcNow.AddDays(7),
            authTime: DateTime.UtcNow,
            deviceInfo: "test", ipAddress: "127.0.0.1", rememberMe: false);
        token.FamilyId = Guid.Empty;
        db.RefreshTokens.Add(token);

        var save = async () => await db.SaveChangesAsync();

        await save.Should().ThrowAsync<DbUpdateException>(
            "the ck_refresh_tokens_family_id_not_empty check constraint must refuse Guid.Empty");
    }

    [Fact]
    public async Task Signing_in_the_second_the_sessions_ended_counts_as_after_them()
    {
        var harness = await SeedAsync();
        var ended = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1;
        await harness.MinIatFactory().BumpAsync(harness.UserId, ended);

        var login = await LoginAsync(harness);

        var token = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(login.AccessToken);
        long.Parse(token.Claims.First(c => c.Type == "iat").Value).Should().BeGreaterThan(ended);
    }
}
