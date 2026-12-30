using System.Globalization;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.FeatureFlags;
using Famick.HomeManagement.Mcp.Authentication;
using Famick.HomeManagement.Mcp.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using FlagNames = Famick.HomeManagement.FeatureFlags.FeatureFlags;

namespace Famick.HomeManagement.Mcp;

/// <summary>
/// Stands in front of the MCP endpoint: hides it while its feature flag is off, makes sure the
/// request is scoped to the credential's own household, and limits how often a credential calls.
/// </summary>
/// <remarks>
/// Who may call at all is decided by the endpoint's own policy, not here. That policy also asks
/// for the <see cref="McpGatePass"/> left here.
/// </remarks>
public class McpGateMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<McpGateMiddleware> _logger;

    public McpGateMiddleware(RequestDelegate next, ILogger<McpGateMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext context,
        IFeatureFlagService featureFlags,
        ITenantProvider tenantProvider,
        IMcpRateLimiter rateLimiter)
    {
        if (!context.Request.Path.StartsWithSegments(StartupExtensions.EndpointPath))
        {
            await _next(context);
            return;
        }

        if (!await featureFlags.IsEnabledAsync(FlagNames.McpServerEnabled))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (context.User.CredentialId() is { } credentialId)
        {
            // With no tenant set, the query filters match every household, so a request that isn't
            // scoped to the credential's own household goes no further
            if (!Guid.TryParse(context.User.FindFirst("tenant_id")?.Value, out var tenantId)
                || tenantProvider.TenantId != tenantId)
            {
                _logger.LogError(
                    "MCP credential {CredentialId} belongs to a household other than the request's", credentialId);
                await RefuseAsync(context, StatusCodes.Status403Forbidden, "This token isn't for this household.");
                return;
            }

            if (await rateLimiter.CheckAsync(credentialId, context.RequestAborted) is { } retryAfter)
            {
                context.Response.Headers.RetryAfter =
                    Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                await RefuseAsync(context, StatusCodes.Status429TooManyRequests, "Too many requests. Try again shortly.");
                return;
            }

            context.Features.Set(new McpGatePass(credentialId));
        }

        await _next(context);
    }

    private static Task RefuseAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(new { error_message = message }, context.RequestAborted);
    }
}

/// <summary>Says that the gate let this request's credential through.</summary>
internal sealed record McpGatePass(string CredentialId);
