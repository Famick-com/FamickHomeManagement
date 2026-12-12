using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Jobs;
using Famick.HomeManagement.Messaging.DTOs;
using Famick.HomeManagement.Messaging.Interfaces;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Famick.HomeManagement.Tests.Unit.Jobs;

/// <summary>
/// When the daily summary goes out for each household, and that the send ledger stops a
/// notification from going out twice. InMemory EF with the real ledger; evaluators and the
/// message service are mocked unless the test is about them.
/// </summary>
public class NotificationSchedulingTests : IDisposable
{
    private readonly string _databaseName = $"scheduling-{Guid.NewGuid()}";
    private readonly ServiceProvider _sp;
    private readonly Mock<IMessageService> _messages = new();
    private readonly Mock<INotificationEvaluator> _daily = new();
    private readonly Mock<INotificationEvaluator> _polling = new();
    private readonly List<(Guid TenantId, Guid UserId)> _households = new();

    public NotificationSchedulingTests()
    {
        var services = new ServiceCollection();
        services.AddDbContext<HomeManagementDbContext>(opt => opt.UseInMemoryDatabase(_databaseName));
        services.AddLogging();
        services.AddScoped<ITenantProvider, TestTenantProvider>();
        services.AddScoped<INotificationDispatchLedger, NotificationDispatchLedger>();
        services.AddScoped(_ => new Mock<INotificationService>().Object);
        services.AddScoped(_ => _messages.Object);

        _daily.Setup(e => e.Type).Returns(MessageType.TaskSummary);
        _daily.Setup(e => e.EvaluateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid tenantId, CancellationToken _) => SummaryFor(tenantId, "3 tasks"));
        _polling.Setup(e => e.Type).Returns(MessageType.CalendarReminder);
        _polling.Setup(e => e.Cadence).Returns(NotificationCadence.Polling);
        _polling.Setup(e => e.EvaluateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<NotificationItem>());
        services.AddScoped(_ => _daily.Object);
        services.AddScoped(_ => _polling.Object);

