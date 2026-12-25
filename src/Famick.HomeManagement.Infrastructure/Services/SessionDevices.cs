using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// A device registered for push belongs to the sign-in session that registered it
/// (<see cref="Domain.Entities.UserDeviceToken.SessionId"/>), and goes when that session is signed out.
/// </summary>
/// <remarks>
/// A registration checks its session under the user's advisory lock, saves, and checks again. A sign-out
/// saves its revocation and then deletes the session's devices. Whichever way the two interleave, a
/// device saved for the session is removed by the sign-out or takes itself back, whether or not the
/// sign-out holds the lock.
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
    /// sessions under the user's lock. Saved with the caller's changes.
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
    /// Removes every device registered for the user, for a change that ended all their sessions. Called
    /// once the revocations are saved, so a registration saved before this is removed here, and one
    /// saved after it finds its session ended and takes itself back.
    /// </summary>
    public static async Task RemoveAllAfterSessionsEndAsync(HomeManagementDbContext db, Guid userId, CancellationToken ct)
    {
        // A device that goes in the meantime (its registration took itself back, or a sign-out removed
        // it) fails the save; whatever is left is read and removed again. The sessions have already
        // ended by now, so this never fails the change that ended them.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await RemoveAllAsync(db, userId, ct);
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException)
            {
                foreach (var entry in db.ChangeTracker.Entries<Domain.Entities.UserDeviceToken>().ToList())
                    entry.State = EntityState.Detached;
            }
        }
    }

    /// <summary>
    /// Deletes a registration at once, but only while it still belongs to <paramref name="sessionId"/>: a
    /// newer session may have taken the same row since.
    /// </summary>
    public static Task DeleteDeviceAsync(HomeManagementDbContext db, Guid deviceId, Guid sessionId, CancellationToken ct) =>
        db.UserDeviceTokens
            .IgnoreQueryFilters()
            .Where(t => t.Id == deviceId && t.SessionId == sessionId)
            .ExecuteDeleteAsync(ct);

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
