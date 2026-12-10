namespace Famick.HomeManagement.Core.DTOs.Chores;

public class CreateChoreRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string PeriodType { get; set; } = "manually";
    public int? PeriodDays { get; set; }
    public bool TrackDateOnly { get; set; } = false;
    public bool Rollover { get; set; } = false;
    public string? AssignmentType { get; set; }
    public string? AssignmentConfig { get; set; }
    public DateTime? StartDate { get; set; }

    /// <summary>
    /// Household-local time of day the chore is due, or null for the whole day. Apps that don't
    /// send it yet carry the time in <see cref="StartDate"/>, and the server reads it from there.
    /// </summary>
    public TimeOnly? DueTime { get; set; }
    public bool ConsumeProductOnExecution { get; set; } = false;
    public Guid? ProductId { get; set; }
    public decimal? ProductAmount { get; set; }
}