        _sp = services.BuildServiceProvider();
    }

    public void Dispose() => _sp.Dispose();

    // ---- Daily summary: local-hour gating -------------------------------------------------------

    [Theory]
    [InlineData("2026-12-14T13:00:00Z", "America/New_York")] // EST, UTC-5
    [InlineData("2026-12-14T02:00:00Z", "Asia/Kolkata")]     // UTC+5:30, so 07:30 local
    [InlineData("2026-12-14T03:00:00Z", "Asia/Kolkata")]     // 08:30 local
    [InlineData("2026-12-13T23:00:00Z", "Asia/Tokyo")]       // UTC+9, already the 14th there
    [InlineData("2026-12-14T08:00:00Z", "UTC")]
    [InlineData("2026-07-14T12:00:00Z", "America/New_York")] // EDT, UTC-4
    public async Task DailyJob_SendsOnlyToHouseholdsWhereItIsTheMorningHour(string utc, string morningZone)
    {
        var zones = new[] { "America/New_York", "Asia/Kolkata", "Asia/Tokyo", "UTC" };
        var ids = zones.ToDictionary(z => z, SeedHousehold);
        var nowUtc = DateTimeOffset.Parse(utc);
        var localHour = TimeZoneInfo.ConvertTime(nowUtc, TimeZoneInfo.FindSystemTimeZoneById(morningZone)).Hour;

        await DailyJob(nowUtc).RunJob(NullLogger.Instance, CancellationToken.None);

        var expected = localHour == 8 ? new[] { ids[morningZone] } : Array.Empty<Guid>();
        _daily.Verify(e => e.EvaluateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Exactly(expected.Length));
        foreach (var tenantId in expected)
            _daily.Verify(e => e.EvaluateAsync(tenantId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DailyJob_UsesTheConfiguredLocalHour()
    {
        SeedHousehold("UTC");
        var settings = new NotificationSettings { DailyLocalHour = 6 };

        await DailyJob(At("2026-12-14T08:00:00Z"), settings).RunJob(NullLogger.Instance, CancellationToken.None);
        _daily.Verify(e => e.EvaluateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        await DailyJob(At("2026-12-14T06:00:00Z"), settings).RunJob(NullLogger.Instance, CancellationToken.None);
        _daily.Verify(e => e.EvaluateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DailyJob_RunTwiceInTheSameHour_SendsOnce()
    {
        SeedHousehold("UTC");

        await DailyJob(At("2026-12-14T08:00:00Z")).RunJob(NullLogger.Instance, CancellationToken.None);
        await DailyJob(At("2026-12-14T08:00:00Z")).RunJob(NullLogger.Instance, CancellationToken.None);

        VerifySent(Times.Once());
    }

    [Fact]
    public async Task DailyJob_DoesNotRunPollingEvaluators()
    {
        SeedHousehold("UTC");

        await DailyJob(At("2026-12-14T08:00:00Z")).RunJob(NullLogger.Instance, CancellationToken.None);

        _daily.Verify(e => e.EvaluateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        _polling.Verify(e => e.EvaluateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- Daily summary: unchanged content waits for Saturday ------------------------------------

    [Fact]
    public async Task DailyJob_UnchangedSummary_IsHeldUntilTheHouseholdsSaturday()
    {
        // Tokyo is a day ahead of UTC at 23:00 UTC, so the local day decides, not the UTC one.
        SeedHousehold("Asia/Tokyo");

        await DailyJob(At("2026-12-13T23:00:00Z")).RunJob(NullLogger.Instance, CancellationToken.None); // Mon 14th
        await DailyJob(At("2026-12-14T23:00:00Z")).RunJob(NullLogger.Instance, CancellationToken.None); // Tue 15th
        VerifySent(Times.Once());

        // Fri 18th 23:00 UTC is Saturday the 19th in Tokyo.
        await DailyJob(At("2026-12-18T23:00:00Z")).RunJob(NullLogger.Instance, CancellationToken.None);
        VerifySent(Times.Exactly(2));
    }

    [Fact]
    public async Task DailyJob_ChangedSummary_IsSentTheNextDay()
    {
        SeedHousehold("UTC");

        await DailyJob(At("2026-12-14T08:00:00Z")).RunJob(NullLogger.Instance, CancellationToken.None);
        _daily.Setup(e => e.EvaluateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid tenantId, CancellationToken _) => SummaryFor(tenantId, "4 tasks"));
        await DailyJob(At("2026-12-15T08:00:00Z")).RunJob(NullLogger.Instance, CancellationToken.None);

        VerifySent(Times.Exactly(2));
    }

    // ---- Calendar reminders ----------------------------------------------------------------------

    [Fact]
    public async Task CalendarJob_TwoRunsInsideTheReminderWindow_SendOneReminder()
    {
        // The reminder used to be skipped only when an in-app notification row existed, so with
        // in-app turned off every run sent it again. The ledger doesn't depend on any channel.
        var (tenantId, userId) = (SeedHousehold("UTC"), _households[^1].UserId);
        SeedEvent(tenantId, userId, DateTime.UtcNow.AddMinutes(10), reminderMinutes: 15);
        using var sp = WithRealCalendarEvaluator();

        await CalendarJob(sp).RunJob(NullLogger.Instance, CancellationToken.None);
        await CalendarJob(sp).RunJob(NullLogger.Instance, CancellationToken.None);

        _messages.Verify(m => m.SendAsync(userId, MessageType.CalendarReminder,
            It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CalendarJob_AMovedEvent_IsRemindedAgainForItsNewTime()
    {
        var (tenantId, userId) = (SeedHousehold("UTC"), _households[^1].UserId);
        var eventId = SeedEvent(tenantId, userId, DateTime.UtcNow.AddMinutes(10), reminderMinutes: 15);
        using var sp = WithRealCalendarEvaluator();

        await CalendarJob(sp).RunJob(NullLogger.Instance, CancellationToken.None);
        using (var scope = _sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            var evt = db.CalendarEvents.Single(e => e.Id == eventId);
            evt.StartTimeUtc = evt.StartTimeUtc.AddMinutes(2);
            evt.EndTimeUtc = evt.EndTimeUtc.AddMinutes(2);
            db.SaveChanges();
        }
        await CalendarJob(sp).RunJob(NullLogger.Instance, CancellationToken.None);

        _messages.Verify(m => m.SendAsync(userId, MessageType.CalendarReminder,
            It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // ---- Ledger ----------------------------------------------------------------------------------

    [Fact]
    public async Task Ledger_ClaimsAKeyOncePerUserAndType()
    {
        var tenantId = SeedHousehold("UTC");
        var userId = _households[^1].UserId;
        using var scope = _sp.CreateScope();
        var ledger = scope.ServiceProvider.GetRequiredService<INotificationDispatchLedger>();

        (await ledger.TryClaimAsync(tenantId, userId, MessageType.Expiry, "daily:2026-12-14")).Should().BeTrue();
        (await ledger.TryClaimAsync(tenantId, userId, MessageType.Expiry, "daily:2026-12-14")).Should().BeFalse();
        (await ledger.TryClaimAsync(tenantId, userId, MessageType.LowStock, "daily:2026-12-14")).Should().BeTrue();
        (await ledger.TryClaimAsync(tenantId, userId, MessageType.Expiry, "daily:2026-12-15")).Should().BeTrue();
    }

    // ---- Helpers ---------------------------------------------------------------------------------

    private Guid SeedHousehold(string timeZoneId)
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        db.Tenants.Add(new Tenant { Id = tenantId, Name = timeZoneId, TimeZoneId = timeZoneId });
        db.Users.Add(new User { Id = userId, TenantId = tenantId, IsActive = true });
        db.SaveChanges();
        _households.Add((tenantId, userId));
        return tenantId;
    }

    private Guid SeedEvent(Guid tenantId, Guid userId, DateTime startUtc, int reminderMinutes)
    {
        var eventId = Guid.NewGuid();
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        db.CalendarEvents.Add(new CalendarEvent
        {
            Id = eventId,
            TenantId = tenantId,
            Title = "Dentist",
            StartTimeUtc = startUtc,
            EndTimeUtc = startUtc.AddHours(1),
            ReminderMinutesBefore = reminderMinutes,
            CreatedByUserId = userId,
            Members = new List<CalendarEventMember>
            {
                new() { Id = Guid.NewGuid(), CalendarEventId = eventId, UserId = userId, ParticipationType = ParticipationType.Involved }
            }
        });
        db.SaveChanges();
        return eventId;
    }

    private List<NotificationItem> SummaryFor(Guid tenantId, string summary) =>
        _households.Where(h => h.TenantId == tenantId)
            .Select(h => new NotificationItem(h.UserId, MessageType.TaskSummary, "Tasks", summary, null,
                new TaskSummaryData { Title = "Tasks", Summary = summary }))
            .ToList();

    private void VerifySent(Times times) =>
        _messages.Verify(m => m.SendAsync(It.IsAny<Guid>(), MessageType.TaskSummary,
            It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()), times);

    /// <summary>The same database and ledger, with the real calendar evaluator in place of the mocks.</summary>
    private ServiceProvider WithRealCalendarEvaluator()
    {
        var services = new ServiceCollection();
        services.AddDbContext<HomeManagementDbContext>(opt => opt.UseInMemoryDatabase(_databaseName));
        services.AddLogging();
        services.AddScoped<ITenantProvider, TestTenantProvider>();
        services.AddScoped<INotificationDispatchLedger, NotificationDispatchLedger>();
        services.AddScoped<INotificationEvaluator, CalendarEventEvaluator>();
        services.AddScoped(_ => _messages.Object);
        return services.BuildServiceProvider();
    }

    private NotificationsDailyJob DailyJob(DateTimeOffset nowUtc, NotificationSettings? settings = null) =>
        new(_sp.GetRequiredService<IServiceScopeFactory>(), LockAcquired(),
            Options.Create(settings ?? new NotificationSettings()), new ManualClock(nowUtc));

    private static CalendarRemindersJob CalendarJob(IServiceProvider sp) =>
        new(sp.GetRequiredService<IServiceScopeFactory>(), LockAcquired());

    private static DateTimeOffset At(string utc) => DateTimeOffset.Parse(utc);

    private static IDistributedLockService LockAcquired()
    {
        var handle = new Mock<IAsyncDisposable>();
        handle.Setup(h => h.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var lockService = new Mock<IDistributedLockService>();
        lockService
            .Setup(l => l.TryAcquireLockAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle.Object);
        return lockService.Object;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class TestTenantProvider : ITenantProvider
    {
        public Guid? TenantId { get; private set; }
        public Guid? UserId { get; private set; }
        public void SetTenantId(Guid tenantId) => TenantId = tenantId;
        public void SetUserId(Guid userId) => UserId = userId;
        public void ClearTenantId() => TenantId = null;
        public void ClearUserId() => UserId = null;
    }
}
