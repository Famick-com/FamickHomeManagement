using Famick.HomeManagement.Core.DTOs.Users;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Helpers;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Validators.Common;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.OAuth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// Service for managing users (Admin only)
/// </summary>
public class UserManagementService : IUserManagementService
{
    private readonly HomeManagementDbContext _context;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ITenantProvider _tenantProvider;
    private readonly IHouseholdInvitationService _invitations;
    private readonly IPasswordResetService _passwordReset;
    private readonly HouseholdMemberFactory _memberFactory;
    private readonly IJwtMinIatService _jwtMinIat;
    private readonly IUserAdvisoryLockService _advisoryLocks;
    private readonly IFileStorageService? _storage;
    private readonly ILogger<UserManagementService> _logger;

    public UserManagementService(
        HomeManagementDbContext context,
        IPasswordHasher passwordHasher,
        ITenantProvider tenantProvider,
        IHouseholdInvitationService invitations,
        IPasswordResetService passwordReset,
        HouseholdMemberFactory memberFactory,
        IJwtMinIatService jwtMinIat,
        IUserAdvisoryLockService advisoryLocks,
        ILogger<UserManagementService> logger,
        IFileStorageService? storage = null)
    {
        _context = context;
        _passwordHasher = passwordHasher;
        _tenantProvider = tenantProvider;
        _invitations = invitations;
        _passwordReset = passwordReset;
        _memberFactory = memberFactory;
        _jwtMinIat = jwtMinIat;
        _advisoryLocks = advisoryLocks;
        _storage = storage;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<List<ManagedUserDto>> GetAllUsersAsync(CancellationToken cancellationToken = default)
    {
        var users = await _context.Users
            .Include(u => u.UserRoles)
            .Include(u => u.Contact)
            .OrderBy(u => u.Email)
            .ToListAsync(cancellationToken);

        return users.Select(MapToDto).ToList();
    }

    /// <inheritdoc />
    public async Task<ManagedUserDto?> GetUserByIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await _context.Users
            .Include(u => u.UserRoles)
            .Include(u => u.Contact)
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        return user == null ? null : MapToDto(user);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A server that can send email invites the person instead of creating their account, so
    /// the admin never sets a password for someone else and never learns whether the address
    /// already has an account. Without mail (a self-hosted install with none set up) the account
    /// is created here, with a password the admin hands over and the member must change.
    /// </remarks>
    public async Task<CreateUserResponse> CreateUserAsync(CreateUserRequest request, string baseUrl, CancellationToken cancellationToken = default)
    {
        if (_invitations.InvitationsEnabled)
        {
            var invitation = await _invitations.InviteAsync(request, baseUrl, cancellationToken);
            return new CreateUserResponse
            {
                UserId = Guid.Empty,
                Email = invitation.Email,
                InvitationId = invitation.Id,
                WelcomeEmailSent = true
            };
        }

        var email = EmailAddress.Normalize(request.Email);

        // Emails are unique across every household, not just this one.
        var exists = await _context.Users
            .IgnoreQueryFilters()
            .AnyAsync(u => u.Email == email, cancellationToken);

        if (exists)
        {
            throw new DuplicateEntityException("User", "Email", email);
        }

        // Generate password if not provided
        string password;
        string? generatedPassword = null;
        if (string.IsNullOrWhiteSpace(request.Password))
        {
            password = PasswordRules.Generate();
            generatedPassword = password; // Return to admin
        }
        else
        {
            PasswordRules.Ensure(request.Password, nameof(request.Password));
            password = request.Password;
        }

        // No fallback. This one value stamps the users row, every user_roles row, and scopes the
        // contacts lookup further down, so a wrong-but-plausible tenant here files a whole member
        // into another household and silently fails to link the contact the admin picked. On a
        // multi-tenant host an absent tenant means something upstream is broken rather than that
        // a default is wanted: the request only reaches here through
        // [Authorize(Policy = "RequireAdmin")], so a cloud-minted token carrying a tenant_id
        // claim exists by construction, and a 500 is the honest answer. Self-hosted's
        // FixedTenantProvider never returns null.
        var tenantId = _tenantProvider.TenantId
            ?? throw new InvalidOperationException(
                "No tenant is resolved for this request, so a user cannot be created. This is a " +
                "broken tenant resolution upstream, not a client error.");

        var user = await _memberFactory.CreateAsync(
            tenantId,
            email,
            request.FirstName,
            request.LastName,
            _passwordHasher.HashPassword(password),
            // With no mail there is no link to set a password from, so the member must replace
            // the one the admin handed over.
            mustChangePassword: true,
            request.Roles,
            request.ContactId,
            cancellationToken);

        return new CreateUserResponse
        {
            UserId = user.Id,
            Email = email,
            GeneratedPassword = generatedPassword,
            WelcomeEmailSent = false
        };
    }

    /// <inheritdoc />
    public async Task<ManagedUserDto> UpdateUserAsync(Guid userId, UpdateUserRequest request, CancellationToken cancellationToken = default)
    {
        var user = await _context.Users
            .Include(u => u.UserRoles)
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        if (user == null)
        {
            throw new EntityNotFoundException("User", userId);
        }

        var roles = request.Roles.Distinct().ToList();

        // Held for every update until it is saved, so two Admins stepping down at once can't both count
        // the other. The member is read again once it is held, rather than taken from the copy above.
        await using var householdLock =
            await _advisoryLocks.AcquireTenantLockAsync(user.TenantId, AdminLockTimeout, cancellationToken);
        user = await ReloadAsync(user, cancellationToken);

        if (IsActiveAdmin(user) && !(request.IsActive && roles.Contains(Role.Admin))
            && !await AnotherActiveAdminExistsAsync(user, cancellationToken))
            throw LastAdmin();

        // A token carries the roles it was issued with, so losing access or changing roles has to
        // end the tokens already out there. A rename or a reactivation leaves them alone.
        var deactivated = user.IsActive && !request.IsActive;
        var rolesChanged = !user.UserRoles.Select(r => r.Role).ToHashSet().SetEquals(roles);
        // A device can be approved only by an Editor or Admin, and acts on their standing
        var losesDevices = deactivated || !roles.Any(r => r is Role.Editor or Role.Admin);
        // A connected app was allowed with the access the member had. A member who was only ever a
        // Viewer keeps theirs, which can only read.
        var losesConnections = deactivated
            || (losesDevices && user.UserRoles.Any(r => r.Role is Role.Editor or Role.Admin));

        // A member's sign-in email is fixed once their account exists; it is not editable here.
        user.FirstName = request.FirstName.Trim();
        user.LastName = request.LastName.Trim();
        if (deactivated)
        {
            await FeedTokens.RevokeAllForUserAsync(_context, user.Id, cancellationToken);
            await McpAccessTokenService.RevokeAllForUserAsync(_context, user.Id, cancellationToken);
        }
        if (losesDevices)
            await HouseholdDeviceService.RemoveAllApprovedByAsync(_context, user.Id, cancellationToken);
        if (losesConnections)
            await OAuthConnections.RevokeAllForUserAsync(_context, user.Id, cancellationToken);
        user.IsActive = request.IsActive;
        user.UpdatedAt = DateTime.UtcNow;

        // Update roles - remove old and add new
        var existingRoles = user.UserRoles.ToList();
        _context.UserRoles.RemoveRange(existingRoles);

        foreach (var role in roles)
        {
            var userRole = new UserRole
            {
                Id = Guid.NewGuid(),
                TenantId = user.TenantId,
                UserId = user.Id,
                Role = role,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            _context.UserRoles.Add(userRole);
        }

        await OAuthConnections.SaveAsync(_context, cancellationToken);

        if (deactivated || rolesChanged)
            await EndAccessTokensAsync(user.Id);
        if (deactivated)
            await McpAccessTokenService.SweepAllForUserAsync(_context, user.Id, CancellationToken.None);
        if (losesDevices)
            await HouseholdDeviceService.SweepAllApprovedByAsync(_context, user.Id, CancellationToken.None);
        if (losesConnections)
            await OAuthConnections.SweepAllForUserAsync(_context, user.Id, CancellationToken.None);

        _logger.LogInformation("User updated: {UserId}", user.Id);

        // Reload to get updated roles
        user = await _context.Users
            .Include(u => u.UserRoles)
            .FirstAsync(u => u.Id == userId, cancellationToken);

        return MapToDto(user);
    }

    /// <inheritdoc />
    public async Task EnsureCanDeleteUserAsync(Guid userId, Guid currentUserId, CancellationToken cancellationToken = default)
    {
        var user = await LoadUserToDeleteAsync(userId, currentUserId, cancellationToken);

        if (await IsActiveAdminNowAsync(user.Id, cancellationToken) && !await AnotherActiveAdminExistsAsync(user, cancellationToken))
            throw LastAdmin();
    }

    /// <inheritdoc />
    public async Task DeleteUserAsync(Guid userId, Guid currentUserId, CancellationToken cancellationToken = default)
    {
        var user = await LoadUserToDeleteAsync(userId, currentUserId, cancellationToken);

        HouseholdMemberDeparture.WithdrawnFiles withdrawnFiles;
        // Held for every removal, until it is saved and not through the file cleanup after it. The member
        // is read again once it is held, rather than taken from the copy loaded above.
        await using (await _advisoryLocks.AcquireTenantLockAsync(user.TenantId, AdminLockTimeout, cancellationToken))
        {
            user = await ReloadAsync(user, cancellationToken);

            if (IsActiveAdmin(user) && !await AnotherActiveAdminExistsAsync(user, cancellationToken))
                throw LastAdmin();

            // From the delete on, a token is refused because the user is gone. This comes first so that
            // a copy of the value read in between, by a cached store, already refuses older tokens, and
            // before the staging below because it saves the context.
            await EndAccessTokensAsync(user.Id);

            // The removing Admin inherits what the household could see of the member's work.
            withdrawnFiles = await HouseholdMemberDeparture.StageAsync(_context, user, currentUserId, cancellationToken);

            _context.Users.Remove(user);
            await _context.SaveChangesAsync(cancellationToken);
        }

        await HouseholdMemberDeparture.RemoveFilesAsync(withdrawnFiles, _storage, _logger, cancellationToken);

        _logger.LogInformation("User deleted: {UserId}", user.Id);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Mirrors <see cref="CreateUserAsync"/>. A server that can send email emails the member a link to
    /// choose a new password, so the admin never sets or sees one. Either way the old password stops
    /// working and every session ends at once, which is what makes this useful for an account that
    /// may be compromised. Without mail, or if the email cannot be sent, the member gets a password
    /// the admin hands over and must change; otherwise they would be signed out with no way back in.
    /// </remarks>
    public async Task<AdminResetPasswordResponse> AdminResetPasswordAsync(Guid userId, AdminResetPasswordRequest request, string baseUrl, CancellationToken cancellationToken = default)
    {
        var user = await _context.Users
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        if (user == null)
        {
            throw new EntityNotFoundException("User", userId);
        }

        // With mail the admin never chooses the password, the same way CreateUserAsync ignores one.
        var mailEnabled = _invitations.InvitationsEnabled;
        if (!mailEnabled && !string.IsNullOrWhiteSpace(request.NewPassword))
        {
            PasswordRules.Ensure(request.NewPassword, nameof(request.NewPassword));
        }

        // Revoke all refresh tokens
        var activeTokens = await _context.RefreshTokens
            .Where(rt => rt.UserId == userId && !rt.IsRevoked)
            .ToListAsync(cancellationToken);

        foreach (var token in activeTokens)
        {
            token.IsRevoked = true;
            token.RevokedAt = DateTime.UtcNow;
        }

        await FeedTokens.RevokeAllForUserAsync(_context, userId, cancellationToken);
        await PasswordResetLinks.RevokeAllForUserAsync(_context, userId, cancellationToken);
        await HouseholdDeviceService.RemoveAllApprovedByAsync(_context, userId, cancellationToken);
        await McpAccessTokenService.RevokeAllForUserAsync(_context, userId, cancellationToken);
        await OAuthConnections.RevokeAllForUserAsync(_context, userId, cancellationToken);

        if (mailEnabled)
        {
            // Nobody knows this one: the old password is dead and the member chooses the next from
            // the link, so there is nothing to change afterwards.
            user.PasswordHash = _passwordHasher.HashPassword(PasswordRules.Generate());
            user.MustChangePassword = false;
            user.UpdatedAt = DateTime.UtcNow;
            await OAuthConnections.SaveAsync(_context, cancellationToken);
            await EndAccessTokensAsync(user.Id);
            await HouseholdDeviceService.SweepAllApprovedByAsync(_context, user.Id, CancellationToken.None);
            await OAuthConnections.SweepAllForUserAsync(_context, user.Id, CancellationToken.None);
            await McpAccessTokenService.SweepAllForUserAsync(_context, user.Id, CancellationToken.None);
            await SessionDevices.RemoveEndedAsync(_context, user.Id);

            if (await _passwordReset.SendAdminResetAsync(user.Id, baseUrl, cancellationToken))
            {
                _logger.LogInformation("Password reset by admin for user {UserId}; reset link emailed", user.Id);
                return new AdminResetPasswordResponse { Success = true, ResetEmailSent = true };
            }

            _logger.LogWarning("Reset link for user {UserId} could not be emailed; falling back to a temporary password", user.Id);
        }

        // Generate password if not provided
        string password;
        string? generatedPassword = null;
        if (mailEnabled || string.IsNullOrWhiteSpace(request.NewPassword))
        {
            password = PasswordRules.Generate();
            generatedPassword = password;
        }
        else
        {
            password = request.NewPassword;
        }

        user.PasswordHash = _passwordHasher.HashPassword(password);
        user.MustChangePassword = true;
        user.UpdatedAt = DateTime.UtcNow;

        await OAuthConnections.SaveAsync(_context, cancellationToken);
        await EndAccessTokensAsync(user.Id);
        await HouseholdDeviceService.SweepAllApprovedByAsync(_context, user.Id, CancellationToken.None);
        await OAuthConnections.SweepAllForUserAsync(_context, user.Id, CancellationToken.None);
        await McpAccessTokenService.SweepAllForUserAsync(_context, user.Id, CancellationToken.None);
        await SessionDevices.RemoveEndedAsync(_context, user.Id);

        _logger.LogInformation("Password reset by admin for user {UserId}", user.Id);

        return new AdminResetPasswordResponse
        {
            Success = true,
            GeneratedPassword = generatedPassword
        };
    }

    private async Task<User> LoadUserToDeleteAsync(Guid userId, Guid currentUserId, CancellationToken cancellationToken)
    {
        if (userId == currentUserId)
        {
            throw new BusinessRuleViolationException("CannotDeleteSelf", "You cannot delete your own account");
        }

        return await _context.Users
            .Include(u => u.UserRoles)
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
            ?? throw new EntityNotFoundException("User", userId);
    }

    /// <summary>
    /// <paramref name="user"/> and their roles as stored now. A query alone would hand back the copies
    /// this request is already tracking, so those are let go first.
    /// </summary>
    private async Task<User> ReloadAsync(User user, CancellationToken cancellationToken)
    {
        foreach (var role in _context.ChangeTracker.Entries<UserRole>().Where(e => e.Entity.UserId == user.Id).ToList())
            role.State = EntityState.Detached;
        _context.Entry(user).State = EntityState.Detached;

        return await _context.Users
            .Include(u => u.UserRoles)
            .FirstOrDefaultAsync(u => u.Id == user.Id, cancellationToken)
            ?? throw new EntityNotFoundException("User", user.Id);
    }

    private static bool IsActiveAdmin(User user) =>
        user.IsActive && user.UserRoles.Any(r => r.Role == Role.Admin);

    /// <summary>From the database, not from a copy this request has already loaded.</summary>
    private Task<bool> IsActiveAdminNowAsync(Guid userId, CancellationToken cancellationToken) =>
        _context.Users.AnyAsync(u => u.Id == userId && u.IsActive && u.UserRoles.Any(r => r.Role == Role.Admin),
            cancellationToken);

    /// <summary>
    /// How long an update or removal waits for the household lock. The lock is reentrant within a
    /// request, so a service wrapping this one can hold it around its own check and call in here.
    /// </summary>
    private static readonly TimeSpan AdminLockTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A household always keeps an active Admin, who is the only one able to manage its members. Asked
    /// under the household lock before a change that would leave <paramref name="user"/> without that
    /// standing.
    /// </summary>
    /// <remarks>
    /// A member whose own deletion is pending isn't counted, since the purge will remove them.
    /// </remarks>
    private Task<bool> AnotherActiveAdminExistsAsync(User user, CancellationToken cancellationToken) =>
        _context.UserRoles.AnyAsync(
            r => r.TenantId == user.TenantId && r.Role == Role.Admin && r.UserId != user.Id
                 && r.User.IsActive && r.User.DeletionRequestedAt == null,
            cancellationToken);

    private static BusinessRuleViolationException LastAdmin() =>
        new("LastAdmin", "A household needs at least one admin.");

    /// <summary>
    /// Refuses the access tokens already issued to <paramref name="userId"/>. One second ahead because
    /// iat is in whole seconds and only an earlier iat is refused, so this also covers the current second.
    /// Not cancellable, like the sweeps after it: what it follows is saved already.
    /// </summary>
    private Task EndAccessTokensAsync(Guid userId) =>
        _jwtMinIat.BumpAsync(userId, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1, CancellationToken.None);

    /// <inheritdoc />
    public async Task<List<Role>> GetUserRolesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return await _context.UserRoles
            .Where(ur => ur.UserId == userId)
            .Select(ur => ur.Role)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ManagedUserDto> LinkContactAsync(Guid userId, Guid contactId, CancellationToken cancellationToken = default)
    {
        var user = await _context.Users
            .Include(u => u.UserRoles)
            .Include(u => u.Contact)
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
            ?? throw new EntityNotFoundException(nameof(User), userId);

        var contact = await _context.Contacts.FindAsync(new object[] { contactId }, cancellationToken)
            ?? throw new EntityNotFoundException(nameof(Contact), contactId);

        // Unlink from any previous contact
        if (user.Contact != null)
        {
            user.Contact.LinkedUserId = null;
        }

        // Link user to new contact
        user.ContactId = contactId;
        contact.LinkedUserId = userId;

        await _context.SaveChangesAsync(cancellationToken);

        // Reload to get updated contact info
        await _context.Entry(user).Reference(u => u.Contact).LoadAsync(cancellationToken);

        _logger.LogInformation("Linked user {UserId} to contact {ContactId}", userId, contactId);

        return MapToDto(user);
    }

    /// <inheritdoc />
    public async Task<ManagedUserDto> UnlinkContactAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await _context.Users
            .Include(u => u.UserRoles)
            .Include(u => u.Contact)
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
            ?? throw new EntityNotFoundException(nameof(User), userId);

        if (user.Contact != null)
        {
            user.Contact.LinkedUserId = null;
        }
        user.ContactId = null;

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Unlinked contact from user {UserId}", userId);

        return MapToDto(user);
    }

    private static ManagedUserDto MapToDto(User user)
    {
        return new ManagedUserDto
        {
            Id = user.Id,
            Email = user.Email,
            Username = user.Username,
            FirstName = user.FirstName,
            LastName = user.LastName,
            IsActive = user.IsActive,
            LastLoginAt = user.LastLoginAt,
            Roles = user.UserRoles.Select(ur => ur.Role).ToList(),
            CreatedAt = user.CreatedAt,
            ContactId = user.ContactId,
            ContactName = user.Contact != null ? $"{user.Contact.FirstName} {user.Contact.LastName}".Trim() : null
        };
    }
}
