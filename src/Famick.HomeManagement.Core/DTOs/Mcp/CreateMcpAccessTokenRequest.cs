namespace Famick.HomeManagement.Core.DTOs.Mcp;

/// <summary>
/// Asks for a new token that lets an AI assistant use the household as the caller.
/// </summary>
public class CreateMcpAccessTokenRequest
{
    /// <summary>What the caller will know it by, such as "Assistant on my laptop".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Whether the token may make changes. Needs the Editor or Admin role.</summary>
    public bool AllowWrite { get; set; }

    /// <summary>Days until it expires, 1 to 365. 90 when left out.</summary>
    public int? ExpiresInDays { get; set; }

    /// <summary>
    /// Creates a token that doesn't expire. Has to be asked for by name, and can't be combined
    /// with <see cref="ExpiresInDays"/>.
    /// </summary>
    public bool NeverExpires { get; set; }
}
