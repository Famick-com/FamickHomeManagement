using System.Buffers;
using System.Linq.Expressions;
using System.Text.Json;
using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.DTOs.Mcp;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.OAuth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;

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

    /// <summary>How many changes a list of recent ones holds.</summary>
    public const int RecentChanges = 20;

    /// <summary>
    /// Writing the last-used time on every request would turn each read into a write. Within this
    /// window the earlier time stands.
    /// </summary>
    internal static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(5);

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
        if ((sessionIssuedAt ?? new DateTimeOffset(now).ToUnixTimeSeconds()) <= minIat)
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

    public async Task<List<McpAccessTokenDto>> ListOwnAsync(CancellationToken cancellationToken = default)
    {
        var (_, userId) = CurrentMember();
        return NewestFirst(
            await ListAsync(t => t.UserId == userId, cancellationToken),
            await ListConnectionsAsync(c => c.UserId == userId, cancellationToken));
    }

    public async Task<List<McpAccessTokenDto>> ListHouseholdAsync(CancellationToken cancellationToken = default) =>
        NewestFirst(
            await ListAsync(_ => true, cancellationToken),
            await ListConnectionsAsync(_ => true, cancellationToken));

    public async Task<bool> RevokeAsync(Guid id, bool anyMember, CancellationToken cancellationToken = default)
    {
        var (tenantId, userId) = CurrentMember();
        var token = await _context.McpAccessTokens.FirstOrDefaultAsync(
            t => t.Id == id && t.TenantId == tenantId && t.RevokedAt == null && (anyMember || t.UserId == userId),
            cancellationToken);
        if (token is null)
        {
            return await RevokeConnectionAsync(id, tenantId, anyMember ? null : userId, userId, cancellationToken);
        }

        token.RevokedAt = Now;
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Revoked MCP access token {TokenId}, by user {UserId}", id, userId);
        return true;
    }

    private async Task<bool> RevokeConnectionAsync(
        Guid id, Guid tenantId, Guid? ownedBy, Guid revokedBy, CancellationToken cancellationToken)
    {
        if (!await _context.OAuthConnections.AnyAsync(
                c => c.Id == id && c.TenantId == tenantId && c.Status == OpenIddictConstants.Statuses.Valid
                    && (ownedBy == null || c.UserId == ownedBy), cancellationToken))
        {
            return false;
        }

        await OAuthConnections.RevokeAsync(_context, id, cancellationToken);
        _logger.LogInformation("Revoked assistant connection {ConnectionId}, by user {UserId}", id, revokedBy);
        return true;
    }

    public async Task<List<McpChangeDto>?> ListChangesAsync(
        Guid id, bool anyMember, CancellationToken cancellationToken = default)
    {
        var (tenantId, userId) = CurrentMember();
        var known = await _context.McpAccessTokens.AnyAsync(
                t => t.Id == id && t.TenantId == tenantId && t.RevokedAt == null && (anyMember || t.UserId == userId),
                cancellationToken)
            || await _context.OAuthConnections.AnyAsync(
                c => c.Id == id && c.TenantId == tenantId && c.Status == OpenIddictConstants.Statuses.Valid
                    && (anyMember || c.UserId == userId), cancellationToken);
        if (!known)
        {
            return null;
        }

        var changes = await _context.McpChanges
            .AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.CredentialId == id)
            .OrderByDescending(c => c.CreatedAt)
            .Take(RecentChanges)
            .ToListAsync(cancellationToken);
        var names = await RecordNamesAsync(changes, tenantId, cancellationToken);
        return changes.Select(c => new McpChangeDto
        {
            Id = c.Id,
            Tool = c.Tool,
            RecordName = names.GetValueOrDefault(c.RecordId),
            CreatedAt = c.CreatedAt
        }).ToList();
    }

    /// <summary>What the records changed are called now, leaving out any that are gone.</summary>
    private async Task<Dictionary<Guid, string?>> RecordNamesAsync(
        List<McpChange> changes, Guid tenantId, CancellationToken cancellationToken)
    {
        var names = new Dictionary<Guid, string?>();
        foreach (var kind in changes.GroupBy(c => c.RecordType))
        {
            var ids = kind.Select(c => c.RecordId).Distinct().ToList();
            var query = kind.Key switch
            {
                nameof(Chore) => _context.Chores
                    .Where(r => ids.Contains(r.Id) && r.TenantId == tenantId)
                    .Select(r => new { r.Id, Name = (string?)r.Name }),
                nameof(Product) => _context.Products
                    .Where(r => ids.Contains(r.Id) && r.TenantId == tenantId)
                    .Select(r => new { r.Id, Name = (string?)r.Name }),
                nameof(ShoppingListItem) => _context.ShoppingListItems
                    .Where(r => ids.Contains(r.Id) && r.TenantId == tenantId)
                    .Select(r => new { r.Id, Name = r.ProductName ?? (r.Product != null ? r.Product.Name : r.Note) }),
                nameof(TodoItem) => _context.TodoItems
                    .Where(r => ids.Contains(r.Id) && r.TenantId == tenantId)
                    .Select(r => new { r.Id, Name = string.IsNullOrWhiteSpace(r.Description) ? r.Reason : r.Description }),
                nameof(MealPlanEntry) => _context.MealPlanEntries
                    .Where(r => ids.Contains(r.Id) && r.MealPlan.TenantId == tenantId)
                    .Select(r => new { r.Id, Name = r.Meal != null ? r.Meal.Name : r.InlineNote }),
                nameof(CalendarEvent) => _context.CalendarEvents
                    .Where(r => ids.Contains(r.Id) && r.TenantId == tenantId)
                    .Select(r => new { r.Id, Name = (string?)r.Title }),
                _ => null
            };
            if (query is null)
            {
                continue;
            }
            foreach (var record in await query.ToListAsync(cancellationToken))
            {
                names[record.Id] = record.Name;
            }
        }
        return names;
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
            .ThenInclude(u => u.UserRoles)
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
            WriteBlockedByRole = t.AllowWrite && !t.User.UserRoles.Any(r => r.Role is Role.Editor or Role.Admin),
            CreatedAt = t.CreatedAt,
            LastUsedAt = t.LastUsedAt,
            ExpiresAt = t.ExpiresAt,
            IsExpired = t.ExpiresAt <= now
        }).ToList();
    }

    /// <summary>
    /// The connections that still have a code or token left to use. One without any has lapsed: the
    /// assistant stayed away until its last refresh token expired.
    /// </summary>
    private async Task<List<McpAccessTokenDto>> ListConnectionsAsync(
        Expression<Func<OAuthConnection, bool>> which, CancellationToken cancellationToken)
    {
        var (tenantId, _) = CurrentMember();
        var now = Now;
        var connections = await _context.OAuthConnections
            .AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.Status == OpenIddictConstants.Statuses.Valid)
            .Where(which)
            .Select(c => new
            {
                c.Id,
                c.UserId,
                c.User!.FirstName,
                c.User.LastName,
                MemberMayWrite = c.User.UserRoles.Any(r => r.Role == Role.Editor || r.Role == Role.Admin),
                c.Scopes,
                c.CreatedAt,
                c.LastUsedAt,
                Client = c.Application!.DisplayName ?? c.Application.ClientId,
                ExpiresAt = c.Tokens
                    .Where(t => t.Status == OpenIddictConstants.Statuses.Valid && t.ExpirationDate > now)
                    .Max(t => t.ExpirationDate)
            })
            .Where(c => c.ExpiresAt != null)
            .ToListAsync(cancellationToken);
        return connections.Select(c => new McpAccessTokenDto
        {
            Id = c.Id,
            IsConnection = true,
            Name = c.Client ?? string.Empty,
            UserId = c.UserId,
            UserName = $"{c.FirstName} {c.LastName}".Trim(),
            AllowWrite = MayWrite(c.Scopes),
            WriteBlockedByRole = MayWrite(c.Scopes) && !c.MemberMayWrite,
            CreatedAt = c.CreatedAt,
            LastUsedAt = c.LastUsedAt,
            ExpiresAt = c.ExpiresAt
        }).ToList();
    }

    private static bool MayWrite(string? scopes) =>
        JsonSerializer.Deserialize<string[]>(scopes ?? "[]")!.Contains(McpScopes.Write);

    private static List<McpAccessTokenDto> NewestFirst(
        IEnumerable<McpAccessTokenDto> tokens, IEnumerable<McpAccessTokenDto> connections) =>
        tokens.Concat(connections).OrderByDescending(t => t.CreatedAt).ToList();
}
