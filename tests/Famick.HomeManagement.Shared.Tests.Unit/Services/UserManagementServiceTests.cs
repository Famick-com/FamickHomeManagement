using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.DTOs.Authentication;
using Famick.HomeManagement.Core.DTOs.Users;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.OAuth;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Messaging.DTOs;
using Famick.HomeManagement.Messaging.Interfaces;
using Famick.HomeManagement.Shared.Tests.Unit.Support;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// Issue #122: a sign-in email names one person across every household. Adding a member never
/// mails a password; a server that can send email invites them instead, and answers the same
/// whether or not the address already has an account.
/// </summary>
public class UserManagementServiceTests : IDisposable
{
    private const string BaseUrl = "https://app.famick.com";

    private readonly HomeManagementDbContext _context;
    private readonly Mock<IMessageService> _messages = new();
    private readonly Mock<IJwtMinIatService> _jwtMinIat = new();
    private readonly Mock<ITenantProvider> _tenantProvider = new();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _otherTenantId = Guid.NewGuid();

    public UserManagementServiceTests()
    {
        // Tenant-filtered, the way an admin's request is: a check that forgets to look past this
        // household would pass against an unfiltered context.
        _tenantProvider.Setup(t => t.TenantId).Returns(_tenantId);
        _locks.Setup(l => l.AcquireTenantLockAsync(_tenantId, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_householdLock.Object);
        _context = OpenContext();

        _context.Tenants.AddRange(
            new Tenant { Id = _tenantId, Name = "Test Household" },
            new Tenant { Id = _otherTenantId, Name = "Other Household" });
        _context.SaveChanges();
    }

    public void Dispose() => _context.Dispose();

    private readonly string _databaseName = Guid.NewGuid().ToString();

    // A context of its own is another request: it shares the database, not what this one has loaded.
    private HomeManagementDbContext OpenContext() => new(
        new DbContextOptionsBuilder<HomeManagementDbContext>().UseInMemoryDatabase(_databaseName).Options,
        _tenantProvider.Object,
        new MultiTenancyOptions { IsMultiTenantEnabled = true });

    private readonly Mock<IUserAdvisoryLockService> _locks = new();
    private readonly Mock<IAsyncDisposable> _householdLock = new();

    private UserManagementService Service(bool mailConfigured) =>
        UserServicesHarness.Build(_context, _tenantProvider.Object, mailConfigured, _messages.Object, jwtMinIat: _jwtMinIat.Object,
            advisoryLocks: _locks.Object).Users;

    /// <summary>
    /// Access tokens were ended for <paramref name="userId"/>, including any issued in the same second
    /// as the change: the refusal is iat &lt; min_iat, so the value has to be past <paramref name="since"/>.
    /// </summary>
    private void VerifyAccessTokensEnded(Guid userId, long since) =>
        _jwtMinIat.Verify(
            j => j.BumpAsync(userId, It.Is<long>(v => v > since), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);

    private void VerifyAccessTokensLeftAlone() =>
        _jwtMinIat.Verify(
            j => j.BumpAsync(It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()),
            Times.Never);

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private void AddResetLink(Guid userId, DateTime expiresAt, DateTime? usedAt = null)
    {
        _context.PasswordResetTokens.Add(new PasswordResetToken
        {
            Id = Guid.NewGuid(), UserId = userId, TenantId = _tenantId,
            TokenHash = Guid.NewGuid().ToString(), ExpiresAt = expiresAt, UsedAt = usedAt
        });
        _context.SaveChanges();
    }

    private async Task<Guid> AddMemberAsync(string email, Role role, bool active = true)
    {
        var request = Request(email);
        request.Roles = [role];
        var id = (await Service(mailConfigured: false).CreateUserAsync(request, BaseUrl)).UserId;
        if (!active)
        {
            (await _context.Users.SingleAsync(u => u.Id == id)).IsActive = false;
            await _context.SaveChangesAsync();
        }
        return id;
    }

    private static UpdateUserRequest Change(params Role[] roles) => new()
    {
        FirstName = "Ann", LastName = "Example", Roles = [.. roles], IsActive = true
    };

    private static CreateUserRequest Request(string email, string? password = null) => new()
    {
        Email = email,
        FirstName = "Ann",
        LastName = "Example",
        Password = password,
        Roles = [Role.Editor],
        MustChangePassword = false,
        SendWelcomeEmail = true
    };

    private void AddUser(Guid tenantId, string email)
    {
        _context.Users.Add(new User
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Email = email, Username = email,
            FirstName = "Existing", LastName = "User", PasswordHash = "x", IsActive = true
        });
        _context.SaveChanges();
    }

    #region Without mail: the account is created directly

    [Fact]
    public async Task Without_mail_the_account_is_created_with_the_admins_password_and_must_change_it()
    {
        var response = await Service(mailConfigured: false)
            .CreateUserAsync(Request("ann@example.com", "MySecurePassword123!"), BaseUrl);

        var user = await _context.Users.SingleAsync(u => u.Id == response.UserId);
        user.PasswordHash.Should().Be("hashed:MySecurePassword123!");
        user.MustChangePassword.Should().BeTrue("the request asked otherwise, but someone else chose this password");
        user.TenantId.Should().Be(_tenantId);
        response.InvitationId.Should().BeNull();
    }

    [Fact]
    public async Task Without_mail_a_generated_password_is_returned_to_the_admin()
    {
        var response = await Service(mailConfigured: false).CreateUserAsync(Request("ann@example.com"), BaseUrl);

        response.GeneratedPassword.Should().NotBeNullOrEmpty();
        Core.Validators.Common.PasswordRules.IsAcceptable(response.GeneratedPassword).Should().BeTrue();
    }

    [Fact]
    public async Task A_password_is_never_emailed()
    {
        var response = await Service(mailConfigured: false)
            .CreateUserAsync(Request("ann@example.com", "MySecurePassword123!"), BaseUrl);

        response.WelcomeEmailSent.Should().BeFalse();
        _messages.Verify(m => m.SendTransactionalAsync(
                It.IsAny<string>(), It.IsAny<MessageType>(), It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task The_email_is_stored_normalised()
    {
        var response = await Service(mailConfigured: false).CreateUserAsync(Request("  Ann@Example.COM "), BaseUrl);

        (await _context.Users.SingleAsync(u => u.Id == response.UserId)).Email.Should().Be("ann@example.com");
    }

    [Fact]
    public async Task Without_mail_an_email_in_another_household_is_refused()
    {
        AddUser(_otherTenantId, "ann@example.com");

        var create = () => Service(mailConfigured: false).CreateUserAsync(Request("ANN@example.com"), BaseUrl);

        await create.Should().ThrowAsync<DuplicateEntityException>();
        (await _context.Users.IgnoreQueryFilters().CountAsync(u => u.Email == "ann@example.com")).Should().Be(1);
    }

    #endregion

    #region With mail: an invitation, the same either way

    [Fact]
    public async Task With_mail_an_invitation_is_made_and_no_user()
    {
        var response = await Service(mailConfigured: true).CreateUserAsync(Request("ann@example.com", "AdminChosen1!"), BaseUrl);

        response.UserId.Should().BeEmpty();
        response.InvitationId.Should().NotBeNull();
        response.GeneratedPassword.Should().BeNull();
        (await _context.Users.IgnoreQueryFilters().AnyAsync(u => u.Email == "ann@example.com")).Should().BeFalse();

        var invitation = await _context.HouseholdInvitations.SingleAsync();
        invitation.TenantId.Should().Be(_tenantId);
        invitation.Roles.Should().Equal(Role.Editor);
        _messages.Verify(m => m.SendTransactionalAsync(
                "ann@example.com", MessageType.HouseholdInvitation,
                It.Is<HouseholdInvitationData>(d => d.AcceptLink.StartsWith(BaseUrl + "/accept-invitation?token=")
                                                    && d.HouseholdName == "Test Household"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task With_mail_an_address_with_an_account_elsewhere_gets_the_same_response_and_a_notice()
    {
        AddUser(_otherTenantId, "taken@example.com");

        var fresh = await Service(mailConfigured: true).CreateUserAsync(Request("fresh@example.com"), BaseUrl);
        var taken = await Service(mailConfigured: true).CreateUserAsync(Request("taken@example.com"), BaseUrl);

        taken.Should().BeEquivalentTo(fresh, o => o
            .Excluding(r => r.InvitationId)
            .Excluding(r => r.Email));
        (await _context.Users.IgnoreQueryFilters().AnyAsync(u => u.TenantId == _tenantId)).Should().BeFalse();
        (await _context.HouseholdInvitations.CountAsync()).Should().Be(2, "both are pending invitations to the admin");
        (await _context.Users.IgnoreQueryFilters().CountAsync(u => u.Email == "taken@example.com")).Should().Be(1);

        _messages.Verify(m => m.SendTransactionalAsync(
                "taken@example.com", MessageType.HouseholdInvitationExistingAccount,
                It.IsAny<HouseholdInvitationExistingAccountData>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _messages.Verify(m => m.SendTransactionalAsync(
                "taken@example.com", MessageType.HouseholdInvitation,
                It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task With_mail_a_member_of_this_household_is_refused()
    {
        AddUser(_tenantId, "ann@example.com");

        var create = () => Service(mailConfigured: true).CreateUserAsync(Request("ann@example.com"), BaseUrl);

        await create.Should().ThrowAsync<DuplicateEntityException>();
    }

    [Fact]
    public async Task With_mail_a_second_invitation_to_the_same_address_is_refused()
    {
        await Service(mailConfigured: true).CreateUserAsync(Request("ann@example.com"), BaseUrl);

        var again = () => Service(mailConfigured: true).CreateUserAsync(Request("Ann@Example.com"), BaseUrl);

        await again.Should().ThrowAsync<DuplicateEntityException>();
    }

    #endregion

    #region Update

    [Fact]
    public async Task Updating_a_member_never_changes_their_email()
    {
        AddUser(_otherTenantId, "taken@example.com");
        var created = await Service(mailConfigured: false).CreateUserAsync(Request("ann@example.com"), BaseUrl);

        var updated = await Service(mailConfigured: false).UpdateUserAsync(created.UserId, new UpdateUserRequest
        {
            FirstName = "Annie", LastName = "Example", Roles = [Role.Editor], IsActive = true
        });

        updated.Email.Should().Be("ann@example.com");
        updated.FirstName.Should().Be("Annie");
        var user = await _context.Users.SingleAsync(u => u.Id == created.UserId);
        user.Email.Should().Be("ann@example.com");
        user.Username.Should().Be("ann@example.com");
        (await _context.Users.IgnoreQueryFilters().CountAsync(u => u.Email == "taken@example.com")).Should().Be(1);
    }

    [Fact]
    public void An_email_sent_with_an_update_is_ignored()
    {
        // Older clients still send the member's email; it must bind without error and go nowhere.
        var request = System.Text.Json.JsonSerializer.Deserialize<UpdateUserRequest>(
            """{"email":"someone@example.com","firstName":"Ann","lastName":"Example","roles":[1],"isActive":true}""",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        request.Should().NotBeNull();
        request!.FirstName.Should().Be("Ann");
        typeof(UpdateUserRequest).GetProperty("Email").Should().BeNull();
    }

    [Fact]
    public async Task Deactivating_a_member_ends_their_access_tokens()
    {
        var created = await Service(mailConfigured: false).CreateUserAsync(Request("ann@example.com"), BaseUrl);
        var since = Now();

        await Service(mailConfigured: false).UpdateUserAsync(created.UserId, new UpdateUserRequest
        {
            FirstName = "Ann", LastName = "Example", Roles = [Role.Editor], IsActive = false
        });

        VerifyAccessTokensEnded(created.UserId, since);
    }

    [Theory]
    [InlineData(new[] { Role.Viewer })]
    [InlineData(new[] { Role.Admin })]
    [InlineData(new[] { Role.Editor, Role.Admin })]
    public async Task Changing_a_members_roles_ends_their_access_tokens(Role[] roles)
    {
        // The next refresh issues a token with the new roles, so the member stays signed in.
        var created = await Service(mailConfigured: false).CreateUserAsync(Request("ann@example.com"), BaseUrl);
        var since = Now();

        await Service(mailConfigured: false).UpdateUserAsync(created.UserId, new UpdateUserRequest
        {
            FirstName = "Ann", LastName = "Example", Roles = [.. roles], IsActive = true
        });

        VerifyAccessTokensEnded(created.UserId, since);
    }

    [Theory]
    [InlineData(Role.Viewer, true, false)]
    [InlineData(Role.Editor, false, false)]
    [InlineData(Role.Editor, true, true)]
    [InlineData(Role.Admin, true, true)]
    public async Task A_members_devices_go_when_they_could_no_longer_approve_one(Role role, bool active, bool kept)
    {
        await AddMemberAsync("boss@example.com", Role.Admin); // so Ann can be demoted again
        var created = await Service(mailConfigured: false).CreateUserAsync(Request("ann@example.com"), BaseUrl);
        var credentials = new List<string> { AddDevice(created.UserId) };
        // And one redeemed after the update saved its removals, before the sessions ended
        var racing = true;
        _jwtMinIat.Setup(j => j.BumpAsync(created.UserId, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => { if (racing) credentials.Add(AddDevice(created.UserId)); })
            .Returns(Task.CompletedTask);

        await Service(mailConfigured: false).UpdateUserAsync(created.UserId, new UpdateUserRequest
        {
            FirstName = "Ann", LastName = "Example", Roles = [role], IsActive = active
        });
        (await _context.HouseholdDevices.AnyAsync()).Should().Be(kept);

        // Standing restored, a device that went stays gone
        racing = false;
        await Service(mailConfigured: false).UpdateUserAsync(created.UserId, new UpdateUserRequest
        {
            FirstName = "Ann", LastName = "Example", Roles = [Role.Editor], IsActive = true
        });
        var devices = new HouseholdDeviceService(
            _context, Mock.Of<IDeviceAuthorizationStore>(), NullLogger<HouseholdDeviceService>.Instance, TimeProvider.System);
        foreach (var credential in credentials)
        {
            (await devices.AuthenticateAsync(credential) is not null).Should().Be(kept);
        }
    }

    [Theory]
    [InlineData(Role.Viewer, true, true)]
    [InlineData(Role.Editor, true, true)]
    [InlineData(Role.Editor, false, false)]
    public async Task A_members_assistant_tokens_end_with_their_access_and_not_with_a_role(Role role, bool active, bool kept)
    {
        await AddMemberAsync("boss@example.com", Role.Admin);
        var created = await Service(mailConfigured: false).CreateUserAsync(Request("ann@example.com"), BaseUrl);
        AddAssistantToken(created.UserId);
        // And one created after the update saved its revocations, before the sessions ended
        _jwtMinIat.Setup(j => j.BumpAsync(created.UserId, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => AddAssistantToken(created.UserId))
            .Returns(Task.CompletedTask);

        await Service(mailConfigured: false).UpdateUserAsync(created.UserId, new UpdateUserRequest
        {
            FirstName = "Ann", LastName = "Example", Roles = [role], IsActive = active
        });

        (await _context.McpAccessTokens.ToListAsync()).Should().NotBeEmpty()
            .And.OnlyContain(t => t.RevokedAt == null == kept);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reset_revokes_the_members_assistant_tokens(bool mailConfigured)
    {
        var user = await MemberWithASessionAsync();
        AddAssistantToken(user.Id);
        _jwtMinIat.Setup(j => j.BumpAsync(user.Id, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => AddAssistantToken(user.Id))
            .Returns(Task.CompletedTask);

        await Service(mailConfigured).AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        (await _context.McpAccessTokens.ToListAsync()).Should().HaveCountGreaterThan(1).And.OnlyContain(t => t.RevokedAt != null);
    }

    [Theory]
    [InlineData(Role.Editor, Role.Viewer, true, "revoked")]
    [InlineData(Role.Editor, Role.Editor, false, "revoked")]
    [InlineData(Role.Viewer, Role.Viewer, false, "revoked")]
    [InlineData(Role.Editor, Role.Admin, true, "valid")]
    [InlineData(Role.Admin, Role.Editor, true, "valid")]
    [InlineData(Role.Viewer, Role.Viewer, true, "valid")]
    [InlineData(Role.Viewer, Role.Editor, true, "valid")]
    public async Task A_members_connected_apps_end_when_the_access_they_were_given_does(
        Role from, Role to, bool active, string status)
    {
        await AddMemberAsync("boss@example.com", Role.Admin);
        var member = await AddMemberAsync("ann@example.com", from);
        AddConnection(member);
        _jwtMinIat.Setup(j => j.BumpAsync(member, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => AddConnection(member))
            .Returns(Task.CompletedTask);

        await Service(mailConfigured: false).UpdateUserAsync(member, new UpdateUserRequest
        {
            FirstName = "Ann", LastName = "Example", Roles = [to], IsActive = active
        });

        (await _context.OAuthConnections.Select(c => c.Status).Distinct().ToListAsync()).Should().Equal(status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reset_ends_the_members_connected_apps(bool mailConfigured)
    {
        var user = await MemberWithASessionAsync();
        AddConnection(user.Id);
        _jwtMinIat.Setup(j => j.BumpAsync(user.Id, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => AddConnection(user.Id))
            .Returns(Task.CompletedTask);

        await Service(mailConfigured).AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        (await _context.OAuthConnections.CountAsync()).Should().Be(2);
        (await _context.OAuthConnections.AnyAsync(c => c.Status != "revoked")).Should().BeFalse();
    }

    private void AddAssistantToken(Guid userId)
    {
        _context.McpAccessTokens.Add(new McpAccessToken
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, UserId = userId, Name = "Assistant",
            TokenHash = Guid.NewGuid().ToString("N"), DisplayPrefix = "fmcp_abcd"
        });
        _context.SaveChanges();
    }

    private void AddConnection(Guid userId)
    {
        _context.OAuthConnections.Add(new OAuthConnection { TenantId = _tenantId, UserId = userId, Status = "valid" });
        _context.SaveChanges();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reset_removes_the_members_devices(bool mailConfigured)
    {
        var user = await MemberWithASessionAsync();
        AddDevice(user.Id);
        // And one redeemed after the reset saved its removals, before the sessions ended
        _jwtMinIat.Setup(j => j.BumpAsync(user.Id, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => AddDevice(user.Id))
            .Returns(Task.CompletedTask);

        await Service(mailConfigured).AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        (await _context.HouseholdDevices.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reset_unregisters_the_members_phones_from_push(bool mailConfigured)
    {
        var user = await MemberWithASessionAsync();
        AddPushPhone(user.Id);

        await Service(mailConfigured).AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        (await _context.UserDeviceTokens.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_reset_leaves_a_phone_a_session_since_then_registered()
    {
        // The member signs in with the new password as the reset finishes, and registers their phone.
        var user = await MemberWithASessionAsync();
        AddPushPhone(user.Id);
        Guid? signedInSince = null;
        _jwtMinIat.Setup(j => j.BumpAsync(user.Id, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                signedInSince = Guid.NewGuid();
                _context.RefreshTokens.Add(new RefreshToken
                {
                    Id = Guid.NewGuid(), TenantId = _tenantId, UserId = user.Id, TokenHash = Guid.NewGuid().ToString(),
                    FamilyId = signedInSince.Value, AuthTime = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(7)
                });
                AddPushPhone(user.Id, signedInSince);
            })
            .Returns(Task.CompletedTask);

        await Service(mailConfigured: false).AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        (await _context.UserDeviceTokens.AsNoTracking().SingleAsync()).SessionId.Should().Be(signedInSince);
    }

    private void AddPushPhone(Guid userId, Guid? session = null)
    {
        _context.UserDeviceTokens.Add(new UserDeviceToken
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, UserId = userId, Token = Guid.NewGuid().ToString("N"),
            Platform = DevicePlatform.iOS, SessionId = session ?? Guid.NewGuid()
        });
        _context.SaveChanges();
    }

    /// <summary>A signed-in device <paramref name="approvedBy"/> approved, and its credential.</summary>
    private string AddDevice(Guid approvedBy)
    {
        var credential = HouseholdDeviceService.CredentialPrefix + FeedTokens.Generate();
        _context.HouseholdDevices.Add(new HouseholdDevice
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, Name = "TV", TokenHash = FeedTokens.Hash(credential),
            ApprovedByUserId = approvedBy,
            // Used just now, so signing it in has no last-used time to record
            LastUsedAt = DateTime.UtcNow
        });
        _context.SaveChanges();
        return credential;
    }

    [Fact]
    public async Task A_token_issued_before_a_role_change_is_older_than_the_stored_minimum()
    {
        // Against the real store, with the comparison the middleware makes: iat < min_iat is refused.
        var minIat = new JwtMinIatService(_context, NullLogger<JwtMinIatService>.Instance);
        var service = UserServicesHarness.Build(
            _context, _tenantProvider.Object, mailConfigured: false, _messages.Object, jwtMinIat: minIat).Users;
        var created = await service.CreateUserAsync(Request("ann@example.com"), BaseUrl);
        var iat = Now();

        await service.UpdateUserAsync(created.UserId, new UpdateUserRequest
        {
            FirstName = "Ann", LastName = "Example", Roles = [Role.Viewer], IsActive = true
        });

        (await minIat.GetMinIatAsync(created.UserId)).Should().BeGreaterThan(iat);
    }

    [Fact]
    public async Task Renaming_a_member_leaves_their_access_tokens_alone()
    {
        var created = await Service(mailConfigured: false).CreateUserAsync(Request("ann@example.com"), BaseUrl);

        await Service(mailConfigured: false).UpdateUserAsync(created.UserId, new UpdateUserRequest
        {
            FirstName = "Annie", LastName = "Example", Roles = [Role.Editor], IsActive = true
        });

        VerifyAccessTokensLeftAlone();
    }

    [Fact]
    public async Task Reactivating_a_member_leaves_their_access_tokens_alone()
    {
        var created = await Service(mailConfigured: false).CreateUserAsync(Request("ann@example.com"), BaseUrl);
        await Service(mailConfigured: false).UpdateUserAsync(created.UserId, new UpdateUserRequest
        {
            FirstName = "Ann", LastName = "Example", Roles = [Role.Editor], IsActive = false
        });
        _jwtMinIat.Invocations.Clear();

        await Service(mailConfigured: false).UpdateUserAsync(created.UserId, new UpdateUserRequest
        {
            FirstName = "Ann", LastName = "Example", Roles = [Role.Editor], IsActive = true
        });

        VerifyAccessTokensLeftAlone();
    }

    #endregion

    #region Password rule

    [Fact]
    public async Task An_admin_cannot_create_a_member_with_a_short_password()
    {
        var create = async () => await Service(mailConfigured: false).CreateUserAsync(Request("ann@example.com", "short"), BaseUrl);

        (await create.Should().ThrowAsync<FluentValidation.ValidationException>())
            .Which.Errors.Should().ContainSingle(e => e.PropertyName == nameof(CreateUserRequest.Password));
        (await _context.Users.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_admin_cannot_reset_a_member_to_a_short_password()
    {
        AddUser(_tenantId, "ann@example.com");
        var user = await _context.Users.SingleAsync();

        var reset = async () => await Service(mailConfigured: false)
            .AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest { NewPassword = "short" }, BaseUrl);

        await reset.Should().ThrowAsync<FluentValidation.ValidationException>();
        (await _context.Users.AsNoTracking().SingleAsync()).PasswordHash.Should().Be("x");
    }

    [Fact]
    public async Task An_admin_reset_with_no_password_still_generates_one()
    {
        AddUser(_tenantId, "ann@example.com");
        var user = await _context.Users.SingleAsync();

        var response = await Service(mailConfigured: false)
            .AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest { NewPassword = null }, BaseUrl);

        response.GeneratedPassword.Should().NotBeNull();
        Core.Validators.Common.PasswordRules.IsAcceptable(response.GeneratedPassword).Should().BeTrue();
    }

    #endregion

    #region Admin reset with mail: the member is emailed a link (#136)

    private async Task<User> MemberWithASessionAsync()
    {
        AddUser(_tenantId, "ann@example.com");
        var user = await _context.Users.SingleAsync();
        _context.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(), UserId = user.Id, TenantId = _tenantId, TokenHash = "session",
            ExpiresAt = DateTime.UtcNow.AddDays(7), FamilyId = Guid.NewGuid()
        });
        await _context.SaveChangesAsync();
        return user;
    }

    [Fact]
    public async Task With_mail_a_reset_emails_the_member_a_link_and_hands_the_admin_no_password()
    {
        var user = await MemberWithASessionAsync();
        AdminPasswordResetData? sent = null;
        _messages
            .Setup(m => m.SendTransactionalAsync(
                "ann@example.com", MessageType.AdminPasswordReset, It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()))
            .Callback<string, MessageType, IMessageData, CancellationToken>((_, _, data, _) => sent = (AdminPasswordResetData)data)
            .Returns(Task.CompletedTask);

        var response = await Service(mailConfigured: true)
            .AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        response.ResetEmailSent.Should().BeTrue();
        response.GeneratedPassword.Should().BeNull();
        sent.Should().NotBeNull();
        sent!.ResetLink.Should().StartWith($"{BaseUrl}/reset-password?token=");
        sent.ExpiresInHours.Should().Be(24);

        var token = await _context.PasswordResetTokens.SingleAsync();
        token.UserId.Should().Be(user.Id);
        token.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddHours(24), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task With_mail_the_emailed_link_lets_the_member_choose_a_new_password()
    {
        // The round trip: a link that rendered but did not redeem would leave the member locked out.
        var user = await MemberWithASessionAsync();
        AdminPasswordResetData? sent = null;
        _messages
            .Setup(m => m.SendTransactionalAsync(
                It.IsAny<string>(), MessageType.AdminPasswordReset, It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()))
            .Callback<string, MessageType, IMessageData, CancellationToken>((_, _, data, _) => sent = (AdminPasswordResetData)data)
            .Returns(Task.CompletedTask);
        await Service(mailConfigured: true)
            .AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);
        var token = Uri.UnescapeDataString(sent!.ResetLink[(sent.ResetLink.IndexOf("token=") + "token=".Length)..]);
        // Registered after the admin's reset, so it is the member's own reset that removes it.
        AddPushPhone(user.Id);

        var passwordReset = new PasswordResetService(
            _context,
            Mock.Of<IEmailService>(),
            _messages.Object,
            UserServicesHarness.HashingAsPrefix(),
            _jwtMinIat.Object,
            Options.Create(new EmailSettings()),
            NullLogger<PasswordResetService>.Instance);
        var result = await passwordReset.ResetPasswordAsync(
            new ResetPasswordRequest
            {
                Token = token, NewPassword = "MyNewSecurePassword1!", ConfirmPassword = "MyNewSecurePassword1!"
            },
            ipAddress: "127.0.0.1");

        result.Success.Should().BeTrue(result.Message);
        var stored = await _context.Users.AsNoTracking().SingleAsync();
        stored.PasswordHash.Should().Be("hashed:MyNewSecurePassword1!");
        stored.MustChangePassword.Should().BeFalse();
        (await _context.PasswordResetTokens.SingleAsync()).UsedAt.Should().NotBeNull();
        (await _context.UserDeviceTokens.AnyAsync()).Should().BeFalse("a reset ends every session");
    }

    [Fact]
    public async Task With_mail_a_reset_ends_every_session_and_the_old_password_at_once()
    {
        var user = await MemberWithASessionAsync();

        await Service(mailConfigured: true)
            .AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        var stored = await _context.Users.AsNoTracking().SingleAsync();
        stored.PasswordHash.Should().NotBe("x", "the old password must stop working before the member uses the link");
        stored.MustChangePassword.Should().BeFalse("the member chooses the next password themselves");
        (await _context.RefreshTokens.SingleAsync()).IsRevoked.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reset_ends_the_members_access_tokens(bool mailConfigured)
    {
        var user = await MemberWithASessionAsync();
        var since = Now();

        await Service(mailConfigured).AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        VerifyAccessTokensEnded(user.Id, since);
    }

    [Fact]
    public async Task A_reset_that_cannot_email_the_link_still_ends_the_members_access_tokens()
    {
        var user = await MemberWithASessionAsync();
        _messages
            .Setup(m => m.SendTransactionalAsync(
                It.IsAny<string>(), MessageType.AdminPasswordReset, It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("mail is down"));
        var since = Now();

        var response = await Service(mailConfigured: true)
            .AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        response.ResetEmailSent.Should().BeFalse();
        VerifyAccessTokensEnded(user.Id, since);
    }

    [Fact]
    public async Task A_reset_cancels_earlier_links_and_only_the_new_one_works()
    {
        var user = await MemberWithASessionAsync();
        AddResetLink(user.Id, DateTime.UtcNow.AddHours(1));

        await Service(mailConfigured: true)
            .AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        var links = await _context.PasswordResetTokens.AsNoTracking().ToListAsync();
        links.Should().HaveCount(2);
        links.Count(l => l.IsValid).Should().Be(1, "the link just emailed has to work");
        links.Single(l => l.IsValid).ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddHours(24), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task With_mail_a_password_the_admin_typed_is_ignored()
    {
        var user = await MemberWithASessionAsync();

        var response = await Service(mailConfigured: true).AdminResetPasswordAsync(
            user.Id, new AdminResetPasswordRequest { NewPassword = "MySecurePassword123!" }, BaseUrl);

        response.ResetEmailSent.Should().BeTrue();
        (await _context.Users.AsNoTracking().SingleAsync()).PasswordHash
            .Should().NotBe("hashed:MySecurePassword123!");
    }

    [Fact]
    public async Task With_mail_a_reset_whose_email_fails_falls_back_to_a_temporary_password()
    {
        // Otherwise the member is signed out with no link and no password: locked out.
        var user = await MemberWithASessionAsync();
        _messages
            .Setup(m => m.SendTransactionalAsync(
                It.IsAny<string>(), MessageType.AdminPasswordReset, It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("mail provider down"));

        var response = await Service(mailConfigured: true)
            .AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        response.ResetEmailSent.Should().BeFalse();
        response.GeneratedPassword.Should().NotBeNull();
        var stored = await _context.Users.AsNoTracking().SingleAsync();
        stored.PasswordHash.Should().Be($"hashed:{response.GeneratedPassword}");
        stored.MustChangePassword.Should().BeTrue();
    }

    [Fact]
    public async Task Without_mail_a_reset_sends_nothing_and_returns_the_password()
    {
        var user = await MemberWithASessionAsync();

        var response = await Service(mailConfigured: false)
            .AdminResetPasswordAsync(user.Id, new AdminResetPasswordRequest(), BaseUrl);

        response.ResetEmailSent.Should().BeFalse();
        response.GeneratedPassword.Should().NotBeNull();
        (await _context.Users.AsNoTracking().SingleAsync()).MustChangePassword.Should().BeTrue();
        (await _context.RefreshTokens.SingleAsync()).IsRevoked.Should().BeTrue();
        _messages.Verify(m => m.SendTransactionalAsync(
                It.IsAny<string>(), It.IsAny<MessageType>(), It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    #endregion

    #region Keeping an Admin

    public static TheoryData<UpdateUserRequest> LosingAdmin => new()
    {
        Change(Role.Editor),
        Change(Role.Viewer),
        new UpdateUserRequest { FirstName = "Ann", LastName = "Example", Roles = [Role.Admin], IsActive = false }
    };

    [Theory]
    [MemberData(nameof(LosingAdmin))]
    public async Task The_last_admin_keeps_their_standing(UpdateUserRequest change)
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);

        var update = () => Service(mailConfigured: false).UpdateUserAsync(ann, change);

        (await update.Should().ThrowAsync<BusinessRuleViolationException>())
            .Which.Message.Should().Be("A household needs at least one admin.");
        var stored = await _context.Users.Include(u => u.UserRoles).AsNoTracking().SingleAsync(u => u.Id == ann);
        stored.IsActive.Should().BeTrue();
        stored.UserRoles.Select(r => r.Role).Should().Equal(Role.Admin);
    }

    [Theory]
    [MemberData(nameof(LosingAdmin))]
    public async Task An_admin_can_step_down_while_another_remains(UpdateUserRequest change)
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);
        await AddMemberAsync("bob@example.com", Role.Admin);

        var updated = await Service(mailConfigured: false).UpdateUserAsync(ann, change);

        updated.Roles.Should().Equal(change.Roles);
        updated.IsActive.Should().Be(change.IsActive);
        (await _context.Users.AsNoTracking().SingleAsync(u => u.Id == ann)).IsActive.Should().Be(change.IsActive);
    }

    [Fact]
    public async Task An_inactive_admin_does_not_count()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);
        await AddMemberAsync("bob@example.com", Role.Admin, active: false);

        var update = () => Service(mailConfigured: false).UpdateUserAsync(ann, Change(Role.Editor));

        await update.Should().ThrowAsync<BusinessRuleViolationException>();
    }

    [Fact]
    public async Task An_admin_whose_deletion_is_pending_does_not_count()
    {
        // The purge will remove them.
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);
        var bob = await AddMemberAsync("bob@example.com", Role.Admin);
        await RequestDeletionAsync(bob);

        var update = () => Service(mailConfigured: false).UpdateUserAsync(ann, Change(Role.Editor));
        var check = () => Service(mailConfigured: false).EnsureCanDeleteUserAsync(ann, currentUserId: bob);
        var delete = () => Service(mailConfigured: false).DeleteUserAsync(ann, currentUserId: bob);

        await update.Should().ThrowAsync<BusinessRuleViolationException>();
        await check.Should().ThrowAsync<BusinessRuleViolationException>();
        await delete.Should().ThrowAsync<BusinessRuleViolationException>();
    }

    [Fact]
    public async Task An_admin_can_step_down_while_another_who_is_staying_remains()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);
        var bob = await AddMemberAsync("bob@example.com", Role.Admin);
        await AddMemberAsync("cat@example.com", Role.Admin);
        await RequestDeletionAsync(bob);

        var updated = await Service(mailConfigured: false).UpdateUserAsync(ann, Change(Role.Editor));

        updated.Roles.Should().Equal(Role.Editor);
    }

    private async Task RequestDeletionAsync(Guid userId)
    {
        (await _context.Users.SingleAsync(u => u.Id == userId)).DeletionRequestedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
    }

    [Fact]
    public async Task An_admin_of_another_household_does_not_count()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);
        _context.Users.Add(new User
        {
            Id = Guid.NewGuid(), TenantId = _otherTenantId, Email = "other@example.com", FirstName = "Other",
            LastName = "Admin", PasswordHash = "x", IsActive = true,
            UserRoles = [new UserRole { Id = Guid.NewGuid(), TenantId = _otherTenantId, Role = Role.Admin }]
        });
        await _context.SaveChangesAsync();

        var update = () => Service(mailConfigured: false).UpdateUserAsync(ann, Change(Role.Editor));

        await update.Should().ThrowAsync<BusinessRuleViolationException>();
    }

    [Fact]
    public async Task Other_members_can_change_while_there_is_one_admin()
    {
        await AddMemberAsync("ann@example.com", Role.Admin);
        var bob = await AddMemberAsync("bob@example.com", Role.Editor);

        var updated = await Service(mailConfigured: false).UpdateUserAsync(bob, Change(Role.Viewer));

        updated.Roles.Should().Equal(Role.Viewer);
    }

    [Fact]
    public async Task The_last_admin_cannot_be_removed()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);

        var delete = () => Service(mailConfigured: false).DeleteUserAsync(ann, currentUserId: Guid.NewGuid());

        await delete.Should().ThrowAsync<BusinessRuleViolationException>();
        (await _context.Users.AnyAsync(u => u.Id == ann)).Should().BeTrue();
        VerifyAccessTokensLeftAlone();
    }

    [Fact]
    public async Task A_removal_reads_the_members_standing_once_it_holds_the_household_lock()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin, active: false);
        var bob = await AddMemberAsync("bob@example.com", Role.Admin);
        var service = Service(mailConfigured: false);
        await service.EnsureCanDeleteUserAsync(ann, currentUserId: bob);

        // Just before the lock is had, other requests make Ann active again and Bob an Editor.
        WhileTheLockIsAwaited(async other =>
        {
            (await other.Users.SingleAsync(u => u.Id == ann)).IsActive = true;
            await ReplaceRolesAsync(other, bob, Role.Editor);
        });

        var delete = () => service.DeleteUserAsync(ann, currentUserId: bob);

        await delete.Should().ThrowAsync<BusinessRuleViolationException>();
        (await OpenContext().Users.AnyAsync(u => u.Id == ann)).Should().BeTrue();
        _householdLock.Verify(l => l.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task A_member_whose_roles_were_replaced_meanwhile_is_removed()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Editor);
        var bob = await AddMemberAsync("bob@example.com", Role.Admin);
        var service = Service(mailConfigured: false);
        await service.EnsureCanDeleteUserAsync(ann, currentUserId: bob);

        WhileTheLockIsAwaited(other => ReplaceRolesAsync(other, ann, Role.Viewer));

        await service.DeleteUserAsync(ann, currentUserId: bob);

        await using var after = OpenContext();
        (await after.Users.AnyAsync(u => u.Id == ann)).Should().BeFalse();
        (await after.UserRoles.AnyAsync(r => r.UserId == ann)).Should().BeFalse();
    }

    [Fact]
    public async Task A_member_removed_meanwhile_is_not_found()
    {
        await AddMemberAsync("ann@example.com", Role.Admin);
        var bob = await AddMemberAsync("bob@example.com", Role.Editor);
        WhileTheLockIsAwaited(async other => other.Users.Remove(await other.Users.SingleAsync(u => u.Id == bob)));

        var delete = () => Service(mailConfigured: false).DeleteUserAsync(bob, currentUserId: Guid.NewGuid());

        await delete.Should().ThrowAsync<EntityNotFoundException>();
        _householdLock.Verify(l => l.DisposeAsync(), Times.Once);
        VerifyAccessTokensLeftAlone();
    }

    [Fact]
    public async Task Every_removal_holds_the_household_lock_and_releases_it()
    {
        await AddMemberAsync("ann@example.com", Role.Admin);
        var bob = await AddMemberAsync("bob@example.com", Role.Editor);

        await Service(mailConfigured: false).DeleteUserAsync(bob, currentUserId: Guid.NewGuid());

        _locks.Verify(l => l.AcquireTenantLockAsync(_tenantId, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Once);
        _householdLock.Verify(l => l.DisposeAsync(), Times.Once);
    }

    // Runs a change from another request when the service asks for the household lock, so it lands
    // after anything read before the lock and before anything read under it.
    private void WhileTheLockIsAwaited(Func<HomeManagementDbContext, Task> change) =>
        _locks.Setup(l => l.AcquireTenantLockAsync(_tenantId, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await using var other = OpenContext();
                await change(other);
                await other.SaveChangesAsync();
                return _householdLock.Object;
            });

    // The way UpdateUserAsync changes roles: the old rows go and new ones take their place.
    private static async Task ReplaceRolesAsync(HomeManagementDbContext db, Guid userId, params Role[] roles)
    {
        var user = await db.Users.Include(u => u.UserRoles).SingleAsync(u => u.Id == userId);
        db.UserRoles.RemoveRange(user.UserRoles);
        db.UserRoles.AddRange(roles.Select(r => new UserRole { Id = Guid.NewGuid(), TenantId = user.TenantId, UserId = userId, Role = r }));
    }

    [Fact]
    public async Task Removing_the_last_admin_is_refused_before_it_is_tried()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);

        var check = () => Service(mailConfigured: false).EnsureCanDeleteUserAsync(ann, currentUserId: Guid.NewGuid());

        (await check.Should().ThrowAsync<BusinessRuleViolationException>())
            .Which.Message.Should().Be("A household needs at least one admin.");
    }

    [Fact]
    public async Task Checking_an_allowed_removal_changes_nothing()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);
        var bob = await AddMemberAsync("bob@example.com", Role.Admin);

        await Service(mailConfigured: false).EnsureCanDeleteUserAsync(bob, currentUserId: ann);

        (await _context.Users.AnyAsync(u => u.Id == bob)).Should().BeTrue();
        VerifyAccessTokensLeftAlone();
        _locks.Verify(l => l.AcquireTenantLockAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Removing_yourself_or_nobody_is_refused_before_it_is_tried()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);

        var self = () => Service(mailConfigured: false).EnsureCanDeleteUserAsync(ann, currentUserId: ann);
        var nobody = () => Service(mailConfigured: false).EnsureCanDeleteUserAsync(Guid.NewGuid(), currentUserId: ann);

        await self.Should().ThrowAsync<BusinessRuleViolationException>();
        await nobody.Should().ThrowAsync<EntityNotFoundException>();
    }

    [Fact]
    public async Task An_admin_stepping_down_holds_the_household_lock_until_it_is_saved()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);
        await AddMemberAsync("bob@example.com", Role.Admin);
        var savedWhileHeld = false;
        _householdLock.Setup(l => l.DisposeAsync())
            .Callback(() => savedWhileHeld = _context.UserRoles.AsNoTracking().Any(r => r.UserId == ann && r.Role == Role.Editor))
            .Returns(ValueTask.CompletedTask);

        await Service(mailConfigured: false).UpdateUserAsync(ann, Change(Role.Editor));

        savedWhileHeld.Should().BeTrue();
        _householdLock.Verify(l => l.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task A_refused_change_releases_the_household_lock()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin);

        var update = () => Service(mailConfigured: false).UpdateUserAsync(ann, Change(Role.Editor));

        await update.Should().ThrowAsync<BusinessRuleViolationException>();
        _householdLock.Verify(l => l.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task Every_update_holds_the_household_lock_and_releases_it()
    {
        await AddMemberAsync("ann@example.com", Role.Admin);
        var bob = await AddMemberAsync("bob@example.com", Role.Editor);

        await Service(mailConfigured: false).UpdateUserAsync(bob, Change(Role.Viewer));

        _locks.Verify(l => l.AcquireTenantLockAsync(_tenantId, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Once);
        _householdLock.Verify(l => l.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task An_update_reads_the_members_standing_once_it_holds_the_household_lock()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Admin, active: false);
        var bob = await AddMemberAsync("bob@example.com", Role.Admin);

        // Just before the lock is had, other requests make Ann active again and Bob an Editor.
        WhileTheLockIsAwaited(async other =>
        {
            (await other.Users.SingleAsync(u => u.Id == ann)).IsActive = true;
            await ReplaceRolesAsync(other, bob, Role.Editor);
        });

        var update = () => Service(mailConfigured: false).UpdateUserAsync(ann, new UpdateUserRequest
        {
            FirstName = "Ann", LastName = "Example", Roles = [Role.Editor], IsActive = false
        });

        await update.Should().ThrowAsync<BusinessRuleViolationException>();
        await using var after = OpenContext();
        (await after.Users.SingleAsync(u => u.Id == ann)).IsActive.Should().BeTrue();
        (await after.UserRoles.SingleAsync(r => r.UserId == ann)).Role.Should().Be(Role.Admin);
        _householdLock.Verify(l => l.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task A_member_whose_roles_were_replaced_meanwhile_is_updated()
    {
        await AddMemberAsync("ann@example.com", Role.Admin);
        var bob = await AddMemberAsync("bob@example.com", Role.Editor);
        WhileTheLockIsAwaited(other => ReplaceRolesAsync(other, bob, Role.Viewer));

        var updated = await Service(mailConfigured: false).UpdateUserAsync(bob, Change(Role.Editor));

        updated.Roles.Should().Equal(Role.Editor);
        await using var after = OpenContext();
        (await after.UserRoles.Where(r => r.UserId == bob).Select(r => r.Role).ToListAsync())
            .Should().Equal(Role.Editor);
    }

    [Fact]
    public async Task A_member_removed_meanwhile_is_not_found_when_updated()
    {
        await AddMemberAsync("ann@example.com", Role.Admin);
        var bob = await AddMemberAsync("bob@example.com", Role.Editor);
        WhileTheLockIsAwaited(async other => other.Users.Remove(await other.Users.SingleAsync(u => u.Id == bob)));

        var update = () => Service(mailConfigured: false).UpdateUserAsync(bob, Change(Role.Viewer));

        await update.Should().ThrowAsync<EntityNotFoundException>();
        _householdLock.Verify(l => l.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task A_role_given_twice_is_saved_once()
    {
        var ann = await AddMemberAsync("ann@example.com", Role.Editor);

        await Service(mailConfigured: false).UpdateUserAsync(ann, Change(Role.Editor, Role.Editor, Role.Viewer));

        (await _context.UserRoles.Where(r => r.UserId == ann).Select(r => r.Role).ToListAsync())
            .Should().BeEquivalentTo([Role.Editor, Role.Viewer]);
    }

    #endregion
}
