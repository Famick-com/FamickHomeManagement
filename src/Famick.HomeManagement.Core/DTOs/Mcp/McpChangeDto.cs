namespace Famick.HomeManagement.Core.DTOs.Mcp;

/// <summary>
/// One change an assistant made to the household.
/// </summary>
public class McpChangeDto
{
    public Guid Id { get; set; }

    /// <summary>The tool it used, such as <c>complete_chore</c>.</summary>
    public string Tool { get; set; } = string.Empty;

    /// <summary>What the record changed is called now. Null when it has been deleted since, or has no name.</summary>
    public string? RecordName { get; set; }

    public DateTime CreatedAt { get; set; }
}
