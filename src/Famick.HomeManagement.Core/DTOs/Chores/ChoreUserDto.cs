namespace Famick.HomeManagement.Core.DTOs.Chores;

/// <summary>
/// A household user a chore refers to, by name, whether or not they're still active.
/// </summary>
public class ChoreUserDto
{
    public Guid UserId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
}
