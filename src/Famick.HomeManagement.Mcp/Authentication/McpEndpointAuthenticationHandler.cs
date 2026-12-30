using System.Security.Claims;
using System.Text.Encodings.Web;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.FeatureFlags;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using FlagNames = Famick.HomeManagement.FeatureFlags.FeatureFlags;

namespace Famick.HomeManagement.Mcp.Authentication;

/// <summary>
/// Signs in a request to the MCP endpoint that carries an MCP access token, or an access token from a
/// connection made by signing in with OAuth.
/// </summary>
/// <remarks>
/// The token, its member, their household and its plan are looked up on every request rather than
/// trusted until the token expires, so losing any of them counts from the next call. The principal
/// acts as the member (<c>sub</c>, <c>tenant_id</c>) with only the scopes that hold right now. It
/// never carries the Admin role, whatever the member's own.
/// </remarks>
public class McpEndpointAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly IMcpAccessTokenService _tokens;
    private readonly IMcpAccessPolicy _policy;
    private readonly IFeatureFlagService _featureFlags;
    private readonly IMcpOAuthConnections? _connections;

    /// <summary>What the policy said of this request, for the refusal. A handler serves one request.</summary>
    private McpAccessStatus? _status;

    public McpEndpointAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IMcpAccessTokenService tokens,
        IMcpAccessPolicy policy,
        IFeatureFlagService featureFlags,
        IMcpOAuthConnections? connections = null)
        : base(options, logger, encoder)
    {
        _tokens = tokens;
        _policy = policy;
        _featureFlags = featureFlags;
        _connections = connections;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (ReadBearer() is not { } bearer || !await _featureFlags.IsEnabledAsync(FlagNames.McpServerEnabled))
        {
            return AuthenticateResult.NoResult();
        }

        var token = await _tokens.FindAsync(bearer, Context.RequestAborted);
        var isConnection = token is null && _connections is not null;
        if (isConnection)
        {
            token = await _connections!.FindAsync(bearer, Context.RequestAborted);
        }
        if (token is null)
        {
            return AuthenticateResult.Fail("Unknown, revoked or expired MCP access token.");
        }

        var access = await _policy.CheckAsync(token.UserId, token.TenantId, token.AllowWrite, Context.RequestAborted);
        _status = access.Status;
        if (access.Status == McpAccessStatus.NotAllowed)
        {
            return AuthenticateResult.Fail("The token's member can't use the MCP endpoint.");
        }

        await (isConnection
            ? _connections!.RecordUseAsync(token, Context.RequestAborted)
            : _tokens.RecordUseAsync(token, Context.RequestAborted));

        List<Claim> claims =
        [
            new(McpEndpointAuthenticationDefaults.CredentialIdClaim, token.Id.ToString()),
            new("sub", token.UserId.ToString()),
            new("tenant_id", token.TenantId.ToString()),
            new("role", access.CanWrite ? "Editor" : "Viewer"),
        ];
        // When the plan doesn't include assistants, or the member has something to do in the app
        // first, the credential is recognised but gets no scope. Every policy then refuses it with a
        // 403 that says why. A 401 would have the assistant renew or sign in again, to no use.
        if (access.Status == McpAccessStatus.Allowed)
        {
            claims.Add(new(McpEndpointAuthenticationDefaults.ScopeClaim, McpScopes.Read));
            if (access.CanWrite)
            {
                claims.Add(new(McpEndpointAuthenticationDefaults.ScopeClaim, McpScopes.Write));
            }
        }

        var identity = new ClaimsIdentity(claims, Scheme.Name, nameType: "sub", roleType: "role");
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        // RFC 6750 §3: name the error only when a token was sent. RFC 9728 §5.1: say where to find out
        // how to sign in, when that is possible here.
        List<string> parameters = [];
        if (ReadBearer() is not null)
        {
            parameters.Add("error=\"invalid_token\"");
        }
        if (_connections is not null)
        {
            parameters.Add($"resource_metadata=\"{_connections.Resource.MetadataAddress}\"");
        }
        Response.Headers.WWWAuthenticate = $"Bearer {string.Join(", ", parameters)}".TrimEnd();
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Response.WriteAsJsonAsync(
            new { error_message = "A valid MCP access token is needed." }, Context.RequestAborted);
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        // The endpoint needs only the read scope, which every credential has once access is allowed.
        // With the scope, what is missing is the host's gate.
        var reason = _status switch
        {
            McpAccessStatus.PlanNotIncluded => "AI assistants need an active Home plan.",
            McpAccessStatus.MemberMustAct =>
                "Sign in to Famick first: there is a new password to set or terms to accept. Then try again.",
            _ => null
        };
        if (reason is null)
        {
            Logger.LogError("Refused an MCP request that did not pass the MCP gate. Check the host's middleware order.");
        }
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Response.WriteAsJsonAsync(
            new { error_message = reason ?? "This request can't be served." }, Context.RequestAborted);
    }

    private string? ReadBearer()
    {
        const string bearer = "Bearer ";
        var header = Request.Headers[HeaderNames.Authorization].ToString();
        if (!header.StartsWith(bearer, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = header[bearer.Length..].Trim();
        return token.Length == 0 ? null : token;
    }
}
