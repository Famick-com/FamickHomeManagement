using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Messaging.Interfaces;
using Famick.HomeManagement.Messaging.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Famick.HomeManagement.Jobs;

/// <summary>
/// Sends the daily summaries. Runs hourly and acts for a household only when it is
/// <see cref="NotificationSettings.DailyLocalHour"/> there, so each household gets its summary in
/// its own morning.
/// </summary>
public class NotificationsDailyJob : IJob
{
    private const string LockKey = "notification-daily-run";
    private static readonly TimeSpan LockExpiry = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IDistributedLockService _lockService;
    private readonly NotificationSettings _settings;
    private readonly TimeProvider _time;

    public NotificationsDailyJob(
        IServiceScopeFactory scopeFactory,
        IDistributedLockService lockService,
        IOptions<NotificationSettings> settings)
        : this(scopeFactory, lockService, settings, TimeProvider.System)
    {
    }

    public NotificationsDailyJob(
        IServiceScopeFactory scopeFactory,
        IDistributedLockService lockService,
        IOptions<NotificationSettings> settings,
        TimeProvider time)
    {
        _scopeFactory = scopeFactory;
        _lockService = lockService;
        _settings = settings.Value;
        _time = time;
    }

    public async Task RunJob(ILogger logger, CancellationToken ct)
    {
        await using var lockHandle = await _lockService.TryAcquireLockAsync(LockKey, LockExpiry, ct);
        if (lockHandle is null)
        {
            logger.LogInformation("Another instance is already running daily notifications. Skipping.");
            return;
        }

        var nowUtc = _time.GetUtcNow().UtcDateTime;
        var tenants = await GetAllTenantsAsync(ct);
        var due = tenants
            .Select(t => (t.Id, LocalNow: TimeZoneInfo.ConvertTimeFromUtc(nowUtc, HouseholdTimeZone.Resolve(t.TimeZoneId))))
            .Where(t => t.LocalNow.Hour == _settings.DailyLocalHour)
            .ToList();
        logger.LogInformation("Running notification evaluation for {DueCount} of {TenantCount} tenant(s)",
            due.Count, tenants.Count);

        foreach (var (tenantId, localNow) in due)
        {
            if (ct.IsCancellationRequested) break;

            try
            {
                await ProcessTenantAsync(tenantId, localNow, logger, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error processing notifications for tenant {TenantId}", tenantId);
            }
        }

        // Every run rather than at a set hour, so cleanup doesn't depend on how the job is scheduled.
        await CleanupAsync(nowUtc, logger, ct);
        logger.LogInformation("Daily notification evaluation completed");
    }

    private async Task<List<(Guid Id, string? TimeZoneId)>> GetAllTenantsAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        var tenants = await dbContext.Tenants
            .Select(t => new { t.Id, t.TimeZoneId })
            .ToListAsync(ct);
        return tenants.Select(t => (t.Id, t.TimeZoneId)).ToList();
    }

    private async Task ProcessTenantAsync(Guid tenantId, DateTime localNow, ILogger logger, CancellationToken ct)
    {
        logger.LogDebug("Processing notifications for tenant {TenantId}", tenantId);

        using var scope = _scopeFactory.CreateScope();

        var tenantProvider = scope.ServiceProvider.GetRequiredService<ITenantProvider>();
        tenantProvider.SetTenantId(tenantId);

        var evaluators = scope.ServiceProvider.GetRequiredService<IEnumerable<INotificationEvaluator>>();
        var ledger = scope.ServiceProvider.GetRequiredService<INotificationDispatchLedger>();
        var messageService = scope.ServiceProvider.GetRequiredService<IMessageService>();

        var dedupeKey = $"daily:{localNow:yyyy-MM-dd}";
        var isSaturday = localNow.DayOfWeek == DayOfWeek.Saturday;

        // Polling evaluators (calendar reminders) have their own job.
        foreach (var evaluator in evaluators.Where(e => e.Cadence == NotificationCadence.Daily))
        {
            if (ct.IsCancellationRequested) break;

            try
            {
                var items = await evaluator.EvaluateAsync(tenantId, ct);

                if (items.Count == 0)
                {
                    logger.LogDebug("Evaluator {EvaluatorType} produced no items for tenant {TenantId}",
                        evaluator.Type, tenantId);
                    continue;
                }

                logger.LogInformation("Evaluator {EvaluatorType} produced {Count} item(s) for tenant {TenantId}",
                    evaluator.Type, items.Count, tenantId);

                foreach (var item in items)
                {
                    if (ct.IsCancellationRequested) break;

                    var contentHash = ContentHasher.ComputeHash(item.Data);

                    if (!isSaturday)
                    {
                        var lastHash = await ledger.GetLastContentHashAsync(
                            item.UserId, item.Type, "daily:", ct);

                        if (lastHash != null && lastHash == contentHash)
                        {
                            logger.LogDebug(
                                "Content unchanged for user {UserId}, type {Type}. Skipping until Saturday.",
                                item.UserId, item.Type);
                            continue;
                        }
                    }

                    if (!await ledger.TryClaimAsync(tenantId, item.UserId, item.Type, dedupeKey, contentHash, ct))
                    {
                        logger.LogDebug("User {UserId} already notified for {Type} today. Skipping.",
                            item.UserId, item.Type);
                        continue;
                    }

                    try
                    {
                        await messageService.SendAsync(item.UserId, item.Type, item.Data, ct);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed to send {Type} to user {UserId}",
                            item.Type, item.UserId);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Evaluator {EvaluatorType} failed for tenant {TenantId}",
                    evaluator.Type, tenantId);
            }
        }
    }

    private async Task CleanupAsync(DateTime nowUtc, ILogger logger, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var notificationService = scope.ServiceProvider.GetRequiredService<INotificationService>();
            await notificationService.CleanupOldNotificationsAsync(_settings.RetentionDays, ct);

            var ledger = scope.ServiceProvider.GetRequiredService<INotificationDispatchLedger>();
            await ledger.CleanupAsync(nowUtc.AddDays(-_settings.RetentionDays), ct);

            logger.LogDebug("Cleaned up notifications older than {Days} days", _settings.RetentionDays);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error cleaning up old notifications");
        }
    }
}
