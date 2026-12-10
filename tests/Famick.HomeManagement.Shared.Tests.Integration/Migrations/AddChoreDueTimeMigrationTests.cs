using Famick.HomeManagement.Infrastructure.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Famick.HomeManagement.Shared.Tests.Integration.Migrations;

/// <summary>
/// The AddChoreDueTime migration copies the time of day the phone stored in a chore's start
/// date into the new due time, read in the household's time zone.
/// </summary>
public class AddChoreDueTimeMigrationTests : IAsyncLifetime
{
    private const string Before = "20261204031701_AddHouseholdDevices";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("famick_chore_due_time_migration_test")
        .WithUsername("test")
        .WithPassword("test")
        .Build();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync(Before);
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    private HomeManagementDbContext Context() =>
        new(new DbContextOptionsBuilder<HomeManagementDbContext>().UseNpgsql(_container.GetConnectionString()).Options);

    [Fact]
    public async Task Start_date_times_become_due_times_in_the_households_zone()
    {
        var newYork = await SeedTenantAsync("America/New_York");
        var auckland = await SeedTenantAsync("Pacific/Auckland");
        var unknown = await SeedTenantAsync("Mars/Olympus_Mons");

        // 14:30 UTC is 9:30 AM in New York and 3:30 AM the next day in Auckland.
        var timed = await SeedChoreAsync(newYork, "2026-12-01 14:30:00+00");
        var midnight = await SeedChoreAsync(newYork, "2026-12-01 05:00:00+00");
        var noStart = await SeedChoreAsync(newYork, null);
        var eastOfUtc = await SeedChoreAsync(auckland, "2026-12-01 14:30:00+00");
        var unknownZone = await SeedChoreAsync(unknown, "2026-12-01 14:30:00+00");

        await using (var db = Context())
            await db.Database.MigrateAsync();

        await using var check = Context();
        var dueTimes = await check.Chores.IgnoreQueryFilters().ToDictionaryAsync(c => c.Id, c => c.DueTime);
        dueTimes[timed].Should().Be(new TimeOnly(9, 30));
        dueTimes[midnight].Should().BeNull();
        dueTimes[noStart].Should().BeNull();
        dueTimes[eastOfUtc].Should().Be(new TimeOnly(3, 30));
        dueTimes[unknownZone].Should().BeNull();
    }

    private async Task<Guid> SeedTenantAsync(string timeZoneId)
    {
        var id = Guid.NewGuid();
        await ExecAsync(
            "INSERT INTO tenants (id, name, time_zone_id, created_at) VALUES (@id, 'Household', @zone, now())",
            ("id", id), ("zone", timeZoneId));
        return id;
    }

    private async Task<Guid> SeedChoreAsync(Guid tenantId, string? startDate)
    {
        var id = Guid.NewGuid();
        await ExecAsync(
            """
            INSERT INTO chores (id, tenant_id, name, period_type, "StartDate")
            VALUES (@id, @tenant, @name, 'daily', @start::timestamptz)
            """,
            ("id", id), ("tenant", tenantId), ("name", $"Chore {id}"), ("start", (object?)startDate ?? DBNull.Value));
        return id;
    }

    private async Task ExecAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_container.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }
}
