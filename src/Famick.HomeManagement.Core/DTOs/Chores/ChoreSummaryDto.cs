namespace Famick.HomeManagement.Core.DTOs.Chores;

public class ChoreSummaryDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string PeriodType { get; set; } = string.Empty;
    /// <summary>What <see cref="PeriodType"/> counts by: the days between for dynamic-regular, the day of the month for monthly.</summary>
    public int? PeriodDays { get; set; }
    public DateTime? NextExecutionDate { get; set; }

    /// <summary>
    /// The household-local date the chore is next due on. See <see cref="ChoreDto.NextDueDate"/>.
    /// </summary>
    public DateOnly? NextDueDate { get; set; }

    /// <summary>
    /// Household-local time of day the chore is due, or null when it is due for the whole day.
    /// </summary>
    public TimeOnly? DueTime { get; set; }

    /// <summary>
    /// "specific-user", "round-robin", "shared", or null when the chore is unassigned.
    /// </summary>
    public string? AssignmentType { get; set; }

    /// <summary>
    /// Whoever the chore is assigned to next. Null for a shared chore, which has nobody next.
    /// </summary>
    public Guid? NextExecutionAssignedToUserId { get; set; }

    /// <summary>
    /// The name of whoever the chore is assigned to next. A shared chore has nobody next, so for
    /// one this is its members' names joined with ", ", for apps that show a single assignee;
    /// apps that know shared chores read <see cref="AssignedUserNames"/> instead.
    /// </summary>
    public string? AssignedToUserName { get; set; }

    /// <summary>
    /// The names of every member a shared or round-robin chore lists, in the order it lists them,
    /// deactivated members included. A user who has been deleted has no entry. Empty for any
    /// other chore.
    /// </summary>
    public List<string> AssignedUserNames { get; set; } = new();

    /// <summary>
    /// The ids of every member a shared or round-robin chore lists, in the order it lists them.
    /// Unlike <see cref="AssignedUserNames"/>, a user who has been deleted can still be here.
    /// Empty for any other chore.
    /// </summary>
    public List<Guid> AssignedUserIds { get; set; } = new();

    public bool IsOverdue { get; set; }
}
