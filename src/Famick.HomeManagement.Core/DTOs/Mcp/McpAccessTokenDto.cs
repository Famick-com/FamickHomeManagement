namespace Famick.HomeManagement.Core.DTOs.Mcp;

/// <summary>
/// A token for the MCP endpoint, without the token itself.
/// </summary>
public class McpAccessTokenDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The first few characters of the token.</summary>
    public string DisplayPrefix { get; set; } = string.Empty;

    /// <summary>The member the token acts as.</summary>
    public Guid UserId { get; set; }

    public string UserName { get; set; } = string.Empty;

    /// <summary>
    /// Whether the token was created to make changes. It still can't while the member is a Viewer.
    /// </summary>
    public bool AllowWrite { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>To within a few minutes. Null until the token is first used.</summary>
    public DateTime? LastUsedAt { get; set; }

    /// <summary>Null when the token doesn't expire.</summary>
    public DateTime? ExpiresAt { get; set; }

    public bool IsExpired { get; set; }
}
