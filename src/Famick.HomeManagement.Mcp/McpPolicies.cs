using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Mcp.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;

namespace Famick.HomeManagement.Mcp;

/// <summary>
/// The authorization policies for MCP tools. Every tool names one of them; a tool that needs more
/// than the request may do is neither listed nor callable.
/// </summary>
public static class McpPolicies
{
    public const string Read = "McpRead";
    public const string Write = "McpWrite";

    /// <summary>
    /// For the endpoint itself: reading, by a credential <see cref="McpGateMiddleware"/> let
    /// through. A host that leaves the gate out, or runs it before it is known who is calling,
    /// gets refusals instead of an endpoint without the gate's checks.
    /// </summary>
    internal const string Endpoint = "McpEndpoint";

    internal static void Configure(AuthorizationOptions options)
    {
        options.AddPolicy(Read, policy => Require(policy, McpScopes.Read));
        options.AddPolicy(Write, policy => Require(policy, McpScopes.Write));
        options.AddPolicy(Endpoint, policy =>
        {
            Require(policy, McpScopes.Read);
            policy.RequireAssertion(context => context.Resource is HttpContext http
                && http.Features.Get<McpGatePass>() is { } pass
                && pass.CredentialId == context.User.CredentialId());
        });
    }

    private static void Require(AuthorizationPolicyBuilder policy, string scope) => policy
        // Named, so the endpoint takes only an MCP credential even in a host that forgot to pick
        // the scheme by path
        .AddAuthenticationSchemes(McpEndpointAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .RequireClaim(McpEndpointAuthenticationDefaults.CredentialIdClaim)
        .RequireClaim(McpEndpointAuthenticationDefaults.ScopeClaim, scope);
}
