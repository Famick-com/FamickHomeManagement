using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Famick.HomeManagement.Infrastructure.OAuth;

/// <summary>
/// When a member's OAuth connections work, and what ends them.
/// </summary>
/// <remarks>
/// Only the connection is marked. Its codes and tokens are looked up together with it, so they stop
/// at the same moment, including ones issued while it was being revoked.
/// </remarks>
public static class OAuthConnections
{
    /// <summary>
    /// Revokes every connection <paramref name="userId"/> approved. The caller saves, with
    /// <see cref="SaveAsync"/>.
    /// </summary>
    /// <remarks>
    /// Called where a member's standing credentials end, alongside
    /// <see cref="Services.HouseholdDeviceService.RemoveAllApprovedByAsync"/>. Query filters are
    /// ignored because some callers, such as a reset link, run with no tenant.
    /// </remarks>
    public static async Task RevokeAllForUserAsync(
        HomeManagementDbContext context, Guid userId, CancellationToken cancellationToken)
    {
        foreach (var connection in await context.OAuthConnections
                     .IgnoreQueryFilters()
                     .Where(c => c.UserId == userId && c.Status == Statuses.Valid)
                     .ToListAsync(cancellationToken))
        {
            connection.Status = Statuses.Revoked;
            connection.ConcurrencyToken = Guid.NewGuid().ToString();
        }
    }

    /// <summary>
    /// Saves everything staged, revocations included, in one go. A connection that ended by itself
    /// in the meantime, for instance by the client disconnecting, doesn't fail the rest.
    /// </summary>
    public static async Task SaveAsync(HomeManagementDbContext context, CancellationToken cancellationToken)
    {
        while (!await TrySaveAsync(context, cancellationToken))
        {
        }
    }

    /// <summary>
    /// Revokes and saves at once. For after the member's sessions have ended: a connection made
    /// between the staged revocation and the end of the sessions is caught here, and one completed
    /// later is refused by <see cref="SessionStandsAsync"/>.
    /// </summary>
    public static async Task SweepAllForUserAsync(
        HomeManagementDbContext context, Guid userId, CancellationToken cancellationToken)
    {
        do
        {
            await RevokeAllForUserAsync(context, userId, cancellationToken);
        }
        while (!await TrySaveAsync(context, cancellationToken));
    }

