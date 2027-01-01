namespace Famick.HomeManagement.Core.DTOs.Mcp;

/// <summary>
/// One way an assistant gets in to the MCP endpoint: a token a member created, without the token
/// itself, or a connection the assistant made by having a member sign in.
/// </summary>
public class McpAccessTokenDto
{
    public Guid Id { get; set; }

    /// <summary>Whether it is a connection. Everything but how it was made means the same for both.</summary>
    public bool IsConnection { get; set; }

    /// <summary>What the member called the token. For a connection, what the assistant calls itself.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The first few characters of the token. Empty for a connection, whose tokens keep changing.</summary>
    public string DisplayPrefix { get; set; } = string.Empty;

    /// <summary>The member the token acts as.</summary>
    public Guid UserId { get; set; }

    public string UserName { get; set; } = string.Empty;

    /// <summary>
    /// Whether the token was created to make changes. It still can't while the member is a Viewer.
    /// </summary>
    public bool AllowWrite { get; set; }

    /// <summary>Whether it was allowed to make changes but can't now, because its member is a Viewer.</summary>
    public bool WriteBlockedByRole { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>To within a few minutes. Null until the token is first used.</summary>
    public DateTime? LastUsedAt { get; set; }

    /// <summary>
    /// Null when the token doesn't expire. A connection's moves on each time the assistant renews it.
    /// </summary>
    public DateTime? ExpiresAt { get; set; }

    public bool IsExpired { get; set; }
}
