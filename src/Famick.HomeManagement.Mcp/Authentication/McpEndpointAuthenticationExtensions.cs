using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Famick.HomeManagement.Mcp.Authentication;

public static class McpEndpointAuthenticationExtensions
{
    /// <summary>
    /// Registers the MCP scheme. The host also has to ask <see cref="SelectScheme"/> first wherever
    /// it picks a scheme for a request.
    /// </summary>
    public static AuthenticationBuilder AddMcpAuthentication(this AuthenticationBuilder builder)
        => builder.AddScheme<AuthenticationSchemeOptions, McpEndpointAuthenticationHandler>(
            McpEndpointAuthenticationDefaults.AuthenticationScheme,
            displayName: null,
            configureOptions: _ => { });

    /// <summary>
    /// The MCP scheme for every request to the MCP endpoint, otherwise null. By path rather than
    /// by credential, so an app sign-in is never even read there, and an MCP token is never read
    /// anywhere else.
    /// </summary>
    public static string? SelectScheme(HttpContext context)
        => context.Request.Path.StartsWithSegments(StartupExtensions.EndpointPath)
            ? McpEndpointAuthenticationDefaults.AuthenticationScheme
            : null;

    internal static string? CredentialId(this ClaimsPrincipal? user)
        => user?.FindFirst(McpEndpointAuthenticationDefaults.CredentialIdClaim)?.Value;

    /// <summary>
    /// The member who connected the assistant. The endpoint lets nobody through without one, so a
    /// missing one is a fault, and answering as nobody in particular could show what isn't theirs.
    /// </summary>
    internal static Guid MemberId(this ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirst("sub")?.Value, out var id)
            ? id
            : throw new InvalidOperationException("The request has no member.");
}
