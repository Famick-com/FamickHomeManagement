namespace Famick.HomeManagement.Core.DTOs.Chores;

public class ChoreSummaryDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string PeriodType { get; set; } = string.Empty;
    public DateTime? NextExecutionDate { get; set; }

    /// <summary>
    /// The household-local date the chore is next due on. See <see cref="ChoreDto.NextDueDate"/>.
    /// </summary>
    public DateOnly? NextDueDate { get; set; }

    /// <summary>
    /// Household-local time of day the chore is due, or null when it is due for the whole day.
    /// </summary>
    public TimeOnly? DueTime { get; set; }
    public string? AssignedToUserName { get; set; }
    public bool IsOverdue { get; set; }
}
