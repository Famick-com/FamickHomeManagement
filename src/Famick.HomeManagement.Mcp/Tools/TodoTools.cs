using System.ComponentModel;
using Famick.HomeManagement.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace Famick.HomeManagement.Mcp.Tools;

[McpServerToolType]
public class TodoTools
{
    [McpServerTool(
        Name = "get_todos",
        Title = "Get to-dos",
        ReadOnly = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the household's to-do list: what's still to do first, then what's done, the newest first in each. Chores, which repeat, are separate: use upcoming_chores for those.")]
    [Authorize(Policy = McpPolicies.Read)]
    public static async Task<TodosResult> GetTodos(
        ITodoItemService todos,
        HouseholdCalendar calendar,
        [Description("Also list to-dos already done.")] bool includeCompleted = false,
        CancellationToken cancellationToken = default)
    {
        var day = await calendar.TodayAsync(cancellationToken);
        var all = await todos.GetAllAsync(includeCompleted, cancellationToken);
        return new TodosResult(
            all.OrderBy(t => t.IsCompleted)
                .Take(ToolLimits.MaxResults)
                .Select(t => new TodoResult(
                    // As the app titles it: what there is to do, or failing that why it was added
                    t.Id, string.IsNullOrWhiteSpace(t.Description) ? t.Reason : t.Description, t.Reason, t.TaskType.ToString(),
                    DateOnly.FromDateTime(day.Local(t.DateEntered).DateTime), t.IsCompleted))
                .ToList(),
            all.Count);
    }
}

public sealed record TodosResult(
    IReadOnlyList<TodoResult> Todos,
    [property: Description(ToolLimits.TotalDescription)] int Total);

public sealed record TodoResult(
    Guid TodoId,
    string Title,
    [property: Description("Why it was added to the list.")] string Reason,
    [property: Description("What it's about: Inventory, Product, Equipment or Other.")] string Kind,
    DateOnly Added,
    bool Completed);
