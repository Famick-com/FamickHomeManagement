namespace Famick.HomeManagement.Core.DTOs.Chores;

public class SkipChoreRequest
{
    /// <summary>
    /// Ignored: the server works out the occurrence being skipped, since it moves the schedule.
    /// Kept so older callers' bodies still bind.
    /// </summary>
    public DateTime? ScheduledExecutionTime { get; set; }
}
