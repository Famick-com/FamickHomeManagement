using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;
using Famick.HomeManagement.Core.DTOs.Authentication;
using Famick.HomeManagement.Core.DTOs.Notifications;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Services;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Famick.HomeManagement.Shared.Tests.Integration.Services;

/// <summary>
/// A device registered for push belongs to the sign-in session that registered it: the access token
/// names the session, signing it out removes the registration, and a registration made with a
/// session that has signed out is refused. Registering and signing out share the user's lock, so
/// one racing the other never leaves the device registered to a session that has gone.
/// </summary>
public class SessionPushRegistrationTests(PostgresContainerFixture fixture) : IClassFixture<PostgresContainerFixture>
{
    private const string Password = "Test-Password-1!";

    private static readonly IConfiguration Configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JwtSettings:Issuer"] = "https://test.famick.com",
            ["JwtSettings:Audience"] = "https://test.famick.com",
            ["JwtSettings:ExpirationMinutes"] = "60",
            ["JwtSettings:RefreshTokenExpirationDays"] = "7",
            ["JwtSettings:RefreshTokenExtendedExpirationDays"] = "30"
        })
        .Build();

    private static readonly TokenService Tokens = new(
        Configuration, new JwtSigningKeyService(Configuration, NullLogger<JwtSigningKeyService>.Instance));

    private readonly Guid _userId = Guid.NewGuid();

    private string Email => $"push-{_userId:N}@example.com";

    private Task SeedUserAsync() => SeedUserAsync(_userId, Email);

    private async Task SeedUserAsync(Guid userId, string email)
    {
        await using var db = fixture.CreateDbContext();
        db.Users.Add(new User
        {
            Id = userId, Email = email, FirstName = "Test", LastName = "User", TenantId = Guid.NewGuid(),
            PasswordHash = new PasswordHasher(Configuration).HashPassword(Password), IsActive = true,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    // A fresh context per call, as each request gets.
    private AuthenticationService Auth(Func<IUserAdvisoryLockService, IUserAdvisoryLockService>? wrapLocks = null)
    {
        var db = fixture.CreateDbContext();
        IUserAdvisoryLockService locks =
            new PostgresUserAdvisoryLockService(db, NullLogger<PostgresUserAdvisoryLockService>.Instance);
        return new AuthenticationService(
            db, new PasswordHasher(Configuration), Tokens, Configuration, Mock.Of<IContactService>(),
            new JwtMinIatService(db, NullLogger<JwtMinIatService>.Instance),
            wrapLocks?.Invoke(locks) ?? locks,
            new MemoryLoginThrottle(), NullLogger<AuthenticationService>.Instance,
            new MultiTenancyOptions { IsMultiTenantEnabled = true });
    }

    private NotificationService Notifications()
    {
        var db = fixture.CreateDbContext();
        return new NotificationService(db, NullLogger<NotificationService>.Instance,
            userLocks: new PostgresUserAdvisoryLockService(db, NullLogger<PostgresUserAdvisoryLockService>.Instance));
    }

    private Task<LoginResponse> SignInAsync() =>
        Auth().LoginAsync(new LoginRequest { Email = Email, Password = Password }, "127.0.0.1", "test", default);

    private static Guid SessionOf(string accessToken) =>
        Guid.Parse(new JwtSecurityTokenHandler().ReadJwtToken(accessToken).Claims.Single(c => c.Type == "sid").Value);

    private Task<DeviceTokenDto> RegisterAsync(string accessToken, string device) =>
        Notifications().RegisterDeviceTokenAsync(_userId, SessionOf(accessToken),
            new RegisterDeviceTokenRequest { Token = device, Platform = DevicePlatform.iOS });

    private async Task<List<string>> DevicesAsync()
    {
        await using var db = fixture.CreateDbContext();
        return await db.UserDeviceTokens.IgnoreQueryFilters()
            .Where(t => t.UserId == _userId).Select(t => t.Token).ToListAsync();
    }

    private static string Device() => $"device-{Guid.NewGuid():N}";

    private static string Hash(string token) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    [Fact]
    public async Task An_access_token_names_its_session_and_a_refresh_keeps_it()
    {
        await SeedUserAsync();
        var signIn = await SignInAsync();

        var refreshed = await Auth().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = signIn.RefreshToken }, "127.0.0.1", "test");

        await using var db = fixture.CreateDbContext();
        var hash = Hash(signIn.RefreshToken);
        var family = await db.RefreshTokens.IgnoreQueryFilters()
            .Where(rt => rt.TokenHash == hash).Select(rt => rt.FamilyId).SingleAsync();
        SessionOf(signIn.AccessToken).Should().Be(family);
        SessionOf(refreshed.AccessToken).Should().Be(family);
    }

    [Fact]
    public async Task Signing_out_removes_the_devices_that_session_registered_and_no_others()
    {
        await SeedUserAsync();
        var phone = await SignInAsync();
        var tablet = await SignInAsync();
        var phoneDevice = Device();
        var tabletDevice = Device();
        await RegisterAsync(phone.AccessToken, phoneDevice);
        await RegisterAsync(tablet.AccessToken, tabletDevice);

        await Auth().RevokeRefreshTokenAsync(phone.RefreshToken);

        (await DevicesAsync()).Should().Equal(tabletDevice);
    }

    [Fact]
    public async Task Signing_out_with_a_token_already_rotated_still_ends_the_session()
    {
        await SeedUserAsync();
        var signIn = await SignInAsync();
        var refreshed = await Auth().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = signIn.RefreshToken }, "127.0.0.1", "test");
        await RegisterAsync(refreshed.AccessToken, Device());

        await Auth().RevokeRefreshTokenAsync(signIn.RefreshToken);

        (await DevicesAsync()).Should().BeEmpty();
        var register = () => RegisterAsync(refreshed.AccessToken, Device());
        await register.Should().ThrowAsync<SessionEndedException>();
    }

    [Fact]
    public async Task A_registration_after_signing_out_is_refused()
    {
        await SeedUserAsync();
        var signIn = await SignInAsync();
        await Auth().RevokeRefreshTokenAsync(signIn.RefreshToken);

        var register = () => RegisterAsync(signIn.AccessToken, Device());

        await register.Should().ThrowAsync<SessionEndedException>();
        (await DevicesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_sign_out_while_a_registration_is_being_saved_still_removes_it()
    {
        // The registration has found the session signed in and is about to save when the sign-out
        // arrives. Sharing the user's lock, the sign-out waits and then removes what was saved.
        await SeedUserAsync();
        var signIn = await SignInAsync();
        Task? signOut = null;
        var pause = new BeforeSaving(async () =>
        {
            signOut = Task.Run(() => Auth().RevokeRefreshTokenAsync(signIn.RefreshToken));
            await Task.WhenAny(signOut, Task.Delay(TimeSpan.FromSeconds(1)));
        });
        var db = new HomeManagementDbContext(new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseNpgsql(fixture.ConnectionString).AddInterceptors(pause).Options);
        var notifications = new NotificationService(db, NullLogger<NotificationService>.Instance,
            userLocks: new PostgresUserAdvisoryLockService(db, NullLogger<PostgresUserAdvisoryLockService>.Instance));

        await notifications.RegisterDeviceTokenAsync(_userId, SessionOf(signIn.AccessToken),
            new RegisterDeviceTokenRequest { Token = Device(), Platform = DevicePlatform.iOS });
        await signOut!;

        (await DevicesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_registration_racing_a_sign_out_never_outlives_it()
    {
        await SeedUserAsync();

        for (var attempt = 0; attempt < 15; attempt++)
        {
            var signIn = await SignInAsync();
            var register = Task.Run(async () =>
            {
                try { await RegisterAsync(signIn.AccessToken, Device()); }
                catch (SessionEndedException) { }
            });
            var signOut = Task.Run(() => Auth().RevokeRefreshTokenAsync(signIn.RefreshToken));

            await Task.WhenAll(register, signOut);

            (await DevicesAsync()).Should().BeEmpty($"attempt {attempt} left the device registered");
        }
    }

    [Fact]
    public async Task A_refresh_waiting_while_the_session_signs_out_does_not_renew_it()
    {
        await SeedUserAsync();
        var signIn = await SignInAsync();
        var refresh = Auth(locks => new BeforeLocking(locks, () => Auth().RevokeRefreshTokenAsync(signIn.RefreshToken)));

        var renew = () => refresh.RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = signIn.RefreshToken }, "127.0.0.1", "test");

        await renew.Should().ThrowAsync<InvalidCredentialsException>();
        await using var db = fixture.CreateDbContext();
        (await db.RefreshTokens.IgnoreQueryFilters().AnyAsync(rt => rt.UserId == _userId && !rt.IsRevoked))
            .Should().BeFalse();
    }

    [Fact]
    public async Task Two_people_registering_one_phone_at_once_leave_it_with_one()
    {
        // While Ann's registration is about to save, Bob, in another household, registers the same
        // phone. Ann's save then meets Bob's row, reads it again, and takes the phone.
        await SeedUserAsync();
        var bob = Guid.NewGuid();
        await SeedUserAsync(bob, $"push-{bob:N}@example.com");
        var phone = Device();
        var annSession = SessionOf((await SignInAsync()).AccessToken);
        var bobSession = SessionOf((await Auth().LoginAsync(
            new LoginRequest { Email = $"push-{bob:N}@example.com", Password = Password }, "127.0.0.1", "test", default)).AccessToken);
        var pause = new BeforeSaving(() => new NotificationService(fixture.CreateDbContext(),
                NullLogger<NotificationService>.Instance)
            .RegisterDeviceTokenAsync(bob, bobSession, new RegisterDeviceTokenRequest { Token = phone, Platform = DevicePlatform.iOS }));
        var db = new HomeManagementDbContext(new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseNpgsql(fixture.ConnectionString).AddInterceptors(pause).Options);

        await new NotificationService(db, NullLogger<NotificationService>.Instance)
            .RegisterDeviceTokenAsync(_userId, annSession, new RegisterDeviceTokenRequest { Token = phone, Platform = DevicePlatform.iOS });

        await using var after = fixture.CreateDbContext();
        (await after.UserDeviceTokens.IgnoreQueryFilters().Where(t => t.Token == phone).Select(t => t.UserId).ToListAsync())
            .Should().Equal(_userId);
    }

    [Fact]
    public async Task A_registration_whose_session_signs_out_as_it_saves_takes_itself_back()
    {
        // A sign-out that went ahead without the lock revokes the session while the registration
        // saves, and deletes its devices before that save lands.
        await SeedUserAsync();
        var signIn = await SignInAsync();
        var session = SessionOf(signIn.AccessToken);
        var device = Device();

        await FluentActions.Awaiting(() => RegisterWhileSavingAsync(session, device, async () =>
            {
                await using var db = fixture.CreateDbContext();
                await db.RefreshTokens.IgnoreQueryFilters().Where(rt => rt.FamilyId == session)
                    .ExecuteUpdateAsync(u => u.SetProperty(rt => rt.IsRevoked, true));
            }))
            .Should().ThrowAsync<SessionEndedException>();

        (await DevicesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Taking_a_registration_back_leaves_one_a_newer_session_made()
    {
        // The session signs out as its registration saves, and the user, signed in again, registers the
        // same device before the first registration checks again.
        await SeedUserAsync();
        var first = SessionOf((await SignInAsync()).AccessToken);
        var second = SessionOf((await SignInAsync()).AccessToken);
        var device = Device();

        await FluentActions.Awaiting(() => RegisterWhileSavingAsync(first, device, after: async () =>
            {
                await using var db = fixture.CreateDbContext();
                await db.RefreshTokens.IgnoreQueryFilters().Where(rt => rt.FamilyId == first)
                    .ExecuteUpdateAsync(u => u.SetProperty(rt => rt.IsRevoked, true));
                await db.UserDeviceTokens.IgnoreQueryFilters().Where(t => t.Token == device)
                    .ExecuteUpdateAsync(u => u.SetProperty(t => t.SessionId, second));
            }))
            .Should().ThrowAsync<SessionEndedException>();

        await using var after = fixture.CreateDbContext();
        (await after.UserDeviceTokens.IgnoreQueryFilters().SingleAsync(t => t.Token == device))
            .SessionId.Should().Be(second);
    }

    // Registers with a context that runs `before` as its first save starts, or `after` once it has.
    private async Task RegisterWhileSavingAsync(Guid session, string device, Func<Task>? before = null, Func<Task>? after = null)
    {
        var db = new HomeManagementDbContext(new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseNpgsql(fixture.ConnectionString)
            .AddInterceptors(new BeforeSaving(before ?? (() => Task.CompletedTask), after)).Options);
        await new NotificationService(db, NullLogger<NotificationService>.Instance)
            .RegisterDeviceTokenAsync(_userId, session, new RegisterDeviceTokenRequest { Token = device, Platform = DevicePlatform.iOS });
    }

    /// <summary>Runs <paramref name="first"/> once, before the first lock is asked for.</summary>
    private sealed class BeforeLocking(IUserAdvisoryLockService inner, Func<Task> first) : IUserAdvisoryLockService
    {
        private int _ran;

        public async Task<IAsyncDisposable> AcquireAsync(Guid userId, TimeSpan timeout, CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref _ran, 1) == 0)
                await first();
            return await inner.AcquireAsync(userId, timeout, ct);
        }

        public Task<IAsyncDisposable> AcquireTenantLockAsync(Guid tenantId, TimeSpan timeout, CancellationToken ct = default) =>
            inner.AcquireTenantLockAsync(tenantId, timeout, ct);
    }

    /// <summary>Runs <paramref name="pause"/> once, as the first save begins, and <paramref name="saved"/> once it has.</summary>
    private sealed class BeforeSaving(Func<Task> pause, Func<Task>? saved = null) : SaveChangesInterceptor
    {
        private int _ran;
        private int _savedRan;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _ran, 1) == 0)
                await pause();
            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (saved != null && Interlocked.Exchange(ref _savedRan, 1) == 0)
                await saved();
            return result;
        }
    }

    [Fact]
    public async Task Signing_out_everywhere_removes_every_device()
    {
        await SeedUserAsync();
        await RegisterAsync((await SignInAsync()).AccessToken, Device());
        await RegisterAsync((await SignInAsync()).AccessToken, Device());

        await Auth().RevokeAllUserTokensAsync(_userId);

        (await DevicesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Signing_out_everywhere_ends_assistant_tokens_too()
    {
        await SeedUserAsync();
        await using var db = fixture.CreateDbContext();
        var tenantId = (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == _userId)).TenantId;
        var token = new McpAccessToken
        {
            Id = Guid.NewGuid(), TenantId = tenantId, UserId = _userId, Name = "Assistant",
            TokenHash = Guid.NewGuid().ToString("N"), DisplayPrefix = "fmcp_abcd"
        };
        db.McpAccessTokens.Add(token);
        await db.SaveChangesAsync();

        await Auth().RevokeAllUserTokensAsync(_userId);

        (await db.McpAccessTokens.AsNoTracking().IgnoreQueryFilters().SingleAsync(t => t.Id == token.Id)).RevokedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_replayed_refresh_token_ends_its_session_and_the_devices_it_registered()
    {
        await SeedUserAsync();
        var signIn = await SignInAsync();
        await RegisterAsync(signIn.AccessToken, Device());
        var other = await SignInAsync();
        var otherDevice = Device();
        await RegisterAsync(other.AccessToken, otherDevice);
        await Auth().RefreshTokenAsync(new RefreshTokenRequest { RefreshToken = signIn.RefreshToken }, "127.0.0.1", "test");
        await using (var db = fixture.CreateDbContext())
        {
            var past = DateTime.UtcNow - AuthenticationService.RotationGracePeriod - TimeSpan.FromSeconds(5);
            await db.RefreshTokens.IgnoreQueryFilters()
                .Where(rt => rt.UserId == _userId && rt.ReplacedByTokenId != null)
                .ExecuteUpdateAsync(s => s.SetProperty(rt => rt.RevokedAt, past));
        }

        var replay = () => Auth().RefreshTokenAsync(
            new RefreshTokenRequest { RefreshToken = signIn.RefreshToken }, "127.0.0.1", "test");

        await replay.Should().ThrowAsync<InvalidCredentialsException>();
        (await DevicesAsync()).Should().Equal(otherDevice);
    }
}
