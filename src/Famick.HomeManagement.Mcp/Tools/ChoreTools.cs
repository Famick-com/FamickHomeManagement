using System.ComponentModel;
using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.Chores;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Mcp.Authentication;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Famick.HomeManagement.Mcp.Tools;

[McpServerToolType]
public class ChoreTools
{
    private const string ChoreIdDescription = "The chore's id, from upcoming_chores.";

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
            .Select(ToResult)
            .ToList();
        return new ChoresResult(today, until, results.Take(ToolLimits.MaxResults).ToList(), results.Count);
    }

    [McpServerTool(
        Name = "complete_chore",
        Title = "Complete a chore",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Marks a chore as done just now by the member who connected this assistant, and says when it's due next. Call it once for each time the chore was done: every call records it again. Ask first if another member did it, since that can't be recorded here.")]
    [Authorize(Policy = McpPolicies.Write)]
    public static async Task<ChoreResult> CompleteChore(
        IChoreService chores,
        IValidator<ExecuteChoreRequest> validator,
        McpChangeLog changes,
        ClaimsPrincipal user,
        [Description(ChoreIdDescription)] Guid choreId,
        CancellationToken cancellationToken = default)
    {
        var request = new ExecuteChoreRequest { DoneByUserId = user.MemberId() };
        await ToolInput.CheckAsync(validator, request, cancellationToken);

        await chores.ExecuteChoreAsync(choreId, request, CancellationToken.None);
        await changes.RecordAsync(user, "complete_chore", nameof(Chore), choreId);
        return await NextAsync(chores, choreId);
    }

    [McpServerTool(
        Name = "skip_chore",
        Title = "Skip a chore",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Skips a chore this time, without marking it done, and says when it's due next. Every call skips another time.")]
    [Authorize(Policy = McpPolicies.Write)]
    public static async Task<ChoreResult> SkipChore(
        IChoreService chores,
        IValidator<SkipChoreRequest> validator,
        McpChangeLog changes,
        ClaimsPrincipal user,
        [Description(ChoreIdDescription)] Guid choreId,
        CancellationToken cancellationToken = default)
    {
        var request = new SkipChoreRequest();
        await ToolInput.CheckAsync(validator, request, cancellationToken);

        await chores.SkipChoreAsync(choreId, request, CancellationToken.None);
        await changes.RecordAsync(user, "skip_chore", nameof(Chore), choreId);
        return await NextAsync(chores, choreId);
    }

    /// <summary>The chore as upcoming_chores gives it, with its new due date and whose turn it is.</summary>
    private static async Task<ChoreResult> NextAsync(IChoreService chores, Guid choreId) =>
        await chores.GetSummaryAsync(choreId, CancellationToken.None) is { } chore
            ? ToResult(chore)
            : throw new McpException("That was recorded, but the chore has been deleted since, so it isn't due again.");

    private static ChoreResult ToResult(ChoreSummaryDto c) => new(
        c.Id, c.Name, c.NextDueDate, c.DueTime?.ToString("HH:mm"), c.IsOverdue, c.AssignedToUserName, Repeats(c));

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
