using System.Buffers;
using System.Globalization;
using System.Text;
using Famick.HomeManagement.Core.DTOs.Devices;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

public class HouseholdDeviceService : IHouseholdDeviceService
{
    /// <summary>
    /// Marks a household device credential, so the authentication pipeline can tell it from a
    /// JWT without parsing it, and a secret scanner can recognise one.
    /// </summary>
    public const string CredentialPrefix = "fhd_";

    /// <summary>The prefix and 32 random bytes as unpadded base64url, as <see cref="FeedTokens.Generate"/> writes them.</summary>
    private static readonly int CredentialLength = CredentialPrefix.Length + 43;

    private static readonly SearchValues<char> Base64UrlChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

    /// <summary>
    /// Far more TVs than a household has, and a bound on how many credentials one member can mint.
    /// </summary>
    public const int MaxDevicesPerHousehold = 20;

    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
    public const int PollIntervalSeconds = 5;

    /// <summary>RFC 8628 §3.5: each <c>slow_down</c> adds five seconds to the interval.</summary>
    private const int SlowDownSeconds = 5;

    /// <summary>
    /// Writing the last-used time on every request would turn each read into a write. Within this
    /// window the earlier time stands.
    /// </summary>
    private static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(5);

    private const int NameMaxLength = 100;
    private const string DefaultName = "Household device";

    private readonly HomeManagementDbContext _context;
    private readonly IDeviceAuthorizationStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger<HouseholdDeviceService> _logger;

    public HouseholdDeviceService(
        HomeManagementDbContext context,
        IDeviceAuthorizationStore store,
        ILogger<HouseholdDeviceService> logger)
        : this(context, store, logger, TimeProvider.System)
    {
    }

    public HouseholdDeviceService(
        HomeManagementDbContext context,
        IDeviceAuthorizationStore store,
        ILogger<HouseholdDeviceService> logger,
        TimeProvider time)
    {
        _context = context;
        _store = store;
        _logger = logger;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<DeviceCodeResponse> StartAsync(
        string? deviceName, string verificationUri, CancellationToken cancellationToken = default)
    {
        var deviceCode = FeedTokens.Generate();

        // A clash between user codes is rare but possible; a full store is not worth retrying.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var userCode = DeviceUserCodes.Generate();
            var authorization = new DeviceAuthorization(
                FeedTokens.Hash(deviceCode),
                userCode,
                CleanName(deviceName) ?? DefaultName,
                Now + CodeLifetime,
                PollIntervalSeconds);

            if (await _store.TryAddAsync(authorization, cancellationToken))
            {
                var formatted = DeviceUserCodes.Format(userCode);
                return new DeviceCodeResponse
                {
                    DeviceCode = deviceCode,
                    UserCode = formatted,
                    VerificationUri = verificationUri,
                    VerificationUriComplete = $"{verificationUri}?code={formatted}",
                    ExpiresIn = (int)CodeLifetime.TotalSeconds,
                    Interval = PollIntervalSeconds
                };
            }
        }

        throw new InvalidOperationException("Could not start a device sign-in: the pending sign-in store is full.");
    }

    public async Task<PendingDeviceDto?> GetPendingAsync(string userCode, CancellationToken cancellationToken = default)
    {
        var authorization = await FindPendingAsync(userCode, cancellationToken);
        return authorization is null
            ? null
            : new PendingDeviceDto
            {
                UserCode = DeviceUserCodes.Format(authorization.UserCode),
                DeviceName = authorization.DeviceName,
                ExpiresAt = authorization.ExpiresAt
            };
    }

    public async Task<DeviceApprovalResult> ApproveAsync(
        string userCode, Guid tenantId, Guid userId, string? name, CancellationToken cancellationToken = default)
    {
        // A code that isn't waiting is that, whatever the household holds: removing a device
        // would not bring it back
        if (await FindPendingAsync(userCode, cancellationToken) is null)
        {
            return DeviceApprovalResult.NotWaiting;
        }

        // Checked before answering, so a household that is full keeps the code waiting for after
        // a device is removed. Two approvals at once can pass it together; it is a ceiling, not a count.
        var devices = await _context.HouseholdDevices
            .IgnoreQueryFilters()
            .CountAsync(d => d.TenantId == tenantId, cancellationToken);
        if (devices >= MaxDevicesPerHousehold)
        {
            return DeviceApprovalResult.HouseholdFull;
        }

        var cleanedName = CleanName(name);
        var approved = await DecideAsync(userCode, pending => pending with
        {
            Status = DeviceAuthorizationStatus.Approved,
            TenantId = tenantId,
            ApprovedByUserId = userId,
            ApprovedAt = Now,
            DeviceName = cleanedName ?? pending.DeviceName
        }, cancellationToken);

        if (approved)
        {
            _logger.LogInformation("User {UserId} approved a device sign-in for tenant {TenantId}", userId, tenantId);
        }
        return approved ? DeviceApprovalResult.Approved : DeviceApprovalResult.NotWaiting;
    }

