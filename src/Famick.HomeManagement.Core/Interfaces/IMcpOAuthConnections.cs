namespace Famick.HomeManagement.Core.Interfaces;

/// <summary>
/// The connections assistants made by sending a member to sign in, as credentials for the MCP
/// endpoint. Registered only while the OAuth server is on; without it the endpoint takes
/// <see cref="IMcpAccessTokenService"/> tokens alone.
/// </summary>
public interface IMcpOAuthConnections
{
    /// <summary>What an assistant is told about where to sign in.</summary>
    McpProtectedResource Resource { get; }

    /// <summary>
    /// Looks up the connection an access token belongs to, or null when the token is unknown or
    /// expired, or its connection has ended. Says nothing about whether its member may still use the
    /// endpoint: that is <see cref="IMcpAccessPolicy"/>.
    /// </summary>
    Task<McpTokenIdentity?> FindAsync(string accessToken, CancellationToken cancellationToken = default);

    /// <summary>Records that a connection was used, to within a few minutes.</summary>
    Task RecordUseAsync(McpTokenIdentity connection, CancellationToken cancellationToken = default);
}

/// <param name="Address">The MCP endpoint's address, which tokens are issued for.</param>
/// <param name="AuthorizationServer">The issuer to sign in with, spelled as its own metadata spells it.</param>
/// <param name="MetadataAddress">Where these two are published (RFC 9728).</param>
public sealed record McpProtectedResource(string Address, string AuthorizationServer, string MetadataAddress);
