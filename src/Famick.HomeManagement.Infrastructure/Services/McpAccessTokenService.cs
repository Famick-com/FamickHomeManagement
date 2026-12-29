using System.Buffers;
using System.Linq.Expressions;
using Famick.HomeManagement.Core.DTOs.Mcp;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

public class McpAccessTokenService : IMcpAccessTokenService
{
    /// <summary>
    /// Marks an MCP access token, so it can be told from other credentials without a lookup, and a
    /// secret scanner can recognise one.
    /// </summary>
    public const string TokenPrefix = "fmcp_";

    /// <summary>The prefix and 32 random bytes as unpadded base64url, as <see cref="FeedTokens.Generate"/> writes them.</summary>
    private static readonly int TokenLength = TokenPrefix.Length + 43;

    /// <summary>How much of a token is kept to show in lists: the prefix and four characters.</summary>
    private static readonly int DisplayPrefixLength = TokenPrefix.Length + 4;

    private static readonly SearchValues<char> Base64UrlChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

    /// <summary>How many working tokens a member may hold at once: more assistants than anyone has.</summary>
    public const int MaxTokensPerMember = 20;

    public const int DefaultExpiryDays = 90;
    public const int MaxExpiryDays = 365;

    /// <summary>
    /// Writing the last-used time on every request would turn each read into a write. Within this
    /// window the earlier time stands.
    /// </summary>
    private static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(5);

    private readonly HomeManagementDbContext _context;
    private readonly ITenantProvider _tenantProvider;
    private readonly IMcpAccessPolicy _policy;
    private readonly ILogger<McpAccessTokenService> _logger;
    private readonly TimeProvider _timeProvider;

    public McpAccessTokenService(
        HomeManagementDbContext context,
        ITenantProvider tenantProvider,
        IMcpAccessPolicy policy,
        ILogger<McpAccessTokenService> logger,
        TimeProvider? timeProvider = null)
    {
        _context = context;
        _tenantProvider = tenantProvider;
        _policy = policy;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private DateTime Now => _timeProvider.GetUtcNow().UtcDateTime;

    public async Task<McpTokenCreation> CreateAsync(
        CreateMcpAccessTokenRequest request, long? sessionIssuedAt, CancellationToken cancellationToken = default)
    {
        var (tenantId, userId) = CurrentMember();
        var now = Now;

        var name = HouseholdDeviceService.CleanName(request.Name);
        if (name is null)
        {
            return new(McpTokenCreationResult.NameRequired);
        }
        if (request.ExpiresInDays is < 1 or > MaxExpiryDays || (request.NeverExpires && request.ExpiresInDays is not null))
        {
            return new(McpTokenCreationResult.InvalidExpiry);
        }

        var access = await _policy.CheckAsync(userId, tenantId, request.AllowWrite, cancellationToken);
        switch (access.Status)
        {
            case McpAccessStatus.Allowed:
                break;
            case McpAccessStatus.PlanNotIncluded:
                return new(McpTokenCreationResult.PlanNotIncluded);
            default:
                return new(McpTokenCreationResult.NotAllowed);
        }
        if (request.AllowWrite && !access.CanWrite)
        {
            return new(McpTokenCreationResult.WriteNotAllowed);
        }

        // Two requests at once could each see room for one more. That is harmless: this is a bound
        // on hoarding, not a quota anyone pays for.
        var held = await _context.McpAccessTokens.CountAsync(
            t => t.UserId == userId && t.RevokedAt == null && (t.ExpiresAt == null || t.ExpiresAt > now), cancellationToken);
        if (held >= MaxTokensPerMember)
        {
            return new(McpTokenCreationResult.TooManyTokens);
        }

        var secret = TokenPrefix + FeedTokens.Generate();
        var token = new McpAccessToken
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Name = name,
            TokenHash = FeedTokens.Hash(secret),
            DisplayPrefix = secret[..DisplayPrefixLength],
            AllowWrite = request.AllowWrite,
            ExpiresAt = request.NeverExpires ? null : now.AddDays(request.ExpiresInDays ?? DefaultExpiryDays)
        };
        _context.McpAccessTokens.Add(token);
        await _context.SaveChangesAsync(cancellationToken);

        // Whatever ends a member's sessions raises their jwt_min_iat and then revokes their tokens.
        // A token saved after that revocation is caught here, so a session that has ended can't
        // leave one behind.
        var minIat = await _context.UserJwtMinIats
            .IgnoreQueryFilters()
            .Where(m => m.UserId == userId)
            .Select(m => (long?)m.MinIat)
            .FirstOrDefaultAsync(cancellationToken);
        // A caller without an issue time is taken to have signed in just now. Both are whole
        // seconds, so an end in the same second could have come either side of it and is refused.
        var sessionEnded = sessionIssuedAt is { } issuedAt
            ? issuedAt < minIat
            : new DateTimeOffset(now).ToUnixTimeSeconds() <= minIat;
        if (sessionEnded)
        {
            // Directly, so it doesn't matter if the sweep got here first or the member is gone
            await _context.McpAccessTokens
                .IgnoreQueryFilters()
                .Where(t => t.Id == token.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), CancellationToken.None);
            return new(McpTokenCreationResult.NotAllowed);
        }

        // Gone again if it was revoked in the meantime
        var details = (await ListAsync(t => t.Id == token.Id, cancellationToken)).SingleOrDefault();
        if (details is null)
        {
            return new(McpTokenCreationResult.NotAllowed);
        }

