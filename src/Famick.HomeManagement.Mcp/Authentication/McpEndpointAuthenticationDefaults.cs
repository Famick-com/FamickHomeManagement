namespace Famick.HomeManagement.Mcp.Authentication;

/// <summary>
/// Constants for the scheme that signs in requests to the MCP endpoint.
/// </summary>
public static class McpEndpointAuthenticationDefaults
{
    public const string AuthenticationScheme = "Mcp";

    /// <summary>Claim present on every MCP principal, and on no other.</summary>
    public const string CredentialIdClaim = "mcp_credential_id";

    /// <summary>
    /// Holds one value of <see cref="Core.Configuration.McpScopes"/> per claim: what the request may do now,
    /// not what its credential was created with.
    /// </summary>
    public const string ScopeClaim = "scope";
}
