using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// A device registered for push belongs to the sign-in session that registered it
/// (<see cref="Domain.Entities.UserDeviceToken.SessionId"/>), and goes when that session is signed out.
/// </summary>
/// <remarks>
/// Registering and signing out both run under the user's advisory lock, so a registration either
/// lands before the sign-out, which then removes it, or finds the session signed out and is refused.
/// </remarks>
internal static class SessionDevices
{
    /// <summary>
    /// Whether <paramref name="sessionId"/> is still signed in: one of its refresh tokens has not been
    /// revoked. An expired session counts, since its owner signing back in renews the registration.
    /// </summary>
    public static Task<bool> IsSignedInAsync(
        HomeManagementDbContext db, Guid userId, Guid sessionId, CancellationToken ct) =>
        db.RefreshTokens
            .IgnoreQueryFilters()
            .AnyAsync(rt => rt.UserId == userId && rt.FamilyId == sessionId && !rt.IsRevoked, ct);

    /// <summary>
    /// Stages the removal of every device registered for the user, for a change that ends all their
    /// sessions. Saved with the caller's changes.
    /// </summary>
    public static async Task RemoveAllAsync(HomeManagementDbContext db, Guid userId, CancellationToken ct)
    {
        var devices = await db.UserDeviceTokens
            .IgnoreQueryFilters()
            .Where(t => t.UserId == userId)
            .ToListAsync(ct);

        db.UserDeviceTokens.RemoveRange(devices);
    }

    /// <summary>
    /// Deletes, at once, the devices <paramref name="sessionId"/> registered, or all the user's devices
    /// when it is null. For a sign-out, after its revocation is saved: a device another registration
    /// has just taken is simply not there to delete, rather than failing the sign-out.
    /// </summary>
    public static Task DeleteAsync(HomeManagementDbContext db, Guid userId, Guid? sessionId, CancellationToken ct) =>
        db.UserDeviceTokens
            .IgnoreQueryFilters()
            .Where(t => t.UserId == userId && (sessionId == null || t.SessionId == sessionId))
            .ExecuteDeleteAsync(ct);
}
