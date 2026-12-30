namespace Famick.HomeManagement.Core.DTOs.OAuth;

public class ConnectionAnswerDto
{
    /// <summary>Where to send the browser next, at once. It works one time.</summary>
    public string ContinueUrl { get; set; } = string.Empty;
}
