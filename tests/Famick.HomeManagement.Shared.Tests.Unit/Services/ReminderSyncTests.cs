using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.DTOs.Chores;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// Devices schedule reminders for chores and events themselves, so every change that can move one
/// tells the household's devices to refresh them, whoever asked for it. Reads and refusals don't.
/// </summary>
public sealed class ReminderSyncTests : IDisposable
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Member = Guid.NewGuid();

    private readonly Mock<IReminderSyncPushService> _reminderSyncPush = new();
    private readonly HomeManagementDbContext _db;
    private readonly ChoreService _chores;
    private readonly CalendarEventService _events;

    public ReminderSyncTests()
    {
        var tenantProvider = Mock.Of<ITenantProvider>(t => t.TenantId == Tenant && t.UserId == Member);
        _db = new HomeManagementDbContext(
            new DbContextOptionsBuilder<HomeManagementDbContext>().UseInMemoryDatabase($"reminder-sync-{Guid.NewGuid()}").Options,
            tenantProvider);
        _db.Tenants.Add(new Tenant { Id = Tenant, Name = "Household", TimeZoneId = "America/New_York" });
        _db.Users.Add(new User { Id = Member, TenantId = Tenant, FirstName = "Pat", IsActive = true });
        _db.SaveChanges();
        _chores = new ChoreService(_db, tenantProvider, _reminderSyncPush.Object, NullLogger<ChoreService>.Instance);
        _events = new CalendarEventService(
            _db, Mock.Of<IFileUrlService>(), _reminderSyncPush.Object, NullLogger<CalendarEventService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("execute")]
    [InlineData("skip")]
    [InlineData("undo")]
    public async Task A_changed_chore_refreshes_device_reminders(string change)
    {
        var chore = await _chores.CreateAsync(new CreateChoreRequest { Name = "Water plants", PeriodType = "daily" });
        var log = await _chores.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest());
        _reminderSyncPush.Invocations.Clear();

        await (change switch
        {
            "create" => _chores.CreateAsync(new CreateChoreRequest { Name = "Vacuum", PeriodType = "daily" }),
            "update" => _chores.UpdateAsync(chore.Id, new UpdateChoreRequest { Name = "Water plants", PeriodType = "weekly" }),
            "delete" => _chores.DeleteAsync(chore.Id),
            "execute" => _chores.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest()),
            "skip" => _chores.SkipChoreAsync(chore.Id, new SkipChoreRequest()),
            _ => _chores.UndoExecutionAsync(log.Id)
        });

        VerifyRefreshedOnce();
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task A_changed_event_refreshes_device_reminders(string change)
    {
        var start = DateTime.UtcNow.AddDays(1);
        var created = await _events.CreateCalendarEventAsync(
            new CreateCalendarEventRequest { Title = "Dentist", StartTimeUtc = start, EndTimeUtc = start.AddHours(1) }, Member);
        _reminderSyncPush.Invocations.Clear();

        await (change switch
        {
            "create" => _events.CreateCalendarEventAsync(
                new CreateCalendarEventRequest { Title = "Haircut", StartTimeUtc = start, EndTimeUtc = start.AddHours(1) }, Member),
            "update" => _events.UpdateCalendarEventAsync(
                created.Id, new UpdateCalendarEventRequest { Title = "Dentist", StartTimeUtc = start, EndTimeUtc = start.AddHours(2) }),
            _ => _events.DeleteCalendarEventAsync(created.Id, new DeleteCalendarEventRequest())
        });

        VerifyRefreshedOnce();
    }

    [Fact]
    public async Task A_refused_change_or_a_read_does_not()
    {
        await _chores.Invoking(c => c.SkipChoreAsync(Guid.NewGuid(), new SkipChoreRequest())).Should().ThrowAsync<EntityNotFoundException>();
        await _events.Invoking(e => e.DeleteCalendarEventAsync(Guid.NewGuid(), new DeleteCalendarEventRequest()))
            .Should().ThrowAsync<EntityNotFoundException>();
        await _chores.ListAsync();
        await _events.GetUpcomingEventsAsync();

        _reminderSyncPush.VerifyNoOtherCalls();
    }

    private void VerifyRefreshedOnce()
    {
        _reminderSyncPush.Verify(p => p.NotifyRemindersChangedAsync(Tenant, It.IsAny<CancellationToken>()), Times.Once);
        _reminderSyncPush.VerifyNoOtherCalls();
    }
}