        _logger.LogInformation("Created MCP access token {TokenId} for user {UserId}", token.Id, userId);
        return new(McpTokenCreationResult.Created, new CreatedMcpAccessTokenDto { Token = secret, Details = details });
    }

    public Task<List<McpAccessTokenDto>> ListOwnAsync(CancellationToken cancellationToken = default)
    {
        var (_, userId) = CurrentMember();
        return ListAsync(t => t.UserId == userId, cancellationToken);
    }

    public Task<List<McpAccessTokenDto>> ListHouseholdAsync(CancellationToken cancellationToken = default) =>
        ListAsync(_ => true, cancellationToken);

    public async Task<bool> RevokeAsync(Guid id, bool anyMember, CancellationToken cancellationToken = default)
    {
        var (tenantId, userId) = CurrentMember();
        var token = await _context.McpAccessTokens.FirstOrDefaultAsync(
            t => t.Id == id && t.TenantId == tenantId && t.RevokedAt == null && (anyMember || t.UserId == userId),
            cancellationToken);
        if (token is null)
        {
            return false;
        }

        token.RevokedAt = Now;
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Revoked MCP access token {TokenId}, by user {UserId}", id, userId);
        return true;
    }

    public async Task<McpTokenIdentity?> FindAsync(string token, CancellationToken cancellationToken = default)
    {
        // Anything that could not have been issued is refused before it costs a lookup
        if (token.Length != TokenLength
            || !token.StartsWith(TokenPrefix, StringComparison.Ordinal)
            || token.AsSpan(TokenPrefix.Length).ContainsAnyExcept(Base64UrlChars))
        {
            return null;
        }

        // No tenant is known yet: the token is what says which household this is
        var hash = FeedTokens.Hash(token);
        var now = Now;
        return await _context.McpAccessTokens
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(t => t.TokenHash == hash && t.RevokedAt == null && (t.ExpiresAt == null || t.ExpiresAt > now))
            .Select(t => new McpTokenIdentity(t.Id, t.TenantId, t.UserId, t.AllowWrite, t.LastUsedAt))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task RecordUseAsync(McpTokenIdentity token, CancellationToken cancellationToken = default)
    {
        var now = Now;
        var staleBefore = now - LastUsedResolution;
        if (token.LastUsedAt > staleBefore)
        {
            return;
        }

        await _context.McpAccessTokens
            .IgnoreQueryFilters()
            .Where(t => t.Id == token.Id && (t.LastUsedAt == null || t.LastUsedAt <= staleBefore))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastUsedAt, now), cancellationToken);
    }

    /// <summary>
    /// Revokes every token <paramref name="userId"/> holds. The caller saves.
    /// </summary>
    /// <remarks>
    /// Called alongside <see cref="FeedTokens.RevokeAllForUserAsync"/>, where a member's standing
    /// credentials end. A changed role isn't one of those places: <see cref="IMcpAccessPolicy"/>
    /// reads the current role on every request. Neither is a replayed refresh token, which ends
    /// sessions but can be a false alarm. Query filters are ignored because some callers,
    /// such as a reset link, run with no tenant.
    /// </remarks>
    public static async Task RevokeAllForUserAsync(
        HomeManagementDbContext context, Guid userId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        foreach (var token in await context.McpAccessTokens.IgnoreQueryFilters()
                     .Where(t => t.UserId == userId && t.RevokedAt == null).ToListAsync(cancellationToken))
        {
            token.RevokedAt = now;
        }
    }

    /// <summary>
    /// Revokes and saves at once every token <paramref name="userId"/> holds. For after the
    /// member's sessions have ended: a token created between the staged revocation and the end of
    /// the sessions is caught here, and one created later is refused by <see cref="CreateAsync"/>.
    /// </summary>
    public static async Task SweepAllForUserAsync(
        HomeManagementDbContext context, Guid userId, CancellationToken cancellationToken)
    {
        await RevokeAllForUserAsync(context, userId, cancellationToken);
        await CredentialSweep.SaveAsync(context, cancellationToken);
    }

    private (Guid TenantId, Guid UserId) CurrentMember() =>
        (_tenantProvider.TenantId ?? throw new InvalidOperationException("Tenant context not set"),
            _tenantProvider.UserId ?? throw new InvalidOperationException("User context not set"));

    private async Task<List<McpAccessTokenDto>> ListAsync(
        Expression<Func<McpAccessToken, bool>> which, CancellationToken cancellationToken)
    {
        var (tenantId, _) = CurrentMember();
        var now = Now;
        var tokens = await _context.McpAccessTokens
            .AsNoTracking()
            .Include(t => t.User)
            .Where(t => t.TenantId == tenantId && t.RevokedAt == null)
            .Where(which)
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync(cancellationToken);
        return tokens.Select(t => new McpAccessTokenDto
        {
            Id = t.Id,
            Name = t.Name,
            DisplayPrefix = t.DisplayPrefix,
            UserId = t.UserId,
            UserName = $"{t.User.FirstName} {t.User.LastName}".Trim(),
            AllowWrite = t.AllowWrite,
            CreatedAt = t.CreatedAt,
            LastUsedAt = t.LastUsedAt,
            ExpiresAt = t.ExpiresAt,
            IsExpired = t.ExpiresAt <= now
        }).ToList();
    }
}
