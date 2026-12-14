using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

public class NotificationDispatchLedger : INotificationDispatchLedger
{
    private readonly HomeManagementDbContext _db;
    private readonly ILogger<NotificationDispatchLedger> _logger;
    private readonly TimeProvider _time;

    public NotificationDispatchLedger(
        HomeManagementDbContext db,
        ILogger<NotificationDispatchLedger> logger)
        : this(db, logger, TimeProvider.System)
    {
    }

    public NotificationDispatchLedger(
        HomeManagementDbContext db,
        ILogger<NotificationDispatchLedger> logger,
        TimeProvider time)
    {
        _db = db;
        _logger = logger;
        _time = time;
    }

    public async Task<bool> TryClaimAsync(
        Guid tenantId,
        Guid userId,
        MessageType type,
        string dedupeKey,
        string? contentHash = null,
        CancellationToken cancellationToken = default)
    {
        if (await ExistsAsync(userId, type, dedupeKey, cancellationToken))
            return false;

        var dispatch = new NotificationDispatch
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Type = type,
            DedupeKey = dedupeKey,
            ContentHash = contentHash,
            SentAtUtc = _time.GetUtcNow().UtcDateTime
        };
        _db.NotificationDispatches.Add(dispatch);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex)
        {
            // Another run claimed the same key between the check and the insert; the unique
            // index turned it away. Detach the row so the shared context can keep saving.
            _db.Entry(dispatch).State = EntityState.Detached;
            if (await ExistsAsync(userId, type, dedupeKey, cancellationToken))
            {
                _logger.LogDebug(ex, "{Type} {Key} for user {UserId} was claimed concurrently", type, dedupeKey, userId);
                return false;
            }
            throw;
        }
    }

    public Task<string?> GetLastContentHashAsync(
        Guid userId,
        MessageType type,
        string keyPrefix,
        CancellationToken cancellationToken = default)
    {
        return _db.NotificationDispatches
            .AsNoTracking()
            .Where(d => d.UserId == userId && d.Type == type && d.DedupeKey.StartsWith(keyPrefix))
            .OrderByDescending(d => d.SentAtUtc)
            .Select(d => d.ContentHash)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public Task<DateTime?> GetLastSentAtAsync(
        Guid userId,
        MessageType type,
        string keyPrefix,
        CancellationToken cancellationToken = default)
    {
        return _db.NotificationDispatches
            .AsNoTracking()
            .Where(d => d.UserId == userId && d.Type == type && d.DedupeKey.StartsWith(keyPrefix))
            .OrderByDescending(d => d.SentAtUtc)
            .Select(d => (DateTime?)d.SentAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public Task<int> CleanupAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default)
    {
        return _db.NotificationDispatches
            .Where(d => d.SentAtUtc < cutoffUtc)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private Task<bool> ExistsAsync(Guid userId, MessageType type, string dedupeKey, CancellationToken ct) =>
        _db.NotificationDispatches
            .AsNoTracking()
            .AnyAsync(d => d.UserId == userId && d.Type == type && d.DedupeKey == dedupeKey, ct);
}
