using System.ComponentModel;
using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.TodoItems;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Mcp.Authentication;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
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
                .Select(t => ToResult(t, day))
                .ToList(),
            all.Count);
    }

    [McpServerTool(
        Name = "add_todo",
        Title = "Add a to-do",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Adds something to the household's to-do list, which every member sees. To-dos have no due date: use create_calendar_event for something on a certain day.")]
    [Authorize(Policy = McpPolicies.Write)]
    public static async Task<TodoResult> AddTodo(
        ITodoItemService todos,
        HouseholdCalendar calendar,
        McpChangeLog changes,
        ClaimsPrincipal user,
        [Description("What there is to do.")] string title,
        [Description("Why it needs doing, if that helps.")] string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var day = await calendar.TodayAsync(cancellationToken);
        var item = await todos.CreateAsync(
            new CreateTodoItemRequest
            {
                TaskType = TaskType.Other,
                Description = ToolInput.Text(title, "title", 1000) ?? throw new McpException("Give a title that says what there is to do."),
                Reason = ToolInput.Text(reason, "reason", 500) ?? ""
            },
            CancellationToken.None);
        await changes.RecordAsync(user, "add_todo", nameof(TodoItem), item.Id);
        return ToResult(item, day);
    }

    [McpServerTool(
        Name = "complete_todo",
        Title = "Complete a to-do",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Marks something on the household's to-do list as done.")]
    [Authorize(Policy = McpPolicies.Write)]
    public static async Task<TodoResult> CompleteTodo(
        ITodoItemService todos,
        HouseholdCalendar calendar,
        McpChangeLog changes,
        ClaimsPrincipal user,
        [Description("The to-do's id, from get_todos.")] Guid todoId,
        CancellationToken cancellationToken = default)
    {
        var day = await calendar.TodayAsync(cancellationToken);
        var item = await todos.GetByIdAsync(todoId, cancellationToken)
            ?? throw new McpException("There's no to-do with that id. Use get_todos to find it.");
        // One that's done keeps who did it and when
        if (!item.IsCompleted)
        {
            item = await todos.MarkCompletedAsync(todoId, user.MemberId().ToString(), CancellationToken.None);
            await changes.RecordAsync(user, "complete_todo", nameof(TodoItem), todoId);
        }
        return ToResult(item, day);
    }

    private static TodoResult ToResult(TodoItemDto t, HouseholdDay day) => new(
        // As the app titles it: what there is to do, or failing that why it was added
        t.Id, string.IsNullOrWhiteSpace(t.Description) ? t.Reason : t.Description, t.Reason, t.TaskType.ToString(),
        DateOnly.FromDateTime(day.Local(t.DateEntered).DateTime), t.IsCompleted);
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
