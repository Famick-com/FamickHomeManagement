using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Messaging.DTOs;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Famick.HomeManagement.Tests.Unit.Services;

/// <summary>
/// The daily summary's overdue-chore count uses the same due dates as the chore list.
/// </summary>
public class TaskSummaryEvaluatorTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid UserId = Guid.Parse("00000000-0000-0000-0000-0000000000AA");

    private readonly HomeManagementDbContext _db;

    public TaskSummaryEvaluatorTests()
    {
        var options = new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase($"task-summary-{Guid.NewGuid()}")
            .Options;
        _db = new HomeManagementDbContext(options);
        _db.Tenants.Add(new Tenant { Id = TenantId, Name = "Test Home", TimeZoneId = "UTC" });
        _db.Users.Add(new User { Id = UserId, TenantId = TenantId, IsActive = true });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private void SeedChore(string periodType, int? periodDays, params DateTime[] completions)
    {
        var chore = new Chore
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            Name = $"{periodType} chore",
            PeriodType = periodType,
            PeriodDays = periodDays
        };
        _db.Chores.Add(chore);
        foreach (var done in completions)
        {
            _db.ChoresLog.Add(new ChoreLog
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                ChoreId = chore.Id,
                TrackedTime = done
            });
        }
        _db.SaveChanges();
    }

    private async Task<int> OverdueChoresAsync()
    {
        var evaluator = new TaskSummaryEvaluator(_db, NullLogger<TaskSummaryEvaluator>.Instance);
        var items = await evaluator.EvaluateAsync(TenantId);
        return items.Count == 0 ? 0 : ((TaskSummaryData)items[0].Data).OverdueChores;
    }

    [Fact]
    public async Task Counts_a_daily_chore_that_was_missed()
    {
        // Daily chores have no PeriodDays, and were never counted.
        SeedChore("daily", null, DateTime.UtcNow.AddDays(-3));

        (await OverdueChoresAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Does_not_count_a_weekly_chore_before_its_weekday()
    {
        // PeriodDays is the weekday, not an interval: a Sunday chore (0) used to count as
        // overdue from the day it was done.
        var weekday = DateTime.UtcNow.Date.AddDays(3).DayOfWeek;
        SeedChore("weekly", (int)weekday, DateTime.UtcNow.AddDays(-1));

        (await OverdueChoresAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Does_not_count_a_monthly_chore_done_this_month()
    {
        // The day of the month used to be read as "every that many days".
        SeedChore("monthly", 1, DateTime.UtcNow);

        (await OverdueChoresAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Does_not_count_a_chore_on_the_day_it_first_comes_due()
    {
        // A chore never done is due today, not overdue.
        SeedChore("daily", null);

        (await OverdueChoresAsync()).Should().Be(0);
    }
}
