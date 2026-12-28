using Famick.HomeManagement.Core.DTOs.Notifications;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Validators.Common;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Messaging.Interfaces;
using Famick.HomeManagement.Messaging.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

public class NotificationService : INotificationService
{
    private readonly HomeManagementDbContext _db;
    private readonly ILogger<NotificationService> _logger;
    private readonly bool _householdLinksEnabled;
    private readonly IUserAdvisoryLockService? _userLocks;
    private readonly bool _canSendSms;

    private static readonly TimeSpan UserLockTimeout = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<MessageType, string> DisplayNames = new()
    {
        { MessageType.Expiry, "Expiring Items" },
        { MessageType.LowStock, "Low Stock Items" },
        { MessageType.TaskSummary, "Pending Tasks" },
        { MessageType.NewFeatures, "New Features" },
        { MessageType.CalendarReminder, "Calendar Reminders" },
        { MessageType.ChoreDue, "Chores Due" },
        { MessageType.HouseholdLinked, "Household Linked" },
        { MessageType.HouseholdLinkBroken, "Household Unlinked" },
        { MessageType.LinkedHouseholdJoined, "Invited Household Joined" }
    };

    /// <summary>
    /// Sent only where households can be linked. A single-household server leaves them out of the
    /// preferences rather than offer settings for messages it never sends.
    /// </summary>
    private static readonly HashSet<MessageType> HouseholdLinkTypes =
    [
        MessageType.HouseholdLinked,
        MessageType.HouseholdLinkBroken,
        MessageType.LinkedHouseholdJoined
    ];

    public NotificationService(
        HomeManagementDbContext db,
        ILogger<NotificationService> logger,
        IMultiTenancyOptions? multiTenancy = null,
        IUserAdvisoryLockService? userLocks = null,
        ISmsService? sms = null)
    {
        _db = db;
        _logger = logger;
        _householdLinksEnabled = multiTenancy?.IsMultiTenantEnabled ?? false;
        _userLocks = userLocks;
        // The no-op sender sends nothing, so a server with only that doesn't offer text messages
        _canSendSms = sms is not null and not NullSmsService;
    }

    #region Notifications

    public async Task<NotificationListResponse> GetNotificationsAsync(
        Guid userId,
        NotificationListRequest request,
        CancellationToken cancellationToken = default)
    {
        request.Page = QueryLimits.Page(request.Page);
        request.PageSize = QueryLimits.PageSize(request.PageSize, 20);

        var query = _db.Notifications
            .Where(n => n.UserId == userId && n.DismissedAt == null);

        if (request.ReadFilter.HasValue)
        {
            query = query.Where(n => n.IsRead == request.ReadFilter.Value);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderByDescending(n => n.CreatedAt)
            .Skip(QueryLimits.Skip(request.Page, request.PageSize))
            .Take(request.PageSize)
            .Select(n => new NotificationDto
            {
                Id = n.Id,
                Type = n.Type,
                Title = n.Title,
                Summary = n.Summary,
                DeepLinkUrl = n.DeepLinkUrl,
                IsRead = n.IsRead,
                CreatedAt = n.CreatedAt
            })
            .ToListAsync(cancellationToken);

        return new NotificationListResponse
        {
            Items = items,
            TotalCount = totalCount,
            Page = request.Page,
            PageSize = request.PageSize
        };
    }

    public async Task<int> GetUnreadCountAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        return await _db.Notifications
            .Where(n => n.UserId == userId && !n.IsRead && n.DismissedAt == null)
            .CountAsync(cancellationToken);
    }

