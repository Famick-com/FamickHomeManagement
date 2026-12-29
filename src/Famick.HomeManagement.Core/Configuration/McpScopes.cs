namespace Famick.HomeManagement.Core.Configuration;

/// <summary>What a member can allow an assistant to do. Write is only ever granted together with read.</summary>
public static class McpScopes
{
    public const string Read = "mcp:read";
    public const string Write = "mcp:write";
}
