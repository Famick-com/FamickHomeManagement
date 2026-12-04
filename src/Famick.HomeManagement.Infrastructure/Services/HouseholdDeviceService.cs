using Famick.HomeManagement.Core.DTOs.Devices;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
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

    public async Task<bool> ApproveAsync(
        string userCode, Guid tenantId, Guid userId, string? name, CancellationToken cancellationToken = default)
    {
        var cleanedName = CleanName(name);
        var approved = await DecideAsync(userCode, pending => pending with
        {
            Status = DeviceAuthorizationStatus.Approved,
            TenantId = tenantId,
            ApprovedByUserId = userId,
            DeviceName = cleanedName ?? pending.DeviceName
        }, cancellationToken);

        if (approved)
        {
            _logger.LogInformation("User {UserId} approved a device sign-in for tenant {TenantId}", userId, tenantId);
        }
        return approved;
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
        if (!credential.StartsWith(CredentialPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        // No tenant is known yet: the credential is what says which household this is.
        var hash = FeedTokens.Hash(credential);
        var device = await _context.HouseholdDevices
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(d => d.TokenHash == hash
                && _context.Tenants.IgnoreQueryFilters().Any(t => t.Id == d.TenantId && t.IsActive))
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
    /// A name as typed, or by an unauthenticated device: trimmed, without control characters,
    /// and short enough to store. Null when nothing is left.
    /// </summary>
    private static string? CleanName(string? name)
    {
        if (name is null)
        {
            return null;
        }

        var cleaned = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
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
