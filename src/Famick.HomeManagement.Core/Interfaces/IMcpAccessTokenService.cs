using Famick.HomeManagement.Core.DTOs.Mcp;

namespace Famick.HomeManagement.Core.Interfaces;

/// <summary>
/// The tokens members create for AI assistants to use the MCP endpoint with.
/// </summary>
public interface IMcpAccessTokenService
{
    /// <summary>
    /// Creates a token for the current member. <paramref name="sessionIssuedAt"/> is when the
    /// caller's own sign-in was issued (its <c>iat</c>, in Unix seconds), or null when it has none.
    /// </summary>
    Task<McpTokenCreation> CreateAsync(
        CreateMcpAccessTokenRequest request, long? sessionIssuedAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// The current member's tokens that haven't been revoked, and the connections assistants made
    /// through them, newest first.
    /// </summary>
    Task<List<McpAccessTokenDto>> ListOwnAsync(CancellationToken cancellationToken = default);

    /// <summary>The same for every member of the current household.</summary>
    Task<List<McpAccessTokenDto>> ListHouseholdAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes one of the current member's tokens or connections or, with <paramref name="anyMember"/>,
    /// any in the household. Its next request is refused. False when there is no such token to revoke.
    /// </summary>
    Task<bool> RevokeAsync(Guid id, bool anyMember, CancellationToken cancellationToken = default);

    /// <summary>
    /// The latest changes made with one of the current member's tokens or connections or, with
    /// <paramref name="anyMember"/>, any in the household, newest first. Null when there is no such
    /// token or connection.
    /// </summary>
    Task<List<McpChangeDto>?> ListChangesAsync(Guid id, bool anyMember, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up the token, or null when it is unknown, revoked or expired. Says nothing about
    /// whether its member may still use the endpoint: that is <see cref="IMcpAccessPolicy"/>.
    /// </summary>
    Task<McpTokenIdentity?> FindAsync(string token, CancellationToken cancellationToken = default);

    /// <summary>Records that a token was used, to within a few minutes.</summary>
    Task RecordUseAsync(McpTokenIdentity token, CancellationToken cancellationToken = default);
}

public sealed record McpTokenIdentity(Guid Id, Guid TenantId, Guid UserId, bool AllowWrite, DateTime? LastUsedAt);

/// <summary>Either the token created or why there isn't one.</summary>
public sealed record McpTokenCreation(McpTokenCreationResult Result, CreatedMcpAccessTokenDto? Created = null);

public enum McpTokenCreationResult
{
    Created,

    /// <summary>Nothing is left of the name once it is cleaned.</summary>
    NameRequired,

    /// <summary>The expiry is out of range, or was given along with "never expires".</summary>
    InvalidExpiry,

    /// <summary>The member can't use AI assistants now, or their session ended meanwhile.</summary>
    NotAllowed,

    /// <summary>The household's plan doesn't include AI assistants.</summary>
    PlanNotIncluded,

    /// <summary>A Viewer asked for a token that makes changes.</summary>
    WriteNotAllowed,

    /// <summary>The member already has <c>McpAccessTokenService.MaxTokensPerMember</c> tokens.</summary>
    TooManyTokens
}