    /// <summary>
    /// False when a connection had changed or gone since it was read. Nothing is saved then, and
    /// that copy is let go of, so saving again tries the rest.
    /// </summary>
    private static async Task<bool> TrySaveAsync(HomeManagementDbContext context, CancellationToken cancellationToken)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException ex)
            when (ex.Entries.Count > 0 && ex.Entries.All(e => e.Entity is OAuthConnection))
        {
            foreach (var entry in ex.Entries)
            {
                entry.State = EntityState.Detached;
            }

            return false;
        }
    }

    /// <summary>Revokes one connection and saves at once.</summary>
    public static Task RevokeAsync(HomeManagementDbContext context, Guid id, CancellationToken cancellationToken) =>
        context.OAuthConnections
            .IgnoreQueryFilters()
            .Where(c => c.Id == id)
            .ExecuteUpdateAsync(
                c => c.SetProperty(x => x.Status, Statuses.Revoked)
                    .SetProperty(x => x.ConcurrencyToken, Guid.NewGuid().ToString())
                    .SetProperty(x => x.UpdatedAt, DateTime.UtcNow),
                cancellationToken);

    /// <summary>
    /// Records a use, unless <paramref name="lastUsedAt"/> is recent. It isn't a change to the
    /// connection, so it leaves <c>UpdatedAt</c> and the concurrency token alone.
    /// </summary>
    public static async Task RecordUseAsync(
        HomeManagementDbContext context, Guid id, DateTime? lastUsedAt, DateTime now, CancellationToken cancellationToken)
    {
        var staleBefore = now - McpAccessTokenService.LastUsedResolution;
        if (lastUsedAt > staleBefore)
        {
            return;
        }

        await context.OAuthConnections
            .IgnoreQueryFilters()
            .Where(c => c.Id == id && (c.LastUsedAt == null || c.LastUsedAt <= staleBefore))
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.LastUsedAt, now), cancellationToken);
    }

    /// <summary>
    /// Whether a member may still hold a connection to the household: both active, neither being
    /// deleted, and the member with a role in it. With <paramref name="write"/>, a role that can
    /// make changes.
    /// </summary>
    public static Task<bool> MemberMayConnectAsync(
        HomeManagementDbContext context, Guid tenantId, Guid userId, bool write, CancellationToken cancellationToken) =>
        context.Users
            .IgnoreQueryFilters()
            .AnyAsync(u => u.Id == userId && u.TenantId == tenantId && u.IsActive && u.DeletionRequestedAt == null
                && context.Tenants.IgnoreQueryFilters()
                    .Any(t => t.Id == tenantId && t.IsActive && t.DeletionRequestedAt == null)
                && context.UserRoles.IgnoreQueryFilters()
                    .Any(r => r.UserId == userId && r.TenantId == tenantId
                        && (!write || r.Role == Role.Editor || r.Role == Role.Admin)),
                cancellationToken);

    /// <summary>
    /// Whether the session an approval was given in is still signed in.
    /// </summary>
    /// <remarks>
    /// It goes by the session and not by the time of the approval, because an approval already under
    /// way when the member signs out everywhere can finish after it.
    /// </remarks>
    public static Task<bool> SessionStandsAsync(
        HomeManagementDbContext context, Guid userId, Guid sessionId, CancellationToken cancellationToken) =>
        context.RefreshTokens
            .IgnoreQueryFilters()
            .AnyAsync(t => t.UserId == userId && t.FamilyId == sessionId && !t.IsRevoked && t.ExpiresAt > DateTime.UtcNow,
                cancellationToken);

    /// <summary>
    /// Removes codes and tokens that have expired or whose connection has ended, then connections
    /// with nothing left to use, unanswered sign-ins, and clients known only by their metadata
    /// document that nobody is connected to.
    /// </summary>
    /// <remarks>
    /// A replaced refresh token is kept until it would have expired. Its turning up again is the
    /// sign that it was stolen, and the client it was stolen from may be away for weeks.
    /// A day's grace keeps this clear of a sign-in that is under way.
    /// </remarks>
    public static async Task<(int Tokens, int Connections)> RemoveExpiredAsync(
        HomeManagementDbContext context, DateTime now, CancellationToken cancellationToken)
    {
        var cutoff = now.AddDays(-1);
        await context.OAuthSignInRequests.Where(r => r.ExpiresAt < cutoff).ExecuteDeleteAsync(cancellationToken);

        var tokens = await context.Set<OAuthToken>()
            .Where(t => t.ExpirationDate < cutoff
                || context.OAuthConnections.IgnoreQueryFilters()
                    .Any(c => c.Id == t.Authorization!.Id && c.Status != Statuses.Valid && c.UpdatedAt < cutoff))
            .ExecuteDeleteAsync(cancellationToken);

        var connections = await context.OAuthConnections
            .IgnoreQueryFilters()
            .Where(c => c.CreatedAt < cutoff && !c.Tokens.Any())
            .ExecuteDeleteAsync(cancellationToken);

        await RemoveUnusedClientsAsync(context, cutoff, cancellationToken);
        return (tokens, connections);
    }

    /// <summary>
    /// Removes clients known only by a metadata document, last read before <paramref name="cutoff"/>,
    /// that nobody is connected to or signing in with. The document is read again if they come back.
    /// </summary>
    public static Task<int> RemoveUnusedClientsAsync(
        HomeManagementDbContext context, DateTime cutoff, CancellationToken cancellationToken) =>
        context.Set<OAuthClient>()
            .Where(c => c.MetadataFetchedAt < cutoff
                && !context.OAuthConnections.IgnoreQueryFilters().Any(o => o.Application!.Id == c.Id)
                && !context.OAuthSignInRequests.Any(r => r.ClientId == c.ClientId))
            .ExecuteDeleteAsync(cancellationToken);
}