    public Task<bool> DenyAsync(string userCode, CancellationToken cancellationToken = default) =>
        DecideAsync(userCode, pending => pending with { Status = DeviceAuthorizationStatus.Denied }, cancellationToken);

    public async Task<DeviceTokenResult> RedeemAsync(string deviceCode, CancellationToken cancellationToken = default)
    {
        var authorization = string.IsNullOrEmpty(deviceCode)
            ? null
            : await _store.FindByDeviceCodeHashAsync(FeedTokens.Hash(deviceCode), cancellationToken);
        if (authorization is null)
        {
            return DeviceTokenResult.Refused(DeviceTokenError.ExpiredToken);
        }

        switch (authorization.Status)
        {
            case DeviceAuthorizationStatus.Denied:
                await _store.TryRemoveAsync(authorization, cancellationToken);
                return DeviceTokenResult.Refused(DeviceTokenError.AccessDenied);

            case DeviceAuthorizationStatus.Pending:
                var now = Now;
                var tooSoon = authorization.LastPolledAt is { } last
                    && now - last < TimeSpan.FromSeconds(authorization.IntervalSeconds);
                var polled = authorization with
                {
                    LastPolledAt = now,
                    IntervalSeconds = authorization.IntervalSeconds + (tooSoon ? SlowDownSeconds : 0)
                };
                // Losing this race to a concurrent poll only means that poll's time stands.
                await _store.TryReplaceAsync(authorization, polled, cancellationToken);
                return DeviceTokenResult.Refused(tooSoon ? DeviceTokenError.SlowDown : DeviceTokenError.AuthorizationPending);

            default:
                // The device is saved before the approval is spent, so a save that fails leaves
                // the approval for the next poll. Of two polls that both get this far, the one that
                // spends the approval hands out its credential; the other withdraws its device.
                var issued = await CreateDeviceAsync(authorization, cancellationToken);

                // An approval made before the approver's sessions were last ended (a password
                // change or reset, deactivation, a change of role) is refused. Those paths remove
                // the member's devices, but this one did not exist yet. Read after the device is
                // saved, so a reset that removed devices before the save has also raised the time.
                if (await ApprovalPredatesSessionsEndingAsync(authorization, cancellationToken))
                {
                    await _context.HouseholdDevices
                        .IgnoreQueryFilters()
                        .Where(d => d.Id == issued.DeviceId)
                        .ExecuteDeleteAsync(cancellationToken);
                    await _store.TryRemoveAsync(authorization, cancellationToken);
                    _logger.LogInformation(
                        "Refused a device approval for tenant {TenantId}: the approver's sessions ended after it",
                        authorization.TenantId);
                    return DeviceTokenResult.Refused(DeviceTokenError.AccessDenied);
                }

                if (!await _store.TryRemoveAsync(authorization, cancellationToken))
                {
                    await _context.HouseholdDevices
                        .IgnoreQueryFilters()
                        .Where(d => d.Id == issued.DeviceId)
                        .ExecuteDeleteAsync(cancellationToken);
                    return DeviceTokenResult.Refused(DeviceTokenError.ExpiredToken);
                }

                _logger.LogInformation("Household device {DeviceId} signed in to tenant {TenantId}",
                    issued.DeviceId, authorization.TenantId);
                return DeviceTokenResult.Issued(issued);
        }
    }

