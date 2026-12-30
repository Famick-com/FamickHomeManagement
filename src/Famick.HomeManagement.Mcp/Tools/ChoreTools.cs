using System.ComponentModel;
using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.Chores;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Mcp.Authentication;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace Famick.HomeManagement.Mcp.Tools;

[McpServerToolType]
public class ChoreTools
{
    [McpServerTool(
        Name = "upcoming_chores",
        Title = "Get upcoming chores",
        ReadOnly = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the household's chores that are overdue or due soon, and who each is assigned to. Each chore is listed once, with the next time it's due: one that repeats may be due again in the same days. Tasks on the to-do list are separate: use get_todos for those.")]
    [Authorize(Policy = McpPolicies.Read)]
    public static async Task<ChoresResult> UpcomingChores(
        IChoreService chores,
        HouseholdCalendar calendar,
        ClaimsPrincipal user,
        [Description(ToolLimits.DaysDescription)] int days = 7,
        [Description("Only chores assigned to the member who connected this assistant.")] bool onlyMine = false,
        CancellationToken cancellationToken = default)
    {
        var today = (await calendar.TodayAsync(cancellationToken)).Today;
        var until = today.AddDays(ToolLimits.Days(days));

        var all = await chores.ListAsync(
            new ChoreFilterRequest { AssignedToUserId = onlyMine ? user.MemberId() : null }, cancellationToken);
        var results = all
            .Where(c => c.IsOverdue || c.NextDueDate <= until)
            .OrderBy(c => c.NextDueDate)
            .ThenBy(c => c.DueTime ?? TimeOnly.MaxValue)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new ChoreResult(
                c.Id, c.Name, c.NextDueDate, c.DueTime?.ToString("HH:mm"), c.IsOverdue, c.AssignedToUserName, Repeats(c)))
            .ToList();
        return new ChoresResult(today, until, results.Take(ToolLimits.MaxResults).ToList(), results.Count);
    }

    private static string Repeats(ChoreSummaryDto chore) => chore.PeriodType switch
    {
        "manually" => "doesn't repeat",
        "dynamic-regular" => chore.PeriodDays == 1 ? "every day" : $"every {chore.PeriodDays} days",
        var period => period
    };
}

public sealed record ChoresResult(
    DateOnly Today,
    DateOnly Until,
    IReadOnlyList<ChoreResult> Chores,
    [property: Description(ToolLimits.TotalDescription)] int Total);

public sealed record ChoreResult(
    Guid ChoreId,
    string Name,
    [property: Description("The next date it's due.")] DateOnly? DueDate,
    [property: Description("The time it's due, as 24-hour HH:mm where the household is. Without one, it's due any time that day.")] string? DueTime,
    bool Overdue,
    [property: Description("The member or members it's for next, if anyone.")] string? AssignedTo,
    [property: Description("How often it repeats, such as daily, weekly, monthly or every 10 days.")] string Repeats);
