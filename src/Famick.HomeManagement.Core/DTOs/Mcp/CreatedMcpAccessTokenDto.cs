namespace Famick.HomeManagement.Core.DTOs.Mcp;

/// <summary>
/// A token just created. The only response that ever carries the token itself.
/// </summary>
public class CreatedMcpAccessTokenDto
{
    /// <summary>The token to give the assistant. It can't be shown again.</summary>
    public string Token { get; set; } = string.Empty;

    public McpAccessTokenDto Details { get; set; } = new();
}