    public async Task<AuthenticatedHouseholdDevice?> AuthenticateAsync(
        string credential, CancellationToken cancellationToken = default)
    {
        // Anything that could not have been issued is refused before it costs a lookup
        if (credential.Length != CredentialLength
            || !credential.StartsWith(CredentialPrefix, StringComparison.Ordinal)
            || credential.AsSpan(CredentialPrefix.Length).ContainsAnyExcept(Base64UrlChars))
        {
            return null;
        }

        // No tenant is known yet: the credential is what says which household this is.
        // A device acts on its approver's standing, so it works only while they could still
        // approve it: an active member, not leaving, and an Editor or Admin of the household.
        // Paths that end that standing also remove the devices; this catches any that don't.
        var hash = FeedTokens.Hash(credential);
        var device = await _context.HouseholdDevices
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(d => d.TokenHash == hash
                && _context.Tenants.IgnoreQueryFilters()
                    .Any(t => t.Id == d.TenantId && t.IsActive && t.DeletionRequestedAt == null)
                && _context.Users.IgnoreQueryFilters()
                    .Any(u => u.Id == d.ApprovedByUserId && u.TenantId == d.TenantId
                        && u.IsActive && u.DeletionRequestedAt == null)
                && _context.UserRoles.IgnoreQueryFilters()
                    .Any(r => r.UserId == d.ApprovedByUserId && r.TenantId == d.TenantId
                        && (r.Role == Role.Editor || r.Role == Role.Admin)))
            .Select(d => new { d.Id, d.TenantId, d.Name, d.LastUsedAt })
            .FirstOrDefaultAsync(cancellationToken);
        if (device is null)
        {
            return null;
        }

        var now = Now;
        if (device.LastUsedAt is null || now - device.LastUsedAt.Value >= LastUsedResolution)
        {
            var staleBefore = now - LastUsedResolution;
            await _context.HouseholdDevices
                .IgnoreQueryFilters()
                .Where(d => d.Id == device.Id && (d.LastUsedAt == null || d.LastUsedAt <= staleBefore))
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastUsedAt, now), cancellationToken);
        }

        return new AuthenticatedHouseholdDevice(device.Id, device.TenantId, device.Name);
    }

    public async Task<List<HouseholdDeviceDto>> ListAsync(CancellationToken cancellationToken = default)
    {
        var devices = await _context.HouseholdDevices
            .AsNoTracking()
            .Include(d => d.ApprovedByUser)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(cancellationToken);
        return devices.Select(ToDto).ToList();
    }

    public async Task<HouseholdDeviceDto?> RenameAsync(Guid id, string name, CancellationToken cancellationToken = default)
    {
        var cleaned = CleanName(name) ?? throw new ArgumentException("A device needs a name.", nameof(name));
        var device = await _context.HouseholdDevices
            .Include(d => d.ApprovedByUser)
            .FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
        {
            return null;
        }

        device.Name = cleaned;
        await _context.SaveChangesAsync(cancellationToken);
        return ToDto(device);
    }

    public async Task<bool> RevokeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var device = await _context.HouseholdDevices.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
        {
            return false;
        }

        _context.HouseholdDevices.Remove(device);
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Revoked household device {DeviceId}", id);
        return true;
    }

    /// <summary>
    /// Whether the approver's sessions were ended (their <c>jwt_min_iat</c> raised) after the
    /// approval was made. An approval with no time recorded is treated as made now.
    /// </summary>
    private async Task<bool> ApprovalPredatesSessionsEndingAsync(
        DeviceAuthorization approval, CancellationToken cancellationToken)
    {
        var approvedAt = new DateTimeOffset(DateTime.SpecifyKind(approval.ApprovedAt ?? Now, DateTimeKind.Utc))
            .ToUnixTimeSeconds();
        var minIat = await _context.UserJwtMinIats
            .IgnoreQueryFilters()
            .Where(m => m.UserId == approval.ApprovedByUserId)
            .Select(m => (long?)m.MinIat)
            .FirstOrDefaultAsync(cancellationToken);
        return minIat > approvedAt;
    }

    /// <summary>
    /// Removes every device <paramref name="userId"/> approved. The caller saves.
    /// </summary>
    /// <remarks>
    /// Called alongside <see cref="FeedTokens.RevokeAllForUserAsync"/>, where a member's standing
    /// credentials end: losing access, losing the Editor role, leaving, and credential resets. A
    /// device minted by a member whose account was taken over, or who has since gone, would
    /// otherwise carry that access forward. Query filters are ignored because some callers, such
    /// as a reset link or the purge job, run with no tenant.
    /// </remarks>
    public static async Task RemoveAllApprovedByAsync(
        HomeManagementDbContext context, Guid userId, CancellationToken cancellationToken)
    {
        context.HouseholdDevices.RemoveRange(await context.HouseholdDevices
            .IgnoreQueryFilters()
            .Where(d => d.ApprovedByUserId == userId)
            .ToListAsync(cancellationToken));
    }

    /// <summary>
    /// Records a member's answer to a waiting sign-in. False when there is none, or another
    /// answer got there first.
    /// </summary>
    private async Task<bool> DecideAsync(
        string userCode, Func<DeviceAuthorization, DeviceAuthorization> decide, CancellationToken cancellationToken)
    {
        // A poll between reading the sign-in and answering it changes the stored value (its last
        // poll time), so the swap fails although the code is still waiting. Read it again and
        // retry for as long as it is waiting. Each failed swap means a poll's write landed, so
        // this only spins while the device keeps polling, and the code expires in minutes.
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pending = await FindPendingAsync(userCode, cancellationToken);
            if (pending is null)
            {
                return false;
            }
            if (await _store.TryReplaceAsync(pending, decide(pending), cancellationToken))
            {
                return true;
            }
        }
    }

    private async Task<DeviceAuthorization?> FindPendingAsync(string userCode, CancellationToken cancellationToken)
    {
        var normalized = DeviceUserCodes.Normalize(userCode);
        if (normalized is null)
        {
            return null;
        }

        var authorization = await _store.FindByUserCodeAsync(normalized, cancellationToken);
        return authorization?.Status == DeviceAuthorizationStatus.Pending ? authorization : null;
    }

    private async Task<DeviceTokenResponse> CreateDeviceAsync(
        DeviceAuthorization approval, CancellationToken cancellationToken)
    {
        var credential = CredentialPrefix + FeedTokens.Generate();
        var device = new HouseholdDevice
        {
            Id = Guid.NewGuid(),
            // Set explicitly: the device's poll carries no tenant of its own.
            TenantId = approval.TenantId!.Value,
            Name = approval.DeviceName,
            TokenHash = FeedTokens.Hash(credential),
            ApprovedByUserId = approval.ApprovedByUserId
        };
        _context.HouseholdDevices.Add(device);
        await _context.SaveChangesAsync(cancellationToken);

        // The only time the credential exists outside the device: only its hash is kept.
        return new DeviceTokenResponse
        {
            AccessToken = credential,
            DeviceId = device.Id,
            DeviceName = device.Name
        };
    }

    /// <summary>
    /// A name as typed, or by an unauthenticated device: trimmed, without control or invisible
    /// formatting characters, and short enough to store. Null when nothing is left.
    /// </summary>
    /// <remarks>
    /// Formatting characters include the right-to-left override and zero-width marks, which would
    /// let a device's name read differently from what it says on the approve page.
    /// </remarks>
    private static string? CleanName(string? name)
    {
        if (name is null)
        {
            return null;
        }

        // Whatever survives is cut to NameMaxLength, so there is no need to look further than this.
        // By whole characters (runes): some formatting characters lie outside the BMP, and each of
        // their UTF-16 halves on its own reads as a surrogate, not as formatting.
        var input = name.Length > NameMaxLength * 4 ? name[..(NameMaxLength * 4)] : name;
        var kept = new StringBuilder(input.Length);
        foreach (var rune in input.EnumerateRunes())
        {
            if (!Rune.IsControl(rune) && Rune.GetUnicodeCategory(rune) != UnicodeCategory.Format)
            {
                kept.Append(rune.ToString());
            }
        }
        var cleaned = kept.ToString().Trim();
        if (cleaned.Length > NameMaxLength)
        {
            // Without splitting an emoji or other surrogate pair in half
            var cut = char.IsHighSurrogate(cleaned[NameMaxLength - 1]) ? NameMaxLength - 1 : NameMaxLength;
            cleaned = cleaned[..cut].TrimEnd();
        }
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static HouseholdDeviceDto ToDto(HouseholdDevice device) => new()
    {
        Id = device.Id,
        Name = device.Name,
        ApprovedBy = device.ApprovedByUser is { } user ? $"{user.FirstName} {user.LastName}".Trim() : null,
        CreatedAt = device.CreatedAt,
        LastUsedAt = device.LastUsedAt
    };
}
