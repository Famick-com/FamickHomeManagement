using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Interfaces;
using OpenIddict.EntityFrameworkCore.Models;

namespace Famick.HomeManagement.Infrastructure.OAuth;

// These are OpenIddict's records under our own types, so they carry a household and follow our
// table names. They live here rather than in Domain because the mobile app takes Domain, and has
// no use for OpenIddict.

/// <summary>An app allowed to ask members for access, such as an AI assistant.</summary>
public class OAuthClient : OpenIddictEntityFrameworkCoreApplication<Guid, OAuthConnection, OAuthToken>
{
    /// <summary>The <see cref="MetadataFetchedAt"/> of a client whose document could no longer be used when last read.</summary>
    public static readonly DateTime MetadataRefused = DateTime.UnixEpoch;

    /// <summary>
    /// When the document that describes it was last read, for a client whose id is the address of
    /// one. Null for a client the host set up.
    /// </summary>
    public DateTime? MetadataFetchedAt { get; set; }
}

/// <summary>
/// One member's approval of one client for one household. Every code and token issued from the
/// approval belongs to it, and none of them works once it is revoked.
/// </summary>
public class OAuthConnection
    : OpenIddictEntityFrameworkCoreAuthorization<Guid, OAuthClient, OAuthToken>, ITenantEntity
{
    public Guid TenantId { get; set; }

    /// <summary>The member who approved it, and whose access it acts with.</summary>
    public Guid UserId { get; set; }

    public virtual User? User { get; set; }

    /// <summary>When an assistant last used the MCP endpoint with it, to within a few minutes.</summary>
    public DateTime? LastUsedAt { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }
}

/// <summary>
/// A code, access token or refresh token. What the client holds is a random reference, of which
/// only a hash is stored.
/// </summary>
public class OAuthToken : OpenIddictEntityFrameworkCoreToken<Guid, OAuthClient, OAuthConnection>;

/// <summary>Required by OpenIddict. The scopes are fixed in code, so this table stays empty.</summary>
public class OAuthScope : OpenIddictEntityFrameworkCoreScope<Guid>;

/// <summary>
/// A sign-in a client has started and no member has answered yet. Removed when it is answered.
/// </summary>
public class OAuthSignInRequest
{
    public Guid Id { get; set; }

    /// <summary>SHA-256 of the id the browser carries, as lowercase hex.</summary>
    public string RequestIdHash { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    /// <summary>
    /// Everything the client sent, already checked, as the query string that repeats it. An
    /// approval is good for exactly this.
    /// </summary>
    public string Parameters { get; set; } = string.Empty;

    /// <summary>Where the client will be answered.</summary>
    public string RedirectUri { get; set; } = string.Empty;

    /// <summary>Whether the client asked to make changes, or left what it wants open.</summary>
    public bool WriteRequested { get; set; }

    public DateTime ExpiresAt { get; set; }
}
