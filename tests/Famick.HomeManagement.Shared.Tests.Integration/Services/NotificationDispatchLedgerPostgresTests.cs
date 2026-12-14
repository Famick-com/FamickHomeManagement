using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Famick.HomeManagement.Shared.Tests.Integration.Services;

/// <summary>
/// The send ledger against the migrated schema: its unique index is what makes a claim
/// at-most-once when two runs overlap, which the InMemory provider can't show.
/// </summary>
public class NotificationDispatchLedgerPostgresTests : IClassFixture<PostgresContainerFixture>
{
    private readonly PostgresContainerFixture _fixture;

    public NotificationDispatchLedgerPostgresTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task A_key_claimed_by_another_run_between_the_check_and_the_insert_is_refused()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();

        // The other run's insert lands just before this one's, after this one has already
        // checked: only the unique index stands between the user and two sends.
        var rival = new InsertFirst(() => Ledger(ContextFor(null))
            .TryClaimAsync(tenantId, userId, MessageType.CalendarReminder, "cal:event:start"));
        await using var db = ContextFor(null, rival);

        var claimed = await Ledger(db).TryClaimAsync(tenantId, userId, MessageType.CalendarReminder, "cal:event:start");

        claimed.Should().BeFalse();
        rival.Ran.Should().BeTrue();
        (await Ledger(db).TryClaimAsync(tenantId, userId, MessageType.CalendarReminder, "cal:event:other"))
            .Should().BeTrue("the refused row is detached, so the context keeps saving");
        (await db.NotificationDispatches.CountAsync(d => d.UserId == userId)).Should().Be(2);
    }

    [Fact]
    public async Task Cleanup_removes_only_records_sent_before_the_cutoff()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        await Ledger(ContextFor(null), "2026-11-01T00:00:00Z")
            .TryClaimAsync(tenantId, userId, MessageType.Expiry, "daily:2026-11-01", "old");
        await Ledger(ContextFor(null), "2026-12-10T00:00:00Z")
            .TryClaimAsync(tenantId, userId, MessageType.Expiry, "daily:2026-12-10", "new");

        await Ledger(ContextFor(null)).CleanupAsync(DateTimeOffset.Parse("2026-11-14T00:00:00Z").UtcDateTime);

        await using var db = ContextFor(null);
        (await db.NotificationDispatches.Where(d => d.UserId == userId).Select(d => d.DedupeKey).ToListAsync())
            .Should().Equal("daily:2026-12-10");
        (await Ledger(db).GetLastContentHashAsync(userId, MessageType.Expiry, "daily:")).Should().Be("new");
    }

    [Fact]
    public async Task The_last_send_is_the_newest_record_of_that_type_and_key_prefix()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        await Ledger(ContextFor(null), "2026-12-01T13:00:00Z")
            .TryClaimAsync(tenantId, userId, MessageType.NewFeatures, "daily:2026-12-01");
        await Ledger(ContextFor(null), "2026-12-05T13:00:00Z")
            .TryClaimAsync(tenantId, userId, MessageType.NewFeatures, "daily:2026-12-05");
        // Newer, but another type or another kind of key.
        await Ledger(ContextFor(null), "2026-12-09T13:00:00Z")
            .TryClaimAsync(tenantId, userId, MessageType.Expiry, "daily:2026-12-09");
        await Ledger(ContextFor(null), "2026-12-09T13:00:00Z")
            .TryClaimAsync(tenantId, userId, MessageType.NewFeatures, "other:2026-12-09");

        await using var db = ContextFor(null);
        var lastSent = await Ledger(db).GetLastSentAtAsync(userId, MessageType.NewFeatures, "daily:");

        lastSent.Should().Be(DateTimeOffset.Parse("2026-12-05T13:00:00Z").UtcDateTime);
        (await Ledger(db).GetLastSentAtAsync(Guid.NewGuid(), MessageType.NewFeatures, "daily:")).Should().BeNull();
    }

    private async Task<(Guid TenantId, Guid UserId)> SeedHouseholdAsync()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await using var db = ContextFor(null);
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Household" });
        db.Users.Add(new User
        {
            Id = userId,
            TenantId = tenantId,
            Username = $"member-{userId:N}",
            Email = $"member-{userId:N}@example.com",
            FirstName = "Pat",
            LastName = "Member",
            PasswordHash = "unused",
            IsActive = true
        });
        await db.SaveChangesAsync();
        return (tenantId, userId);
    }

    private static NotificationDispatchLedger Ledger(HomeManagementDbContext db, string? nowUtc = null) =>
        new(db, NullLogger<NotificationDispatchLedger>.Instance,
            nowUtc is null ? TimeProvider.System : new ManualClock(DateTimeOffset.Parse(nowUtc)));

    private HomeManagementDbContext ContextFor(Guid? tenantId, params IInterceptor[] interceptors)
    {
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.SetupGet(t => t.TenantId).Returns(tenantId);
        return new HomeManagementDbContext(
            new DbContextOptionsBuilder<HomeManagementDbContext>()
                .UseNpgsql(_fixture.ConnectionString)
                .AddInterceptors(interceptors)
                .Options,
            tenantProvider.Object);
    }

    /// <summary>Runs <paramref name="rival"/> once, just before the first save it sees.</summary>
    private sealed class InsertFirst(Func<Task<bool>> rival) : SaveChangesInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Ran)
            {
                Ran = true;
                (await rival()).Should().BeTrue();
            }
            return result;
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
