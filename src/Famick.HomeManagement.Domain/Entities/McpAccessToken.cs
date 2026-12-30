using Famick.HomeManagement.Domain.Interfaces;

namespace Famick.HomeManagement.Domain.Entities;

/// <summary>
/// A token a member created so an AI assistant can use their household through the MCP endpoint.
/// It acts as that member, never with more than their current role allows, and works nowhere but
/// that endpoint.
/// </summary>
public class McpAccessToken : BaseEntity, ITenantEntity
{
    public Guid TenantId { get; set; }

    /// <summary>The member the token acts as. The token goes when their account does.</summary>
    public Guid UserId { get; set; }

    /// <summary>What the member calls it, such as "Assistant on my laptop".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// SHA-256 of the token, as lowercase hex. The token itself is shown once and never stored.
    /// </summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>
    /// The first few characters of the token, so a member can tell which one a list entry is.
    /// Far too few to use or guess it from.
    /// </summary>
    public string DisplayPrefix { get; set; } = string.Empty;

    /// <summary>Whether the token may make changes, while its member's role also allows them.</summary>
    public bool AllowWrite { get; set; }

    /// <summary>Null when the member chose a token that doesn't expire.</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>When the token last made a request, to within a few minutes.</summary>
    public DateTime? LastUsedAt { get; set; }

    /// <summary>Set once the token is ended. It never works again.</summary>
    public DateTime? RevokedAt { get; set; }

    #region Navigation Properties

    public virtual User User { get; set; } = null!;

    #endregion
}
