using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.FeatureFlags;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using FlagNames = Famick.HomeManagement.FeatureFlags.FeatureFlags;

namespace Famick.HomeManagement.Mcp;

/// <summary>
/// Tells an assistant where to sign in for the MCP endpoint (OAuth Protected Resource Metadata, RFC 9728).
/// </summary>
internal static class ResourceMetadataEndpoint
{
    private const string WellKnown = "/.well-known/oauth-protected-resource";

    /// <summary>
    /// Mapped even while members can't sign in this way, so that it answers 404: left to a host's page
    /// fallback, it would get a web page.
    /// </summary>
    public static void MapResourceMetadata(this IEndpointRouteBuilder endpoints)
    {
        // The first is the place for an endpoint with a path; clients that don't add the path ask the second
        endpoints.MapGet(WellKnown + StartupExtensions.EndpointPath, AnswerAsync).AllowAnonymous().ExcludeFromDescription();
        endpoints.MapGet(WellKnown, AnswerAsync).AllowAnonymous().ExcludeFromDescription();
    }

    private static async Task<IResult> AnswerAsync(HttpContext context, IFeatureFlagService featureFlags)
    {
        if (context.RequestServices.GetService<IMcpOAuthConnections>() is not { } connections
            || !await featureFlags.IsEnabledAsync(FlagNames.McpServerEnabled))
        {
            return Results.NotFound();
        }

        return Results.Json(new Dictionary<string, object>
        {
            ["resource"] = connections.Resource.Address,
            ["resource_name"] = "Famick Home Management",
            ["authorization_servers"] = new[] { connections.Resource.AuthorizationServer },
            ["scopes_supported"] = new[] { McpScopes.Read, McpScopes.Write },
            ["bearer_methods_supported"] = new[] { "header" }
        });
    }
}