    public async Task MarkAsReadAsync(
        Guid userId,
        Guid notificationId,
        CancellationToken cancellationToken = default)
    {
        var notification = await _db.Notifications
            .FirstOrDefaultAsync(n => n.Id == notificationId && n.UserId == userId, cancellationToken);

        if (notification is null) return;

        notification.IsRead = true;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkAllAsReadAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        await _db.Notifications
            .Where(n => n.UserId == userId && !n.IsRead)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.IsRead, true), cancellationToken);
    }

    public async Task DismissAsync(
        Guid userId,
        Guid notificationId,
        CancellationToken cancellationToken = default)
    {
        var notification = await _db.Notifications
            .FirstOrDefaultAsync(n => n.Id == notificationId && n.UserId == userId, cancellationToken);

        if (notification is null) return;

        notification.DismissedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<Guid> CreateNotificationAsync(
        Guid userId,
        Guid tenantId,
        MessageType type,
        string title,
        string summary,
        string? deepLinkUrl = null,
        string? contentHash = null,
        CancellationToken cancellationToken = default)
    {
        var notification = new Notification
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = tenantId,
            Type = type,
            Title = title,
            Summary = summary,
            DeepLinkUrl = deepLinkUrl,
            ContentHash = contentHash
        };

        _db.Notifications.Add(notification);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // The context is shared with the send ledger, and a failed row left in it would be
            // saved again, and fail again, with every later claim in the same scope.
            _db.Entry(notification).State = EntityState.Detached;
            throw;
        }

        return notification.Id;
    }

    public async Task CleanupOldNotificationsAsync(
        int retentionDays,
        CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
        var deleted = await _db.Notifications
            .Where(n => n.CreatedAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        if (deleted > 0)
        {
            _logger.LogInformation("Cleaned up {Count} notifications older than {Days} days", deleted, retentionDays);
        }
    }

    #endregion

    #region Preferences

    public async Task<List<NotificationPreferenceDto>> GetPreferencesAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var existing = await _db.NotificationPreferences
            .Where(p => p.UserId == userId)
            .ToListAsync(cancellationToken);

        var result = new List<NotificationPreferenceDto>();

        // Only include notification types (not transactional types) in preferences
        foreach (var type in Enum.GetValues<MessageType>()
                     .Where(t => t.IsNotification() && (_householdLinksEnabled || !HouseholdLinkTypes.Contains(t))))
        {
            var pref = existing.FirstOrDefault(p => p.MessageType == type);
            var channels = type.SupportedChannels();
            result.Add(new NotificationPreferenceDto
            {
                MessageType = type,
                DisplayName = DisplayNames.GetValueOrDefault(type, type.ToString()),
                EmailEnabled = channels.HasFlag(NotificationChannels.Email)
                    && (pref?.EmailEnabled ?? type.DefaultEmailEnabled()),
                PushEnabled = pref?.PushEnabled ?? true,
                InAppEnabled = channels.HasFlag(NotificationChannels.InApp) && (pref?.InAppEnabled ?? true),
                SmsEnabled = channels.HasFlag(NotificationChannels.Sms) && (pref?.SmsEnabled ?? false),
                SupportsEmail = channels.HasFlag(NotificationChannels.Email),
                SupportsInApp = channels.HasFlag(NotificationChannels.InApp),
                SupportsSms = _canSendSms && channels.HasFlag(NotificationChannels.Sms)
            });
        }

        return result;
    }

    public async Task UpdatePreferencesAsync(
        Guid userId,
        UpdateNotificationPreferencesRequest request,
        CancellationToken cancellationToken = default)
    {
        var existing = await _db.NotificationPreferences
            .Where(p => p.UserId == userId)
            .ToListAsync(cancellationToken);

        // Only process notification types — ignore any transactional types that slip through
        foreach (var dto in request.Preferences.Where(p => p.MessageType.IsNotification()))
        {
            var pref = existing.FirstOrDefault(p => p.MessageType == dto.MessageType);
            if (pref is null)
            {
                pref = new NotificationPreference
                {
                    UserId = userId,
                    MessageType = dto.MessageType
                };
                _db.NotificationPreferences.Add(pref);
            }

            pref.EmailEnabled = dto.EmailEnabled;
            pref.PushEnabled = dto.PushEnabled;
            pref.InAppEnabled = dto.InAppEnabled;
            pref.SmsEnabled = dto.SmsEnabled;
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task DisableEmailForTypeAsync(
        Guid userId,
        Guid tenantId,
        MessageType type,
        CancellationToken cancellationToken = default)
    {
        var pref = await _db.NotificationPreferences
            .FirstOrDefaultAsync(p => p.UserId == userId && p.MessageType == type, cancellationToken);

        if (pref is null)
        {
            pref = new NotificationPreference
            {
                UserId = userId,
                TenantId = tenantId,
                MessageType = type,
                EmailEnabled = false,
                PushEnabled = true,
                InAppEnabled = true
            };
            _db.NotificationPreferences.Add(pref);
        }
        else
        {
            pref.EmailEnabled = false;
        }

        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Email notifications disabled for user {UserId}, type {Type}", userId, type);
    }

    #endregion

    #region Device Tokens

    public async Task<DeviceTokenDto> RegisterDeviceTokenAsync(
        Guid userId,
        Guid sessionId,
        RegisterDeviceTokenRequest request,
        CancellationToken cancellationToken = default)
    {
        // Under the user's lock, which signing out takes too (SessionDevices).
        await using var userLock = _userLocks is null
            ? null
            : await _userLocks.AcquireAsync(userId, UserLockTimeout, cancellationToken);

        if (!await SessionDevices.IsSignedInAsync(_db, userId, sessionId, cancellationToken))
            throw new SessionEndedException();

        UserDeviceToken token;
        try
        {
            token = await SaveDeviceTokenAsync(userId, sessionId, request, cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another user's registration of the same device, or a sign-out, changed its row in
            // between. Read it again: one device has one registration (ix_user_device_tokens_token).
            foreach (var entry in _db.ChangeTracker.Entries<UserDeviceToken>().ToList())
                entry.State = EntityState.Detached;
            token = await SaveDeviceTokenAsync(userId, sessionId, request, cancellationToken);
        }

        // Checked again once saved. A sign-out that ends the session after this either sees the row and
        // removes it, or saved its revocation before this check, which then takes the row back. This
        // does not depend on the sign-out holding the lock. Not cancelled once the row is saved, so a
        // request given up on can't leave it behind.
        if (!await SessionDevices.IsSignedInAsync(_db, userId, sessionId, CancellationToken.None))
        {
            await SessionDevices.DeleteDeviceAsync(_db, token.Id, sessionId, CancellationToken.None);
            throw new SessionEndedException();
        }

        return new DeviceTokenDto
        {
            Id = token.Id,
            Platform = token.Platform,
            CreatedAt = token.CreatedAt,
            LastUsedAt = token.LastUsedAt
        };
    }

    private async Task<UserDeviceToken> SaveDeviceTokenAsync(
        Guid userId,
        Guid sessionId,
        RegisterDeviceTokenRequest request,
        CancellationToken cancellationToken)
    {
        // A device belongs to one user at a time, whichever household they are in, so the same token
        // held for anyone else goes and the device stops receiving their notifications.
        var registered = await _db.UserDeviceTokens
            .IgnoreQueryFilters()
            .Where(t => t.Token == request.Token)
            .ToListAsync(cancellationToken);

        var token = registered.FirstOrDefault(t => t.UserId == userId);
        _db.UserDeviceTokens.RemoveRange(registered.Where(t => t != token));

        if (token is null)
        {
            token = new UserDeviceToken { UserId = userId, Token = request.Token };
            _db.UserDeviceTokens.Add(token);
        }

        token.Platform = request.Platform;
        token.LastUsedAt = DateTime.UtcNow;
        token.SessionId = sessionId;
        await _db.SaveChangesAsync(cancellationToken);
        return token;
    }

    public async Task UnregisterDeviceTokenAsync(
        Guid userId,
        Guid tokenId,
        CancellationToken cancellationToken = default)
    {
        var token = await _db.UserDeviceTokens
            .FirstOrDefaultAsync(t => t.Id == tokenId && t.UserId == userId, cancellationToken);

        if (token is not null)
        {
            _db.UserDeviceTokens.Remove(token);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Gone already, or registered again by a newer session, which keeps it.
                _db.Entry(token).State = EntityState.Detached;
            }
        }
    }

    public async Task<List<UserDeviceToken>> GetDeviceTokensAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        return await _db.UserDeviceTokens
            .Where(t => t.UserId == userId)
            .ToListAsync(cancellationToken);
    }

    #endregion
}
