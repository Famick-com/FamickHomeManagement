namespace Famick.HomeManagement.Core.DTOs.Chores;

public class ChoreDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string PeriodType { get; set; } = "manually";
    public int? PeriodDays { get; set; }
    public bool TrackDateOnly { get; set; }
    public bool Rollover { get; set; }
    public string? AssignmentType { get; set; }
    public string? AssignmentConfig { get; set; }
    public Guid? NextExecutionAssignedToUserId { get; set; }
    public string? NextExecutionAssignedToUserName { get; set; }
    public DateTime? StartDate { get; set; }

    /// <summary>
    /// Household-local time of day the chore is due, or null when it is due for the whole day.
    /// </summary>
    public TimeOnly? DueTime { get; set; }

    /// <summary>
    /// When the chore is next due, in UTC: the start of the household-local due date, or the
    /// due time when it has one.
    /// </summary>
    public DateTime? NextExecutionDate { get; set; }

    /// <summary>
    /// The household-local date the chore is next due on. Show this rather than the date part
    /// of <see cref="NextExecutionDate"/>, which is a UTC instant.
    /// </summary>
    public DateOnly? NextDueDate { get; set; }

    public bool IsOverdue { get; set; }
    public bool ConsumeProductOnExecution { get; set; }
    public Guid? ProductId { get; set; }
    public string? ProductName { get; set; }
    public decimal? ProductAmount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// The names of the household users the chore refers to (its rotation or assignee, and who's
    /// next), deactivated ones included, so a form can name someone no longer in the member list.
    /// A user who has been deleted has no entry. Filled in only when a single chore is read (GET by
    /// id); create, update and list responses leave it empty.
    /// </summary>
    public List<ChoreUserDto> ReferencedUsers { get; set; } = new();
}
