using System.Security.Claims;
using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.OAuth;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Validation;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Famick.HomeManagement.Web.Shared.OAuth;

/// <summary>
/// Reads the access tokens this server issued, for the MCP endpoint. Nothing else in the app does.
/// </summary>
internal sealed class McpOAuthConnections(
    HomeManagementDbContext db,
    OpenIddictValidationService tokens,
    OAuthServerAddress address,
    TimeProvider? clock = null) : IMcpOAuthConnections
{
    /// <summary>A reference is 32 random bytes as unpadded base64url.</summary>
    private const int ReferenceLength = 43;

    public McpProtectedResource Resource { get; } = new(
        address.Resource, address.Issuer.AbsoluteUri, new Uri(address.Issuer, OAuthServerAddress.ResourceMetadataPath).AbsoluteUri);

    public async Task<McpTokenIdentity?> FindAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        // Anything that could not have been issued is refused before it costs a lookup
        if (accessToken.Length != ReferenceLength
            || !accessToken.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return null;
        }

        ClaimsPrincipal principal;
        try
        {
            // Its kind, audience, expiry and own status. The audience is what ties it to this server:
            // tokens in this format aren't checked for their issuer.
            principal = await tokens.ValidateAccessTokenAsync(accessToken, cancellationToken);
        }
        catch (OpenIddictExceptions.ProtocolException refused) when (refused.Error == Errors.InvalidToken)
        {
            return null;
        }

        if (!principal.HasScope(McpScopes.Read) || !Guid.TryParse(principal.GetAuthorizationId(), out var id))
        {
            return null;
        }

        // A renewed token can carry less than its connection was granted
        var allowWrite = principal.HasScope(McpScopes.Write);

        // No tenant is known yet: the connection is what says which household this is. It ends by
        // its status alone, so that is looked at here on every request.
        return await db.OAuthConnections
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(c => c.Id == id && c.Status == Statuses.Valid)
            .Select(c => new McpTokenIdentity(c.Id, c.TenantId, c.UserId, allowWrite, c.LastUsedAt))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public Task RecordUseAsync(McpTokenIdentity connection, CancellationToken cancellationToken = default) =>
        OAuthConnections.RecordUseAsync(
            db, connection.Id, connection.LastUsedAt, (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, cancellationToken);
}
