namespace Famick.HomeManagement.Core.DTOs.OAuth;

public class ApproveConnectionRequest
{
    /// <summary>The <c>request</c> the page was opened with.</summary>
    public string RequestId { get; set; } = string.Empty;

    /// <summary>Whether the assistant may make changes, rather than only read.</summary>
    public bool AllowWrite { get; set; }
}
