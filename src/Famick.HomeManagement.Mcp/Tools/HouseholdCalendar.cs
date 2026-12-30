using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Famick.HomeManagement.Mcp.Tools;

/// <summary>
/// Today's date and clock times where the household is. An assistant repeats what it's given, so it
/// gets the household's own dates and times, not UTC's.
/// </summary>
public sealed class HouseholdCalendar(HomeManagementDbContext db)
{
    public async Task<HouseholdDay> TodayAsync(CancellationToken cancellationToken)
    {
        var timeZoneId = await db.Tenants
            .Where(t => t.Id == db.EffectiveTenantId)
            .Select(t => t.TimeZoneId)
            .FirstOrDefaultAsync(cancellationToken);
        var zone = HouseholdTimeZone.Resolve(timeZoneId);
        return new HouseholdDay(HouseholdTimeZone.LocalDate(DateTime.UtcNow, zone), zone);
    }
}

public sealed record HouseholdDay(DateOnly Today, TimeZoneInfo Zone)
{
    public DateTimeOffset Local(DateTime utc) =>
        TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), Zone);
}
