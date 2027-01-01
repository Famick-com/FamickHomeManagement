using Famick.HomeManagement.Core.DTOs.Chores;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Tests.Unit.Services;

/// <summary>
/// Saving a chore keeps its start date and due time consistent, including for apps that only
/// send the time inside the start date.
/// </summary>
public class ChoreServiceDueTimeTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private readonly HomeManagementDbContext _db;
    private readonly ChoreService _service;

    public ChoreServiceDueTimeTests()
    {
        var options = new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase($"chore-due-time-{Guid.NewGuid()}")
            .Options;
        var tenantProvider = Mock.Of<ITenantProvider>(p => p.TenantId == TenantId);
        _db = new HomeManagementDbContext(options, tenantProvider);
        _db.Tenants.Add(new Tenant { Id = TenantId, Name = "Test Home", TimeZoneId = "America/New_York" });
        _db.SaveChanges();
        _service = new ChoreService(_db, tenantProvider, Mock.Of<IReminderSyncPushService>(), NullLogger<ChoreService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private static DateTime NewYorkTime(int day, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 12, day, hour, minute, 0, DateTimeKind.Unspecified), NewYork);

    [Fact]
    public async Task A_start_date_with_a_time_and_no_due_time_saves_that_time_as_the_due_time()
    {
        var dto = await _service.CreateAsync(new CreateChoreRequest
        {
            Name = "Feed the cat",
            PeriodType = "daily",
            StartDate = NewYorkTime(1, 9, 30)
        });

        dto.DueTime.Should().Be(new TimeOnly(9, 30));
        (await _db.Chores.SingleAsync()).DueTime.Should().Be(new TimeOnly(9, 30));
    }

    [Fact]
    public async Task A_due_time_moves_the_start_date_to_it_on_the_same_local_day()
    {
        var dto = await _service.CreateAsync(new CreateChoreRequest
        {
            Name = "Take the bins out",
            PeriodType = "weekly",
            StartDate = NewYorkTime(1, 21),
            DueTime = new TimeOnly(7, 0)
        });

        dto.StartDate.Should().Be(NewYorkTime(1, 7));
        dto.DueTime.Should().Be(new TimeOnly(7, 0));
    }

    [Fact]
    public async Task An_update_with_a_date_only_start_and_no_due_time_clears_the_due_time()
    {
        var created = await _service.CreateAsync(new CreateChoreRequest
        {
            Name = "Water plants",
            PeriodType = "daily",
            StartDate = NewYorkTime(1, 8),
            DueTime = new TimeOnly(8, 0)
        });

        var updated = await _service.UpdateAsync(created.Id, new UpdateChoreRequest
        {
            Name = "Water plants",
            PeriodType = "daily",
            StartDate = NewYorkTime(1, 0)
        });

        updated.DueTime.Should().BeNull();
        updated.StartDate.Should().Be(NewYorkTime(1, 0));
    }

    [Fact]
    public async Task A_manual_chore_with_a_due_time_and_no_date_is_dated_today_and_keeps_that_date()
    {
        var today = HouseholdTimeZone.LocalDate(DateTime.UtcNow, NewYork);
        var created = await _service.CreateAsync(new CreateChoreRequest
        {
            Name = "Call the plumber",
            PeriodType = "manually",
            DueTime = new TimeOnly(17, 0)
        });

        created.StartDate.Should().Be(HouseholdTimeZone.ToUtc(today, new TimeOnly(17, 0), NewYork));

        var updated = await _service.UpdateAsync(created.Id, new UpdateChoreRequest
        {
            Name = "Call the plumber",
            PeriodType = "manually",
            StartDate = created.StartDate,
            DueTime = new TimeOnly(17, 0)
        });

        updated.StartDate.Should().Be(created.StartDate);
    }

    [Fact]
    public async Task A_manual_chore_without_a_due_time_is_not_given_a_date()
    {
        var created = await _service.CreateAsync(new CreateChoreRequest
        {
            Name = "Clean the garage",
            PeriodType = "manually"
        });

        created.StartDate.Should().BeNull();
    }
}
