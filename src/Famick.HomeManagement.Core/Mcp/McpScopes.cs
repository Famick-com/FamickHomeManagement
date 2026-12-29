namespace Famick.HomeManagement.Core.Mcp;

/// <summary>
/// What a credential for the MCP endpoint may do. Write is only ever granted together with read.
/// </summary>
public static class McpScopes
{
    public const string Read = "mcp:read";
    public const string Write = "mcp:write";
}
